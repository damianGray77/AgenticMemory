using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Listener;

/// <summary>
/// XTTS's English text front end, ported from TTS/tts/layers/xtts/tokenizer.py: multilingual_cleaners (numbers,
/// money, ordinals, abbreviations and symbols to words) and the BPE tokenizer in vocab.json (a Hugging Face
/// tokenizers file: special tokens, whitespace pre-tokenizer, plain BPE with [UNK]).
/// </summary>
public sealed class XttsTokenizer
{
    readonly Dictionary<string, int> _vocab = new(StringComparer.Ordinal);
    readonly Dictionary<(string, string), int> _merges = new();
    readonly List<(string Content, int Id)> _special = [];
    readonly int _unk;
    static readonly Regex Words = new(@"\w+|[^\w\s]+", RegexOptions.Compiled);

    public XttsTokenizer(string vocabJson)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(vocabJson));
        var model = doc.RootElement.GetProperty("model");
        foreach (var e in model.GetProperty("vocab").EnumerateObject()) _vocab[e.Name] = e.Value.GetInt32();
        var rank = 0;
        foreach (var m in model.GetProperty("merges").EnumerateArray())
        {
            string a, b;
            if (m.ValueKind == JsonValueKind.Array) { a = m[0].GetString()!; b = m[1].GetString()!; }
            else { var s = m.GetString()!; var sp = s.IndexOf(' '); a = s[..sp]; b = s[(sp + 1)..]; }
            _merges[(a, b)] = rank++;   // the list repeats pairs; tokenizers keeps the last rank (a HashMap collect), so must we
        }
        foreach (var t in doc.RootElement.GetProperty("added_tokens").EnumerateArray())
            _special.Add((t.GetProperty("content").GetString()!, t.GetProperty("id").GetInt32()));
        _special.Sort((x, y) => y.Content.Length.CompareTo(x.Content.Length));   // longest match first
        _unk = _vocab.TryGetValue("[UNK]", out var u) ? u : 1;
    }

    /// <summary>English text -> token ids, exactly as VoiceBpeTokenizer.encode(text, "en").</summary>
    public List<int> Encode(string text) => EncodeRaw("[en]" + Clean(text).Replace(" ", "[SPACE]"));

    List<int> EncodeRaw(string text)
    {
        var ids = new List<int>();
        var start = 0;
        for (var i = 0; i < text.Length;)
        {
            var hit = _special.FirstOrDefault(s => string.CompareOrdinal(text, i, s.Content, 0, s.Content.Length) == 0);
            if (hit.Content == null) { i++; continue; }
            if (i > start) EncodePlain(text[start..i], ids);
            ids.Add(hit.Id);
            i += hit.Content.Length;
            start = i;
        }
        if (start < text.Length) EncodePlain(text[start..], ids);
        return ids;
    }

    void EncodePlain(string text, List<int> ids)
    {
        foreach (Match w in Words.Matches(text))
        {
            var symbols = new List<string>();
            var e = StringInfo.GetTextElementEnumerator(w.Value);
            while (e.MoveNext())
            {
                var el = (string)e.Current;
                // tokenizers splits on chars (code points), not grapheme clusters
                for (var c = 0; c < el.Length; c += char.IsSurrogatePair(el, c) ? 2 : 1)
                    symbols.Add(el.Substring(c, char.IsSurrogatePair(el, c) ? 2 : 1));
            }
            while (symbols.Count > 1)
            {
                int best = -1, bestRank = int.MaxValue;
                for (var i = 0; i < symbols.Count - 1; i++)
                    if (_merges.TryGetValue((symbols[i], symbols[i + 1]), out var r) && r < bestRank) { bestRank = r; best = i; }
                if (best < 0) break;
                symbols[best] += symbols[best + 1];
                symbols.RemoveAt(best + 1);
            }
            foreach (var s in symbols) ids.Add(_vocab.TryGetValue(s, out var id) ? id : _unk);
        }
    }

    // ---------------------------------------------------------------- multilingual_cleaners(text, "en")

    static readonly (Regex, string)[] Abbreviations = new (string, string)[]
    {
        ("mrs", "misess"), ("mr", "mister"), ("dr", "doctor"), ("st", "saint"), ("co", "company"), ("jr", "junior"),
        ("maj", "major"), ("gen", "general"), ("drs", "doctors"), ("rev", "reverend"), ("lt", "lieutenant"),
        ("hon", "honorable"), ("sgt", "sergeant"), ("capt", "captain"), ("esq", "esquire"), ("ltd", "limited"),
        ("col", "colonel"), ("ft", "fort"),
    }.Select(a => (new Regex($@"\b{a.Item1}\.", RegexOptions.IgnoreCase), a.Item2)).ToArray();

    static readonly (string, string)[] Symbols =
        [("&", " and "), ("@", " at "), ("%", " percent "), ("#", " hash "), ("$", " dollar "), ("£", " pound "), ("°", " degree ")];

    static readonly Regex CommaNumber = new(@"\b\d{1,3}(,\d{3})*(\.\d+)?\b");
    static readonly Regex Decimal = new(@"([0-9]+[.,][0-9]+)");
    static readonly Regex Ordinal = new(@"([0-9]+)(st|nd|rd|th)");
    static readonly Regex Number = new(@"[0-9]+");
    static readonly (Regex Re, string Unit, string Units, string Sub, string Subs)[] Currencies =
    [
        (new Regex(@"((£[0-9\.\,]*[0-9]+)|([0-9\.\,]*[0-9]+£))"), "pound", "pounds", "penny", "pence"),
        (new Regex(@"((\$[0-9\.\,]*[0-9]+)|([0-9\.\,]*[0-9]+\$))"), "dollar", "dollars", "cent", "cents"),
        (new Regex(@"(([0-9\.\,]*[0-9]+€)|((€[0-9\.\,]*[0-9]+)))"), "euro", "euro", "cent", "cents"),
    ];

    public static string Clean(string text)
    {
        var s = text.Replace("\"", "").ToLowerInvariant();
        s = CommaNumber.Replace(s, m => m.Value.Replace(",", ""));
        foreach (var c in Currencies)
        {
            try { s = c.Re.Replace(s, m => Currency(m.Value, c.Unit, c.Units, c.Sub, c.Subs)); }
            catch (FormatException) { }   // Python suppresses these too
        }
        s = Decimal.Replace(s, m => FloatWords(m.Groups[1].Value.Replace(",", ".")));
        s = Ordinal.Replace(s, m => OrdinalWords(long.Parse(m.Groups[1].Value)));
        s = Number.Replace(s, m => Cardinal(long.Parse(m.Value)));
        foreach (var (re, word) in Abbreviations) s = re.Replace(s, word);
        foreach (var (sym, word) in Symbols) s = s.Replace(sym, word).Replace("  ", " ");
        s = s.Trim();
        return Regex.Replace(s, @"\s+", " ");
    }

    static string Currency(string raw, string unit, string units, string sub, string subs)
    {
        var digits = Regex.Replace(raw.Replace(",", "."), @"[^\d.]", "");
        var amount = double.Parse(digits, CultureInfo.InvariantCulture);
        var whole = (long)Math.Floor(amount);
        var cents = (long)Math.Round((amount - whole) * 100);
        var text = $"{Cardinal(whole)} {(whole == 1 ? unit : units)}";
        if (amount != Math.Floor(amount)) text += $", {Cardinal(cents)} {(cents == 1 ? sub : subs)}";
        return text;
    }

    static string FloatWords(string s)
    {
        // num2words(float(s)): the integer part, "point", then each digit of Python's repr of the fraction.
        var v = double.Parse(s, CultureInfo.InvariantCulture);
        var repr = v.ToString("R", CultureInfo.InvariantCulture);
        if (!repr.Contains('.')) repr += ".0";
        var dot = repr.IndexOf('.');
        var sb = new StringBuilder(Cardinal(long.Parse(repr[..dot]))).Append(" point");
        foreach (var d in repr[(dot + 1)..]) sb.Append(' ').Append(Ones[d - '0']);
        return sb.ToString();
    }

    static readonly string[] Ones = ["zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten",
        "eleven", "twelve", "thirteen", "fourteen", "fifteen", "sixteen", "seventeen", "eighteen", "nineteen"];
    static readonly string[] Tens = ["", "", "twenty", "thirty", "forty", "fifty", "sixty", "seventy", "eighty", "ninety"];
    static readonly string[] Scales = ["", "thousand", "million", "billion", "trillion", "quadrillion", "quintillion"];

    static string Under1000(int n)
    {
        var parts = new List<string>();
        if (n >= 100) parts.Add($"{Ones[n / 100]} hundred");
        var r = n % 100;
        var tail = r == 0 ? "" : r < 20 ? Ones[r] : r % 10 == 0 ? Tens[r / 10] : $"{Tens[r / 10]}-{Ones[r % 10]}";
        if (tail.Length > 0) parts.Add(tail);
        return string.Join(" and ", parts);
    }

    /// <summary>num2words(n, lang="en"): "one thousand, two hundred and thirty-four"; "two thousand and twenty-six".</summary>
    public static string Cardinal(long n)
    {
        if (n == 0) return "zero";
        var groups = new List<int>();
        for (var v = n; v > 0; v /= 1000) groups.Add((int)(v % 1000));
        var sb = new StringBuilder();
        for (var g = groups.Count - 1; g >= 0; g--)
        {
            if (groups[g] == 0) continue;
            var words = Under1000(groups[g]) + (g > 0 ? " " + Scales[g] : "");
            if (sb.Length > 0) sb.Append(g == 0 && groups[0] < 100 ? " and " : ", ");
            sb.Append(words);
        }
        return sb.ToString();
    }

    public static string OrdinalWords(long n)
    {
        var c = Cardinal(n);
        var cut = Math.Max(c.LastIndexOf(' '), c.LastIndexOf('-')) + 1;
        var last = c[cut..];
        last = last switch
        {
            "one" => "first", "two" => "second", "three" => "third", "five" => "fifth", "eight" => "eighth",
            "nine" => "ninth", "twelve" => "twelfth",
            _ when last.EndsWith('y') => last[..^1] + "ieth",
            _ => last + "th",
        };
        return c[..cut] + last;
    }
}
