using System.Diagnostics;
using System.Runtime.InteropServices;
using static Listener.Microphone;

namespace Listener;

/// <summary>
/// Records what this machine plays (WASAPI loopback), as the 16 kHz mono samples the transcriber reads: a call's far end,
/// a video, a game. Heard here as a clean digital copy, instead of through the microphone after the speakers and the
/// room (where the mic's own echo cancellation fades it out by design).
/// - Process loopback first: everything every other program plays, on whichever output it plays, leaving out this
///   process tree, so the listener's own voice is never in it. A headset plugged in mid-call changes nothing.
/// - Whole-device loopback of the default output when Windows offers no process loopback: then the listener's own
///   voice is in it too, and <see cref="ExcludesSelf"/> is false for the caller to drop it while it speaks.
/// Windows sends no packets while nothing plays, and the transcriber only moves on as samples arrive (its pause and
/// flush clocks run on them), so silence is filled in: once nothing has come for a tenth of a second, that long of zeros.
/// </summary>
public sealed class DesktopAudio : IDisposable
{
    readonly ManualResetEvent _stop = new(false);
    readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly Thread _thread;

    DesktopAudio(Action<float[]> onAudio, int rate)
    {
        _thread = new Thread(() => Capture(onAudio, rate)) { IsBackground = true, Name = "Desktop audio" };
        _thread.Start();
    }

    /// <summary>Starts recording what the machine plays. Throws <see cref="MicrophoneException"/> when neither kind of
    /// loopback can be opened.</summary>
    /// <param name="onAudio">Each packet of samples (about 10 ms, or 100 ms of filled-in silence), on the capture thread.</param>
    public static async Task<DesktopAudio> StartAsync(Action<float[]> onAudio, int rate = Transcriber.SampleRate)
    {
        var desktop = new DesktopAudio(onAudio, rate);
        await desktop._started.Task;
        return desktop;
    }

    /// <summary>True when this process's own sound is left out (process loopback); false on the whole-device fallback.</summary>
    public bool ExcludesSelf { get; private set; }

    /// <summary>Completes when recording stops: when disposed, or with a <see cref="MicrophoneException"/> if the output
    /// it records goes away (the whole-device fallback only: process loopback follows the programs, not a device).</summary>
    public Task Stopped => _stopped.Task;

    public void Dispose()
    {
        _stop.Set();
        _thread.Join();
        _stop.Dispose();
    }

    void Capture(Action<float[]> onAudio, int rate)
    {
        object? enumerator = null;
        IMMDevice? device = null;
        IAudioClient? client = null;
        IAudioCaptureClient? capture = null;
        using var packetReady = new AutoResetEvent(false);
        var started = false;
        try
        {
            var format = new WaveFormat
            {
                FormatTag = 3,   // WAVE_FORMAT_IEEE_FLOAT
                Channels = 1,
                SamplesPerSecond = rate,
                AverageBytesPerSecond = rate * sizeof(float),
                BlockAlign = sizeof(float),
                BitsPerSample = 8 * sizeof(float),
            };
            try
            {
                client = ProcessLoopbackClient();
                client.Initialize(Shared, Flags, BufferDuration, 0, ref format, IntPtr.Zero);
                ExcludesSelf = true;
            }
            catch (Exception) when (!_stop.WaitOne(0))
            {
                // No process loopback (older Windows, or it refused the format): the default output as a whole.
                if (client != null) Marshal.ReleaseComObject(client);
                enumerator = Activator.CreateInstance(Type.GetTypeFromCLSID(EnumeratorId)!)!;
                device = ((IMMDeviceEnumerator)enumerator).GetDefaultAudioEndpoint(RenderFlow, ConsoleRole);
                var iid = typeof(IAudioClient).GUID;
                client = (IAudioClient)device.Activate(ref iid, ClsCtxAll, IntPtr.Zero);
                client.Initialize(Shared, Flags, BufferDuration, 0, ref format, IntPtr.Zero);
                ExcludesSelf = false;
            }
            client.SetEventHandle(packetReady.SafeWaitHandle.DangerousGetHandle());
            var captureId = typeof(IAudioCaptureClient).GUID;
            capture = (IAudioCaptureClient)client.GetService(ref captureId);
            client.Start();
            started = true;
            _started.SetResult();

            var fillEvery = TimeSpan.FromMilliseconds(100);
            var clock = Stopwatch.StartNew();
            var lastAudio = clock.Elapsed;
            var wake = new WaitHandle[] { _stop, packetReady };
            while (WaitHandle.WaitAny(wake, 20) != 0)
            {
                while (capture.GetNextPacketSize() > 0)
                {
                    capture.GetBuffer(out var data, out var frames, out var flags, out _, out _);
                    var samples = new float[frames];
                    if ((flags & SilentPacket) == 0) Marshal.Copy(data, samples, 0, samples.Length);
                    capture.ReleaseBuffer(frames);
                    lastAudio = clock.Elapsed;
                    onAudio(samples);
                }
                if (clock.Elapsed - lastAudio >= fillEvery)
                {
                    lastAudio += fillEvery;
                    onAudio(new float[(int)(rate * fillEvery.TotalSeconds)]);
                }
            }
            client.Stop();
            _stopped.SetResult();
        }
        catch (Exception ex)
        {
            var problem = new MicrophoneException("What the machine plays couldn't be recorded: " + ex.Message, ex);
            if (started) _stopped.SetException(problem);
            else _started.SetException(problem);
        }
        finally
        {
            foreach (var com in new[] { capture, client, device, enumerator })
                if (com != null) Marshal.ReleaseComObject(com);
        }
    }

