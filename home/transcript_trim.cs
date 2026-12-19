using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

// Removes content that carries no information from a Claude Code transcript (.jsonl), keeping every
// other byte as it was. Lines nothing applies to are copied byte for byte; a line that is edited keeps
// all its other bytes too, because each edit replaces one value's span rather than re-serializing the
// line. A line that is not valid UTF-8 or not a JSON object is kept verbatim.
// Loaded by archive_transcripts.ps1 (Add-Type -Path), which trims each transcript as it archives
// it and, with -Retrim, re-trims transcripts archived under older rules.
// C# 5: compiled by Windows PowerShell 5.1's Add-Type (the in-box .NET Framework csc).
public static class TranscriptTrim
{
    // Bump when the rules change; transcripts.trim_version records which rules a stored copy has had.
    // 1: api-request lines, toolUseResult copies, thinking signatures, harness-context attachments.
    // 2: also image and video data (base64 screenshots and photos), replaced by a stub (see MediaStub).
    public const int Version = 2;

    // Claude Code's request-reconstruction logs: copies of what the conversation lines already hold.
    static readonly HashSet<string> DropLineTypes = new HashSet<string>(StringComparer.Ordinal)
        { "api-request", "api-request-blob", "api-request-shape" };

    // Attachments that are copies of harness context (the system prompt, tool/skill/agent/MCP listings).
    // The line and its uuid stay, so parentUuid chains still resolve; only the payload becomes a stub.
    static readonly HashSet<string> StubAttachmentTypes = new HashSet<string>(StringComparer.Ordinal)
        { "prompt_snapshot", "skill_listing", "deferred_tools_delta", "deferred_tools_record",
          "agent_listing_delta", "mcp_instructions_delta" };

    // A line containing none of these cannot need an edit, so it is copied without being parsed.
    static readonly byte[][] Triggers = new byte[][] {
        Encoding.ASCII.GetBytes("\"signature\""), Encoding.ASCII.GetBytes("\"toolUseResult\""),
        Encoding.ASCII.GetBytes("\"api-request"), Encoding.ASCII.GetBytes("\"attachment\""),
        Encoding.ASCII.GetBytes("\"redacted_thinking\""), Encoding.ASCII.GetBytes("\"base64\"") };

    static readonly UTF8Encoding Utf8Strict = new UTF8Encoding(false, true);

    public sealed class Result
    {
        public byte[] Bytes;
        public int LinesIn, LinesOut, LinesDropped, LinesEdited, LinesUnreadable;
        public int Signatures, ToolUseResults, Attachments, Images;
        // One entry per kept line, in order: where it started in the input, and where it starts, how
        // long it is (without its line ending) and which line it is (1-based) in the output. Line
        // numbers count blank lines, as archive_transcripts.ps1's Parse-Bytes does.
        public long[] OldOffsets, NewOffsets;
        public int[] NewLengths, NewLineNumbers;
    }

    struct Pair { public int KeyStart, KeyEnd, ValStart, ValEnd; }
    struct Edit { public int Start, End; public string Text; }

