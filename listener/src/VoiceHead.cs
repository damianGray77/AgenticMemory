namespace Listener;

/// <summary>
/// A trained candidate (home-trained, and the speech gate): one softmax layer over the home-built voiceprint, trained on
/// every identified clip. Each owner with at least <see cref="MinClips"/> printed clips is a class, Not speech and Other
/// included; Split and Unclear never are. Every class is weighted equally, so the most-labelled voice does not drown the
/// rest. It learns which parts of the voiceprint tell these voices apart in this room, where running averages weigh
/// every part the same. First built over WeSpeaker's print (wespeaker-trained, retired 2026-11-29): on the labels of
/// 2026-11-28 it got 84% of voice clips right against 72% for the averages.
/// Trained in a second or two on a few thousand clips, with no library: plain gradient descent, deterministic.
/// </summary>
public sealed class VoiceHead
{
    public const int MinClips = 5;
    const int Passes = 600;
    const float Step = 4f;
    const float Decay = 1e-4f;

    sealed record Weights(string[] Classes, int Dim, float[] W, float[] B, int Clips);

    volatile Weights? _weights;

    /// <summary>The classes it chooses between (none until trained).</summary>
    public IReadOnlyList<string> Classes => _weights?.Classes ?? [];

    /// <summary>The likeliest class for this unit voiceprint and its probability, or null when untrained.</summary>
    public (string Name, float Score)? Guess(float[] print)
    {
        var w = _weights;
        if (w == null || print.Length != w.Dim) return null;
        var k = w.Classes.Length;
        var z = new float[k];
        Logits(w.W, w.B, k, w.Dim, print, z);
        var best = 0;
        for (var c = 1; c < k; c++) if (z[c] > z[best]) best = c;
        var sum = 0.0;
        for (var c = 0; c < k; c++) sum += Math.Exp(z[c] - z[best]);
        return (w.Classes[best], (float)(1 / sum));
    }

    /// <summary>This class's probability for this unit voiceprint (class names ignore case), or null when untrained or
    /// the class is not one of its own.</summary>
    public float? ScoreFor(float[] print, string name)
    {
        var w = _weights;
        if (w == null || print.Length != w.Dim) return null;
        var at = Array.FindIndex(w.Classes, c => c.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (at < 0) return null;
        var k = w.Classes.Length;
        var z = new float[k];
        Logits(w.W, w.B, k, w.Dim, print, z);
        var max = z.Max();
        var sum = 0.0;
        for (var c = 0; c < k; c++) sum += Math.Exp(z[c] - max);
        return (float)(Math.Exp(z[at] - max) / sum);
    }

    /// <summary>
    /// Trains on these labelled unit voiceprints (owner names merged ignoring case, the first spelling kept) and swaps
    /// the new weights in. Returns false, keeping the old weights, when fewer than two classes have MinClips clips.
    /// </summary>
    public bool Train(IReadOnlyList<(string Owner, float[] Print)> labelled)
    {
        var dim = labelled.Count > 0 ? labelled[0].Print.Length : 0;
        var spelling = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (owner, print) in labelled)
        {
            if (print.Length != dim) continue;
            spelling.TryAdd(owner, owner);
            counts[owner] = counts.GetValueOrDefault(owner) + 1;
        }
        var classes = counts.Where(kv => kv.Value >= MinClips).Select(kv => spelling[kv.Key]).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray();
        if (classes.Length < 2) return false;
        var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var c = 0; c < classes.Length; c++) index[classes[c]] = c;
        var xs = new List<float[]>();
        var ys = new List<int>();
        foreach (var (owner, print) in labelled)
            if (print.Length == dim && index.TryGetValue(owner, out var c)) { xs.Add(print); ys.Add(c); }

        int k = classes.Length, n = xs.Count;
        var classWeight = new float[k];
        for (var c = 0; c < k; c++) classWeight[c] = (float)n / (k * ys.Count(y => y == c));
        var w = new float[k * dim];
        var b = new float[k];
        var gw = new float[k * dim];
        var gb = new float[k];
        var z = new float[k];
        for (var pass = 0; pass < Passes; pass++)
        {
            Array.Clear(gw);
            Array.Clear(gb);
            for (var i = 0; i < n; i++)
            {
                var x = xs[i];
                Logits(w, b, k, dim, x, z);
                var max = z.Max();
                var sum = 0f;
                for (var c = 0; c < k; c++) { z[c] = MathF.Exp(z[c] - max); sum += z[c]; }
                for (var c = 0; c < k; c++)
                {
                    var g = classWeight[ys[i]] * (z[c] / sum - (c == ys[i] ? 1 : 0));
                    gb[c] += g;
                    var row = c * dim;
                    for (var j = 0; j < dim; j++) gw[row + j] += g * x[j];
                }
            }
            for (var c = 0; c < k; c++) b[c] -= Step * gb[c] / n;
            for (var j = 0; j < w.Length; j++) w[j] -= Step * (gw[j] / n + Decay * w[j]);
        }
        _weights = new Weights(classes, dim, w, b, n);
        return true;
    }

    static void Logits(float[] w, float[] b, int k, int dim, float[] x, float[] z)
    {
        for (var c = 0; c < k; c++)
        {
            var s = b[c];
            var row = c * dim;
            for (var j = 0; j < dim; j++) s += w[row + j] * x[j];
            z[c] = s;
        }
    }
}
