using System.Globalization;
using System.Windows;
using CopyFixPaste.Services;
using CopyFixPaste.Services.Statistics;

namespace CopyFixPaste;

// The Statistics tab: the totals tiles and the chart. Nothing here is built or read until the tab is first shown; the
// file is then read in the background.
internal partial class SettingsWindow
{
    private StatisticsChart? _chart;

    /// <summary>The daily totals as read when the tab was shown; null until then.</summary>
    private Dictionary<DateOnly, DayStats>? _statisticsDays;

    private StatisticsPeriod SelectedPeriod =>
        rdoPeriodWeek.IsChecked == true ? StatisticsPeriod.Week
        : rdoPeriodMonth.IsChecked == true ? StatisticsPeriod.Month
        : rdoPeriodYear.IsChecked == true ? StatisticsPeriod.Year
        : StatisticsPeriod.Day;

    private StatisticsMetric SelectedMetric =>
        Enum.TryParse<StatisticsMetric>(SelectedTag(cmbChartMetric), out var metric) ? metric : StatisticsMetric.Rewrites;

    /// <summary>Creates the chart on the first visit and reads the totals afresh on every visit.</summary>
    private async Task ShowStatisticsAsync()
    {
        if (_chart is null)
        {
            _chart = new StatisticsChart();
            statisticsHost.Children.Add(_chart);
        }

        try
        {
            if (_ctx.Statistics is { } store)
            {
                await store.LoadAsync();
                _statisticsDays = store.Totals();
            }
            else
            {
                _statisticsDays = [];
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Error("statistics", ex);
            _statisticsDays = [];
        }
        btnResetStatistics.IsEnabled = _ctx.Statistics is not null;
        RefreshStatistics();
    }

    private void StatisticsView_Changed(object sender, RoutedEventArgs e) => RefreshStatistics();

    /// <summary>Fills the tiles and the chart for the chosen period and measure.</summary>
    private void RefreshStatistics()
    {
        if (_statisticsDays is null || _chart is null) return; // the tab was not shown yet

        var culture = CultureInfo.CurrentCulture;
        var period = SelectedPeriod;
        var metric = SelectedMetric;
        var today = DateOnly.FromDateTime(_ctx.Time.GetLocalNow().DateTime);
        var buckets = StatisticsPeriods.Build(_statisticsDays, period, today, culture.DateTimeFormat.FirstDayOfWeek);

        var total = StatisticsPeriods.Sum(buckets);
        txtStatisticsRange.Text = StatisticsText.Range(period);
        tileRewrites.Text = StatisticsText.Compact(total.Rewrites, culture);
        tileInputWords.Text = StatisticsText.Compact(total.InputWords, culture);
        tileOutputWords.Text = StatisticsText.Compact(total.OutputWords, culture);
        tileTokens.Text = StatisticsText.Tokens(total, culture);
        tileAverageTime.Text = StatisticsText.Duration(total.AverageDuration, culture);

        var bars = buckets.Select((bucket, i) => new ChartBar(
            StatisticsText.Value(bucket.Totals, metric),
            StatisticsText.IsLabelled(period, i, buckets.Count) ? StatisticsText.AxisLabel(bucket, period, culture) : null,
            StatisticsText.Details(bucket, period, culture))).ToList();
        string empty = _ctx.Statistics is null ? "Statistics are not available."
            : chkStatistics.IsChecked != true && _statisticsDays.Count == 0 ? "Statistics are off. Turn on Collect statistics to count your rewrites."
            : "No rewrites in this period yet.";
        _chart.SetData(bars, empty);
    }

    /// <summary>Clears the daily totals at once, after asking. The timing values of the progress bar stay.</summary>
    private async void ResetStatistics_Click(object sender, RoutedEventArgs e)
    {
        if (_ctx.Statistics is not { } store) return;
        var answer = MessageBox.Show(this,
            "Reset the statistics? The counts of rewrites, words and tokens are deleted now. " +
            "The timing values that the progress bar's estimate uses are kept.",
            "CopyFixPaste", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
        if (answer != MessageBoxResult.OK) return;

        try
        {
            if (await store.ResetTotalsAsync()) ShowStatus("Statistics were reset.", StatusKind.Success);
            else ShowStatus("The counts are cleared for now, but the statistics file could not be written. They may be back after a restart.");
        }
        catch (Exception ex)
        {
            Diagnostics.Error("statistics", ex);
            ShowStatus($"The statistics could not be reset ({ex.GetType().Name}).");
        }
        await ShowStatisticsAsync();
    }
}
