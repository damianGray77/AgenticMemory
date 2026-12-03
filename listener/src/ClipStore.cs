using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;

namespace Listener;

/// <summary>
/// Keeps every speech clip that becomes a percept, for teaching voice identification. The clip is saved as a 16 kHz
/// mono 16-bit WAV under ClipFolder (one folder per day, named by percept id), with a voice_clips row and a random
/// score-clip flag, its home-built voiceprint in voice_prints (describer.dll, tagged by the model file's hash, so the
/// trained layers never need the audio again), and one voice_guesses row per candidate, written now, before any label
/// exists:
///   home-trained  a softmax layer over the home-built print (VoiceHead.cs) trained on every identified clip of a second
///                 or more, Not speech included, retrained as the labels change; it names the voices in percepts.speaker
///                 (NameTag); clips heard before the describer was installed get their print from their audio in the
///                 background, and open ones without its guess get one then;
///   live          the tag actually stored in percepts.speaker;
///   gate          the speech gate: "Speech" or "Not speech", a two-class layer over the same prints trained on every
///                 identified clip but Unclear (Split is speech), short clips included.
/// The gate stands behind the VAD (Gate): a clip it calls not speech becomes a sound percept (what the sound tagger names
/// it) and is kept here with the speech model's text of it (SaveNotSpeech), so its label can still correct the gate and
/// any words in it can be put right. A clip the voice candidate tags "not speech" also becomes a sound percept, with its
/// live guess kept as "not speech". Clips under one second get a print for the gate but no voice guess.
/// Each clip also records what WhoSpoke needs to know about Claude's own voice when it was heard (claude_quiet_s,
/// claude_echo), so Listener.exe voice-check can replay the speaking-window rules on it later.
/// What the machine plays (desktop audio) goes through the same steps and is kept the same way, with source 'desktop':
/// the far end of a call the mic only half hears, and clean speech and not-speech for the gate. Labelled, it trains both
/// layers like a mic clip.
/// Older rows also hold the guesses of the retired WeSpeaker candidates (wespeaker-enrolled, -learned, -trained) and
/// WeSpeaker's voiceprint in voice_clips.voiceprint; nothing reads or writes them any more.
/// Labelling happens in VoiceLabeller.exe. Unlabelled clips and their files go at the retention age (Prune).
/// </summary>
public sealed class ClipStore
{
    public const string HomeModel = "home-trained";
    public const string LiveModel = "live";
    public const string GateModel = "gate";
    // The gate's two classes, and the shortest clip it prints (the describer needs 16 frames; the VAD's shortest is 0.29 s).
    const string Speech = "Speech", NotSpeech = "Not speech";
    const int ShortestGatePrint = Transcriber.SampleRate / 5;
    // How often the daemon looks for new labels to retrain the trained layers on.
    static readonly TimeSpan HeadCheck = TimeSpan.FromMinutes(1);

    // The home-built describer (describer.dll) and the trained layer over its prints. _homeTag names the model file
    // in voice_prints.describer; null: off.
    readonly VoiceHead _homeHead = new();
    string? _homeLabels;   // the labels it last trained on (count, newest, checksum)
    IntPtr _home;
    string? _homeTag;
    int _homeDim;

    // The speech gate over the same prints, and the last clip it printed: the transcriber asks the gate first, then
    // hands the same array on for voice ID and saving, which reuse the print instead of making it again. Two streams
    // (mic and desktop audio) share it: a clip from the other one in between only means printing again.
    readonly VoiceHead _gateHead = new();
    string? _gateLabels;
    volatile Tuple<float[], float[]?>? _lastPrint;

    // Under this probability the home-trained candidate's guess is tagged "other" (listener.json SpeakerTrainedBar).
    float _trainedBar = 0.7f;

    readonly SqliteConnection _db;
    readonly object _gate;
    readonly string _folder;
    readonly double _scoreShare;
    readonly double _checkedAudioHours;   // < 0: identified clips keep their audio
    DateTime _audioDroppedAt = DateTime.MinValue;   // DropCheckedAudio runs hourly in the training loop
    readonly Action<string> _log;
    readonly bool _claudeColumns;   // voice_clips has claude_quiet_s and claude_echo (a database older than them does not)
    readonly bool _sourceColumn;    // voice_clips has source (older databases do not: desktop clips are not kept there)

    ClipStore(SqliteConnection db, object gate, string folder, double scoreShare, double checkedAudioHours, bool claudeColumns,
        bool sourceColumn, Action<string> log)
    {
        _db = db;
        _gate = gate;
        _folder = folder;
        _scoreShare = scoreShare;
        _checkedAudioHours = checkedAudioHours;
        _claudeColumns = claudeColumns;
        _sourceColumn = sourceColumn;
        _log = log;
    }

