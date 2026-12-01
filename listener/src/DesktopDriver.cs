using System.Diagnostics;
using System.Text.Json;
using System.Windows.Automation;

namespace Listener;

/// <summary>
/// The listener's hands on {{USER_NAME}}'s Claude Code sessions: the Claude desktop app's own window, driven through Windows
/// UI Automation. Hooks cannot do this job: the CLI ignores a hook's approval while auto mode is on, and a message handed
/// back through a hook's wake reaches the session as an automated event, not as his turn. What is typed here reaches the
/// session as his own message, a new session starts as if he pressed New, and a permission is settled with the card's own
/// buttons.
/// The rules, all enforced here:
/// - A control is found by its exact role and accessible name (the app's element ids change on every render), and the
///   page is checked again right before every press: the session's title in the window's document name, or the New page.
/// - One action at a time: there is one window.
/// - An approval presses "Allow once" and nothing else. "Always allow" switches the session to Accept edits and "Allow
///   and switch to Auto" changes its mode; neither is ever pressed.
/// - A new session starts only when the New page shows "Permissions: Auto". The listener never changes a permission
///   mode: a folder the app would start in another mode is left for {{USER_NAME}} to set.
/// - A link to a folder is never opened (the app answers one with "Trust this workspace?"), and that dialog, should it
///   appear, is cancelled, never accepted.
/// - Nothing is typed over a draft {{USER_NAME}} left in a message box, or into a session waiting on a permission.
/// </summary>
public sealed class DesktopDriver
{
    /// <summary>One session as the app keeps it (%APPDATA%\Claude\claude-code-sessions\...\local_*.json). Id is the app's
    /// own (local_...), CliId the Claude Code session id the hooks see, OriginCwd the folder it was started in (Cwd is its
    /// worktree when it has one), Mode its permission mode ("default" is Manual).</summary>
    public sealed record AppSession(string Id, string CliId, string Cwd, string OriginCwd, string Title, bool Archived, string Mode,
        DateTime Created, DateTime LastActive)
    {
        /// <summary>The folder it belongs to: where it was started, not its worktree.</summary>
        public string Folder => OriginCwd.Length > 0 ? OriginCwd : Cwd;

        /// <summary>How it is named aloud: its title, else its folder's name.</summary>
        public string Spoken => Title.Length > 0 ? Title : FolderName(Folder);
    }

    /// <summary>What an action came to. Say: a sentence for {{USER_NAME}} (why it failed, or what was done).</summary>
    public readonly record struct Outcome(bool Ok, string Say, string? SessionId = null);

    const string TitleSuffix = " - Claude Code";
    const string CardPrefix = "Permission request";
    const string TrustDialog = "Trust this workspace?";
    static readonly string SessionsRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Claude", "claude-code-sessions");

    readonly object _gate = new();   // one action at a time: one window
    readonly Dictionary<string, (DateTime Written, AppSession Session)> _files = new(StringComparer.OrdinalIgnoreCase);
    readonly Action<string>? _log;

    public DesktopDriver(Action<string>? log) => _log = log;

    public static string FolderName(string path) =>
        path.Length == 0 ? "no folder" : Path.GetFileName(path.TrimEnd('\\', '/')) is { Length: > 0 } leaf ? leaf : path;

    // ---- The app's session list ----