    public static Result Trim(byte[] input)
    {
        Result r = new Result();
        MemoryStream outp = new MemoryStream(input.Length);
        List<long> oldOff = new List<long>(), newOff = new List<long>();
        List<int> newLen = new List<int>(), newLine = new List<int>();
        int pos = 0, outLines = 0;
        while (pos < input.Length)
        {
            int idx = Array.IndexOf(input, (byte)0x0A, pos);
            int ce = idx < 0 ? input.Length : idx;
            bool hasCr = ce > pos && input[ce - 1] == 0x0D;
            int contentEnd = hasCr ? ce - 1 : ce;
            int len = contentEnd - pos;
            r.LinesIn++;

            bool drop = false;
            byte[] replacement = null;
            if (len > 0 && HasTrigger(input, pos, len))
            {
                string line = null;
                try { line = Utf8Strict.GetString(input, pos, len); }
                catch (ArgumentException) { r.LinesUnreadable++; }
                if (line != null)
                {
                    string edited = TrimLine(line, r, out drop);
                    if (edited != null) { replacement = Encoding.UTF8.GetBytes(edited); r.LinesEdited++; }
                }
            }

            if (drop) { r.LinesDropped++; }
            else
            {
                oldOff.Add(pos);
                newOff.Add(outp.Position);
                if (replacement != null) { outp.Write(replacement, 0, replacement.Length); newLen.Add(replacement.Length); }
                else { outp.Write(input, pos, len); newLen.Add(len); }
                if (hasCr) outp.WriteByte(0x0D);
                if (idx >= 0) outp.WriteByte(0x0A);
                outLines++;
                newLine.Add(outLines);
            }
            if (idx < 0) break;
            pos = idx + 1;
        }
        r.LinesOut = outLines;
        r.Bytes = outp.ToArray();
        r.OldOffsets = oldOff.ToArray(); r.NewOffsets = newOff.ToArray();
        r.NewLengths = newLen.ToArray(); r.NewLineNumbers = newLine.ToArray();
        return r;
    }

    // INSERT statements (at most rowsPerInsert rows each) filling table (old_offset, new_offset,
    // new_length, new_line) with one row per kept line: archive_transcripts.ps1 -Retrim moves each
    // indexed message to its line's new place by joining on old_offset.
    public static string OffsetMapSql(Result r, string table, int rowsPerInsert)
    {
        CultureInfo inv = CultureInfo.InvariantCulture;
        StringBuilder sb = new StringBuilder(r.OldOffsets.Length * 32 + 64);
        for (int k = 0; k < r.OldOffsets.Length; k++)
        {
            if (k % rowsPerInsert == 0)
            {
                if (k > 0) sb.Append(";\n");
                sb.Append("INSERT INTO ").Append(table).Append(" VALUES\n");
            }
            else sb.Append(",\n");
            sb.Append('(').Append(r.OldOffsets[k].ToString(inv)).Append(',').Append(r.NewOffsets[k].ToString(inv))
              .Append(',').Append(r.NewLengths[k].ToString(inv)).Append(',').Append(r.NewLineNumbers[k].ToString(inv)).Append(')');
        }
        if (r.OldOffsets.Length > 0) sb.Append(";\n");
        return sb.ToString();
    }

    static bool HasTrigger(byte[] b, int start, int len)
    {
        int end = start + len;
        foreach (byte[] t in Triggers)
        {
            byte first = t[0];
            for (int i = start; i <= end - t.Length; i++)
            {
                if (b[i] != first) continue;
                int k = 1;
                while (k < t.Length && b[i + k] == t[k]) k++;
                if (k == t.Length) return true;
            }
        }
        return false;
    }

    // Returns the edited line, or null when nothing applies; drop = the whole line goes.
    static string TrimLine(string s, Result r, out bool drop)
    {
        drop = false;
        int a = SkipWs(s, 0);
        if (a >= s.Length || s[a] != '{') return null;
        int b = EndOfValue(s, a);
        if (b < 0) return null;
        List<Pair> pairs = ParseObject(s, a, b);
        if (pairs == null) return null;

        string type = StringValue(s, pairs, "\"type\"");
        if (type != null && DropLineTypes.Contains(type)) { drop = true; return null; }

        List<Edit> edits = new List<Edit>();
        for (int n = 0; n < pairs.Count; n++)
        {
            Pair p = pairs[n];
            if (KeyIs(s, p, "\"toolUseResult\""))
            {
                edits.Add(DropPair(pairs, n));
                r.ToolUseResults++;
                continue;
            }
            if (type == "attachment" && KeyIs(s, p, "\"attachment\"") && s[p.ValStart] == '{')
            {
                List<Pair> inner = ParseObject(s, p.ValStart, p.ValEnd);
                string atype = inner == null ? null : StringValue(s, inner, "\"type\"");
                if (atype != null && StubAttachmentTypes.Contains(atype))
                {
                    edits.Add(new Edit { Start = p.ValStart, End = p.ValEnd,
                                         Text = "{\"type\":\"" + atype + "\",\"trimmed\":true}" });
                    r.Attachments++;
                    continue;
                }
            }
            Walk(s, p.ValStart, p.ValEnd, edits, r);
        }
        if (edits.Count == 0) return null;
        return Apply(s, edits);
    }

