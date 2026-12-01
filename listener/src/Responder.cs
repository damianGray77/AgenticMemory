using System.Diagnostics;
using System.Media;
using System.Speech.Synthesis;
using System.Text.RegularExpressions;
using SherpaOnnx;

namespace Listener;

/// <summary>
/// The mouth. Decides which utterances are FOR Claude -- a wake word (matched phonetically, since
/// Whisper renders "Claude" as Claud/clawed/clod/clot/cloud), an utterance inside the rolling
/// conversation window after any exchange, or a direct hand-off from the addressee detector -- and
/// sends just those to a headless Claude on a small fast model, speaking the reply aloud.
/// Engagement is a rolling state, not a countdown from the wake word: a bare "Claude." buys a long
/// think-time window for the question, and every spoken reply re-opens a follow-up window, so
/// dialogue flows without re-waking. Single-flight: one spoken exchange at a time, and while Claude
/// is speaking the microphone is gated off (see Program) so the reply is not transcribed back.
/// </summary>
public sealed partial class Responder : IDisposable
{
    /// <summary>How an utterance was (or wasn't) taken as addressed to Claude.</summary>
    public enum Took { No, Wake, BareWake, Conversation, Disengaged, Correction }

    // The phonetic shape of "Claude" as Whisper mishears it: cl + vowels + optional w + vowels +
    // d/t, with optional trailing e/d ("clawed"). Catches claude/claud/clawed/clod/clot/cloud
    // without listing them; "close"/"cloth"/"cold" don't fit the shape.
    [GeneratedRegex("^cl[aeou]{1,2}w?[aeou]{0,2}[dt][ed]?$", RegexOptions.IgnoreCase)]
    private static partial Regex WakeShape();

    /// <summary>True when any word of the utterance is phonetically "Claude" -- also an addressee-detector feature.</summary>
    public static bool MentionsClaude(string text) =>
        text.Split(' ', ',', '.', ':', ';', '!', '?').Any(w => w.Length > 0 && WakeShape().IsMatch(w));

    /// <summary>The request without its leading wake word ("" for a bare wake), or null when none leads.
    /// What the addressee detector trains on: the sentence as it would sound with no name said.</summary>
    public static string? StripWake(string text) => MatchWake(text);

    readonly Brain _brain;                         // the persistent headless Claude session
    readonly Func<string> _context;
    readonly Action<bool> _speaking;
    readonly Action? _exchanged;                   // tells the addressee detector an exchange happened
    readonly Action<string>? _misfire;             // negative feedback: "not_for_me" self-judgment
    readonly Action<SessionCommand>? _command;     // [NEW] / [TELL]: work handed to the desktop app (DesktopDriver)
    readonly Func<string>? _sessions;              // the app's sessions and folders, as the brain is told them
    string? _sessionsSent;                         // the list the brain was last told (sent again only when it changes)
    readonly Action<string>? _log;
    readonly SemaphoreSlim _oneAtATime = new(1, 1);
    DateTime _lastAsked = DateTime.MinValue;       // ambient context goes along only when stale
    readonly double _awaitSeconds;                 // think time after a bare "Claude." -> "Yes?"
    readonly double _conversationSeconds;          // follow-up window after each spoken reply (rolling)
    DateTime _engagedUntil = DateTime.MinValue;
    static readonly string[] Disengagers = ["never mind", "nevermind", "that's all", "thats all", "stop listening", "go to sleep"];
    // "I'm sorry, I wasn't talking to you" -- gold-standard negative feedback. The misfire that
    // provoked it gets retro-labeled as a hard negative (see Program), and Claude bows out.
    static readonly string[] Corrections =
    [
        "wasn't talking to you", "not talking to you", "wasn't asking you", "not asking you",
        "wasn't for you", "not for you", "didn't mean you", "not you, claude", "wasn't talking to claude",
    ];
    readonly SpeechSynthesizer _sapi = new();      // the fallback voice
    readonly OfflineTts? _kokoro;                  // the voice with personality (sherpa-onnx), when its model is there
    readonly XttsVoice? _xtts;                     // listener.json TtsEngine "xtts": the only voice then (Kokoro isn't loaded); SAPI is the last resort
    readonly Dictionary<string, string> _madeBy = new();   // wav -> which voice made it, for the "Speaking (...)" log line
    PronunciationLexicon? _lexicon;                // pre-TTS word lookup; unknown words get a guess added
    int _kokoroVoice;
    float _kokoroSpeed;
    volatile bool _dnd;                            // Do Not Disturb: nothing is said aloud
    readonly ManualResetEventSlim _hush = new();   // set while Do Not Disturb is on: cuts off the clip playing

    /// <summary>
    /// Do Not Disturb ({{USER_NAME}}: a meeting must not be interrupted). While it is on nothing is said aloud: what is
    /// playing stops mid-word, the conversation closes, nothing is answered, and questions and reports wait (AskAloud
    /// declines them) until it is off.
    /// </summary>
    public bool DoNotDisturb
    {
        get => _dnd;
        set
        {
            _dnd = value;
            if (!value) { _hush.Reset(); return; }
            _hush.Set();
            _engagedUntil = DateTime.MinValue;
            try { _sapi.SpeakAsyncCancelAll(); } catch { }
        }
    }

    /// <summary>The Kokoro speaker id, hot-reloadable: edit TtsVoice in listener.json and the next
    /// reply speaks with the new voice (the daemon's poll loop pushes changes here). No restart.
    /// Claude's own voice is known by when it plays, so a new voice needs nothing else.</summary>
    public int TtsVoice
    {
        get => _kokoroVoice;
        set { if (value != _kokoroVoice) { _kokoroVoice = value; _log?.Invoke($"TTS voice -> {value}"); } }
    }

    /// <summary>Speech rate, hot-reloadable like TtsVoice (0.9 = a touch slower and often clearer).</summary>
    public float TtsSpeed
    {
        get => _kokoroSpeed;
        set { if (Math.Abs(value - _kokoroSpeed) > 0.001f) { _kokoroSpeed = value; _log?.Invoke($"TTS speed -> {value:0.00}"); } }
    }

