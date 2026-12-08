using System.Text.Json;
using System.Text.Json.Serialization;
using CopyFixPaste.Core;

namespace CopyFixPaste.Services.Statistics;

/// <summary>
/// The totals of one day, or of several when the chart adds days up. Words and tokens count successful rewrites only;
/// a failure adds only to <see cref="Failures"/>.
/// </summary>
internal sealed class DayStats
{
    public long Rewrites { get; set; }
    public long Failures { get; set; }
    public long InputWords { get; set; }
    public long OutputWords { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    /// <summary>How many of the rewrites had no token count from the provider, so their tokens were estimated.</summary>
    public long TokensEstimated { get; set; }
    /// <summary>The provider time of the successful rewrites, for the average.</summary>
    public long TotalDurationMs { get; set; }

    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }

    public void Add(DayStats other)
    {
        Rewrites += other.Rewrites;
        Failures += other.Failures;
        InputWords += other.InputWords;
        OutputWords += other.OutputWords;
        InputTokens += other.InputTokens;
        OutputTokens += other.OutputTokens;
        TokensEstimated += other.TokensEstimated;
        TotalDurationMs += other.TotalDurationMs;
    }

    public DayStats Copy()
    {
        var copy = new DayStats();
        copy.Add(this);
        return copy;
    }

    /// <summary>The average provider time of a successful rewrite, or null without one.</summary>
    [JsonIgnore]
    public TimeSpan? AverageDuration => Rewrites > 0 ? TimeSpan.FromMilliseconds((double)TotalDurationMs / Rewrites) : null;

    [JsonIgnore]
    public bool IsEmpty => Rewrites == 0 && Failures == 0;
}

/// <summary>
/// The file <c>CopyFixPaste.stats.json</c>: the timing samples, always kept, and the daily totals, kept while statistics
/// are on. Neither holds any text. Unknown fields of a newer version survive in <see cref="Extra"/>.
/// </summary>
internal sealed class StatisticsFile
{
    public const int CurrentVersion = 1;

    public int Version { get; set; } = CurrentVersion;
    public List<TimingSample> Samples { get; set; } = [];
    /// <summary>By local date, "yyyy-MM-dd".</summary>
    public SortedDictionary<string, DayStats> Days { get; set; } = new(StringComparer.Ordinal);

    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }

    public static string DayKey(DateOnly date) => date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    public static bool TryParseDay(string key, out DateOnly date) =>
        DateOnly.TryParseExact(key, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out date);
}
