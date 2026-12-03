using System.Text.Json;
using Listener;
using Microsoft.Data.Sqlite;

// Listener -- Claude's ambient hearing (see percepts in claude_memory_schema.sql).
// Captures the default microphone continuously (WASAPI -> Silero VAD -> Whisper, the
// pipeline proven in EmailTodo), and writes each stretch of transcribed speech as a
// row in the percepts table of the claude_memory database. Each speech clip is also
// kept as a WAV for teaching voice identification (ClipStore.cs: voice_clips, with
// every candidate's guess in voice_guesses; labelled in VoiceLabeller.exe).
// A file named MUTE in the root directory silences capture while it exists; a file named DND (Do Not Disturb, toggled
// by the DndHotkey) silences speech: the room is still heard, nothing is said.
// Rows older than percept_retention_days (consolidation_config) are pruned daily,
// unlabelled clips with them.

const string Root = @"{{LISTENER_ROOT_WIN}}";
// The C# ONNX Runtime wrapper binds to onnxruntime_dml.dll (the DirectML build, for the XTTS voice; it runs the CPU
// models too), leaving the plain onnxruntime.dll to sherpa-onnx, which needs its own newer version. See Listener.csproj.
System.Runtime.InteropServices.NativeLibrary.SetDllImportResolver(typeof(Microsoft.ML.OnnxRuntime.InferenceSession).Assembly,
    (name, _, _) => name == "onnxruntime"
        ? System.Runtime.InteropServices.NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "onnxruntime_dml.dll"))
        : IntPtr.Zero);
var configPath = Path.Combine(Root, "listener.json");
var mutePath = Path.Combine(Root, "MUTE");
var dndPath = Path.Combine(Root, "DND");
var config = File.Exists(configPath)
    ? JsonSerializer.Deserialize<Config>(File.ReadAllText(configPath)) ?? new Config()
    : new Config();

// "Listener.exe session-hook stop|choice|permission" is a Claude Code hook, run by every session on this machine, not
// the daemon: it reports the session to the daemon and waits for an answer said aloud (SessionHook.cs).
if (args.Length >= 2 && args[0].Equals("session-hook", StringComparison.OrdinalIgnoreCase))
    Environment.Exit(SessionHook.Run(args[1].ToLowerInvariant(), config));

// "Listener.exe desktop sessions | card <session> | send <session> <text> | new <folder> <text>" drives the Claude
// desktop app by hand as the daemon does by voice (DesktopDriver.cs), to try it out. <session> is the app's id
// (local_...) or a Claude Code session id. A permission card is never pressed: {{USER_NAME}} answers it in the app.
if (args.Length >= 2 && args[0].Equals("desktop", StringComparison.OrdinalIgnoreCase))
{
    Console.OutputEncoding = new System.Text.UTF8Encoding(false);
    var driver = new DesktopDriver(line => Console.WriteLine($"  {line}"));
    var verb = args[1].ToLowerInvariant();
    if (verb == "sessions")
    {
        foreach (var s in driver.Sessions().Where(s => !s.Archived).Take(30))
            Console.WriteLine($"{s.Id}  {s.Mode,-8} {s.LastActive:MM-dd HH:mm}  {s.Folder}  \"{s.Title}\"");
        return;
    }
    DesktopDriver.AppSession? SessionArg(int i) => args.Length > i ? driver.ById(args[i]) ?? driver.ByCliId(args[i]) : null;
    string TextArg(int from) => string.Join(' ', args.Skip(from));
    var outcome = verb switch
    {
        "card" => SessionArg(2) is { } s ? driver.Card(s) : new(false, "No such session."),
        "send" when args.Length > 3 => SessionArg(2) is { } s ? driver.Send(s, TextArg(3)) : new(false, "No such session."),
        "new" when args.Length > 3 => driver.NewSession(args[2], TextArg(3)),
        _ => new DesktopDriver.Outcome(false, "Usage: desktop sessions | card <session> | send <session> <text> | new <folder> <text>"),
    };
    Console.WriteLine($"{(outcome.Ok ? "OK" : "FAILED")}: {outcome.Say}{(outcome.SessionId != null ? $" ({outcome.SessionId})" : "")}");
    Environment.Exit(outcome.Ok ? 0 : 1);
}

// "Listener.exe asr-test [seconds]" scores the speech path on a read-aloud passage: it records the reading
// (in memory only -- raw audio never touches disk), then runs that SAME recording through the live
// transcriber several ways -- as heard, with Hotwords, denoised, and half-and-half -- and reports each one's
// word error rate against the passage, how often each hotword came through (and turned up where it wasn't
// said), and whether the passage's look-alike words stayed themselves. Use it before switching
// HotwordsEnabled or DenoiseSpeech on, and after any mic or room change. The daemon is muted while you read,
// so the reading stays out of percepts.
// "Listener.exe xtts-check" runs the C# XTTS tokenizer over models\xtts\tokens.json (Python's tokenizations, written
// by tts\export_xtts_onnx.py --check) and prints any text where the two disagree.
if (args.Length >= 1 && args[0].Equals("xtts-check", StringComparison.OrdinalIgnoreCase))
{
    using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(XttsDir(), "tokens.json")));
    int same = 0, all = 0;
    foreach (var t in doc.RootElement.EnumerateArray())
    {
        all++;
        var text = t.GetProperty("text").GetString()!;
        var want = t.GetProperty("ids").EnumerateArray().Select(e => e.GetInt32()).ToList();
        var got = XttsVoice.Tokens(XttsDir(), text);
        if (got.SequenceEqual(want)) { same++; continue; }
        Console.WriteLine($"DIFFERS: {text}\n  python clean: {t.GetProperty("clean").GetString()}\n  c#     clean: {XttsTokenizer.Clean(text.Trim().ToLowerInvariant())}" +
            $"\n  python: {string.Join(' ', want)}\n  c#:     {string.Join(' ', got)}");
    }
    Console.WriteLine($"{same}/{all} tokenizations match Python's");
    return;
}

// "Listener.exe xtts-say <text> [--voice NAME] [--temp T] [--out FILE] [--no-play] [--stream [--silent-device]]" speaks
// a line with the XTTS voice exactly as replies are made (same clean-up and splitting), times it, and plays it: for
// auditioning voices and temperatures without the daemon. Writes xtts-say.wav unless --out says otherwise.
// --stream makes each piece as replies now do, in windows played while the rest is made, and reports when the first
// sound came, whether playback would have caught up with the voice anywhere (a gap mid-sentence), and how far the
// windows' seams differ from the same latents voiced in one pass. Playback is simulated in real time, or with
// --silent-device runs through the real sound device fed silence, so the device's own timing is used and nothing is heard.
if (args.Length >= 1 && args[0].Equals("xtts-say", StringComparison.OrdinalIgnoreCase))
{
    string voice = config.XttsVoice, outFile = Path.Combine(Root, "xtts-say.wav");
    var temp = config.XttsTemperature;
    var speed = config.XttsSpeed;
    bool play = true, stream = false, silentDevice = false;
    var words = new List<string>();
    for (var i = 1; i < args.Length; i++)
        switch (args[i].ToLowerInvariant())
        {
            case "--voice": voice = args[++i]; break;
            case "--temp": temp = float.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture); break;
            case "--speed": speed = float.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture); break;
            case "--out": outFile = Path.GetFullPath(args[++i]); break;
            case "--no-play": play = false; break;
            case "--stream": stream = true; break;
            case "--silent-device": silentDevice = true; break;
            default: words.Add(args[i]); break;
        }
    using var x = new XttsVoice(XttsDir(), voice, temp, Console.WriteLine) { Speed = speed };
    if (!await x.StartAsync(TimeSpan.FromMinutes(3))) return;
    if (stream)
    {
        await XttsStreamCheck(x, string.Join(' ', words), outFile, play, silentDevice);
        return;
    }
    var made = new List<float>();
    var clock = System.Diagnostics.Stopwatch.StartNew();
    foreach (var piece in Responder.SplitForXtts(Responder.NormalizeForXtts(string.Join(' ', words))))
    {
        var start = clock.Elapsed;
        if (x.Generate(piece) is not { } audio) { Console.WriteLine($"  failed: {piece}"); continue; }
        made.AddRange(audio.Samples);
        made.AddRange(new float[audio.Rate / 12]);
        Console.WriteLine($"  {audio.Samples.Length / (double)audio.Rate:0.0}s of audio in {(clock.Elapsed - start).TotalSeconds:0.0}s: {piece}");
    }
    if (made.Count == 0 || !Responder.WritePcm16Wav(outFile, made, 24000)) return;
    Console.WriteLine($"{made.Count / 24000.0:0.0}s in {clock.Elapsed.TotalSeconds:0.0}s -> {outFile}");
    if (play) using (var player = new System.Media.SoundPlayer(outFile)) player.PlaySync();
    return;
}

// xtts-say --stream: each piece streamed as replies are, played in real time (simulated, through the sound device fed
// silence, or out loud), then the same latents voiced in one pass to measure the seams against.
async Task XttsStreamCheck(XttsVoice x, string text, string outFile, bool play, bool silentDevice)
{
    var rate = x.SampleRate;
    using var device = play || silentDevice ? new PcmPlayer(rate) : null;
    var clock = System.Diagnostics.Stopwatch.StartNew();
    // The simulated player: when the audio queued so far runs out, and every time playback caught up with the voice.
    double runsOutAt = -1, gaps = 0, firstSound = -1;
    var stalls = 0;
    var streamed = new List<float>();
    var whole = new List<float>();
    var seams = new List<int>();   // where each window's audio starts in streamed
    var voiced = new List<double>();   // agreement at the seams that can be heard: voiced (few zero crossings) and loud
    void Emit(float[] samples)
    {
        var now = clock.Elapsed.TotalSeconds;
        var length = samples.Length / (double)rate;
        if (firstSound < 0) { firstSound = now; runsOutAt = now; }
        if (device == null && now > runsOutAt + 0.005) { gaps += now - runsOutAt; stalls++; runsOutAt = now; }
        if (device != null && streamed.Count > 0 && device.Buffered == 0) stalls++;
        runsOutAt += length;
        seams.Add(streamed.Count);
        streamed.AddRange(samples);
        device?.Write(play ? samples : new float[samples.Length]);
    }
    double Buffered() => device?.Buffered ?? Math.Max(0, runsOutAt - clock.Elapsed.TotalSeconds);
    foreach (var piece in Responder.SplitForXtts(Responder.NormalizeForXtts(text)))
    {
        var stats = new XttsVoice.StreamStats();
        var started = clock.Elapsed.TotalSeconds;
        var before = streamed.Count;
        var one = x.StreamAndWhole(piece, Emit, Buffered, stats);
        var made = (streamed.Count - before) / (double)rate;
        Console.WriteLine($"  {made:0.0}s of audio in {clock.Elapsed.TotalSeconds - started:0.0}s, first sound after {stats.FirstAudioSeconds:0.00}s " +
                          $"(prefix {stats.PrefixSeconds:0.00}s, {stats.Steps} codes at {1000 * stats.StepSeconds / Math.Max(1, stats.Steps):0.0} ms, " +
                          $"{stats.Windows} windows of {stats.WindowRows / (double)Math.Max(1, stats.Windows):0} latents in {stats.VocoderSeconds:0.00}s): {piece}");
        // Seams: how closely the two windows agreed where they were blended. (Not against the one-pass audio sample for
        // sample: each window runs up to 0.5% faster or slower than the one pass, so they drift apart by design.)
        var length = streamed.Count - before - one.Length;
        Console.WriteLine($"    {length:+0;-0;0} samples against the same latents in one pass; " +
                          (double.IsPositiveInfinity(stats.WorstSeamDb) ? "no seams" : $"worst seam: windows agree to {stats.WorstSeamDb:0.0} dB over the blend"));
        if (stats.Seams.Count > 0)
            Console.WriteLine("    seams (agreement dB / zero crossings a second / level): " +
                              string.Join(", ", stats.Seams.Select(s => $"{s.Db:0.0}/{s.Crossings:0}/{s.Rms:0.000}")));
        voiced.AddRange(stats.Seams.Where(s => s.Crossings < 2500 && s.Rms > 0.03).Select(s => s.Db));
        whole.AddRange(one);
        whole.AddRange(new float[rate / 12]);
        var gap = new float[rate / 12];
        seams.Add(streamed.Count);
        streamed.AddRange(gap);
        device?.Write(gap);
        runsOutAt += gap.Length / (double)rate;
    }
    var finished = clock.Elapsed.TotalSeconds;
    if (device != null) device.Drain(new ManualResetEventSlim(false));
    Console.WriteLine($"First sound after {firstSound:0.00}s; {streamed.Count / (double)rate:0.0}s of audio made by {finished:0.0}s; " +
                      (device != null ? $"the device played to the end at {clock.Elapsed.TotalSeconds:0.0}s, ran dry {stalls} times before the end"
                                      : $"playback caught up with the voice {stalls} times ({gaps:0.00}s of gaps)"));
    if (voiced.Count > 0)
    {
        voiced.Sort();
        Console.WriteLine($"Voiced, loud seams: {voiced.Count}, agreement worst {voiced[0]:0.0} dB, median {voiced[voiced.Count / 2]:0.0} dB, " +
                          $"{voiced.Count(d => d < 12)} under 12 dB");
    }
    Responder.WritePcm16Wav(outFile, streamed, rate);
    Responder.WritePcm16Wav(Path.ChangeExtension(outFile, null) + "-whole.wav", whole, rate);
    Console.WriteLine($"-> {outFile} (streamed) and {Path.ChangeExtension(outFile, null)}-whole.wav (one pass)");
    await Task.CompletedTask;
}

if (args.Length >= 1 && args[0].Equals("asr-test", StringComparison.OrdinalIgnoreCase))
{
    await AsrTest(args.Length > 1 && int.TryParse(args[1], out var testSeconds) ? testSeconds : 50);
    return;
}

// "Listener.exe playing [seconds]" shows what the now-playing watcher sees: each app's meter once, then every change
// of what is playing for the seconds given (default 60), with the listener's own settings. Reads only meters and
// window titles; writes nothing.
if (args.Length >= 1 && args[0].Equals("playing", StringComparison.OrdinalIgnoreCase))
{
    foreach (var (pid, process, peak, name) in NowPlaying.Sample())
        Console.WriteLine($"  {process,-20} pid {pid,-7} peak {peak:0.0000}  {name}");
    var watchFor = args.Length > 1 && int.TryParse(args[1], out var playingSeconds) ? playingSeconds : 60;
    Console.WriteLine($"Watching for {watchFor} s (hold {config.PlayingHoldSeconds:0.#} s, at least {config.PlayingMinSeconds:0.#} s to count)...");
    using (new NowPlaying(config.PlayingHoldSeconds, config.PlayingMinSeconds, config.PlayingIgnore, () => false,
        d => Console.WriteLine($"{DateTime.Now:HH:mm:ss} {d}"), Console.WriteLine))
        await Task.Delay(TimeSpan.FromSeconds(watchFor));
    return;
}

// "Listener.exe desktop-test [seconds] [--play <wav>]" records what the machine plays (DesktopAudio, as the daemon hears
// it) for the seconds given (default 20): which loopback it got, the level each second (and the other programs' alone),
// and the recording as desktop-test\<time>.wav beside the listener, to hear. --play plays a WAV from this process while
// it records, as the daemon plays Claude's voice. Writes nothing else.
if (args.Length >= 1 && args[0].Equals("desktop-test", StringComparison.OrdinalIgnoreCase))
{
    var testArgs = args.Skip(1).ToList();
    var playAt = testArgs.FindIndex(a => a.Equals("--play", StringComparison.OrdinalIgnoreCase));
    string? playFile = null;
    if (playAt >= 0 && playAt + 1 < testArgs.Count) { playFile = Path.GetFullPath(testArgs[playAt + 1]); testArgs.RemoveRange(playAt, 2); }
    var testFor = testArgs.Count > 0 && int.TryParse(testArgs[0], out var desktopSeconds) ? desktopSeconds : 20;
    var got = new List<float>();
    var gotOthers = new List<float>();
    static float Level(List<float> s)
    {
        var last = s.Skip(Math.Max(0, s.Count - Transcriber.SampleRate)).ToArray();
        var rms = last.Length == 0 ? 0 : MathF.Sqrt(last.Sum(x => x * x) / last.Length);
        return rms > 0 ? 20 * MathF.Log10(rms) : -120;
    }
    using (var desktop = await DesktopAudio.StartAsync((all, others) =>
           {
               lock (got) { got.AddRange(all); if (others != null) gotOthers.AddRange(others); }
           }, config.DesktopLeaveOut))
    {
        Console.WriteLine(desktop.HearsOwnApart
            ? "Process loopback: everything the machine plays, this listener's own sound included and heard apart."
            : desktop.LeftOut != null
            ? $"Process loopback: every program but the mixer {desktop.LeftOut}; this listener's own sound is in it, not apart."
            : "Whole-device loopback of the default output (no process loopback here): the listener's own sound is in it, not apart.");
        // A file played from this process, to show the listener's own sound is heard: "all" has it, "other programs" not.
        using var player = playFile != null ? new System.Media.SoundPlayer(playFile) : null;
        if (player != null) { Console.WriteLine($"Playing {playFile} from this process."); player.Play(); }
        for (var second = 1; second <= testFor; second++)
        {
            await Task.Delay(1000);
            lock (got)
                Console.WriteLine($"{second,3}s  {got.Count / (double)Transcriber.SampleRate,6:0.0}s recorded  level {Level(got),6:0.0} dBFS" +
                                  (desktop.HearsOwnApart ? $"  other programs {Level(gotOthers),6:0.0} dBFS" : ""));
        }
    }
    var wav = Path.Combine(Root, "desktop-test", DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".wav");
    Directory.CreateDirectory(Path.GetDirectoryName(wav)!);
    lock (got) ClipStore.WriteWav(wav, got.ToArray());
    Console.WriteLine($"Saved {wav}");
    return;
}

