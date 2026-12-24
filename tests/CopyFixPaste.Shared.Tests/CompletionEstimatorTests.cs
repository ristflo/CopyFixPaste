using CopyFixPaste.Configuration;
using CopyFixPaste.Core;

namespace CopyFixPaste.Tests;

public class CompletionEstimatorTests
{
    private static readonly int[] Lengths = [100, 500, 1000, 2000, 3000, 4000];
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    private static RewriteSetup Setup(string provider = ProviderIds.Anthropic, string model = "claude-haiku-5-5",
        ThinkingLevel thinking = ThinkingLevel.Default) => new(provider, model, thinking);

    private static TimingSample Sample(int chars, double ms, int minute = 0, string provider = ProviderIds.Anthropic,
        string model = "claude-haiku-5-5", ThinkingLevel thinking = ThinkingLevel.Default, bool ok = true) =>
        new(Start.AddMinutes(minute), provider, model, thinking, chars, chars, (long)ms, ok);

    [Theory]
    [InlineData(ProviderIds.Local, 1000, 5000)]          // 3 s + 2 ms/char
    [InlineData(ProviderIds.Anthropic, 1000, 6000)]      // 3 s + 3 ms/char
    [InlineData(ProviderIds.Gemini, 1000, 6000)]
    [InlineData(ProviderIds.ClaudeCli, 1000, 11000)]     // 8 s + 3 ms/char
    [InlineData(ProviderIds.AntigravityCli, 1000, 18000)] // 15 s + 3 ms/char
    public void Without_samples_the_built_in_default_is_used(string provider, int chars, double expectedMs)
    {
        var estimate = CompletionEstimator.Estimate([], Setup(provider, ""), chars);
        Assert.Equal(expectedMs, estimate.TotalMilliseconds, precision: 3);
    }

    [Fact]
    public void The_default_is_scaled_by_the_thinking_level()
    {
        var high = CompletionEstimator.Estimate([], Setup(thinking: ThinkingLevel.High), 1000);
        Assert.Equal(12000, high.TotalMilliseconds, precision: 3);
    }

    [Fact]
    public void Enough_samples_are_fitted_to_overhead_plus_rate_and_one_outlier_does_not_move_it()
    {
        // 1 s + 5 ms per character, and one very slow run.
        var samples = Lengths.Select((c, i) => Sample(c, 1000 + 5 * c, i)).ToList();
        samples.Add(Sample(1500, 60_000, 10));

        var estimate = CompletionEstimator.Estimate(samples, Setup(), 2500);

        Assert.InRange(estimate.TotalMilliseconds, 13_000, 14_000); // 1 s + 12.5 s
    }

    [Fact]
    public void Few_samples_are_scaled_by_length()
    {
        // One run of 2,000 characters took twice the default's 9 s; a text of half the length is expected at twice
        // the default's 6 s.
        var estimate = CompletionEstimator.Estimate([Sample(2000, 18_000)], Setup(), 1000);
        Assert.Equal(12_000, estimate.TotalMilliseconds, precision: 3);
    }

    [Fact]
    public void Failed_samples_and_other_providers_are_ignored()
    {
        var samples = new[]
        {
            Sample(1000, 50_000, ok: false),
            Sample(1000, 90_000, provider: ProviderIds.Gemini, model: "gemini-3.8-flash"),
        };

        var estimate = CompletionEstimator.Estimate(samples, Setup(), 1000);

        Assert.Equal(6000, estimate.TotalMilliseconds, precision: 3); // the default
    }

    [Fact]
    public void The_same_setup_wins_over_the_same_model_at_another_level()
    {
        var samples = new[]
        {
            Sample(1000, 20_000, thinking: ThinkingLevel.Default),
            Sample(1000, 4_000, thinking: ThinkingLevel.Low),
        };

        var estimate = CompletionEstimator.Estimate(samples, Setup(thinking: ThinkingLevel.Low), 1000);

        Assert.Equal(4_000, estimate.TotalMilliseconds, precision: 3);
    }

    [Fact]
    public void Samples_of_another_level_are_scaled_to_the_level_asked_for()
    {
        var estimate = CompletionEstimator.Estimate([Sample(1000, 8_000)], Setup(thinking: ThinkingLevel.High), 1000);
        Assert.Equal(16_000, estimate.TotalMilliseconds, precision: 3);
    }

    [Fact]
    public void Another_model_of_the_same_provider_comes_before_the_default()
    {
        var estimate = CompletionEstimator.Estimate([Sample(1000, 30_000, model: "claude-opus-5-5")], Setup(), 1000);
        Assert.Equal(30_000, estimate.TotalMilliseconds, precision: 3);
    }

    [Fact]
    public void Only_the_newest_fifty_samples_count()
    {
        var old = Enumerable.Range(0, 60).Select(i => Sample(1000, 50_000, minute: i));
        var recent = Enumerable.Range(100, 50).Select(i => Sample(1000, 2_000, minute: i));

        var estimate = CompletionEstimator.Estimate([.. old, .. recent], Setup(), 1000);

        Assert.Equal(2_000, estimate.TotalMilliseconds, precision: 3);
    }

    [Fact]
    public void The_estimate_stays_between_half_a_second_and_ten_minutes()
    {
        Assert.Equal(TimeSpan.FromSeconds(0.5), CompletionEstimator.Estimate([Sample(1000, 10)], Setup(), 1000));
        Assert.Equal(TimeSpan.FromMinutes(10), CompletionEstimator.Estimate([], Setup(), 10_000_000));
    }

    [Fact]
    public void Lengths_too_alike_give_no_fit()
    {
        var points = Enumerable.Range(0, 6).Select(i => (Chars: 1000 + i, Ms: 3000.0 + i)).ToList();
        Assert.Null(CompletionEstimator.Fit(points));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(5, 0.45)]
    [InlineData(10, 0.9)]
    public void Progress_is_linear_to_ninety_percent_at_the_estimate(double seconds, double expected) =>
        Assert.Equal(expected, CompletionEstimator.Progress(TimeSpan.FromSeconds(seconds), TimeSpan.FromSeconds(10)), precision: 6);

    [Fact]
    public void Progress_after_the_estimate_creeps_towards_ninety_nine_percent()
    {
        var eta = TimeSpan.FromSeconds(10);
        double atTwice = CompletionEstimator.Progress(TimeSpan.FromSeconds(20), eta);
        double later = CompletionEstimator.Progress(TimeSpan.FromSeconds(100), eta);

        Assert.Equal(0.99 - 0.09 * Math.Exp(-1), atTwice, precision: 6);
        Assert.True(later > atTwice);
        Assert.True(later < 0.99);
    }
}
