using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;

namespace Listener;

/// <summary>
/// Keeps every speech clip that becomes a percept, for teaching voice identification. The clip is saved as a 16 kHz
/// mono 16-bit WAV under ClipFolder (one folder per day, named by percept id), with a voice_clips row holding its
/// voiceprint (so learned profiles never need the audio again) and a random score-clip flag, and one voice_guesses
/// row per candidate model, written now, before any label exists:
///   wespeaker-enrolled  the enrolled fingerprints (voices\*.json), raw best match at SpeakerThreshold;
///   wespeaker-learned   the same voiceprint against the running averages the labelling window keeps in
///                       voice_profiles (voiceid.dll decides);
///   wespeaker-trained   a softmax layer over the voiceprint trained on every identified clip, Not speech included
///                       (VoiceHead.cs), retrained as the labels change; open clips without its guess get one then;
///   home-trained        the same layer over the home-built describer's voiceprints (describer.dll, voice_prints),
///                       when HomeDescriber's model is installed; clips heard before it get their print from their
///                       audio in the background, and open ones a guess then;
///   live                the tag actually stored in percepts.speaker;
///   gate                the speech gate: "Speech" or "Not speech", a two-class layer over the home-built prints
///                       trained on every identified clip but Unclear (Split is speech), short clips included.
/// The gate stands behind the VAD (Gate): a clip it calls not speech becomes a sound percept (what the sound tagger names
/// it) and is kept here with the speech model's text of it (SaveNotSpeech), so its label can still correct the gate and
/// any words in it can be put right. A clip the voice candidate tags "not speech" also becomes a sound percept, with its
/// live guess kept as "not speech". Clips under one second get a home-built
/// print for the gate but no WeSpeaker voiceprint and no voice guesses. A trained candidate also names the
/// voices in percepts.speaker once it is trusted (SpeakerDecider; UpdateDecider weighs the candidates on the same clips).
/// Labelling happens in VoiceLabeller.exe. Unlabelled clips and their files go at the retention age (Prune).
/// </summary>
public sealed class ClipStore
{
    public const string EnrolledModel = "wespeaker-enrolled";
    public const string LearnedModel = "wespeaker-learned";
    public const string TrainedModel = "wespeaker-trained";
    public const string HomeModel = "home-trained";
    public const string LiveModel = "live";
    public const string GateModel = "gate";
    const string Describer = "wespeaker-resnet34";
    // The gate's two classes, and the shortest clip it prints (the describer needs 16 frames; the VAD's shortest is 0.29 s).
    const string Speech = "Speech", NotSpeech = "Not speech";
    const int ShortestGatePrint = Transcriber.SampleRate / 5;
    // How often the daemon looks for new labels to retrain the trained candidates on.
    static readonly TimeSpan HeadCheck = TimeSpan.FromMinutes(1);

    readonly VoiceHead _head = new();
    string? _headLabels;   // the labels the trained candidate last trained on (count, newest, checksum)

    // The home-built describer (describer.dll) and the trained layer over its prints. _homeTag names the model file
    // in voice_prints.describer; null: off.
    readonly VoiceHead _homeHead = new();
    string? _homeLabels;
    IntPtr _home;
    string? _homeTag;
    int _homeDim;

    // The speech gate over the same prints, and the last clip it printed: the transcriber asks the gate first, then
    // hands the same array on for voice ID and saving, which reuse the print instead of making it again.
    readonly VoiceHead _gateHead = new();
    string? _gateLabels;
    volatile Tuple<float[], float[]?>? _lastPrint;

    // Who names the voices in percepts.speaker (listener.json SpeakerDecider). "auto" starts with the enrolled
    // fingerprints and weighs whoever names the voices against each other candidate on the newest DeciderWindow
    // labelled clips both guessed before they were labelled, scoring each as it would actually tag (a trained guess
    // under the bar is "other"). A challenger takes over when its lower bound clears the current one's share on at
    // least DeciderMinClips clips: only on a clear lead, so it does not flap.
    public const int DeciderWindow = 200, DeciderMinClips = 30;
    string _decider = "enrolled";
    float _trainedBar = 0.7f;
    volatile string _deciding = EnrolledModel;
    string? _deciderNote;   // the last comparison logged

