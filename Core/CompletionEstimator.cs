using CopyFixPaste.Configuration;

namespace CopyFixPaste.Core;

/// <summary>
/// How long one provider call took, kept for the completion estimate whether or not statistics are on. It holds no
/// text and no word counts: only the setup, the lengths and the time.
/// </summary>
internal sealed record TimingSample(DateTimeOffset At, string Provider, string Model, ThinkingLevel Thinking, int InputChars,
    int OutputChars, long DurationMs, bool Ok);

/// <summary>
/// Estimates how long a rewrite will take from the timing samples of earlier ones, for the progress bar. Pure: the
/// samples come in, a duration comes out.
/// </summary>
internal static class CompletionEstimator
{
    /// <summary>At most this many of the newest successful samples of one setup are used.</summary>
    public const int MaxSamples = 50;

    /// <summary>Below this many samples there are too few to fit a rate; the durations are scaled by length instead.</summary>
    public const int MinSamplesForFit = 5;

    private static readonly TimeSpan Shortest = TimeSpan.FromSeconds(0.5);
    private static readonly TimeSpan Longest = TimeSpan.FromMinutes(10);

    /// <summary>Lengths closer than this are not used for a slope: their difference is mostly noise.</summary>
    private const int MinLengthDifference = 50;

    /// <summary>The built-in model of a provider kind: a fixed overhead plus a time per character of text.</summary>
    internal readonly record struct Model(double OverheadMs, double MsPerChar)
    {
        public double Predict(int chars) => OverheadMs + MsPerChar * chars;
    }

    public static Model Default(string provider) => provider switch
    {
        ProviderIds.Local => new(3000, 2),
        ProviderIds.Anthropic => new(3000, 3),
        ProviderIds.Gemini => new(3000, 3),
        ProviderIds.ClaudeCli => new(8000, 3),
        ProviderIds.AntigravityCli => new(15000, 3),
        _ => new(3000, 3),
    };

    /// <summary>A model that thinks takes longer. Samples of another level are scaled by the ratio of the factors.</summary>
    public static double ThinkingFactor(ThinkingLevel thinking) => thinking switch
    {
        ThinkingLevel.Low => 1.25,
        ThinkingLevel.Medium => 1.5,
        ThinkingLevel.High => 2,
        _ => 1,
    };

    /// <summary>
    /// The expected duration of a rewrite of <paramref name="inputChars"/> characters with <paramref name="setup"/>.
    /// It uses the newest successful samples of the same provider, model and thinking level; failing that, of the same
    /// provider and model at any level; then of the same provider; and finally the built-in default. Samples of
    /// another thinking level are scaled to this one.
    /// </summary>
    public static TimeSpan Estimate(IEnumerable<TimingSample> samples, RewriteSetup setup, int inputChars)
    {
        var ok = samples.Where(s => s.Ok && s.Provider == setup.Provider && s.DurationMs > 0).ToList();
        var model = setup.Model;
        var chosen = Newest(ok.Where(s => s.Model == model && s.Thinking == setup.Thinking));
        if (chosen.Count == 0) chosen = Newest(ok.Where(s => s.Model == model));
        if (chosen.Count == 0) chosen = Newest(ok);

        double target = ThinkingFactor(setup.Thinking);
        double ms;
        if (chosen.Count == 0)
        {
            ms = Default(setup.Provider).Predict(inputChars) * target;
        }
        else
        {
            // Every sample at the level asked for.
            var points = chosen.Select(s => (Chars: s.InputChars, Ms: s.DurationMs * target / ThinkingFactor(s.Thinking))).ToList();
            ms = points.Count >= MinSamplesForFit && Fit(points) is { } fitted
                ? fitted.Predict(inputChars)
                : ScaledMedian(points, Default(setup.Provider), inputChars);
        }

        var estimate = TimeSpan.FromMilliseconds(ms);
        return estimate < Shortest ? Shortest : estimate > Longest ? Longest : estimate;
    }

    private static List<TimingSample> Newest(IEnumerable<TimingSample> samples) =>
        samples.OrderByDescending(s => s.At).Take(MaxSamples).ToList();

    /// <summary>
    /// A robust line through the points: the median of the slopes between every pair of different lengths (the
    /// Theil–Sen estimator), then the median of what is left for the overhead. One slow outlier moves neither.
    /// Null when the lengths are too alike to give a slope.
    /// </summary>
    internal static Model? Fit(IReadOnlyList<(int Chars, double Ms)> points)
    {
        var slopes = new List<double>();
        for (int i = 0; i < points.Count; i++)
        {
            for (int j = i + 1; j < points.Count; j++)
            {
                int dx = points[j].Chars - points[i].Chars;
                if (Math.Abs(dx) >= MinLengthDifference) slopes.Add((points[j].Ms - points[i].Ms) / dx);
            }
        }
        if (slopes.Count == 0) return null;

        double rate = Math.Max(0, Median(slopes));
        double overhead = Math.Max(0, Median(points.Select(p => p.Ms - rate * p.Chars).ToList()));
        return new Model(overhead, rate);
    }

    /// <summary>
    /// With few samples: each duration scaled to the new length by the ratio the provider's default model gives for
    /// the two lengths, then the median of those.
    /// </summary>
    private static double ScaledMedian(IReadOnlyList<(int Chars, double Ms)> points, Model shape, int inputChars) =>
        Median(points.Select(p => p.Ms * shape.Predict(inputChars) / shape.Predict(p.Chars)).ToList());

    private static double Median(List<double> values)
    {
        values.Sort();
        int middle = values.Count / 2;
        return values.Count % 2 == 1 ? values[middle] : (values[middle - 1] + values[middle]) / 2;
    }

    /// <summary>
    /// How full the progress bar is after <paramref name="elapsed"/>: linear to 90 % at the estimate, then towards 99 %
    /// without reaching it, so a slow rewrite still moves a little and never looks finished before it is.
    /// </summary>
    public static double Progress(TimeSpan elapsed, TimeSpan estimate)
    {
        double eta = Math.Max(estimate.TotalMilliseconds, 1);
        double t = Math.Max(elapsed.TotalMilliseconds, 0);
        return t <= eta ? 0.9 * t / eta : 0.99 - 0.09 * Math.Exp(-(t - eta) / eta);
    }
}
