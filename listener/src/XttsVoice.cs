using System.Diagnostics;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;

namespace Listener;

/// <summary>
/// The XTTS-v2 voice (listener.json TtsEngine "xtts"), run in-process on the GPU (DirectML) from ONNX files that
/// tts\export_xtts_onnx.py made once from the Coqui checkpoint (models\xtts). Text -> XTTS's own cleaner and BPE
/// tokens (XttsTokenizer) -> the GPT samples audio codes one at a time (its hidden states are the "latents") ->
/// HiFi-GAN turns the latents and the speaker's embedding into 24 kHz audio. The GPT's key/value cache is a
/// fixed-size fp16 buffer: each call writes its rows in and the graph masks rows past the fill level.
/// DirectML runs a graph fused only while its input shapes never change; one call with another shape and that session
/// runs op by op for good (24 ms a code becomes ~300). So the GPT is loaded twice: a prefix session takes each
/// sentence's opening pass (voice + text, a different length every time) and hands its cache back through the CPU
/// (~0.2 s), and a step session, its length frozen at one, makes every code after that with the cache kept on the GPU.
/// Anything wrong returns null and the caller has SAPI speak that piece (never Kokoro: {{USER_NAME}}'s call). The CPU isn't
/// a fallback: it runs ~2x slower than real time, so replies would lag behind the conversation.
/// </summary>
public sealed class XttsVoice : IDisposable
{
    readonly string _dir;
    readonly Action<string>? _log;
    readonly object _gate = new();
    readonly ManualResetEventSlim _readyEvent = new(false);
    readonly Dictionary<string, (float[] Latent, float[] Speaker)> _voices = new(StringComparer.OrdinalIgnoreCase);
    InferenceSession? _pre, _gpt, _vocoder;           // the prefix session, the one-code step session, HiFi-GAN
    Float16[] _cacheCpu = [];                          // the prefix's cache, on its way from one session to the other
    OrtMemoryInfo? _gpu;
    XttsTokenizer? _tokenizer;
    Meta _m = null!;
    float[] _textEmb = [], _textPos = [], _melEmb = [], _melPos = [];
    IDisposableReadOnlyCollection<OrtValue>? _held;   // the last step's outputs; [2] is the cache, on the GPU
    volatile bool _ready;

    /// <summary>The voice: a built-in speaker ("Maja Ruoho") or any models\xtts\speakers\&lt;name&gt;.bin. Hot-reloadable.</summary>
    public string Voice { get; set; }
    /// <summary>How freely it samples: 0.75 steady (XTTS's default), higher livelier but more slips. Hot-reloadable.</summary>
    public float Temperature { get; set; }
    /// <summary>How fast it talks: 1 as made, 1.33 a third faster. The latents are stretched or squeezed in time before
    /// HiFi-GAN (XTTS's own length_scale), so the pitch stays put. Hot-reloadable.</summary>
    public float Speed { get; set; } = 1f;
    public bool Ready => _ready;

    public XttsVoice(string modelDir, string voice, float temperature, Action<string>? log)
    {
        _dir = modelDir;
        Voice = voice;
        Temperature = temperature;
        _log = log;
    }

    /// <summary>Waits up to the timeout for the model to finish loading (it has, almost always, after startup).</summary>
    public bool WaitReady(TimeSpan timeout) => _ready || _readyEvent.Wait(timeout) && _ready;

    sealed record Meta(int Layers, int Heads, int HeadDim, int Dim, int StartText, int StopText, int StartAudio,
        int StopAudio, int AudioVocab, int MaxGen, int MaxTextTokens, int CacheLen, int SampleRate, int TopK, float TopP,
        float RepetitionPenalty);

    int _adapter;

    SessionOptions GpuOptions(bool oneCode = false)
    {
        // DirectML wants memory patterns off and sequential execution.
        var o = new SessionOptions { EnableMemoryPattern = false, ExecutionMode = ExecutionMode.ORT_SEQUENTIAL, GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL };
        if (oneCode) o.AddFreeDimensionOverrideByName("S", 1);   // every input shape fixed: DirectML fuses the graph
        o.AppendExecutionProvider_DML(_adapter);
        return o;
    }

    // ---- which GPU: DirectML numbers adapters as DXGI's EnumAdapters1 lists them, and on a laptop 0 is usually the
    // integrated one (~5x slower here than the discrete). The C# API can't pass DirectML's "high_performance"
    // preference, so pick the hardware adapter with the most dedicated memory ourselves. Raw COM vtable calls keep
    // it to a few lines (IDXGIFactory1 slot 12 = EnumAdapters1, IDXGIAdapter1 slot 10 = GetDesc1, slot 2 = Release).

