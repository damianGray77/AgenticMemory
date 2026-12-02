using System.Diagnostics;
using System.Runtime.InteropServices;
using static Listener.Microphone;

namespace Listener;

/// <summary>
/// Records what this machine plays (WASAPI loopback), as the 16 kHz mono samples the transcriber reads: a call's far end,
/// a video, a game. Heard here as a clean digital copy, instead of through the microphone after the speakers and the
/// room (where the mic's own echo cancellation fades it out by design).
/// - Process loopback first, twice: everything every other program plays, on whichever output it plays, and this
///   process tree's own sound (Claude's voice), summed into one stream. Kept apart until summed, so the caller is told
///   which part was the other programs (<see cref="HearsOwnApart"/>). A headset plugged in mid-call changes nothing.
/// - Process loopback once, every program but a mixer, while a mixer named in leaveOut runs (Elgato Wave Link): a mixer
///   plays the mic back to the headphones, so with it in, the speaker is heard as the machine, the wake word is ignored
///   and the mic's real copy is dropped as its echo; it also plays every program a second time. Windows leaves out one
///   process tree per stream, so the listener's own voice is in this one too, not apart. A mixer starting, restarting
///   or quitting stops the recording (Stopped faults), for the caller to start it again around the mixer as it is now.
/// - Whole-device loopback of the default output when Windows offers no process loopback: the listener's own voice is
///   in it too, but not apart.
/// Windows sends no packets while nothing plays, and the transcriber only moves on as samples arrive (its pause and
/// flush clocks run on them), so silence is filled in: once nothing has come for a tenth of a second, that long of zeros.
/// </summary>
public sealed class DesktopAudio : IDisposable
{
    readonly ManualResetEvent _stop = new(false);
    readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly Thread _thread;

    readonly IReadOnlyList<string> _leaveOut;

    DesktopAudio(Action<float[], float[]?> onAudio, IReadOnlyList<string> leaveOut, int rate)
    {
        _leaveOut = leaveOut;
        _thread = new Thread(() => Capture(onAudio, rate)) { IsBackground = true, Name = "Desktop audio" };
        _thread.Start();
    }

    /// <summary>Starts recording what the machine plays. Throws <see cref="MicrophoneException"/> when neither kind of
    /// loopback can be opened.</summary>
    /// <param name="onAudio">Each block of samples (about 10 ms, or 100 ms of filled-in silence), on the capture thread:
    /// everything the machine played, and the part of it the other programs played (the listener's own sound left out),
    /// or null when the two cannot be told apart (a mixer left out, or whole-device loopback).</param>
    /// <param name="leaveOut">Process names (no .exe) of mixers that play the mic back, such as Elgato.WaveLink: the
    /// first one running is left out of the recording.</param>
    public static async Task<DesktopAudio> StartAsync(Action<float[], float[]?> onAudio, IReadOnlyList<string>? leaveOut = null,
        int rate = Transcriber.SampleRate)
    {
        var desktop = new DesktopAudio(onAudio, leaveOut ?? [], rate);
        await desktop._started.Task;
        return desktop;
    }

    /// <summary>True when the listener's own sound is recorded apart from the other programs' before the two are summed
    /// (process loopback); false with a mixer left out, or on the whole-device fallback, where they come as one.</summary>
    public bool HearsOwnApart { get; private set; }

    /// <summary>The mixer left out of the recording ("Elgato.WaveLink (pid 35456)"), or null when none runs.</summary>
    public string? LeftOut { get; private set; }

    // The first mixer in leaveOut that is running, as (name, process id), or null. Its children go with it (the tree).
    (string Name, int Id)? RunningMixer()
    {
        foreach (var name in _leaveOut)
        {
            var found = Process.GetProcessesByName(name);
            try { if (found.Length > 0) return (name, found.Min(p => p.Id)); }
            finally { foreach (var p in found) p.Dispose(); }
        }
        return null;
    }

    /// <summary>Completes when recording stops: when disposed, or with a <see cref="MicrophoneException"/> if the output
    /// it records goes away (the whole-device fallback only: process loopback follows the programs, not a device).</summary>
    public Task Stopped => _stopped.Task;

    public void Dispose()
    {
        _stop.Set();
        _thread.Join();
        _stop.Dispose();
    }

