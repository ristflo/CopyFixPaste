namespace CopyFixPaste.Services.Statistics;

/// <summary>The chart's time scale.</summary>
internal enum StatisticsPeriod
{
    /// <summary>The last 30 days.</summary>
    Day,
    /// <summary>The last 26 weeks.</summary>
    Week,
    /// <summary>The last 24 months.</summary>
    Month,
    /// <summary>Every year since the first one with data.</summary>
    Year,
}

/// <summary>One bar of the chart: the days from <see cref="Start"/> to <see cref="End"/> (both included) added up.</summary>
internal sealed record PeriodBucket(DateOnly Start, DateOnly End, DayStats Totals);

/// <summary>Adds the daily totals up into the bars of a period. Pure, so the chart's data is tested without a window.</summary>
internal static class StatisticsPeriods
{
    public const int Days = 30, Weeks = 26, Months = 24;

    /// <summary>
    /// The bars of <paramref name="period"/>, oldest first, ending with the one that holds <paramref name="today"/>.
    /// Weeks start on <paramref name="firstDayOfWeek"/>. Bars without data are there with zero totals.
    /// </summary>
    public static List<PeriodBucket> Build(IReadOnlyDictionary<DateOnly, DayStats> days, StatisticsPeriod period, DateOnly today,
        DayOfWeek firstDayOfWeek)
    {
        var ranges = new List<(DateOnly Start, DateOnly End)>();
        switch (period)
        {
            case StatisticsPeriod.Day:
                for (int i = Days - 1; i >= 0; i--) ranges.Add((today.AddDays(-i), today.AddDays(-i)));
                break;
            case StatisticsPeriod.Week:
            {
                var thisWeek = today.AddDays(-(((int)today.DayOfWeek - (int)firstDayOfWeek + 7) % 7));
                for (int i = Weeks - 1; i >= 0; i--)
                {
                    var start = thisWeek.AddDays(-7 * i);
                    ranges.Add((start, start.AddDays(6)));
                }
                break;
            }
            case StatisticsPeriod.Month:
            {
                var thisMonth = new DateOnly(today.Year, today.Month, 1);
                for (int i = Months - 1; i >= 0; i--)
                {
                    var start = thisMonth.AddMonths(-i);
                    ranges.Add((start, start.AddMonths(1).AddDays(-1)));
                }
                break;
            }
            default:
            {
                int first = days.Where(d => !d.Value.IsEmpty).Select(d => d.Key.Year).DefaultIfEmpty(today.Year).Min();
                for (int year = Math.Min(first, today.Year); year <= today.Year; year++)
                    ranges.Add((new DateOnly(year, 1, 1), new DateOnly(year, 12, 31)));
                break;
            }
        }

        var buckets = ranges.Select(r => new PeriodBucket(r.Start, r.End, new DayStats())).ToList();
        foreach (var (date, stats) in days)
        {
            // The ranges are in order and don't overlap, so a binary search finds the bar of a day.
            int lo = 0, hi = buckets.Count - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                if (date < buckets[mid].Start) hi = mid - 1;
                else if (date > buckets[mid].End) lo = mid + 1;
                else
                {
                    buckets[mid].Totals.Add(stats);
                    break;
                }
            }
        }
        return buckets;
    }

    /// <summary>All bars added up, for the tiles above the chart.</summary>
    public static DayStats Sum(IEnumerable<PeriodBucket> buckets)
    {
        var total = new DayStats();
        foreach (var bucket in buckets) total.Add(bucket.Totals);
        return total;
    }
}