    /// <summary>The store, or null (logged) when the voice tables are not in the database yet.</summary>
    public static ClipStore? Open(SqliteConnection db, object gate, string folder, double scoreShare, double checkedAudioHours, Action<string> log)
    {
        lock (gate)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT count(*) FROM sqlite_schema WHERE type = 'table' AND name IN ('voice_clips','voice_guesses','voice_profiles')";
            if (Convert.ToInt32(cmd.ExecuteScalar()) != 3)
            {
                log("Clip store off: the database has no voice_clips/voice_guesses/voice_profiles tables yet (apply claude_memory_schema.sql).");
                return null;
            }
        }
        var claudeColumns = HasClaudeColumns(db, gate);
        if (!claudeColumns)
            log("Clip store: voice_clips has no claude_quiet_s/claude_echo columns yet (apply claude_memory_schema.sql); " +
                "clips are kept without them, and voice-check cannot replay the speaking window on them.");
        var sourceColumn = HasColumn(db, gate, "source");
        if (!sourceColumn)
            log("Clip store: voice_clips has no source column yet (apply claude_memory_schema.sql); desktop audio is not kept for labelling.");
        Directory.CreateDirectory(folder);
        var store = new ClipStore(db, gate, folder, scoreShare, checkedAudioHours, claudeColumns, sourceColumn, log);
        log($"Clip store: clips to {folder}, 1 in {(scoreShare > 0 ? 1 / scoreShare : 0):0.#} a score clip" +
            $"{(checkedAudioHours >= 0 ? $", audio deleted {checkedAudioHours:0.#} h after a clip is identified and its text checked" : "")}.");
        return store;
    }

    static bool HasClaudeColumns(SqliteConnection db, object gate)
    {
        lock (gate)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT count(*) FROM pragma_table_info('voice_clips') WHERE name IN ('claude_quiet_s', 'claude_echo')";
            return Convert.ToInt32(cmd.ExecuteScalar()) == 2;
        }
    }