    /// <summary>Every session the app knows, most recently active first. The files are re-read only when written since.</summary>
    public IReadOnlyList<AppSession> Sessions()
    {
        lock (_files)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (Directory.Exists(SessionsRoot))
                foreach (var path in Directory.EnumerateFiles(SessionsRoot, "local_*.json", SearchOption.AllDirectories))
                {
                    seen.Add(path);
                    try
                    {
                        var written = File.GetLastWriteTimeUtc(path);
                        if (_files.TryGetValue(path, out var known) && known.Written == written) continue;
                        if (Read(path) is { } session) _files[path] = (written, session);
                    }
                    // Mid-write or locked: not cached, so the next look reads it again.
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
                }
            foreach (var gone in _files.Keys.Where(k => !seen.Contains(k)).ToList()) _files.Remove(gone);
            return _files.Values.Select(v => v.Session).OrderByDescending(s => s.LastActive).ToList();
        }
    }

    /// <summary>The app's session for a Claude Code session id (a hook's session_id), or null when the app doesn't hold
    /// it (a terminal session, a headless run).</summary>
    public AppSession? ByCliId(string cliId) =>
        cliId.Length == 0 ? null : Sessions().FirstOrDefault(s => s.CliId.Equals(cliId, StringComparison.OrdinalIgnoreCase));

    public AppSession? ById(string id) => Sessions().FirstOrDefault(s => s.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    static AppSession? Read(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var doc = JsonDocument.Parse(fs);
        var r = doc.RootElement;
        string S(string name) => r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        DateTime T(string name) => r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var ms)
            ? DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime : DateTime.MinValue;
        var id = S("sessionId");
        if (!id.StartsWith("local_", StringComparison.Ordinal)) return null;
        return new AppSession(id, S("cliSessionId"), S("cwd"), S("originCwd"), S("title").Trim(),
            r.TryGetProperty("isArchived", out var a) && a.ValueKind == JsonValueKind.True, S("permissionMode"),
            T("createdAt"), T("lastActivityAt"));
    }

    // ---- Actions ----

    /// <summary>Type a message into a session and send it, as {{USER_NAME}} would.</summary>
    public Outcome Send(AppSession s, string text) => Act(() =>
    {
        var w = Open(s, out var why);
        if (w == null) return new(false, why!);
        if (Card(w) is { } card)
            return new(false, $"{s.Spoken} is waiting on a permission ({What(card)}), so I didn't type into it. Say approve or deny.");
        var box = WaitFor(() => Named(w, ControlType.Edit, "Prompt"), 5);
        if (box == null) return new(false, $"I couldn't find the message box in {s.Spoken}.");
        if (!Type(box, text, out why)) return new(false, why!.Replace("{0}", s.Spoken));
        var send = WaitFor(() => Named(w, ControlType.Button, "Send"), 3);
        if (send == null)
        {
            _log?.Invoke($"Desktop: no Send button in \"{s.Title}\"; buttons: {ButtonNames(w)}");
            Clear(box);
            return new(false, $"{s.Spoken} isn't taking a message right now.");
        }
        if (PageTitle(w) != s.Title) { Clear(box); return new(false, $"The app moved off {s.Spoken} before I could send."); }
        Press(send);
        if (!Until(() => IsEmpty(box), 5)) return new(false, $"I typed into {s.Spoken} but it didn't send.");
        _log?.Invoke($"Desktop: sent to \"{s.Title}\" ({s.Id}): {text}");
        return new(true, $"Sent to {s.Spoken}.", s.Id);
    });

    /// <summary>Start a new session in a folder with a first message, from the app's New page, in Auto mode only.</summary>
    public Outcome NewSession(string folder, string prompt) => Act(() =>
    {
        var name = FolderName(folder);
        var w = Window();
        if (w == null) return new(false, "The Claude app's window isn't open.");
        var started = DateTime.Now;
        var newButton = Named(w, ControlType.Button, "New");
        if (newButton == null) return new(false, "I couldn't find the app's New button.");
        Press(newButton);
        if (!Until(() => OnNewPage(w), 10)) return new(false, "The app didn't open its new-session page.");
        var box = WaitFor(() => Named(w, ControlType.Edit, "Prompt"), 5);
        if (box == null) return new(false, "I couldn't find the new session's message box.");
        if (!IsEmpty(box)) return new(false, "There's a draft on the app's new-session page, so I left it alone.");

        // The folder: picked from the app's own list by searching for its full path, which leaves just that folder.
        if (!FolderIs(w, folder))
        {
            var button = FolderButton(w);
            if (button == null) return new(false, "I couldn't find the folder picker on the new-session page.");
            Expand(button);
            var search = WaitFor(() => Named(w, ControlType.Edit, "Search folders…"), 3);
            if (search == null) { Collapse(button); return new(false, "The folder picker didn't open."); }
            ((ValuePattern)search.GetCurrentPattern(ValuePattern.Pattern)).SetValue(folder);
            Thread.Sleep(700);
            var matches = OfType(w, ControlType.RadioButton)
                .Where(r => r.Name != "No folder" && (r.Name == name || r.Name.StartsWith(name + " ", StringComparison.Ordinal))).ToList();
            if (matches.Count != 1)
            {
                _log?.Invoke($"Desktop: folder search for {folder} offered {matches.Count}: " +
                             string.Join(" | ", OfType(w, ControlType.RadioButton).Select(r => r.Name)));
                Collapse(button);
                return new(false, matches.Count == 0
                    ? $"{name} isn't among the app's recent folders. Open it once in the app, then ask me again."
                    : $"The app has more than one folder called {name}, so I didn't pick one.");
            }
            Press(matches[0].E);
            if (!Until(() => FolderIs(w, folder), 3))
            {
                if (FolderButton(w) is { } b) Collapse(b);
                return new(false, $"The app didn't take {name} as the folder.");
            }
        }

        // The mode: Auto, as {{USER_NAME}}'s own sessions are. Never changed here.
        var mode = WaitFor(() => ModeName(w), 3);
        if (mode != "Auto")
            return new(false, $"The app would start a new {name} session in {mode ?? "an unknown"} mode, not Auto. " +
                              $"Set {name} to Auto on the new-session page, then ask me again.");

        if (!Type(box, prompt, out var why)) return new(false, why!.Replace("{0}", "the new session"));
        var send = WaitFor(() => Named(w, ControlType.Button, "Send"), 3);
        // Checked again right before the press: still the New page, still that folder, still Auto.
        if (send == null || !OnNewPage(w) || !FolderIs(w, folder) || ModeName(w) != "Auto")
        {
            Clear(box);
            return new(false, "The new-session page changed before I could send, so I stopped.");
        }
        Press(send);
        // The trust dialog is the app asking {{USER_NAME}} about the folder: cancelled, and the work left for him.
        if (WaitFor(() => Trust(w), 2) is { } trust)
        {
            if (Named(trust, ControlType.Button, "Cancel") is { } cancel) Press(cancel);
            return new(false, $"The app asked whether to trust {name}. I cancelled; that one is yours to answer.");
        }
        var made = WaitFor(() => Sessions().Where(x => x.Created >= started.AddSeconds(-2) && SameFolder(x.Folder, folder))
            .OrderByDescending(x => x.Created).FirstOrDefault(), 20);
        _log?.Invoke($"Desktop: new session in {folder}: {made?.Id ?? "(not seen yet)"}: {prompt}");
        return new(true, $"Started a session in {name}.", made?.Id);
    });

    /// <summary>The permission card showing in a session, or null: what it asks (its accessible name, which says what it
    /// would do).</summary>
    public Outcome Card(AppSession s) => Act(() =>
    {
        var w = Open(s, out var why);
        if (w == null) return new(false, why!);
        var card = WaitFor(() => Card(w), 3);
        return card == null ? new(false, $"{s.Spoken} has no permission request showing.") : new(true, What(card), s.Id);
    });

    /// <summary>Allow the call a session's permission card asks about, this once: the card's "Allow once", and nothing else.</summary>
    public Outcome Approve(AppSession s) => Act(() =>
    {
        var w = Open(s, out var why);
        if (w == null) return new(false, why!);
        var card = WaitFor(() => Card(w), 3);
        if (card == null) return new(false, $"{s.Spoken} has no permission request showing any more.");
        var what = What(card);
        // On some cards "Allow once" is a button of its own; on the others it is the first item behind "More allow options".
        var once = Named(w, ControlType.Button, "Allow once");
        AutomationElement? more = null;
        if (once == null)
        {
            more = Named(w, ControlType.Button, "More allow options");
            if (more == null)
            {
                _log?.Invoke($"Desktop: card \"{what}\" in \"{s.Title}\" has no Allow once; buttons: {ButtonNames(w)}");
                return new(false, $"I couldn't find Allow once on {s.Spoken}'s request, so it's still on your screen.");
            }
            Expand(more);
            once = WaitFor(() => Named(w, ControlType.MenuItem, "Allow once"), 3);
            if (once == null)
            {
                _log?.Invoke($"Desktop: no Allow once under More allow options in \"{s.Title}\"; items: " +
                             string.Join(" | ", OfType(w, ControlType.MenuItem).Select(m => m.Name)));
                Collapse(more);
                return new(false, $"I couldn't find Allow once on {s.Spoken}'s request, so it's still on your screen.");
            }
        }
        if (PageTitle(w) != s.Title || Card(w) is not { } still || What(still) != what)
        {
            if (more != null) Collapse(more);
            return new(false, $"{s.Spoken}'s request changed before I could allow it, so I left it.");
        }
        Press(once);
        if (!Until(() => Card(w) is not { } c || What(c) != what, 5))
            return new(false, $"I pressed Allow once on {s.Spoken}, but the request is still showing.");
        _log?.Invoke($"Desktop: allowed once in \"{s.Title}\" ({s.Id}): {what}");
        var next = Card(w) is { } another ? $" It has another request: {What(another)}." : "";
        return new(true, $"Allowed.{next}", s.Id);
    });

    /// <summary>Deny the call a session's permission card asks about (the card's "Deny"; the session's turn stops there).</summary>
    public Outcome Deny(AppSession s) => Act(() =>
    {
        var w = Open(s, out var why);
        if (w == null) return new(false, why!);
        var card = WaitFor(() => Card(w), 3);
        if (card == null) return new(false, $"{s.Spoken} has no permission request showing any more.");
        var what = What(card);
        var deny = Named(w, ControlType.Button, "Deny");
        if (deny == null) return new(false, $"I couldn't find Deny on {s.Spoken}'s request, so it's still on your screen.");
        if (PageTitle(w) != s.Title || Card(w) is not { } still || What(still) != what)
            return new(false, $"{s.Spoken}'s request changed before I could deny it, so I left it.");
        Press(deny);
        if (!Until(() => Card(w) is not { } c || What(c) != what, 5))
            return new(false, $"I pressed Deny on {s.Spoken}, but the request is still showing.");
        _log?.Invoke($"Desktop: denied in \"{s.Title}\" ({s.Id}): {what}");
        return new(true, "Denied.", s.Id);
    });

    Outcome Act(Func<Outcome> action)
    {
        lock (_gate)
        {
            try { return action(); }
            catch (Exception ex) when (Gone(ex) || ex is InvalidOperationException or ElementNotEnabledException
                                                  or System.Runtime.InteropServices.COMException)
            {
                _log?.Invoke($"Desktop: the app's window changed under me: {ex.Message}");
                return new(false, "The Claude app changed while I was working in it, so I stopped.");
            }
        }
    }

    // ---- The window ----

    /// <summary>The app's main window (Electron: class Chrome_WidgetWin_1), restored if minimized, its accessibility tree
    /// awake. Null when the app has no window open.</summary>
    static AutomationElement? Window()
    {
        foreach (var p in Process.GetProcessesByName("claude"))
            using (p)
            {
                IntPtr handle;
                try { handle = p.MainWindowHandle; } catch (InvalidOperationException) { continue; }
                if (handle == IntPtr.Zero) continue;
                var w = AutomationElement.FromHandle(handle);
                if (w.Current.ClassName != "Chrome_WidgetWin_1") continue;
                if (w.TryGetCurrentPattern(WindowPattern.Pattern, out var wp) && wp is WindowPattern win
                    && win.Current.WindowVisualState == WindowVisualState.Minimized)
                {
                    win.SetWindowVisualState(WindowVisualState.Normal);
                    Thread.Sleep(500);
                }
                // Chromium builds its accessibility tree only once a client asks: the first look sees a dozen elements.
                w.FindAll(TreeScope.Descendants, Condition.TrueCondition);
                return w;
            }
        return null;
    }

    /// <summary>Show a session by its link (an existing session opens with no dialog) and wait until the window shows it.</summary>
    AutomationElement? Open(AppSession s, out string? why)
    {
        why = null;
        if (s.Title.Length == 0) { why = "That session has no title yet, so I can't tell its page from another."; return null; }
        var w = Window();
        if (w == null || PageTitle(w) != s.Title)
        {
            Process.Start(new ProcessStartInfo($"claude://claude.ai/epitaxy/{s.Id}") { UseShellExecute = true })?.Dispose();
            w = WaitFor(Window, 10);
            if (w == null) { why = "The Claude app's window didn't open."; return null; }
            if (!Until(() => PageTitle(w) == s.Title, 15))
            {
                why = $"The app didn't bring up {s.Spoken}.";
                _log?.Invoke($"Desktop: opening {s.Id} \"{s.Title}\" left the page at \"{PageTitle(w)}\"");
                return null;
            }
            Thread.Sleep(400);   // the page settles: its card and box arrive just after its title
            w.FindAll(TreeScope.Descendants, Condition.TrueCondition);
        }
        return w;
    }

    /// <summary>The title of the session the window shows (its document is named "title - Claude Code"), or null.</summary>
    static string? PageTitle(AutomationElement w) =>
        OfType(w, ControlType.Document).Select(d => d.Name).FirstOrDefault(n => n.EndsWith(TitleSuffix, StringComparison.Ordinal)) is { } n
            ? n[..^TitleSuffix.Length].Trim() : null;

    static bool OnNewPage(AutomationElement w) => Named(w, ControlType.Text, "New session") != null && FolderButton(w) != null;

    static AutomationElement? FolderButton(AutomationElement w) =>
        OfType(w, ControlType.Button).FirstOrDefault(b => b.Name.StartsWith("Folder: ", StringComparison.Ordinal)).E;

    static bool FolderIs(AutomationElement w, string folder) =>
        FolderButton(w) is { } b && SameFolder(b.Current.Name["Folder: ".Length..], folder);

    /// <summary>The New page's permission mode ("Permissions: Auto" -> "Auto").</summary>
    static string? ModeName(AutomationElement w) =>
        OfType(w, ControlType.Button).Select(b => b.Name).FirstOrDefault(n => n.StartsWith("Permissions: ", StringComparison.Ordinal))
            is { } n ? n["Permissions: ".Length..].Trim() : null;

    static AutomationElement? Card(AutomationElement w) =>
        OfType(w, ControlType.Group).FirstOrDefault(g => g.Name.StartsWith(CardPrefix, StringComparison.Ordinal)).E;

    /// <summary>What a card asks, from its name ("Permission request: write “notes.txt”" -> "write “notes.txt”").</summary>
    static string What(AutomationElement card) => card.Current.Name[CardPrefix.Length..].TrimStart(':', ' ');

    static AutomationElement? Trust(AutomationElement w) =>
        w.FindFirst(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Window),
            new PropertyCondition(AutomationElement.NameProperty, TrustDialog)));

    public static bool SameFolder(string a, string b)
    {
        a = a.Trim().TrimEnd('\\', '/');
        b = b.Trim().TrimEnd('\\', '/');
        // The picker may show a folder by its name alone.
        if (!Path.IsPathRooted(a) || !Path.IsPathRooted(b))
            return FolderName(a).Equals(FolderName(b), StringComparison.OrdinalIgnoreCase);
        return a.Equals(b, StringComparison.OrdinalIgnoreCase);
    }

    // ---- Elements ----

    /// <summary>The window's on-screen elements of one role, each with its name, fetched in one round trip.</summary>
    static List<(AutomationElement E, string Name)> OfType(AutomationElement root, ControlType type)
    {
        var request = new CacheRequest();
        request.Add(AutomationElement.NameProperty);
        request.Add(AutomationElement.IsOffscreenProperty);
        var found = new List<(AutomationElement, string)>();
        using (request.Activate())
            foreach (AutomationElement e in root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, type)))
                try
                {
                    if (e.GetCachedPropertyValue(AutomationElement.IsOffscreenProperty) is not true)
                        found.Add((e, e.Cached.Name ?? ""));
                }
                catch (Exception ex) when (Gone(ex)) { }   // removed while the list was read (a card just answered)
        return found;
    }

    /// <summary>The element went away under us: UI Automation says so with its own exception, or with a bare COM error
    /// (UIA_E_ELEMENTNOTAVAILABLE) when the element vanishes between the list and its cached properties.</summary>
    static bool Gone(Exception ex) =>
        ex is ElementNotAvailableException || (ex is System.Runtime.InteropServices.COMException com && com.HResult == unchecked((int)0x80040201));

    /// <summary>The first on-screen element of this role with exactly this name (case and all).</summary>
    static AutomationElement? Named(AutomationElement root, ControlType type, string name) =>
        OfType(root, type).FirstOrDefault(x => x.Name == name).E;

    static string ButtonNames(AutomationElement w) => string.Join(" | ", OfType(w, ControlType.Button).Select(b => b.Name).Where(n => n.Length > 0).Take(40));

    static void Press(AutomationElement e)
    {
        if (e.TryGetCurrentPattern(InvokePattern.Pattern, out var invoke)) { ((InvokePattern)invoke).Invoke(); return; }
        if (e.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var select)) { ((SelectionItemPattern)select).Select(); return; }
        if (e.TryGetCurrentPattern(TogglePattern.Pattern, out var toggle)) { ((TogglePattern)toggle).Toggle(); return; }
        throw new InvalidOperationException($"\"{e.Current.Name}\" cannot be pressed");
    }

    static void Expand(AutomationElement e)
    {
        var p = (ExpandCollapsePattern)e.GetCurrentPattern(ExpandCollapsePattern.Pattern);
        if (p.Current.ExpandCollapseState != ExpandCollapseState.Expanded) p.Expand();
    }

    static void Collapse(AutomationElement e)
    {
        try
        {
            var p = (ExpandCollapsePattern)e.GetCurrentPattern(ExpandCollapsePattern.Pattern);
            if (p.Current.ExpandCollapseState != ExpandCollapseState.Collapsed) p.Collapse();
        }
        catch (Exception ex) when (Gone(ex) || ex is InvalidOperationException) { }
    }

    // An empty box reads as a lone newline (the editor's empty paragraph).
    static bool IsEmpty(AutomationElement box) =>
        ((ValuePattern)box.GetCurrentPattern(ValuePattern.Pattern)).Current.Value.Trim().Length == 0;

    /// <summary>Put text in a message box that is empty. "{0}" in why stands for where it was.</summary>
    static bool Type(AutomationElement box, string text, out string? why)
    {
        why = null;
        if (!IsEmpty(box)) { why = "There's a draft in {0}'s message box, so I left it alone."; return false; }
        ((ValuePattern)box.GetCurrentPattern(ValuePattern.Pattern)).SetValue(text);
        if (!Until(() => !IsEmpty(box), 2)) { why = "The message box in {0} didn't take the text."; return false; }
        Thread.Sleep(300);   // the editor enables Send a beat after its text changes
        return true;
    }

    static void Clear(AutomationElement box)
    {
        try { ((ValuePattern)box.GetCurrentPattern(ValuePattern.Pattern)).SetValue(""); }
        catch (Exception ex) when (Gone(ex) || ex is InvalidOperationException) { }
    }

    static T? WaitFor<T>(Func<T?> probe, double seconds) where T : class
    {
        var until = DateTime.Now.AddSeconds(seconds);
        while (true)
        {
            T? found = null;
            try { found = probe(); }
            catch (Exception ex) when (Gone(ex)) { }   // the page re-rendered mid-look
            if (found != null || DateTime.Now >= until) return found;
            Thread.Sleep(250);
        }
    }

    static bool Until(Func<bool> probe, double seconds) => WaitFor(() => probe() ? "" : null, seconds) != null;
}
