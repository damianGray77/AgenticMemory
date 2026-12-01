using System.Text.RegularExpressions;

namespace Listener;

/// <summary>
/// How a spoken name finds the folder or session it means ("the WebShop one", "agentic memory"): deciding only. Nothing
/// here reads a clock, the database or the microphone, so the daemon and a test run the same rules on the same inputs.
/// </summary>
public static class SpokenNames
{
    // Words that name nothing: the grammar of "tell the WebShop session", "a session in my agentic memory work".
    static readonly HashSet<string> Filler = new()
    {
        "the", "it", "its", "s", "that", "this", "those", "these", "please", "one", "session", "sessions", "for", "on", "in",
        "of", "to", "with", "and", "a", "an", "at", "from", "about", "my", "thanks", "thank", "you", "claude", "just", "too",
        "also", "there", "then", "work", "task",
    };

    /// <summary>The words of a spoken name that can name something: lower case, filler left out ("the WebShop session"
    /// -> ["webshop"]).</summary>
    public static IReadOnlyList<string> Words(string text) =>
        Regex.Matches(text.ToLowerInvariant().Replace("'", ""), @"[a-z0-9]+").Select(m => m.Value).Where(w => !Filler.Contains(w)).ToList();

    /// <summary>Lower case letters and digits only: how names are compared ("Web Shop", "webshop").</summary>
    public static string Squash(string s) => new string(s.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();

    static string Stem(string w) =>
        w.Length > 5 && w.EndsWith("ing") ? w[..^3] : w.Length > 4 && w.EndsWith("ed") ? w[..^2] : w.Length > 3 && w.EndsWith("s") ? w[..^1] : w;

    static HashSet<string> Tokens(string text) =>
        Regex.Matches(text.ToLowerInvariant(), @"[a-z0-9]+").Select(m => Stem(m.Value)).Where(w => w.Length >= 3).ToHashSet();

    static bool Same(string said, HashSet<string> context) =>
        context.Contains(said) || (said.Length >= 5 && context.Any(c => c.Length >= 4 && Math.Abs(c.Length - said.Length) <= 1 && Distance(c, said) <= 1));

    /// <summary>The one row the topic is about, from what is known of each (a session's title and folder, a folder's path):
    /// a topic word counts when the context has it (or a word one slip away, or two spoken words that join into one, "web
    /// shop" for "webshop"). At least one topic word must match and at least half of them, and the best row must beat every other:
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
