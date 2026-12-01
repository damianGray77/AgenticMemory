namespace Listener;

/// <summary>
/// Who spoke a transcribed clip, and whether it may reach the responder: every rule that names a voice, in the order they
/// run. It only decides. It reads no clock, database or log, so the daemon (Program.cs Heard) and the replay
/// (Listener.exe voice-check) run the same rules on the same inputs. The one thing it keeps is the last voice it named,
/// for continuity.
///
/// The order matters:
/// 1. The home-trained candidate's tag: a person, "not speech", or "other" under SpeakerTrainedBar.
/// 2. Echo: Claude's own recent words coming back through the mic are Claude, whatever the voiceprint says.
/// 3. Self: in the speaking window, a voice the candidate cannot place is Claude's own through the speakers.
/// 4. Not self: outside the window, a voice it calls Claude is a recording or a narrator that sounds like it.
/// 5. Stick: a fragment that missed the bar but sounds like the voice just named inherits that name.
/// 6. Owner gate: only the owner's voice (or a clip the candidate was unsure of but leaned towards the owner) reaches
///    the responder, once the candidate can name voices.
/// 7. The machine: what the machine played (desktop audio) never reaches the responder, whoever it names.
/// Both streams run these rules, each on its own instance (continuity follows one stream). Desktop audio has no Claude
/// in it (the loopback leaves the listener out), so its clips come with ClaudeQuiet null and Echo false: rules 2 and 3
/// never fire on it, and rule 4 turns a voice the candidate calls Claude into "other".
/// </summary>
public sealed class WhoSpoke
{
    /// <summary>Which rule settled the name.</summary>
    public enum Reason { Unnamed, Named, Echo, Self, NotSelf, Stick }

    /// <summary>
    /// One clip as the rules see it. Tag: the home-trained candidate's call (ClipStore.NameTag; null when it cannot name
    /// voices yet or the clip is under a second). ClaudeQuiet: seconds since Claude's voice last stopped (0 while it
    /// speaks, null when it has not spoken). Echo: the text matched Claude's own words of the last 30 s
    /// (Responder.IsEcho). Naming: the candidate has been trained (ClipStore.Naming), which arms the owner gate.
    /// Machine: heard straight from the machine (desktop audio), not through the mic.
    /// </summary>
    public readonly record struct Clip(float[]? Print, (string Name, float Score, string Guess)? Tag, double Seconds, DateTime At,
        double? ClaudeQuiet, bool Echo, bool Naming, bool Machine = false);

    /// <summary>The call: the speaker (null when unnamed), the candidate's score, the rule that settled it, and whether the
    /// clip may go on to the addressee and responder.</summary>
    public readonly record struct Verdict(string? Speaker, float Score, Reason Why, bool MayAnswer)
    {
        /// <summary>The log tag's suffix: which rule changed the candidate's call, if one did.</summary>
        public string Note => Why switch
        {
            Reason.Stick => " stick",
            Reason.Self => " self",
            Reason.Echo => " echo",
            Reason.NotSelf => " not self",
            _ => "",
        };
    }

    const string Claude = "claude", Other = "other", NotSpeech = "not speech";

    readonly string _owner;
    readonly float _trainedBar;
    readonly bool _stickEnabled;
    readonly double _stickSeconds;
    readonly float _stickCosine;
    readonly bool _requireKnown;

    // Voice continuity: the last named voice's print, chained on the newest one so slow drift (mic distance) is followed.
    float[]? _lastPrint;
    string? _lastVoice;
    DateTime _lastVoiceAt = DateTime.MinValue;

    /// <param name="owner">The owner's voice class, lower case: the one voice that wakes the responder.</param>
    public WhoSpoke(string owner, float trainedBar, bool stickEnabled, double stickSeconds, float stickCosine, bool requireKnown)
    {
        _owner = owner.ToLowerInvariant();
        _trainedBar = trainedBar;
        _stickEnabled = stickEnabled;
        _stickSeconds = stickSeconds;
        _stickCosine = stickCosine;
        _requireKnown = requireKnown;
    }

    /// <summary>
    /// The speaking window: Claude is speaking, or stopped less than 4 s plus this clip's length ago. The echo tail counts
    /// from when the speech was HEARD, not from when its transcription finished: a 6 s utterance can finish transcribing
    /// 4+ s after its last sound, so the window has to reach back at least its own length (measured: Claude's own 6.3 s
    /// question came back as the owner at 0.83).
    /// </summary>
    public static bool InWindow(double? claudeQuiet, double seconds) => claudeQuiet is { } q && q < 4 + seconds;

