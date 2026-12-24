using System.Globalization;
using CopyFixPaste.Services.Statistics;

namespace CopyFixPaste.Tests;

public class StatisticsPeriodsTests
{
    private static readonly DateOnly Today = new(2026, 12, 8); // a Tuesday
    private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-GB");

    private static Dictionary<DateOnly, DayStats> Days(params (DateOnly Day, long Rewrites)[] days) =>
        days.ToDictionary(d => d.Day, d => new DayStats { Rewrites = d.Rewrites, InputWords = 10 * d.Rewrites });

    [Fact]
    public void Day_has_the_last_30_days_ending_today()
    {
        var buckets = StatisticsPeriods.Build(Days((Today, 2), (Today.AddDays(-29), 1), (Today.AddDays(-30), 9)), StatisticsPeriod.Day,
            Today, DayOfWeek.Monday);

        Assert.Equal(30, buckets.Count);
        Assert.Equal(Today.AddDays(-29), buckets[0].Start);
        Assert.Equal(Today, buckets[^1].End);
        Assert.Equal(1, buckets[0].Totals.Rewrites);
        Assert.Equal(2, buckets[^1].Totals.Rewrites);
        Assert.Equal(3, StatisticsPeriods.Sum(buckets).Rewrites); // the day before the range is left out
    }

    [Theory]
    [InlineData(DayOfWeek.Monday, 7)]
    [InlineData(DayOfWeek.Sunday, 6)]
    public void Weeks_start_on_the_culture_s_first_day(DayOfWeek first, int day)
    {
        var buckets = StatisticsPeriods.Build(Days(), StatisticsPeriod.Week, Today, first);

        Assert.Equal(26, buckets.Count);
        Assert.Equal(new DateOnly(2026, 12, day), buckets[^1].Start);
        Assert.Equal(first, buckets[0].Start.DayOfWeek);
        Assert.All(buckets, b => Assert.Equal(6, b.End.DayNumber - b.Start.DayNumber));
    }

    [Fact]
    public void Months_cover_24_whole_months()
    {
        var buckets = StatisticsPeriods.Build(Days((new DateOnly(2025, 1, 31), 4), (new DateOnly(2026, 12, 1), 1)), StatisticsPeriod.Month,
            Today, DayOfWeek.Monday);

        Assert.Equal(24, buckets.Count);
        Assert.Equal(new DateOnly(2025, 1, 1), buckets[0].Start);
        Assert.Equal(new DateOnly(2025, 1, 31), buckets[0].End);
        Assert.Equal(4, buckets[0].Totals.Rewrites);
        Assert.Equal(new DateOnly(2026, 12, 31), buckets[^1].End);
    }

    [Fact]
    public void Years_go_back_to_the_first_year_with_data()
    {
        var buckets = StatisticsPeriods.Build(Days((new DateOnly(2024, 6, 1), 3), (Today, 1)), StatisticsPeriod.Year, Today, DayOfWeek.Monday);

        Assert.Equal([2024, 2025, 2026], buckets.Select(b => b.Start.Year));
        Assert.Equal([3L, 0, 1], buckets.Select(b => b.Totals.Rewrites));
        Assert.Single(StatisticsPeriods.Build(Days(), StatisticsPeriod.Year, Today, DayOfWeek.Monday));
    }

    [Theory]
    [InlineData(999, "999")]
    [InlineData(1284, "1,284")]
    [InlineData(9999, "9,999")]
    [InlineData(12_900, "12.9K")]
    [InlineData(250_000, "250K")]
    [InlineData(4_200_000, "4.2M")]
    public void Compact_numbers(double value, string expected) => Assert.Equal(expected, StatisticsText.Compact(value, English));

    [Fact]
    public void Durations_and_tokens_read_well()
    {
        Assert.Equal("3.2 s", StatisticsText.Duration(TimeSpan.FromSeconds(3.2), English));
        Assert.Equal("45 s", StatisticsText.Duration(TimeSpan.FromSeconds(45.2), English));
        Assert.Equal("2 min 5 s", StatisticsText.Duration(TimeSpan.FromSeconds(125), English));
        Assert.Equal("–", StatisticsText.Duration(null, English));

        Assert.Equal("12.9K / 900", StatisticsText.Tokens(new DayStats { InputTokens = 12_900, OutputTokens = 900 }, English));
        Assert.Equal("≈12.9K / 900", StatisticsText.Tokens(new DayStats { InputTokens = 12_900, OutputTokens = 900, TokensEstimated = 1 }, English));
    }

    [Fact]
    public void The_metric_picks_the_value_of_a_bar()
    {
        var stats = new DayStats { Rewrites = 2, InputWords = 30, InputTokens = 50, OutputTokens = 40 };
        Assert.Equal(2, StatisticsText.Value(stats, StatisticsMetric.Rewrites));
        Assert.Equal(30, StatisticsText.Value(stats, StatisticsMetric.Words));
        Assert.Equal(90, StatisticsText.Value(stats, StatisticsMetric.Tokens));
    }

    [Fact]
    public void Axis_labels_are_sparse_and_end_at_the_newest_bar()
    {
        var labelled = Enumerable.Range(0, 30).Where(i => StatisticsText.IsLabelled(StatisticsPeriod.Day, i, 30)).ToList();
        Assert.Equal([1, 8, 15, 22, 29], labelled);
        Assert.All(Enumerable.Range(0, 3), i => Assert.True(StatisticsText.IsLabelled(StatisticsPeriod.Year, i, 3)));

        var bucket = new PeriodBucket(Today, Today, new DayStats());
        Assert.Equal("8 Dec", StatisticsText.AxisLabel(bucket, StatisticsPeriod.Day, English));
        Assert.Equal("Dec 8", StatisticsText.AxisLabel(bucket, StatisticsPeriod.Day, CultureInfo.GetCultureInfo("en-US")));
        Assert.Equal("Dec 2026", StatisticsText.AxisLabel(bucket, StatisticsPeriod.Month, English));
        Assert.Equal("2026", StatisticsText.AxisLabel(bucket, StatisticsPeriod.Year, English));
    }

    [Fact]
    public void A_bar_s_details_name_its_period_and_every_count()
    {
        var stats = new DayStats
        {
            Rewrites = 3, Failures = 1, InputWords = 1200, OutputWords = 1100, InputTokens = 2000, OutputTokens = 1900,
            TokensEstimated = 1, TotalDurationMs = 9600,
        };
        var details = StatisticsText.Details(new PeriodBucket(Today, Today, stats), StatisticsPeriod.Day, English);

        Assert.Equal(
            Today.ToString("D", English) + Environment.NewLine +
            "3 rewrites, 1 failed" + Environment.NewLine +
            "Words: 1,200 in · 1,100 out" + Environment.NewLine +
            "Tokens: ≈2,000 in · ≈1,900 out" + Environment.NewLine +
            "Average time: 3.2 s", details);

        var empty = StatisticsText.Details(new PeriodBucket(Today, Today.AddDays(6), new DayStats()), StatisticsPeriod.Week, English);
        Assert.Equal($"Week of {Today.ToString("D", English)}{Environment.NewLine}No rewrites", empty);
    }
}