    [System.Runtime.InteropServices.DllImport("dxgi.dll")]
    static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr factory);
    [System.Runtime.InteropServices.UnmanagedFunctionPointer(System.Runtime.InteropServices.CallingConvention.StdCall)]
    delegate int EnumAdapters1Fn(IntPtr self, uint index, out IntPtr adapter);
    [System.Runtime.InteropServices.UnmanagedFunctionPointer(System.Runtime.InteropServices.CallingConvention.StdCall)]
    delegate int GetDesc1Fn(IntPtr self, IntPtr desc);
    [System.Runtime.InteropServices.UnmanagedFunctionPointer(System.Runtime.InteropServices.CallingConvention.StdCall)]
    delegate uint ReleaseFn(IntPtr self);

    static T Slot<T>(IntPtr com, int slot) where T : Delegate =>
        System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer<T>(
            System.Runtime.InteropServices.Marshal.ReadIntPtr(System.Runtime.InteropServices.Marshal.ReadIntPtr(com), slot * IntPtr.Size));

    /// <summary>(DirectML adapter index, name) of the hardware GPU with the most dedicated memory; (0, "?") if unknown.</summary>
    static (int Index, string Name) PickAdapter()
    {
        var iid = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");   // IDXGIFactory1
        if (CreateDXGIFactory1(ref iid, out var factory) < 0) return (0, "?");
        var desc = System.Runtime.InteropServices.Marshal.AllocHGlobal(320);
        try
        {
            (int Index, string Name, long Memory) best = (0, "?", -1);
            var enumAdapters = Slot<EnumAdapters1Fn>(factory, 12);
            for (uint i = 0; enumAdapters(factory, i, out var adapter) >= 0; i++)
            {
                try
                {
                    if (Slot<GetDesc1Fn>(adapter, 10)(adapter, desc) < 0) continue;
                    // DXGI_ADAPTER_DESC1: Description[128] wchar, 4 uints, DedicatedVideoMemory @272, ..., Flags @304
                    var name = System.Runtime.InteropServices.Marshal.PtrToStringUni(desc)!;
                    var memory = System.Runtime.InteropServices.Marshal.ReadInt64(desc, 272);
                    var software = (System.Runtime.InteropServices.Marshal.ReadInt32(desc, 304) & 2) != 0;
                    if (!software && memory > best.Memory) best = ((int)i, name, memory);
                }
                finally { Slot<ReleaseFn>(adapter, 2)(adapter); }
            }
            return (best.Index, best.Name);
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.FreeHGlobal(desc);
            Slot<ReleaseFn>(factory, 2)(factory);
        }
    }

    /// <summary>Loads the model off the caller's thread; false (and SAPI meanwhile) if it can't.</summary>
    public Task<bool> StartAsync(TimeSpan timeout) => Task.Run(() =>
    {
        var clock = Stopwatch.StartNew();
        try
        {
            foreach (var f in new[] { "gpt.fp16.onnx", "hifigan.onnx", "xtts.json", "vocab.json" })
                if (!File.Exists(Path.Combine(_dir, f))) { _log?.Invoke($"XTTS voice unavailable: {Path.Combine(_dir, f)} not found (run tts\\export_xtts_onnx.py); SAPI speaks"); return false; }
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(_dir, "xtts.json")));
            var j = doc.RootElement;
            int I(string n) => j.GetProperty(n).GetInt32();
            _m = new Meta(I("layers"), I("heads"), I("head_dim"), I("dim"), I("start_text"), I("stop_text"), I("start_audio"),
                I("stop_audio"), I("audio_vocab"), I("max_gen"), I("max_text_tokens"), I("cache_len"), I("sample_rate"), I("top_k"),
                j.GetProperty("top_p").GetSingle(), j.GetProperty("repetition_penalty").GetSingle());
            _textEmb = ReadFloats(Path.Combine(_dir, "text_emb.bin"));
            _textPos = ReadFloats(Path.Combine(_dir, "text_pos.bin"));
            _melEmb = ReadFloats(Path.Combine(_dir, "mel_emb.bin"));
            _melPos = ReadFloats(Path.Combine(_dir, "mel_pos.bin"));
            _tokenizer = new XttsTokenizer(Path.Combine(_dir, "vocab.json"));
            string gpuName;
            (_adapter, gpuName) = PickAdapter();
            using (var o = GpuOptions()) _pre = new InferenceSession(Path.Combine(_dir, "gpt.fp16.onnx"), o);
            using (var o = GpuOptions(oneCode: true)) _gpt = new InferenceSession(Path.Combine(_dir, "gpt.fp16.onnx"), o);
            _cacheCpu = new Float16[(long)_m.Layers * 2 * _m.Heads * _m.CacheLen * _m.HeadDim];
            using (var o = GpuOptions()) _vocoder = new InferenceSession(Path.Combine(_dir, "hifigan.onnx"), o);
            _gpu = new OrtMemoryInfo("DML", OrtAllocatorType.DeviceAllocator, 0, OrtMemType.Default);
            LoadVoice(Voice);
            var warm = Stopwatch.StartNew();
            var audio = Speak("Ready.", Voice, 0.75f);   // compiles the GPU kernels now rather than on the first reply
            _ready = true;
            _readyEvent.Set();
            _log?.Invoke($"XTTS voice ready in {clock.Elapsed.TotalSeconds:0}s on {gpuName} (warm-up: {audio.Length / (double)_m.SampleRate:0.0}s of audio in {warm.Elapsed.TotalSeconds:0.0}s): {Voice}, temperature {Temperature:0.0#}, speed {Speed:0.0#}");
            return true;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"XTTS voice failed to load ({ex.GetType().Name}: {ex.Message}); SAPI speaks");
            return false;
        }
    });

    static float[] ReadFloats(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var floats = new float[bytes.Length / 4];
        Buffer.BlockCopy(bytes, 0, floats, 0, floats.Length * 4);
        return floats;
    }

    (float[] Latent, float[] Speaker) LoadVoice(string name)
    {
        lock (_voices)
        {
            if (_voices.TryGetValue(name, out var v)) return v;
            var file = Path.Combine(_dir, "speakers", name + ".bin");
            if (!File.Exists(file)) throw new FileNotFoundException($"no XTTS voice '{name}' ({file})");
            var all = ReadFloats(file);
            var latentLen = 32 * _m.Dim;
            if (all.Length != latentLen + 512) throw new InvalidDataException($"{file}: {all.Length} floats, expected {latentLen + 512}");
            v = (all[..latentLen], all[latentLen..]);
            _voices[name] = v;
            return v;
        }
    }

    /// <summary>One piece of text (a sentence or two) as 24 kHz mono samples, or null for SAPI to cover.</summary>
    public (float[] Samples, int Rate)? Generate(string text)
    {
        if (!_ready) return null;
        try
        {
            return (Speak(text, Voice, Temperature, Speed), _m.SampleRate);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"XTTS couldn't speak that ({ex.GetType().Name}: {ex.Message}); SAPI covers it");
            return null;
        }
    }

    public int SampleRate => _m?.SampleRate ?? 24000;

    /// <summary>One piece of text, streamed: emit gets each new run of 24 kHz samples as soon as HiFi-GAN has made it,
    /// while the GPT is still sampling the rest, so the first word plays about a second after the call instead of
    /// after the whole piece (a 9 s sentence took 7.5 s). buffered says how many seconds of audio are still queued to
    /// play: the windows stay small while playback is close behind and grow once it is well ahead. False when it failed
    /// before any audio came out (the caller has SAPI say the piece); a failure after that ends the piece where it got
    /// to, since the start of it has already been heard.</summary>
    public bool GenerateStreaming(string text, Action<float[]> emit, Func<double> buffered, StreamStats? stats = null)
    {
        if (!_ready) return false;
        var any = false;
        try
        {
            Speak(text, Voice, Temperature, Speed, new Streamer(this, s => { any = true; emit(s); }, buffered, stats));
            return true;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"XTTS couldn't speak that ({ex.GetType().Name}: {ex.Message}); " +
                         (any ? "the rest of it is left unsaid" : "SAPI covers it"));
            return any;
        }
    }

    /// <summary>For xtts-say --stream: streams one piece as GenerateStreaming does, then voices the same latents in one
    /// pass and returns that, so the windows' seams can be measured against unbroken audio.</summary>
    internal float[] StreamAndWhole(string text, Action<float[]> emit, Func<double> buffered, StreamStats stats)
    {
        var streamer = new Streamer(this, emit, buffered, stats);
        Speak(text, Voice, Temperature, Speed, streamer);
        lock (_gate) return streamer.VoiceWhole();
    }

    /// <summary>What one streamed piece cost, for timing it (xtts-say --stream).</summary>
    public sealed class StreamStats
    {
        public int Steps, Windows, WindowRows;
        public double PrefixSeconds, StepSeconds, VocoderSeconds, FirstAudioSeconds = -1;
        /// <summary>Over each seam's blend, the energy of the earlier window's audio over how far the later one's differs (dB).</summary>
        public double WorstSeamDb = double.PositiveInfinity;
        /// <summary>Each seam: that agreement, the tail's zero crossings a second (hiss is in the thousands), and its RMS level.</summary>
        public readonly List<(double Db, double Crossings, double Rms)> Seams = new();
    }

    /// <summary>The token ids XTTS would read for this text (for checking the tokenizer against Python's).</summary>
    public static List<int> Tokens(string modelDir, string text) =>
        new XttsTokenizer(Path.Combine(modelDir, "vocab.json")).Encode(text.Trim().ToLowerInvariant());

    /// <summary>The whole piece's samples; or, with a streamer, nothing returned: the streamer is handed the latents as they
    /// are made and voices them in windows.</summary>
    float[] Speak(string text, string voiceName, float temperature, float speed = 1f, Streamer? streamer = null)
    {
        var (latent, speaker) = LoadVoice(voiceName);
        var ids = _tokenizer!.Encode(text.Trim().ToLowerInvariant());
        if (ids.Count >= _m.MaxTextTokens) throw new ArgumentException($"{ids.Count} tokens; XTTS takes at most {_m.MaxTextTokens}");
        lock (_gate)
        {
            var clock = Stopwatch.StartNew();
            int dim = _m.Dim;
            // The prefix: the voice's 32 conditioning latents, then [START] text [STOP] (+ text positions),
            // then the start-of-audio code at audio position 0.
            var tokens = new List<int>(ids.Count + 2) { _m.StartText };
            tokens.AddRange(ids);
            tokens.Add(_m.StopText);
            int prefix = 32 + tokens.Count + 1;
            var embeds = new float[prefix * dim];
            Array.Copy(latent, embeds, 32 * dim);
            for (var t = 0; t < tokens.Count; t++)
                AddRows(embeds, (32 + t) * dim, _textEmb, tokens[t], _textPos, t, dim);
            AddRows(embeds, (prefix - 1) * dim, _melEmb, _m.StartAudio, _melPos, 0, dim);

            // HF's repetition penalty covers every id in input_ids: XTTS's placeholder prefix ids (1) and the start code.
            var seen = new HashSet<int> { 1, _m.StartAudio };
            var latents = new List<float>(dim * 256);
            var logits = new float[_m.AudioVocab];
            Prefix(embeds, prefix, latents, logits);
            streamer?.Begin(speaker, speed, clock.Elapsed.TotalSeconds);
            int filled = prefix;
            var step = new float[dim];
            for (var i = 0; i < _m.MaxGen; i++)
            {
                var code = Sample(logits, seen, temperature, Random.Shared);
                if (code == _m.StopAudio) break;
                seen.Add(code);
                AddRows(step, 0, _melEmb, code, _melPos, i + 1, dim);
                Step(step, ref filled, latents, logits);
                streamer?.Offer(latents, final: false);
            }

            if (streamer != null)
            {
                streamer.Offer(latents, final: true);
                return [];
            }
            // One latent per input code (start + each code but the stop) -> HiFi-GAN with the speaker's embedding.
            int T = latents.Count / dim;
            var lat = latents.ToArray();
            if (speed > 0 && Math.Abs(speed - 1f) > 0.001f) (lat, T) = Stretch(lat, T, dim, 1f / speed);
            return Vocode(lat, T, speaker);
        }
    }

    /// <summary>HiFi-GAN: T latents (rows of lat) and the speaker's embedding -> 24 kHz samples.</summary>
    float[] Vocode(float[] lat, int T, float[] speaker)
    {
        using var latValue = OrtValue.CreateTensorValueFromMemory(lat, new long[] { 1, T, _m.Dim });
        using var spkValue = OrtValue.CreateTensorValueFromMemory((float[])speaker.Clone(), new long[] { 1, 512, 1 });
        using var run = new RunOptions();
        using var outputs = _vocoder!.Run(run, ["latents", "speaker"], [latValue, spkValue], ["wav"]);
        return outputs[0].GetTensorDataAsSpan<float>().ToArray();
    }

    // ---- Streaming: HiFi-GAN run on overlapping windows of the latents while the GPT is still sampling. HiFi-GAN is
    // convolutional, so a stretch of audio depends only on the latents around it (about Margin either way): each
    // window starts LeftContext latents back, and its last Holdback latents are held back, unplayed, until the next
    // window has voiced them again with what follows them known. The next window is spliced in somewhere in that
    // held stretch.
    // Where a latent lands in a window's audio: the vocoder stretches the latents 4x, resamples 22050 -> 24000 Hz, then
    // upsamples 256x, all by fixed scale factors, so latent k is at sample k * SamplesPerLatent wherever the window
    // starts (a window from latent 0 matches the one-pass audio sample for sample). But a window that starts mid-piece
    // lays HiFi-GAN's frame grid 4.35 frames a latent from its own start, a fraction of a frame off the last window's,
    // and the same sound comes out with its pitch pulses moved: blended at a fixed point, the two copies agreed to only
    // -3 dB over the seam. Three things put that right, measured on the seams that can be heard (voiced and loud):
    // starting each window where its grid lines up with a whole frame (GridStart: median agreement 25 dB, but some
    // seams still near 0), sliding the new window by a few samples to match (AlignRange), and choosing the splice point
    // in the held stretch where the two copies differ least (Splice): where they agree, or the speech is quiet.
    const double SamplesPerLatent = 4 * (24000.0 / 22050.0) * 256;   // 1114.56: 46 ms of speech per latent
    const int FirstRows = 12;      // latents a reply's first sound waits for, beyond the held ones (about 0.9 s in all)
    const int MinRows = 10;        // the smallest later window, used while playback is close behind
    const int MaxRows = 48;        // the largest, once playback is well ahead (fewer windows, less voiced twice)
    const double LowWater = 0.8;   // seconds of queued audio under which a window goes out as soon as MinRows are ready
    const int LeftContext = 8;     // latents a window starts before its new ones
    const int Holdback = 10;       // latents at a window's end held back for the next window to be spliced in among
    const int Margin = 3;          // latents at a window's edge too near it to trust
    const int GridSearch = 10;     // latents a window may start earlier than LeftContext asks, to line its frame grid up
    const int AlignRange = 24;     // samples the new window may slide at a splice (the grid leaves them at most 22 apart)
    const int Crossfade = 480;     // 20 ms
    const int SpliceStep = 24;     // 1 ms between the splice points tried

    /// <summary>Takes one piece's latents as the GPT makes them, voices them window by window, and emits the audio.</summary>
    internal sealed class Streamer(XttsVoice x, Action<float[]> emit, Func<double> buffered, StreamStats? stats)
    {
        float[] _speaker = [];
        double _scale = 1;          // latents in per latent voiced: 1 / Speed
        readonly List<float> _z = new();   // the latents to voice: the GPT's, or stretched in time for Speed
        int _done;                  // latents played up to (exclusive): the held audio starts there
        float[]? _held;             // the last window's audio from _done to its end, not yet played
        int _heldTrusted;           // how much of it lies far enough from that window's end to splice in
        readonly Stopwatch _clock = Stopwatch.StartNew();
        double _lastStep;

        public void Begin(float[] speaker, float speed, double prefixSeconds)
        {
            _speaker = speaker;
            _scale = speed > 0 && Math.Abs(speed - 1f) > 0.001f ? 1.0 / speed : 1;
            if (stats != null) stats.PrefixSeconds = prefixSeconds;
            _lastStep = _clock.Elapsed.TotalSeconds;
        }

        public void Offer(List<float> latents, bool final)
        {
            int dim = x._m.Dim;
            if (stats != null && !final)
            {
                var now = _clock.Elapsed.TotalSeconds;
                stats.Steps++;
                stats.StepSeconds += now - _lastStep;
                _lastStep = now;
            }
            Extend(latents, latents.Count / dim, final);
            int have = _z.Count / dim;
            if (final)
            {
                if (have > _done) Voice(_done, have, have, final: true);
                else if (_held is { Length: > 0 } held) emit(held);
                return;
            }
            int ready = have - Holdback;   // latents whose right-hand context is known
            int fresh = ready - _done;
            bool go = _done == 0
                ? fresh >= FirstRows && buffered() < LowWater || fresh >= MaxRows
                : fresh >= MaxRows || fresh >= MinRows && buffered() < LowWater;
            if (go) Voice(_done, ready, have, final: false);
            _lastStep = _clock.Elapsed.TotalSeconds;   // a window's time is the vocoder's, not the next step's
        }

        /// <summary>Brings _z up to date with T latents: the latents themselves at Speed 1, else Stretch's rows (the same
        /// linear interpolation, one row at a time) for every row whose two source latents are already made.</summary>
        void Extend(List<float> latents, int T, bool final)
        {
            int dim = x._m.Dim;
            if (_scale == 1)
            {
                for (var i = _z.Count; i < T * dim; i++) _z.Add(latents[i]);
                return;
            }
            int total = final ? Math.Max(1, (int)Math.Floor(T * _scale)) : int.MaxValue;
            for (var row = _z.Count / dim; row < total; row++)
            {
                var src = Math.Max(0, (row + 0.5) / _scale - 0.5);
                int a = (int)src;
                if (!final && a + 1 > T - 1) break;   // its right-hand source isn't made yet
                a = Math.Min(a, T - 1);
                int b = Math.Min(a + 1, T - 1);
                var w = (float)(src - a);
                for (var c = 0; c < dim; c++) _z.Add(latents[a * dim + c] * (1 - w) + latents[b * dim + c] * w);
            }
            if (final && _z.Count > total * dim) _z.RemoveRange(total * dim, _z.Count - total * dim);
        }

        /// <summary>The window's first latent: at most `latest`, and of the GridSearch before that, the one whose frame grid
        /// falls nearest a whole frame of a window started at 0 (4.354 frames a latent: 17 latents is 74.01 frames).</summary>
        static int GridStart(int latest)
        {
            if (latest <= 0) return 0;
            int best = latest;
            double bestOff = 1;
            for (var w = latest; w >= Math.Max(0, latest - GridSearch); w--)
            {
                var frames = w * 4 * (24000.0 / 22050.0);
                var off = Math.Abs(frames - Math.Round(frames));
                if (off < bestOff - 1e-9) { bestOff = off; best = w; }
            }
            return best;
        }

        /// <summary>Where to splice the new window's audio (wav, whose sample `start` is where held starts) into the held
        /// audio: the point q in held's trusted stretch, every SpliceStep, and the slide d within AlignRange, where the two
        /// differ least over a Crossfade (summed squared difference: small where they agree, or where it is quiet).</summary>
        static (int Q, int D, int K) Splice(float[] held, int trusted, float[] wav, int start, int stop)
        {
            int k = Math.Min(Crossfade, Math.Min(held.Length, stop - start - AlignRange));
            if (k <= 0) return (0, 0, Math.Max(0, Math.Min(held.Length, stop - start)));
            int lastQ = Math.Min(Math.Min(trusted, held.Length) - k, stop - start - AlignRange - k);
            if (lastQ < 0) lastQ = 0;
            (int Q, int D) best = (0, 0);
            var bestApart = double.PositiveInfinity;
            for (var q = 0; q <= lastQ; q += SpliceStep)
                for (var d = -AlignRange; d <= AlignRange; d++)
                {
                    if (start + q + d < 0 || start + q + d + k > wav.Length) continue;
                    double apart = 0;
                    for (var i = 0; i < k && apart < bestApart; i++)
                    {
                        var diff = held[q + i] - wav[start + q + d + i];
                        apart += diff * (double)diff;
                    }
                    if (apart < bestApart) { bestApart = apart; best = (q, d); }
                }
            return (best.Q, best.D, k);
        }

        /// <summary>Every latent of the piece in one HiFi-GAN pass (for comparing against the windows).</summary>
        public float[] VoiceWhole() => x.Vocode(_z.ToArray(), _z.Count / x._m.Dim, _speaker);

        /// <summary>Voices latents [from, end) with context before them, plays what is held from the last window up to the
        /// splice, then this window's audio to latent `to`, and holds the rest back for the next window.</summary>
        void Voice(int from, int to, int end, bool final)
        {
            int dim = x._m.Dim;
            int w0 = GridStart(from - LeftContext);
            var started = _clock.Elapsed.TotalSeconds;
            var rows = end - w0;
            var wav = x.Vocode(_z.GetRange(w0 * dim, rows * dim).ToArray(), rows, _speaker);
            if (stats != null) { stats.Windows++; stats.WindowRows += rows; stats.VocoderSeconds += _clock.Elapsed.TotalSeconds - started; }
            var origin = Math.Round(w0 * SamplesPerLatent);
            int Pos(int latent) => Math.Clamp((int)(Math.Round(latent * SamplesPerLatent) - origin), 0, wav.Length);
            int start = Pos(from);
            int stop = final ? wav.Length : Pos(to);
            float[] output;
            if (_held is { } held)
            {
                var (q, d, k) = Splice(held, _heldTrusted, wav, start, stop);
                int resume = Math.Min(stop, start + q + d + k);   // this window's audio carries on from here
                output = new float[q + k + (stop - resume)];
                held.AsSpan(0, q).CopyTo(output);
                double same = 0, apart = 0;
                for (var i = 0; i < k; i++)
                {
                    float a = held[q + i], b = wav[start + q + d + i];
                    same += a * (double)a;
                    apart += (a - b) * (double)(a - b);
                    var w = (i + 0.5f) / k;
                    output[q + i] = a * (1 - w) + b * w;
                }
                wav.AsSpan(resume, stop - resume).CopyTo(output.AsSpan(q + k));
                if (stats != null && k > 0)
                {
                    var crossings = 0;
                    for (var i = 1; i < k; i++) if (held[q + i - 1] < 0 != held[q + i] < 0) crossings++;
                    var db = same > 1e-6 ? 10 * Math.Log10(same / Math.Max(apart, 1e-12)) : 99;
                    stats.Seams.Add((db, crossings / (double)k * x.SampleRate, Math.Sqrt(same / k)));
                    if (same > 1e-4) stats.WorstSeamDb = Math.Min(stats.WorstSeamDb, db);
                }
            }
            else output = wav[start..stop];
            if (final) _held = null;
            else
            {
                _held = wav[stop..];
                _heldTrusted = Math.Max(0, Pos(end - Margin) - stop);
            }
            _done = to;
            if (stats is { FirstAudioSeconds: < 0 }) stats.FirstAudioSeconds = _clock.Elapsed.TotalSeconds;
            if (output.Length > 0) emit(output);
        }
    }

    /// <summary>PyTorch's F.interpolate(mode="linear", align_corners=False, scale_factor=scale) along time, as XTTS
    /// does for its speed setting: T latents become floor(T * scale), each a blend of the two nearest.</summary>
    static (float[], int) Stretch(float[] lat, int T, int dim, float scale)
    {
        int n = Math.Max(1, (int)Math.Floor(T * scale));
        var o = new float[n * dim];
        for (var i = 0; i < n; i++)
        {
            var src = Math.Max(0f, (i + 0.5f) / scale - 0.5f);
            int a = Math.Min((int)src, T - 1), b = Math.Min(a + 1, T - 1);
            float w = src - a;
            for (var c = 0; c < dim; c++) o[i * dim + c] = lat[a * dim + c] * (1 - w) + lat[b * dim + c] * w;
        }
        return (o, n);
    }

    static void AddRows(float[] into, int at, float[] table, int row, float[] pos, int posRow, int dim)
    {
        for (var c = 0; c < dim; c++) into[at + c] = table[row * dim + c] + pos[posRow * dim + c];
    }

    long[] CacheShape => [_m.Layers, 2, _m.Heads, _m.CacheLen, _m.HeadDim];

    /// <summary>A sentence's opening pass (voice latents, text, start code) on the prefix session: the start code's
    /// latent and the first code's logits out, and its keys/values into _cacheCpu for the step session to take up.
    /// Rows past the prefix hold the last sentence's leftovers; the graph masks them until they're overwritten.</summary>
    void Prefix(float[] embeds, int S, List<float> latents, float[] logits)
    {
        _held?.Dispose();   // the last sentence's GPU cache: the next step starts from this prefix's instead
        _held = null;
        int dim = _m.Dim;
        var half = new Float16[S * dim];
        for (var i = 0; i < half.Length; i++) half[i] = (Float16)embeds[i];
        using var embValue = OrtValue.CreateTensorValueFromMemory(half, new long[] { 1, S, dim });
        using var pastValue = OrtValue.CreateTensorValueFromMemory(new long[] { 0 }, new long[] { 1 });
        using var cacheIn = OrtValue.CreateTensorValueFromMemory(_cacheCpu, CacheShape);
        using var cacheOut = OrtValue.CreateTensorValueFromMemory(_cacheCpu, CacheShape);   // same buffer: rows only get written
        using var binding = _pre!.CreateIoBinding();
        binding.BindInput("embeds", embValue);
        binding.BindInput("past_len", pastValue);
        binding.BindInput("cache", cacheIn);
        binding.BindOutputToDevice("hidden", OrtMemoryInfo.DefaultInstance);
        binding.BindOutputToDevice("logits", OrtMemoryInfo.DefaultInstance);
        binding.BindOutput("cache_out", cacheOut);
        using var run = new RunOptions();
        _pre.RunWithBinding(run, binding);
        using var outputs = binding.GetOutputValues();
        Collect(outputs, S, latents, logits);
    }

    /// <summary>One code on the step session: its embedding in, its latent appended, the next code's logits out,
    /// and its keys/values written into the GPU cache at row <paramref name="filled"/>.</summary>
    void Step(float[] embed, ref int filled, List<float> latents, float[] logits)
    {
        int dim = _m.Dim;
        var half = new Float16[dim];
        for (var i = 0; i < dim; i++) half[i] = (Float16)embed[i];
        using var embValue = OrtValue.CreateTensorValueFromMemory(half, new long[] { 1, 1, dim });
        using var pastValue = OrtValue.CreateTensorValueFromMemory(new long[] { filled }, new long[] { 1 });
        // A sentence's first step takes the prefix's cache up from the CPU; every later one, the last step's on the GPU.
        using var fromCpu = _held == null ? OrtValue.CreateTensorValueFromMemory(_cacheCpu, CacheShape) : null;
        using var binding = _gpt!.CreateIoBinding();
        binding.BindInput("embeds", embValue);
        binding.BindInput("past_len", pastValue);
        binding.BindInput("cache", _held?[2] ?? fromCpu!);
        binding.BindOutputToDevice("hidden", OrtMemoryInfo.DefaultInstance);
        binding.BindOutputToDevice("logits", OrtMemoryInfo.DefaultInstance);
        binding.BindOutputToDevice("cache_out", _gpu!);
        using var run = new RunOptions();
        _gpt.RunWithBinding(run, binding);
        var outputs = binding.GetOutputValues();
        _held?.Dispose();
        _held = outputs;
        Collect(outputs, 1, latents, logits);
        filled++;
    }

    void Collect(IReadOnlyList<OrtValue> outputs, int S, List<float> latents, float[] logits)
    {
        int dim = _m.Dim;
        var hidden = outputs[0].GetTensorDataAsSpan<Float16>();
        for (var c = (S - 1) * dim; c < S * dim; c++) latents.Add((float)hidden[c]);
        var l = outputs[1].GetTensorDataAsSpan<Float16>();
        for (var c = 0; c < logits.Length; c++) logits[c] = (float)l[c];
    }

    /// <summary>XTTS's sampling, as transformers' generate() runs it: repetition penalty, temperature, top-k, top-p.</summary>
    int Sample(float[] logits, HashSet<int> seen, float temperature, Random rng)
    {
        var n = logits.Length;
        var x = new double[n];
        for (var i = 0; i < n; i++) x[i] = logits[i];
        foreach (var s in seen)
            if (s < n) x[s] = x[s] < 0 ? x[s] * _m.RepetitionPenalty : x[s] / _m.RepetitionPenalty;
        for (var i = 0; i < n; i++) x[i] /= Math.Max(temperature, 1e-3f);
        var order = Enumerable.Range(0, n).ToArray();
        Array.Sort(order, (a, b) => x[b].CompareTo(x[a]));   // descending
        var k = Math.Min(_m.TopK, n);
        var max = x[order[0]];
        var p = new double[k];
        double sum = 0;
        for (var r = 0; r < k; r++) sum += p[r] = Math.Exp(x[order[r]] - max);
        // Top-p: HF drops a code when the mass of it and everything less likely is at most 1 - top_p; the top one stays.
        var keep = k;
        double tail = 0;
        for (var r = k - 1; r > 0; r--)
        {
            tail += p[r] / sum;
            if (tail <= 1 - _m.TopP) keep = r; else break;
        }
        double kept = 0;
        for (var r = 0; r < keep; r++) kept += p[r];
        var pick = rng.NextDouble() * kept;
        for (var r = 0; r < keep; r++)
        {
            pick -= p[r];
            if (pick <= 0) return order[r];
        }
        return order[keep - 1];
    }

    public void Dispose()
    {
        _ready = false;
        lock (_gate)
        {
            _held?.Dispose();
            _pre?.Dispose();
            _gpt?.Dispose();
            _vocoder?.Dispose();
            _gpu?.Dispose();
        }
        _readyEvent.Dispose();
    }
}