    // Blanks thinking signatures (and redacted thinking) wherever they sit: encrypted, unreadable,
    // only ever useful for resuming an API call. Stubs image and video data wherever it sits.
    static void Walk(string s, int a, int b, List<Edit> edits, Result r)
    {
        char c = s[a];
        if (c == '{')
        {
            List<Pair> pairs = ParseObject(s, a, b);
            if (pairs == null) return;
            string type = StringValue(s, pairs, "\"type\"");
            foreach (Pair p in pairs)
            {
                bool blank = (type == "thinking" && KeyIs(s, p, "\"signature\""))
                          || (type == "redacted_thinking" && KeyIs(s, p, "\"data\""));
                if (blank && s[p.ValStart] == '"' && p.ValEnd - p.ValStart > 2)
                {
                    edits.Add(new Edit { Start = p.ValStart, End = p.ValEnd, Text = "\"\"" });
                    r.Signatures++;
                    continue;
                }
                if (KeyIs(s, p, "\"source\"") && s[p.ValStart] == '{')
                {
                    string stub = MediaStub(s, p.ValStart, p.ValEnd);
                    if (stub != null)
                    {
                        edits.Add(new Edit { Start = p.ValStart, End = p.ValEnd, Text = stub });
                        r.Images++;
                        continue;
                    }
                }
                Walk(s, p.ValStart, p.ValEnd, edits, r);
            }
        }
        else if (c == '[')
        {
            int i = SkipWs(s, a + 1);
            if (i < b && s[i] == ']') return;
            while (i < b)
            {
                int ve = EndOfValue(s, i);
                if (ve < 0 || ve > b) return;
                Walk(s, i, ve, edits, r);
                int k = SkipWs(s, ve);
                if (k < b && s[k] == ',') { i = SkipWs(s, k + 1); continue; }
                return;
            }
        }
    }

    // Image and video data (screenshots read by tools, photos pasted in): base64 that search cannot read
    // and recall never needs, and most of a visual session's size. Given the span of a content block's
    // "source" object, returns its stub, or null when it is not base64 image/video data or is already
    // empty (so trimming twice changes nothing). The stub keeps the object's shape and media type, with
    // the data emptied and its decoded size noted. Other base64 sources (PDF documents) are kept.
    static string MediaStub(string s, int a, int b)
    {
        List<Pair> inner = ParseObject(s, a, b);
        if (inner == null || StringValue(s, inner, "\"type\"") != "base64") return null;
        string media = StringValue(s, inner, "\"media_type\"");
        if (media == null || !(media.StartsWith("image/", StringComparison.Ordinal)
                            || media.StartsWith("video/", StringComparison.Ordinal))) return null;
        foreach (Pair q in inner)
        {
            if (!KeyIs(s, q, "\"data\"")) continue;
            if (s[q.ValStart] != '"' || q.ValEnd - q.ValStart <= 2) return null;
            long n = 0, pad = 0;
            for (int i = q.ValStart + 1; i < q.ValEnd - 1; i++)
            {
                char ch = s[i];
                if (ch == '=') { n++; pad++; }
                else if (ch != '\\') n++;   // "\/" is one base64 character
            }
            long bytes = n / 4 * 3 - pad;
            return "{\"type\":\"base64\",\"media_type\":\"" + media + "\",\"data\":\"\",\"trimmed\":true,\"bytes\":"
                 + bytes.ToString(CultureInfo.InvariantCulture) + "}";
        }
        return null;
    }