    /// <summary>Names one clip and remembers it for continuity. Clips are decided in the order they were heard.</summary>
    public Verdict Decide(Clip clip)
    {
        string? speaker = null;
        var score = 0f;
        var why = Reason.Unnamed;
        var unsure = false;      // the candidate's guess was under its bar: tagged "other", but it has not said this is anyone else
        string? guess = null;    // its top guess, under the bar or not
        if (clip.Tag is { } tag)
        {
            (speaker, score, guess) = (tag.Name, tag.Score, tag.Guess);
            unsure = score < _trainedBar;
            why = Reason.Named;
        }

        // Claude's own voice is the daemon's to know, not the voiceprint's: only the responder speaks it, so it is Claude
        // while the TTS plays (and a breath after, for the echo tail) and never otherwise. No voiceprint could tell: the
        // retired WeSpeaker fingerprint of Claude's voice called 158 labelled clips claude and every one was Other, and the
        // home-trained Claude class (a handful of clips) took a documentary narrator for Claude.
        var selfTalk = InWindow(clip.ClaudeQuiet, clip.Seconds);
        if (speaker != Claude && clip.Echo) { speaker = Claude; why = Reason.Echo; }
        // A real barge-in survives the self rule: a person it names at its bar keeps the name, and so does an unsure clip
        // it leaned towards the owner (the owner gate below lets that through).
        else if (selfTalk && speaker == Other && guess != _owner) { speaker = Claude; why = Reason.Self; }
        else if (!selfTalk && speaker == Claude) { speaker = Other; why = Reason.NotSelf; }

        // Voice continuity: each fragment is judged in isolation, and far-field fragments straddle the bar at random (a
        // monologue read as owner/other/owner). Only ever upgrades "other" to a known name; a genuinely new voice won't
        // match the last print.
        if (_stickEnabled && speaker == Other && clip.Print != null
            && _lastPrint != null && _lastVoice is not (null or Other or NotSpeech)
            // Continuity follows the speaking window: while the TTS plays (or just did), chain claude onto claude, never
            // hand an echo to a person. Once the window closes, never upgrade anything to claude, or a real "Claude, do X"
            // gets eaten as self-speech.
            && selfTalk == (_lastVoice == Claude)
            // The candidate's own top guess must be that voice too: under its bar it is unsure, not silent, and a clip it
            // leaned towards someone else (the game, a second person) or confidently called Other must not become the
            // last voice just by sounding near it (measured after 2026-11-28 10:16: 11 of 50 such upgrades went against
            // the candidate's guess, 4 of them League of Legends turned into the owner).
            && guess == _lastVoice
            && (clip.At - _lastVoiceAt).TotalSeconds <= _stickSeconds
            && ClipStore.Cosine(clip.Print, _lastPrint) >= _stickCosine)
        {
            speaker = _lastVoice;
            why = Reason.Stick;
        }

        if (clip.Print != null && speaker is not (null or NotSpeech))
        {
            _lastPrint = clip.Print;
            _lastVoice = speaker;
            _lastVoiceAt = clip.At;
        }

        // Claude's own voice and clips with no voice in them are never answered.
        var mayAnswer = speaker is not (Claude or NotSpeech);
        // Only the owner's voice wakes the responder: an unknown one (a video, an audiobook) never does, and nor does
        // anyone else the candidate has learned to name. Until it has been trained, every voice is allowed so the
        // responder works out of the box (unnamed speech, under 1 s, is still judged). When the candidate was only
        // unsure but leaned towards the owner (on held-out clips 6 of 14 such were his, the rest not speech), the gate
        // lets it through: the tag stays "other", and the addressee still judges it.
        var ownerLeaning = unsure && why != Reason.Stick && guess == _owner;
        if (mayAnswer && speaker is not null && speaker != _owner && !ownerLeaning && _requireKnown && clip.Naming)
            mayAnswer = false;
        // What the machine plays is heard, never answered: a video saying "Claude" is not talking to Claude, and the far
        // end of a call is talking to the owner.
        if (clip.Machine) mayAnswer = false;
        return new Verdict(speaker, score, why, mayAnswer);
    }

    /// <summary>
    /// Why a transcription is not speech from its text alone, or null when it may be speech: a whole utterance that is
    /// one of the stock phrases the speech model makes of noise (HallucinationFilter; never a phrase inside real speech),
    /// or a repetition loop (greedy decoding can lock into "the family, the family, ..." on junk audio; real speech
    /// reuses words, it doesn't reuse ONLY them: many words drawn from a tiny vocabulary is the loop's signature).
    /// </summary>
    public static string? NoiseText(string text, IEnumerable<string> hallucinations)
    {
        var bare = text.Trim().Trim('.', ',', '!', '?', ' ').ToLowerInvariant();
        if (hallucinations.Any(h => string.Equals(h, bare, StringComparison.OrdinalIgnoreCase))) return "likely hallucination";
        var words = bare.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries);
        var distinct = words.Distinct().Count();
        return words.Length >= 12 && distinct <= words.Length / 4 ? $"repetition loop, {words.Length} words, {distinct} distinct" : null;
    }
}
