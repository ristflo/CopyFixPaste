using CopyFixPaste.Configuration;
using CopyFixPaste.Core;

namespace CopyFixPaste.Tests;

internal sealed class FakeStatistics : IRewriteStatistics
{
    public List<(RewriteRecord Record, bool Full)> Records { get; } = [];
    public List<(RewriteSetup Setup, int Length)> Asked { get; } = [];
    public TimeSpan Answer { get; set; } = TimeSpan.FromSeconds(7);
    public bool Throw { get; set; }

    public TimeSpan Estimate(RewriteSetup setup, int textLength)
    {
        if (Throw) throw new IOException("disk");
        Asked.Add((setup, textLength));
        return Answer;
    }

    public void Record(RewriteRecord record, bool fullStatistics)
    {
        if (Throw) throw new IOException("disk");
        Records.Add((record, fullStatistics));
    }
}

/// <summary>What the coordinator tells the statistics and the working indicator.</summary>
public class CoordinatorStatisticsTests
{
    private static (OperationCoordinator, FakeClipboard, FakeProvider, FakeUi, FakeStatistics) Create(AppConfig? config = null)
    {
        var clipboard = new FakeClipboard("OLD");
        var provider = new FakeProvider();
        var ui = new FakeUi();
        var statistics = new FakeStatistics();
        var c = config ?? AppConfig.CreateDefault();
        var capture = new FakeCapture(() =>
        {
            uint seq = clipboard.Copy("some text");
            return new CaptureResult(CaptureFailure.None, "some text", seq, SourceApp: "Code - Insiders");
        });
        return (new OperationCoordinator(clipboard, capture, provider, ui, () => c, statistics: statistics), clipboard, provider, ui, statistics);
    }

    [Fact]
    public async Task The_estimate_for_the_mode_s_setup_goes_to_the_working_indicator()
    {
        var (coordinator, _, _, ui, statistics) = Create();

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        var (setup, length) = Assert.Single(statistics.Asked);
        var config = AppConfig.CreateDefault();
        Assert.Equal(config.Resolve(config.DefaultMode), setup);
        Assert.Equal("some text".Length, length);
        Assert.Equal([TimeSpan.FromSeconds(7)], ui.Estimates);
    }

    [Fact]
    public async Task A_finished_rewrite_is_recorded_with_its_setup_text_and_result()
    {
        var (coordinator, _, provider, _, statistics) = Create();
        provider.Behavior = (_, _) => Task.FromResult(LlmResult.Ok("Some text.", new TokenUsage(30, 5)));

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        var (record, full) = Assert.Single(statistics.Records);
        Assert.True(full);
        Assert.Equal("some text", record.Text);
        Assert.Equal(AppConfig.CreateDefault().DefaultMode.Prompt, record.Prompt);
        Assert.Equal(new TokenUsage(30, 5), record.Result.Usage);
        Assert.True(record.Duration >= TimeSpan.Zero);
    }

    [Fact]
    public async Task With_statistics_off_only_the_timing_is_asked_for()
    {
        var config = AppConfig.CreateDefault();
        config.Statistics.Enabled = false;
        var (coordinator, _, _, _, statistics) = Create(config);

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        Assert.False(Assert.Single(statistics.Records).Full);
    }

    [Fact]
    public async Task A_failure_is_recorded_too()
    {
        var (coordinator, _, provider, _, statistics) = Create();
        provider.Behavior = (_, _) => Task.FromResult(LlmResult.Fail(LlmFailure.Timeout));

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        Assert.Equal(LlmFailure.Timeout, Assert.Single(statistics.Records).Record.Result.Failure);
    }

    [Fact]
    public async Task A_cancelled_rewrite_is_not_recorded()
    {
        var (coordinator, _, provider, ui, statistics) = Create();
        provider.Behavior = async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct).ContinueWith(_ => { }, TaskScheduler.Default);
            return LlmResult.Fail(LlmFailure.Cancelled);
        };

        var run = coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));
        coordinator.Cancel();
        await run;

        Assert.Empty(statistics.Records);
        Assert.Equal(0, ui.Busy);
    }

    [Fact]
    public async Task A_text_too_long_for_the_model_is_neither_sent_nor_recorded()
    {
        var (coordinator, _, provider, _, statistics) = Create();
        provider.ContextLimit = r => new ContextLimit("tiny", Tokens: 10);

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        Assert.Empty(provider.Inputs);
        Assert.Empty(statistics.Records);
    }

    [Fact]
    public async Task Broken_statistics_never_stop_a_rewrite()
    {
        var (coordinator, clipboard, _, ui, statistics) = Create();
        statistics.Throw = true;

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        Assert.Equal("SOME TEXT", clipboard.Text);
        Assert.Equal([(TimeSpan?)null], ui.Estimates);
        Assert.DoesNotContain(ui.Notifications, n => n.Kind == NotificationKind.Error);
    }
}