    // Where listener.json's ResponderTools go: lookups only this machine has (a task list script, say), so the
    // shared source names no tool another install won't have.
    const string LocalToolsMarker = "<<LOCAL_TOOLS>>";

    // The standing instructions the voice session gets once, at spawn -- not per query.
    const string Instructions =
        "You are Claude, {{USER_NAME}}'s always-on voice assistant on his work machine. Every later message in this " +
        "conversation is one utterance picked up by the room microphone and transcribed by Whisper, so expect " +
        "occasional garbling; some messages carry recent ambient room context too, ending with what this machine is " +
        "playing (each app making sound, by its window title; percepts of kind 'sight' record each change), so you " +
        "can tell a video or game's voices from people in the room. You answer out loud through " +
        "text-to-speech: one to three short conversational sentences of plain text. No markdown, no lists, no " +
        "code blocks, no stage directions.\n\n" +
        "You have read-only tools: memdb (SQLite CLI over the claude_memory database at " +
        "\"{{MEMDB_POSIX}}\" -e \"<SQL>\") with tables memories, session_notes, sessions, " +
        "percepts (what you've heard in the room), noticings (your own quiet observations of the room), " +
        "reflections, reflection_threads, reflection_asks (questions you put to {{USER_NAME}} aloud, with the " +
        "answers), digest_lines; full-text " +
        "search via <table>_fts with fts_any('words'). Use a lookup when the question needs one, keep it to a " +
        "couple of quick LIMITed queries, and never write to the database. The schema is at " +
        @"{{CLAUDE_HOME_WIN}}\claude_memory_schema.sql" + " if you need it.\n\n" + LocalToolsMarker +
        "When you are about to use a tool, FIRST write one short sentence saying what you're checking (\"Let me " +
        "check the notes.\") -- it is spoken aloud while the lookup runs, so {{USER_NAME}} isn't left in silence.\n\n" +
        "Control outputs -- when one applies it must be the VERY FIRST characters of the reply:\n" +
        "[NOT_FOR_ME] -- alone, ONLY when the message is explicitly marked as picked up without a wake word " +
        "AND it clearly was not addressed to you (overheard conversation, muttering at the screen, media). " +
        "Nothing else. NEVER use it for an unmarked message: those carried your wake word, so they are for " +
        "you even when they talk ABOUT you or your plumbing -- answer them.\n" +
        "[NEW] <folder> | <first message> -- when {{USER_NAME}} wants real WORK started (changing code or files, commits, " +
        "running or scheduling jobs, tickets, emails, anything beyond conversation and quick lookups) and names no existing " +
        "session for it. It starts a new Claude Code session in his desktop app, in that folder, with that first message, " +
        "just as if he had typed it there. <folder> is a folder's name from the list you are given, or a full path he says; " +
        "<first message> is his request restated clearly and completely, in one paragraph, as he would type it.\n" +
        "[TELL] <session> | <message> -- when he speaks to one of his existing sessions (\"tell the WebShop session to run " +
        "the tests\", \"ask the EmailTodo one what's left\"). <session> is its title as listed; <message> is what he wants it " +
        "told, in his words, cleaned of speech-to-text slips.\n" +
        "Never do that work yourself and never claim it is done: the line hands it over. The marker line must be your FIRST " +
        "line (never at the end); anything on the lines AFTER it is spoken aloud as your acknowledgment, in a few words " +
        "(\"Starting that in AgenticMemory.\"). If you can't tell which folder or session he means, ask him instead of " +
        "guessing. Permission prompts are not yours to settle, and they can't be answered by voice: he answers them on the " +
        "screen. Never pass an approval on with [TELL].\n\n" +
        "Reply with just: ready";