    static bool HasColumn(SqliteConnection db, object gate, string column)
    {
        lock (gate)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT count(*) FROM pragma_table_info('voice_clips') WHERE name = @name";
            cmd.Parameters.AddWithValue("@name", column);
            return Convert.ToInt32(cmd.ExecuteScalar()) == 1;
        }
    }

    /// <summary>The tag a home-built model file's prints are stored under in voice_prints.describer: "home-" and the
    /// start of the file's SHA-256.</summary>
    public static string HomeTagOf(string modelPath)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        using var f = File.OpenRead(modelPath);
        return "home-" + Convert.ToHexString(sha.ComputeHash(f))[..12].ToLowerInvariant();
    }

    /// <summary>
    /// Loads the home-built describer (a describer.dll model file; logged and left off when it or the dll is missing,
    /// or when the database has no voice_prints table yet). onNpu: run it on the NPU when the machine has one that
    /// takes it (its prints match the CPU's to a cosine of 0.99999, so both share the model's tag).
    /// </summary>
    public void OpenHome(string modelPath, bool onNpu)
    {
        if (!File.Exists(modelPath)) { _log($"Clip store: no home-built describer at {modelPath}; the home-trained candidate is off."); return; }
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT count(*) FROM sqlite_schema WHERE type = 'table' AND name = 'voice_prints'";
            if (Convert.ToInt32(cmd.ExecuteScalar()) != 1)
            {
                _log("Clip store: the database has no voice_prints table yet (apply claude_memory_schema.sql); the home-trained candidate is off.");
                return;
            }
        }
        try
        {
            if (HomeDescriber.des_version() < 2) throw new InvalidOperationException("describer.dll too old");
            var handle = HomeDescriber.des_load_on(modelPath, onNpu ? 0 : 1);
            if (handle == IntPtr.Zero) throw new InvalidDataException("not a describer model");
            _homeTag = HomeTagOf(modelPath);
            _homeDim = HomeDescriber.des_dim(handle);
            _home = handle;
            _log($"Clip store: home-built describer {_homeTag} ({_homeDim} numbers) from {modelPath}, on the {HomeDevice()}.");
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException
                                       or InvalidOperationException or InvalidDataException or IOException)
        {
            _homeTag = null;
            _log($"Clip store: home-built describer not loaded ({ex.Message}); the home-trained candidate is off.");
        }
    }

    /// <summary>Where the home-built describer runs ("NPU (...)" or "CPU (...)"), or null when it is off.</summary>
    public string? HomeDevice()
    {
        if (_homeTag == null) return null;
        var buf = new System.Text.StringBuilder(256);
        HomeDescriber.des_device(_home, buf, buf.Capacity);
        return buf.ToString();
    }

    /// <summary>The home-built describer's unit voiceprint of a clip (samples in [-1, 1]), or null when it is off or the
    /// clip is under a second. The samples are rounded to 16 bits as WriteWav stores them, so a live print and one made
    /// later from the clip's file are the same.</summary>
    public float[]? HomePrint(float[] speech) => speech.Length < Transcriber.SampleRate ? null : AnyPrint(speech);

    float[]? HomePrint(short[] pcm) => pcm.Length < Transcriber.SampleRate ? null : AnyPrint(pcm);

    /// <summary>The home-built print of a clip of any length the gate takes (null when off or too short), from the
    /// last clip printed when it is the same array.</summary>
    float[]? AnyPrint(float[] speech)
    {
        if (_lastPrint is { } last && ReferenceEquals(last.Item1, speech)) return last.Item2;
        var print = AnyPrint(ToPcm(speech));
        _lastPrint = Tuple.Create(speech, print);
        return print;
    }

    float[]? AnyPrint(short[] pcm)
    {
        if (_homeTag == null || pcm.Length < ShortestGatePrint) return null;
        var print = new float[_homeDim];
        return HomeDescriber.des_embed(_home, pcm, pcm.Length, print) == 1 ? print : null;
    }

    /// <summary>
    /// The speech gate's call on a clip the VAD let through: its probability that the clip is not speech, and whether
    /// that reaches the bar (then the clip is not transcribed). Null when the gate cannot say: the home-built describer
    /// is off, the gate has not been trained yet, or the clip is too short to print; the clip is transcribed then.
    /// </summary>
    public (bool Skip, float NotSpeech)? Gate(float[] speech, float bar) =>
        _homeTag == null || _gateHead.Classes.Count < 2 || AnyPrint(speech) is not { } print ? null : GateCall(_gateHead, print, bar);

    /// <summary>A trained gate's call on one print: its probability that the clip is not speech, and whether that reaches
    /// the bar. Null when the gate has not been trained. Shared by the daemon (Gate) and voice-check.</summary>
    public static (bool Skip, float NotSpeech)? GateCall(VoiceHead gate, float[] print, float bar)
    {
        if (gate.Classes.Count < 2 || gate.Guess(print) is not { } g) return null;
        var p = g.Name.Equals(NotSpeech, StringComparison.OrdinalIgnoreCase) ? g.Score : 1 - g.Score;
        return (p >= bar, p);
    }

    /// <summary>What the speaking-window rules need to know about Claude's own voice when a clip was heard: seconds since
    /// it last stopped (0 while it speaks, null when it has not spoken), and whether the text matched its own recent
    /// words. Stored with the clip (claude_quiet_s, claude_echo).</summary>
    public readonly record struct ClaudeVoice(double? Quiet, bool Echo);

    /// <summary>Claude's voice as desktop audio has it: never there (the loopback leaves the listener out), so the
    /// speaking-window columns say nothing (NULL and 0).</summary>
    public static readonly ClaudeVoice NoClaude = new(null, false);

    /// <summary>Keeps a clip heard as a sound, not speech, before any voice was named for it (the speech gate turned it
    /// away, the speech model found no words, or its text was a known hallucination): its sound percept, the speech
    /// model's text (for labelling only), the home-built print, the home-trained guess and the gate's, so labelling it can
    /// still correct the gate.</summary>
    public void SaveNotSpeech(long perceptId, string heardAt, string text, float[] speech, ClaudeVoice claude, bool desktop) =>
        Save(perceptId, heardAt, text, speech, HomePrint(speech), null, claude, desktop);

    /// <summary>
    /// Saves one clip and every candidate's guess. homePrint: the home-built describer's unit voiceprint (HomePrint;
    /// null when off or under 1 s); live: the stored percepts.speaker. desktop: heard straight from the machine (desktop
    /// audio), stored with source 'desktop', and not kept on a database without voice_clips.source. Never throws: a
    /// failure is logged and the percept stands.
    /// </summary>
    public void Save(long perceptId, string heardAt, string text, float[] speech, float[]? homePrint, (string Name, float Score)? live,
        ClaudeVoice claude, bool desktop)
    {
        if (desktop && !_sourceColumn) return;
        string? path = null;
        try
        {
            var day = Path.Combine(_folder, heardAt[..10]);
            Directory.CreateDirectory(day);
            path = Path.Combine(day, $"{perceptId}.wav");
            WriteWav(path, speech);
            var home = homePrint != null ? _homeHead.Guess(homePrint) : null;
            // Under a second, homePrint is null (no voice guess), but the gate still has a print for the clip.
            var stored = homePrint ?? AnyPrint(speech);
            var gate = stored != null ? _gateHead.Guess(stored) : null;
            var isScore = Random.Shared.NextDouble() < _scoreShare;
            lock (_gate)
            {
                using var tx = _db.BeginTransaction();
                using var cmd = _db.CreateCommand();
                cmd.Transaction = tx;
                // Mic clips leave source to its default ('mic'), so this runs on a database without the column.
                cmd.CommandText = "INSERT INTO voice_clips (percept_id, heard_at, duration_s, wav_path, heard_text, is_score_clip, " +
                                  (_claudeColumns ? "claude_quiet_s, claude_echo, " : "") + (desktop ? "source, " : "") + "created_at) " +
                                  "VALUES (@pid, @at, @dur, @path, @text, @score, " +
                                  (_claudeColumns ? "@quiet, @echo, " : "") + (desktop ? "'desktop', " : "") + "@at); SELECT last_insert_rowid();";
                cmd.Parameters.AddWithValue("@quiet", (object?)claude.Quiet ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@echo", claude.Echo ? 1 : 0);
                cmd.Parameters.AddWithValue("@pid", perceptId);
                cmd.Parameters.AddWithValue("@at", heardAt);
                cmd.Parameters.AddWithValue("@dur", speech.Length / (double)Transcriber.SampleRate);
                cmd.Parameters.AddWithValue("@path", path);
                cmd.Parameters.AddWithValue("@text", text);
                cmd.Parameters.AddWithValue("@score", isScore ? 1 : 0);
                var clipId = (long)(cmd.ExecuteScalar() ?? 0L);
                if (stored != null && _homeTag != null)
                {
                    cmd.Parameters.Clear();
                    cmd.CommandText = "INSERT INTO voice_prints (clip_id, describer, voiceprint, made_at) VALUES (@clip, @desc, @print, @at)";
                    cmd.Parameters.AddWithValue("@clip", clipId);
                    cmd.Parameters.AddWithValue("@desc", _homeTag);
                    cmd.Parameters.AddWithValue("@print", ToBlob(stored));
                    cmd.Parameters.AddWithValue("@at", heardAt);
                    cmd.ExecuteNonQuery();
                }
                cmd.Parameters.Clear();
                cmd.CommandText = "INSERT INTO voice_guesses (clip_id, model, guess, score, guessed_at) VALUES (@clip, @model, @guess, @score, @at)";
                foreach (var (model, guess) in new[] { (HomeModel, home), (LiveModel, live), (GateModel, gate) })
                {
                    if (guess is not { } g) continue;
                    cmd.Parameters.Clear();
                    cmd.Parameters.AddWithValue("@clip", clipId);
                    cmd.Parameters.AddWithValue("@model", model);
                    cmd.Parameters.AddWithValue("@guess", g.Name);
                    cmd.Parameters.AddWithValue("@score", g.Score);
                    cmd.Parameters.AddWithValue("@at", heardAt);
                    cmd.ExecuteNonQuery();
                }
                tx.Commit();
            }
        }
        catch (Exception ex)
        {
            _log($"Clip store: {(perceptId is { } pid ? $"clip for percept {pid}" : desktop ? "a desktop clip heard as not speech" : "a clip the gate turned away")} " +
                 $"not kept: {ex.Message}");
            if (path != null) try { File.Delete(path); } catch { /* best effort */ }
        }
    }

    /// <summary>
    /// Home-built prints and guesses (home-trained for a second or more, the gate's for any part it can print) for clips
    /// that have audio but no print from the installed describer yet: the parts the labelling window cuts from a clip with
    /// two voices in it (Listener.exe clip-prints). Returns how many clips got a print (none when the describer is off).
    /// It trains nothing, so in clip-prints' own process (untrained) it makes no guesses: the daemon's training loop
    /// guesses every open clip that has none within a minute (training here once took 4.5 of the 5 seconds the window
    /// waited after each split).
    /// </summary>
    public int Describe(IEnumerable<long> clipIds)
    {
        if (_homeTag == null) return 0;
        var described = 0;
        foreach (var clipId in clipIds)
        {
            string? path = null;
            lock (_gate)
            {
                using var cmd = _db.CreateCommand();
                cmd.CommandText = "SELECT c.wav_path FROM voice_clips c WHERE c.id = @id " +
                                  "AND NOT EXISTS (SELECT 1 FROM voice_prints p WHERE p.clip_id = c.id AND p.describer = @desc)";
                cmd.Parameters.AddWithValue("@id", clipId);
                cmd.Parameters.AddWithValue("@desc", _homeTag);
                path = cmd.ExecuteScalar() as string;
            }
            if (path == null) continue;
            try
            {
                var pcm = ReadPcm(path);
                if (AnyPrint(pcm) is not { } print) continue;
                var home = pcm.Length >= Transcriber.SampleRate ? _homeHead.Guess(print) : null;
                var gate = _gateHead.Guess(print);
                var now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                lock (_gate)
                {
                    using var tx = _db.BeginTransaction();
                    using var cmd = _db.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "INSERT INTO voice_prints (clip_id, describer, voiceprint, made_at) VALUES (@id, @desc, @print, @at) " +
                                      "ON CONFLICT (clip_id, describer) DO UPDATE SET voiceprint = excluded.voiceprint, made_at = excluded.made_at";
                    cmd.Parameters.AddWithValue("@id", clipId);
                    cmd.Parameters.AddWithValue("@desc", _homeTag);
                    cmd.Parameters.AddWithValue("@print", ToBlob(print));
                    cmd.Parameters.AddWithValue("@at", now);
                    cmd.ExecuteNonQuery();
                    cmd.CommandText = "INSERT INTO voice_guesses (clip_id, model, guess, score, guessed_at) VALUES (@id, @model, @guess, @score, @at) " +
                                      "ON CONFLICT (clip_id, model) DO UPDATE SET guess = excluded.guess, score = excluded.score, guessed_at = excluded.guessed_at";
                    foreach (var (model, guess) in new[] { (HomeModel, home), (GateModel, gate) })
                    {
                        if (guess is not { } g) continue;
                        cmd.Parameters.Clear();
                        cmd.Parameters.AddWithValue("@id", clipId);
                        cmd.Parameters.AddWithValue("@model", model);
                        cmd.Parameters.AddWithValue("@guess", g.Name);
                        cmd.Parameters.AddWithValue("@score", g.Score);
                        cmd.Parameters.AddWithValue("@at", now);
                        cmd.ExecuteNonQuery();
                    }
                    tx.Commit();
                }
                described++;
            }
            catch (Exception ex) { _log($"Clip store: clip {clipId} not described: {ex.Message}"); }
        }
        return described;
    }

    /// <summary>Keeps the trained layers current in the daemon: gives clips heard before the home-built describer
    /// was installed their print from their audio, and retrains a minute after the labels change.</summary>
    public void StartTraining(CancellationToken ct) => _ = Task.Run(async () =>
    {
        while (!ct.IsCancellationRequested)
        {
            try { BackfillHomePrints(TimeSpan.FromSeconds(50), ct); }
            catch (Exception ex) { _log($"Clip store: home-built prints not backfilled: {ex.Message}"); }
            try { if (_homeTag != null) RefreshHomeHead(backfill: true); }
            catch (Exception ex) { _log($"Clip store: home-trained candidate not retrained: {ex.Message}"); }
            try { if (_homeTag != null) RefreshGate(backfill: true); }
            catch (Exception ex) { _log($"Clip store: speech gate not retrained: {ex.Message}"); }
            // After the prints and retraining above, so a clip's audio never goes before its print is made.
            if (DateTime.Now - _audioDroppedAt >= TimeSpan.FromHours(1))
                try { DropCheckedAudio(); _audioDroppedAt = DateTime.Now; }
                catch (Exception ex) { _log($"Clip store: checked clips' audio not deleted: {ex.Message}"); }
            try { await Task.Delay(HeadCheck, ct); } catch (OperationCanceledException) { return; }
        }
    }, ct);

    /// <summary>Home-built prints for clips that have audio and none from the installed model (short ones too, for the
    /// gate), newest first, for up to the given time (one clip takes a fraction of a second). Returns how many it made.</summary>
    public int BackfillHomePrints(TimeSpan budget, CancellationToken ct = default)
    {
        if (_homeTag == null) return 0;
        var todo = new List<(long Id, string Path)>();
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT c.id, c.wav_path FROM voice_clips c WHERE c.wav_path IS NOT NULL AND c.duration_s >= 0.2 " +
                              "AND NOT EXISTS (SELECT 1 FROM voice_prints p WHERE p.clip_id = c.id AND p.describer = @desc) " +
                              "ORDER BY c.heard_at DESC, c.id DESC";
            cmd.Parameters.AddWithValue("@desc", _homeTag);
            using var r = cmd.ExecuteReader();
            while (r.Read()) todo.Add((r.GetInt64(0), r.GetString(1)));
        }
        if (todo.Count == 0) return 0;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var made = new List<(long Id, float[] Print)>();
        var unreadable = 0;
        foreach (var (id, path) in todo)
        {
            if (clock.Elapsed > budget || ct.IsCancellationRequested) break;
            try { if (AnyPrint(ReadPcm(path)) is { } p) made.Add((id, p)); else unreadable++; }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { unreadable++; }
        }
        if (made.Count > 0)
        {
            var now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            lock (_gate)
            {
                using var tx = _db.BeginTransaction();
                using var cmd = _db.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO voice_prints (clip_id, describer, voiceprint, made_at) VALUES (@id, @desc, @print, @at) " +
                                  "ON CONFLICT (clip_id, describer) DO NOTHING";
                foreach (var (id, print) in made)
                {
                    cmd.Parameters.Clear();
                    cmd.Parameters.AddWithValue("@id", id);
                    cmd.Parameters.AddWithValue("@desc", _homeTag);
                    cmd.Parameters.AddWithValue("@print", ToBlob(print));
                    cmd.Parameters.AddWithValue("@at", now);
                    cmd.ExecuteNonQuery();
                }
                tx.Commit();
            }
        }
        var left = todo.Count - made.Count - unreadable;
        _log($"Clip store: home-built prints for {made.Count} earlier clip(s) in {clock.Elapsed.TotalSeconds:0.0}s" +
             $"{(left > 0 ? $", {left} still to do" : "")}{(unreadable > 0 ? $", {unreadable} without audio it could print" : "")}.");
        return made.Count;
    }

    /// <summary>Sets SpeakerTrainedBar: under it, the home-trained candidate's guess is tagged "other".</summary>
    public void ConfigureNaming(float trainedBar)
    {
        _trainedBar = trainedBar;
        _log($"Clip store: the home-trained candidate names the voices once trained; its guesses under {trainedBar:0.00} are \"other\".");
    }

    /// <summary>Whether the home-trained candidate can name voices now (the describer is on and it has been trained).</summary>
    public bool Naming => _homeTag != null && _homeHead.Classes.Count > 0;

    /// <summary>
    /// The home-trained candidate's tag for a clip (null when it cannot name voices yet, or the clip has no print): its
    /// class in lower case, "other" under SpeakerTrainedBar, and its top guess in lower case whatever the bar (under the
    /// bar, who it leaned towards).
    /// </summary>
    public (string Name, float Score, string Guess)? NameTag(float[]? homePrint) =>
        homePrint == null || !Naming ? null : Tag(_homeHead, homePrint, _trainedBar);

    /// <summary>A trained candidate's tag for one print (null when untrained): its class in lower case, "other" under the
    /// bar, and its top guess in lower case whatever the bar. Shared by the daemon (NameTag) and voice-check.</summary>
    public static (string Name, float Score, string Guess)? Tag(VoiceHead head, float[] print, float bar)
    {
        if (head.Guess(print) is not { } x) return null;
        var guess = x.Name.ToLowerInvariant();
        return (x.Score >= bar ? guess : "other", x.Score, guess);
    }

    /// <summary>Cosine of two voiceprints (1: the same direction).</summary>
    public static float Cosine(float[] a, float[] b)
    {
        double dot = 0, na = 0, nb = 0;
        for (var i = 0; i < a.Length; i++) { dot += a[i] * b[i]; na += a[i] * a[i]; nb += b[i] * b[i]; }
        return na > 0 && nb > 0 ? (float)(dot / Math.Sqrt(na * nb)) : 0f;
    }

    /// <summary>
    /// Retrains the home-trained candidate, over the installed home-built model's voice_prints, when the identified
    /// clips changed since it last trained (added, relabelled or un-identified). With backfill, open clips with a print
    /// and no guess of its own then get one, made before any label of theirs exists, as every guess is. Returns whether
    /// it retrained.
    /// </summary>
    public bool RefreshHomeHead(bool backfill)
    {
        if (_homeTag == null) return false;
        var was = _homeLabels;
        var done = Retrain(_homeHead, ref _homeLabels, HomeModel,
            // Voices are told apart on a second or more: the shorter prints are the gate's.
            "voice_clips c JOIN voice_prints p ON p.clip_id = c.id AND p.describer = @desc AND c.duration_s >= 1", "p.voiceprint", _homeTag, backfill,
            "home-trained candidate", leaveOutNoWords: true);
        // Kept on disk for LoadHomeHead. A failed write costs suggest-cuts its head start and nothing else.
        if (_homeLabels != was && _homeHead.Classes.Count > 0)
            try { _homeHead.Save(HomeHeadFile, _homeTag); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _log($"Clip store: could not keep the home-trained candidate on disk: {e.Message}"); }
        return done;
    }

    string HomeHeadFile => Path.Combine(_folder, "home-trained.head");

    /// <summary>
    /// Takes the home-trained candidate as the running listener last trained it (it writes the weights beside the clips
    /// each time the labels change), instead of training from the labels: a second's work in place of ten. False when
    /// there is none for this describer, or it is over a day old (no listener has been keeping it): train instead.
    /// The labels of the last minute may not be in it yet.
    /// </summary>
    public bool LoadHomeHead()
    {
        if (_homeTag == null) return false;
        try { if (DateTime.UtcNow - File.GetLastWriteTimeUtc(HomeHeadFile) > TimeSpan.FromDays(1)) return false; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        return _homeHead.Load(HomeHeadFile, _homeTag);
    }

    /// <summary>RefreshHead for the speech gate: every identified clip with a home-built print, short ones included, as
    /// Speech or Not speech. A cut clip is speech (two voices in it); only Unclear teaches nothing. A person's sound
    /// with no words in it (Voice, no words: a laugh, a cough) is Not speech here, whoever made it.</summary>
    public bool RefreshGate(bool backfill) =>
        _homeTag != null && Retrain(_gateHead, ref _gateLabels, GateModel,
            "voice_clips c JOIN voice_prints p ON p.clip_id = c.id AND p.describer = @desc", "p.voiceprint", _homeTag, backfill,
            "speech gate", $"CASE WHEN c.owner = '{NotSpeech}' OR {{0}} THEN '{NotSpeech}' ELSE '{Speech}' END", "'Unclear'");

    /// <summary>SQL that is true for a clip (alias c) marked Voice, no words: its owner's voice, with no words in it
    /// (voice_no_words). "0" on a database from before that table. Shared by the daemon and voice-check.</summary>
    public static string NoWordsSql(SqliteConnection db)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM sqlite_schema WHERE type = 'table' AND name = 'voice_no_words'";
        return Convert.ToInt32(cmd.ExecuteScalar()) == 1 ? "EXISTS (SELECT 1 FROM voice_no_words w WHERE w.clip_id = c.id)" : "0";
    }

    /// <summary>ownerAs may hold {0}, replaced by NoWordsSql. leaveOutNoWords: clips marked Voice, no words teach this
    /// head nothing (the voice candidate: such a sound is neither its owner's speech nor background noise).</summary>
    bool Retrain(VoiceHead head, ref string? signature, string model, string from, string printCol, string? desc, bool backfill, string what,
        string ownerAs = "c.owner", string teachNothing = "'Split', 'Unclear'", bool leaveOutNoWords = false)
    {
        string noWords;
        lock (_gate) noWords = NoWordsSql(_db);
        ownerAs = string.Format(ownerAs, noWords);
        // owner is NOCASE: a cut clip, and speech nobody could place, teach nothing.
        var labelled = $"FROM {from} WHERE c.identified_at IS NOT NULL AND {printCol} IS NOT NULL AND c.owner IS NOT NULL " +
                       $"AND c.owner NOT IN ({teachNothing})" + (leaveOutNoWords ? $" AND NOT {noWords}" : "");
        var rows = new List<(string Owner, float[] Print)>();
        var changed = false;
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            if (desc != null) cmd.Parameters.AddWithValue("@desc", desc);
            // The no-words marks are part of the labels: marking or unmarking an identified clip retrains too.
            cmd.CommandText = "SELECT count(*) || '|' || coalesce(max(c.identified_at), '') || '|' || " +
                              "coalesce(sum((c.id % 9973) * (length(c.owner) * 131 + unicode(lower(c.owner)))), 0) || '|' || " +
                              $"coalesce(sum(CASE WHEN {noWords} THEN c.id % 9973 + 1 ELSE 0 END), 0) " + labelled;
            var labels = (string)cmd.ExecuteScalar()!;
            if (labels != signature)
            {
                changed = true;
                signature = labels;
                cmd.CommandText = $"SELECT {ownerAs}, {printCol} " + labelled;
                using var r = cmd.ExecuteReader();
                while (r.Read()) rows.Add((r.GetString(0), FromBlob((byte[])r[1])));
            }
        }
        var clock = System.Diagnostics.Stopwatch.StartNew();
        if (changed && !head.Train(rows)) return false;
        // Labels unchanged: no retraining, but open clips that got their print since (the parts of a split, a backfilled
        // print) are still guessed with the weights there are.
        if (!changed && (!backfill || head.Classes.Count == 0)) return false;
        var guessed = 0;
        if (backfill)
        {
            var open = new List<(long Id, float[] Print)>();
            lock (_gate)
            {
                using var cmd = _db.CreateCommand();
                if (desc != null) cmd.Parameters.AddWithValue("@desc", desc);
                cmd.CommandText = $"SELECT c.id, {printCol} FROM {from} WHERE c.identified_at IS NULL AND {printCol} IS NOT NULL " +
                                  "AND NOT EXISTS (SELECT 1 FROM voice_guesses g WHERE g.clip_id = c.id AND g.model = @model)";
                cmd.Parameters.AddWithValue("@model", model);
                using var r = cmd.ExecuteReader();
                while (r.Read()) open.Add((r.GetInt64(0), FromBlob((byte[])r[1])));
            }
            if (open.Count > 0)
            {
                var now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                lock (_gate)
                {
                    using var tx = _db.BeginTransaction();
                    using var cmd = _db.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "INSERT INTO voice_guesses (clip_id, model, guess, score, guessed_at) VALUES (@id, @model, @guess, @score, @at) " +
                                      "ON CONFLICT (clip_id, model) DO NOTHING";
                    foreach (var (id, print) in open)
                    {
                        if (head.Guess(print) is not { } g) continue;
                        cmd.Parameters.Clear();
                        cmd.Parameters.AddWithValue("@id", id);
                        cmd.Parameters.AddWithValue("@model", model);
                        cmd.Parameters.AddWithValue("@guess", g.Name);
                        cmd.Parameters.AddWithValue("@score", g.Score);
                        cmd.Parameters.AddWithValue("@at", now);
                        guessed += cmd.ExecuteNonQuery();
                    }
                    tx.Commit();
                }
            }
        }
        if (!changed)
        {
            if (guessed > 0) _log($"Clip store: {what} guessed {guessed} open clip(s) printed since it trained.");
            return false;
        }
        _log($"Clip store: {what} on {rows.Count} labelled clips ({string.Join(", ", head.Classes)}) in " +
             $"{clock.Elapsed.TotalSeconds:0.0}s{(guessed > 0 ? $"; guessed {guessed} open clip(s)" : "")}.");
        return true;
    }

    static float[] FromBlob(byte[] blob)
    {
        var v = new float[blob.Length / 4];
        Buffer.BlockCopy(blob, 0, v, 0, blob.Length);
        return v;
    }

    /// <summary>
    /// Deletes the audio of clips that were identified (voice named) with their text checked (not marked Words unclear)
    /// at least ClipCheckedAudioHours ago, and that have every print training needs (the home-built one, when that
    /// describer is on and the clip is long enough to print). The row, label, text and prints stay, so the trained
    /// candidates and the gate learn from it as before; it can no longer be played, or printed by a new describer.
    /// Returns how many clips lost their audio. Off (nothing deleted) when the hours are negative.
    /// </summary>
    public int DropCheckedAudio()
    {
        if (_checkedAudioHours < 0) return 0;
        var cutoff = DateTime.Now.AddHours(-_checkedAudioHours).ToString("yyyy-MM-dd HH:mm:ss");
        var files = new List<string>();
        int silenced;
        lock (_gate)
        {
            using var tx = _db.BeginTransaction();
            using var cmd = _db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT count(*) FROM sqlite_schema WHERE type = 'table' AND name = 'voice_unclear_text'";
            var unclear = Convert.ToInt32(cmd.ExecuteScalar()) == 1
                ? "AND NOT EXISTS (SELECT 1 FROM voice_unclear_text u WHERE u.clip_id = c.id) " : "";
            var printed = _homeTag != null
                ? "AND (c.duration_s < 0.2 OR EXISTS (SELECT 1 FROM voice_prints p WHERE p.clip_id = c.id AND p.describer = @desc)) " : "";
            var which = "FROM voice_clips c WHERE c.identified_at IS NOT NULL AND c.identified_at < @cutoff AND c.wav_path IS NOT NULL " +
                        unclear + printed;
            cmd.Parameters.AddWithValue("@cutoff", cutoff);
            if (_homeTag != null) cmd.Parameters.AddWithValue("@desc", _homeTag);
            cmd.CommandText = "SELECT c.wav_path " + which;
            using (var r = cmd.ExecuteReader()) while (r.Read()) files.Add(r.GetString(0));
            cmd.CommandText = $"UPDATE voice_clips SET wav_path = NULL WHERE id IN (SELECT c.id {which})";
            silenced = cmd.ExecuteNonQuery();
            tx.Commit();
        }
        foreach (var f in files) try { File.Delete(f); } catch { /* gone already */ }
        if (silenced > 0) _log($"Clip store: deleted the audio of {silenced} clip(s) identified, with their text checked, before {cutoff}.");
        return silenced;
    }

    /// <summary>Retention: unidentified clips heard before the cutoff (ClipRetentionDays) go, rows and files.
    /// Identified clips stay, and lose their audio by DropCheckedAudio.</summary>
    public void Prune(string cutoff)
    {
        var files = new List<string>();
        int dropped = 0;
        lock (_gate)
        {
            using var tx = _db.BeginTransaction();
            using var cmd = _db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT wav_path FROM voice_clips WHERE identified_at IS NULL AND heard_at < @cutoff AND wav_path IS NOT NULL";
            cmd.Parameters.AddWithValue("@cutoff", cutoff);
            using (var r = cmd.ExecuteReader()) while (r.Read()) files.Add(r.GetString(0));
            cmd.CommandText = "DELETE FROM voice_guesses WHERE clip_id IN (SELECT id FROM voice_clips WHERE identified_at IS NULL AND heard_at < @cutoff)";
            cmd.ExecuteNonQuery();
            // Unlabelled parts of a split clip go the same way (this connection does not enforce foreign keys).
            cmd.CommandText = "SELECT count(*) FROM sqlite_schema WHERE type = 'table' AND name = 'voice_splits'";
            if (Convert.ToInt32(cmd.ExecuteScalar()) == 1)
            {
                cmd.CommandText = "DELETE FROM voice_splits WHERE part_id IN (SELECT id FROM voice_clips WHERE identified_at IS NULL AND heard_at < @cutoff)";
                cmd.ExecuteNonQuery();
            }
            foreach (var table in new[] { "voice_unclear_text", "voice_no_words", "voice_prints" })
            {
                cmd.CommandText = $"SELECT count(*) FROM sqlite_schema WHERE type = 'table' AND name = '{table}'";
                if (Convert.ToInt32(cmd.ExecuteScalar()) != 1) continue;
                cmd.CommandText = $"DELETE FROM {table} WHERE clip_id IN (SELECT id FROM voice_clips WHERE identified_at IS NULL AND heard_at < @cutoff)";
                cmd.ExecuteNonQuery();
            }
            cmd.CommandText = "DELETE FROM voice_clips WHERE identified_at IS NULL AND heard_at < @cutoff";
            dropped = cmd.ExecuteNonQuery();
            tx.Commit();
        }
        foreach (var f in files) try { File.Delete(f); } catch { /* gone already */ }
        DropCheckedAudio();
        // Day folders the prune emptied.
        try
        {
            foreach (var dir in Directory.GetDirectories(_folder))
                if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
        }
        catch { /* best effort */ }
        _log($"Pruned {dropped} unidentified clip(s) heard before {cutoff}.");
    }

    static byte[] ToBlob(float[] v)
    {
        var bytes = new byte[v.Length * 4];
        Buffer.BlockCopy(v, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    /// <summary>Mono 16-bit PCM (16 kHz unless told otherwise), the canonical 44-byte header.</summary>
    public static void WriteWav(string path, float[] samples, int rate = Transcriber.SampleRate)
    {
        using var w = new BinaryWriter(File.Create(path));
        var data = samples.Length * 2;
        w.Write("RIFF"u8); w.Write(36 + data); w.Write("WAVE"u8);
        w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1);
        w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8); w.Write(data);
        var pcm = new byte[data];
        var q = ToPcm(samples);
        Buffer.BlockCopy(q, 0, pcm, 0, data);
        w.Write(pcm);
    }

    /// <summary>Samples in [-1, 1] rounded to 16 bits, exactly as WriteWav stores them.</summary>
    public static short[] ToPcm(float[] samples)
    {
        var q = new short[samples.Length];
        for (var i = 0; i < samples.Length; i++) q[i] = (short)Math.Clamp((int)MathF.Round(samples[i] * 32767f), short.MinValue, short.MaxValue);
        return q;
    }

    static float[] FromPcm(short[] pcm)
    {
        var s = new float[pcm.Length];
        for (var i = 0; i < pcm.Length; i++) s[i] = pcm[i] / 32768f;
        return s;
    }

    /// <summary>Reads a 16 kHz mono 16-bit PCM WAV (what WriteWav makes, or any such file) as samples in [-1, 1].</summary>
    public static float[] ReadWav(string path) => FromPcm(ReadPcm(path));

    /// <summary>Reads a 16 kHz mono 16-bit PCM WAV as its 16-bit samples.</summary>
    public static short[] ReadPcm(string path)
    {
        var b = File.ReadAllBytes(path);
        if (b.Length < 12 || b[0] != 'R' || b[1] != 'I' || b[2] != 'F' || b[3] != 'F') throw new InvalidDataException($"{path} is not a WAV file.");
        int at = 12, channels = 0, rate = 0, bits = 0;
        while (at + 8 <= b.Length)
        {
            var id = System.Text.Encoding.ASCII.GetString(b, at, 4);
            var size = BitConverter.ToInt32(b, at + 4);
            var body = at + 8;
            if (id == "fmt ")
            {
                channels = BitConverter.ToInt16(b, body + 2);
                rate = BitConverter.ToInt32(b, body + 4);
                bits = BitConverter.ToInt16(b, body + 14);
            }
            else if (id == "data")
            {
                if (channels != 1 || rate != Transcriber.SampleRate || bits != 16)
                    throw new InvalidDataException($"{path}: need 16 kHz mono 16-bit PCM, found {rate} Hz, {channels} channel(s), {bits}-bit.");
                var n = Math.Min(size, b.Length - body) / 2;
                var samples = new short[n];
                Buffer.BlockCopy(b, body, samples, 0, 2 * n);
                return samples;
            }
            at = body + size + (size & 1);
        }
        throw new InvalidDataException($"{path} has no audio data.");
    }
}

/// <summary>describer.dll (listener\describer, C++): the home-built describer, on the NPU when the machine has one
/// that takes it (through DirectML), else on the CPU.</summary>
static class HomeDescriber
{
    [DllImport("describer", CallingConvention = CallingConvention.Cdecl)]
    public static extern int des_version();

    /// <summary>device: 0 the NPU when there is one, else the CPU; 1 the CPU only (version 2).</summary>
    [DllImport("describer", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    public static extern IntPtr des_load_on(string path, int device);

    /// <summary>Where the network runs, as text (version 2).</summary>
    [DllImport("describer", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    public static extern int des_device(IntPtr handle, System.Text.StringBuilder buf, int n);

    [DllImport("describer", CallingConvention = CallingConvention.Cdecl)]
    public static extern int des_dim(IntPtr handle);

    [DllImport("describer", CallingConvention = CallingConvention.Cdecl)]
    public static extern int des_embed(IntPtr handle, short[] pcm, int n, float[] print);

    [DllImport("describer", CallingConvention = CallingConvention.Cdecl)]
    public static extern void des_close(IntPtr handle);
}
