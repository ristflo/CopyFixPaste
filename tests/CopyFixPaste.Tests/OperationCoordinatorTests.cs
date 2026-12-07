using CopyFixPaste.Configuration;
using CopyFixPaste.Core;

namespace CopyFixPaste.Tests;

public class OperationCoordinatorTests
{
    private static Settings DefaultMode() => new() { PromptSelectionMode = SelectionModes.Default };

    private static (OperationCoordinator, FakeClipboard, FakeProvider, FakeUi) Create(
        Func<FakeClipboard, CaptureResult>? capture = null, object? initial = null, Settings? settings = null)
    {
        var clipboard = new FakeClipboard(initial ?? "OLD");
        var provider = new FakeProvider();
        var ui = new FakeUi();
        var fakeCapture = new FakeCapture(() => capture?.Invoke(clipboard) ?? CaptureResult.Fail(CaptureFailure.Timeout));
        var s = settings ?? DefaultMode();
        return (new OperationCoordinator(clipboard, fakeCapture, provider, ui, () => s), clipboard, provider, ui);
    }

    private static CaptureResult Captured(FakeClipboard clipboard, string text, bool uncertain = false)
    {
        uint seq = clipboard.Copy(text);
        return new CaptureResult(CaptureFailure.None, text, seq, SourceApp: "Code - Insiders", SourceUncertain: uncertain);
    }

    [Theory]
    [InlineData(nameof(CaptureFailure.Timeout))]
    [InlineData(nameof(CaptureFailure.FocusChanged))]
    [InlineData(nameof(CaptureFailure.OtherSource))]
    [InlineData(nameof(CaptureFailure.TerminalBlocked))]
    public async Task Failed_capture_makes_zero_provider_calls(string failure)
    {
        var (coordinator, clipboard, provider, ui) = Create(_ => CaptureResult.Fail(Enum.Parse<CaptureFailure>(failure)));

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        Assert.Empty(provider.Inputs);
        Assert.Equal("OLD", clipboard.Text);
        Assert.Equal(0, clipboard.Writes);
        Assert.Contains(ui.Notifications, n => n.Kind == NotificationKind.Warning);
    }

    [Fact]
    public async Task Valid_capture_sends_exactly_the_new_text()
    {
        var (coordinator, clipboard, provider, _) = Create(c => Captured(c, "NEW"));

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        Assert.Equal(["NEW"], provider.Inputs);
        Assert.Equal("NEW".ToUpperInvariant(), clipboard.Text);
    }