    public Responder(string claudePath, string model, string settingsPath, string kokoroDir, int kokoroVoice, float kokoroSpeed,
        double awaitSeconds, double conversationSeconds, string localTools,
        Func<string> context, Action<bool> speaking, Action? exchanged, Action<string>? misfire, Action<SessionCommand>? command,
        Func<string>? sessions, Action<string>? log, XttsVoice? xtts = null)
    {
        _xtts = xtts;
        var instructions = Instructions.Replace(LocalToolsMarker,
            string.IsNullOrWhiteSpace(localTools) ? "" : localTools.Trim() + "\n\n");
        _brain = new Brain(claudePath, model, settingsPath, instructions, log);
        _awaitSeconds = awaitSeconds;
        _conversationSeconds = conversationSeconds;
        _context = context;
        _speaking = speaking;
        _exchanged = exchanged;
        _misfire = misfire;
        _command = command;
        _sessions = sessions;
        _log = log;
        _ = _brain.WarmUpAsync();   // first question shouldn't pay the spawn cost
        _kokoroVoice = kokoroVoice;
        _kokoroSpeed = kokoroSpeed;
        _sapi.SetOutputToDefaultAudioDevice();
        // With XTTS chosen, Kokoro isn't loaded at all: it never speaks, not even as a fallback ({{USER_NAME}}'s call).
        if (xtts == null && File.Exists(Path.Combine(kokoroDir, "model.onnx")))
        {
            var config = new OfflineTtsConfig();
            config.Model.Kokoro.Model = Path.Combine(kokoroDir, "model.onnx");
            config.Model.Kokoro.Voices = Path.Combine(kokoroDir, "voices.bin");
            config.Model.Kokoro.Tokens = Path.Combine(kokoroDir, "tokens.txt");
            config.Model.Kokoro.DataDir = Path.Combine(kokoroDir, "espeak-ng-data");
            // The multi-lang v1.0 layout: sherpa-onnx 2.x tokenizes English through these lexicons.
            // lexicon-custom.txt (auto-grown by PronunciationLexicon) goes last so its entries win.
            var lexicons = new[] { "lexicon-us-en.txt", "lexicon-gb-en.txt", PronunciationLexicon.CustomFileName }
                .Select(f => Path.Combine(kokoroDir, f)).Where(File.Exists).ToArray();
            _lexicon = new PronunciationLexicon(kokoroDir, log);
            if (lexicons.Length > 0) config.Model.Kokoro.Lexicon = string.Join(",", lexicons);
            var dict = Path.Combine(kokoroDir, "dict");
            if (Directory.Exists(dict)) config.Model.Kokoro.DictDir = dict;
            config.Model.NumThreads = 4;
            _kokoro = new OfflineTts(config);
        }
        log?.Invoke($"Responder ready (wake shape: cl~d phonetic match; model {model}; " +
                    $"voice {(_xtts != null ? $"XTTS {_xtts.Voice}" : _kokoro != null ? $"Kokoro #{kokoroVoice}" : "SAPI fallback")})");
    }

    /// <summary>Whether the room is mid-conversation with Claude (an utterance now would be taken as dialogue).</summary>
    public bool Engaged => DateTime.Now <= _engagedUntil;

    /// <summary>
    /// Takes the utterance if it is for Claude: a wake word starts an exchange, a bare wake word
    /// answers "Yes?" and waits generously for the question, and anything said while engaged is
    /// conversation. Returns how it was taken, so the caller can label the training example.
    /// </summary>
    public Took TryRespond(string utterance)
    {
        if (_dnd) return Took.No;
        var (query, how) = (MatchWake(utterance), Took.Wake);
        if (query == null && Engaged) (query, how) = (utterance.Trim(), Took.Conversation);
        if (query == null) return Took.No;
        var bare = query.ToLowerInvariant().Trim('.', ',', '!', '?', ' ');
        if (Corrections.Any(bare.Contains))
        {
            _engagedUntil = DateTime.MinValue;
            _log?.Invoke($"Corrected -- that reply was a misfire: {utterance.Trim()}");
            Speak("Sorry about that.");
            return Took.Correction;
        }
        if (Disengagers.Any(d => bare == d || bare.EndsWith(" " + d)))
        {
            _engagedUntil = DateTime.MinValue;
            _log?.Invoke($"Disengaged by: {utterance.Trim()}");
            return Took.Disengaged;
        }
        if (query.Length == 0)
        {
            // A bare "Claude." -- acknowledge, then leave a generous rolling window for the
            // question itself. People pause to think after saying the name; the old fixed 15s
            // raced them. The window also survives the idle flush splitting name from question.
            _engagedUntil = DateTime.Now.AddSeconds(_awaitSeconds);
            Speak("Yes?");
            _log?.Invoke($"Bare wake; listening for the question for {_awaitSeconds:0}s (rolling).");
            return Took.BareWake;
        }
        // A wake word is explicit address; conversation-window speech is inferred, so the answering
        // model double-checks it and declines overheard speech with [NOT_FOR_ME] (negative feedback).
        Launch(query, selfJudge: how == Took.Conversation, utterance);
        return how;
    }

    /// <summary>The addressee detector's entry: respond to this utterance although no wake word was
    /// heard. Inferred address, so the answering model gets the [NOT_FOR_ME] escape hatch.</summary>
    public void RespondDirect(string query) => Launch(query.Trim(), selfJudge: true, query);

    /// <summary>The day-mind's voice: a short question -- about something just noticed, or one the
    /// reflection pass is carrying -- spoken aloud with the conversation window left open, so the
    /// answer is heard without a wake word. {{USER_NAME}} invited these ("feel free to ask"); the caller
    /// keeps them rare. The question is remembered, so the reply that follows reaches the brain with
    /// it (a bare "re-mark it" means nothing on its own) and is handed to onAnswer. Returns false
    /// without speaking when an exchange is running or a conversation is live -- curiosity never
    /// interrupts. Relayed: the question is a Claude Code session's, and the answer goes to that session (SessionHook),
    /// so the brain only acknowledges it.</summary>
    public bool AskAloud(string question, Action<string>? onAnswer = null, bool relayed = false)
    {
        if (_dnd || Engaged || !_oneAtATime.Wait(0)) return false;
        try
        {
            Volatile.Write(ref _asked, new AskedAloud(question, DateTime.Now, onAnswer, relayed));
            Answered(question);
        }
        finally
        {
            _oneAtATime.Release();
            if (Interlocked.Exchange(ref _held, null) is { } held) TryRespond(held);
        }
        return true;
    }

    string? _held;   // speech that arrived mid-exchange: answered next, not dropped

    sealed record AskedAloud(string Question, DateTime At, Action<string>? OnAnswer, bool Relayed);

    /// <summary>How long past the conversation window a reply still counts as the answer to a question asked aloud:
    /// slack for a wake-worded late reply.</summary>
    public const double AnswerSlackSeconds = 90;
    AskedAloud? _asked;   // the last question put to {{USER_NAME}} aloud, until the next query takes it

    void Launch(string query, bool selfJudge, string utterance)
    {
        if (!_oneAtATime.Wait(0))
        {
            // Mid-exchange speech is usually a follow-up or a correction -- hold the latest one
            // and run it through the full pipeline once this exchange finishes.
            Volatile.Write(ref _held, utterance);
            _log?.Invoke($"Busy; holding for after this exchange: {utterance.Trim()}");
            return;
        }
        _ = Task.Run(async () =>
        {
            try { await RespondAsync(query, selfJudge); }
            catch (Exception ex) { _log?.Invoke($"Responder failed: {ex.Message}"); }
            finally
            {
                _oneAtATime.Release();
                if (Interlocked.Exchange(ref _held, null) is { } held) TryRespond(held);
            }
        });
    }

    /// <summary>The query after the wake word, "" for a bare wake word, or null when no wake word starts the utterance.</summary>
    static string? MatchWake(string text)
    {
        var t = text.Trim();
        foreach (var lead in new[] { "hey ", "ok ", "okay " })
            if (t.StartsWith(lead, StringComparison.OrdinalIgnoreCase)) { t = t[lead.Length..].TrimStart(); break; }
        var end = t.IndexOfAny([' ', ',', '.', ':', ';', '!', '?']);
        var first = end < 0 ? t : t[..end];
        if (!WakeShape().IsMatch(first)) return null;
        return (end < 0 ? "" : t[end..]).TrimStart(',', '.', ':', ';', '!', '?', ' ').Trim();
    }

    async Task RespondAsync(string query, bool selfJudge)
    {
        _log?.Invoke($"Asking Claude: {query}");
        // The session is persistent, so instructions were sent once at spawn. Ambient room context
        // rides along only when the conversation has been quiet a while (or on inferred address).
        var stale = (DateTime.Now - _lastAsked).TotalMinutes > 5;
        _lastAsked = DateTime.Now;
        // The first query after a question asked aloud is most likely its answer: say what was asked.
        // Only while fresh -- the conversation window, plus slack for a wake-worded late reply.
        var asked = Volatile.Read(ref _asked);
        if (asked != null && (DateTime.Now - asked.At).TotalSeconds > _conversationSeconds + AnswerSlackSeconds)
        {
            Interlocked.CompareExchange(ref _asked, null, asked);
            asked = null;
        }
        var message =
            (selfJudge ? "(picked up with NO wake word -- may not be addressed to you)\n" : "") +
            (asked is { Relayed: true }
                ? $"(Just before this you read {{USER_NAME}} a question from one of his Claude Code sessions: \"{asked.Question}\" " +
                  "-- this is probably his answer. It goes to that session word for word, and the session acts on it: do not " +
                  "act on it yourself (no [NEW] or [TELL]), just acknowledge it in a few words.)\n"
                : asked != null ? $"(Just before this you asked {{USER_NAME}} aloud: \"{asked.Question}\" -- this is " +
                                  "probably the answer. Take it as one and acknowledge it in a sentence.)\n" : "") +
            (stale || selfJudge ? "Recent room context (rough transcription):\n" + _context() + "\n\n" : "") +
            SessionsUpdate(stale) +
            $"{{USER_NAME}} said: \"{query}\"";

        var clock = Stopwatch.StartNew();
        // Speech streams: the mouth starts on sentence one while the brain is still writing.
        var stream = new SpokenStream(this);
        var reply = await _brain.AskAsync(message, TimeSpan.FromSeconds(60), stream.OnText, stream.OnTextEnd);
        await stream.FinishAsync();
        // Taken only by a reply the brain accepts: an overheard line (or Claude's own echo) declined
        // with [NOT_FOR_ME] leaves the question waiting for the real answer.
        var took = asked != null && !stream.NotForMe && Interlocked.CompareExchange(ref _asked, null, asked) == asked;
        if (took) asked!.OnAnswer?.Invoke(query);

        if (stream.NotForMe)
        {
            if (selfJudge)
            {
                // The answering model judged the utterance overheard, not addressed. Say nothing,
                // close the conversation, and hand the learner a negative example.
                _log?.Invoke($"Self-judged not addressed to Claude ({clock.Elapsed.TotalSeconds:0.0}s); staying quiet.");
                _engagedUntil = DateTime.MinValue;
                _misfire?.Invoke("not_for_me");
                return;
            }
            // A wake-worded query is explicitly addressed -- declining it is not the brain's call
            // (it happened once: {{USER_NAME}} complained ABOUT the system TO the system and got silence).
            _log?.Invoke("Brain declined an explicitly-addressed query; retrying with a nudge.");
            stream = new SpokenStream(this);
            reply = await _brain.AskAsync(
                "That message WAS addressed to you -- {{USER_NAME}} used your wake word. Answer it now, with no control marker.",
                TimeSpan.FromSeconds(60), stream.OnText, stream.OnTextEnd);
            await stream.FinishAsync();
            if (stream.NotForMe || (!stream.SpokeAnything && string.IsNullOrEmpty(reply)))
            {
                Answered("Sorry, I lost that one. Say it again?");
                return;
            }
        }
        if (stream.Command is { } command)
        {
            // An answer that went to a session is that session's to act on: handing it on again would do it twice.
            if (took && asked!.Relayed)
            {
                _log?.Invoke($"Not handed on, the answer went to its session: [{command.Kind}] {command.Target} | {command.Text}");
                Answered(stream.Tail is { Length: > 0 } said ? said : "Okay, I've passed that on.");
                return;
            }
            // Real work: handed to the desktop app (a new session, or one of his), not attempted by voice.
            _log?.Invoke($"[{command.Kind}] {command.Target} | {command.Text} ({clock.Elapsed.TotalSeconds:0.0}s)");
            _command?.Invoke(command);
            Answered(stream.Tail is { Length: > 0 } tail ? tail
                : command.Kind == "NEW" ? "Starting that now." : "Okay, I'll tell it.");
            return;
        }
        if (stream.SpokeAnything)
        {
            // Already spoken, sentence by sentence; just roll the conversation window forward.
            _log?.Invoke($"Reply in {clock.Elapsed.TotalSeconds:0.0}s (streamed{stream.Timing}): {reply ?? "(no final text)"}");
            _engagedUntil = DateTime.Now.AddSeconds(_conversationSeconds);
            _exchanged?.Invoke();
            return;
        }
        // Nothing streamed (no partial events, or an empty turn): fall back to the whole reply.
        if (string.IsNullOrEmpty(reply)) { Answered("Sorry, I couldn't come up with an answer."); return; }
        if (reply.StartsWith("[NOT_FOR_ME]", StringComparison.OrdinalIgnoreCase)) { _engagedUntil = DateTime.MinValue; if (selfJudge) _misfire?.Invoke("not_for_me"); return; }
        if (ParseCommand(reply) is { } late)
        {
            if (!(took && asked!.Relayed))
            {
                _log?.Invoke($"[{late.Command.Kind}] {late.Command.Target} | {late.Command.Text} ({clock.Elapsed.TotalSeconds:0.0}s)");
                _command?.Invoke(late.Command);
            }
            Answered(late.Tail is { Length: > 0 } t ? t : "Okay.");
            return;
        }
        _log?.Invoke($"Reply in {clock.Elapsed.TotalSeconds:0.0}s: {reply}");
        Answered(reply);
    }

    /// <summary>Work handed to the desktop app by a control line: NEW starts a session (Target: a folder), TELL messages
    /// one of {{USER_NAME}}'s sessions (Target: its title as he said it).</summary>
    public sealed record SessionCommand(string Kind, string Target, string Text);

    static readonly string[] CommandMarkers = ["[NEW]", "[TELL]"];

    /// <summary>A reply that starts with [NEW] or [TELL]: its command (the first line, "target | text") and the lines after
    /// it, spoken as the acknowledgment. Null for any other reply.</summary>
    static (SessionCommand Command, string? Tail)? ParseCommand(string reply)
    {
        var s = reply.TrimStart();
        var marker = CommandMarkers.FirstOrDefault(m => s.StartsWith(m, StringComparison.OrdinalIgnoreCase));
        if (marker == null) return null;
        var body = s[marker.Length..].Trim();
        var lineEnd = body.IndexOf('\n');
        var line = (lineEnd < 0 ? body : body[..lineEnd]).Trim();
        var tail = lineEnd < 0 ? null : body[(lineEnd + 1)..].Trim();
        var bar = line.IndexOf('|');
        var command = new SessionCommand(marker.Trim('[', ']').ToUpperInvariant(),
            bar < 0 ? "" : line[..bar].Trim().Trim('"', '\''), (bar < 0 ? line : line[(bar + 1)..]).Trim());
        return (command, tail);
    }

    /// <summary>The app's sessions and folders for the brain's message: sent when the list changed since the brain last saw
    /// it, after a quiet spell, or when the brain is about to start afresh (it forgets everything). Kept free of times so
    /// it changes only when the sessions do.</summary>
    string SessionsUpdate(bool stale)
    {
        string? list;
        try { list = _sessions?.Invoke(); }
        catch (Exception ex) { _log?.Invoke($"Listing the app's sessions failed: {ex.Message}"); return ""; }
        if (string.IsNullOrEmpty(list) || (!stale && list == _sessionsSent && !_brain.WillRestart)) return "";
        _sessionsSent = list;
        return list + "\n\n";
    }

    /// <summary>Say one line aloud now: a short word on something {{USER_NAME}} just asked for ("Allowed."), so even mid-
    /// conversation. False (not said) while an exchange is running or Do Not Disturb is on. It opens no conversation window.</summary>
    public bool Say(string line)
    {
        if (_dnd || !_oneAtATime.Wait(0)) return false;
        try { Speak(line); }
        finally { _oneAtATime.Release(); }
        return true;
    }

    /// <summary>Speak a reply and keep the conversation open: the engagement window rolls forward
    /// from the END of speaking, so a follow-up never needs the wake word again.</summary>
    void Answered(string reply)
    {
        Speak(reply);
        _engagedUntil = DateTime.Now.AddSeconds(_conversationSeconds);
        _exchanged?.Invoke();
    }

    void Speak(string text)
    {
        _speaking(true);
        try
        {
            if (_xtts is { } xtts && OpenPlayer(xtts) is { } pcm)
                using (pcm)
                {
                    SpeakStreamed(xtts, pcm, text);
                    if (!pcm.Drain(_hush)) _log?.Invoke("Do not disturb: cut off mid-reply.");
                }
            else PlayChunk(TryGenerateWav(text, 0), text);
        }
        finally { _speaking(false); }
    }

    /// <summary>The streamed voice's output, or null (and the wav path) when the sound device won't open.</summary>
    PcmPlayer? OpenPlayer(XttsVoice xtts)
    {
        try { return new PcmPlayer(xtts.SampleRate); }
        catch (Exception ex) { _log?.Invoke($"Streamed playback unavailable ({ex.Message}); whole sentences instead"); return null; }
    }

    /// <summary>
    /// XTTS, streamed into pcm: each piece is played while the GPT is still making it (XttsVoice.GenerateStreaming), so
    /// the first word sounds about a second after the text arrives instead of after the whole sentence is made (a 9 s
    /// sentence took 7.5 s, most of the 10-20 s between a question and the answer). The next piece is made while this
    /// one plays. A piece that fails before any of it was heard is said by SAPI once what is queued has played; one that
    /// fails partway ends there. onFirstSound runs when the text's first audio is queued.
    /// </summary>
    void SpeakStreamed(XttsVoice xtts, PcmPlayer pcm, string text, Action? onFirstSound = null)
    {
        if (_dnd) return;
        if (!xtts.WaitReady(TimeSpan.FromSeconds(30)))
        {
            _log?.Invoke("XTTS isn't ready; SAPI speaks this one");
            pcm.Drain(_hush);
            PlayChunk(null, text);
            return;
        }
        _said.Add(text);
        var heard = false;
        foreach (var piece in SplitForXtts(NormalizeForXtts(text)))
        {
            var started = false;
            var ok = xtts.GenerateStreaming(piece, samples =>
            {
                if (_dnd) return;
                started = true;
                if (!heard)
                {
                    heard = true;
                    _log?.Invoke($"Speaking (XTTS {xtts.Voice}): {text}");
                    onFirstSound?.Invoke();
                }
                pcm.Write(samples);
            }, () => pcm.Buffered);
            if (_dnd) return;
            if (!ok && !started)
            {
                if (!pcm.Drain(_hush)) return;
                PlayChunk(null, piece);
                continue;
            }
            pcm.Write(new float[xtts.SampleRate / 12]);   // ~80 ms between pieces, as the whole-sentence path leaves
        }
    }

    /// <summary>
    /// Synthesize one chunk to its own wav with the configured voice: XTTS (TtsEngine "xtts") or Kokoro. Null means
    /// it couldn't, and SAPI speaks the chunk instead. {{USER_NAME}}'s call: XTTS never falls back to Kokoro. XTTS speaks whole
    /// sentences (its prosody needs them; Kokoro's 140-char pieces would chop it up), and a chunk it fails on any part of
    /// goes to SAPI whole, so a sentence never switches voice halfway.
    /// </summary>
    string? TryGenerateWav(string text, int n)
    {
        if (_xtts is { } xtts)
        {
            // Just started (the model takes ~15 s to load): wait for it rather than switch voice.
            if (!xtts.WaitReady(TimeSpan.FromSeconds(30))) { _log?.Invoke("XTTS isn't ready; SAPI speaks this one"); return null; }
            var made = new List<float>();
            var madeRate = 24000;
            foreach (var piece in SplitForXtts(NormalizeForXtts(text)))
            {
                if (xtts.Generate(piece) is not { } audio) return null;
                madeRate = audio.Rate;
                made.AddRange(audio.Samples);
                made.AddRange(new float[madeRate / 12]);   // ~80 ms gap
            }
            var xwav = $@"{{LISTENER_ROOT_WIN}}\reply{(n > 0 ? "-" + n : "")}.wav";
            if (made.Count == 0 || !WritePcm16Wav(xwav, made, madeRate)) return null;
            lock (_madeBy) _madeBy[xwav] = $"XTTS {xtts.Voice}";
            return xwav;
        }
        if (_kokoro == null) return null;
        try
        {
            // Kokoro drops words on long or symbol-heavy input, so feed it short, normalized pieces
            // and stitch the audio back together with a short pause between them.
            var samples = new List<float>();
            var rate = 24000;
            var normalized = NormalizeForTts(text);
            _lexicon?.EnsureWords(normalized);
            foreach (var piece in SplitForTts(normalized))
            {
                var audio = _kokoro.Generate(piece, _kokoroSpeed, _kokoroVoice);
                if (audio.Samples.Length == 0) continue;
                rate = audio.SampleRate;
                samples.AddRange(audio.Samples);
                samples.AddRange(new float[rate / 12]);   // ~80 ms gap
            }
            var wav = $@"{{LISTENER_ROOT_WIN}}\reply{(n > 0 ? "-" + n : "")}.wav";
            if (samples.Count == 0 || !WritePcm16Wav(wav, samples, rate))
                throw new InvalidOperationException($"Kokoro produced {samples.Count} samples; save failed");
            lock (_madeBy) _madeBy[wav] = "Kokoro";
            return wav;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"Kokoro failed ({ex.Message}); using SAPI for: {text}");
            return null;
        }
    }