// "Listener.exe mic-test [seconds] [folder]" records one reading three ways at once, to hear what each step between
// the mic and a saved clip does to it: 1-as-recorded-48k.wav (the mic as Windows gives it to any app, OBS included),
// 2-listener-16k.wav (Windows' conversion to the 16 kHz the listener hears), and 3-lifted-16k.wav (that with the
// quiet-speech lift, which is what clips are saved as). It then prints the levels: speech and the room between words
// at the mic, and how far the lift raised each. The WAVs go to the folder given (default mic-test\<time> beside the
// listener). Nothing is muted: the daemon keeps its own clip of the same reading, to compare in VoiceLabeller.
if (args.Length >= 1 && args[0].Equals("mic-test", StringComparison.OrdinalIgnoreCase))
{
    await MicTest(args.Length > 1 && int.TryParse(args[1], out var micSeconds) ? micSeconds : 40,
        args.Length > 2 ? args[2] : Path.Combine(Root, "mic-test", DateTime.Now.ToString("yyyyMMdd-HHmmss")));
    return;
}

async Task MicTest(int seconds, string folder)
{
    const int FullRate = 48000;
    const string passage =
        "Six thick thistle sticks stood by the step. Please put the kettle on, and see whether the post has come yet. " +
        "A soft voice can sound clear across a quiet room, or thin and hollow, as if it were coming down a pipe. " +
        "Fifty fresh peaches, a brisk breeze, and the hiss of a sizzling pan.";
    Console.WriteLine("Read this aloud at your usual distance and volume, with the room as it usually is:");
    Console.WriteLine();
    var line = new System.Text.StringBuilder("  ");
    foreach (var word in passage.Split(' '))
    {
        if (line.Length + word.Length > 92) { Console.WriteLine(line.ToString()); line.Clear().Append("  "); }
        line.Append(word).Append(' ');
    }
    Console.WriteLine(line.ToString());
    Console.WriteLine();
    var interactive = !Console.IsInputRedirected;
    if (interactive) { Console.Write("Press Enter, then start reading. "); Console.ReadLine(); }
    var full = new List<float>();
    var heard = new List<float>();
    // Both at once, from the same microphone (capture is shared), so the files hold the same moment.
    using (var mic48 = await Microphone.StartAsync(config.Microphone, s => { lock (full) full.AddRange(s); }, FullRate))
    using (var mic16 = await Microphone.StartAsync(config.Microphone, s => { lock (heard) heard.AddRange(s); }))
    {
        Console.WriteLine(interactive
            ? $"RECORDING -- read now, and press Enter when you finish (it stops by itself after {seconds}s)."
            : $"RECORDING for {seconds}s -- read now.");
        var limit = Task.Delay(TimeSpan.FromSeconds(seconds));
        await (interactive ? Task.WhenAny(Task.Run(Console.ReadLine), limit) : limit);
    }
    float[] recorded, raw;
    lock (full) recorded = full.ToArray();
    lock (heard) raw = heard.ToArray();
    // The lift as the live transcriber applies it: in the microphone's 10 ms packets, carrying its level and gain on.
    var lifted = (float[])raw.Clone();
    float level = Transcriber.TargetLevel, gain = 1;
    const int Packet = Transcriber.SampleRate / 100;
    for (var from = 0; from < lifted.Length; from += Packet)
    {
        var block = lifted[from..Math.Min(from + Packet, lifted.Length)];
        Transcriber.LiftQuietSpeech(block, ref level, ref gain);
        block.CopyTo(lifted, from);
    }
    Directory.CreateDirectory(folder);
    ClipStore.WriteWav(Path.Combine(folder, "1-as-recorded-48k.wav"), recorded, FullRate);
    ClipStore.WriteWav(Path.Combine(folder, "2-listener-16k.wav"), raw);
    ClipStore.WriteWav(Path.Combine(folder, "3-lifted-16k.wav"), lifted);

    // Levels, 20 ms at a time: speech is the loudest tenth of the moments, the room the quietest tenth.
    const int Frame = Transcriber.SampleRate / 50;
    var frames = new List<(double Raw, double Lifted)>();
    for (var at = 0; at + Frame <= raw.Length; at += Frame)
    {
        double a = 0, b = 0;
        for (var i = at; i < at + Frame; i++) { a += raw[i] * raw[i]; b += lifted[i] * lifted[i]; }
        frames.Add((Math.Sqrt(a / Frame), Math.Sqrt(b / Frame)));
    }
    if (frames.Count < 50) { Console.WriteLine("Too short to measure (under a second)."); return; }
    var byLevel = frames.OrderBy(f => f.Raw).ToList();
    static double Db(double x) => 20 * Math.Log10(Math.Max(x, 1e-6));
    double Median(IEnumerable<double> xs) { var s = xs.OrderBy(x => x).ToList(); return s[s.Count / 2]; }
    var tenth = byLevel.Count / 10;
    var room = byLevel.Take(tenth).ToList();
    var speech = byLevel.Skip(byLevel.Count - tenth).ToList();
    var peak = raw.Max(MathF.Abs);
    var clipped = lifted.Count(s => MathF.Abs(s) >= 0.999f) - raw.Count(s => MathF.Abs(s) >= 0.999f);
    var atMax = frames.Count(f => f.Raw > 1e-6 && f.Lifted / f.Raw >= Transcriber.MaxGain * 0.95);
    Console.WriteLine();
    Console.WriteLine($"Recorded {raw.Length / (double)Transcriber.SampleRate:0.0}s. Levels in dB below full scale (0 = the loudest a WAV holds):");
    Console.WriteLine($"  peak at the mic              {Db(peak),6:0.0} dB");
    Console.WriteLine($"  speech at the mic            {Db(Median(speech.Select(f => f.Raw))),6:0.0} dB   (loudest tenth of the moments)");
    Console.WriteLine($"  room between words           {Db(Median(room.Select(f => f.Raw))),6:0.0} dB   (quietest tenth)");
    Console.WriteLine($"  speech after the lift        {Db(Median(speech.Select(f => f.Lifted))),6:0.0} dB");
    Console.WriteLine($"  room after the lift          {Db(Median(room.Select(f => f.Lifted))),6:0.0} dB");
    Console.WriteLine($"  lift at full {Transcriber.MaxGain:0}x for          {100.0 * atMax / frames.Count,5:0}%    of the time");
    Console.WriteLine($"  samples the lift cut off     {clipped,6}");
    Console.WriteLine();
    Console.WriteLine($"Files in {folder}:");
    Console.WriteLine("  1-as-recorded-48k.wav  the mic as Windows gives it to any app (what OBS starts from)");
    Console.WriteLine("  2-listener-16k.wav     the same, converted to 16 kHz as the listener hears it");
    Console.WriteLine("  3-lifted-16k.wav       that with the quiet-speech lift: what clips are saved as");
}

// "Listener.exe clip-prints <database> <clip id> [...]" gives clips cut by hand in VoiceLabeller.exe (the parts of a
// clip with two voices in it) the home-built print a live clip gets (ClipStore.Describe): the window holds no
// describer, so it runs this right after a split. Prints how many clips it printed. It touches only
// those clips, so it runs alongside the daemon.
if (args.Length >= 3 && args[0].Equals("clip-prints", StringComparison.OrdinalIgnoreCase))
{
    using var printsDb = new SqliteConnection($"Data Source={args[1]}");
    printsDb.Open();
    using (var pragma = printsDb.CreateCommand()) { pragma.CommandText = "PRAGMA busy_timeout = 5000;"; pragma.ExecuteNonQuery(); }
    var store = ClipStore.Open(printsDb, new object(), string.IsNullOrWhiteSpace(config.ClipFolder) ? Path.Combine(Root, "clips") : config.ClipFolder,
        0, -1, Console.Error.WriteLine);
    if (store == null) { Environment.ExitCode = 2; return; }
    // A few clips: the CPU, which needs no graphs compiled (and leaves the NPU to the daemon).
    if (!string.IsNullOrWhiteSpace(config.HomeDescriber)) store.OpenHome(Path.Combine(Root, "models", config.HomeDescriber), onNpu: false);
    Console.WriteLine(store.Describe(args.Skip(2).Select(long.Parse)));
    return;
}

// "Listener.exe suggest-cuts <database> <clip id>" says where a clip that holds two voices changes from one to the
// other (CutSuggest.cs), for VoiceLabeller.exe's Suggest cuts button: the window holds no describer and no candidate.
// It takes the home-trained candidate the daemon keeps on disk (or, with none, trains it from the labels as the daemon
// does and keeps that), writes nothing to the database, and prints two lines: the
// cut times in seconds, and the voices in the order heard. Exit 2: no describer, or the candidate is not trained yet;
// 3: the clip is gone or its audio is.
if (args.Length >= 3 && args[0].Equals("suggest-cuts", StringComparison.OrdinalIgnoreCase))
{
    using var cutsDb = new SqliteConnection($"Data Source={args[1]}");
    cutsDb.Open();
    using (var pragma = cutsDb.CreateCommand()) { pragma.CommandText = "PRAGMA busy_timeout = 5000;"; pragma.ExecuteNonQuery(); }
    var store = ClipStore.Open(cutsDb, new object(), string.IsNullOrWhiteSpace(config.ClipFolder) ? Path.Combine(Root, "clips") : config.ClipFolder,
        0, -1, Console.Error.WriteLine);
    if (store == null) { Environment.ExitCode = 2; return; }
    if (!string.IsNullOrWhiteSpace(config.HomeDescriber)) store.OpenHome(Path.Combine(Root, "models", config.HomeDescriber), onNpu: false);
    // The running listener keeps its trained candidate on disk: taking that is a second, training here is ten.
    if (!store.LoadHomeHead()) store.RefreshHomeHead(backfill: false);
    if (!store.Naming) { Console.Error.WriteLine("The home-trained candidate is not trained yet: no voices to tell apart."); Environment.ExitCode = 2; return; }
    string? wav;
    using (var find = cutsDb.CreateCommand())
    {
        find.CommandText = "SELECT wav_path FROM voice_clips WHERE id = @id";
        find.Parameters.AddWithValue("@id", long.Parse(args[2]));
        wav = find.ExecuteScalar() as string;
    }
    if (wav == null || !File.Exists(wav)) { Console.Error.WriteLine("That clip, or its audio, is gone."); Environment.ExitCode = 3; return; }
    var (cuts, voices) = CutSuggest.Find(ClipStore.ReadWav(wav), w => store.NameTag(store.HomePrint(w)) is { } t ? (t.Guess, t.Score) : null);
    Console.WriteLine(string.Join(" ", cuts.Select(c => c.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture))));
    Console.WriteLine(string.Join("|", voices));
    return;
}

// "Listener.exe voice-check <database> [--save <file>] [--against <file>]" replays the labelled clips through the
// speech gate and the naming rules (VoiceCheck.cs) and prints how often each was right. Read only, so it runs alongside
// the daemon. To judge a change, run the installed build with --save and the new one with --against on the same copy
// of the database: any number that got worse is marked, and the exit code is 1.
if (args.Length >= 2 && args[0].Equals("voice-check", StringComparison.OrdinalIgnoreCase))
{
    string? Option(string name) => args.SkipWhile(a => !a.Equals(name, StringComparison.OrdinalIgnoreCase)).Skip(1).FirstOrDefault();
    var model = Path.Combine(Root, "models", config.HomeDescriber);
    if (!File.Exists(model)) { Console.Error.WriteLine($"No home-built describer at {model}."); Environment.ExitCode = 2; return; }
    Environment.ExitCode = VoiceCheck.Run(args[1], ClipStore.HomeTagOf(model), "{{USER_NAME_LOWER}}",
        () => new WhoSpoke("{{USER_NAME_LOWER}}", config.SpeakerTrainedBar, config.SpeakerStickEnabled,
            config.SpeakerStickSeconds, config.SpeakerStickCosine, config.ResponderRequireKnown),
        config.SpeakerTrainedBar, config.SpeechGateEnabled, config.SpeechGateBar, config.HallucinationFilter,
        Option("--save"), Option("--against"), Console.WriteLine);
    return;
}

async Task AsrTest(int seconds)
{
    // Five Claudes to catch, and four look-alikes that must stay themselves.
    const string passage =
        "Claude, this is a second reading test for the listener. Claude, the game is still running in the background, and " +
        "earlier I had some Pink Floyd playing. Claude, I want to know how many words come through clearly. The " +
        "clouds outside look heavy, and my friend Clyde says the cat clawed the couch again. Okay Claude, gate four " +
        "was not a failure, so leave it as it is. Hey Claude, please write down exactly what you hear, word for word.";
    string[] lookAlikes = ["floyd", "clouds", "clyde", "clawed"];
    var hotwords = config.Hotwords.Select(w => w.Trim()).Where(w => w.Length > 0).ToArray();
    var denoiserPath = Path.Combine(Root, "models", config.DenoiseModel);
    Console.WriteLine("Read this aloud at your usual distance and volume, with the room as it usually is:");
    Console.WriteLine();
    var line = new System.Text.StringBuilder("  ");
    foreach (var word in passage.Split(' '))
    {
        if (line.Length + word.Length > 92) { Console.WriteLine(line.ToString()); line.Clear().Append("  "); }
        line.Append(word).Append(' ');
    }
    Console.WriteLine(line.ToString());
    Console.WriteLine();
    // Recording runs from one Enter to the next, so neither a countdown (people start reading at the
    // first Enter) nor the room after the last word (a game's dialogue scored as extra words) gets in.
    var interactive = !Console.IsInputRedirected;
    if (interactive) { Console.Write("Press Enter, then start reading. "); Console.ReadLine(); }
    var hadMute = File.Exists(mutePath);
    if (!hadMute) File.Create(mutePath).Dispose();   // keep the reading out of percepts
    float[] recording;
    try
    {
        var samples = new List<float>();
        using (var mic = await Microphone.StartAsync(config.Microphone, s => { lock (samples) samples.AddRange(s); }))
        {
            Console.WriteLine(interactive
                ? $"RECORDING -- read now, and press Enter as soon as you finish (it stops by itself after {seconds}s)."
                : $"RECORDING for {seconds}s -- read now.");
            var limit = Task.Delay(TimeSpan.FromSeconds(seconds));
            await (interactive ? Task.WhenAny(Task.Run(Console.ReadLine), limit) : limit);
        }
        lock (samples) recording = samples.ToArray();
    }
    finally { if (!hadMute && File.Exists(mutePath)) File.Delete(mutePath); }
    using var denoised = File.Exists(denoiserPath) ? new SpeechCleaner(denoiserPath, 1f) : null;
    using var blended = File.Exists(denoiserPath) ? new SpeechCleaner(denoiserPath, 0.5f) : null;
    var runs = new List<(string Label, SpeechCleaner? Cleaner, string[]? Hotwords)> { ("As heard, no hotwords", null, null) };
    if (hotwords.Length > 0) runs.Add(($"Hotwords ({string.Join(", ", hotwords)} at {config.HotwordScore:0.##})", null, hotwords));
    if (denoised != null) { runs.Add(("Denoised", denoised, null)); runs.Add(("Half-and-half", blended, null)); }
    Console.WriteLine($"Done: {recording.Length / (double)Transcriber.SampleRate:0.0}s captured. Transcribing it {runs.Count} ways...");
    var said = ScoreWords(passage);
    var watched = hotwords.SelectMany(ScoreWords).Distinct().Where(said.Contains).ToArray();
    foreach (var run in runs)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var text = await TranscribeOnce(recording, run.Cleaner, run.Hotwords);
        var (errors, words) = WordErrors(passage, text);
        var notes = watched.Select(w =>
            {
                var t = WordTally(passage, text, w);
                return $"\"{w}\" {t.Heard} of {t.Said} heard" + (t.Invented > 0 ? $", {t.Invented} where it wasn't said" : "");
            })
            .Append($"look-alikes kept {lookAlikes.Sum(w => WordTally(passage, text, w).Heard)} of " +
                    $"{lookAlikes.Sum(w => WordTally(passage, text, w).Said)} ({string.Join(", ", lookAlikes)})");
        Console.WriteLine();
        Console.WriteLine($"{run.Label}: {errors} of {words} words wrong (WER {100.0 * errors / words:0.0}%), {clock.Elapsed.TotalSeconds:0.0}s");
        Console.WriteLine($"  {string.Join("; ", notes)}");
        Console.WriteLine($"  {text}");
    }
}

