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
///   live                the tag actually stored in percepts.speaker.
/// Clips under one second are stored with no voiceprint and no describer guesses. The trained candidate also names the
/// voices in percepts.speaker once it is trusted (SpeakerDecider; UpdateDecider weighs it against the fingerprints).
/// Labelling happens in VoiceLabeller.exe. Unlabelled clips and their files go at the retention age (Prune).
/// </summary>
public sealed class ClipStore
{
    public const string EnrolledModel = "wespeaker-enrolled";
    public const string LearnedModel = "wespeaker-learned";
    public const string TrainedModel = "wespeaker-trained";
    public const string LiveModel = "live";
    const string Describer = "wespeaker-resnet34";
    // How often the daemon looks for new labels to retrain the trained candidate on.
    static readonly TimeSpan HeadCheck = TimeSpan.FromMinutes(1);

    readonly VoiceHead _head = new();
    string? _headLabels;   // the labels the trained candidate last trained on (count, newest, checksum)

    // Who names the voices in percepts.speaker (listener.json SpeakerDecider): the trained candidate once it is trusted.
    // "auto" compares it with the enrolled fingerprints on the newest DeciderWindow labelled clips both guessed before
    // they were labelled, scoring each as it would actually tag (the trained guess under the bar is "other"). It takes
    // over when its lower bound clears the fingerprints' share on at least DeciderMinClips clips, and hands back when
    // the fingerprints' lower bound clears its share: either way only on a clear lead, so it does not flap.
    public const int DeciderWindow = 200, DeciderMinClips = 30;
    string _decider = "enrolled";
    float _trainedBar = 0.7f;
    volatile bool _trainedDecides;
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
    /// Saves one clip and every candidate's guess. print: the describer's unit voiceprint (null under 1 s);
    /// enrolled: the raw enrolled match (null when none was made); live: the stored percepts.speaker.
    /// Never throws: a failure is logged and the percept stands.
    /// </summary>
    public void Save(long perceptId, string heardAt, string text, float[] speech, float[]? print,
        (string Name, float Score)? enrolled, (string Name, float Score)? live)
    {
        string? path = null;
        try
        {
            var day = Path.Combine(_folder, heardAt[..10]);
            Directory.CreateDirectory(day);
            path = Path.Combine(day, $"{perceptId}.wav");
            WriteWav(path, speech);
            (string Name, float Score)? learned = print != null && _learned ? Decide(print) : null;
            var trained = print != null ? _head.Guess(print) : null;
            var isScore = Random.Shared.NextDouble() < _scoreShare;
            lock (_gate)
            {
                using var tx = _db.BeginTransaction();
                using var cmd = _db.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO voice_clips (percept_id, heard_at, duration_s, wav_path, heard_text, voiceprint, describer, " +
                                  "is_score_clip, created_at) VALUES (@pid, @at, @dur, @path, @text, @print, @desc, @score, @at); " +
                                  "SELECT last_insert_rowid();";
                cmd.Parameters.AddWithValue("@pid", perceptId);
                cmd.Parameters.AddWithValue("@at", heardAt);
                cmd.Parameters.AddWithValue("@dur", speech.Length / (double)Transcriber.SampleRate);
                cmd.Parameters.AddWithValue("@path", path);
                cmd.Parameters.AddWithValue("@text", text);
                cmd.Parameters.AddWithValue("@print", print != null ? ToBlob(print) : DBNull.Value);
                cmd.Parameters.AddWithValue("@desc", print != null ? Describer : DBNull.Value);
                cmd.Parameters.AddWithValue("@score", isScore ? 1 : 0);
                var clipId = (long)(cmd.ExecuteScalar() ?? 0L);
                cmd.Parameters.Clear();
                cmd.CommandText = "INSERT INTO voice_guesses (clip_id, model, guess, score, guessed_at) VALUES (@clip, @model, @guess, @score, @at)";
                foreach (var (model, guess) in new[] { (EnrolledModel, enrolled), (LearnedModel, learned), (TrainedModel, trained), (LiveModel, live) })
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
            _log($"Clip store: clip for percept {perceptId} not kept: {ex.Message}");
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
                var speech = ReadWav(path);
                if (speech.Length < Transcriber.SampleRate) continue;
                var match = speakerId.Identify(speech);
                var print = match?.Print ?? speakerId.Voiceprint(speech);
                (string Name, float Score)? enrolled = match is { } m ? (m.Name, m.Score) : null;
                var learned = _learned ? Decide(print) : null;
                var trained = _head.Guess(print);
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
                    cmd.CommandText = "INSERT INTO voice_guesses (clip_id, model, guess, score, guessed_at) VALUES (@id, @model, @guess, @score, @at) " +
                                      "ON CONFLICT (clip_id, model) DO UPDATE SET guess = excluded.guess, score = excluded.score, guessed_at = excluded.guessed_at";
                    foreach (var (model, guess) in new[] { (EnrolledModel, enrolled), (LearnedModel, learned), (TrainedModel, trained) })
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

    /// <summary>Keeps the trained candidate current in the daemon: retrains a minute after the labels change, and
    /// re-weighs who names the voices (UpdateDecider) every minute.</summary>
    public void StartTraining(CancellationToken ct) => _ = Task.Run(async () =>
    {
        while (!ct.IsCancellationRequested)
        {
            try { RefreshHead(backfill: true); }
            catch (Exception ex) { _log($"Clip store: trained candidate not retrained: {ex.Message}"); }
            try { UpdateDecider(); }
            catch (Exception ex) { _log($"Clip store: speaker decider not weighed: {ex.Message}"); }
            try { await Task.Delay(HeadCheck, ct); } catch (OperationCanceledException) { return; }
        }
    }, ct);

    /// <summary>Sets SpeakerDecider ("enrolled", "trained" or "auto") and SpeakerTrainedBar. Anything but "trained"
    /// or "auto" is "enrolled".</summary>
    public void ConfigureDecider(string? mode, float trainedBar)
    {
        var m = (mode ?? "").Trim().ToLowerInvariant();
        _decider = m is "trained" or "auto" ? m : "enrolled";
        _trainedBar = trainedBar;
        _trainedDecides = _decider == "trained";
        _log($"Clip store: speaker decider {_decider}{(_decider == "enrolled" ? "" : $", trained guesses under {trainedBar:0.00} are \"other\"")}.");
    }

    /// <summary>True when the trained candidate names the voices now (and has been trained).</summary>
    public bool TrainedDecides => _trainedDecides && _head.Classes.Count > 0;

    /// <summary>The voice the trained candidate gives a voiceprint, as percepts.speaker takes it: its class in lower
    /// case, "other" under SpeakerTrainedBar; null when it has no classes yet.</summary>
    public (string Name, float Score)? TrainedTag(float[] print) =>
        _head.Guess(print) is { } g ? (g.Score >= _trainedBar ? g.Name.ToLowerInvariant() : "other", g.Score) : null;

    /// <summary>
    /// "auto": weighs the trained candidate against the enrolled fingerprints on the same labelled clips (see
    /// DeciderWindow) and hands the naming to whichever has a clear lead. Logs the comparison when the decision
    /// changes, and the first time.
    /// </summary>
    public void UpdateDecider()
    {
        if (_decider != "auto") return;
        // Right: the tag is the label, or both are "not a known voice" (Other / Not speech, either way round).
        const string Right = "({0} = c.owner OR (lower({0}) IN ('other','not speech') AND lower(c.owner) IN ('other','not speech')))";
        var enrolledRight = string.Format(Right, "e.guess");
        var trainedRight = string.Format(Right, "(CASE WHEN t.score < @bar THEN 'other' ELSE t.guess END)");
        var e = new List<byte>();
        var t = new List<byte>();
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = $"SELECT {enrolledRight}, {trainedRight} FROM voice_clips c " +
                              "JOIN voice_guesses e ON e.clip_id = c.id AND e.model = @enrolled " +
                              "JOIN voice_guesses t ON t.clip_id = c.id AND t.model = @trained " +
                              "WHERE c.identified_at IS NOT NULL AND e.guessed_at < c.identified_at AND t.guessed_at < c.identified_at " +
                              "AND c.owner IS NOT NULL AND c.owner <> '' AND c.owner NOT IN ('Split', 'Unclear') " +
                              "ORDER BY c.heard_at DESC, c.id DESC LIMIT @n";
            cmd.Parameters.AddWithValue("@enrolled", EnrolledModel);
            cmd.Parameters.AddWithValue("@trained", TrainedModel);
            cmd.Parameters.AddWithValue("@bar", (double)_trainedBar);
            cmd.Parameters.AddWithValue("@n", DeciderWindow);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                e.Add((byte)(r.GetInt64(0) != 0 ? 1 : 0));
                t.Add((byte)(r.GetInt64(1) != 0 ? 1 : 0));
            }
        }
        var en = Rate(e);
        var tr = Rate(t);
        var was = _trainedDecides;
        if (_head.Classes.Count == 0) _trainedDecides = false;
        else if (!was && tr.Scored >= DeciderMinClips && tr.Low > en.Share) _trainedDecides = true;
        else if (was && en.Low > tr.Share) _trainedDecides = false;
        var note = $"trained {100 * tr.Share:0}% (at least {100 * tr.Low:0}%) against enrolled {100 * en.Share:0}% " +
                   $"(at least {100 * en.Low:0}%) on the same {tr.Scored} labelled clip(s)";
        if (_deciderNote == null || was != _trainedDecides)
            _log($"Clip store: speaker decider auto: {note}: the {(_trainedDecides ? "trained candidate names" : "enrolled fingerprints name")} the voices" +
                 (_trainedDecides || tr.Scored >= DeciderMinClips ? "." : $" (the trained candidate needs {DeciderMinClips} clips to take over)."));
        _deciderNote = note;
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
    public bool RefreshHead(bool backfill)
    {
        const string Labelled = "FROM voice_clips WHERE identified_at IS NOT NULL AND voiceprint IS NOT NULL AND owner IS NOT NULL " +
                                "AND owner NOT IN ('Split', 'Unclear')";   // owner is NOCASE: a cut clip, and speech nobody could place, teach nothing
        var rows = new List<(string Owner, float[] Print)>();
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT count(*) || '|' || coalesce(max(identified_at), '') || '|' || " +
                              "coalesce(sum((id % 9973) * (length(owner) * 131 + unicode(lower(owner)))), 0) " + Labelled;
            var labels = (string)cmd.ExecuteScalar()!;
            if (labels == _headLabels) return false;
            _headLabels = labels;
            cmd.CommandText = "SELECT owner, voiceprint " + Labelled;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var blob = (byte[])r[1];
                var print = new float[blob.Length / 4];
                Buffer.BlockCopy(blob, 0, print, 0, blob.Length);
                rows.Add((r.GetString(0), print));
            }
        }
        var clock = System.Diagnostics.Stopwatch.StartNew();
        if (!_head.Train(rows)) return false;
        var guessed = 0;
        if (backfill)
        {
            var open = new List<(long Id, float[] Print)>();
            lock (_gate)
            {
                using var cmd = _db.CreateCommand();
                cmd.CommandText = "SELECT c.id, c.voiceprint FROM voice_clips c WHERE c.identified_at IS NULL AND c.voiceprint IS NOT NULL " +
                                  "AND NOT EXISTS (SELECT 1 FROM voice_guesses g WHERE g.clip_id = c.id AND g.model = @model)";
                cmd.Parameters.AddWithValue("@model", TrainedModel);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var blob = (byte[])r[1];
                    var print = new float[blob.Length / 4];
                    Buffer.BlockCopy(blob, 0, print, 0, blob.Length);
                    open.Add((r.GetInt64(0), print));
                }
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
                        if (_head.Guess(print) is not { } g) continue;
                        cmd.Parameters.Clear();
                        cmd.Parameters.AddWithValue("@id", id);
                        cmd.Parameters.AddWithValue("@model", TrainedModel);
                        cmd.Parameters.AddWithValue("@guess", g.Name);
                        cmd.Parameters.AddWithValue("@score", g.Score);
                        cmd.Parameters.AddWithValue("@at", now);
                        guessed += cmd.ExecuteNonQuery();
                    }
                    tx.Commit();
                }
            }
        }
        _log($"Clip store: trained candidate on {rows.Count} labelled clips ({string.Join(", ", _head.Classes)}) in " +
             $"{clock.Elapsed.TotalSeconds:0.0}s{(guessed > 0 ? $"; guessed {guessed} open clip(s)" : "")}.");
        return true;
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
            cmd.CommandText = "SELECT count(*) FROM sqlite_schema WHERE type = 'table' AND name = 'voice_unclear_text'";
            if (Convert.ToInt32(cmd.ExecuteScalar()) == 1)
            {
                cmd.CommandText = "DELETE FROM voice_unclear_text WHERE clip_id IN (SELECT id FROM voice_clips WHERE identified_at IS NULL AND heard_at < @cutoff)";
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
        for (var i = 0; i < samples.Length; i++)
        {
            var s = (short)Math.Clamp((int)MathF.Round(samples[i] * 32767f), short.MinValue, short.MaxValue);
            pcm[2 * i] = (byte)s;
            pcm[2 * i + 1] = (byte)(s >> 8);
        }
        w.Write(pcm);
    }

    /// <summary>Reads a 16 kHz mono 16-bit PCM WAV (what WriteWav makes, or any such file) as samples in [-1, 1].</summary>
    public static float[] ReadWav(string path)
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
                var samples = new float[n];
                for (var i = 0; i < n; i++) samples[i] = BitConverter.ToInt16(b, body + 2 * i) / 32768f;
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
