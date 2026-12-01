using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Listener;

/// <summary>
/// The Claude Code hooks behind spoken session reports: `Listener.exe session-hook stop|choice|permission`, wired into
/// settings.json by install.ps1. Each run reads the hook's JSON on stdin and writes one session_reports row for the
/// daemon to say aloud, and when the session can take an answer, waits for the one {{USER_NAME}} gives by voice:
/// - stop (Stop, async with asyncRewake): the turn ended. An answer goes back by exiting 2 with it on stderr, which
///   wakes the session with it as a system reminder, even while it sits idle.
/// - choice (PreToolUse on AskUserQuestion, synchronous): an answer goes back as the tool's answers; with none, the
///   question shows in the app as usual. While it waits, the question is not on screen, so it waits only as long as
///   the daemon can ask it now.
/// - permission (Notification permission_prompt): reported only; nothing waits. A hook cannot approve while a session is in
///   auto mode, so a spoken "approve" or "deny" is settled by the daemon with the card's own button in the desktop app
///   (DesktopDriver, under the rules in VoiceApproval).
/// A stop's answer for a session in the desktop app is typed in there by the daemon, as {{USER_NAME}}'s own turn; the hook
/// sees the session move on and lets go. It hands an answer back itself only when typing it failed, or for a terminal.
/// Only attended sessions (CLAUDE_CODE_SESSION_ATTENDED=1: the desktop app, an interactive terminal) wait for an
/// answer. An unattended run (claude -p) cannot take one: it ends without reading a wake. It is reported only when it
/// asks to be (CLAUDE_LISTENER_ANNOUNCE=1, as the todo hand-off does), so the listener's own sessions, the scheduled
/// passes and any harness swarm stay silent. A turn shorter than SessionReportMinTurnSeconds is not reported: someone
/// trading quick messages with a session is reading its replies already.
/// </summary>
static class SessionHook
{
    /// <summary>The daemon holds this while it runs. With no daemon nobody will speak a report, so no hook waits.</summary>
    public const string DaemonMutex = @"Local\ClaudeListenerDaemon";
    /// <summary>A choice keeps its question off the screen while it waits, so it is asked within this long or not at all.</summary>
    public const double ChoiceStartSeconds = 20;
    const long TailBytes = 2 << 20;   // how much of a transcript's end is read to find the turn's start and its wrap-up

