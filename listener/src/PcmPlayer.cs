using System.Runtime.InteropServices;

namespace Listener;

/// <summary>
/// Plays 16-bit mono PCM as it is written, through winmm's waveOut on the default output. The streamed XTTS voice
/// queues each run of samples the moment HiFi-GAN makes it, so playback starts on the first run instead of on the
/// whole sentence; SoundPlayer can't do that (one whole file at a time, with a gap between files). Finished buffers are
/// freed as it goes; Stop cuts everything off at once (Do Not Disturb). Thread-safe: the voice writes from its own
/// thread while the reply's player thread drains.
/// </summary>
public sealed class PcmPlayer : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    struct WaveFormatEx
    {
        public ushort FormatTag, Channels;
        public uint SamplesPerSec, AvgBytesPerSec;
        public ushort BlockAlign, BitsPerSample, Size;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct WaveHdr
    {
        public IntPtr Data;
        public uint BufferLength, BytesRecorded;
        public IntPtr User;
        public uint Flags, Loops;
        public IntPtr Next, Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MmTime { public uint Type, Value, Pad; }

    [DllImport("winmm.dll")] static extern int waveOutOpen(out IntPtr wave, uint device, ref WaveFormatEx format, IntPtr callback, IntPtr instance, uint flags);
    [DllImport("winmm.dll")] static extern int waveOutPrepareHeader(IntPtr wave, IntPtr header, uint size);
    [DllImport("winmm.dll")] static extern int waveOutUnprepareHeader(IntPtr wave, IntPtr header, uint size);
    [DllImport("winmm.dll")] static extern int waveOutWrite(IntPtr wave, IntPtr header, uint size);
    [DllImport("winmm.dll")] static extern int waveOutGetPosition(IntPtr wave, ref MmTime time, uint size);
    [DllImport("winmm.dll")] static extern int waveOutReset(IntPtr wave);
    [DllImport("winmm.dll")] static extern int waveOutClose(IntPtr wave);

    const uint WaveMapper = 0xFFFFFFFF;   // the default output, as SoundPlayer uses
    const uint WhdrDone = 1;
    const uint TimeSamples = 2;
    static readonly uint HeaderSize = (uint)Marshal.SizeOf<WaveHdr>();
    static readonly int FlagsAt = (int)Marshal.OffsetOf<WaveHdr>(nameof(WaveHdr.Flags));

    readonly IntPtr _wave;
    readonly int _rate;
    readonly object _gate = new();
    readonly Queue<(IntPtr Header, IntPtr Data, int Samples)> _queued = new();
    long _written;    // samples written since the last Stop
    long _finished;   // of those, the ones in buffers that have finished playing
    bool _disposed;

    public PcmPlayer(int rate)
    {
        _rate = rate;
        var format = new WaveFormatEx
        {
            FormatTag = 1, Channels = 1, SamplesPerSec = (uint)rate, AvgBytesPerSec = (uint)rate * 2, BlockAlign = 2, BitsPerSample = 16,
        };
        var err = waveOutOpen(out _wave, WaveMapper, ref format, IntPtr.Zero, IntPtr.Zero, 0);
        if (err != 0) throw new InvalidOperationException($"waveOutOpen failed ({err})");
    }

    /// <summary>Queues samples to play after everything already written (clamped to [-1, 1], as WritePcm16Wav does).</summary>
    public void Write(ReadOnlySpan<float> samples)
    {
        if (samples.Length == 0) return;
        var data = Marshal.AllocHGlobal(samples.Length * 2);
        var pcm = new short[samples.Length];
        for (var i = 0; i < samples.Length; i++) pcm[i] = (short)(Math.Clamp(samples[i], -1f, 1f) * 32767);
        Marshal.Copy(pcm, 0, data, pcm.Length);
        var header = Marshal.AllocHGlobal((int)HeaderSize);
        Marshal.StructureToPtr(new WaveHdr { Data = data, BufferLength = (uint)(samples.Length * 2) }, header, false);
        lock (_gate)
        {
            if (_disposed || waveOutPrepareHeader(_wave, header, HeaderSize) != 0)
            {
                Marshal.FreeHGlobal(header);
                Marshal.FreeHGlobal(data);
                return;
            }
            if (waveOutWrite(_wave, header, HeaderSize) != 0)
            {
                waveOutUnprepareHeader(_wave, header, HeaderSize);
                Marshal.FreeHGlobal(header);
                Marshal.FreeHGlobal(data);
                return;
            }
            _queued.Enqueue((header, data, samples.Length));
            _written += samples.Length;
            Reap();
        }
    }

    /// <summary>Seconds of written audio not yet played: what the voice has in hand before playback catches up.</summary>
    public double Buffered
    {
        get
        {
            lock (_gate)
            {
                if (_disposed) return 0;
                Reap();
                var played = _finished;
                var time = new MmTime { Type = TimeSamples };
                if (waveOutGetPosition(_wave, ref time, (uint)Marshal.SizeOf<MmTime>()) == 0 && time.Type == TimeSamples)
                    played = Math.Max(played, time.Value);
                return Math.Max(0, _written - played) / (double)_rate;
            }
        }
    }

    /// <summary>Waits until everything written has played: true, or false when hush was set first (then it stops at once).</summary>
    public bool Drain(ManualResetEventSlim hush)
    {
        while (true)
        {
            lock (_gate)
            {
                Reap();
                if (_queued.Count == 0) return true;
            }
            if (hush.Wait(15)) { Stop(); return false; }
        }
    }

    /// <summary>Cuts off what is playing and drops everything queued.</summary>
    public void Stop()
    {
        lock (_gate)
        {
            if (_disposed) return;
            waveOutReset(_wave);   // marks every queued buffer done
            Reap();
            _written = _finished = 0;   // waveOutReset sets the position back to zero
        }
    }

    /// <summary>Frees the buffers at the front of the queue that have finished playing (call under _gate).</summary>
    void Reap()
    {
        while (_queued.Count > 0)
        {
            var (header, data, samples) = _queued.Peek();
            if ((Marshal.ReadInt32(header, FlagsAt) & WhdrDone) == 0) break;
            _queued.Dequeue();
            waveOutUnprepareHeader(_wave, header, HeaderSize);
            Marshal.FreeHGlobal(header);
            Marshal.FreeHGlobal(data);
            _finished += samples;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            waveOutReset(_wave);
            Reap();
            waveOutClose(_wave);
            _disposed = true;
        }
    }
}