    [Fact]
    public async Task Copied_text_action_never_uses_selection_capture()
    {
        var clipboard = new FakeClipboard("deliberately copied");
        var capture = new FakeCapture(() => throw new InvalidOperationException("must not capture"));
        var provider = new FakeProvider();
        var coordinator = new OperationCoordinator(clipboard, capture, provider, new FakeUi(), DefaultMode);

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Clipboard));

        Assert.Equal(0, capture.Calls);
        Assert.Equal(["deliberately copied"], provider.Inputs);
        Assert.Equal("DELIBERATELY COPIED", clipboard.Text);
    }

    [Fact]
    public async Task Late_reply_does_not_overwrite_an_image_copied_meanwhile()
    {
        var (coordinator, clipboard, provider, ui) = Create(c => Captured(c, "NEW"));
        var release = new TaskCompletionSource<LlmResult>();
        provider.Behavior = (_, _) => release.Task;

        var run = coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));
        var image = new FakeImage("screenshot");
        clipboard.Copy(image);
        release.SetResult(LlmResult.Ok("FIXED"));
        await run;

        Assert.Same(image, clipboard.Content);
        Assert.Equal("FIXED", coordinator.LastResult);
        Assert.Contains(ui.Notifications, n => n.Kind == NotificationKind.Warning && n.Message.Contains("Copy last result"));

        // The explicit action publishes it.
        await coordinator.CopyLastResultAsync();
        Assert.Equal("FIXED", clipboard.Text);
    }

    [Fact]
    public async Task Older_completion_never_publishes_over_newer_operation()
    {
        var clipboard = new FakeClipboard("first");
        var provider = new FakeProvider();
        var slow = new TaskCompletionSource<LlmResult>();
        provider.Behavior = (text, _) => text == "first" ? slow.Task : Task.FromResult(LlmResult.Ok("SECOND-FIXED"));
        var coordinator = new OperationCoordinator(clipboard, new FakeCapture(() => throw new InvalidOperationException()),
            provider, new FakeUi(), DefaultMode);

        var first = coordinator.RunAsync(new OperationRequest(CaptureSource.Clipboard));
        clipboard.Copy("second");
        await coordinator.RunAsync(new OperationRequest(CaptureSource.Clipboard));
        Assert.Equal("SECOND-FIXED", clipboard.Text);

        // The provider ignores cancellation and still answers; the result must be discarded.
        slow.SetResult(LlmResult.Ok("FIRST-FIXED"));
        await first;

        Assert.Equal("SECOND-FIXED", clipboard.Text);
        Assert.Equal(1, clipboard.Writes);
    }

    [Fact]
    public async Task Provider_failure_leaves_the_captured_item_intact()
    {
        var (coordinator, clipboard, provider, ui) = Create(c => Captured(c, "NEW"));
        provider.Behavior = (_, _) => Task.FromResult(LlmResult.Fail(LlmFailure.Network));

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        Assert.Equal("NEW", clipboard.Text);
        Assert.Equal(0, clipboard.Writes);
        Assert.Contains(ui.Notifications, n => n.Kind == NotificationKind.Error);
    }

    [Fact]
    public async Task Valid_text_beginning_like_an_error_round_trips()
    {
        var (coordinator, clipboard, provider, ui) = Create(c => Captured(c, "NEW"));
        provider.Behavior = (_, _) => Task.FromResult(LlmResult.Ok("[LLM Error: actually my text]"));

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        Assert.Equal("[LLM Error: actually my text]", clipboard.Text);
        Assert.Contains(ui.Notifications, n => n.Kind == NotificationKind.Success);
    }

    [Fact]
    public async Task Indentation_only_edit_is_not_discarded()
    {
        var (coordinator, clipboard, provider, _) = Create(c => Captured(c, "a\nb"));
        provider.Behavior = (_, _) => Task.FromResult(LlmResult.Ok("    a\n    b\n"));

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        Assert.Equal("    a\n    b\n", clipboard.Text);
    }

    [Fact]
    public async Task Identical_output_is_not_written()
    {
        var (coordinator, clipboard, provider, ui) = Create(c => Captured(c, "Fine."));
        provider.Behavior = (t, _) => Task.FromResult(LlmResult.Ok(t));

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        Assert.Equal(0, clipboard.Writes);
        Assert.Contains(ui.Notifications, n => n.Message.Contains("No changes"));
    }

    [Fact]
    public async Task Shutdown_invalidates_pending_writes()
    {
        var (coordinator, clipboard, provider, _) = Create(c => Captured(c, "NEW"));
        var release = new TaskCompletionSource<LlmResult>();
        provider.Behavior = (_, _) => release.Task;

        var run = coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));
        coordinator.Shutdown();
        release.SetResult(LlmResult.Ok("FIXED"));
        await run;

        Assert.Equal("NEW", clipboard.Text);
        Assert.Equal(0, clipboard.Writes);
    }

    [Fact]
    public async Task Uncertain_source_asks_before_sending()
    {
        var (coordinator, _, provider, ui) = Create(c => Captured(c, "NEW", uncertain: true));
        ui.ConfirmSend = false;

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        Assert.Equal(1, ui.ConfirmSendCalls);
        Assert.Empty(provider.Inputs);
    }

    [Fact]
    public async Task Cancelled_popup_sends_nothing()
    {
        var (coordinator, _, provider, ui) = Create(c => Captured(c, "NEW"), settings: new Settings { PromptSelectionMode = SelectionModes.Popup });
        ui.LevelChoice = null;

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        Assert.Equal(1, ui.ChooseCalls);
        Assert.Empty(provider.Inputs);
    }

    private static (OperationCoordinator, FakeClipboard, FakeProvider, FakeUi, FakeEnvironment) CreateWithPaste(Settings? settings = null)
    {
        var clipboard = new FakeClipboard("OLD");
        var provider = new FakeProvider();
        var ui = new FakeUi();
        var env = new FakeEnvironment();
        var source = env.Foreground!.Window;
        var capture = new FakeCapture(() =>
            new CaptureResult(CaptureFailure.None, "new", clipboard.Copy("new"), source, "Code - Insiders"));
        var s = settings ?? DefaultMode();
        var paster = new ResultPaster(env, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100));
        return (new OperationCoordinator(clipboard, capture, provider, ui, () => s, paster), clipboard, provider, ui, env);
    }

    [Fact]
    public async Task Rewrite_selection_pastes_the_result_over_the_selection()
    {
        var (coordinator, clipboard, _, ui, env) = CreateWithPaste();

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        Assert.Equal("NEW".ToUpperInvariant(), clipboard.Text);
        Assert.Single(env.Pastes);
        Assert.Contains(ui.Notifications, n => n.Kind == NotificationKind.Success && n.Message == "Rewritten");
    }

    [Fact]
    public async Task Rewrite_copied_text_never_pastes()
    {
        var (coordinator, clipboard, _, _, env) = CreateWithPaste();
        clipboard.Copy("copied");

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Clipboard));

        Assert.Equal("COPIED", clipboard.Text);
        Assert.Empty(env.Pastes);
    }

    [Fact]
    public async Task Paste_can_be_turned_off()
    {
        var settings = DefaultMode();
        settings.PasteResult = false;
        var (coordinator, clipboard, _, ui, env) = CreateWithPaste(settings);

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        Assert.Equal("NEW".ToUpperInvariant(), clipboard.Text);
        Assert.Empty(env.Pastes);
        Assert.Contains(ui.Notifications, n => n.Message == "Result copied");
    }

    [Fact]
    public async Task Typing_while_the_model_works_leaves_the_result_on_the_clipboard()
    {
        var (coordinator, clipboard, provider, ui, env) = CreateWithPaste();
        provider.Behavior = (t, _) =>
        {
            env.UserInput!(); // the user clicks elsewhere while waiting
            return Task.FromResult(LlmResult.Ok(t.ToUpperInvariant()));
        };

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        Assert.Equal("NEW".ToUpperInvariant(), clipboard.Text);
        Assert.Empty(env.Pastes);
        Assert.Contains(ui.Notifications, n => n.Message.Contains("Ctrl+V"));
    }

    [Fact]
    public async Task Clipboard_changed_after_capture_is_neither_written_nor_pasted()
    {
        var (coordinator, clipboard, provider, _, env) = CreateWithPaste();
        provider.Behavior = (t, _) =>
        {
            clipboard.Copy("something else");
            return Task.FromResult(LlmResult.Ok(t.ToUpperInvariant()));
        };

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        Assert.Equal("something else", clipboard.Text);
        Assert.Empty(env.Pastes);
    }

    [Fact]
    public async Task Working_indicator_covers_the_wait_and_is_gone_before_the_notification()
    {
        var (coordinator, _, provider, ui, _) = CreateWithPaste();
        int busyDuringProvider = -1;
        provider.Behavior = (t, _) =>
        {
            busyDuringProvider = ui.Busy;
            return Task.FromResult(LlmResult.Ok(t.ToUpperInvariant()));
        };

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        Assert.Equal(1, busyDuringProvider);
        Assert.Equal(0, ui.Busy);
        Assert.All(ui.BusyAtNotify, b => Assert.Equal(0, b));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Working_indicator_is_released_on_failure_and_cancellation(bool cancel)
    {
        var (coordinator, _, provider, ui) = Create(c => Captured(c, "NEW"));
        var release = new TaskCompletionSource<LlmResult>();
        provider.Behavior = (_, _) => release.Task;

        var run = coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));
        Assert.Equal(1, ui.Busy);
        if (cancel) coordinator.Shutdown();
        release.SetResult(cancel ? LlmResult.Ok("X") : LlmResult.Fail(LlmFailure.Network));
        await run;

        Assert.Equal(0, ui.Busy);
    }

    [Fact]
    public async Task Cancel_stops_the_rewrite_and_says_so()
    {
        var (coordinator, clipboard, provider, ui, env) = CreateWithPaste();
        var release = new TaskCompletionSource<LlmResult>();
        provider.Behavior = (_, _) => release.Task;

        var run = coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));
        Assert.Equal(1, ui.Busy);
        coordinator.Cancel();
        release.SetResult(LlmResult.Ok("FIXED")); // a provider that ignores cancellation and answers anyway
        await run;

        Assert.Equal(0, clipboard.Writes);
        Assert.Empty(env.Pastes);
        Assert.Equal(0, ui.Busy);
        Assert.Equal([("Cancelled", NotificationKind.Info)], ui.Notifications);
    }

    [Fact]
    public async Task Cancel_with_nothing_running_shows_nothing()
    {
        var (coordinator, _, _, ui) = Create(c => Captured(c, "NEW"));

        coordinator.Cancel();
        Assert.Empty(ui.Notifications);

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection)); // a finished rewrite is not running
        ui.Notifications.Clear();
        coordinator.Cancel();
        Assert.Empty(ui.Notifications);
    }

    [Fact]
    public async Task Failed_capture_never_shows_the_working_indicator()
    {
        var (coordinator, _, _, ui) = Create(_ => CaptureResult.Fail(CaptureFailure.Timeout));
        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));
        Assert.Equal(0, ui.BusyStarts);
    }

    [Fact]
    public async Task Default_settings_improve_the_text_without_asking()
    {
        var (coordinator, _, provider, ui) = Create(c => Captured(c, "NEW"), settings: new Settings());

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        Assert.Equal(0, ui.ChooseCalls);
        Assert.Equal([new Settings().PromptLevelB], provider.Prompts);
    }

    [Fact]
    public async Task Declined_size_warning_sends_nothing()
    {
        var settings = DefaultMode();
        settings.CharCountThreshold = 3;
        var (coordinator, _, provider, ui) = Create(c => Captured(c, "too long"), settings: settings);
        ui.ConfirmLong = false;

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        Assert.Empty(provider.Inputs);
    }
}
