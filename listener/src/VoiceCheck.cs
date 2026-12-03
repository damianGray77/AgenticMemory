using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Listener;

/// <summary>
/// Listener.exe voice-check: replays the labelled clips through the speech gate and WhoSpoke, the same code the daemon
/// runs, and prints how often each part of the chain was right. It writes nothing to the database.
///
/// Every day is held out in turn. The home-trained candidate and the gate are trained on the other days' labels (by the
/// daemon's rules: ClipStore.Retrain), then that day's clips run through the chain in the order they were heard:
/// the gate, the noise-text filter (WhoSpoke.NoiseText), then WhoSpoke.Decide. Unlabelled clips are replayed too, so
/// continuity follows the day as it was; only labelled clips are scored. The parts cut from a split clip were never
/// heard live, so only their parent is replayed (and, labelled Split, not scored). The speaking-window rules need what
/// Claude's voice was doing (claude_quiet_s, claude_echo): a clip from before those were recorded is replayed as if
/// Claude was silent, and one labelled Claude is then left out of the score. Desktop clips (voice_clips.source) are
/// replayed as the daemon runs them: the same chain, on a WhoSpoke of their own (each stream keeps its own continuity),
/// with no Claude in them and never answered (WhoSpoke's machine rule). A clip marked Voice, no words (a person's
/// laugh, a cough: voice_no_words) trains the gate as Not speech and the candidate not at all, as the daemon has it,
/// and is scored as Not speech: it should be turned away, whoever made it.
///
/// Training is deterministic, so the same database gives the same numbers: to judge a change, run the installed build
/// and the new one on the same copy (--save from one, --against in the other). Any number that got worse is marked,
/// and the exit code is 1.
/// </summary>
public static class VoiceCheck
{
    const string NotSpeech = "not speech";

    sealed record Row(long Id, DateTime At, double Seconds, string Text, string? Owner, bool Part, float[]? Print,
        double? ClaudeQuiet, bool Echo, bool Desktop, bool NoWords);

    /// <summary>One number: how many of how many, and whether more is better.</summary>
    sealed record Count(string Name, int Of, int In, bool HigherIsBetter)
    {
        public double Share => In > 0 ? (double)Of / In : 0;
    }