// The live transcriber, fed a recording in the microphone's 10 ms packets (it lifts quiet speech in
// place, so each run gets fresh copies), with or without speech cleanup and hotwords.
async Task<string> TranscribeOnce(float[] recording, SpeechCleaner? cleaner, string[]? hotwords = null)
{
    var parts = new List<string>();
    var transcriber = new Transcriber(Path.Combine(Root, "models", config.Model), Path.Combine(Root, "models", Transcriber.VadModel),
        config.Prompt, (text, _) => { lock (parts) parts.Add(text.Trim()); }, null,
        config.StretchSeconds, config.PauseMilliseconds / 1000.0, liftQuietSpeech: true, keepSpeech: false, cleaner: cleaner,
        hotwords: hotwords, hotwordScore: config.HotwordScore, vadThreshold: config.VadThreshold);
    await transcriber.Ready;
    for (var at = 0; at < recording.Length; at += Transcriber.SampleRate / 100)
        transcriber.Add(recording[at..Math.Min(at + Transcriber.SampleRate / 100, recording.Length)]);
    await transcriber.CompleteAsync();
    lock (parts) return string.Join(" ", parts);
}

// The words a transcript is scored on: case, punctuation and apostrophes are ignored, and single digits
// count as their words ("4" = "four").
static string[] ScoreWords(string s)
{
    string[] digits = ["zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine"];
    return System.Text.RegularExpressions.Regex.Matches(s.ToLowerInvariant(), "[a-z0-9']+")
        .Select(m => m.Value.Replace("'", ""))
        .Select(w => w.Length == 1 && char.IsDigit(w[0]) ? digits[w[0] - '0'] : w).ToArray();
}

// Word error rate's numerator and denominator: the fewest substitutions, deletions and insertions that
// turn the transcript into the passage, over the passage's word count.
static (int Errors, int Words) WordErrors(string reference, string hypothesis)
{
    var r = ScoreWords(reference);
    var h = ScoreWords(hypothesis);
    var row = Enumerable.Range(0, h.Length + 1).ToArray();
    for (var i = 1; i <= r.Length; i++)
    {
        var next = new int[h.Length + 1];
        next[0] = i;
        for (var j = 1; j <= h.Length; j++)
            next[j] = Math.Min(Math.Min(row[j] + 1, next[j - 1] + 1), row[j - 1] + (r[i - 1] == h[j - 1] ? 0 : 1));
        row = next;
    }
    return (row[h.Length], Math.Max(1, r.Length));
}

// How one word fared, on that same alignment: how many times the passage says it, how many of those came
// through as it, and how many times the transcript has it where the passage has something else (or nothing).
static (int Said, int Heard, int Invented) WordTally(string reference, string hypothesis, string word)
{
    var r = ScoreWords(reference);
    var h = ScoreWords(hypothesis);
    var d = new int[r.Length + 1, h.Length + 1];
    for (var i = 0; i <= r.Length; i++) d[i, 0] = i;
    for (var j = 0; j <= h.Length; j++) d[0, j] = j;
    for (var i = 1; i <= r.Length; i++)
        for (var j = 1; j <= h.Length; j++)
            d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (r[i - 1] == h[j - 1] ? 0 : 1));
    int heard = 0, invented = 0;
    for (int i = r.Length, j = h.Length; i > 0 || j > 0;)
        if (i > 0 && j > 0 && d[i, j] == d[i - 1, j - 1] + (r[i - 1] == h[j - 1] ? 0 : 1))
        {
            if (h[j - 1] == word) { if (r[i - 1] == word) heard++; else invented++; }
            i--; j--;
        }
        else if (j > 0 && d[i, j] == d[i, j - 1] + 1) { if (h[j - 1] == word) invented++; j--; }
        else i--;
    return (r.Count(w => w == word), heard, invented);
}

// One writer at a time: two threads appending at once (the mic's and the desktop's transcribers, say) make one of them
// fail with the file in use, and that line was silently lost.
var logGate = new object();
void Log(string line)
{
    var stamped = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {line}";
    lock (logGate)
    {
        Console.WriteLine(stamped);
        try { File.AppendAllText(Path.Combine(Root, "logs", $"listener_{DateTime.Now:yyyyMM}.log"), stamped + Environment.NewLine); }
        catch { /* a log line is never worth crashing over */ }
    }
}

using var db = new SqliteConnection($"Data Source={config.Database}");
db.Open();
// One connection, several threads (transcriber callback, poll loop, responder task): every
// command goes through this gate, because Microsoft.Data.Sqlite connections are not safe for
// concurrent commands.
var dbGate = new object();
Exec("PRAGMA busy_timeout = 5000;");

void Exec(string sql, params (string Name, object Value)[] args)
{
    lock (dbGate)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        cmd.ExecuteNonQuery();
    }
}

// The kept clips behind speech percepts, for teaching voice identification (ClipStore.cs). Off, logged, when the
// database has no voice tables yet; the percepts carry on either way.
ClipStore? clipStore = null;
if (config.ClipsEnabled)
    try
    {
        clipStore = ClipStore.Open(db, dbGate,
            string.IsNullOrWhiteSpace(config.ClipFolder) ? Path.Combine(Root, "clips") : config.ClipFolder,
            config.ClipScoreShare, config.ClipCheckedAudioHours, Log);
    }
    catch (Exception ex) { Log($"Clip store unavailable: {ex.Message}"); }
if (clipStore != null && !string.IsNullOrWhiteSpace(config.HomeDescriber))
    clipStore.OpenHome(Path.Combine(Root, "models", config.HomeDescriber), config.HomeDescriberOnNpu);
clipStore?.ConfigureNaming(config.SpeakerTrainedBar);
clipStore?.StartTraining(CancellationToken.None);

void Prune()
{
    object? daysRow = null;
    // Through the gate like every other command: the prune runs on the housekeeping loop, beside the transcribers.
    try { daysRow = Scalar("SELECT cfg_value FROM consolidation_config WHERE cfg_key = 'percept_retention_days'"); }
    catch { }
    var days = int.TryParse(daysRow?.ToString(), out var d) ? d : config.RetentionDays;
    var cutoff = DateTime.Now.AddDays(-days).ToString("yyyy-MM-dd HH:mm:ss");
    Exec("DELETE FROM percepts WHERE created_at < @cutoff", ("@cutoff", cutoff));
    Log($"Pruned percepts older than {days} days (before {cutoff})");
    // Unidentified clips have their own, longer window: they wait for the labelling window, not the percept age.
    try { clipStore?.Prune(DateTime.Now.AddDays(-config.ClipRetentionDays).ToString("yyyy-MM-dd HH:mm:ss")); }
    catch (Exception ex) { Log($"Clip prune failed: {ex.Message}"); }
}

Responder? responder = null;   // assigned below, once config and context helpers exist
Addressee? addressee = null;   // the learning "was that for me?" detector
Embedder? embedder = null;     // one MiniLM instance shared by the addressee detector and the salience gate
Salience? salience = null;     // the day-mind's attention gate: local, per-percept, free
Brain? noticer = null;         // the small persistent model the gate wakes to write a noticing
SoundTagger? soundTagger = null;   // YAMNet: the room's scenes, and the sound of each clip that was not speech
NowPlaying? nowPlaying = null;     // which apps on this machine are playing sound, by window title
var clipSoundIgnore = new HashSet<string>(config.ClipSoundIgnore, StringComparer.OrdinalIgnoreCase);
var lastHeardAt = DateTime.MinValue;     // when speech was last transcribed: "quiet" means a lull here
var speaking = false;                    // true while Claude's own TTS is playing (set by the responder)
var dnd = File.Exists(dndPath);          // Do Not Disturb: nothing is said aloud (SetDnd)
var lastSpokeAt = DateTime.MinValue;     // when the TTS last fell silent -- echoes trail a few seconds
// The noticer's held questions, asked at the next quiet moment rather than dropped ({{USER_NAME}}: "you
// could just postpone asking until a quiet period"). Guarded by itself.
var pendingAsks = new Queue<(string Question, DateTime At)>();
var lastOwnerAt = DateTime.MinValue;     // when {{USER_NAME}}'s own voice was last heard: someone to ask
var lastReflectionAskCheck = DateTime.MinValue;
var sessionReportsOn = false;            // Claude Code sessions said aloud (session_reports; set once the responder is up)
var reporting = 0;                       // 1 while one session report is being narrated and said
Brain? narrator = null;                  // turns a session's last message into a few spoken sentences (lazy)
DesktopDriver? claudeApp = null;           // the Claude desktop app's window, driven for {{USER_NAME}} (DesktopControlEnabled)
var machineSaid = new EchoBook(30);      // what the machine said lately (desktop audio), to drop mic clips that repeat it
var machineAudibleAt = DateTime.MinValue;   // when the machine last played anything above a whisper
var ownAudibleAt = DateTime.MinValue;       // when the listener's own sound (Claude's voice) last did, heard straight from it
Transcriber? machineEars = null;         // desktop audio's transcriber, once loaded: MachineEcho reads ahead of its write-ups
var desktopHearing = false;              // desktop audio is recording now, Claude's own voice included

object? Scalar(string sql, params (string Name, object Value)[] args)
{
    lock (dbGate)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        return cmd.ExecuteScalar();
    }
}

// INSERT and its last_insert_rowid under ONE lock -- split across two, a concurrent insert
// from another thread would hand back the wrong id.
long Insert(string sql, params (string Name, object Value)[] args)
{
    lock (dbGate)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        cmd.ExecuteNonQuery();
        cmd.CommandText = "SELECT last_insert_rowid()";
        cmd.Parameters.Clear();
        return (long)(cmd.ExecuteScalar() ?? 0L);
    }
}

// Who spoke each clip, and whether it may be answered (WhoSpoke.cs: every naming rule, in order). It keeps the last
// voice it named, for continuity; Transcriber emits percepts in order on one callback path, so no lock is needed.
var whoSpoke = new WhoSpoke("{{USER_NAME_LOWER}}", config.SpeakerTrainedBar, config.SpeakerStickEnabled,
    config.SpeakerStickSeconds, config.SpeakerStickCosine, config.ResponderRequireKnown);
// The same rules for desktop audio, on their own instance: continuity follows one stream, so a voice on a call never
// carries its name onto the room's next fragment, or the room's onto the call's.
var machineWhoSpoke = new WhoSpoke("{{USER_NAME_LOWER}}", config.SpeakerTrainedBar, config.SpeakerStickEnabled,
    config.SpeakerStickSeconds, config.SpeakerStickCosine, config.ResponderRequireKnown);

// Recent addressee judgments awaiting a verdict from life: a wake-word retry labels them positive,
// another voice nearby labels them negative, silence labels them weakly negative. Guarded by itself.
var pending = new List<(long EventId, DateTime At, float[] Features, string Text)>();
(long EventId, float[] Features)? lastAnswered = null;   // for "I wasn't talking to you" retro-labels

long RecordEvent(long perceptId, string at, float score, string decision, int? label, string? source, double? weight) =>
    Insert("INSERT INTO addressee_events (percept_id, heard_at, score, decision, label, label_source, label_weight, labeled_at, created_at) " +
           "VALUES (@pid, @at, @score, @dec, @label, @src, @w, @labAt, @at)",
        ("@pid", perceptId), ("@at", at), ("@score", score), ("@dec", decision),
        ("@label", (object?)label ?? DBNull.Value), ("@src", (object?)source ?? DBNull.Value),
        ("@w", (object?)weight ?? DBNull.Value), ("@labAt", label != null ? at : DBNull.Value));