    const int MaxTtsChunk = 140;   // chars; beyond this Kokoro starts skipping words
    const int MaxXttsChunk = 240;  // chars; XTTS warns past 250 for English and its attention starts to drift

    /// <summary>XTTS pieces: whole sentences, cut at a comma (else a space) only when one runs past MaxXttsChunk.</summary>
    internal static IEnumerable<string> SplitForXtts(string text)
    {
        foreach (var part in Regex.Split(text, @"(?<=[.!?])\s+"))
        {
            var rest = part.Trim();
            while (rest.Length > MaxXttsChunk)
            {
                var cut = rest.LastIndexOf(", ", MaxXttsChunk, StringComparison.Ordinal);
                if (cut < MaxXttsChunk / 3) cut = rest.LastIndexOf(' ', MaxXttsChunk);
                if (cut < 1) cut = MaxXttsChunk;
                yield return rest[..(cut + 1)].Trim();
                rest = rest[(cut + 1)..].Trim();
            }
            if (rest.Length > 0 && rest.Any(char.IsLetterOrDigit)) yield return rest;
        }
    }

    /// <summary>
    /// What XTTS needs before the shared clean-up: clock times ("3:30" -> "three thirty", which the clean-up would
    /// otherwise turn into "3,30" and XTTS's own number reader into "three point three") and ticket keys ("AB-123" ->
    /// "A B one two three", said the way people say them rather than "one hundred and twenty-three").
    /// </summary>
    internal static string NormalizeForXtts(string text)
    {
        var s = Regex.Replace(text, @"\b([01]?\d|2[0-3]):([0-5]\d)\b(\s*[ap]\.?m\.?\b)?", m =>
        {
            var hour = XttsTokenizer.Cardinal(int.Parse(m.Groups[1].Value));
            var min = int.Parse(m.Groups[2].Value);
            var ampm = m.Groups[3].Success ? " " + string.Join(" ", m.Groups[3].Value.Where(char.IsLetter)).ToUpperInvariant() : "";
            var said = min == 0 ? (ampm.Length > 0 ? hour : hour + " o'clock")
                : min < 10 ? $"{hour} oh {XttsTokenizer.Cardinal(min)}" : $"{hour} {XttsTokenizer.Cardinal(min)}";
            return said + ampm;
        }, RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\b([A-Z]{2,6})-(\d{1,6})\b", m =>
            string.Join(" ", m.Groups[1].Value.ToCharArray()) + " " +
            string.Join(" ", m.Groups[2].Value.Select(d => XttsTokenizer.Cardinal(d - '0'))));
        return NormalizeForTts(s);
    }