    public static int Run(string dbPath, string homeTag, string owner, Func<WhoSpoke> rules, float trainedBar, bool gateOn,
        float gateBar, IEnumerable<string> hallucinations, string? savePath, string? againstPath, Action<string> say)
    {
        owner = owner.ToLowerInvariant();
        var rows = Load(dbPath, homeTag);
        var days = rows.Where(r => r.Owner != null && !r.Part).Select(r => r.At.Date).Distinct().Order().ToList();
        if (days.Count < 2) { say("voice-check needs labelled clips from at least two days."); return 2; }
        say($"voice-check: {rows.Count} clips, {rows.Count(r => r.Print != null)} with home-built prints ({homeTag}), " +
            $"{rows.Count(r => r.Owner != null)} labelled ({rows.Count(r => r.Owner != null && r.Desktop)} from desktop audio), " +
            $"over {days.Count} days; each day replayed with the candidate and the gate trained on the others.");

        // The tallies, named once here so the report, --save and --against agree.
        var t = new Dictionary<string, (int Of, int In, bool Higher)>();
        void Tally(string name, bool hit, bool higher = true)
        {
            var (of, n, _) = t.GetValueOrDefault(name);
            t[name] = (of + (hit ? 1 : 0), n + 1, higher);
        }

        var clock = System.Diagnostics.Stopwatch.StartNew();
        foreach (var day in days)
        {
            var voiceHead = new VoiceHead();
            var gateHead = new VoiceHead();
            var training = rows.Where(r => r.At.Date != day && r.Owner != null && r.Print != null).ToList();
            // ClipStore.RefreshHomeHead: a second or more, Split and Unclear teach nothing.
            voiceHead.Train(training.Where(r => r.Seconds >= 1 && !r.NoWords && !IsAny(r.Owner!, "Split", "Unclear"))
                .Select(r => (r.Owner!, r.Print!)).ToList());
            // ClipStore.RefreshGate: any length; Not speech or Speech; only Unclear teaches nothing.
            gateHead.Train(training.Where(r => !IsAny(r.Owner!, "Unclear"))
                .Select(r => (r.NoWords || IsAny(r.Owner!, "Not speech") ? "Not speech" : "Speech", r.Print!)).ToList());
            var who = rules();
            var machineWho = rules();   // desktop audio's own continuity, as the daemon keeps it
            var naming = voiceHead.Classes.Count > 0;

            foreach (var r in rows.Where(r => r.At.Date == day && !r.Part))
            {
                // The chain, as the daemon runs it.
                var gated = gateOn && r.Print != null && ClipStore.GateCall(gateHead, r.Print, gateBar) is { Skip: true };
                var noiseText = !gated && WhoSpoke.NoiseText(r.Text, hallucinations) != null;
                WhoSpoke.Verdict? v = null;
                if (!gated && !noiseText)
                {
                    var print = r.Seconds >= 1 ? r.Print : null;   // ClipStore.HomePrint: voices are told apart on a second or more
                    var tag = print != null && naming ? ClipStore.Tag(voiceHead, print, trainedBar) : null;
                    v = (r.Desktop ? machineWho : who).Decide(new WhoSpoke.Clip(print, tag, r.Seconds, r.At, r.ClaudeQuiet, r.Echo,
                        naming, Machine: r.Desktop));
                }

                if (r.Owner == null || IsAny(r.Owner, "Split", "Unclear")) continue;
                var truth = r.NoWords ? NotSpeech : r.Owner.ToLowerInvariant();
                if (truth == "claude" && r.ClaudeQuiet == null) continue;   // its speaking window was not recorded
                var isSpeech = truth != NotSpeech;
                var called = gated || noiseText ? NotSpeech : v!.Value.Speaker;

                if (gateOn)
                {
                    if (isSpeech) Tally("gate: speech turned away", gated, higher: false);
                    else Tally("gate: noise turned away", gated);
                }
                if (isSpeech) Tally("speech heard as not speech (gate, text or voice)", called == NotSpeech, higher: false);
                else Tally("noise heard as speech", called != NotSpeech, higher: false);
                // Naming: speech of a second or more that reached the candidate.
                if (isSpeech && v is { } n && r.Seconds >= 1 && n.Speaker is { } s && s != NotSpeech)
                {
                    Tally("voices: named right", s == truth);
                    Tally("voices: given someone else's name", s != truth && s != "other", higher: false);
                }
                if (truth == owner) Tally($"{owner}: named {owner}", called == owner);
                else Tally($"others: named {owner}", called == owner, higher: false);
                // What reaches the addressee and responder.
                var reaches = v is { MayAnswer: true };
                if (truth == owner) Tally($"{owner}: may be answered", reaches);
                else Tally("others: may be answered", reaches, higher: false);
                if (v is { Why: WhoSpoke.Reason.Stick }) Tally("stick: carried the right name", called == truth);
                if (v is { Why: WhoSpoke.Reason.Self or WhoSpoke.Reason.Echo }) Tally("self/echo: really Claude", truth == "claude");
                if (truth == owner && r.ClaudeQuiet != null && WhoSpoke.InWindow(r.ClaudeQuiet, r.Seconds))
                    Tally($"{owner} while Claude spoke: kept", called == owner);
            }
        }

        // Printed in the order of the chain: the gate, not speech, voices, the owner, others, then the rules.
        string[] order = ["gate: ", "speech heard", "noise heard", "voices: ", $"{owner}: ", "others: ", "stick: ", "self/echo: ", $"{owner} while"];
        var counts = t.Select(kv => new Count(kv.Key, kv.Value.Of, kv.Value.In, kv.Value.Higher))
            .OrderBy(c => Array.FindIndex(order, o => c.Name.StartsWith(o, StringComparison.Ordinal))).ThenBy(c => c.Name, StringComparer.Ordinal)
            .ToList();
        var before = againstPath != null ? JsonSerializer.Deserialize<List<Count>>(File.ReadAllText(againstPath)) : null;
        var worse = 0;
        foreach (var c in counts)
        {
            var line = $"  {c.Name,-52} {c.Of,5} of {c.In,-5} {c.Share * 100,6:0.0}%";
            if (before?.FirstOrDefault(b => b.Name == c.Name) is { } b)
            {
                var delta = (c.Share - b.Share) * 100;
                var bad = c.HigherIsBetter ? delta < -0.05 : delta > 0.05;
                if (bad) worse++;
                line += Math.Abs(delta) < 0.05 ? "   same" : $"   {delta,+6:+0.0;-0.0} pts{(bad ? "  WORSE" : "")}";
            }
            say(line);
        }
        say($"Replayed in {clock.Elapsed.TotalSeconds:0.0}s.");
        if (savePath != null)
        {
            File.WriteAllText(savePath, JsonSerializer.Serialize(counts, new JsonSerializerOptions { WriteIndented = true }));
            say($"Saved to {savePath}.");
        }
        if (before == null) return 0;
        say(worse == 0 ? "Nothing got worse." : $"{worse} number(s) got worse.");
        return worse == 0 ? 0 : 1;
    }

    static bool IsAny(string owner, params string[] names) => names.Any(n => owner.Equals(n, StringComparison.OrdinalIgnoreCase));

    static List<Row> Load(string dbPath, string homeTag)
    {
        using var db = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM pragma_table_info('voice_clips') WHERE name IN ('claude_quiet_s', 'claude_echo')";
        var claudeColumns = Convert.ToInt32(cmd.ExecuteScalar()) == 2;
        cmd.CommandText = "SELECT count(*) FROM pragma_table_info('voice_clips') WHERE name = 'source'";
        var sourceColumn = Convert.ToInt32(cmd.ExecuteScalar()) == 1;
        cmd.CommandText =
            "SELECT c.id, c.heard_at, c.duration_s, c.heard_text, CASE WHEN c.identified_at IS NOT NULL THEN c.owner END, " +
            "EXISTS (SELECT 1 FROM voice_splits s WHERE s.part_id = c.id), p.voiceprint, " +
            (claudeColumns ? "c.claude_quiet_s, c.claude_echo, " : "NULL, 0, ") +
            (sourceColumn ? "c.source = 'desktop', " : "0, ") + ClipStore.NoWordsSql(db) + " " +
            "FROM voice_clips c LEFT JOIN voice_prints p ON p.clip_id = c.id AND p.describer = @desc ORDER BY c.heard_at, c.id";
        cmd.Parameters.AddWithValue("@desc", homeTag);
        var rows = new List<Row>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            float[]? print = null;
            if (!r.IsDBNull(6))
            {
                var blob = (byte[])r[6];
                print = new float[blob.Length / 4];
                Buffer.BlockCopy(blob, 0, print, 0, blob.Length);
            }
            rows.Add(new Row(r.GetInt64(0), DateTime.ParseExact(r.GetString(1), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                r.GetDouble(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.GetInt64(5) == 1, print,
                r.IsDBNull(7) ? null : r.GetDouble(7), !r.IsDBNull(8) && r.GetInt64(8) == 1, r.GetInt64(9) == 1,
                r.GetInt64(10) == 1));
        }
        return rows;
    }
}
