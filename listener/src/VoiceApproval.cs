using System.Text.RegularExpressions;

namespace Listener;

/// <summary>
/// The rules for settling a session's permission prompt by voice, and for naming a session aloud: deciding only. Nothing
/// here reads a clock, the database or the microphone, so the daemon and a test run the same rules on the same inputs.
/// A prompt is settled by voice only with ALL of:
///   1. {{USER_NAME}}'s own voice, named by the home-trained candidate at Config.ApprovalVoiceBar by its own call: not by
///      stick (inheriting the last name), not leaned towards, not Claude's own words (<see cref="VoiceOk"/>);
///   2. a command, not a sentence: a short utterance that STARTS with approve, allow, deny or reject, with no negation or
///      condition in it ("I'll approve it later" and "don't allow that" are not answers; <see cref="Parse"/>);
///   3. one waiting prompt it is about: the words after the verb name its session (<see cref="Pick"/>). A bare word never
///      approves ({{USER_NAME}}'s rule); a bare "deny" settles the only prompt waiting, if it was said aloud moments ago.
/// The press itself is DesktopDriver's: "Allow once" or "Deny" on the card, nothing else. Silence never approves.
/// </summary>
public static class VoiceApproval
{
    /// <summary>The verb of a spoken answer.</summary>
    public enum Verb { None, Approve, Deny }

    /// <summary>A parsed utterance: the verb, and the words naming what it is about (empty for a bare "approve").</summary>
    public readonly record struct Said(Verb Verb, IReadOnlyList<string> Topic);

    static readonly HashSet<string> ApproveWords = new() { "approve", "approved", "allow", "allowed" };
    static readonly HashSet<string> DenyWords = new() { "deny", "denied", "reject", "rejected", "refuse", "refused" };
    // Any of these makes it not a command: a negation, a condition or a deferral.
    static readonly HashSet<string> Hedges = new()
        { "dont", "not", "never", "no", "cant", "wont", "shouldnt", "wouldnt", "later", "maybe", "if", "unless", "when", "after", "before", "until" };
    // Said before the verb without changing it: "Claude, approve", "okay, deny that".
    static readonly HashSet<string> Lead = new() { "claude", "ok", "okay", "yes", "yeah", "please", "hey", "so", "right", "alright" };
    // Words that name nothing: the grammar of "approve the request on the WebShop one".
    static readonly HashSet<string> Filler = new()
    {
        "the", "it", "its", "s", "that", "this", "those", "these", "please", "one", "session", "sessions", "request", "requests",
        "permission", "permissions", "prompt", "call", "command", "for", "on", "in", "of", "to", "with", "and", "a", "an", "at",
        "from", "about", "my", "thanks", "thank", "you", "claude", "go", "ahead", "once", "just", "too", "also", "there", "then",
        "work", "task",
    };

    /// <summary>A spoken approval or denial: "approve", "allow it", "deny the WebShop one", "Claude, approve the EmailTodo
    /// request". The first word after any lead-in must be the verb, and the utterance must be short (at most eight words)
    /// with no hedge in it. The words left over, less filler, are the topic. Verb.None when it is not such a command.</summary>
    public static Said Parse(string text)
    {
        var words = Regex.Matches(text.ToLowerInvariant().Replace("'", "").Replace("’", ""), @"[a-z0-9]+").Select(m => m.Value).ToList();
        if (words.Count is 0 or > 8 || words.Any(Hedges.Contains)) return new(Verb.None, []);
        var i = 0;
        while (i < words.Count && Lead.Contains(words[i])) i++;
        if (i == words.Count) return new(Verb.None, []);
        var verb = ApproveWords.Contains(words[i]) ? Verb.Approve : DenyWords.Contains(words[i]) ? Verb.Deny : Verb.None;
        if (verb == Verb.None) return new(Verb.None, []);
        var rest = words.Skip(i + 1).ToList();
        // Both verbs in one breath ("approve, no, deny") is not an answer.
        if (rest.Any(w => ApproveWords.Contains(w) || DenyWords.Contains(w))) return new(Verb.None, []);
        return new(verb, Topic(rest));
    }

    /// <summary>The words of a spoken name that can name something: lower case, filler left out ("the WebShop session"
    /// -> ["webshop"]).</summary>
    public static IReadOnlyList<string> Words(string text) =>
        Topic(Regex.Matches(text.ToLowerInvariant().Replace("'", ""), @"[a-z0-9]+").Select(m => m.Value));

    static List<string> Topic(IEnumerable<string> words) => words.Where(w => !Filler.Contains(w) && !Lead.Contains(w)).ToList();

    /// <summary>Lower case letters and digits only: how names are compared ("Web Shop", "webshop").</summary>
    public static string Squash(string s) => new string(s.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();

    static string Stem(string w) =>
        w.Length > 5 && w.EndsWith("ing") ? w[..^3] : w.Length > 4 && w.EndsWith("ed") ? w[..^2] : w.Length > 3 && w.EndsWith("s") ? w[..^1] : w;

    static HashSet<string> Tokens(string text) =>
        Regex.Matches(text.ToLowerInvariant(), @"[a-z0-9]+").Select(m => Stem(m.Value)).Where(w => w.Length >= 3).ToHashSet();

    static bool Same(string said, HashSet<string> context) =>
        context.Contains(said) || (said.Length >= 5 && context.Any(c => c.Length >= 4 && Math.Abs(c.Length - said.Length) <= 1 && Distance(c, said) <= 1));

    /// <summary>The one row the topic is about, from what is known of each (its title, folder, what it waits on): a topic
    /// word counts when the context has it (or a word one slip away, or two spoken words that join into one, "web shop" for
    /// "webshop"). At least one topic word must match and at least half of them, and the best row must beat every other:
    /// two rows equally about it, or none, is null.</summary>
    public static T? Pick<T>(IReadOnlyList<T> rows, Func<T, string> contextOf, IReadOnlyList<string> topic) where T : class
    {
        if (topic.Count == 0 || rows.Count == 0) return null;
        var words = topic.Select(Stem).Where(w => w.Length >= 2).ToList();
        if (words.Count == 0) return null;
        var scored = new List<(T Row, int Score)>();
        foreach (var row in rows)
        {
            var context = Tokens(contextOf(row));
            var hit = new bool[words.Count];
            for (var i = 0; i < words.Count; i++) hit[i] = words[i].Length >= 3 && Same(words[i], context);
            for (var i = 0; i + 1 < words.Count; i++)
                if (Same(words[i] + words[i + 1], context)) hit[i] = hit[i + 1] = true;
            var matched = hit.Count(h => h);
            if (matched >= 1 && matched * 2 >= words.Count) scored.Add((row, matched));
        }
        if (scored.Count == 0) return null;
        scored.Sort((a, b) => b.Score.CompareTo(a.Score));
        if (scored.Count > 1 && scored[1].Score >= scored[0].Score) return null;
        return scored[0].Row;
    }

    /// <summary>May this voice settle a permission? Only {{USER_NAME}}'s own, named by the candidate itself at the bar.</summary>
    public static bool VoiceOk(string? speaker, float score, bool named, bool echo, float bar) =>
        speaker == "{{USER_NAME_LOWER}}" && named && !echo && score >= bar;

    static int Distance(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (var i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (var j = 0; j <= b.Length; j++) d[0, j] = j;
        for (var i = 1; i <= a.Length; i++)
            for (var j = 1; j <= b.Length; j++)
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
        return d[a.Length, b.Length];
    }
}