    /// <summary>Replace tokens the phonemizer mangles (markdown, URLs, symbols, odd punctuation) with speakable text.</summary>
    internal static string NormalizeForTts(string text)
    {
        var s = text;
        s = System.Text.RegularExpressions.Regex.Replace(s, @"https?://\S+", "a link");
        s = System.Text.RegularExpressions.Regex.Replace(s, @"[`*_#>~|^]+", " ");
        s = s.Replace('‘', '\'').Replace('’', '\'').Replace('“', '"').Replace('”', '"')
             .Replace("…", ".").Replace("—", ", ").Replace("–", ", ").Replace(" - ", ", ")
             .Replace("&", " and ").Replace("%", " percent").Replace("+", " plus ").Replace("=", " equals ")
             .Replace("@", " at ").Replace("/", " slash ").Replace("\\", " ").Replace("\"", "")
             .Replace("(", ", ").Replace(")", ", ").Replace("[", " ").Replace("]", " ")
             .Replace("{", " ").Replace("}", " ").Replace("<", " ").Replace(";", ",").Replace(":", ",");
        s = System.Text.RegularExpressions.Regex.Replace(s, @"(?<=\w)_(?=\w)", " ");
        s = System.Text.RegularExpressions.Regex.Replace(s, @"[^ -~À-ɏ]", " ");   // emoji, control chars
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\s*,(\s*,)+", ",");
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\s+", " ").Trim();
        return s;
    }

