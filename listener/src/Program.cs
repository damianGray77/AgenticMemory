using System.Text.Json;
using Listener;
using Microsoft.Data.Sqlite;

// Listener -- Claude's ambient hearing (see percepts in claude_memory_schema.sql).
// Captures the default microphone continuously (WASAPI -> Silero VAD -> Whisper, the
// pipeline proven in EmailTodo), and writes each stretch of transcribed speech as a
// row in the percepts table of the claude_memory database. Each speech clip is also
// kept as a WAV for teaching voice identification (ClipStore.cs: voice_clips, with
// every candidate's guess in voice_guesses; labelled in VoiceLabeller.exe).
// A file named MUTE in the root directory silences capture while it exists.
// Rows older than percept_retention_days (consolidation_config) are pruned daily,
// unlabelled clips with them.

const string Root = @"{{LISTENER_ROOT_WIN}}";
var configPath = Path.Combine(Root, "listener.json");
var mutePath = Path.Combine(Root, "MUTE");
var config = File.Exists(configPath)
    ? JsonSerializer.Deserialize<Config>(File.ReadAllText(configPath)) ?? new Config()
    : new Config();

// "Listener.exe enroll <name> [variant]" records ~25s of the named person reading aloud and saves
// their voice fingerprint; the always-on daemon then tags their percepts by name. Run it in a visible
// terminal while the daemon keeps running (capture is shared); the daemon is muted meanwhile.
// A variant ("laptop", "headset") saves an EXTRA fingerprint for the same person under
// voices\<name>-<variant>.json -- one per microphone/condition. Identify scores against every
// fingerprint and takes the best, so a mic-matched profile wins without diluting the others;
// strictly better than averaging two mics' colorings into one blurred vector. Without a variant,
// the base <name>.json is replaced, as before.
if (args.Length >= 1 && args[0].Equals("enroll", StringComparison.OrdinalIgnoreCase))
{
    await Enroll(args.Length > 1 ? args[1].ToLowerInvariant() : "{{USER_NAME_LOWER}}",
        args.Length > 2 ? args[2].ToLowerInvariant() : "");
    return;
}

// "Listener.exe enroll-tts [name] [variant]" fingerprints Claude's OWN Kokoro voice (config.TtsVoice)
// as the profile "claude", so the daemon can leave the mic open while speaking: self-heard replies tag
// [claude] and are stored but never answered -- no feedback loop, no deaf window. Re-run this
// after changing TtsVoice so the profile matches the voice actually coming out of the speaker.
// With a variant ("laptop"), the sentences are PLAYED through the speakers and the fingerprint is
// taken from what the microphone hears back -- speaker coloring, room and mic chain included --
// saved alongside as voices\<name>-<variant>.json. The digital fingerprint alone missed by a whisker
// on the laptop chain (own speech at 0.73 self vs 0.75 against {{USER_NAME_LOWER}}: feedback). Runs unattended.
if (args.Length >= 1 && args[0].Equals("enroll-tts", StringComparison.OrdinalIgnoreCase))
{
    await EnrollTts(args.Length > 1 ? args[1].ToLowerInvariant() : "claude",
        args.Length > 2 ? args[2].ToLowerInvariant() : "");
    return;
}