    readonly SqliteConnection _db;
    readonly object _gate;
    readonly string _folder;
    readonly double _scoreShare;
    readonly bool _deleteLabelledAudio;
    readonly Action<string> _log;
    readonly bool _learned;
    readonly VoiceId.Rules _rules;

    ClipStore(SqliteConnection db, object gate, string folder, double scoreShare, bool deleteLabelledAudio, Action<string> log)
    {
        _db = db;
        _gate = gate;
        _folder = folder;
        _scoreShare = scoreShare;
        _deleteLabelledAudio = deleteLabelledAudio;
        _log = log;
        try
        {
            if (VoiceId.vid_version() < 1) throw new InvalidOperationException("too old");
            VoiceId.vid_default_rules(out _rules);
            _learned = true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or InvalidOperationException)
        {
            log($"Clip store: voiceid.dll unavailable ({ex.Message}); the learned candidate makes no guesses.");
        }
    }

    /// <summary>The store, or null (logged) when the voice tables are not in the database yet.</summary>
    public static ClipStore? Open(SqliteConnection db, object gate, string folder, double scoreShare, bool deleteLabelledAudio, Action<string> log)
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
        Directory.CreateDirectory(folder);
        var store = new ClipStore(db, gate, folder, scoreShare, deleteLabelledAudio, log);
        log($"Clip store: clips to {folder}, 1 in {(scoreShare > 0 ? 1 / scoreShare : 0):0.#} a score clip" +
            $"{(deleteLabelledAudio ? ", labelled audio deleted once learned" : "")}{(store._learned ? "" : ", learned candidate off")}.");
        return store;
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
            using var sha = System.Security.Cryptography.SHA256.Create();
            using (var f = File.OpenRead(modelPath)) _homeTag = "home-" + Convert.ToHexString(sha.ComputeHash(f))[..12].ToLowerInvariant();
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
    public (bool Skip, float NotSpeech)? Gate(float[] speech, float bar)
    {
        if (_homeTag == null || _gateHead.Classes.Count < 2 || AnyPrint(speech) is not { } print) return null;
        if (_gateHead.Guess(print) is not { } g) return null;
        var p = g.Name.Equals(NotSpeech, StringComparison.OrdinalIgnoreCase) ? g.Score : 1 - g.Score;
        return (p >= bar, p);
    }

    /// <summary>
    /// Saves one clip and every candidate's guess. print: the describer's unit voiceprint (null under 1 s);
    /// homePrint: the home-built describer's (HomePrint; null when off or under 1 s); enrolled: the raw enrolled match
    /// (null when none was made); live: the stored percepts.speaker. Never throws: a failure is logged and the percept stands.
    /// </summary>
    public void Save(long perceptId, string heardAt, string text, float[] speech, float[]? print, float[]? homePrint,
        (string Name, float Score)? enrolled, (string Name, float Score)? live) =>
        Save((long?)perceptId, heardAt, text, speech, print, homePrint, enrolled, live);

    /// <summary>Keeps a clip heard as a sound, not speech, before any voice was named for it (the speech gate turned it
    /// away, or its text was a known hallucination): its sound percept, the speech model's text (for labelling only), the
    /// home-built print, the home-trained guess and the gate's, so labelling it can still correct the gate.</summary>
    public void SaveNotSpeech(long perceptId, string heardAt, string text, float[] speech) =>
        Save(perceptId, heardAt, text, speech, null, HomePrint(speech), null, null);