    // Process loopback (Windows 10 2004 and later): an IAudioClient on the virtual process-loopback device, for every
    // program but this one and its children. Activation is asynchronous only; the handler is told when it is done.
    static IAudioClient ProcessLoopbackClient()
    {
        var parameters = new ActivationParams
        {
            ActivationType = 1,                          // AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK
            TargetProcessId = (uint)Environment.ProcessId,
            ProcessLoopbackMode = 1,                     // PROCESS_LOOPBACK_MODE_EXCLUDE_TARGET_PROCESS_TREE
        };
        var size = Marshal.SizeOf<ActivationParams>();
        var blob = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(parameters, blob, false);
            var variant = new BlobVariant { Type = 65, Size = (uint)size, Data = blob };   // VT_BLOB
            var done = new Activated();
            var iid = typeof(IAudioClient).GUID;
            Marshal.ThrowExceptionForHR(ActivateAudioInterfaceAsync(ProcessLoopbackDevice, ref iid, ref variant, done, out var operation));
            try
            {
                if (!done.Finished.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Process loopback did not activate.");
                operation.GetActivateResult(out var hr, out var activated);
                Marshal.ThrowExceptionForHR(hr);
                return (IAudioClient)activated;
            }
            finally { Marshal.ReleaseComObject(operation); }
        }
        finally { Marshal.FreeHGlobal(blob); }
    }

    // ---- WASAPI loopback, the parts used here (audioclient.h, audioclientactivationparams.h, mmdeviceapi.h) ----

    const string ProcessLoopbackDevice = "VAD\\Process_Loopback";   // VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK
    const int RenderFlow = 0;                   // eRender
    const int ConsoleRole = 0;                  // eConsole
    const int ClsCtxAll = 0x17;                 // CLSCTX_ALL
    const int Shared = 0;                       // AUDCLNT_SHAREMODE_SHARED
    // LOOPBACK | EVENTCALLBACK | AUTOCONVERTPCM | SRC_DEFAULT_QUALITY: Windows converts to mono at the asked rate.
    const uint Flags = 0x00020000 | 0x00040000 | 0x80000000 | 0x08000000;
    const long BufferDuration = 2_000_000;      // 200 ms, in 100-nanosecond units
    const uint SilentPacket = 0x2;              // AUDCLNT_BUFFERFLAGS_SILENT

    [StructLayout(LayoutKind.Sequential)]
    struct ActivationParams
    {
        public int ActivationType;
        public uint TargetProcessId;
        public int ProcessLoopbackMode;
    }

    // A PROPVARIANT holding a BLOB: the type tag, then (8 bytes in) the size, then (pointer-aligned) the data.
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    struct BlobVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public uint Size;
        [FieldOffset(16)] public IntPtr Data;
    }

    [DllImport("Mmdevapi.dll", ExactSpelling = true, PreserveSig = true)]
    static extern int ActivateAudioInterfaceAsync([MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath, ref Guid riid,
        ref BlobVariant activationParams, IActivateCompletionHandler completionHandler, out IActivateOperation operation);

    [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IActivateCompletionHandler
    {
        void ActivateCompleted(IActivateOperation operation);
    }

    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IActivateOperation
    {
        void GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object activatedInterface);
    }

    // IAgileObject: the handler may be called on any thread, which Windows requires it to say.
    [ComImport, Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAgileObject { }

    [ClassInterface(ClassInterfaceType.None)]
    sealed class Activated : IActivateCompletionHandler, IAgileObject
    {
        public ManualResetEventSlim Finished { get; } = new();
        public void ActivateCompleted(IActivateOperation operation) => Finished.Set();
    }
}