// "Listener.exe asr-test [seconds]" scores the speech path on a read-aloud passage: it records the reading
// (in memory only -- raw audio never touches disk), then runs that SAME recording through the live
// transcriber several ways -- as heard, with Hotwords, denoised, and half-and-half -- and reports each one's
// word error rate against the passage, how often each hotword came through (and turned up where it wasn't
// said), and whether the passage's look-alike words stayed themselves. Use it before switching
// HotwordsEnabled or DenoiseSpeech on, and after any mic or room change. The daemon is muted while you read,
// so the reading stays out of percepts.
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
// clip with two voices in it) the voiceprint and describer guesses a live clip gets (ClipStore.Describe): the window
// holds no speaker model, so it runs this right after a split. Prints how many clips it described. It touches only
// those clips, so it runs alongside the daemon.
if (args.Length >= 3 && args[0].Equals("clip-prints", StringComparison.OrdinalIgnoreCase))
{
    using var printsDb = new SqliteConnection($"Data Source={args[1]}");
    printsDb.Open();
    using (var pragma = printsDb.CreateCommand()) { pragma.CommandText = "PRAGMA busy_timeout = 5000;"; pragma.ExecuteNonQuery(); }
    var store = ClipStore.Open(printsDb, new object(), string.IsNullOrWhiteSpace(config.ClipFolder) ? Path.Combine(Root, "clips") : config.ClipFolder,
        0, false, Console.Error.WriteLine);
    if (store == null) { Environment.ExitCode = 2; return; }
    // A few clips: the CPU, which needs no graphs compiled (and leaves the NPU to the daemon).
    if (!string.IsNullOrWhiteSpace(config.HomeDescriber)) store.OpenHome(Path.Combine(Root, "models", config.HomeDescriber), onNpu: false);
    using var printer = new SpeakerId(Path.Combine(Root, "models", config.SpeakerModel), Path.Combine(Root, "voices"), config.SpeakerThreshold, null);
    Console.WriteLine(store.Describe(args.Skip(2).Select(long.Parse), printer));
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

async Task EnrollTts(string name, string variant = "")
{
    var dir = Path.Combine(Root, "models", "kokoro");
    var tts = new SherpaOnnx.OfflineTtsConfig();
    tts.Model.Kokoro.Model = Path.Combine(dir, "model.onnx");
    tts.Model.Kokoro.Voices = Path.Combine(dir, "voices.bin");
    tts.Model.Kokoro.Tokens = Path.Combine(dir, "tokens.txt");
    tts.Model.Kokoro.DataDir = Path.Combine(dir, "espeak-ng-data");
    var lexicons = new[] { "lexicon-us-en.txt", "lexicon-gb-en.txt" }
        .Select(f => Path.Combine(dir, f)).Where(File.Exists).ToArray();
    if (lexicons.Length > 0) tts.Model.Kokoro.Lexicon = string.Join(",", lexicons);
    var dict = Path.Combine(dir, "dict");
    if (Directory.Exists(dict)) tts.Model.Kokoro.DictDir = dict;
    tts.Model.NumThreads = 4;
    using var kokoro = new SherpaOnnx.OfflineTts(tts);
    // Sentence-sized Generate calls, like the responder makes: one long paragraph stalled it.
    string[] sample =
    [
        "Hello, this is the sound of my own voice, recorded so the listener can recognize me.",
        "When I answer out loud, the microphone stays open, and anything matching this fingerprint is me talking.",
        "That way you can interrupt me mid-sentence and still be heard.",
        "The quick brown fox jumps over the lazy dog, while the five boxing wizards jump quickly.",
        "She sells seashells by the seashore, and the rain in Spain stays mainly on the plain.",
    ];
    if (variant.Length > 0)
    {
        // Mic-heard: speak the sentences into the room and fingerprint what comes back. The daemon
        // is muted meanwhile (same trick as human enrollment), so the playback stays out of percepts.
        var hadMute = File.Exists(mutePath);
        if (!hadMute) File.Create(mutePath).Dispose();
        var wav = Path.Combine(Root, "enroll-tts-heard.wav");
        try
        {
            var heard = new List<float>();
            Console.WriteLine($"Playing {sample.Length} sentences through the speakers and listening back...");
            using (var mic = await Microphone.StartAsync(config.Microphone, s => { lock (heard) heard.AddRange(s); }))
            {
                await Task.Delay(500);
                foreach (var sentence in sample)
                {
                    var spoken = kokoro.Generate(sentence, config.TtsSpeed, config.TtsVoice);
                    if (spoken.Samples.Length == 0 || !spoken.SaveToWaveFile(wav)) { Console.WriteLine($"  Kokoro produced nothing for: {sentence[..Math.Min(40, sentence.Length)]}..."); continue; }
                    Console.WriteLine($"  Speaking: {sentence[..Math.Min(40, sentence.Length)]}...");
                    using (var player = new System.Media.SoundPlayer(wav)) player.PlaySync();
                    await Task.Delay(400);   // let the room's tail reach the mic before the next line
                }
                await Task.Delay(500);
            }
            float[] captured;
            lock (heard) captured = heard.ToArray();
            Console.WriteLine($"Heard {captured.Length / (double)Transcriber.SampleRate:0.0}s back. Computing fingerprint...");
            using var voiceId = new SpeakerId(Path.Combine(Root, "models", config.SpeakerModel), Path.Combine(Root, "voices"),
                config.SpeakerThreshold, null);
            var piece = 8 * Transcriber.SampleRate;
            var pieces = new List<float[]>();
            for (var at = 0; at + piece <= captured.Length; at += piece / 2)
                pieces.Add(captured[at..(at + piece)]);
            if (pieces.Count == 0) { Console.WriteLine("Not enough audio heard back; is the volume up?"); return; }
            var heardProfile = new SpeakerId.Profile(name, voiceId.AverageEmbedding(pieces), DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            Directory.CreateDirectory(Path.Combine(Root, "voices"));
            File.WriteAllText(Path.Combine(Root, "voices", $"{name}-{variant}.json"), JsonSerializer.Serialize(heardProfile));
            Console.WriteLine($"Saved voices\\{name}-{variant}.json from {pieces.Count} chunks. Restart the listener to load it.");
        }
        finally
        {
            if (!hadMute && File.Exists(mutePath)) File.Delete(mutePath);
            if (File.Exists(wav)) File.Delete(wav);
        }
        return;
    }

    var samples = new List<float>();
    var rate = 24000;
    foreach (var sentence in sample)
    {
        var audio = kokoro.Generate(sentence, config.TtsSpeed, config.TtsVoice);
        Console.WriteLine($"  {audio.Samples.Length} samples: {sentence[..Math.Min(40, sentence.Length)]}...");
        if (audio.Samples.Length == 0) continue;
        rate = audio.SampleRate;
        samples.AddRange(audio.Samples);
    }
    if (samples.Count == 0) { Console.WriteLine("Kokoro produced no audio; aborting."); return; }
    var raw = samples.ToArray();
    // Kokoro speaks at its own rate (24 kHz); the speaker-ID model listens at 16 kHz.
    var ratio = (double)rate / Transcriber.SampleRate;
    var resampled = new float[(int)(raw.Length / ratio)];
    for (var i = 0; i < resampled.Length; i++)
    {
        var at = i * ratio;
        var lo = (int)at;
        var hi = Math.Min(lo + 1, raw.Length - 1);
        resampled[i] = (float)(raw[lo] + (raw[hi] - raw[lo]) * (at - lo));
    }
    using var id = new SpeakerId(Path.Combine(Root, "models", config.SpeakerModel), Path.Combine(Root, "voices"),
        config.SpeakerThreshold, null);
    var chunk = 8 * Transcriber.SampleRate;
    var chunks = new List<float[]>();
    for (var at = 0; at + chunk <= resampled.Length; at += chunk / 2)
        chunks.Add(resampled[at..(at + chunk)]);
    if (chunks.Count == 0) chunks.Add(resampled);
    var profile = new SpeakerId.Profile(name, id.AverageEmbedding(chunks), DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
    Directory.CreateDirectory(Path.Combine(Root, "voices"));
    File.WriteAllText(Path.Combine(Root, "voices", $"{name}.json"), JsonSerializer.Serialize(profile));
    Console.WriteLine($"Saved voices\\{name}.json from {chunks.Count} chunks of Kokoro voice #{config.TtsVoice} " +
                      $"({resampled.Length / (double)Transcriber.SampleRate:0.0}s). Restart the listener to load it.");
}

async Task Enroll(string name, string variant = "")
{
    const int seconds = 25;
    var hadMute = File.Exists(mutePath);
    if (!hadMute) File.Create(mutePath).Dispose();   // keep the reading out of percepts
    try
    {
        using var id = new SpeakerId(Path.Combine(Root, "models", config.SpeakerModel), Path.Combine(Root, "voices"),
            config.SpeakerThreshold, null);
        Console.WriteLine($"Enrolling \"{name}\"{(variant.Length > 0 ? $" ({variant} fingerprint, kept alongside the others)" : "")}. " +
                          "When recording starts, read anything aloud in your normal voice");
        Console.WriteLine($"for {seconds} seconds -- a paragraph from any article works. Starting in 3 seconds...");
        await Task.Delay(3000);
        Console.WriteLine("RECORDING -- read now.");
        var samples = new List<float>();
        using (var mic = await Microphone.StartAsync(config.Microphone, s => { lock (samples) samples.AddRange(s); }))
            await Task.Delay(TimeSpan.FromSeconds(seconds));
        Console.WriteLine($"Done: {samples.Count / (double)Transcriber.SampleRate:0.0}s captured. Computing fingerprint...");
        // Overlapping 8s chunks, averaged: steadier than any single stretch of reading.
        var chunk = 8 * Transcriber.SampleRate;
        var chunks = new List<float[]>();
        for (var at = 0; at + chunk <= samples.Count; at += chunk / 2)
            chunks.Add(samples.GetRange(at, chunk).ToArray());
        if (chunks.Count == 0) { Console.WriteLine("Not enough audio captured; try again."); return; }
        // The file carries the variant; the Name inside stays the person, so every fingerprint of
        // theirs tags percepts identically and Identify simply takes whichever matches best.
        var file = variant.Length > 0 ? $"{name}-{variant}.json" : $"{name}.json";
        var profile = new SpeakerId.Profile(name, id.AverageEmbedding(chunks), DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        Directory.CreateDirectory(Path.Combine(Root, "voices"));
        File.WriteAllText(Path.Combine(Root, "voices", file), JsonSerializer.Serialize(profile));
        Console.WriteLine($"Saved voices\\{file} from {chunks.Count} chunks. Restart the listener to load it.");
    }
    finally { if (!hadMute && File.Exists(mutePath)) File.Delete(mutePath); }
}

void Log(string line)
{
    var stamped = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {line}";
    Console.WriteLine(stamped);
    try { File.AppendAllText(Path.Combine(Root, "logs", $"listener_{DateTime.Now:yyyyMM}.log"), stamped + Environment.NewLine); }
    catch { /* a log line is never worth crashing over */ }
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
            config.ClipScoreShare, config.ClipDeleteLabelledAudio, Log);
    }
    catch (Exception ex) { Log($"Clip store unavailable: {ex.Message}"); }
if (clipStore != null && !string.IsNullOrWhiteSpace(config.HomeDescriber))
    clipStore.OpenHome(Path.Combine(Root, "models", config.HomeDescriber), config.HomeDescriberOnNpu);
clipStore?.ConfigureDecider(config.SpeakerDecider, config.SpeakerTrainedBar);
clipStore?.StartTraining(CancellationToken.None);

void Prune()
{
    object? daysRow = null;
    try
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT cfg_value FROM consolidation_config WHERE cfg_key = 'percept_retention_days'";
        daysRow = cmd.ExecuteScalar();
    }
    catch { }
    var days = int.TryParse(daysRow?.ToString(), out var d) ? d : config.RetentionDays;
    var cutoff = DateTime.Now.AddDays(-days).ToString("yyyy-MM-dd HH:mm:ss");
    Exec("DELETE FROM percepts WHERE created_at < @cutoff", ("@cutoff", cutoff));
    Log($"Pruned percepts older than {days} days (before {cutoff})");
    try { clipStore?.Prune(cutoff); }
    catch (Exception ex) { Log($"Clip prune failed: {ex.Message}"); }
}

Responder? responder = null;   // assigned below, once config and context helpers exist
SpeakerId? speakerId = null;
Addressee? addressee = null;   // the learning "was that for me?" detector
Embedder? embedder = null;     // one MiniLM instance shared by the addressee detector and the salience gate
Salience? salience = null;     // the day-mind's attention gate: local, per-percept, free
Brain? noticer = null;         // the small persistent model the gate wakes to write a noticing
SoundTagger? soundTagger = null;   // YAMNet: the room's scenes, and the sound of each clip that was not speech
NowPlaying? nowPlaying = null;     // which apps on this machine are playing sound, by window title
var clipSoundIgnore = new HashSet<string>(config.ClipSoundIgnore, StringComparer.OrdinalIgnoreCase);
var lastHeardAt = DateTime.MinValue;     // when speech was last transcribed: "quiet" means a lull here
var speaking = false;                    // true while Claude's own TTS is playing (set by the responder)
var lastSpokeAt = DateTime.MinValue;     // when the TTS last fell silent -- echoes trail a few seconds
// The noticer's held questions, asked at the next quiet moment rather than dropped ({{USER_NAME}}: "you
// could just postpone asking until a quiet period"). Guarded by itself.
var pendingAsks = new Queue<(string Question, DateTime At)>();
var lastOwnerAt = DateTime.MinValue;     // when {{USER_NAME}}'s own voice was last heard: someone to ask
var lastReflectionAskCheck = DateTime.MinValue;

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

// Voice continuity: the last named voice's print, so a fragment too far from the mic to clear the
// enrollment bar can still be named by sounding like the voice heard moments ago. Transcriber emits
// percepts in order on one callback path, so no lock is needed.
float[]? lastPrint = null;
string? lastVoice = null;
var lastVoiceAt = DateTime.MinValue;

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
// through. Never during a conversation: a one-word reply the gate misjudged would go unanswered, and there is little
// noise to save then. Unsure (no gate trained yet, a clip too short to print): transcribed, as before the gate.
bool NotSpeech(float[] speech)
{
    if (clipStore == null || responder?.Engaged == true) return false;
    return clipStore.Gate(speech, config.SpeechGateBar) is { Skip: true };
}

// A clip with no words in it, heard as the sound it is: a 'sound' percept named by the sound tagger ("Music; Television",
// or "unidentified sound"), never the words the speech model made of it -- those stay with the clip, for labelling
// only. The room is not quiet, and the salience gate hears a change of sound as a scene change.
(long Id, string Sound) SoundPercept(float[] clip, string heardAt)
{
    string? named = null;
    try { named = soundTagger?.Classify(clip, clipSoundIgnore); }
    catch (Exception ex) { Log($"Sound tagging a clip failed: {ex.Message}"); }
    var sound = named ?? "unidentified sound";
    var id = Insert("INSERT INTO percepts (kind, heard_at, duration_s, content, source, created_at) " +
                    "VALUES ('sound', @at, @dur, @text, 'listener', @at)",
        ("@at", heardAt), ("@dur", clip.Length / (double)Transcriber.SampleRate), ("@text", sound));
    lastHeardAt = DateTime.Now;
    if (salience != null) Notice(salience.AddSound(named, id));
    return (id, sound);
}

// A clip that is not speech before any voice was named for it: the gate turned it away, the speech model found no
// words in it, or its whole text was a known hallucination or a repetition loop. Heard as a sound; kept for labelling with its text, so a
// wrong call can be corrected.
void NotHeard(string text, float[] speech) => NotSpeechHeard(text, speech, null);

void NotSpeechHeard(string text, float[] speech, string? why)
{
    var now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
    var (id, sound) = SoundPercept(speech, now);
    if (why == null)
    {
        // From the transcriber: the gate turned it away, or it passed and the speech model found no words in it.
        var gate = clipStore?.Gate(speech, config.SpeechGateBar);
        why = gate is { Skip: true } g ? $"gate {g.NotSpeech:0.00}" : "no words" + (gate is { } n ? $", gate {n.NotSpeech:0.00}" : "");
    }
    var said = text.Length > 60 ? text[..60] + "..." : text;
    Log($"Not speech ({speech.Length / (double)Transcriber.SampleRate:0.0}s{(why != null ? $", {why}" : "")}): heard as {sound}" +
        (said.Length > 0 ? $"; read as \"{said}\" for labelling." : "."));
    clipStore?.SaveNotSpeech(id, now, text, speech);
}

void Heard(string text, float[] speech)
{
    // Whisper hallucinates stock YouTube-outro phrases ("Thank you.") on noise that slips past
    // the VAD; a whole utterance matching one of these is dropped, never a phrase inside real speech.
    var bare = text.Trim().Trim('.', ',', '!', '?', ' ').ToLowerInvariant();
    if (config.HallucinationFilter.Any(h => string.Equals(h, bare, StringComparison.OrdinalIgnoreCase)))
    {
        NotSpeechHeard(text.Trim(), speech, "likely hallucination");
        return;
    }
    // Greedy decoding (temperature fallback is off) can lock into a repetition loop on junk audio
    // ("the family, the family, ..." x100). Real speech reuses words; it doesn't reuse ONLY them:
    // many words drawn from a tiny vocabulary is the loop's signature.
    var words = bare.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries);
    if (words.Length >= 12 && words.Distinct().Count() <= words.Length / 4)
    {
        NotSpeechHeard(text.Trim(), speech, $"repetition loop, {words.Length} words, {words.Distinct().Count()} distinct");
        return;
    }
    string? speaker = null;
    var score = 0f;
    float[]? print = null;
    try { if (speakerId?.Identify(speech) is { } match) (speaker, score, print) = match; }
    catch (Exception ex) { Log($"Speaker ID failed: {ex.Message}"); }
    // The enrolled fingerprints' own call, before the self-bias, echo and continuity rules below adjust it: the
    // "wespeaker-enrolled" candidate's guess for the clip store. (Recording it changes nothing here.)
    (string Name, float Score)? enrolledGuess = speaker != null ? (speaker, score) : null;
    // The self-bias below weighs Claude's fingerprint against the winner's: the enrolled cosine, whoever names the voice.
    var enrolledScore = score;
    // The home-built describer's voiceprint (null when it is off or the clip is under a second), for its candidate.
    float[]? homePrint = null;
    try { homePrint = clipStore?.HomePrint(speech); }
    catch (Exception ex) { Log($"Home-built voiceprint failed: {ex.Message}"); }
    // Once trusted (SpeakerDecider), a trained candidate names every voice but Claude's own, which only the enrolled
    // fingerprint knows: a person, "not speech", or "other" when it is unsure (SpeakerTrainedBar).
    string? trainedNamed = null;   // which: " trained" (over WeSpeaker's print) or " home" (over the home-built one)
    var trainedUnsure = false;   // its guess was under the bar: tagged "other", but it has not said this is anyone else
    string? trainedGuess = null;   // its top guess, under the bar or not (lower case)
    if (speaker != "claude" && clipStore?.DeciderTag(print, homePrint) is { } tag)
    {
        (speaker, score) = (tag.Name, tag.Score);
        trainedNamed = tag.Model == ClipStore.HomeModel ? " home" : " trained";
        trainedUnsure = score < config.SpeakerTrainedBar;
        trainedGuess = tag.Guess;
    }
    // Self-bias: while Claude's own TTS plays (and a breath after, for the echo tail), the mic is
    // mostly hearing Claude -- and its voice through cheap laptop speakers cross-matches humans
    // (measured: self-heard speech scored {{USER_NAME_LOWER}} 0.75 vs claude 0.73). No fingerprint can beat
    // physics, but the daemon KNOWS when it is speaking: in that window, a percept that scores
    // nearly as claude-like as the winner IS claude. A real barge-in survives, because a human
    // voice scores high on its own profile and low on claude's, missing the margin.
    var selfBias = false;
    // The echo tail counts from when this speech was HEARD, not from when its transcription finished:
    // a 6 s utterance can finish transcribing 4+ s after its last sound, so the window has to reach
    // back at least its own length (measured: Claude's own 6.3 s question came back as {{USER_NAME_LOWER}} 0.83).
    var heardFor = speech.Length / (double)Transcriber.SampleRate;
    var selfTalk = Volatile.Read(ref speaking) || (DateTime.Now - lastSpokeAt).TotalSeconds < 4 + heardFor;
    // Claude's own words coming back through the mic are Claude, whatever the voiceprint says.
    var echo = speaker != "claude" && responder?.IsEcho(text) == true;
    if (echo) speaker = "claude";
    if (!echo && selfTalk && speaker is not (null or "claude") && print != null && speakerId != null)
    {
        var self = speakerId.ScoreFor("claude", print);
        if (self >= enrolledScore - 0.08f && self >= 0.55f) { speaker = "claude"; score = self; selfBias = true; }
    }
    // Voice continuity: enrollment judges each fragment in isolation, and far-field fragments
    // straddle the bar at random (a monologue read as {{USER_NAME_LOWER}}/other/{{USER_NAME_LOWER}}). A fragment that missed
    // the bar but SOUNDS like the voice just named inherits that name -- hard to become {{USER_NAME_LOWER}}
    // (profile match), easy to stay {{USER_NAME_LOWER}} (matching his own voice from seconds ago). Only ever
    // upgrades "other" to a known name; a genuinely new voice won't match the last print anyway.
    var stuck = false;
    if (config.SpeakerStickEnabled && speaker == "other" && print != null
        && lastPrint != null && lastVoice is not (null or "other" or "not speech")
        // The speaker<->mic cross-match cuts both ways, so continuity follows the speaking window:
        // while the TTS plays (or just did), a near-bar fragment is most likely a garbled echo --
        // chain claude onto claude, never hand an echo to a person. Once the window closes there are
        // no echoes left to chain, and a fragment matching the stale claude print is the room or the
        // human -- never upgrade it to claude, or a real "Claude, do X" gets eaten as self-speech.
        && (selfTalk == (lastVoice == "claude"))
        // When a trained candidate names the voices, its own top guess must be that voice too: under its bar it is
        // unsure, not silent, and a clip it leaned towards someone else (the game, a second person) or confidently
        // called Other must not become the last voice just by sounding near it (measured after 2026-11-28 10:16: 11
        // of 50 such upgrades went against the candidate's guess, 4 of them League of Legends turned into the owner).
        && (trainedNamed == null || trainedGuess == lastVoice)
        && (DateTime.Now - lastVoiceAt).TotalSeconds <= config.SpeakerStickSeconds
        && SpeakerId.Cosine(print, lastPrint) >= config.SpeakerStickThreshold)
    {
        speaker = lastVoice;
        stuck = true;
    }
    if (print != null && speaker is not (null or "not speech"))
    {
        lastPrint = print;   // chain on the newest print, so slow drift (mic distance) is followed
        lastVoice = speaker;
        lastVoiceAt = DateTime.Now;
    }
    var now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
    // No voice in it (music, TV, noise the speech model turned into words): heard as the sound it is, the words kept with
    // the clip for labelling only.
    string? heardAsSound = null;
    long perceptId;
    if (speaker == "not speech") (perceptId, heardAsSound) = SoundPercept(speech, now);
    // created_at is set explicitly: the schema default now() is a memdb-only function.
    else perceptId = Insert("INSERT INTO percepts (kind, heard_at, duration_s, content, source, created_at, speaker) " +
                            "VALUES ('speech', @at, @dur, @text, 'listener', @at, @speaker)",
        ("@at", now), ("@dur", heardFor), ("@text", text), ("@speaker", (object?)speaker ?? DBNull.Value));
    if (clipStore != null)
    {
        // The voiceprint is kept with the clip even when nobody is enrolled (Identify then makes none).
        var clipPrint = print;
        if (clipPrint == null && speakerId != null && speech.Length >= Transcriber.SampleRate)
            try { clipPrint = speakerId.Voiceprint(speech); }
            catch (Exception ex) { Log($"Clip voiceprint failed: {ex.Message}"); }
        clipStore.Save(perceptId, now, text, speech, clipPrint, homePrint, enrolledGuess, speaker != null ? (speaker, score) : null);
    }
    lastHeardAt = DateTime.Now;   // any voice, Claude's own included: the room is not quiet
    if (speaker == "{{USER_NAME_LOWER}}") lastOwnerAt = DateTime.Now;
    Log($"Heard {text.Length} chars{(speaker != null ? $" [{speaker} {score:0.00}{(stuck ? " stick" : selfBias ? " self" : echo ? " echo" : trainedNamed ?? "")}]" : "")}" +
        (heardAsSound != null ? $": heard as {heardAsSound}" : ""));
    // Claude's own voice, heard through the open mic while it speaks: an honest percept (what was
    // said aloud is part of the record), but never an addressee judgment and never answered.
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
    // Only {{USER_NAME}}'s voice wakes the responder: an unknown one (a video, an audiobook) never does, and nor does
    // anyone else the trained candidate has learned to name -- until someone is enrolled, every voice is allowed so
    // the responder works out of the box. (Unnamed speech, under 1 s, is still judged.) When the trained candidate was
    // only unsure (under its bar, measured to name {{USER_NAME}} on just 37% of his clips at 0.70), the enrolled
    // fingerprint's call stands for this gate, as it did before: the tag stays "other", the answer is not lost.
    var ownerByFingerprint = trainedUnsure && !stuck && enrolledGuess?.Name == "{{USER_NAME_LOWER}}";
    if (speaker is not (null or "{{USER_NAME_LOWER}}") && !ownerByFingerprint && config.ResponderRequireKnown && speakerId?.Profiles > 0)
    {
        if (responder != null && Responder.MentionsClaude(text))
            Log($"Wake word from a voice that is not {{USER_NAME}}'s [{speaker}]; ignored.");
        if (addressee != null)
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
    Judge(text, perceptId, now);
}

// The addressee loop for an utterance from {{USER_NAME}} (or an unjudged voice before anyone is enrolled):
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

async Task NoticeAsync(long from, long to, float score)
{
    try
    {
        var lines = new List<string>();
        lock (dbGate)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT heard_at || ' [' || IFNULL(speaker, kind) || '] ' || content " +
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

// Diarization-lite for the transcriber: fingerprint each VAD piece of a stretch and cut wherever
// adjacent pieces don't sound like the same person. Only the pauses the VAD already found can hide
// a turn change, so this is a handful of cheap embeddings, not a scan. Pieces too short to judge
// (< 1s; the voice model needs that much) ride along with whichever turn is open.
int[] SplitTurns(float[] audio, IReadOnlyList<(int Start, int End)> pieces)
{
    if (speakerId == null || !config.SpeakerSplitEnabled) return [];
    var cuts = new List<int>();
    float[]? prev = null;
    foreach (var (start, end) in pieces)
    {
        if (end - start < Transcriber.SampleRate) continue;
        float[] print;
        try { print = speakerId.Voiceprint(audio[start..end]); }
        catch { continue; }
        if (prev != null && SpeakerId.Cosine(prev, print) < config.SpeakerSplitThreshold)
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
        cmd.CommandText = "SELECT heard_at || ' ' || content FROM percepts ORDER BY id DESC LIMIT @n";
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

// The hands: each queued voice task runs in its own one-shot headless Claude session (auto
// permission mode, prompts auto-denied), the result spoken at the next quiet moment and saved on
// the voice_tasks row with the session id -- `claude --desktop --resume <id>` opens any run in
// the desktop app. See Worker.cs.
var worker = config.WorkerEnabled
    ? new Worker(config.ClaudePath, config.WorkerModel, Path.Combine(Root, "worker-settings.json"),
        config.WorkerTimeoutMinutes, config.WorkerAdoptSessions, config.WorkerTools, Exec, s => responder?.AskAloud(s) ?? false, Log)
    : null;

// A spoken work request lands here instead of being attempted by voice: the row is the durable
// record, and the worker (when enabled) picks it up immediately.
void QueueTask(string request)
{
    var now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
    var id = Insert("INSERT INTO voice_tasks (requested_at, request, created_at) VALUES (@at, @req, @at)",
        ("@at", now), ("@req", request));
    worker?.Run(id, request);
}

responder = config.ResponderEnabled
    ? new Responder(config.ClaudePath, config.ResponderModel, Path.Combine(Root, "voice-settings.json"),
        Path.Combine(Root, "models", "kokoro"), config.TtsVoice, config.TtsSpeed,
        config.AwaitQuerySeconds, config.ConversationSeconds, config.ResponderTools, RecentContext,
        s => { if (!s) lastSpokeAt = DateTime.Now; Volatile.Write(ref speaking, s); },
        () => addressee?.ExchangeHappened(), Misfire, QueueTask, Log)
    : null;

// Tasks queued while the daemon was down are not lost: sweep recent unclaimed rows at startup.
// The 7-day cutoff keeps a long-forgotten row from suddenly running months later.
if (worker != null)
{
    var queued = new List<(long Id, string Request)>();
    lock (dbGate)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT id, request FROM voice_tasks WHERE status = 'new' " +
                          "AND requested_at > datetime('now', 'localtime', '-7 days') ORDER BY id";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) queued.Add((reader.GetInt64(0), reader.GetString(1)));
    }
    foreach (var (tid, req) in queued)
    {
        Log($"Sweeping queued voice task {tid}: {req}");
        worker.Run(tid, req);
    }
}

if (config.SpeakerIdEnabled)
    try
    {
        speakerId = new SpeakerId(Path.Combine(Root, "models", config.SpeakerModel), Path.Combine(Root, "voices"),
            config.SpeakerThreshold, Log);
    }
    catch (Exception ex) { Log($"Speaker ID unavailable: {ex.Message}"); }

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

// "Listener.exe replay <wav> [...]" feeds recorded 16 kHz mono 16-bit WAVs through the live path in place of the
// microphone, at real time (the pause and flush rules run on the clock): the transcriber, speaker ID and Heard, so
// percepts, kept clips and guesses are written exactly as for live speech. For testing against a copy of the database
// (listener.json Database). Exits when the files are done. Nothing else differs; mute it with a separate config.
if (args.Length >= 2 && args[0].Equals("replay", StringComparison.OrdinalIgnoreCase))
{
    var replay = new Transcriber(
        Path.Combine(Root, "models", config.Model),
        Path.Combine(Root, "models", Transcriber.VadModel),
        config.Prompt, Heard, Log,
        config.StretchSeconds, config.PauseMilliseconds / 1000.0,
        liftQuietSpeech: true, keepSpeech: false, config.FlushSeconds, SplitTurns, cleaner,
        config.HotwordsEnabled ? config.Hotwords : null, config.HotwordScore,
        notSpeech: config.SpeechGateEnabled ? NotSpeech : null, onNotSpeech: NotHeard, vadThreshold: config.VadThreshold);
    await replay.Ready;
    var block = Transcriber.SampleRate / 10;
    foreach (var file in args.Skip(1))
    {
        var samples = ClipStore.ReadWav(file);
        Log($"Replaying {file}: {samples.Length / (double)Transcriber.SampleRate:0.0}s");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (var at = 0; at < samples.Length; at += block)
        {
            replay.Add(samples[at..Math.Min(samples.Length, at + block)]);
            var due = TimeSpan.FromSeconds((at + block) / (double)Transcriber.SampleRate) - clock.Elapsed;
            if (due > TimeSpan.Zero) await Task.Delay(due);
        }
    }
    await Task.Delay(TimeSpan.FromSeconds(config.FlushSeconds + 2));   // let the last flush fire on the clock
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

while (true)
{
    try
    {
        using var cancel = new CancellationTokenSource();
        var transcriber = new Transcriber(
            Path.Combine(Root, "models", config.Model),
            Path.Combine(Root, "models", Transcriber.VadModel),
            config.Prompt, Heard, Log,
            config.StretchSeconds, config.PauseMilliseconds / 1000.0,
            liftQuietSpeech: true, keepSpeech: false, config.FlushSeconds, SplitTurns, cleaner,
            config.HotwordsEnabled ? config.Hotwords : null, config.HotwordScore, cancel.Token,
            notSpeech: config.SpeechGateEnabled ? NotSpeech : null, onNotSpeech: NotHeard, vadThreshold: config.VadThreshold);
        await transcriber.Ready;

        using var microphone = await Microphone.StartAsync(config.Microphone, samples =>
        {
            if (Volatile.Read(ref muted)) return;
            // The ears stay OPEN while Claude speaks: its own playback is recognized by voice
            // (the enrolled "claude" profile from enroll-tts) and never answered, so {{USER_NAME}} can
            // talk over a reply instead of waiting out a deaf window. Only the sound tagger
            // pauses, so scenes aren't labeled with Claude's own speech-as-music.
            transcriber.Add(samples);
            if (!Volatile.Read(ref speaking)) tagger?.Add(samples);
        });
        Log("Microphone open; listening.");

        // Watch the mute flag and the daily prune while the capture runs.
        while (!microphone.Stopped.IsCompleted)
        {
            await Task.WhenAny(microphone.Stopped, Task.Delay(2000));
            var muteNow = File.Exists(mutePath);
            if (muteNow != muted)
            {
                Volatile.Write(ref muted, muteNow);
                Log($"Mute {(muteNow ? "ON -- not listening" : "off -- listening again")}");
            }
            if (DateTime.Now - lastPrune > TimeSpan.FromHours(24)) { Prune(); lastPrune = DateTime.Now; }
            try { SweepPending(); } catch (Exception ex) { Log($"Pending sweep failed: {ex.Message}"); }
            try { AskWhenQuiet(); } catch (Exception ex) { Log($"Pending ask failed: {ex.Message}"); }
            try { AskReflectionWhenQuiet(); } catch (Exception ex) { Log($"Reflection ask failed: {ex.Message}"); }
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
                    }
                }
            }
            catch { /* a half-written config file; next poll gets it */ }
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
    /// <summary>Delete a clip's audio once it is identified, keeping its voiceprint and label. Off: corrected text is
    /// only worth something to a later speech-to-text model while the audio exists, and deleting cannot be undone.</summary>
    public bool ClipDeleteLabelledAudio { get; set; } = false;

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

    // ---- Voice-task worker (the hands; see Worker.cs) ----
    /// <summary>Run each queued voice task in its own one-shot headless session.</summary>
    public bool WorkerEnabled { get; set; } = true;
    /// <summary>Model for task work: more capable than the mouth's needs to be, still unattended-cheap.</summary>
    public string WorkerModel { get; set; } = "sonnet";
    /// <summary>A task session that runs longer than this is killed and the task marked failed.</summary>
    public int WorkerTimeoutMinutes { get; set; } = 15;
    /// <summary>Open each finished run in the Claude desktop app (claude --desktop --resume), so
    /// every voice-created task session is visible there without asking.</summary>
    public bool WorkerAdoptSessions { get; set; } = true;

    // ---- Tools only this machine has (empty by default; set in listener.json) ----
    /// <summary>Added to the voice brain's instructions: quick read-only lookups this machine offers, such as a
    /// task list script, and how to run them. Kept out of the source so it names no tool another install lacks.</summary>
    public string ResponderTools { get; set; } = "";
    /// <summary>Added to each task worker's ground rules as a line of its own: skills this machine has that a
    /// spoken task may use, and when to reach for them.</summary>
    public string WorkerTools { get; set; } = "";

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

    // ---- Speaker ID (who is talking; models\<SpeakerModel> + voices\*.json profiles) ----
    public bool SpeakerIdEnabled { get; set; } = true;
    public string SpeakerModel { get; set; } = "wespeaker_en_voxceleb_resnet34_LM.onnx";
    /// <summary>Cosine similarity an utterance must reach to count as an enrolled voice.
    /// Measured: same voice ~0.83, a different voice through the same speaker ~0.64.</summary>
    public float SpeakerThreshold { get; set; } = 0.72f;
    /// <summary>Once anyone is enrolled, only enrolled voices can wake the responder (YouTube can't).</summary>
    public bool ResponderRequireKnown { get; set; } = true;
    /// <summary>Cut a stretch where adjacent VAD pieces change voice, so a fast two-person exchange
    /// isn't glued into one percept under one name (diarization-lite).</summary>
    public bool SpeakerSplitEnabled { get; set; } = true;
    /// <summary>Adjacent pieces below this cosine similarity are different voices. Piece-vs-piece on
    /// short far-field audio is noisier than piece-vs-profile, so this sits below SpeakerThreshold;
    /// oversplitting is benign (fragments still get named correctly), undersplitting is the bug.</summary>
    public float SpeakerSplitThreshold { get; set; } = 0.60f;
    /// <summary>Voice continuity: a fragment under the enrollment bar inherits the last named voice
    /// when it sounds like it (fixes far-field monologues flip-flopping {{USER_NAME_LOWER}}/other per fragment).</summary>
    public bool SpeakerStickEnabled { get; set; } = true;
    /// <summary>How long a named voice lingers as the continuity candidate.</summary>
    public double SpeakerStickSeconds { get; set; } = 30;
    /// <summary>Cosine to the last named fragment at or above which the name is inherited. Above
    /// SpeakerSplitThreshold on purpose: inheriting a name should be harder than cutting a stretch.</summary>
    public float SpeakerStickThreshold { get; set; } = 0.70f;
    /// <summary>Who names the voices in percepts.speaker: "enrolled" (the voices\*.json fingerprints at SpeakerThreshold),
    /// "trained" (the trained candidate, ClipStore/VoiceHead.cs, learned from the labelling window), "home" (the same
    /// layer over the home-built describer's voiceprints), or "auto": whichever of them leads clearly on the same
    /// labelled clips, starting from the fingerprints. Claude's own voice is always the enrolled fingerprint's call.</summary>
    public string SpeakerDecider { get; set; } = "auto";
    /// <summary>A trained candidate's probability below which its guess is not trusted and the voice is "other".
    /// Measured on the first 280 clips it guessed before they were labelled: 96% right at 0.7 and over, 65% below.</summary>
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