    void Save(long? perceptId, string heardAt, string text, float[] speech, float[]? print, float[]? homePrint,
        (string Name, float Score)? enrolled, (string Name, float Score)? live)
    {
        string? path = null;
        try
        {
            var day = Path.Combine(_folder, heardAt[..10]);
            Directory.CreateDirectory(day);
            // A clip with no percept is named by when it was kept (n for not speech), unique to the millisecond.
            var name = perceptId?.ToString() ?? $"n{DateTime.Now:HHmmssfff}-{Random.Shared.Next(1000):000}";
            path = Path.Combine(day, $"{name}.wav");
            WriteWav(path, speech);
            (string Name, float Score)? learned = print != null && _learned ? Decide(print) : null;
            var trained = print != null ? _head.Guess(print) : null;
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
                cmd.CommandText = "INSERT INTO voice_clips (percept_id, heard_at, duration_s, wav_path, heard_text, voiceprint, describer, " +
                                  "is_score_clip, created_at) VALUES (@pid, @at, @dur, @path, @text, @print, @desc, @score, @at); " +
                                  "SELECT last_insert_rowid();";
                cmd.Parameters.AddWithValue("@pid", (object?)perceptId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@at", heardAt);
                cmd.Parameters.AddWithValue("@dur", speech.Length / (double)Transcriber.SampleRate);
                cmd.Parameters.AddWithValue("@path", path);
                cmd.Parameters.AddWithValue("@text", text);
                cmd.Parameters.AddWithValue("@print", print != null ? ToBlob(print) : DBNull.Value);
                cmd.Parameters.AddWithValue("@desc", print != null ? Describer : DBNull.Value);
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
                foreach (var (model, guess) in new[] { (EnrolledModel, enrolled), (LearnedModel, learned), (TrainedModel, trained), (HomeModel, home), (LiveModel, live), (GateModel, gate) })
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
            _log($"Clip store: {(perceptId is { } pid ? $"clip for percept {pid}" : "a clip the gate turned away")} not kept: {ex.Message}");
            if (path != null) try { File.Delete(path); } catch { /* best effort */ }
        }
    }

    /// <summary>
    /// Voiceprint and describer guesses (enrolled, learned) for clips that have audio but no voiceprint yet: the parts
    /// the labelling window cuts from a clip with two voices in it (Listener.exe clip-prints). A part under one second
    /// keeps no voiceprint, as a live clip would not. Returns how many clips got a voiceprint.
    /// </summary>
    public int Describe(IEnumerable<long> clipIds, SpeakerId speakerId)
    {
        var described = 0;
        if (_head.Classes.Count == 0) RefreshHead(backfill: false);
        if (_homeTag != null && _homeHead.Classes.Count == 0) RefreshHomeHead(backfill: false);
        foreach (var clipId in clipIds)
        {
            string? path = null;
            lock (_gate)
            {
                using var cmd = _db.CreateCommand();
                cmd.CommandText = "SELECT wav_path FROM voice_clips WHERE id = @id AND voiceprint IS NULL";
                cmd.Parameters.AddWithValue("@id", clipId);
                path = cmd.ExecuteScalar() as string;
            }
            if (path == null) continue;
            try
            {
                var pcm = ReadPcm(path);
                var speech = FromPcm(pcm);
                if (speech.Length < Transcriber.SampleRate) continue;
                var match = speakerId.Identify(speech);
                var print = match?.Print ?? speakerId.Voiceprint(speech);
                (string Name, float Score)? enrolled = match is { } m ? (m.Name, m.Score) : null;
                var learned = _learned ? Decide(print) : null;
                var trained = _head.Guess(print);
                var homePrint = HomePrint(pcm);
                var home = homePrint != null ? _homeHead.Guess(homePrint) : null;
                var now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                lock (_gate)
                {
                    using var tx = _db.BeginTransaction();
                    using var cmd = _db.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "UPDATE voice_clips SET voiceprint = @print, describer = @desc WHERE id = @id";
                    cmd.Parameters.AddWithValue("@print", ToBlob(print));
                    cmd.Parameters.AddWithValue("@desc", Describer);
                    cmd.Parameters.AddWithValue("@id", clipId);
                    cmd.ExecuteNonQuery();
                    if (homePrint != null)
                    {
                        cmd.Parameters.Clear();
                        cmd.CommandText = "INSERT INTO voice_prints (clip_id, describer, voiceprint, made_at) VALUES (@id, @desc, @print, @at) " +
                                          "ON CONFLICT (clip_id, describer) DO UPDATE SET voiceprint = excluded.voiceprint, made_at = excluded.made_at";
                        cmd.Parameters.AddWithValue("@id", clipId);
                        cmd.Parameters.AddWithValue("@desc", _homeTag);
                        cmd.Parameters.AddWithValue("@print", ToBlob(homePrint));
                        cmd.Parameters.AddWithValue("@at", now);
                        cmd.ExecuteNonQuery();
                    }
                    cmd.CommandText = "INSERT INTO voice_guesses (clip_id, model, guess, score, guessed_at) VALUES (@id, @model, @guess, @score, @at) " +
                                      "ON CONFLICT (clip_id, model) DO UPDATE SET guess = excluded.guess, score = excluded.score, guessed_at = excluded.guessed_at";
                    foreach (var (model, guess) in new[] { (EnrolledModel, enrolled), (LearnedModel, learned), (TrainedModel, trained), (HomeModel, home) })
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

    /// <summary>Keeps the trained candidates current in the daemon: gives clips heard before the home-built describer
    /// was installed their print from their audio, retrains a minute after the labels change, and re-weighs who names
    /// the voices (UpdateDecider) every minute.</summary>
    public void StartTraining(CancellationToken ct) => _ = Task.Run(async () =>
    {
        while (!ct.IsCancellationRequested)
        {
            try { BackfillHomePrints(TimeSpan.FromSeconds(50), ct); }
            catch (Exception ex) { _log($"Clip store: home-built prints not backfilled: {ex.Message}"); }
            try { RefreshHead(backfill: true); }
            catch (Exception ex) { _log($"Clip store: trained candidate not retrained: {ex.Message}"); }
            try { if (_homeTag != null) RefreshHomeHead(backfill: true); }
            catch (Exception ex) { _log($"Clip store: home-trained candidate not retrained: {ex.Message}"); }
            try { if (_homeTag != null) RefreshGate(backfill: true); }
            catch (Exception ex) { _log($"Clip store: speech gate not retrained: {ex.Message}"); }
            try { UpdateDecider(); }
            catch (Exception ex) { _log($"Clip store: speaker decider not weighed: {ex.Message}"); }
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

    /// <summary>Sets SpeakerDecider ("enrolled", "trained", "home" or "auto") and SpeakerTrainedBar. Anything else is
    /// "enrolled"; "trained" and "home" make that candidate name the voices as soon as it has been trained.</summary>
    public void ConfigureDecider(string? mode, float trainedBar)
    {
        var m = (mode ?? "").Trim().ToLowerInvariant();
        _decider = m is "trained" or "home" or "auto" ? m : "enrolled";
        _trainedBar = trainedBar;
        _deciding = _decider switch { "trained" => TrainedModel, "home" => HomeModel, _ => EnrolledModel };
        _log($"Clip store: speaker decider {_decider}{(_decider == "enrolled" ? "" : $", trained guesses under {trainedBar:0.00} are \"other\"")}.");
    }

    /// <summary>The candidate that names the voices now: EnrolledModel, TrainedModel or HomeModel.</summary>
    public string Deciding => _deciding;

    /// <summary>
    /// The tag a trained candidate gives a clip when one names the voices now (null when the enrolled fingerprints do,
    /// or that candidate has no classes or no print for this clip): its class in lower case, "other" under
    /// SpeakerTrainedBar, which candidate it was, and its top guess in lower case whatever the bar (under the bar,
    /// who it leaned towards).
    /// </summary>
    public (string Name, float Score, string Model, string Guess)? DeciderTag(float[]? print, float[]? homePrint)
    {
        var model = _deciding;
        var g = model == TrainedModel && print != null ? _head.Guess(print)
              : model == HomeModel && homePrint != null ? _homeHead.Guess(homePrint)
              : null;
        if (g is not { } x) return null;
        var guess = x.Name.ToLowerInvariant();
        return (x.Score >= _trainedBar ? guess : "other", x.Score, model, guess);
    }

    bool Ready(string model) => model == EnrolledModel ||
        (model == TrainedModel ? _head.Classes.Count > 0 : _homeTag != null && _homeHead.Classes.Count > 0);

    /// <summary>
    /// "auto": weighs the candidate that names the voices against each other trained one on the same labelled clips
    /// (see DeciderWindow) and hands the naming to a challenger with a clear lead. Logs the comparisons when the
    /// decision changes, and the first time.
    /// </summary>
    public void UpdateDecider()
    {
        if (_decider != "auto") return;
        var current = Ready(_deciding) ? _deciding : EnrolledModel;
        string? best = null;
        var bestLead = 0f;
        var notes = new List<string>();
        foreach (var challenger in new[] { EnrolledModel, TrainedModel, HomeModel })
        {
            if (challenger == current || !Ready(challenger)) continue;
            var (cur, ch) = Compare(current, challenger);
            notes.Add($"{Short(challenger)} {100 * ch.Share:0}% (at least {100 * ch.Low:0}%) against {Short(current)} {100 * cur.Share:0}% " +
                      $"(at least {100 * cur.Low:0}%) on the same {ch.Scored} labelled clip(s)");
            if (ch.Scored >= DeciderMinClips && ch.Low > cur.Share && ch.Low - cur.Share > bestLead) { best = challenger; bestLead = ch.Low - cur.Share; }
        }
        var was = _deciding;
        _deciding = best ?? current;
        var note = string.Join("; ", notes);
        if (_deciderNote == null || was != _deciding)
            _log($"Clip store: speaker decider auto: {(notes.Count > 0 ? note : "no other candidate trained yet")}: the {Short(_deciding)} " +
                 $"candidate names the voices{(best == null && notes.Count > 0 ? $" (a challenger takes over with {DeciderMinClips}+ clips and a clear lead)" : "")}.");
        _deciderNote = note;
    }

    static string Short(string model) => model switch { EnrolledModel => "enrolled", TrainedModel => "trained", HomeModel => "home-built", _ => model };

    /// <summary>Two candidates' trust on the newest labelled clips both guessed before they were labelled, each scored as
    /// it would tag (a trained candidate's guess under the bar is "other").</summary>
    (VoiceId.Trust A, VoiceId.Trust B) Compare(string a, string b)
    {
        // Right: the tag is the label, or both are "not a known voice" (Other / Not speech, either way round).
        const string Right = "({0} = c.owner OR (lower({0}) IN ('other','not speech') AND lower(c.owner) IN ('other','not speech')))";
        static string Tag(string alias, string model) =>
            model == EnrolledModel ? $"{alias}.guess" : $"(CASE WHEN {alias}.score < @bar THEN 'other' ELSE {alias}.guess END)";
        var ra = new List<byte>();
        var rb = new List<byte>();
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = $"SELECT {string.Format(Right, Tag("a", a))}, {string.Format(Right, Tag("b", b))} FROM voice_clips c " +
                              "JOIN voice_guesses a ON a.clip_id = c.id AND a.model = @a " +
                              "JOIN voice_guesses b ON b.clip_id = c.id AND b.model = @b " +
                              "WHERE c.identified_at IS NOT NULL AND a.guessed_at < c.identified_at AND b.guessed_at < c.identified_at " +
                              "AND c.owner IS NOT NULL AND c.owner <> '' AND c.owner NOT IN ('Split', 'Unclear') " +
                              "ORDER BY c.heard_at DESC, c.id DESC LIMIT @n";
            cmd.Parameters.AddWithValue("@a", a);
            cmd.Parameters.AddWithValue("@b", b);
            cmd.Parameters.AddWithValue("@bar", (double)_trainedBar);
            cmd.Parameters.AddWithValue("@n", DeciderWindow);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                ra.Add((byte)(r.GetInt64(0) != 0 ? 1 : 0));
                rb.Add((byte)(r.GetInt64(1) != 0 ? 1 : 0));
            }
        }
        return (Rate(ra), Rate(rb));
    }

    /// <summary>A trust rating over outcomes (newest first), by voiceid.dll's rule when it is there.</summary>
    VoiceId.Trust Rate(List<byte> outcomes)
    {
        if (_learned)
        {
            VoiceId.vid_trust_rate(outcomes.ToArray(), outcomes.Count, DeciderWindow, out var trust);
            return trust;
        }
        // The same Wilson lower bound, without the dll.
        int n = outcomes.Count, k = outcomes.Count(o => o != 0);
        if (n == 0) return default;
        double p = (double)k / n, z = 1.96, z2 = z * z;
        var low = (p + z2 / (2.0 * n) - z * Math.Sqrt(p * (1 - p) / n + z2 / (4.0 * n * n))) / (1 + z2 / n);
        return new VoiceId.Trust { Scored = n, Correct = k, Share = (float)p, Low = (float)Math.Max(0, low) };
    }

    /// <summary>
    /// Retrains the trained candidate when the identified clips changed since it last trained (added, relabelled or
    /// un-identified). With backfill, open clips with a voiceprint and no trained guess then get one, made before any
    /// label of theirs exists, as every guess is. Returns whether it retrained.
    /// </summary>
    public bool RefreshHead(bool backfill) =>
        Retrain(_head, ref _headLabels, TrainedModel, "voice_clips c", "c.voiceprint", null, backfill, "trained candidate");

    /// <summary>RefreshHead for the home-trained candidate, over the installed home-built model's voice_prints.</summary>
    public bool RefreshHomeHead(bool backfill) =>
        _homeTag != null && Retrain(_homeHead, ref _homeLabels, HomeModel,
            // Voices are told apart on a second or more: the shorter prints are the gate's.
            "voice_clips c JOIN voice_prints p ON p.clip_id = c.id AND p.describer = @desc AND c.duration_s >= 1", "p.voiceprint", _homeTag, backfill,
            "home-trained candidate");

    /// <summary>RefreshHead for the speech gate: every identified clip with a home-built print, short ones included, as
    /// Speech or Not speech. A cut clip is speech (two voices in it); only Unclear teaches nothing.</summary>
    public bool RefreshGate(bool backfill) =>
        _homeTag != null && Retrain(_gateHead, ref _gateLabels, GateModel,
            "voice_clips c JOIN voice_prints p ON p.clip_id = c.id AND p.describer = @desc", "p.voiceprint", _homeTag, backfill,
            "speech gate", $"CASE WHEN c.owner = '{NotSpeech}' THEN '{NotSpeech}' ELSE '{Speech}' END", "'Unclear'");

    bool Retrain(VoiceHead head, ref string? signature, string model, string from, string printCol, string? desc, bool backfill, string what,
        string ownerAs = "c.owner", string teachNothing = "'Split', 'Unclear'")
    {
        // owner is NOCASE: a cut clip, and speech nobody could place, teach nothing.
        var labelled = $"FROM {from} WHERE c.identified_at IS NOT NULL AND {printCol} IS NOT NULL AND c.owner IS NOT NULL " +
                       $"AND c.owner NOT IN ({teachNothing})";
        var rows = new List<(string Owner, float[] Print)>();
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            if (desc != null) cmd.Parameters.AddWithValue("@desc", desc);
            cmd.CommandText = "SELECT count(*) || '|' || coalesce(max(c.identified_at), '') || '|' || " +
                              "coalesce(sum((c.id % 9973) * (length(c.owner) * 131 + unicode(lower(c.owner)))), 0) " + labelled;
            var labels = (string)cmd.ExecuteScalar()!;
            if (labels == signature) return false;
            signature = labels;
            cmd.CommandText = $"SELECT {ownerAs}, {printCol} " + labelled;
            using var r = cmd.ExecuteReader();
            while (r.Read()) rows.Add((r.GetString(0), FromBlob((byte[])r[1])));
        }
        var clock = System.Diagnostics.Stopwatch.StartNew();
        if (!head.Train(rows)) return false;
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

    /// <summary>The learned candidate's guess: the voice whose running average this print clears by the widest margin,
    /// "other" when it clears none, null when no voice has a profile yet.</summary>
    (string Name, float Score)? Decide(float[] print)
    {
        var owners = new List<string>();
        var means = new List<float>();
        var stats = new List<VoiceId.Stats>();
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT owner, clip_count, mean_vector, hit_count, hit_mean, hit_m2, miss_count, miss_mean, miss_m2 " +
                              "FROM voice_profiles WHERE model = @model";
            cmd.Parameters.AddWithValue("@model", LearnedModel);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var blob = (byte[])r["mean_vector"];
                if (blob.Length != print.Length * 4) continue;   // made by another describer
                owners.Add(r.GetString(0));
                var row = new float[print.Length];
                Buffer.BlockCopy(blob, 0, row, 0, blob.Length);
                means.AddRange(row);
                stats.Add(new VoiceId.Stats
                {
                    Count = r.GetInt32(1), HitCount = r.GetInt32(3), HitMean = r.GetDouble(4), HitM2 = r.GetDouble(5),
                    MissCount = r.GetInt32(6), MissMean = r.GetDouble(7), MissM2 = r.GetDouble(8),
                });
            }
        }
        if (owners.Count == 0) return null;
        var rules = _rules;
        var best = VoiceId.vid_decide(print, print.Length, means.ToArray(), stats.ToArray(), owners.Count, ref rules, out var score, out _);
        return best switch
        {
            >= 0 => (owners[best], score),
            -1 => ("other", score),
            _ => null,
        };
    }

    /// <summary>Retention: unlabelled clips heard before the cutoff go, rows and files. Labelled clips stay; with
    /// ClipDeleteLabelledAudio their audio goes once they are identified (the voiceprint is kept).</summary>
    public void Prune(string cutoff)
    {
        var files = new List<string>();
        int dropped = 0, silenced = 0;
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
            foreach (var table in new[] { "voice_unclear_text", "voice_prints" })
            {
                cmd.CommandText = $"SELECT count(*) FROM sqlite_schema WHERE type = 'table' AND name = '{table}'";
                if (Convert.ToInt32(cmd.ExecuteScalar()) != 1) continue;
                cmd.CommandText = $"DELETE FROM {table} WHERE clip_id IN (SELECT id FROM voice_clips WHERE identified_at IS NULL AND heard_at < @cutoff)";
                cmd.ExecuteNonQuery();
            }
            cmd.CommandText = "DELETE FROM voice_clips WHERE identified_at IS NULL AND heard_at < @cutoff";
            dropped = cmd.ExecuteNonQuery();
            if (_deleteLabelledAudio)
            {
                cmd.Parameters.Clear();
                cmd.CommandText = "SELECT wav_path FROM voice_clips WHERE identified_at IS NOT NULL AND wav_path IS NOT NULL";
                using (var r = cmd.ExecuteReader()) while (r.Read()) files.Add(r.GetString(0));
                cmd.CommandText = "UPDATE voice_clips SET wav_path = NULL WHERE identified_at IS NOT NULL AND wav_path IS NOT NULL";
                silenced = cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
        foreach (var f in files) try { File.Delete(f); } catch { /* gone already */ }
        // Day folders the prune emptied.
        try
        {
            foreach (var dir in Directory.GetDirectories(_folder))
                if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
        }
        catch { /* best effort */ }
        _log($"Pruned {dropped} unlabelled clip(s) heard before {cutoff}" + (_deleteLabelledAudio ? $"; deleted the audio of {silenced} labelled clip(s)" : ""));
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

/// <summary>voiceid.dll (listener\voiceid, C++): the voice candidates' arithmetic, shared with VoiceLabeller.exe.</summary>
static class VoiceId
{
    [StructLayout(LayoutKind.Sequential)]
    public struct Stats
    {
        public int Count, HitCount;
        public double HitMean, HitM2;
        public int MissCount, Reserved;
        public double MissMean, MissM2;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Rules
    {
        public float FallbackBar, SpreadK, SpreadFloor, BarMin, BarMax;
        public int MinStats;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Trust
    {
        public int Scored, Correct;
        public float Share, Low;
    }

    [DllImport("voiceid", CallingConvention = CallingConvention.Cdecl)]
    public static extern void vid_trust_rate(byte[] outcomes, int n, int window, out Trust trust);

    [DllImport("voiceid", CallingConvention = CallingConvention.Cdecl)]
    public static extern int vid_version();

    [DllImport("voiceid", CallingConvention = CallingConvention.Cdecl)]
    public static extern void vid_default_rules(out Rules rules);

    [DllImport("voiceid", CallingConvention = CallingConvention.Cdecl)]
    public static extern int vid_decide(float[] print, int dim, float[] means, Stats[] stats, int voices, ref Rules rules,
        out float score, out float bar);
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