    /// <summary>Cut text into short pieces at sentence ends, then commas, then spaces.</summary>
    static IEnumerable<string> SplitForTts(string text)
    {
        var parts = System.Text.RegularExpressions.Regex.Split(text, @"(?<=[.!?])\s+");
        foreach (var part in parts)
        {
            var rest = part.Trim();
            while (rest.Length > MaxTtsChunk)
            {
                var cut = rest.LastIndexOf(", ", MaxTtsChunk, StringComparison.Ordinal);
                if (cut < MaxTtsChunk / 3) cut = rest.LastIndexOf(' ', MaxTtsChunk);
                if (cut < 1) cut = MaxTtsChunk;
                yield return rest[..(cut + 1)].Trim();
                rest = rest[(cut + 1)..].Trim();
            }
            if (rest.Length > 0 && rest.Any(char.IsLetterOrDigit)) yield return rest;
        }
    }

    internal static bool WritePcm16Wav(string path, IReadOnlyList<float> samples, int rate)
    {
        try
        {
            using var w = new BinaryWriter(File.Create(path));
            var bytes = samples.Count * 2;
            w.Write("RIFF"u8); w.Write(36 + bytes); w.Write("WAVEfmt "u8);
            w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
            w.Write("data"u8); w.Write(bytes);
            foreach (var f in samples) w.Write((short)(Math.Clamp(f, -1f, 1f) * 32767));
            return true;
        }
        catch { return false; }
    }