    public static int Run(string kind, Config config)
    {
        Console.InputEncoding = new UTF8Encoding(false);
        Console.OutputEncoding = new UTF8Encoding(false);
        var attended = Environment.GetEnvironmentVariable("CLAUDE_CODE_SESSION_ATTENDED") == "1";
        if (!config.SessionReportsEnabled || kind is not ("stop" or "choice" or "permission")) return 0;
        if (!attended && (kind != "stop" || Environment.GetEnvironmentVariable("CLAUDE_LISTENER_ANNOUNCE") != "1")) return 0;

        // Claude Code sends no byte-order mark, but Windows PowerShell's pipes do, and the parser refuses one.
        var hook = JsonNode.Parse(Console.In.ReadToEnd().TrimStart('\uFEFF'))!;
        var sessionId = (string?)hook["session_id"] ?? "";
        var transcript = (string?)hook["transcript_path"] ?? "";
        var turn = ReadTurn(transcript, kind == "permission");
        if (turn.StartedUtc is { } started && (DateTime.UtcNow - started).TotalSeconds < config.SessionReportMinTurnSeconds) return 0;

        var questions = hook["tool_input"]?["questions"]?.AsArray();
        if (kind == "choice" && questions is not { Count: > 0 }) return 0;
        var message = kind switch
        {
            "stop" => (string?)hook["last_assistant_message"],
            "choice" => questions == null ? null : string.Join("\n", questions.Select(q =>
                $"{(string?)q?["question"]} Options: " + string.Join("; ", (q?["options"]?.AsArray() ?? []).Select(o =>
                    $"{(string?)o?["label"]} ({(string?)o?["description"]})")) +
                ((bool?)q?["multiSelect"] == true ? " (more than one may be picked)" : ""))),
            // The notification only names the tool ("Claude needs your permission to use Bash"); the call shows what for.
            _ => (string?)hook["message"] + (turn.Tool is { } call ? $"\nIts latest tool call, most likely the one waiting: {call}" : ""),
        };
        var daemonUp = Mutex.TryOpenExisting(DaemonMutex, out var daemon);
        daemon?.Dispose();
        var waits = attended && kind != "permission" && daemonUp;
        using var db = new SqliteConnection($"Data Source={config.Database}");
        db.Open();
        using (var pragma = db.CreateCommand()) { pragma.CommandText = "PRAGMA busy_timeout = 5000;"; pragma.ExecuteNonQuery(); }
        long id;
        try
        {
            using var tx = db.BeginTransaction();
            using var cmd = db.CreateCommand();
            // A newer report from the same session replaces an older one nobody has answered.
            cmd.CommandText =
                "UPDATE session_reports SET status = 'withdrawn' WHERE session_id = @sid AND status IN ('new', 'saying', 'asked');" +
                "INSERT INTO session_reports (session_id, kind, cwd, transcript_path, transcript_at, message, recap, ask, options, " +
                "waiting_pid, created_at) VALUES (@sid, @kind, @cwd, @path, @at, @msg, @recap, @ask, @opts, @pid, @now);" +
                "SELECT last_insert_rowid();";
            cmd.Parameters.AddWithValue("@sid", sessionId);
            cmd.Parameters.AddWithValue("@kind", kind);
            cmd.Parameters.AddWithValue("@cwd", (object?)(string?)hook["cwd"] ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@path", transcript);
            cmd.Parameters.AddWithValue("@at", turn.Length);
            cmd.Parameters.AddWithValue("@msg", (object?)message ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@recap", (object?)turn.Recap ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@ask", (object?)turn.Ask ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@opts", kind == "choice"
                ? string.Join("; ", questions!.SelectMany(q => q?["options"]?.AsArray() ?? []).Select(o => (string?)o?["label"]))
                : (object?)turn.Buttons ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@pid", waits ? Environment.ProcessId : DBNull.Value);
            cmd.Parameters.AddWithValue("@now", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            id = (long)cmd.ExecuteScalar()!;
            tx.Commit();
        }
        catch (SqliteException) { return 0; }   // no session_reports table yet: install.ps1 adds it
        if (!waits) return 0;

        // Wait for the daemon: an answer, or word that none is coming. The daemon expires what it cannot say in time, so
        // the ceiling here only matters if it dies mid-wait.
        var ceiling = DateTime.Now.AddMinutes(config.SessionReportStaleMinutes).AddSeconds(config.ConversationSeconds + 120);
        // A choice keeps its question off the screen: if the daemon has not taken it up in time, the app shows it.
        var choiceBy = DateTime.Now.AddSeconds(ChoiceStartSeconds + 10);
        void Set(string status, string from)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = $"UPDATE session_reports SET status = '{status}' WHERE id = @id AND status IN ({from})";
            cmd.Parameters.AddWithValue("@id", id);
            cmd.ExecuteNonQuery();
        }
        while (DateTime.Now < ceiling)
        {
            Thread.Sleep(1000);
            string status, spoken = "", answer = "";
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "SELECT status, IFNULL(spoken, ''), IFNULL(answer, '') FROM session_reports WHERE id = @id";
                cmd.Parameters.AddWithValue("@id", id);
                using var r = cmd.ExecuteReader();
                if (!r.Read()) return 0;
                (status, spoken, answer) = (r.GetString(0), r.GetString(1), r.GetString(2));
            }
            if (status == "answered")
            {
                Set("delivered", "'answered'");
                if (kind == "choice")
                {
                    // The question's own input back, with an answer per question: the app shows nothing, and the session
                    // reads them as {{USER_NAME}}'s choice. He answered all of them in one breath, so each gets the whole of it.
                    var input = hook["tool_input"]!.DeepClone();
                    var answers = new JsonObject();
                    foreach (var q in questions!)
                        answers[(string?)q?["question"] ?? ""] = $"{answer} (said aloud, through speech-to-text)";
                    input["answers"] = answers;
                    Console.WriteLine(new JsonObject
                    {
                        ["hookSpecificOutput"] = new JsonObject
                        {
                            ["hookEventName"] = "PreToolUse",
                            ["permissionDecision"] = "allow",
                            ["updatedInput"] = input,
                        },
                    }.ToJsonString());
                    return 0;
                }
                Console.Error.WriteLine(
                    $"{{USER_NAME}} answered by voice, through his ambient listener (speech-to-text, so a word may be misheard). " +
                    $"He was asked aloud: \"{spoken}\" He said: \"{answer}\" Take it as his reply to your last message.");
                return 2;
            }
            if (status is not ("new" or "saying" or "asked")) return 0;   // said as news only, let go, or replaced
            if (kind == "choice" && status == "new" && DateTime.Now > choiceBy) { Set("passed", "'new'"); return 0; }
            if (MovedOn(transcript, turn.Length))
            {
                Set("withdrawn", "'new', 'saying', 'asked'");   // answered in the app, or the session went on by itself
                return 0;
            }
            if (!Mutex.TryOpenExisting(DaemonMutex, out var alive)) { Set("passed", "'new', 'saying', 'asked'"); return 0; }
            alive.Dispose();
        }
        Set("passed", "'new', 'saying', 'asked'");
        return 0;
    }

    /// <summary>
    /// What the transcript says about the turn that just ended: when it started (the prompt that began it, which may be
    /// a wake), the desktop app's next-step box if the turn filled one (wrap_up: a recap, the question it asks and the
    /// buttons that answer it), with wantTool its latest tool call (name and input, cut short), and the file's length now,
    /// so later lines can be told apart.
    /// </summary>
    static (DateTime? StartedUtc, string? Recap, string? Ask, string? Buttons, string? Tool, long Length) ReadTurn(string path, bool wantTool = false)
    {
        DateTime? started = null;
        string? recap = null, ask = null, buttons = null, tool = null;
        long length = 0;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            length = fs.Length;
            var from = Math.Max(0, length - TailBytes);
            fs.Position = from;
            var bytes = new byte[length - from];
            fs.ReadExactly(bytes);
            var lines = Encoding.UTF8.GetString(bytes).Split('\n');
            var wrapped = false;
            for (var i = lines.Length - 1; i >= (from > 0 ? 1 : 0); i--)   // a cut first line is not a whole line
            {
                // Only user lines and the wrap-up matter; the rest (API request copies among them) can be large, so they
                // are passed over unparsed. Inside a JSON string every quote is escaped, so these match structure only.
                var assistant = lines[i].Contains("\"type\":\"assistant\"");
                if (!lines[i].Contains("\"type\":\"user\"")
                    && !(assistant && lines[i].Contains("\"mcp__ccd_turn__wrap_up\""))
                    && !(assistant && wantTool && tool == null && lines[i].Contains("\"type\":\"tool_use\""))) continue;
                JsonNode? line;
                try { line = JsonNode.Parse(lines[i]); } catch { continue; }
                var type = (string?)line?["type"];
                if (type == "assistant" && wantTool && tool == null)
                    foreach (var block in line?["message"]?["content"] as JsonArray ?? [])
                        if ((string?)block?["type"] == "tool_use")
                        {
                            var input = block?["input"]?.ToJsonString() ?? "";
                            tool = $"{(string?)block?["name"]} {(input.Length > 600 ? input[..600] + "..." : input)}";
                        }
                if (type == "assistant" && !wrapped)
                    foreach (var block in line?["message"]?["content"] as JsonArray ?? [])
                        if ((string?)block?["type"] == "tool_use" && (string?)block?["name"] == "mcp__ccd_turn__wrap_up")
                        {
                            var input = block?["input"];
                            recap = (string?)input?["recap"];
                            ask = (string?)input?["ask"] is { Length: > 0 } a ? a : null;
                            var actions = (input?["actions"] as JsonArray ?? []).Select(x => (string?)x?["label"] ?? (string?)x?["action"]);
                            buttons = string.Join("; ", actions.Where(x => !string.IsNullOrWhiteSpace(x)));
                            if (buttons.Length == 0) buttons = null;
                            wrapped = true;
                        }
                if (type == "user" && (bool?)line?["isMeta"] != true && IsPrompt(line?["message"]?["content"]))
                {
                    if (DateTime.TryParse((string?)line?["timestamp"], null, System.Globalization.DateTimeStyles.RoundtripKind, out var at))
                        started = at.ToUniversalTime();
                    break;
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return (started, recap, ask, buttons, tool, length);
    }

    // A prompt (typed, or a wake) is text; a tool's result comes back as a user line too, but it is part of the turn.
    static bool IsPrompt(JsonNode? content) =>
        content is JsonValue || (content is JsonArray blocks && blocks.Any(b => (string?)b?["type"] == "text")
                                 && !blocks.Any(b => (string?)b?["type"] == "tool_result"));

    /// <summary>True once the session has moved past the moment a report was made: a user line after it (a new prompt,
    /// a wake, a tool's result once a prompt was answered in the app). The app's own bookkeeping lines don't count.</summary>
    public static bool MovedOn(string path, long at)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length <= at) return false;
            fs.Position = at;
            using var reader = new StreamReader(fs, Encoding.UTF8);
            while (reader.ReadLine() is { } line)
            {
                if (!line.Contains("\"type\":\"user\"")) continue;   // cheap: most lines are not, and need no parse
                try { if ((string?)JsonNode.Parse(line)?["type"] == "user") return true; }
                catch (JsonException) { }   // the line being written right now
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return false;
    }
}
