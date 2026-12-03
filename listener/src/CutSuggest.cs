namespace Listener;

/// <summary>
/// Listener.exe suggest-cuts: where a clip that holds two voices changes from one to the other, for the labelling
/// window's Suggest cuts button. It slides a one-second window along the clip, has the home-trained candidate name
/// each window, and puts a cut wherever the name changes.
///
/// It suggests; it does not decide. Measured against clips cut by hand (23 with two or more voices, 31 cuts): with
/// both voices known to the candidate it put a cut within half a second of 27 of the 31, and suggested about one cut
/// too many per clip. A voice the candidate has never been taught cannot be told from the one beside it, and a turn
/// under a second is too short to print. As a flag for "this clip has two voices" the same test was too weak to use
/// (most flags were wrong), which is why this runs only on the clip it is asked about.
/// </summary>
public static class CutSuggest
{
    const int Rate = Transcriber.SampleRate;
    const int Window = Rate;            // a second: the shortest the describer prints
    const int Hop = Rate / 4;
    const double Quiet = 0.1;           // a window under a tenth of the loudest one's level says nothing of whose voice
    const float MinScore = 0.3f;        // a guess under this is no guess (in the test: the same cuts found, fewer spare)
    const double MinPart = 0.2;         // seconds: the labelling window keeps no part shorter
    const int MaxCuts = 31;             // as many as one split takes

    /// <summary>The cut times (seconds, in order) and the voices in the order heard. name: the candidate's top guess
    /// (lower case) and its confidence for a stretch of sound, or null when it has none.</summary>
    public static (List<double> Cuts, List<string> Voices) Find(float[] audio, Func<float[], (string Guess, float Score)?> name)
    {
        var cuts = new List<double>();
        var voices = new List<string>();
        var starts = new List<int>();
        for (var s = 0; s + Window <= audio.Length; s += Hop) starts.Add(s);
        if (starts.Count == 0) return (cuts, voices);
        var level = starts.Select(s =>
        {
            double e = 0;
            for (var i = s; i < s + Window; i++) e += audio[i] * audio[i];
            return Math.Sqrt(e / Window);
        }).ToList();
        var loudest = level.Max();
        (int Start, string Guess)? prev = null;
        for (var k = 0; k < starts.Count; k++)
        {
            if (level[k] < Quiet * loudest) continue;
            if (name(audio[starts[k]..(starts[k] + Window)]) is not { } g || g.Score < MinScore || g.Guess == "not speech") continue;
            if (prev is { } p && p.Guess != g.Guess && cuts.Count < MaxCuts)
            {
                // Between the middles of the last window of one voice and the first of the next.
                var at = ((p.Start + starts[k]) / 2.0 + Window / 2.0) / Rate;
                if (at >= MinPart && at <= (double)audio.Length / Rate - MinPart && (cuts.Count == 0 || at - cuts[^1] >= MinPart))
                    cuts.Add(at);
            }
            if (prev?.Guess != g.Guess) voices.Add(g.Guess);
            prev = (starts[k], g.Guess);
        }
        return (cuts, voices);
    }
}