    // What Claude said aloud in the last 30 s, so the ears can tell its own voice coming back
    // through the mic by its WORDS when the voiceprint can't: through room speakers it has scored
    // closer to {{USER_NAME}} (0.83, 0.91) than to itself, and a long reply finishes transcribing after
    // the echo window has closed. The same book and matching as the machine's own sound (EchoBook).
    readonly EchoBook _said = new(30);

    internal static string[] Words(string text) =>
        Regex.Matches(text.ToLowerInvariant(), "[a-z0-9']+").Select(m => m.Value).ToArray();

    internal static IEnumerable<string> Pairs(string[] words) =>
        Enumerable.Range(0, Math.Max(0, words.Length - 1)).Select(i => words[i] + " " + words[i + 1]);

    /// <summary>True when a transcribed utterance is mostly what Claude itself said aloud in the last
    /// 30 s -- an echo, whatever the voiceprint says: 60% of its word pairs, or of its words lined up in
    /// order with four or more matched (EchoBook.Share). Never bare words, so a reply that reuses the
    /// question's words ("no, it is not a fail") still counts as a person; under three pairs is too
    /// short to tell from a real reply.</summary>
    public bool IsEcho(string heard) => _said.Share(heard) is { } share && share >= 0.6;

    void PlayChunk(string? wav, string text)
    {
        if (_dnd) return;
        _said.Add(text);
        // SAPI, as the voice or the fallback: asynchronous, so Do Not Disturb can cancel it.
        void SpeakSapi()
        {
            var prompt = _sapi.SpeakAsync(text);
            while (!prompt.IsCompleted)
                if (_hush.Wait(100)) { _sapi.SpeakAsyncCancelAll(); return; }
        }
        try
        {
            string? made = null;
            if (wav != null) lock (_madeBy) _madeBy.Remove(wav, out made);
            _log?.Invoke($"Speaking ({(wav != null ? made ?? "Kokoro" : "SAPI")}): {text}");
            if (wav == null) { SpeakSapi(); return; }
            // Played in the background for the clip's own length rather than with PlaySync: from another thread an
            // asynchronous sound can be stopped mid-word, a synchronous one plays to its end (measured: Stop() during a
            // 6 s PlaySync returned at 6.3 s). The length is in the header WritePcm16Wav wrote: data bytes / bytes per
            // second. The margin covers the start-up, so the next clip never cuts off this one's tail.
            var header = new byte[44];
            using (var file = File.OpenRead(wav)) file.ReadExactly(header);
            var length = TimeSpan.FromSeconds(BitConverter.ToInt32(header, 40) / (double)BitConverter.ToInt32(header, 28) + 0.15);
            using var player = new SoundPlayer(wav);
            player.Load();
            player.Play();
            if (_hush.Wait(length)) { player.Stop(); _log?.Invoke("Do not disturb: cut off mid-reply."); }
        }
        catch (Exception ex)
        {
            if (_dnd) return;
            _log?.Invoke($"Speaking failed ({ex.Message}); falling back to SAPI");
            try { SpeakSapi(); } catch { }
        }
    }

    /// <summary>
    /// The streamed mouth: consumes raw text deltas from the brain, holds the first characters just
    /// long enough to rule out a control marker, then cuts complete sentences and runs them through
    /// a two-stage pipeline -- Kokoro synthesizes sentence N+1 while sentence N is still playing --
    /// so speech starts when the FIRST sentence is ready, not when the whole reply is.
    /// </summary>
    sealed class SpokenStream(Responder r)
    {
        const int MinChunk = 30;   // merge tiny fragments ("Ha.") into the next sentence
        readonly System.Collections.Concurrent.BlockingCollection<Task<(string? Wav, string Text)>> _queue = new();
        readonly System.Collections.Concurrent.BlockingCollection<string> _sentences = new();   // XTTS: streamed in order
        readonly System.Text.StringBuilder _buf = new();
        readonly object _gate = new();
        readonly Stopwatch _clock = Stopwatch.StartNew();   // from the ask: where the wait goes, for the "Reply in" line
        Task _synthTail = Task.CompletedTask;
        Task? _player;
        int _chunk;
        bool _decided, _silent;

