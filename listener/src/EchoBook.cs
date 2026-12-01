namespace Listener;

/// <summary>
/// What the machine said lately, as heard straight from it (DesktopAudio), to tell a microphone clip that only repeats
/// it: the far end of a call, or a video, coming back through the speakers and the room. Two measures, the better one
/// counts:
/// - word pairs, as Responder.IsEcho matches Claude's own voice, so someone in the room who reuses a few of the words
///   still counts as a person;
/// - the words in order against one stretch of what the machine said (LineUp), for a copy the mic's ASR misheard here and
///   there: every wrong word breaks two pairs, so "a desktop audio disk of a listener" for "a desktop audio test of the
///   listener" kept only half its pairs. It counts only with four words or more matched, so a short reply that reuses a
///   three-word phrase ("why can't you use tools?") is still a person.
/// Thread-safe.
/// </summary>
public sealed class EchoBook(double keepSeconds)
{
    readonly Queue<(string[] Words, HashSet<string> Pairs, DateTime At)> _said = new();

    /// <summary>When the machine's own text last came in.</summary>
    public DateTime LastAt { get; private set; } = DateTime.MinValue;

    public void Add(string text)
    {
        var words = Responder.Words(text);
        lock (_said)
        {
            _said.Enqueue((words, Responder.Pairs(words).ToHashSet(), DateTime.Now));
            LastAt = DateTime.Now;
        }
    }

    /// <summary>How much of the heard text is what the machine said in the last keepSeconds, or in
    /// <paramref name="unsaid"/> (what it is saying that has not come in yet: Transcriber.PeekAsync), from 0 to 1: the
    /// share of its word pairs, or how well it lines up in order with one stretch of it (LineUp), whichever is more. Null
    /// when the heard text is too short to tell (under three pairs) or the machine said nothing lately.</summary>
    public double? Share(string heard, string? unsaid = null)
    {
        var words = Responder.Words(heard);
        var pairs = Responder.Pairs(words).ToArray();
        if (pairs.Length < 3) return null;
        var saying = string.IsNullOrWhiteSpace(unsaid) ? [] : Responder.Words(unsaid);
        var sayingPairs = Responder.Pairs(saying).ToHashSet();
        double pairShare;
        string[] machine;
        lock (_said)
        {
            while (_said.Count > 0 && (DateTime.Now - _said.Peek().At).TotalSeconds > keepSeconds) _said.Dequeue();
            if (_said.Count == 0 && saying.Length == 0) return null;
            pairShare = pairs.Count(p => sayingPairs.Contains(p) || _said.Any(s => s.Pairs.Contains(p))) / (double)pairs.Length;
            // In the order the machine said it: what came in, then what it is still saying.
            machine = [.. _said.SelectMany(s => s.Words), .. saying];
        }
        var (lined, matched) = LineUp(words, machine);
        return matched >= 4 ? Math.Max(pairShare, lined) : pairShare;
    }

    /// <summary>The heard words against the stretch of the machine's words they fit best, in order: 1 less the edits per
    /// heard word (a word misheard, one the machine never said, or one of its words the mic missed in between costs one
    /// each), and how many words matched. The stretch may start and end anywhere, free.</summary>
    internal static (double Share, int Matched) LineUp(string[] heard, string[] machine)
    {
        if (heard.Length == 0 || machine.Length == 0) return (0, 0);
        // One row per heard word: the cheapest way (edits, then most matches) to end at each machine word.
        var cost = new int[machine.Length + 1];
        var hits = new int[machine.Length + 1];
        var nextCost = new int[machine.Length + 1];
        var nextHits = new int[machine.Length + 1];
        for (var i = 1; i <= heard.Length; i++)
        {
            nextCost[0] = i;
            nextHits[0] = 0;
            for (var j = 1; j <= machine.Length; j++)
            {
                var same = heard[i - 1] == machine[j - 1];
                var best = (Cost: cost[j - 1] + (same ? 0 : 1), Hits: hits[j - 1] + (same ? 1 : 0));
                best = Better(best, (cost[j] + 1, hits[j]));                 // a heard word the machine never said
                best = Better(best, (nextCost[j - 1] + 1, nextHits[j - 1])); // a machine word the mic missed
                (nextCost[j], nextHits[j]) = best;
            }
            (cost, nextCost) = (nextCost, cost);
            (hits, nextHits) = (nextHits, hits);
        }
        var end = (Cost: cost[0], Hits: hits[0]);
        for (var j = 1; j <= machine.Length; j++) end = Better(end, (cost[j], hits[j]));
        return (Math.Max(0, 1 - end.Cost / (double)heard.Length), end.Hits);
    }

    static (int Cost, int Hits) Better((int Cost, int Hits) a, (int Cost, int Hits) b) =>
        b.Cost < a.Cost || b.Cost == a.Cost && b.Hits > a.Hits ? b : a;
}
