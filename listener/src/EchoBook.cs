namespace Listener;

/// <summary>
/// What the machine said lately, as heard straight from it (DesktopAudio), to tell a microphone clip that only repeats
/// it: the far end of a call, or a video, coming back through the speakers and the room. Matched as Responder.IsEcho
/// matches Claude's own voice: word pairs in order, so someone in the room who reuses a few of the words still counts as
/// a person. Thread-safe.
/// </summary>
public sealed class EchoBook(double keepSeconds)
{
    readonly Queue<(HashSet<string> Pairs, DateTime At)> _said = new();

    /// <summary>When the machine's own text last came in.</summary>
    public DateTime LastAt { get; private set; } = DateTime.MinValue;

    public void Add(string text)
    {
        lock (_said)
        {
            _said.Enqueue((Responder.Pairs(Responder.Words(text)).ToHashSet(), DateTime.Now));
            LastAt = DateTime.Now;
        }
    }

    /// <summary>The share of the heard text's word pairs the machine said in the last keepSeconds, or in
    /// <paramref name="unsaid"/> (what it is saying that has not come in yet: Transcriber.PeekAsync); null when the heard
    /// text is too short to tell (under three pairs) or the machine said nothing lately.</summary>
    public double? Share(string heard, string? unsaid = null)
    {
        var pairs = Responder.Pairs(Responder.Words(heard)).ToArray();
        if (pairs.Length < 3) return null;
        var saying = string.IsNullOrWhiteSpace(unsaid) ? null : Responder.Pairs(Responder.Words(unsaid)).ToHashSet();
        lock (_said)
        {
            while (_said.Count > 0 && (DateTime.Now - _said.Peek().At).TotalSeconds > keepSeconds) _said.Dequeue();
            if (_said.Count == 0 && saying == null) return null;
            return pairs.Count(p => saying?.Contains(p) == true || _said.Any(s => s.Pairs.Contains(p))) / (double)pairs.Length;
        }
    }
}
