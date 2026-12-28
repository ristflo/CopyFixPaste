using CopyFixPaste.Configuration;
using CopyFixPaste.Core;
using CopyFixPaste.Services.Statistics;

namespace CopyFixPaste.Tests;

public sealed class StatisticsStoreTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "CopyFixPaste.Tests", Guid.NewGuid().ToString("N"));
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero));

    private string FilePath => Path.Combine(_folder, StatisticsStore.FileName);

    private StatisticsStore Store() => new(FilePath, _clock, TimeSpan.Zero);

    private static RewriteSetup Setup(string model = "claude-haiku-5-5", ThinkingLevel thinking = ThinkingLevel.Default) =>
        new(ProviderIds.Anthropic, model, thinking);

    private static RewriteRecord Ok(string text = "one two three", string output = "one two three four", TokenUsage? usage = null,
        RewriteSetup? setup = null, int ms = 1500) =>
        new(setup ?? Setup(), "Fix it.", text, LlmResult.Ok(output, usage), TimeSpan.FromMilliseconds(ms));

    private static RewriteRecord Failed() =>
        new(Setup(), "Fix it.", "some text", LlmResult.Fail(LlmFailure.Timeout), TimeSpan.FromSeconds(90));

    private static async Task Settle(StatisticsStore store)
    {
        await store.LoadAsync();
        await store.PendingWrite;
    }

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); }
        catch (DirectoryNotFoundException) { }
    }

    [Fact]
    public async Task A_rewrite_is_counted_in_its_day_and_written_without_any_text()
    {
        var store = Store();
        store.Record(Ok(usage: new TokenUsage(40, 12)), fullStatistics: true);
        await Settle(store);

        var day = Assert.Single(store.Totals());
        Assert.Equal(new DateOnly(2026, 12, 8), day.Key);
        Assert.Equal(1, day.Value.Rewrites);
        Assert.Equal(3, day.Value.InputWords);
        Assert.Equal(4, day.Value.OutputWords);
        Assert.Equal(40, day.Value.InputTokens);
        Assert.Equal(12, day.Value.OutputTokens);
        Assert.Equal(0, day.Value.TokensEstimated);
        Assert.Equal(1500, day.Value.TotalDurationMs);

        var file = File.ReadAllText(FilePath);
        Assert.DoesNotContain("one two", file);
        Assert.DoesNotContain("Fix it", file);
        Assert.Contains("\"Thinking\":\"Default\"", file);
    }

    [Fact]
    public async Task Without_usage_tokens_are_estimated_at_four_characters_and_marked()
    {
        var store = Store();
        var record = Ok(text: new string('a', 400), output: new string('b', 401));
        store.Record(record, fullStatistics: true);
        await Settle(store);

        var day = Assert.Single(store.Totals()).Value;
        int input = PromptFormat.For("Fix it.", record.Text).SystemPrompt.Length + PromptFormat.For("Fix it.", record.Text).UserMessage.Length;
        Assert.Equal((input + 3) / 4, day.InputTokens);
        Assert.Equal(101, day.OutputTokens);
        Assert.Equal(1, day.TokensEstimated);
    }

    [Fact]
    public async Task A_failure_counts_only_as_a_failure()
    {
        var store = Store();
        store.Record(Failed(), fullStatistics: true);
        await Settle(store);

        var day = Assert.Single(store.Totals()).Value;
        Assert.Equal(1, day.Failures);
        Assert.Equal(0, day.Rewrites);
        Assert.Equal(0, day.InputWords);
        Assert.False(Assert.Single(store.Samples()).Ok);
    }

    [Fact]
    public async Task With_statistics_off_only_the_timing_sample_is_kept()
    {
        var store = Store();
        store.Record(Ok(), fullStatistics: false);
        await Settle(store);

        Assert.Empty(store.Totals());
        var sample = Assert.Single(store.Samples());
        Assert.Equal(13, sample.InputChars);
        Assert.Equal(18, sample.OutputChars);
        Assert.Equal(1500, sample.DurationMs);
        Assert.True(sample.Ok);
        Assert.DoesNotContain("Days\":{\"", File.ReadAllText(FilePath));
    }

    [Fact]
    public async Task Everything_survives_a_restart_and_feeds_the_estimate()
    {
        var store = Store();
        store.Record(Ok(ms: 20_000), fullStatistics: true);
        await Settle(store);

        var reopened = Store();
        await reopened.LoadAsync();

        Assert.Equal(1, Assert.Single(reopened.Totals()).Value.Rewrites);
        Assert.Equal(TimeSpan.FromSeconds(20), reopened.Estimate(Setup(), 13));
    }

    [Fact]
    public async Task Records_before_the_file_is_read_are_added_to_it()
    {
        var first = Store();
        first.Record(Ok(), fullStatistics: true);
        await Settle(first);

        var second = Store();
        second.Record(Ok(), fullStatistics: true); // starts the read; the record waits for it
        await Settle(second);

        Assert.Equal(2, Assert.Single(second.Totals()).Value.Rewrites);
        Assert.Equal(2, second.Samples().Count);
    }

    [Fact]
    public async Task Days_are_local_dates()
    {
        _clock.Now = new DateTimeOffset(2026, 12, 8, 23, 30, 0, TimeSpan.Zero);
        var store = Store();
        store.Record(Ok(), true);
        _clock.Now = new DateTimeOffset(2026, 12, 9, 0, 30, 0, TimeSpan.Zero);
        store.Record(Ok(), true);
        await Settle(store);

        Assert.Equal([new DateOnly(2026, 12, 8), new DateOnly(2026, 12, 9)], store.Totals().Keys.Order());
    }

    [Fact]
    public async Task Reset_clears_the_totals_and_keeps_the_timing_samples()
    {
        var store = Store();
        store.Record(Ok(), true);
        await Settle(store);

        Assert.True(await store.ResetTotalsAsync()); // written when it says so

        var reopened = Store();
        await reopened.LoadAsync();
        Assert.Empty(reopened.Totals());
        Assert.Single(reopened.Samples());
    }

    [Fact]
    public async Task A_reset_that_could_not_be_written_says_so_and_is_written_later()
    {
        var store = Store();
        store.Record(Ok(), true);
        await Settle(store);
        var obstacle = Directory.CreateDirectory(FilePath + ".tmp"); // the temporary file can't be created

        Assert.False(await store.ResetTotalsAsync());
        Assert.Empty(store.Totals());
        var reopened = Store();
        await reopened.LoadAsync();
        Assert.Single(reopened.Totals()); // the counts are still in the file

        obstacle.Delete();
        store.Record(Ok(), true);
        await store.PendingWrite;
        reopened = Store();
        await reopened.LoadAsync();
        Assert.Equal(1, Assert.Single(reopened.Totals()).Value.Rewrites); // only the one after the reset
    }

    [Fact]
    public async Task A_reset_after_the_file_could_not_be_read_is_not_reported_as_written()
    {
        var store = Store();
        store.Record(Ok(), true);
        await Settle(store);
        using (File.Open(FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            store = Store();
            await store.LoadAsync();
        }
        if (!OperatingSystem.IsWindows()) return; // elsewhere another handle doesn't lock the file

        Assert.False(await store.ResetTotalsAsync());
    }

    [Fact]
    public async Task A_damaged_file_is_set_aside_and_a_new_one_started()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(FilePath, "{ not json");

        var store = Store();
        store.Record(Ok(), true);
        await Settle(store);

        Assert.Single(Directory.GetFiles(_folder, "CopyFixPaste.stats.damaged-*.json"));
        Assert.Equal(1, Assert.Single(store.Totals()).Value.Rewrites);
    }

    [Fact]
    public async Task A_file_that_cannot_be_read_is_not_overwritten()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(FilePath, "{}");
        var store = Store();
        using (new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await store.LoadAsync();
        }

        store.Record(Ok(), true);
        await store.PendingWrite;
        store.Flush();

        Assert.Equal("{}", File.ReadAllText(FilePath));
        Assert.Equal(1, Assert.Single(store.Totals()).Value.Rewrites); // still counted for this session
    }

    [Fact]
    public async Task Unknown_fields_of_a_newer_version_survive()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(FilePath, """{"Version":2,"Future":{"x":1},"Samples":[],"Days":{"2026-12-01":{"Rewrites":2,"Later":5}}}""");

        var store = Store();
        store.Record(Ok(), true);
        await Settle(store);

        var file = File.ReadAllText(FilePath);
        Assert.Contains("\"Future\":{\"x\":1}", file);
        Assert.Contains("\"Later\":5", file);
        Assert.Contains("\"Version\":2", file);
    }

    [Fact]
    public async Task Writes_are_debounced_and_Flush_writes_the_rest()
    {
        var store = new StatisticsStore(FilePath, _clock, TimeSpan.FromHours(1));
        await store.LoadAsync();
        store.Record(Ok(), true);
        store.Record(Ok(), true);

        Assert.False(File.Exists(FilePath)); // waiting for more records
        store.Flush();

        var reopened = Store();
        await reopened.LoadAsync();
        Assert.Equal(2, Assert.Single(reopened.Totals()).Value.Rewrites);
    }

    [Fact]
    public async Task The_write_delay_runs_on_the_injected_clock()
    {
        var clock = new SteppedClock(new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero));
        var store = new StatisticsStore(FilePath, clock, TimeSpan.FromSeconds(5));
        await store.LoadAsync();
        store.Record(Ok(), true);
        store.Record(Ok(), true);
        Assert.True(SpinWait.SpinUntil(() => clock.PendingTimers == 1, TimeSpan.FromSeconds(5)), "the write never started waiting");

        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.False(store.PendingWrite.IsCompleted);
        Assert.False(File.Exists(FilePath));

        clock.Advance(TimeSpan.FromSeconds(1));
        await store.PendingWrite;
        var reopened = Store();
        await reopened.LoadAsync();
        Assert.Equal(2, Assert.Single(reopened.Totals()).Value.Rewrites); // one write for both
    }

    [Fact]
    public async Task A_record_made_while_the_file_is_still_being_read_is_written_by_Flush()
    {
        using var release = new ManualResetEventSlim();
        var store = new StatisticsStore(FilePath, _clock, TimeSpan.FromHours(1)) { LoadStartingForTest = () => release.Wait(TimeSpan.FromSeconds(10)) };
        store.Record(Ok(), true); // starts the load, which waits
        _ = Task.Run(async () =>
        {
            await Task.Delay(200);
            release.Set();
        });

        store.Flush(); // on exit

        Assert.True(File.Exists(FilePath));
        var reopened = Store();
        await reopened.LoadAsync();
        Assert.Equal(1, Assert.Single(reopened.Totals()).Value.Rewrites);
    }

    [Fact]
    public void Samples_are_capped_per_setup_and_overall()
    {
        var samples = new List<TimingSample>();
        TimingSample Sample(int i, string model) =>
            new(DateTimeOffset.UnixEpoch.AddSeconds(i), ProviderIds.Local, model, ThinkingLevel.Default, i, i, 1000, true);

        for (int i = 0; i < 250; i++) StatisticsStore.AddSample(samples, Sample(i, "a"));
        Assert.Equal(StatisticsStore.SamplesPerSetup, samples.Count);
        Assert.Equal(50, samples[0].InputChars); // the oldest 50 went

        for (int i = 0; i < 30; i++)
        {
            for (int j = 0; j < 100; j++) StatisticsStore.AddSample(samples, Sample(1000 + i * 100 + j, "m" + i));
        }
        Assert.Equal(StatisticsStore.MaxSamples, samples.Count);
        Assert.DoesNotContain(samples, s => s.Model == "a");
    }
}