    // Removes pair n with exactly one of its separating commas.
    static Edit DropPair(List<Pair> pairs, int n)
    {
        Pair p = pairs[n];
        if (n < pairs.Count - 1) return new Edit { Start = p.KeyStart, End = pairs[n + 1].KeyStart, Text = "" };
        if (n > 0) return new Edit { Start = pairs[n - 1].ValEnd, End = p.ValEnd, Text = "" };
        return new Edit { Start = p.KeyStart, End = p.ValEnd, Text = "" };
    }

    static string Apply(string s, List<Edit> edits)
    {
        edits.Sort(delegate (Edit x, Edit y) { return x.Start.CompareTo(y.Start); });
        StringBuilder sb = new StringBuilder(s.Length);
        int at = 0;
        foreach (Edit e in edits)
        {
            if (e.Start < at) throw new InvalidOperationException("overlapping edits");
            sb.Append(s, at, e.Start - at);
            sb.Append(e.Text);
            at = e.End;
        }
        sb.Append(s, at, s.Length - at);
        return sb.ToString();
    }

    // ---- a minimal span scanner: finds where values start and end, never builds them ----

    static int SkipWs(string s, int i)
    {
        while (i < s.Length && (s[i] == ' ' || s[i] == '\t' || s[i] == '\r' || s[i] == '\n')) i++;
        return i;
    }

    static int EndOfString(string s, int i)
    {
        for (i++; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '\\') { i++; continue; }
            if (c == '"') return i + 1;
        }
        return -1;
    }

    static int EndOfValue(string s, int i)
    {
        if (i >= s.Length) return -1;
        char c = s[i];
        if (c == '"') return EndOfString(s, i);
        if (c == '{' || c == '[')
        {
            int depth = 0;
            while (i < s.Length)
            {
                c = s[i];
                if (c == '"') { i = EndOfString(s, i); if (i < 0) return -1; continue; }
                if (c == '{' || c == '[') depth++;
                else if (c == '}' || c == ']') { depth--; if (depth == 0) return i + 1; }
                i++;
            }
            return -1;
        }
        int start = i;
        while (i < s.Length && s[i] != ',' && s[i] != '}' && s[i] != ']' && !char.IsWhiteSpace(s[i])) i++;
        return i > start ? i : -1;
    }

    // The pairs of the object spanning [a, b), or null if it is not well formed.
    static List<Pair> ParseObject(string s, int a, int b)
    {
        List<Pair> pairs = new List<Pair>();
        int i = SkipWs(s, a + 1);
        if (i < b && s[i] == '}') return pairs;
        while (true)
        {
            if (i >= b || s[i] != '"') return null;
            int ke = EndOfString(s, i);
            if (ke < 0) return null;
            int j = SkipWs(s, ke);
            if (j >= b || s[j] != ':') return null;
            int vs = SkipWs(s, j + 1);
            int ve = EndOfValue(s, vs);
            if (ve < 0 || ve > b) return null;
            pairs.Add(new Pair { KeyStart = i, KeyEnd = ke, ValStart = vs, ValEnd = ve });
            int k = SkipWs(s, ve);
            if (k < b && s[k] == ',') { i = SkipWs(s, k + 1); continue; }
            if (k < b && s[k] == '}') return pairs;
            return null;
        }
    }

    static bool KeyIs(string s, Pair p, string quotedKey)
    {
        return p.KeyEnd - p.KeyStart == quotedKey.Length
            && string.CompareOrdinal(s, p.KeyStart, quotedKey, 0, quotedKey.Length) == 0;
    }

    // The value of key as a plain string (one with no escapes), else null.
    static string StringValue(string s, List<Pair> pairs, string quotedKey)
    {
        foreach (Pair p in pairs)
        {
            if (!KeyIs(s, p, quotedKey)) continue;
            if (s[p.ValStart] != '"') return null;
            string v = s.Substring(p.ValStart + 1, p.ValEnd - p.ValStart - 2);
            return v.IndexOf('\\') >= 0 ? null : v;
        }
        return null;
    }
}