    void Capture(Action<float[], float[]?> onAudio, int rate)
    {
        object? enumerator = null;
        IMMDevice? device = null;
        // On process loopback: [0] the other programs, [1] the listener's own sound. Otherwise one: the default output.
        var clients = new List<IAudioClient>();
        var captures = new List<IAudioCaptureClient>();
        var ready = new List<AutoResetEvent>();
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
            var mixer = RunningMixer();
            try
            {
                if (mixer is { } m)
                {
                    // Every program but the mixer's tree, the listener's own voice among them: one stream, nothing apart.
                    var client = ProcessLoopbackClient(ExcludeTree, m.Id);
                    clients.Add(client);
                    client.Initialize(Shared, Flags, BufferDuration, 0, ref format, IntPtr.Zero);
                    HearsOwnApart = false;
                    LeftOut = $"{m.Name} (pid {m.Id})";
                }
                else
                {
                    foreach (var mode in new[] { ExcludeTree, IncludeTree })
                    {
                        var client = ProcessLoopbackClient(mode, Environment.ProcessId);
                        clients.Add(client);
                        client.Initialize(Shared, Flags, BufferDuration, 0, ref format, IntPtr.Zero);
                    }
                    HearsOwnApart = true;
                }
            }
            catch (Exception) when (!_stop.WaitOne(0))
            {
                // No process loopback (older Windows, or it refused the format): the default output as a whole, the
                // mixer's copy of the mic in it too when one plays there.
                foreach (var client in clients) Marshal.ReleaseComObject(client);
                clients.Clear();
                LeftOut = null;
                mixer = null;
                enumerator = Activator.CreateInstance(Type.GetTypeFromCLSID(EnumeratorId)!)!;
                device = ((IMMDeviceEnumerator)enumerator).GetDefaultAudioEndpoint(RenderFlow, ConsoleRole);
                var iid = typeof(IAudioClient).GUID;
                var whole = (IAudioClient)device.Activate(ref iid, ClsCtxAll, IntPtr.Zero);
                clients.Add(whole);
                whole.Initialize(Shared, Flags, BufferDuration, 0, ref format, IntPtr.Zero);
                HearsOwnApart = false;
            }
            foreach (var client in clients)
            {
                var packetReady = new AutoResetEvent(false);
                ready.Add(packetReady);
                client.SetEventHandle(packetReady.SafeWaitHandle.DangerousGetHandle());
                var captureId = typeof(IAudioCaptureClient).GUID;
                captures.Add((IAudioCaptureClient)client.GetService(ref captureId));
            }
            foreach (var client in clients) client.Start();
            started = true;
            _started.SetResult();

            // Each source's samples wait until every source still playing has some, then go out summed. A source that
            // has sent nothing for a tenth of a second is silent (Windows sends no packets while a program plays
            // nothing), and the others go on without it.
            var fillEvery = TimeSpan.FromMilliseconds(100);
            var clock = Stopwatch.StartNew();
            var waiting = captures.Select(_ => new List<float>()).ToArray();
            var lastPacket = captures.Select(_ => -fillEvery).ToArray();   // silent until a packet comes
            var lastOut = clock.Elapsed;
            var mixerCheckEvery = TimeSpan.FromSeconds(5);
            var mixerCheckedAt = clock.Elapsed;
            var wake = ready.Prepend<WaitHandle>(_stop).ToArray();
            while (WaitHandle.WaitAny(wake, 20) != 0)
            {
                // A mixer that started, restarted or quit since: the recording no longer leaves out what it should.
                // Not on the whole-device fallback, which cannot leave anything out.
                if (_leaveOut.Count > 0 && clock.Elapsed - mixerCheckedAt >= mixerCheckEvery && (mixer != null || HearsOwnApart))
                {
                    mixerCheckedAt = clock.Elapsed;
                    var now = RunningMixer();
                    if (now?.Id != mixer?.Id)
                        throw new MicrophoneException(now is { } started2
                            ? $"{started2.Name} (pid {started2.Id}) is running now; recording again without it"
                            : $"{mixer!.Value.Name} quit; recording again with every program");
                }
                for (var i = 0; i < captures.Count; i++)
                    while (captures[i].GetNextPacketSize() > 0)
                    {
                        captures[i].GetBuffer(out var data, out var frames, out var flags, out _, out _);
                        var samples = new float[frames];
                        if ((flags & SilentPacket) == 0) Marshal.Copy(data, samples, 0, samples.Length);
                        captures[i].ReleaseBuffer(frames);
                        waiting[i].AddRange(samples);
                        lastPacket[i] = clock.Elapsed;
                    }
                var playing = Enumerable.Range(0, captures.Count)
                    .Where(i => waiting[i].Count > 0 || clock.Elapsed - lastPacket[i] < fillEvery).ToArray();
                var n = playing.Length == 0 ? 0 : playing.Min(i => waiting[i].Count);
                if (n > 0)
                {
                    var all = new float[n];
                    var others = HearsOwnApart ? new float[n] : null;
                    foreach (var i in playing)
                    {
                        for (var k = 0; k < n; k++) all[k] += waiting[i][k];
                        if (i == 0 && others != null) waiting[i].CopyTo(0, others, 0, n);
                        waiting[i].RemoveRange(0, n);
                    }
                    lastOut = clock.Elapsed;
                    onAudio(all, others);
                }
                else if (playing.Length == 0 && clock.Elapsed - lastOut >= fillEvery)
                {
                    lastOut += fillEvery;
                    var silence = new float[(int)(rate * fillEvery.TotalSeconds)];
                    onAudio(silence, HearsOwnApart ? silence : null);
                }
            }
            foreach (var client in clients) client.Stop();
            _stopped.SetResult();
        }
        catch (Exception ex)
        {
            var problem = ex as MicrophoneException
                          ?? new MicrophoneException("What the machine plays couldn't be recorded: " + ex.Message, ex);
            if (started) _stopped.SetException(problem);
            else _started.SetException(problem);
        }
        finally
        {
            foreach (var com in captures.Cast<object?>().Concat(clients).Append(device).Append(enumerator))
                if (com != null) Marshal.ReleaseComObject(com);
            foreach (var packetReady in ready) packetReady.Dispose();
        }
    }

    const int IncludeTree = 0;   // PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE: this process and its children
    const int ExcludeTree = 1;   // PROCESS_LOOPBACK_MODE_EXCLUDE_TARGET_PROCESS_TREE: every program but those

    // Process loopback (Windows 10 2004 and later): an IAudioClient on the virtual process-loopback device, for one
    // process tree's sound or for every program but it. Activation is asynchronous only; the handler is told when it
    // is done.
    static IAudioClient ProcessLoopbackClient(int mode, int processId)
    {
        var parameters = new ActivationParams
        {
            ActivationType = 1,                          // AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK
            TargetProcessId = (uint)processId,
            ProcessLoopbackMode = mode,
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