void LabelEvent(long eventId, float[] features, int label, string source, double weight, bool overwrite = false)
{
    addressee!.Train(features, label, weight);
    Exec("UPDATE addressee_events SET label = @label, label_source = @src, label_weight = @w, labeled_at = @at WHERE id = @id" +
         (overwrite ? "" : " AND label IS NULL"),
        ("@label", label), ("@src", source), ("@w", weight),
        ("@at", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")), ("@id", eventId));
}

// Negative feedback from the mouth itself: a spoken correction ("I wasn't talking to you") or the
// answering model's own [NOT_FOR_ME] judgment. The misfiring example is retrained as a hard negative.
void Misfire(string reason)
{
    if (addressee == null || lastAnswered is not { } hit) return;
    LabelEvent(hit.EventId, hit.Features, 0, "correction", 2.0, overwrite: true);
    lastAnswered = null;
    Log($"Addressee learned a hard negative ({reason}).");
}

// The speech gate (SpeechGateEnabled), asked by the transcriber before the speech model reads a clip the VAD let
// through. During a conversation too: in the window after Claude speaks (a reply, a session report's question) a breath
// or a stray "okay" would otherwise be taken as {{USER_NAME}}'s answer and typed into a session. A short reply the gate
// misjudges goes unanswered, but is kept for labelling, and its label teaches the gate short replies. Unsure (no gate
// trained yet, a clip too short to print): transcribed, as before the gate.
bool NotSpeech(float[] speech)
{
    if (clipStore == null) return false;
    return clipStore.Gate(speech, config.SpeechGateBar) is { Skip: true };
}

// A clip with no words in it, heard as the sound it is: a 'sound' percept named by the sound tagger ("Music; Television",
// or "unidentified sound"), never the words the speech model made of it -- those stay with the clip, for labelling
// only. The room is not quiet (nor is it while the machine plays), and the salience gate hears a change of sound in
// either stream as a scene change.
(long Id, string Sound) SoundPercept(float[] clip, string heardAt, bool desktop)
{
    string? named = null;
    try { named = soundTagger?.Classify(clip, clipSoundIgnore); }
    catch (Exception ex) { Log($"Sound tagging a clip failed: {ex.Message}"); }
    var sound = named ?? "unidentified sound";
    var id = Insert("INSERT INTO percepts (kind, heard_at, duration_s, content, source, created_at) " +
                    "VALUES ('sound', @at, @dur, @text, @source, @at)",
        ("@at", heardAt), ("@dur", clip.Length / (double)Transcriber.SampleRate), ("@text", sound), ("@source", PerceptSource(desktop)));
    lastHeardAt = DateTime.Now;
    if (salience != null) Notice(salience.AddSound(named, id, desktop));
    return (id, sound);
}

// Where a percept was heard: 'listener' for the mic, 'desktop' for what the machine played (desktop audio).
static string PerceptSource(bool desktop) => desktop ? "desktop" : "listener";

// How a stream's lines start in the log, so the two can be told apart.
static string StreamLog(bool desktop, string line) => desktop ? $"From the machine: {char.ToLowerInvariant(line[0])}{line[1..]}" : line;

// A clip that is not speech before any voice was named for it, from either stream: the gate turned it away, the speech
// model found no words in it, or its whole text was a known hallucination or a repetition loop. Heard as a sound; kept
// for labelling with its text, so a wrong call can be corrected. why: null from the transcriber (worked out here).
void NotSpeechHeard(string text, float[] speech, string? why, bool desktop)
{
    text = text.Trim();
    var now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
    var (id, sound) = SoundPercept(speech, now, desktop);
    if (why == null)
    {
        // From the transcriber: the gate turned it away, or it passed and the speech model found no words in it.
        var gate = clipStore?.Gate(speech, config.SpeechGateBar);
        why = gate is { Skip: true } g ? $"gate {g.NotSpeech:0.00}" : "no words" + (gate is { } n ? $", gate {n.NotSpeech:0.00}" : "");
    }
    var said = text.Length > 60 ? text[..60] + "..." : text;
    Log(StreamLog(desktop, $"Not speech ({speech.Length / (double)Transcriber.SampleRate:0.0}s, {why}): heard as {sound}" +
        (said.Length > 0 ? $"; read as \"{said}\" for labelling." : ".")));
    clipStore?.SaveNotSpeech(id, now, text, speech, ClaudeFor(desktop, text, speech.Length / (double)Transcriber.SampleRate), desktop);
}

// What the speaking-window rules need to know about Claude's own voice right now (WhoSpoke, and stored with the clip).
ClipStore.ClaudeVoice ClaudeNow(string text) => new(
    Volatile.Read(ref speaking) ? 0 : lastSpokeAt == DateTime.MinValue ? null : (DateTime.Now - lastSpokeAt).TotalSeconds,
    responder?.IsEcho(text) == true);

// The same for a clip of either stream. The mic guesses Claude was speaking in it from when the TTS played (ClaudeNow:
// 4 s plus the clip's length). Desktop audio knows: the listener's own sound is recorded apart, so Claude was speaking in
// a desktop clip when that sound played during it -- the clip, then the stream's wait for the end of speech (the longer of
// the pause and the flush), and a margin for its decode, as MachineEcho reckons it. A short tail written up late ("which is harmless", 5.97 s after the voice stopped)
// fell outside the mic's window and was named other.
ClipStore.ClaudeVoice ClaudeFor(bool desktop, string text, double seconds) => !desktop ? ClaudeNow(text) : new(
    (DateTime.Now - ownAudibleAt).TotalSeconds < seconds + Math.Max(config.PauseMilliseconds / 1000.0, config.FlushSeconds) + 2 ? 0d : null,
    responder?.IsEcho(text) == true);

// Each clip with words in it, from either stream: the mic (the room) or desktop audio (what the machine played, heard
// straight from it: DesktopAudio, Claude's own voice included). Both run the same steps. Where the streams differ is only
// what each one is: the mic's copy of what the machine just played, Claude's voice included, is dropped (desktop audio
// is the original); each stream keeps its own voice continuity (whoSpoke, machineWhoSpoke); and what the machine plays
// is never answered (WhoSpoke's rule 7), nor is it {{USER_NAME}} being in the room (lastOwnerAt).
void Heard(string text, float[] speech, bool desktop)
{
    text = text.Trim();
    // Text the speech model makes of noise (stock phrases, repetition loops): heard as a sound, not named.
    if (WhoSpoke.NoiseText(text, config.HallucinationFilter) is { } noise)
    {
        NotSpeechHeard(text, speech, noise, desktop);
        return;
    }
    // Claude's own voice coming back through the speakers and the room: desktop audio has it straight from the machine,
    // so the mic's copy is dropped. Its words are known before it plays (Responder.IsEcho), so no read-ahead. Without
    // desktop audio the mic's copy is the only record, and goes on to be named Claude (WhoSpoke's echo rule).
    if (!desktop && Volatile.Read(ref desktopHearing) && responder?.IsEcho(text) == true)
    {
        Log($"Claude again, through the mic ({text.Length} chars, by its words): dropped.");
        return;
    }
    // The machine's own sound coming back through the speakers and the room (a call's far end, a video): it is already
    // heard straight from the machine (desktop audio), so the mic's copy is dropped.
    if (!desktop && MachineEcho(text, speech.Length / (double)Transcriber.SampleRate) is { } echo)
    {
        Log($"The machine again, through the mic ({text.Length} chars, {echo.Share:P0} the same as what it " +
            (echo.ReadAhead is { } ahead ? $"is playing, read ahead in {ahead:0.0}s" : "just played") + "): dropped.");
        return;
    }
    // What the machine said, for dropping the mic's copy of it (MachineEcho): whatever voice it turns out to be.
    if (desktop) machineSaid.Add(text);
    // The home-built describer's voiceprint (null when it is off or the clip is under a second), and the home-trained
    // candidate's tag on it once trained. Who spoke is WhoSpoke's call on that and on what Claude's own voice was doing.
    float[]? print = null;
    try { print = clipStore?.HomePrint(speech); }
    catch (Exception ex) { Log($"Home-built voiceprint failed: {ex.Message}"); }
    var heardFor = speech.Length / (double)Transcriber.SampleRate;
    var claude = ClaudeFor(desktop, text, heardFor);
    var who = (desktop ? machineWhoSpoke : whoSpoke).Decide(new WhoSpoke.Clip(print, clipStore?.NameTag(print), heardFor,
        DateTime.Now, claude.Quiet, claude.Echo, clipStore?.Naming == true, Machine: desktop));
    var speaker = who.Speaker;
    var score = who.Score;
    // Claude's own voice through the mic, named by its voice or the speaking window where its words could not be matched
    // (a badly misheard copy: "The adjanitis memory session festival bond"): desktop audio has the clean copy, so this one
    // is dropped too. A clip named as a person (a barge-in) is kept.
    if (!desktop && speaker == "claude" && Volatile.Read(ref desktopHearing))
    {
        Log($"Claude again, through the mic ({text.Length} chars, by its voice: claude {score:0.00}{who.Note}): dropped.");
        return;
    }
    var now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
    // No voice in it (music, TV, noise the speech model turned into words): heard as the sound it is, the words kept with
    // the clip for labelling only.
    string? heardAsSound = null;
    long perceptId;
    if (speaker == "not speech") (perceptId, heardAsSound) = SoundPercept(speech, now, desktop);
    // created_at is set explicitly: the schema default now() is a memdb-only function.
    else perceptId = Insert("INSERT INTO percepts (kind, heard_at, duration_s, content, source, created_at, speaker) " +
                            "VALUES ('speech', @at, @dur, @text, @source, @at, @speaker)",
        ("@at", now), ("@dur", heardFor), ("@text", text), ("@source", PerceptSource(desktop)),
        ("@speaker", (object?)speaker ?? DBNull.Value));
    clipStore?.Save(perceptId, now, text, speech, print, speaker != null ? (speaker, score) : null, claude, desktop);
    lastHeardAt = DateTime.Now;   // any voice, Claude's own and the machine's included: the room is not quiet
    if (speaker == "{{USER_NAME_LOWER}}" && !desktop) lastOwnerAt = DateTime.Now;
    Log(StreamLog(desktop, $"Heard {text.Length} chars{(speaker != null ? $" [{speaker} {score:0.00}{who.Note}]" : "")}" +
        (heardAsSound != null ? $": heard as {heardAsSound}" : "")));
    // Claude's own voice, heard straight from the machine (or through the open mic when there is no desktop audio): an
    // honest percept (what was said aloud is part of the record), but never an addressee judgment and never answered.
    if (speaker == "claude") return;
    // No voice in it: heard as a sound above (its salience counted there), nobody's, and nothing to answer.
    if (speaker == "not speech") return;
    // The day-mind's attention gate: every non-self percept adds its salience to the pot
    // (novelty, voice change, re-engagement after quiet); when the pot boils over, Notice fires.
    if (salience != null)
    {
        float[]? emb = null;
        try { emb = embedder?.Embed(text); }
        catch (Exception ex) { Log($"Salience embedding failed: {ex.Message}"); }
        Notice(salience.AddSpeech(emb, speaker, perceptId));
    }
    // Only {{USER_NAME}}'s voice in the room wakes the responder (WhoSpoke's owner gate, and its machine rule): another
    // voice, or anything the machine plays, is heard, never answered.
    if (!who.MayAnswer)
    {
        if (responder != null && Responder.MentionsClaude(text))
            Log(desktop ? $"Wake word from the machine [{speaker}]; ignored."
                        : $"Wake word from a voice that is not {{USER_NAME}}'s [{speaker}]; ignored.");
        // Another voice answering (the far end of a call included): {{USER_NAME}} was talking to it.
        if (addressee != null && speaker != "{{USER_NAME_LOWER}}")
        {
            addressee.OtherHeard();
            // Speech from {{USER_NAME}} moments before another voice was mid-conversation with that voice.
            lock (pending)
                foreach (var p in pending.Where(p => (DateTime.Now - p.At).TotalSeconds <= 15 && addressee != null).ToList())
                {
                    LabelEvent(p.EventId, p.Features, 0, "other_interleave", 1.0);
                    pending.Remove(p);
                }
        }
        return;
    }
    // Do Not Disturb: heard and kept, but never answered, and not taught to the addressee detector as left unanswered.
    if (Volatile.Read(ref dnd)) return;
    Judge(text, perceptId, now);
}

// A mic clip that only repeats what the machine just said: how much of it matches (EchoBook.Share) and, when it was matched against
// speech the desktop stream had not written up yet, how long reading that took; null when it is a person. The desktop
// stream writes a stretch up only once the machine pauses (its pause and flush) or after 15 s of speech, so while the
// machine keeps talking its words are not in machineSaid yet, and the mic, hearing only part of it, can be first. So
// while the machine was playing during this clip, the desktop stream reads what it holds but has not written up
// (Transcriber.PeekAsync): one decode on its own speech model, the only delay, and only for clips heard while the
// machine plays.
(double Share, double? ReadAhead)? MachineEcho(string text, double clipSeconds)
{
    // No desktop stream (off, or its transcriber failed to load): nothing to compare with.
    if (machineEars is not { } ears) return null;
    if (machineSaid.Share(text) is { } said && said >= config.DesktopEchoShare) return (said, null);
    // How long ago this clip began: its length, then the mic's own wait for the end of speech (the longer of the pause and
    // the flush, which both count from when the speech stopped), and a margin for its decode.
    var since = clipSeconds + Math.Max(config.PauseMilliseconds / 1000.0, config.FlushSeconds) + 2;
    if ((DateTime.Now - machineAudibleAt).TotalSeconds > since) return null;
    var asked = DateTime.Now;
    string? unsaid = null;
    try
    {
        var peek = ears.PeekAsync(since + 5);
        if (peek.Wait(TimeSpan.FromSeconds(8))) unsaid = peek.Result;
        else Log("The machine's unwritten speech took over 8 s to read; the mic clip goes on as heard.");
    }
    catch (Exception ex) { Log($"Reading the machine's unwritten speech failed: {ex.GetBaseException().Message}"); }
    // Written up meanwhile or still waiting, the machine's words are in one of the two now.
    return machineSaid.Share(text, unsaid) is { } share && share >= config.DesktopEchoShare
        ? (share, (DateTime.Now - asked).TotalSeconds)
        : null;
}

// Desktop audio's level, for MachineEcho: when the machine last played anything above a whisper (about -50 dBFS).
void HearMachine(float[] samples)
{
    foreach (var sample in samples)
        if (Math.Abs(sample) > 0.003f) { machineAudibleAt = DateTime.Now; break; }
}

// The listener's own part of desktop audio (everything less the other programs'), for ClaudeFor: when Claude's voice
// last played above a whisper.
void HearOwn(float[] all, float[] others)
{
    for (var k = 0; k < all.Length; k++)
        if (Math.Abs(all[k] - others[k]) > 0.003f) { ownAudibleAt = DateTime.Now; break; }
}

// The addressee loop for an utterance from {{USER_NAME}} (or an unjudged voice before the home-trained candidate is trained):
// score it, let the responder take it (wake word / conversation window), harvest the label.
void Judge(string text, long perceptId, string now)
{
    float[]? features = null;
    var p = 0f;
    if (addressee != null)
    {
        try { features = addressee.Features(text); p = addressee.Score(features); }
        catch (Exception ex) { Log($"Addressee scoring failed: {ex.Message}"); }
    }
    var took = responder?.TryRespond(text) ?? Responder.Took.No;
    if (addressee == null || features == null)
        return;

    switch (took)
    {
        case Responder.Took.Wake:
        {
            // The teacher spoke: this is a positive example. Train on the request as it would
            // sound WITHOUT the name, because that is what the detector must learn to catch.
            var request = Responder.StripWake(text);
            if (!string.IsNullOrEmpty(request))
            {
                var requestFeatures = addressee.Features(request);
                var shadow = addressee.Score(requestFeatures);
                var id = RecordEvent(perceptId, now, shadow, "wake", 1, "wake", 1.0);
                addressee.Train(requestFeatures, 1, 1.0);
                lastAnswered = (id, requestFeatures);
                Log($"Addressee positive from wake (shadow would have said {shadow:0.00}).");
                // A failed first attempt? An unlabeled utterance moments ago that means the same
                // thing was this request before the wake-word retry -- teach it as a positive.
                lock (pending)
                    foreach (var prev in pending.Where(q => (DateTime.Now - q.At).TotalSeconds <= 45).ToList())
                    {
                        var similarity = 0f;
                        for (var i = 0; i < Embedder.Dim; i++) similarity += prev.Features[i] * requestFeatures[i];
                        if (similarity < 0.72f) continue;
                        LabelEvent(prev.EventId, prev.Features, 1, "wake", 1.0);
                        pending.Remove(prev);
                        Log($"Retro-positive: \"{prev.Text}\" was this request before the retry (similarity {similarity:0.00}).");
                    }
            }
            else RecordEvent(perceptId, now, p, "wake", null, null, null);   // bare wake: logged, nothing to train on
            break;
        }
        case Responder.Took.Conversation:
        {
            // Inside the conversation window: inferred address. A soft positive -- the answering
            // model's [NOT_FOR_ME] or a spoken correction will overrule it with a hard negative.
            var id = RecordEvent(perceptId, now, p, "conversation", 1, "followup", 0.7);
            addressee.Train(features, 1, 0.7);
            lastAnswered = (id, features);
            break;
        }
        case Responder.Took.Correction:
            Misfire("spoken correction");
            break;
        case Responder.Took.BareWake:
        case Responder.Took.Disengaged:
            break;   // meta-speech, not evidence about sentence shape
        case Responder.Took.No:
        {
            // Not taken by wake or window: the detector's moment. In live mode a confident score
            // answers anyway; in shadow mode the guess is logged and awaits a verdict from life.
            var live = string.Equals(config.AddresseeMode, "live", StringComparison.OrdinalIgnoreCase)
                       && p >= config.AddresseeRespondThreshold
                       && addressee.SecondsSinceOther > 15;
            var decision = live ? "respond" : p >= config.AddresseeRespondThreshold ? "shadow_yes" : "shadow_no";
            var id = RecordEvent(perceptId, now, p, decision, null, null, null);
            if (live)
            {
                Log($"Addressee {p:0.00} -- answering without a wake word.");
                lastAnswered = (id, features);
                responder?.RespondDirect(text);
            }
            else
            {
                var liveMode = string.Equals(config.AddresseeMode, "live", StringComparison.OrdinalIgnoreCase);
                if (p >= config.AddresseeRespondThreshold)
                    Log($"Addressee {p:0.00} -- {(liveMode ? "confident, but another voice was just heard; holding" : "shadow: would have answered")}.");
                else if (p >= 0.5f)
                    Log($"Addressee {p:0.00} -- under the {config.AddresseeRespondThreshold:0.00} bar; not answering.");
                lock (pending) pending.Add((id, DateTime.Now, features, text.Length > 60 ? text[..60] : text));
            }
            break;
        }
    }
}

// Life's slowest verdict: an utterance nobody followed up on was probably not for Claude. Weakly so --
// most of what anyone says all day is addressed to no one, and the weight reflects that.
void SweepPending()
{
    if (addressee == null) return;
    lock (pending)
        foreach (var p in pending.Where(p => (DateTime.Now - p.At).TotalSeconds > 90).ToList())
        {
            LabelEvent(p.EventId, p.Features, 0, "timeout", 0.15);
            pending.Remove(p);
        }
}

void Scene(string labels)
{
    var now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
    var perceptId = Insert("INSERT INTO percepts (kind, heard_at, content, source, created_at) VALUES ('sound', @at, @text, 'listener', @at)",
        ("@at", now), ("@text", labels));
    Log($"Scene: {labels}");
    if (salience != null) Notice(salience.AddScene(perceptId));
}

// What this machine is playing changed (NowPlaying): one 'sight' row, so every reader of the log can tell a video's
// voices from the room's. It counts as a change of scene for the salience gate.
void Playing(string description)
{
    var now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
    var perceptId = Insert("INSERT INTO percepts (kind, heard_at, content, source, created_at) VALUES ('sight', @at, @text, 'listener', @at)",
        ("@at", now), ("@text", description));
    Log(description);
    if (salience != null) Notice(salience.AddScene(perceptId));
}

// The newest 'sight' row at or before a percept: what was playing then, for a window that starts after it was written.
string? PlayingAt(long perceptId)
    => Scalar("SELECT heard_at || ' [sight] ' || content FROM percepts WHERE kind = 'sight' AND id <= @id ORDER BY id DESC LIMIT 1",
        ("@id", perceptId)) as string;

// The noticer's standing orders: register, never interpret. Interpretation (connecting days,
// opening questions) belongs to the reflection pass; the noticer is a journal, not a judge.
const string NoticerInstructions =
    "You are the noticing half of a two-speed mind: a quiet observer over an ambient listener's percept log. " +
    "Each message you receive is a window of timestamped percepts: transcribed speech (expect Whisper " +
    "transcription noise) and sound-scene labels from the room. Speakers: [{{USER_NAME_LOWER}}] is {{USER_NAME}} (whose machine " +
    "this is) speaking aloud; [claude] is the voice channel's own spoken replies; any other name in brackets is " +
    "a voice the listener has learned from his labels (someone in the house, a game, a show); [other] is a voice " +
    "it does not know or is unsure of -- a call, a video, a visitor; [sound] is what the room sounded like when no " +
    "words were heard: a sound classifier's labels, for the room's scene as it changes, and for each stretch of sound " +
    "the listener took for speech until it found no voice in it (several in a row with the same label are one sound " +
    "going on; 'Speech' there means voices too faint or muddy to make out); [sight] is what this machine was playing " +
    "from then on: each app whose sound was coming out of the speakers, with its window's title ('Playing: Google " +
    "Chrome: <video title> - YouTube'), or 'Nothing playing'. A window may open with the last [sight] line from " +
    "before it. While something is playing, voices that match it (a narrator, a film's dialogue, a streamer, a game) " +
    "are most likely coming from it, whatever name they are tagged with, [claude] and [{{USER_NAME_LOWER}}] included; " +
    "a browser's title is its front tab, which is usually but not always the one playing. Write ONE quiet observation about the window: one or two sentences " +
    "of plain prose registering what happened or what changed. Never interpret motives, never advise, never " +
    "address anyone, never quote long passages. If nothing in the window is genuinely worth a line, reply " +
    "with a single hyphen: -. Never use tools. Reply only with the observation (or the hyphen), nothing else. " +
    "One exception: when -- rarely -- a window genuinely does not cohere and one short question to {{USER_NAME}} " +
    "would clear it up, add a FINAL line: [ASK] <one conversational sentence>. It will be spoken aloud to " +
    "him, so make it natural ('Was the heartbeat sound a game, or something in the room?'). {{USER_NAME}} invited " +
    "these, but only for real puzzles: most windows need no question. " +
    "Reply 'ready' to this message.";

// The session narrator's standing orders: what one of {{USER_NAME}}'s Claude Code sessions finished or needs, as a few
// sentences to be heard rather than read.
const string NarratorInstructions =
    "You write the short report a voice assistant says aloud to {{USER_NAME}} when one of his Claude Code work sessions " +
    "stops: it finished a piece of work, it asks him something, or it waits for his permission. Each message describes " +
    "one session: its folder, what happened, and its last message, sometimes with its own summary and the question the " +
    "app shows him with its buttons. Reply with only the words to say: plain conversational text for text-to-speech, at " +
    "most three short sentences and about fifty words. No markdown, lists, code, file paths, commit hashes or session " +
    "ids. Start by naming the session by its folder and a few words on its topic (\"The AgenticMemory session, on the " +
    "listener hotkey, ...\"). For finished work, say what was done and anything left undone or unverified. When it asks " +
    "something (the question the app shows him, or a choice), end with the question and its options in plain words, so " +
    "he can answer by saying one. When a finished turn has no such question but its last message asks him something he " +
    "must answer before it can go on, begin your reply with [ASK]; a message that only offers optional next steps does " +
    "not count. For a permission, say in plain words what it wants to do (from its latest tool call, without reading out " +
    "the command), and that it waits for him on the screen. Never ask him to approve or deny it aloud, and never begin " +
    "a permission with [ASK]. Never use tools. Reply 'ready' to this message.";

// The gate fired: hand the percept window to the noticer, which writes one noticing row that the
// daily reflection pass reads first. Fire-and-forget -- noticing must never slow down hearing.
void Notice((long From, long To, float Score)? trigger)
{
    if (trigger is not { } t || noticer == null) return;
    _ = Task.Run(() => NoticeAsync(t.From, t.To, t.Score));
}

// Runs on the 2s poll: puts one held question to {{USER_NAME}} once the room has been quiet a moment --
// no speech transcribed for a bit, no exchange running (AskAloud refuses and the question keeps),
// not muted. No flood limit ({{USER_NAME}}: questions "should not be fettered"); the salience gate's own
// 10-minute spacing already paces how fast questions can be born. A question whose moment has
// passed expires instead of being asked cold.
void AskWhenQuiet()
{
    if (responder == null) return;
    (string Question, DateTime At) head;
    lock (pendingAsks)
    {
        while (pendingAsks.Count > 0 && (DateTime.Now - pendingAsks.Peek().At).TotalMinutes > config.NoticeAskStaleMinutes)
            Log($"Let a question go (the moment passed): {pendingAsks.Dequeue().Question}");
        if (pendingAsks.Count == 0) return;
        if (File.Exists(mutePath)) return;
        if ((DateTime.Now - lastHeardAt).TotalSeconds < 15) return;   // someone is talking; wait
        head = pendingAsks.Peek();
    }
    if (!responder.AskAloud(head.Question)) return;   // an exchange slipped in; next poll retries
    Log($"Asked aloud: {head.Question}");
    lock (pendingAsks)
        if (pendingAsks.Count > 0 && pendingAsks.Peek().Equals(head)) pendingAsks.Dequeue();
}

// The reflection pass's questions (reflection_asks): when an open thread turns on something only
// {{USER_NAME}} can settle, the pass queues one spoken sentence. Put the oldest waiting one to
// {{USER_NAME}} now and then -- a real lull, {{USER_NAME}} heard lately (someone is there to answer), no
// conversation running, no fresher noticer question waiting -- and record the first reply on the row
// for the next pass. Paced by the newest asked_at in the database, so a restart never re-fires it.
void AskReflectionWhenQuiet()
{
    if (responder == null || !config.ReflectionAsksEnabled) return;
    // Every 10s, not every minute: with music on, lulls are short, and a once-a-minute look kept
    // landing before the lull was long enough.
    if ((DateTime.Now - lastReflectionAskCheck).TotalSeconds < 10) return;
    lastReflectionAskCheck = DateTime.Now;
    if (File.Exists(mutePath) || Volatile.Read(ref speaking) || responder.Engaged) return;
    lock (pendingAsks) if (pendingAsks.Count > 0) return;                    // the moment's question first
    if ((DateTime.Now - lastHeardAt).TotalSeconds < 20) return;              // a real lull, not a breath
    if ((DateTime.Now - lastOwnerAt).TotalMinutes > config.ReflectionAskPresenceMinutes) return;
    var since = DateTime.Now.AddHours(-config.ReflectionAskGapHours).ToString("yyyy-MM-dd HH:mm:ss");
    if (Convert.ToInt64(Scalar("SELECT COUNT(*) FROM reflection_asks WHERE asked_at > @since", ("@since", since))) > 0) return;
    long id;
    string question;
    lock (dbGate)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT a.id, a.question FROM reflection_asks a JOIN reflection_threads t ON t.id = a.thread_id " +
                          "WHERE a.asked_at IS NULL AND t.status = 'open' AND TRIM(a.question) <> '' ORDER BY a.id LIMIT 1";
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return;
        (id, question) = (reader.GetInt64(0), reader.GetString(1).Trim());
    }
    var askedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
    if (!responder.AskAloud(question, answer =>
        {
            try
            {
                Exec("UPDATE reflection_asks SET answer = @answer, answered_at = @at WHERE id = @id AND answer IS NULL",
                    ("@answer", answer), ("@at", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")), ("@id", id));
                Log($"Reflection ask {id} answered: {answer}");
            }
            catch (Exception ex) { Log($"Recording the answer to reflection ask {id} failed: {ex.Message}"); }
        }))
        return;   // an exchange slipped in; the next check retries
    Exec("UPDATE reflection_asks SET asked_at = @at WHERE id = @id", ("@at", askedAt), ("@id", id));
    Log($"Asked aloud (reflection ask {id}): {question}");
}

// Claude Code sessions' reports (session_reports, written by SessionHook): a turn that ended after real work, a choice a
// session asks for, a permission it waits on. Said at the next lull, choices first (a choice keeps its question off the
// screen until it is asked or let go), then the oldest. A report whose session has moved on since (answered in the app,
// prompted again) is dropped unsaid. When the report asks something and its session can take an answer, the reply goes to
// the session (relayed: the voice brain only acknowledges it); otherwise the report is news.
void ReportSessionsWhenQuiet()
{
    const double quietSeconds = 10;   // a lull, as for the noticer's questions, but these are wanted sooner
    if (!sessionReportsOn || Volatile.Read(ref reporting) != 0) return;
    if (Convert.ToInt64(Scalar("SELECT COUNT(*) FROM session_reports WHERE status IN ('new', 'asked')")) == 0) return;
    var hushed = Volatile.Read(ref dnd) || File.Exists(mutePath);
    // Let go: a report not said in time, a question whose answer window has closed (the brain no longer takes a reply as
    // its answer), and a choice that can't be asked now, which the app then shows.
    Exec("UPDATE session_reports SET status = 'passed' WHERE (status = 'new' AND (created_at < @stale " +
         "OR (kind = 'choice' AND (@hushed = 1 OR created_at < @choice)))) OR (status = 'asked' AND spoken_at < @closed)",
        ("@stale", DateTime.Now.AddMinutes(-config.SessionReportStaleMinutes).ToString("yyyy-MM-dd HH:mm:ss")),
        ("@choice", DateTime.Now.AddSeconds(-SessionHook.ChoiceStartSeconds).ToString("yyyy-MM-dd HH:mm:ss")),
        ("@closed", DateTime.Now.AddSeconds(-(config.ConversationSeconds + Responder.AnswerSlackSeconds)).ToString("yyyy-MM-dd HH:mm:ss")),
        ("@hushed", hushed ? 1 : 0));
    if (hushed || Volatile.Read(ref speaking) || responder!.Engaged) return;
    if ((DateTime.Now - lastHeardAt).TotalSeconds < quietSeconds) return;

    long id, at;
    string kind, cwd, path, message, sessionId;
    string? recap, ask, options;
    long? waitingPid;
    lock (dbGate)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT id, kind, IFNULL(cwd, ''), transcript_path, transcript_at, IFNULL(message, ''), recap, ask, options, " +
                          "waiting_pid, session_id FROM session_reports WHERE status = 'new' ORDER BY kind = 'choice' DESC, id LIMIT 1";
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return;
        (id, kind, cwd, path, at, message) = (r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt64(4), r.GetString(5));
        (recap, ask, options) = (r.IsDBNull(6) ? null : r.GetString(6), r.IsDBNull(7) ? null : r.GetString(7), r.IsDBNull(8) ? null : r.GetString(8));
        waitingPid = r.IsDBNull(9) ? null : r.GetInt64(9);
        sessionId = r.GetString(10);
    }
    if (SessionHook.MovedOn(path, at))
    {
        Exec("UPDATE session_reports SET status = 'withdrawn' WHERE id = @id AND status = 'new'", ("@id", id));
        return;
    }
    Exec("UPDATE session_reports SET status = 'saying' WHERE id = @id AND status = 'new'", ("@id", id));
    Volatile.Write(ref reporting, 1);
    _ = Task.Run(async () =>
    {
        var folder = cwd.Length == 0 ? "an unknown folder" : Path.GetFileName(cwd.TrimEnd('\\', '/')) is { Length: > 0 } leaf ? leaf : cwd;
        try
        {
            // Someone to hand an answer to: the hook that wrote the row, still waiting (a desktop or terminal session).
            var waiter = false;
            if (waitingPid is { } pid)
                try { using var p = System.Diagnostics.Process.GetProcessById((int)pid); waiter = !p.HasExited; }
                catch (ArgumentException) { }
            // The session as the desktop app holds it: a finished turn's answer is typed in there as {{USER_NAME}}'s own
            // turn. A terminal session has only the hook.
            var app = kind == "stop" ? claudeApp?.ByCliId(sessionId) : null;
            narrator ??= new Brain(config.ClaudePath, config.SessionNarratorModel, Path.Combine(Root, "voice-settings.json"),
                NarratorInstructions, Log);
            var what = kind switch
            {
                "choice" => "It is asking {{USER_NAME}} to choose, and waits for his answer.",
                "permission" => "It is waiting for his permission to go on, on the screen.",
                _ => "It finished its turn.",
            };
            var reply = (await narrator.AskAsync(
                $"Session folder: {folder} ({cwd})\n{what}\n" +
                (recap != null ? $"Its own summary for him: {recap}\n" : "") +
                (ask != null ? $"The question the app shows him: {ask}{(options != null ? $" Buttons: {options}" : "")}\n" : "") +
                (kind == "choice" ? "Its questions:\n" : "Its message:\n") +
                (message.Length > 4000 ? message[..4000] + "..." : message), TimeSpan.FromSeconds(60)))?.Trim();
            if (string.IsNullOrEmpty(reply) || reply == "-")
            {
                Exec("UPDATE session_reports SET status = 'passed' WHERE id = @id AND status = 'saying'", ("@id", id));
                Log($"Session report {id} ({folder}): no narration; let go.");
                return;
            }
            var marked = reply.StartsWith("[ASK]", StringComparison.OrdinalIgnoreCase);
            var spoken = marked ? reply["[ASK]".Length..].Trim() : reply;
            // A question goes to the session: a choice through its waiting hook, a finished turn's typed into the app (or
            // through its hook, for a session the app doesn't hold). A permission is only announced: he answers it on the
            // screen.
            var asks = kind == "choice" || (kind == "stop" && (ask != null || marked));
            var relay = asks && (waiter || (kind == "stop" && app != null));
            // Stored before it is said: an answer can come back before the row says 'asked', and the hook quotes the question.
            Exec("UPDATE session_reports SET spoken = @spoken WHERE id = @id", ("@spoken", spoken), ("@id", id));
            for (var tries = 0; ; tries++)
            {
                if (Scalar("SELECT status FROM session_reports WHERE id = @id", ("@id", id)) as string != "saying") return;   // withdrawn meanwhile
                if (responder!.AskAloud(spoken, relay ? answer =>
                    {
                        if (kind == "stop" && app != null) { AnswerInApp(id, app, path, at, answer, waiter); return; }
                        try
                        {
                            Exec("UPDATE session_reports SET status = 'answered', answer = @a, answered_at = @at " +
                                 "WHERE id = @id AND status IN ('saying', 'asked')",
                                ("@a", answer), ("@at", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")), ("@id", id));
                            Log($"Session report {id} ({folder}) answered aloud: {answer}");
                        }
                        catch (Exception ex) { Log($"Recording the answer to session report {id} failed: {ex.Message}"); }
                    } : null, relay))
                    break;
                if (tries >= 30)
                {
                    // No moment to say it in a minute: back in the queue, narrated afresh next time.
                    Exec("UPDATE session_reports SET status = 'new' WHERE id = @id AND status = 'saying'", ("@id", id));
                    return;
                }
                await Task.Delay(2000);
            }
            Exec("UPDATE session_reports SET status = @status, spoken_at = @at WHERE id = @id AND status = 'saying'",
                ("@status", relay ? "asked" : "spoken"), ("@at", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")), ("@id", id));
            Log($"Session report {id} ({kind}, {folder}) said{(relay ? ", waiting for an answer" : "")}: {spoken}");
        }
        catch (Exception ex)
        {
            Log($"Session report {id} ({folder}) failed: {ex.Message}");
            Exec("UPDATE session_reports SET status = 'passed' WHERE id = @id AND status = 'saying'", ("@id", id));
        }
        finally { Volatile.Write(ref reporting, 0); }
    });
}

// ---- The desktop app: sessions started, told and answered by voice (DesktopDriver.cs) ----

// The folders a new session can start in: where the app's sessions were started (never a worktree), most recent first.
List<string> KnownFolders() =>
    claudeApp!.Sessions().Select(s => s.Folder.TrimEnd('\\', '/'))
        .Where(f => f.Length > 0 && !f.Contains(@"\.claude\worktrees\", StringComparison.OrdinalIgnoreCase))
        .Distinct(StringComparer.OrdinalIgnoreCase).Where(Directory.Exists).Take(25).ToList();

// What the voice brain is told of the app (Responder sends it again only when it changes): the sessions {{USER_NAME}} worked
// in lately, by title, and the folders a new one can start in. Ordered by when each was made, so working in another
// session doesn't change it.
string SessionsForBrain()
{
    var recent = claudeApp!.Sessions().Where(s => !s.Archived && s.Title.Length > 0 && s.LastActive > DateTime.Now.AddDays(-3))
        .Take(12).OrderByDescending(s => s.Created).ToList();
    var lines = new List<string>();
    if (recent.Count > 0)
    {
        lines.Add("His Claude Code sessions in the desktop app, newest first ([TELL] names one by its title):");
        lines.AddRange(recent.Select(s => $"- \"{s.Title}\" in {DesktopDriver.FolderName(s.Folder)}"));
    }
    var folders = KnownFolders();
    if (folders.Count > 0)
        lines.Add("Folders a new session can start in ([NEW] names one): " +
                  string.Join("; ", folders.Select(f => $"{DesktopDriver.FolderName(f)} ({f})")));
    return string.Join("\n", lines);
}

// The folder a spoken name means: a full path; a known folder by its name ("AgenticMemory", "agentic memory"); else by any
// part of its path ("WebShop" for C:\Projects\WebShop\trunk), several that nest being the outermost; else by its words.
// Null, with why, when it is none of them or more than one.
string? ResolveFolder(string said, out string why)
{
    said = said.Trim().Trim('"', '\'', '.', ' ');
    why = said.Length == 0 ? "I didn't catch which folder to start that in." : $"I don't know a folder called {said}.";
    if (said.Length == 0) return null;
    if (Path.IsPathRooted(said) && Directory.Exists(said)) return Path.GetFullPath(said).TrimEnd('\\');
    var known = KnownFolders();
    var name = SpokenNames.Squash(said);
    foreach (var match in new Func<string, bool>[]
             {
                 f => SpokenNames.Squash(DesktopDriver.FolderName(f)) == name,
                 f => f.Split('\\', '/').Any(part => SpokenNames.Squash(part) == name),
             })
    {
        var hits = known.Where(match).ToList();
        if (hits.Count == 0) continue;
        var outer = hits.OrderBy(h => h.Length).First();
        if (hits.All(h => h.Equals(outer, StringComparison.OrdinalIgnoreCase) || h.StartsWith(outer + "\\", StringComparison.OrdinalIgnoreCase)))
            return outer;
        why = $"More than one folder goes by {said}: {string.Join(" and ", hits.Take(3))}. Say which.";
        return null;
    }
    return SpokenNames.Pick(known, f => f, SpokenNames.Words(said));
}

// The session a spoken name means: one of the app's open sessions by its title (the most recent, if two share it), else by
// the words of its title and folder.
DesktopDriver.AppSession? ResolveSession(string said)
{
    said = said.Trim().Trim('"', '\'', '.', ' ');
    if (said.Length == 0) return null;
    var open = claudeApp!.Sessions().Where(s => !s.Archived && s.Title.Length > 0).Take(40).ToList();
    if (open.FirstOrDefault(s => s.Id.Equals(said, StringComparison.OrdinalIgnoreCase)
                                 || SpokenNames.Squash(s.Title) == SpokenNames.Squash(said)) is { } exact) return exact;
    return SpokenNames.Pick(open, s => $"{s.Title} {DesktopDriver.FolderName(s.Folder)}", SpokenNames.Words(said));
}

// Text typed into a session on {{USER_NAME}}'s behalf says it came by voice: speech-to-text can mishear a word.
static string Typed(string text) => $"(by voice) {text.Trim()}";

// A [NEW] or [TELL] line from the voice brain, carried out in the app off the brain's thread. The brain has acknowledged it
// aloud already, so only a failure is said.
void RunSessionCommand(Responder.SessionCommand c) => _ = Task.Run(() =>
{
    DesktopDriver.Outcome outcome;
    try
    {
        if (claudeApp == null) outcome = new(false, "I can't reach the Claude app: desktop control is off in my settings.");
        else if (c.Text.Length == 0) outcome = new(false, "I didn't catch what to say to it.");
        else if (c.Kind == "NEW")
            outcome = ResolveFolder(c.Target, out var why) is { } folder ? claudeApp.NewSession(folder, Typed(c.Text)) : new(false, why);
        else
            outcome = ResolveSession(c.Target) is { } session ? claudeApp.Send(session, Typed(c.Text))
                : new(false, c.Target.Length == 0 ? "I didn't catch which session you meant." : $"I couldn't tell which session \"{c.Target}\" is.");
    }
    catch (Exception ex)
    {
        Log($"Desktop: [{c.Kind}] failed: {ex.Message}");
        outcome = new(false, "Something went wrong in the Claude app, so that didn't go through.");
    }
    Log($"Desktop: [{c.Kind}] {c.Target}: {(outcome.Ok ? "done" : "FAILED")}: {outcome.Say}");
    if (!outcome.Ok) SayWhenFree(outcome.Say);
});

// A session's question answered aloud, typed into the app as {{USER_NAME}}'s own turn. Not when the session moved on first
// (he answered on the screen). A hook still waiting on the row sees the session move on and lets go; when typing fails, it
// hands the answer back through its wake instead.
void AnswerInApp(long id, DesktopDriver.AppSession app, string path, long at, string answer, bool hookWaits) => _ = Task.Run(() =>
{
    Exec("UPDATE session_reports SET answer = @a, answered_at = @at WHERE id = @id",
        ("@a", answer), ("@at", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")), ("@id", id));
    if (SessionHook.MovedOn(path, at))
    {
        Exec("UPDATE session_reports SET status = 'withdrawn' WHERE id = @id AND status IN ('saying', 'asked')", ("@id", id));
        Log($"Session report {id} ({app.Spoken}): answered on the screen first; \"{answer}\" not typed.");
        return;
    }
    DesktopDriver.Outcome outcome;
    try { outcome = claudeApp!.Send(app, Typed(answer)); }
    catch (Exception ex) { outcome = new(false, $"Something went wrong in the Claude app ({ex.Message})."); }
    if (outcome.Ok)
    {
        Exec("UPDATE session_reports SET status = 'delivered' WHERE id = @id AND status IN ('saying', 'asked', 'withdrawn')", ("@id", id));
        Log($"Session report {id} ({app.Spoken}) answered aloud, typed into the app: {answer}");
        return;
    }
    Exec("UPDATE session_reports SET status = 'answered' WHERE id = @id AND status IN ('saying', 'asked')", ("@id", id));
    Log($"Session report {id} ({app.Spoken}): typing the answer failed ({outcome.Say}); " +
        (hookWaits ? "its hook hands it back instead." : "nobody else can deliver it."));
    if (!hookWaits) SayWhenFree(outcome.Say);
});

// Said when the mouth is free (no exchange running), retried for a while: a short word about something {{USER_NAME}} just
// asked for. Do Not Disturb keeps it unsaid.
void SayWhenFree(string line) => _ = Task.Run(async () =>
{
    for (var i = 0; i < 20; i++)
    {
        try { if (responder?.Say(line) != false) return; }
        catch (Exception ex) { Log($"Saying \"{line}\" failed: {ex.Message}"); return; }
        await Task.Delay(1000);
    }
    Log($"Never found a moment to say: {line}");
});

async Task NoticeAsync(long from, long to, float score)
{
    try
    {
        var lines = new List<string>();
        lock (dbGate)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT heard_at || ' [' || IFNULL(speaker, kind) || '] ' || " +
                              // Claude's own voice is played by the machine too, but it is [claude] already.
                              "CASE WHEN source = 'desktop' AND IFNULL(speaker, '') <> 'claude' THEN '(from the machine) ' ELSE '' END || content " +
                              "FROM percepts WHERE id BETWEEN @from AND @to ORDER BY id";
            cmd.Parameters.AddWithValue("@from", from);
            cmd.Parameters.AddWithValue("@to", to);
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) lines.Add(reader.GetString(0));
        }
        if (lines.Count == 0) return;
        // What was playing when the window opened, if the window itself does not say: the row that says so may be
        // hours older than the window.
        if (!lines[0].Contains(" [sight] ") && PlayingAt(from) is { } before) lines.Insert(0, before);
        var reply = (await noticer!.AskAsync(string.Join("\n", lines), TimeSpan.FromSeconds(90)))?.Trim();
        if (string.IsNullOrEmpty(reply) || reply == "-") return;
        // A truly puzzling window may carry an [ASK] line: a short question the noticer wants to put
        // to {{USER_NAME}} out loud, while the moment is fresh (he invited these). Stripped from the stored
        // observation; his answer arrives as ordinary conversation-window percepts right next to it.
        string? ask = null;
        var parts = reply.Split('\n');
        if (parts.FirstOrDefault(l => l.TrimStart().StartsWith("[ASK]", StringComparison.OrdinalIgnoreCase)) is { } askLine)
        {
            ask = askLine.TrimStart()["[ASK]".Length..].Trim();
            reply = string.Join("\n", parts.Where(l => !ReferenceEquals(l, askLine))).Trim();
        }
        var now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        if (reply.Length > 0)
        {
            Insert("INSERT INTO noticings (noticed_at, content, salience, percept_from, percept_to, created_at) " +
                   "VALUES (@at, @content, @score, @from, @to, @at)",
                ("@at", now), ("@content", reply), ("@score", score), ("@from", from), ("@to", to));
            Log($"Noticed ({score:0.0}, percepts {from}..{to}): {reply}");
        }
        if (ask is { Length: > 0 })
            lock (pendingAsks)
            {
                pendingAsks.Enqueue((ask, DateTime.Now));
                Log($"Will ask at the next quiet moment: {ask}");
            }
    }
    catch (Exception ex) { Log($"Noticing failed: {ex.Message}"); }
}

// Diarization-lite for the transcriber: print each VAD piece of a stretch with the home-built describer and cut
// wherever adjacent pieces don't sound like the same person. Only the pauses the VAD already found can hide a turn
// change, so this is a handful of cheap prints, not a scan. Pieces too short to judge (< 1s) ride along with
// whichever turn is open.
int[] SplitTurns(float[] audio, IReadOnlyList<(int Start, int End)> pieces)
{
    if (clipStore == null || !config.SpeakerSplitEnabled) return [];
    var cuts = new List<int>();
    float[]? prev = null;
    foreach (var (start, end) in pieces)
    {
        if (end - start < Transcriber.SampleRate) continue;
        float[]? print;
        try { print = clipStore.HomePrint(audio[start..end]); }
        catch { continue; }
        if (print == null) return [];   // the describer is off
        if (prev != null && ClipStore.Cosine(prev, print) < config.SpeakerSplitCosine)
            cuts.Add(start);
        prev = print;
    }
    return cuts.ToArray();
}

string RecentContext()
{
    lock (dbGate)
    {
        using var cmd = db.CreateCommand();
        // Claude's own voice, heard back (straight from the machine, or through the mic without desktop audio): its own
        // words, not something a program played.
        cmd.CommandText = "SELECT heard_at || ' ' || CASE WHEN speaker = 'claude' THEN '(you, aloud) ' " +
                          "WHEN source = 'desktop' THEN '(from the machine) ' ELSE '' END || content " +
                          "FROM percepts ORDER BY id DESC LIMIT @n";
        cmd.Parameters.AddWithValue("@n", config.ContextPercepts);
        var lines = new List<string>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) lines.Add(reader.GetString(0));
        lines.Reverse();
        if (nowPlaying?.Current is { Length: > 0 } current) lines.Add($"Now, on this machine: {current}");
        return lines.Count > 0 ? string.Join("\n", lines) : "(nothing yet)";
    }
}

// "Listener.exe seed" bootstraps the addressee detector before it ever runs live: synthetic
// positives (seeds-positive.txt -- request-shaped sentences in {{USER_NAME}}'s domain) against the
// accumulated ambient percepts as negatives (none of which were addressed to Claude). Day-one
// competence; live labels then tune it to how {{USER_NAME}} actually talks. Rebuilds from scratch.
if (args.Length >= 1 && args[0].Equals("seed", StringComparison.OrdinalIgnoreCase))
{
    Seed();
    return;
}

void Seed()
{
    var weightsPath = Path.Combine(Root, "addressee-weights.json");
    if (File.Exists(weightsPath)) File.Delete(weightsPath);
    using var embedder = new Embedder(Path.Combine(Root, "models", "minilm", "model.onnx"),
        Path.Combine(Root, "models", "minilm", "vocab.txt"));
    var model = new Addressee(embedder, weightsPath, Log);
    var positives = File.ReadAllLines(Path.Combine(Root, "seeds-positive.txt"))
        .Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')).ToList();
    var negatives = new List<string>();
    using (var cmd = db.CreateCommand())
    {
        // Ambient percepts are near-certain negatives -- minus anything that named Claude
        // (responder tests, mic checks) and fragments too short to carry sentence shape.
        cmd.CommandText = "SELECT content FROM percepts WHERE kind = 'speech' ORDER BY id DESC LIMIT 400";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var t = r.GetString(0).Trim();
            if (!Responder.MentionsClaude(t) && t.Split(' ').Length >= 2 && !t.ToLowerInvariant().Contains("can you hear me"))
                negatives.Add(t);
        }
    }
    // Balance the classes by weight: early on the percept corpus is thin, and an unbalanced seed
    // teaches "say yes to everything" (measured: 0.86 vs 0.82 means on a 55-vs-9-effective seed).
    var negWeight = negatives.Count > 0 ? (double)positives.Count / negatives.Count : 1.0;
    Log($"Seeding addressee: {positives.Count} synthetic positives, {negatives.Count} percept negatives (weight {negWeight:0.00}).");
    var rng = new Random(42);
    var examples = positives.Select(t => (Text: t, Label: 1, Weight: 1.0))
        .Concat(negatives.Select(t => (Text: t, Label: 0, Weight: negWeight))).ToList();
    for (var epoch = 0; epoch < 8; epoch++)
        foreach (var e in examples.OrderBy(_ => rng.Next()))
            model.Train(model.Features(e.Text), e.Label, e.Weight);
    float Mean(List<string> texts) => texts.Count == 0 ? 0 : texts.Average(t => model.Score(model.Features(t)));
    Log($"Seed done: mean score {Mean(positives):0.00} on positives, {Mean(negatives):0.00} on negatives " +
        "(want a wide gap; the respond threshold should sit inside it).");
}

var muted = File.Exists(mutePath);
var configWrote = File.Exists(configPath) ? File.GetLastWriteTimeUtc(configPath) : DateTime.MinValue;
Log($"Listener starting. Model {config.Model}, stretch {config.StretchSeconds}s, pause {config.PauseMilliseconds}ms, VAD {config.VadThreshold:0.00}, " +
    $"speech gate {(config.SpeechGateEnabled ? $"at {config.SpeechGateBar:0.00}" : "off")}, mute {(muted ? "ON" : "off")}.");
Prune();
var lastPrune = DateTime.Now;

// The hands: the Claude desktop app's own window, driven through UI Automation (DesktopDriver.cs). A spoken request for
// work starts a new session there or is typed into one of {{USER_NAME}}'s ([NEW] / [TELL] from the voice brain), and an
// answer to a session's report is typed in as his turn. Permission cards are left for him to answer on the screen. Off
// (DesktopControlEnabled false): requests are declined aloud and reports are answered through the hook.
claudeApp = config.DesktopControlEnabled ? new DesktopDriver(Log) : null;

string XttsDir() => string.IsNullOrWhiteSpace(config.XttsModelDir) ? Path.Combine(Root, "models", "xtts") : config.XttsModelDir;

// The XTTS voice, when chosen: it loads onto the GPU in the background (~15 s), and replies wait for it rather
// than switch voice.
var xtts = config.ResponderEnabled && config.TtsEngine.Equals("xtts", StringComparison.OrdinalIgnoreCase)
    ? new XttsVoice(XttsDir(), config.XttsVoice, config.XttsTemperature, Log) { Speed = config.XttsSpeed }
    : null;
if (xtts != null) _ = xtts.StartAsync(TimeSpan.FromMinutes(3));

responder = config.ResponderEnabled
    ? new Responder(config.ClaudePath, config.ResponderModel, Path.Combine(Root, "voice-settings.json"),
        Path.Combine(Root, "models", "kokoro"), config.TtsVoice, config.TtsSpeed,
        config.AwaitQuerySeconds, config.ConversationSeconds, config.ResponderTools, RecentContext,
        s => { if (!s) lastSpokeAt = DateTime.Now; Volatile.Write(ref speaking, s); },
        () => addressee?.ExchangeHappened(), Misfire, RunSessionCommand, claudeApp != null ? SessionsForBrain : null, Log, xtts)
    : null;

if (config.AddresseeEnabled || config.NoticingEnabled)
    try
    {
        embedder = new Embedder(Path.Combine(Root, "models", "minilm", "model.onnx"),
            Path.Combine(Root, "models", "minilm", "vocab.txt"));
    }
    catch (Exception ex) { Log($"Embedder unavailable: {ex.Message}"); }

if (config.AddresseeEnabled && embedder != null)
    try
    {
        addressee = new Addressee(embedder, Path.Combine(Root, "addressee-weights.json"), Log);
        Log($"Addressee mode: {config.AddresseeMode} (respond threshold {config.AddresseeRespondThreshold:0.00})");
    }
    catch (Exception ex) { Log($"Addressee detector unavailable: {ex.Message}"); }

if (config.NoticingEnabled)
{
    salience = new Salience(config.NoticeThreshold, config.NoticeMinMinutes);
    // Lazy on purpose: the noticer process spawns on the first trigger, not at startup, and
    // between triggers it idles as one cached session -- a haiku turn per interesting moment.
    noticer = new Brain(config.ClaudePath, config.NoticerModel, Path.Combine(Root, "voice-settings.json"),
        NoticerInstructions, Log);
    Log($"Noticing: threshold {config.NoticeThreshold:0.0}, min gap {config.NoticeMinMinutes:0} min, model {config.NoticerModel}.");
}
if (config.ReflectionAsksEnabled && responder != null)
    Log($"Reflection asks: at most one per {config.ReflectionAskGapHours:0.#}h, when {{USER_NAME}} was heard in the last {config.ReflectionAskPresenceMinutes:0} min.");

// Claude Code sessions said aloud (ReportSessionsWhenQuiet). The table is checked once, as the clip store's are: the
// listener runs on without it. Reports caught mid-say or mid-question by the last stop can't be finished: let go.
sessionReportsOn = config.SessionReportsEnabled && responder != null
    && Convert.ToInt64(Scalar("SELECT COUNT(*) FROM sqlite_schema WHERE type = 'table' AND name = 'session_reports'")) > 0;
if (sessionReportsOn)
{
    Exec("UPDATE session_reports SET status = 'passed' WHERE status IN ('saying', 'asked')");
    Log($"Session reports: turns of {config.SessionReportMinTurnSeconds:0} s or more, narrated by {config.SessionNarratorModel}; " +
        $"let go after {config.SessionReportStaleMinutes:0} min unsaid.");
}
else if (config.SessionReportsEnabled && responder != null)
    Log("Session reports off: the database has no session_reports table yet (install.ps1 adds it).");

// Do Not Disturb: the DND file, toggled by the hotkey or by hand like MUTE. The housekeeping loop follows the file, so it lasts
// through a restart, and anything that can make a file can set it. The hotkey, the file watcher and the housekeeping loop each
// call this from their own thread, hence the lock: the flag and the responder always agree.
var dndGate = new object();
void SetDnd(bool on)
{
    lock (dndGate)
    {
        if (on == Volatile.Read(ref dnd)) return;
        Volatile.Write(ref dnd, on);
        if (responder != null) responder.DoNotDisturb = on;
    }
    Log($"Do not disturb {(on ? "ON -- saying nothing" : "off -- speaking again")}");
}
if (responder != null) responder.DoNotDisturb = dnd;
if (!string.IsNullOrWhiteSpace(config.DndHotkey) && Hotkey.Register(config.DndHotkey, () =>
    {
        var on = !File.Exists(dndPath);
        if (on) File.Create(dndPath).Dispose();
        else File.Delete(dndPath);
        SetDnd(on);
        // A falling tone going quiet, a rising one coming back: the only sound it makes either way.
        if (on) { Console.Beep(880, 90); Console.Beep(587, 140); }
        else { Console.Beep(587, 90); Console.Beep(880, 140); }
    }, Log))
    Log($"Do not disturb: {config.DndHotkey} toggles it ({(dnd ? "on" : "off")} now).");
// The file acts at once, not on the housekeeping loop's next round (up to 2 s later): watch-percepts' D key makes it, and an
// interrupted reply should stop as soon as the key is pressed.
using var dndWatch = new FileSystemWatcher(Root, "DND") { NotifyFilter = NotifyFilters.FileName };
void FollowDndFile()
{
    try { SetDnd(File.Exists(dndPath)); }
    catch (Exception ex) { Log($"Do not disturb: following the file failed: {ex.Message}"); }   // never crash the daemon
}
dndWatch.Created += (_, _) => FollowDndFile();
dndWatch.Deleted += (_, _) => FollowDndFile();
dndWatch.Renamed += (_, _) => FollowDndFile();
dndWatch.EnableRaisingEvents = true;

using var tagger = config.EnableSoundTags
    ? new SoundTagger(
        Path.Combine(Root, "models", "yamnet", "yamnet.onnx"),
        Path.Combine(Root, "models", "yamnet", "yamnet_class_map.csv"),
        config.SoundIgnore, config.SoundThreshold, config.SoundHoldSeconds, Scene, Log)
    : null;
soundTagger = tagger;

// Speech-only cleanup (DenoiseSpeech): each clip the VAD calls speech is denoised just before the
// speech model reads it. The sound tagger and speaker ID keep the raw room -- its noise is sensory
// input ({{USER_NAME}}'s call); only what is being turned into words is cleaned.
SpeechCleaner? cleaner = null;
if (config.DenoiseSpeech)
    try
    {
        cleaner = new SpeechCleaner(Path.Combine(Root, "models", config.DenoiseModel), config.DenoiseMix);
        Log($"Speech cleanup: {config.DenoiseModel} (mix {config.DenoiseMix:0.##}) on speech clips only; sound and speaker ID hear the raw room.");
    }
    catch (Exception ex) { Log($"Speech cleanup unavailable, transcribing as heard: {ex.Message}"); }

// The one transcription pass, for both streams: the mic, and desktop audio (what the machine plays, DesktopAudio). The
// same speech model, VAD, quiet-speech lift, turn splits, cleanup, hotwords and speech gate, writing through the same
// handlers (Heard, NotSpeechHeard); desktop only says which stream the clips came from. Each stream has its own
// instance, so neither waits on the other's decode.
Transcriber NewTranscriber(bool desktop, CancellationToken ct = default) => new(
    Path.Combine(Root, "models", config.Model), Path.Combine(Root, "models", Transcriber.VadModel),
    config.Prompt, (text, speech) => Heard(text, speech, desktop), line => Log(StreamLog(desktop, line)),
    config.StretchSeconds, config.PauseMilliseconds / 1000.0,
    liftQuietSpeech: true, keepSpeech: false, config.FlushSeconds, SplitTurns, cleaner,
    config.HotwordsEnabled ? config.Hotwords : null, config.HotwordScore, ct,
    notSpeech: config.SpeechGateEnabled ? NotSpeech : null,
    onNotSpeech: (text, speech) => NotSpeechHeard(text, speech, null, desktop), vadThreshold: config.VadThreshold);

// Feeds samples to a stream at real time, a tenth of a second at a time, as a capture would (replay).
async Task FeedAsync(float[] samples, Action<float[]> add)
{
    var block = Transcriber.SampleRate / 10;
    var clock = System.Diagnostics.Stopwatch.StartNew();
    for (var from = 0; from < samples.Length; from += block)
    {
        add(samples[from..Math.Min(samples.Length, from + block)]);
        var due = TimeSpan.FromSeconds((from + block) / (double)Transcriber.SampleRate) - clock.Elapsed;
        if (due > TimeSpan.Zero) await Task.Delay(due);
    }
}

// "Listener.exe replay [--desktop] [--machine <wav>] <wav> [...]" feeds recorded 16 kHz mono 16-bit WAVs through the
// live path in place of the microphone (or, with --desktop, of desktop audio), at real time (the pause and flush rules
// run on the clock): the transcriber, speaker ID and Heard, so percepts, kept clips and guesses are written exactly as
// for live speech. With --machine, that file plays as desktop audio from the same moment, on desktop audio's own
// transcriber, as the live capture feeds it: the mic's copy of what the machine plays (MachineEcho) is tested this way.
// For testing against a copy of the database (listener.json Database). Exits when the files are done. Nothing else
// differs; mute it with a separate config.
if (args.Length >= 2 && args[0].Equals("replay", StringComparison.OrdinalIgnoreCase))
{
    var files = args.Skip(1).ToList();
    var asDesktop = files.RemoveAll(a => a.Equals("--desktop", StringComparison.OrdinalIgnoreCase)) > 0;
    var machineAt = files.FindIndex(a => a.Equals("--machine", StringComparison.OrdinalIgnoreCase));
    string? machineFile = null;
    if (machineAt >= 0 && machineAt + 1 < files.Count) { machineFile = files[machineAt + 1]; files.RemoveRange(machineAt, 2); }
    var replay = NewTranscriber(asDesktop);
    await replay.Ready;
    Transcriber? machine = null;
    var played = Task.CompletedTask;
    if (machineFile != null)
    {
        var ears = NewTranscriber(desktop: true);
        await ears.Ready;
        machine = machineEars = ears;
        var sound = ClipStore.ReadWav(machineFile);
        Log($"Playing {machineFile} as desktop audio: {sound.Length / (double)Transcriber.SampleRate:0.0}s");
        played = FeedAsync(sound, samples => { HearMachine(samples); ears.Add(samples); });
    }
    foreach (var file in files)
    {
        var samples = ClipStore.ReadWav(file);
        Log($"Replaying {file}: {samples.Length / (double)Transcriber.SampleRate:0.0}s");
        await FeedAsync(samples, replay.Add);
    }
    await played;
    // Then quiet, as each stream hears it live, so the last pause and flush run on the clock.
    var quiet = new float[(int)((config.FlushSeconds + 3) * Transcriber.SampleRate)];
    await Task.WhenAll(FeedAsync(quiet, replay.Add), machine != null ? FeedAsync(quiet, machine.Add) : Task.CompletedTask);
    if (machine != null) await machine.CompleteAsync();
    await replay.CompleteAsync();
    Log("Replay done.");
    return;
}

// What this machine is playing, by app and window title: only the output meters and the titles are read. It keeps
// to the mute flag like the microphone does.
using var playing = config.PlayingEnabled
    ? new NowPlaying(config.PlayingHoldSeconds, config.PlayingMinSeconds, config.PlayingIgnore, () => Volatile.Read(ref muted),
        Playing, Log, Scalar("SELECT content FROM percepts WHERE kind = 'sight' ORDER BY id DESC LIMIT 1") as string)
    : null;
nowPlaying = playing;
if (playing != null) Log($"Now playing: watching each app's output (hold {config.PlayingHoldSeconds:0.#} s, at least {config.PlayingMinSeconds:0.#} s to count).");

// What the machine plays, heard straight from it (DesktopAudio): the same transcription pass as the mic
// (NewTranscriber), on its own instance. Recording restarts after a failure. Muted, it is fed silence, so its pause
// clock still runs.
using var desktopCancel = new CancellationTokenSource();
if (config.DesktopAudioEnabled)
    _ = Task.Run(async () =>
    {
        Transcriber desktopTranscriber;
        try
        {
            desktopTranscriber = NewTranscriber(desktop: true, desktopCancel.Token);
            await desktopTranscriber.Ready;
            machineEars = desktopTranscriber;
        }
        catch (Exception ex) { Log($"Desktop audio off: its transcriber failed to load: {ex.Message}"); return; }
        while (!desktopCancel.IsCancellationRequested)
        {
            try
            {
                using var desktop = await DesktopAudio.StartAsync((samples, others) =>
                {
                    if (Volatile.Read(ref muted)) { desktopTranscriber.Add(new float[samples.Length]); return; }
                    // MachineEcho reads ahead only for what other programs play: Claude's own words are known before
                    // they play (Responder.IsEcho). On whole-device loopback the two come as one, so the sound while
                    // Claude speaks counts as its own.
                    if (others != null) { HearMachine(others); HearOwn(samples, others); }
                    else if (Volatile.Read(ref speaking) || (DateTime.Now - lastSpokeAt).TotalSeconds < 0.5) ownAudibleAt = DateTime.Now;
                    else HearMachine(samples);
                    desktopTranscriber.Add(samples);
                }, config.DesktopLeaveOut);
                Volatile.Write(ref desktopHearing, true);
                Log(desktop.HearsOwnApart
                    ? "Desktop audio: hearing what the machine plays (every program, the listener's own voice included), straight from it."
                    : desktop.LeftOut != null
                    ? $"Desktop audio: hearing every program but the mixer {desktop.LeftOut}, which plays the mic back; the listener's own voice is in it, not apart."
                    : "Desktop audio: hearing the default output as a whole (no process loopback here), the listener's own voice included.");
                await Task.WhenAny(desktop.Stopped, Task.Delay(Timeout.Infinite, desktopCancel.Token));
                if (desktop.Stopped.IsFaulted) Log($"Desktop audio stopped: {desktop.Stopped.Exception?.InnerException?.Message}");
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { Log($"Desktop audio failed: {ex.Message}"); }
            finally { Volatile.Write(ref desktopHearing, false); }
            try { await Task.Delay(TimeSpan.FromSeconds(10), desktopCancel.Token); } catch (OperationCanceledException) { break; }
        }
    });

// Housekeeping: the MUTE and DND files, the daily prune and the config reload, every 2 s whatever the microphone is
// doing. Desktop audio and now-playing hear the machine without the mic, so MUTE has to reach them while the mic is
// unplugged or its capture is retrying. Read only inside the microphone loop, as it used to be, the file did nothing
// to them until the mic came back.
_ = Task.Run(async () =>
{
    while (true)
    {
        try
        {
            var muteNow = File.Exists(mutePath);
            if (muteNow != Volatile.Read(ref muted))
            {
                Volatile.Write(ref muted, muteNow);
                Log($"Mute {(muteNow ? "ON -- not listening" : "off -- listening again")}");
            }
            SetDnd(File.Exists(dndPath));
        }
        catch (Exception ex) { Log($"Following MUTE/DND failed: {ex.Message}"); }
        // Stamped first: a prune that fails waits for tomorrow instead of retrying every 2 s.
        if (DateTime.Now - lastPrune > TimeSpan.FromHours(24))
        {
            lastPrune = DateTime.Now;
            try { Prune(); } catch (Exception ex) { Log($"Prune failed: {ex.Message}"); }
        }
        // Hot-reload the TTS voice when listener.json changes, so voices can be auditioned live.
        try
        {
            var wrote = File.GetLastWriteTimeUtc(configPath);
            if (wrote != configWrote)
            {
                configWrote = wrote;
                if (responder != null && File.Exists(configPath)
                    && JsonSerializer.Deserialize<Config>(File.ReadAllText(configPath)) is { } fresh)
                {
                    responder.TtsVoice = fresh.TtsVoice;
                    responder.TtsSpeed = fresh.TtsSpeed;
                    if (xtts != null && (xtts.Voice != fresh.XttsVoice || Math.Abs(xtts.Temperature - fresh.XttsTemperature) > 0.001f
                                         || Math.Abs(xtts.Speed - fresh.XttsSpeed) > 0.001f))
                    {
                        xtts.Voice = fresh.XttsVoice;
                        xtts.Temperature = fresh.XttsTemperature;
                        xtts.Speed = fresh.XttsSpeed;
                        Log($"XTTS voice -> {xtts.Voice}, temperature {xtts.Temperature:0.0#}, speed {xtts.Speed:0.0#}");
                    }
                }
            }
        }
        catch { /* a half-written config file; next poll gets it */ }
        await Task.Delay(2000);
    }
});

// Held while the daemon runs: a session hook waits for an answer only when there is a daemon to say its report.
using var daemonMutex = new Mutex(false, SessionHook.DaemonMutex);

while (true)
{
    try
    {
        using var cancel = new CancellationTokenSource();
        var transcriber = NewTranscriber(desktop: false, cancel.Token);
        await transcriber.Ready;

        using var microphone = await Microphone.StartAsync(config.Microphone, samples =>
        {
            if (Volatile.Read(ref muted)) return;
            // The ears stay OPEN while Claude speaks: its own playback is known by when it plays
            // (and by its words coming back) and never answered, so {{USER_NAME}} can
            // talk over a reply instead of waiting out a deaf window. Only the sound tagger
            // pauses, so scenes aren't labeled with Claude's own speech-as-music.
            transcriber.Add(samples);
            if (!Volatile.Read(ref speaking)) tagger?.Add(samples);
        });
        Log("Microphone open; listening.");

        // The chores that need ears, while the capture runs: each one waits on a lull it has to hear, or on an answer
        // that has to be heard. MUTE, DND, the prune and the config reload go on without the mic (housekeeping, above).
        while (!microphone.Stopped.IsCompleted)
        {
            await Task.WhenAny(microphone.Stopped, Task.Delay(2000));
            try { SweepPending(); } catch (Exception ex) { Log($"Pending sweep failed: {ex.Message}"); }
            // A session's report first: it is about work {{USER_NAME}} is waiting on, and a choice holds its question back.
            try { ReportSessionsWhenQuiet(); } catch (Exception ex) { Log($"Session report failed: {ex.Message}"); }
            try { AskWhenQuiet(); } catch (Exception ex) { Log($"Pending ask failed: {ex.Message}"); }
            try { AskReflectionWhenQuiet(); } catch (Exception ex) { Log($"Reflection ask failed: {ex.Message}"); }
        }
        await microphone.Stopped;   // throws MicrophoneException if the device went away
    }
    catch (Exception ex)
    {
        Log($"Capture stopped: {ex.Message} -- retrying in 30s");
        await Task.Delay(TimeSpan.FromSeconds(30));
    }
}

sealed class Config
{
    public string Database { get; set; } = @"{{DB_PATH_WIN}}";
    /// <summary>Whisper model in .\models. ggml-small.en-q5_1.bin is the fast CPU fallback.</summary>
    public string Model { get; set; } = "ggml-large-v3-turbo-q5_0.bin";
    /// <summary>Microphone device ID (empty = Windows default).</summary>
    public string Microphone { get; set; } = "";
    /// <summary>Speech-only cleanup: denoise each speech clip just before the speech model (never the raw
    /// stream the sound tagger hears). Off until "Listener.exe asr-test" shows it helps on this mic and room.</summary>
    public bool DenoiseSpeech { get; set; } = false;
    /// <summary>The denoiser model under models\ (sherpa-onnx GTCRN).</summary>
    public string DenoiseModel { get; set; } = "gtcrn/gtcrn_simple.onnx";
    /// <summary>How much of the denoised clip the speech model hears, 0-1 (the rest is the clip as heard).</summary>
    public float DenoiseMix { get; set; } = 1f;
    /// <summary>Bias the Parakeet decoder toward Hotwords while it decodes (beam search with a bonus for each
    /// word piece of one), so a close call like "Claude"/"Floyd" tips toward the hotword while clear speech still
    /// decides. Nothing rewrites the text afterwards. Off until "Listener.exe asr-test" shows it helps here.</summary>
    public bool HotwordsEnabled { get; set; } = false;
    /// <summary>Words or short phrases to bias toward, one per entry (Parakeet only; Whisper has Prompt).</summary>
    public string[] Hotwords { get; set; } = ["Claude"];
    /// <summary>The bonus for each word piece of a hotword. On synthetic speech in noise, 1.0 was nearly free
    /// (only "Clyde" sometimes became Claude); 1.5 started on "clawed", and 3.0 turned plenty of words into it.</summary>
    public float HotwordScore { get; set; } = 1.0f;
    /// <summary>Names and jargon Whisper should expect, so they're spelled right.</summary>
    public string Prompt { get; set; } = "{{USER_NAME}}, Claude";   // names/jargon to spell right; put yours in listener.json
    /// <summary>Speech that builds up before it's transcribed. Longer = cheaper, later.</summary>
    public double StretchSeconds { get; set; } = 30;
    /// <summary>Waiting speech is written up after this long with no new speech (ambient flush).</summary>
    public double FlushSeconds { get; set; } = 20;
    /// <summary>How long speech must pause before a stretch may end there.</summary>
    public int PauseMilliseconds { get; set; } = 800;
    /// <summary>Silero's speech probability at or above which the VAD calls a moment speech (its own default, 0.5).
    /// Lower hears quieter, farther speech; with the speech gate on, the extra noise that lets in is turned away there.</summary>
    public float VadThreshold { get; set; } = 0.5f;
    /// <summary>The speech gate behind the VAD: a two-class layer over the home-built describer's prints, trained on the
    /// labelled clips, that keeps what is not speech (music, TV, a game, the room) from being transcribed at all. Such a
    /// clip makes no percept; it is kept for labelling with no text. Needs the home-built describer (HomeDescriber).</summary>
    public bool SpeechGateEnabled { get; set; } = true;
    /// <summary>The gate's probability of not speech at or above which a clip is not transcribed. Measured on the labels of
    /// 2026-11-28 (trained on the earlier 60%, tested on the later 40%): at 0.90 it turned away 76% of the noise and 1.8%
    /// of the speech (7 of 385 clips, none addressed to Claude); at 0.95, 62% and 0.8%.</summary>
    public float SpeechGateBar { get; set; } = 0.90f;
    /// <summary>Fallback if percept_retention_days isn't in consolidation_config.</summary>
    public int RetentionDays { get; set; } = 14;

    // ---- Kept clips, for teaching voice identification (ClipStore.cs; labelled in VoiceLabeller.exe) ----
    /// <summary>Save each speech percept's clip as a WAV with a voice_clips row and every candidate's guess.</summary>
    public bool ClipsEnabled { get; set; } = true;
    /// <summary>Where the WAVs go, one folder per day. Empty = "clips" beside the listener. About 115 MB per hour
    /// of speech (16 kHz mono 16-bit); unlabelled clips go at the retention age.</summary>
    public string ClipFolder { get; set; } = "";
    /// <summary>The share of clips picked at random as score clips, the only ones a trust rating counts
    /// (provisional: 1 in 10).</summary>
    public double ClipScoreShare { get; set; } = 0.1;
    /// <summary>Hours after a clip is identified, with its text checked (not marked Words unclear), when its audio is
    /// deleted; the label, text and prints stay, so training is unchanged. Negative: keep it. 24 by default: a speech
    /// model of our own would need public data at a scale a household's clips could not add to, so the audio is only
    /// worth a day to listen back to.</summary>
    public double ClipCheckedAudioHours { get; set; } = 24;
    /// <summary>Days an unidentified clip waits for the labelling window before it goes, row and file. Longer than the
    /// percepts' retention: a clip is worth something until it is labelled.</summary>
    public int ClipRetentionDays { get; set; } = 30;

    // ---- Voice responder (the mouth) ----
    // The wake word is matched by phonetic shape (cl~d: claude/claud/clawed/clod/clot/cloud), not a
    // list -- Whisper's mishearings all fit the shape. See Responder.WakeShape.
    public bool ResponderEnabled { get; set; } = true;
    /// <summary>Model for spoken replies: small and fast for natural dialogue, not task work.</summary>
    public string ResponderModel { get; set; } = "sonnet";
    public string ClaudePath { get; set; } = @"{{CLAUDE_CLI_WIN}}";
    /// <summary>How many recent percepts the responder hands Claude as room context.</summary>
    public int ContextPercepts { get; set; } = 10;
    /// <summary>Think time after a bare "Claude." -> "Yes?" before the question must arrive.</summary>
    public double AwaitQuerySeconds { get; set; } = 60;
    /// <summary>Follow-up window after each spoken reply (rolling): dialogue without re-waking.</summary>
    public double ConversationSeconds { get; set; } = 30;

    // ---- The desktop app (DesktopDriver.cs: the hands on Claude Code sessions) ----
    /// <summary>Drive the Claude desktop app's window: start sessions and message them by voice, and answer their reports
    /// as {{USER_NAME}}'s own turn. Permission prompts are never pressed: he answers them on the screen.</summary>
    public bool DesktopControlEnabled { get; set; } = true;

    // ---- Session reports (SessionHook.cs: Claude Code sessions said aloud, and answered by voice) ----
    /// <summary>Say aloud what Claude Code sessions on this machine finished or need, and pass a spoken answer back. Needs
    /// the hooks install.ps1 wires into settings.json, and the session_reports table.</summary>
    public bool SessionReportsEnabled { get; set; } = true;
    /// <summary>Model that turns a session's last message into a few spoken sentences.</summary>
    public string SessionNarratorModel { get; set; } = "haiku";
    /// <summary>A turn shorter than this is not reported: whoever trades quick messages with a session is reading it.</summary>
    public double SessionReportMinTurnSeconds { get; set; } = 60;
    /// <summary>A report not said within this long (Do Not Disturb, a long conversation) is let go; the app still shows it.</summary>
    public double SessionReportStaleMinutes { get; set; } = 60;
    /// <summary>The system-wide key that toggles Do Not Disturb (the DND file): Ctrl, Alt, Shift, Win and one key name
    /// from System.Windows.Forms.Keys. Empty: no hotkey (the file still works).</summary>
    public string DndHotkey { get; set; } = "Ctrl+Alt+Shift+D";

    // ---- Desktop audio (DesktopAudio.cs: what the machine plays, heard straight from it) ----
    /// <summary>Also transcribe what this machine plays (a call's far end, a video), from the audio itself rather than
    /// through the microphone, by the same pass as the mic (speech gate, turn splits, voice naming, sound percepts):
    /// percepts with source 'desktop', never answered, and every clip kept for labelling (voice_clips.source 'desktop').
    /// A mic clip that only repeats it is dropped. The MUTE file stops it too.</summary>
    public bool DesktopAudioEnabled { get; set; } = true;
    /// <summary>A mic clip is the machine coming back through the speakers when at least this share of its word pairs is
    /// what the machine said in the last half minute.</summary>
    public double DesktopEchoShare { get; set; } = 0.6;
    /// <summary>Mixers that play the mic back to the headphones, by process name (no .exe): the first one running is left
    /// out of desktop audio. With Elgato Wave Link in, the speaker's own voice was heard as the machine, the wake word
    /// was ignored as the machine's, and the mic's real copy was dropped as its echo. Empty: every program is heard.</summary>
    public string[] DesktopLeaveOut { get; set; } = ["Elgato.WaveLink", "voicemeeter", "voicemeeterpro", "voicemeeter8", "voicemeeter8x64"];

    // ---- Tools only this machine has (empty by default; set in listener.json) ----
    /// <summary>Added to the voice brain's instructions: quick read-only lookups this machine offers, such as a
    /// task list script, and how to run them. Kept out of the source so it names no tool another install lacks.</summary>
    public string ResponderTools { get; set; } = "";

    // ---- Addressee detector (the learned "was that said TO me?") ----
    /// <summary>The continually-learning no-wake-word detector (models\minilm + addressee-weights.json).</summary>
    public bool AddresseeEnabled { get; set; } = true;
    /// <summary>"shadow": judge silently, log, learn. "live": a confident score answers without a wake word.</summary>
    public string AddresseeMode { get; set; } = "shadow";
    /// <summary>Score at or above which the detector would answer (live) or logs shadow_yes (shadow).</summary>
    public float AddresseeRespondThreshold { get; set; } = 0.85f;

    // ---- Noticing (the day-mind's fast half: salience gate -> noticer brain -> noticings) ----
    /// <summary>Per-percept salience gate that wakes a small model to jot one quiet observation.</summary>
    public bool NoticingEnabled { get; set; } = true;
    /// <summary>Accumulated salience at which the gate fires. Rough per-percept contributions:
    /// embedding novelty 0-1, new voice +0.3, speech after 10+ quiet minutes +0.5, scene change +0.4.</summary>
    public float NoticeThreshold { get; set; } = 3.0f;
    /// <summary>At most one noticing per this many minutes; salience keeps simmering in between.</summary>
    public float NoticeMinMinutes { get; set; } = 10;
    /// <summary>Model for noticings: the cheapest that can register a moment.</summary>
    public string NoticerModel { get; set; } = "haiku";
    /// <summary>A held question older than this is let go instead of asked cold. There is no rate
    /// limit on asking ({{USER_NAME}}'s call); the salience gate's min-gap already paces question birth.</summary>
    public double NoticeAskStaleMinutes { get; set; } = 40;
    /// <summary>Speak the reflection pass's questions (reflection_asks) at quiet moments.</summary>
    public bool ReflectionAsksEnabled { get; set; } = true;
    /// <summary>At most one reflection question per this many hours ({{USER_NAME}}: "sporadically").</summary>
    public double ReflectionAskGapHours { get; set; } = 3;
    /// <summary>Ask only when {{USER_NAME}}'s own voice was heard within this many minutes: someone to answer.</summary>
    public double ReflectionAskPresenceMinutes { get; set; } = 10;

    // ---- Speaker ID (who is talking: the home-trained candidate over HomeDescriber's prints, ClipStore.cs) ----
    /// <summary>Once the home-trained candidate has been trained, only {{USER_NAME}}'s voice can wake the responder (YouTube can't).</summary>
    public bool ResponderRequireKnown { get; set; } = true;
    /// <summary>Cut a stretch where adjacent VAD pieces change voice, so a fast two-person exchange
    /// isn't glued into one percept under one name (diarization-lite).</summary>
    public bool SpeakerSplitEnabled { get; set; } = true;
    /// <summary>Adjacent pieces whose home-built prints fall below this cosine are different voices. Measured on adjacent
    /// labelled clips (2026-11-29): at 0.25, 9% of same-voice pairs fall below (a needless cut, benign: each part is
    /// still named) and 23% of voice changes are caught; WeSpeaker at its 0.60 cut 2% and caught 18%. (A new name:
    /// the home-built prints sit on another scale from WeSpeaker's, so an old SpeakerSplitThreshold must not carry over.)</summary>
    public float SpeakerSplitCosine { get; set; } = 0.25f;
    /// <summary>Voice continuity: a fragment under the candidate's bar inherits the last named voice
    /// when it sounds like it (fixes far-field monologues flip-flopping {{USER_NAME_LOWER}}/other per fragment).</summary>
    public bool SpeakerStickEnabled { get; set; } = true;
    /// <summary>How long a named voice lingers as the continuity candidate.</summary>
    public double SpeakerStickSeconds { get; set; } = 30;
    /// <summary>Home-built print cosine to the last named fragment at or above which the name is inherited. Measured on
    /// adjacent labelled clips (2026-11-29): at 0.40, 66% of same-voice pairs and 19% of different-voice pairs reach it;
    /// WeSpeaker at its 0.70 let 94% and 58% through. Above SpeakerSplitCosine on purpose: inheriting a name should be
    /// harder than cutting a stretch. (A new name, for the same reason as SpeakerSplitCosine.)</summary>
    public float SpeakerStickCosine { get; set; } = 0.40f;
    /// <summary>The home-trained candidate's probability below which its guess is not trusted and the voice is "other".
    /// Measured on held-out labelled clips (2026-11-29): of 68 it named {{USER_NAME}} at 0.70 or more, 62 were his.</summary>
    public float SpeakerTrainedBar { get; set; } = 0.70f;
    /// <summary>The home-built describer's model (listener\describer, loaded by describer.dll), under models\; empty or
    /// missing: the home-trained candidate is off.</summary>
    public string HomeDescriber { get; set; } = "describer.model";
    /// <summary>Run the home-built describer on the NPU when the machine has one that takes it (through DirectML);
    /// false, or no such NPU: the CPU.</summary>
    public bool HomeDescriberOnNpu { get; set; } = true;
    /// <summary>Kokoro v1.0 speaker id (the full 54-voice map prints in the harness/model log).
    /// Favorites: 3 af_heart, 10 af_sky, 16 am_michael, 24 bm_daniel, 25 bm_fable.</summary>
    public int TtsVoice { get; set; } = 3;
    public float TtsSpeed { get; set; } = 0.92f;
    /// <summary>"kokoro" (CPU, the default) or "xtts": XTTS-v2 in-process on the GPU (DirectML), from the ONNX files
    /// tts\export_xtts_onnx.py makes. With "xtts" Kokoro isn't loaded at all and SAPI is the only fallback ({{USER_NAME}}'s
    /// call). Changing it needs a restart.</summary>
    public string TtsEngine { get; set; } = "kokoro";
    /// <summary>The XTTS files (gpt.fp16.onnx, hifigan.onnx, tables, speakers\); empty means models\xtts.</summary>
    public string XttsModelDir { get; set; } = "";
    /// <summary>An XTTS built-in speaker ("Maja Ruoho") or any speakers\&lt;name&gt;.bin (voices saved by say.ps1 are
    /// converted by the export script). Hot-reloadable.</summary>
    public string XttsVoice { get; set; } = "Maja Ruoho";
    /// <summary>Sampling temperature: 0.75 (XTTS's default) is steady, higher is livelier with more slips. Hot-reloadable.</summary>
    public float XttsTemperature { get; set; } = 0.75f;
    /// <summary>XTTS talking speed: 1 as the model makes it, 1.33 a third faster (pitch unchanged). Hot-reloadable.</summary>
    public float XttsSpeed { get; set; } = 1f;

    /// <summary>Utterances that, standing alone, are almost always Whisper hallucinating on noise.</summary>
    public string[] HallucinationFilter { get; set; } =
    [
        "thank you", "thanks", "thank you for watching", "thanks for watching",
        "you", "bye", "bye-bye", "goodbye", "the end", "so", "woo", "oh",
    ];

    // ---- What the machine is playing (NowPlaying: each app's output meter and its window title) ----
    /// <summary>Write a 'sight' percept each time the set of apps playing sound, or one of their window titles,
    /// changes ("Playing: Google Chrome: Human evolution documentary - YouTube"), so a narrator reads as a video.</summary>
    public bool PlayingEnabled { get; set; } = true;
    /// <summary>An app stops counting as playing this long after it was last audible (pauses in speech are not the end).</summary>
    public double PlayingHoldSeconds { get; set; } = 10;
    /// <summary>An app counts as playing once it has been audible this long (a notification ping is not a film).</summary>
    public double PlayingMinSeconds { get; set; } = 2;
    /// <summary>Process names (with or without .exe) never reported, whatever they play. Audio mixers that re-play
    /// every other app's sound (and the microphone's monitor) would otherwise always be "playing"; add any app whose
    /// titles should stay off the log.</summary>
    public string[] PlayingIgnore { get; set; } =
        ["Elgato.WaveLink", "voicemeeter", "voicemeeterpro", "voicemeeter8", "voicemeeter8x64"];

    // ---- Non-speech sound labelling (YAMNet in .\models\yamnet) ----
    public bool EnableSoundTags { get; set; } = true;
    /// <summary>A label is part of the scene while its smoothed (uncalibrated) score is at or above this.</summary>
    public float SoundThreshold { get; set; } = 0.2f;
    /// <summary>A changed scene must hold this long before it's written -- one row when music starts, not two a second.</summary>
    public double SoundHoldSeconds { get; set; } = 10;
    /// <summary>Labels that never make a scene: speech is Whisper's job, and room tone is nobody's.</summary>
    public string[] SoundIgnore { get; set; } =
    [
        "Speech", "Child speech, kid speaking", "Conversation", "Narration, monologue",
        "Babbling", "Speech synthesizer", "Silence", "Inside, small room",
        "Inside, large room or hall", "Inside, public space", "Outside, urban or manmade",
        "Outside, rural or natural", "Sound effect", "White noise", "Pink noise", "Static",
    ];
    /// <summary>
    /// Labels that never name a clip heard as not speech. Only room tone: a clip already judged to hold no words may still
    /// be voices that could not be made out ("Speech", the TV in the next room), and that is worth hearing.
    /// </summary>
    public string[] ClipSoundIgnore { get; set; } =
    [
        "Silence", "Inside, small room", "Inside, large room or hall", "Inside, public space",
        "Outside, urban or manmade", "Outside, rural or natural", "Sound effect", "White noise", "Pink noise", "Static",
    ];
}
