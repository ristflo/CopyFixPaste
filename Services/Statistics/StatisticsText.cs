using System.Globalization;
using System.Text;

namespace CopyFixPaste.Services.Statistics;

/// <summary>What the chart can show per bar.</summary>
internal enum StatisticsMetric
{
    Rewrites,
    /// <summary>The words of the texts that were rewritten.</summary>
    Words,
    /// <summary>Input and output tokens together, as they are billed.</summary>
    Tokens,
}

/// <summary>The numbers and labels of the Statistics tab, in the user's culture. Pure, so they are tested without a window.</summary>
internal static class StatisticsText
{
    /// <summary>Marks a value that holds estimated tokens.</summary>
    public const string Approximately = "≈";

    public static double Value(DayStats stats, StatisticsMetric metric) => metric switch
    {
        StatisticsMetric.Words => stats.InputWords,
        StatisticsMetric.Tokens => stats.InputTokens + stats.OutputTokens,
        _ => stats.Rewrites,
    };

    /// <summary>In full below 10,000, then compact: 1,284 · 12.9K · 4.2M.</summary>
    public static string Compact(double value, CultureInfo culture)
    {
        double abs = Math.Abs(value);
        if (abs < 10_000) return value.ToString("N0", culture);
        if (abs < 1_000_000) return (value / 1_000).ToString(abs < 100_000 ? "0.#" : "0", culture) + "K";
        if (abs < 1_000_000_000) return (value / 1_000_000).ToString(abs < 100_000_000 ? "0.#" : "0", culture) + "M";
        return (value / 1_000_000_000).ToString("0.#", culture) + "B";
    }

    /// <summary>"3.2 s", "45 s", "2 min 5 s", or a dash when there is nothing to average.</summary>
    public static string Duration(TimeSpan? duration, CultureInfo culture)
    {
        if (duration is not { } d) return "–";
        if (d.TotalSeconds < 10) return d.TotalSeconds.ToString("0.0", culture) + " s";
        if (d.TotalSeconds < 60) return Math.Round(d.TotalSeconds).ToString("0", culture) + " s";
        int seconds = (int)Math.Round(d.TotalSeconds);
        return $"{seconds / 60} min {seconds % 60} s";
    }

    /// <summary>"12.9K / 11.2K", with ≈ in front when some of the counts are estimates.</summary>
    public static string Tokens(DayStats stats, CultureInfo culture) =>
        (stats.TokensEstimated > 0 ? Approximately : "") + $"{Compact(stats.InputTokens, culture)} / {Compact(stats.OutputTokens, culture)}";

    /// <summary>The range the tiles add up, as the period switch shows it.</summary>
    public static string Range(StatisticsPeriod period) => period switch
    {
        StatisticsPeriod.Day => $"Last {StatisticsPeriods.Days} days",
        StatisticsPeriod.Week => $"Last {StatisticsPeriods.Weeks} weeks",
        StatisticsPeriod.Month => $"Last {StatisticsPeriods.Months} months",
        _ => "All years",
    };

    /// <summary>
    /// Whether bar <paramref name="index"/> of <paramref name="count"/> gets an axis label: every 7th day, 4th week and
    /// 3rd month counted back from the newest, and every year, so the labels never crowd.
    /// </summary>
    public static bool IsLabelled(StatisticsPeriod period, int index, int count)
    {
        int every = period switch
        {
            StatisticsPeriod.Day => 7,
            StatisticsPeriod.Week => 4,
            StatisticsPeriod.Month => 3,
            _ => 1,
        };
        return (count - 1 - index) % every == 0;
    }

    /// <summary>The axis label of a bar: "8 Dec" (or "Dec 8", as the culture orders it), "Dec 2026" or "2026".</summary>
    public static string AxisLabel(PeriodBucket bucket, StatisticsPeriod period, CultureInfo culture) => period switch
    {
        StatisticsPeriod.Day or StatisticsPeriod.Week => ShortDate(bucket.Start, culture),
        StatisticsPeriod.Month => bucket.Start.ToString("MMM yyyy", culture),
        _ => bucket.Start.ToString("yyyy", culture),
    };

    /// <summary>The tooltip of a bar: its period, then every count of it.</summary>
    public static string Details(PeriodBucket bucket, StatisticsPeriod period, CultureInfo culture)
    {
        var text = new StringBuilder();
        text.AppendLine(period switch
        {
            StatisticsPeriod.Day => bucket.Start.ToString("D", culture),
            StatisticsPeriod.Week => $"Week of {bucket.Start.ToString("D", culture)}",
            StatisticsPeriod.Month => bucket.Start.ToString("Y", culture),
            _ => bucket.Start.ToString("yyyy", culture),
        });

        var s = bucket.Totals;
        if (s.IsEmpty)
        {
            text.Append("No rewrites");
            return text.ToString();
        }

        text.Append(Count(s.Rewrites, "rewrite", culture));
        if (s.Failures > 0) text.Append(culture, $", {s.Failures.ToString("N0", culture)} failed");
        if (s.Rewrites > 0)
        {
            string approx = s.TokensEstimated > 0 ? Approximately : "";
            text.AppendLine();
            text.AppendLine(culture, $"Words: {s.InputWords.ToString("N0", culture)} in · {s.OutputWords.ToString("N0", culture)} out");
            text.AppendLine(culture, $"Tokens: {approx}{s.InputTokens.ToString("N0", culture)} in · {approx}{s.OutputTokens.ToString("N0", culture)} out");
            text.Append(culture, $"Average time: {Duration(s.AverageDuration, culture)}");
        }
        return text.ToString();
    }

    private static string Count(long n, string noun, CultureInfo culture) => $"{n.ToString("N0", culture)} {noun}{(n == 1 ? "" : "s")}";

    /// <summary>Day and abbreviated month in the culture's order.</summary>
    private static string ShortDate(DateOnly date, CultureInfo culture)
    {
        var pattern = culture.DateTimeFormat.MonthDayPattern;
        int day = pattern.IndexOf('d', StringComparison.Ordinal), month = pattern.IndexOf('M', StringComparison.Ordinal);
        return date.ToString(day >= 0 && month >= 0 && day < month ? "d MMM" : "MMM d", culture);
    }
}