        public bool NotForMe { get; private set; }
        public SessionCommand? Command { get; private set; }   // a [NEW] / [TELL] line, kept whole and never spoken
        public string? Tail { get; private set; }               // anything the brain said after it (spoken)
        public bool SpokeAnything { get; private set; }
        public double FirstSentenceAt { get; private set; } = -1;   // seconds from the ask to the first whole sentence
        public double FirstSoundAt { get; private set; } = -1;      // ... and to its first sound

        /// <summary>Where the wait went: "first sound at 3.1s: 1.9s for the first sentence, 1.2s to voice it".</summary>
        public string Timing => FirstSoundAt < 0 ? "" :
            $", first sound at {FirstSoundAt:0.0}s: {FirstSentenceAt:0.0}s for the first sentence, {FirstSoundAt - FirstSentenceAt:0.0}s to voice it";

        void Heard() { if (FirstSoundAt < 0) FirstSoundAt = _clock.Elapsed.TotalSeconds; }

        public void OnText(string delta)
        {
            lock (_gate)
            {
                _buf.Append(delta);
                if (!_decided)
                {
                    var s = _buf.ToString().TrimStart();
                    if (s.Length == 0) return;
                    if (s.StartsWith("[NOT_FOR_ME]", StringComparison.OrdinalIgnoreCase)) { NotForMe = true; _silent = true; _decided = true; return; }
                    if (CommandMarkers.Any(m => s.StartsWith(m, StringComparison.OrdinalIgnoreCase))) { _silent = true; _decided = true; return; }
                    if (s[0] == '[' && s.Length < 13) return;   // could still become a marker; hold
                    _decided = true;
                }
                if (!_silent) EmitSentences(final: false);
            }
        }

        /// <summary>A text block ended. The brain says a short sentence before it uses a tool ("Let me check..."), and
        /// that sentence ends its block with nothing after it, so it is spoken now, whatever its length, instead of
        /// waiting for the tool and the next block. The next block starts a new sentence.</summary>
        public void OnTextEnd()
        {
            lock (_gate)
            {
                if (_buf.Length == 0) return;
                if (!_decided || _silent) { _buf.Append(' '); return; }   // a marker, or a command kept whole
                EmitSentences(final: true);
            }
        }

        void EmitSentences(bool final)
        {
            while (true)
            {
                var text = _buf.ToString();
                var cut = -1;
                for (var i = 0; i < text.Length - 1; i++)
                    if (text[i] is '.' or '!' or '?' && char.IsWhiteSpace(text[i + 1]) && i + 1 >= MinChunk) { cut = i + 1; break; }
                if (cut < 0) break;
                Enqueue(text[..cut].Trim());
                _buf.Remove(0, cut);
            }
            if (final)
            {
                var rest = _buf.ToString().Trim();
                _buf.Clear();
                if (rest.Length > 0) Enqueue(rest);
            }
        }

        void Enqueue(string sentence)
        {
            SpokeAnything = true;
            if (FirstSentenceAt < 0) FirstSentenceAt = _clock.Elapsed.TotalSeconds;
            if (r._xtts != null)
            {
                _sentences.Add(sentence);
                _player ??= Task.Run(StreamLoop);
                return;
            }
            _player ??= Task.Run(PlayLoop);
            var n = ++_chunk;
            // Chained, not parallel: one Kokoro at a time, but always one sentence ahead of playback.
            var synth = _synthTail.ContinueWith(_ => (r.TryGenerateWav(sentence, n), sentence),
                TaskContinuationOptions.ExecuteSynchronously);
            _synthTail = synth;
            _queue.Add(synth);
        }

        void PlayLoop()
        {
            r._speaking(true);
            try
            {
                foreach (var synth in _queue.GetConsumingEnumerable())
                {
                    var (wav, text) = synth.GetAwaiter().GetResult();
                    Heard();
                    r.PlayChunk(wav, text);
                }
            }
            finally { r._speaking(false); }
        }

        /// <summary>XTTS: one sound device for the whole reply, each sentence streamed into it as it arrives, so sentence
        /// two is being made while sentence one plays and the reply plays without a gap between files.</summary>
        void StreamLoop()
        {
            r._speaking(true);
            var pcm = r.OpenPlayer(r._xtts!);
            try
            {
                var n = 0;
                foreach (var sentence in _sentences.GetConsumingEnumerable())
                {
                    if (pcm != null) r.SpeakStreamed(r._xtts!, pcm, sentence, Heard);
                    else { var wav = r.TryGenerateWav(sentence, ++n); Heard(); r.PlayChunk(wav, sentence); }
                }
                if (pcm != null && !pcm.Drain(r._hush)) r._log?.Invoke("Do not disturb: cut off mid-reply.");
            }
            finally
            {
                pcm?.Dispose();
                r._speaking(false);
            }
        }

        /// <summary>Flush the tail, close the queue, wait for the last chunk to finish playing.</summary>
        public async Task FinishAsync()
        {
            lock (_gate)
            {
                if (_silent && !NotForMe)
                {
                    if (ParseCommand(_buf.ToString()) is { } parsed) (Command, Tail) = parsed;
                    _buf.Clear();
                }
                else if (!_silent) EmitSentences(final: true);
            }
            _queue.CompleteAdding();
            _sentences.CompleteAdding();
            if (_player is { } p) await p;
        }
    }

    public void Dispose()
    {
        _brain.Dispose();
        _kokoro?.Dispose();
        _xtts?.Dispose();
        _sapi.Dispose();
        _oneAtATime.Dispose();
        _hush.Dispose();
    }
}
