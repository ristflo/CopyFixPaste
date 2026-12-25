using CopyFixPaste.Configuration;
using CopyFixPaste.Core;

namespace CopyFixPaste.Tests;

public class OperationCoordinatorTests
{
    private static AppConfig DefaultMode() => AppConfig.CreateDefault();

    private static AppConfig Popup()
    {
        var config = AppConfig.CreateDefault();
        config.Shortcuts.MainShortcutBehavior = MainShortcutBehavior.Popup;
        return config;
    }

    private static (OperationCoordinator, FakeClipboard, FakeProvider, FakeUi) Create(
        Func<FakeClipboard, CaptureResult>? capture = null, object? initial = null, AppConfig? settings = null)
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
        var problem = Assert.Single(ui.Notifications);
        Assert.Equal((NotificationTexts.NoText, NotificationKind.Error), (problem.Message, problem.Kind));
        Assert.Equal(CaptureResult.Fail(Enum.Parse<CaptureFailure>(failure)).FailureMessage, problem.Detail);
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
        Assert.Contains(ui.Notifications, n => n.Kind == NotificationKind.Error && n.Message == NotificationTexts.NotCopied
                                               && n.Detail!.Contains("Copy last result"));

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
        Assert.Equal([(NotificationTexts.RewriteFailed, NotificationKind.Error, LlmResult.Fail(LlmFailure.Network).UserMessage)], ui.Notifications);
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
    public async Task A_chooser_without_a_preview_still_requires_confirmation()
    {
        var settings = Popup();
        settings.Capture.ConfirmBeforeSending = true;
        var (coordinator, _, provider, ui) = Create(c => Captured(c, "selected"), settings: settings);
        ui.ModeChoiceConfirmsSend = false;
        ui.ConfirmSend = false;

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        Assert.Equal(1, ui.ChooseCalls);
        Assert.Equal(1, ui.ConfirmSendCalls);
        Assert.Empty(provider.Inputs);
    }

    [Fact]
    public async Task A_copy_between_commit_and_continuation_is_never_pasted()
    {
        var (coordinator, clipboard, provider, ui, env) = CreateWithPaste();
        provider.Behavior = (_, _) => Task.FromResult(LlmResult.Ok("fixed"));
        clipboard.AfterWrite = () => clipboard.Copy("external");

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        Assert.Empty(env.Pastes);
        Assert.Equal("fixed", coordinator.LastResult);
        Assert.Equal("external", clipboard.Text);
        Assert.Equal(NotificationTexts.NotPasted, Assert.Single(ui.Notifications).Message);
    }

    [Fact]
    public async Task Cancelled_popup_sends_nothing()
    {
        var (coordinator, _, provider, ui) = Create(c => Captured(c, "NEW"), settings: Popup());
        ui.ModeChoice = null;

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        Assert.Equal(1, ui.ChooseCalls);
        Assert.Empty(provider.Inputs);
    }

    private static (OperationCoordinator, FakeClipboard, FakeProvider, FakeUi, FakeEnvironment) CreateWithPaste(AppConfig? settings = null)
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

    private static readonly HotkeyChord Trigger = TestChords.Parse(ShortcutSettings.DefaultRewriteSelection);

    private static (OperationCoordinator, FakeSecondKeys, FakeProvider, FakeUi, FakeEnvironment, FakeCapture) CreateWithSecondKey(
        Func<int, CaptureFailure>? failure = null, bool confirm = false)
    {
        var config = DefaultMode();
        config.Capture.ConfirmBeforeSending = confirm;
        config.Shortcuts.MainShortcutBehavior = MainShortcutBehavior.SecondKey;
        config.Shortcuts.SecondKeyWaitMs = 700;
        var clipboard = new FakeClipboard("OLD");
        var provider = new FakeProvider();
        var ui = new FakeUi();
        var env = new FakeEnvironment();
        var keys = new FakeSecondKeys();
        int captures = 0;
        var capture = new FakeCapture(() => failure?.Invoke(++captures) is { } f and not CaptureFailure.None
            ? CaptureResult.Fail(f)
            : new CaptureResult(CaptureFailure.None, "new", clipboard.Copy("new"), env.Foreground!.Window, "Code - Insiders"));
        var paster = new ResultPaster(env, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100));
        return (new OperationCoordinator(clipboard, capture, provider, ui, () => config, paster, secondKeys: keys), keys, provider, ui, env, capture);
    }

    [Fact]
    public async Task The_text_is_copied_during_the_wait_and_sent_only_with_the_chosen_mode()
    {
        var (coordinator, keys, provider, _, env, capture) = CreateWithSecondKey();

        var run = coordinator.RunAsync(new OperationRequest(CaptureSource.Selection, Trigger: Trigger));
        Assert.Equal(1, capture.Calls);
        Assert.Empty(provider.Inputs);
        Assert.Equal(0, provider.ContextQueries);
        var wait = Assert.Single(keys.Waits);
        Assert.Equal((Trigger, TimeSpan.FromMilliseconds(700)), (wait.Trigger, wait.Timeout));
        Assert.Equal(DefaultModes.PromptId, wait.Keys[new HotkeyChord(ShortcutKey.P, ShortcutModifiers.None)]);

        keys.Answer.SetResult(new(SecondKeyOutcome.Mode, DefaultModes.PromptId));
        await run;

        Assert.Equal([DefaultModes.PromptPrompt], provider.Prompts);
        Assert.Single(env.Pastes);
    }

    [Fact]
    public async Task Without_a_second_key_the_default_mode_is_used()
    {
        var (coordinator, keys, provider, _, _, _) = CreateWithSecondKey();
        keys.Answer.SetResult(new(SecondKeyOutcome.DefaultMode));

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Clipboard, Trigger: Trigger));

        Assert.Equal([DefaultModes.ImprovePrompt], provider.Prompts);
    }

    [Fact]
    public async Task Esc_during_the_wait_sends_nothing()
    {
        var (coordinator, keys, provider, ui, _, _) = CreateWithSecondKey();
        keys.Answer.SetResult(new(SecondKeyOutcome.Cancelled));

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection, Trigger: Trigger));

        Assert.Empty(provider.Inputs);
        Assert.Equal("Cancelled", Assert.Single(ui.Notifications).Message);
        Assert.False(coordinator.IsBusy);
    }

    [Fact]
    public async Task A_click_during_the_wait_leaves_the_result_on_the_clipboard()
    {
        var (coordinator, keys, _, ui, env, _) = CreateWithSecondKey();
        keys.Answer.SetResult(new(SecondKeyOutcome.DefaultMode, UserClicked: true));

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection, Trigger: Trigger));

        Assert.Empty(env.Pastes);
        Assert.Equal(NotificationKind.ClipboardOnly, Assert.Single(ui.Notifications).Kind);
    }

    [Fact]
    public async Task Modifiers_held_until_the_second_key_get_a_second_capture()
    {
        var (coordinator, keys, provider, _, _, capture) = CreateWithSecondKey(n => n == 1 ? CaptureFailure.KeysHeld : CaptureFailure.None);
        keys.Answer.SetResult(new(SecondKeyOutcome.Mode, DefaultModes.GrammarId));

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection, Trigger: Trigger));

        Assert.Equal(2, capture.Calls);
        Assert.Equal([DefaultModes.GrammarPrompt], provider.Prompts);
    }

    [Fact]
    public async Task The_indicator_stands_still_during_the_wait_and_moves_with_the_rewrite()
    {
        var (coordinator, keys, _, ui, _, _) = CreateWithSecondKey();

        var run = coordinator.RunAsync(new OperationRequest(CaptureSource.Selection, Trigger: Trigger));
        Assert.Equal(["still"], ui.IndicatorLog);

        keys.Answer.SetResult(new(SecondKeyOutcome.Mode, DefaultModes.PromptId));
        await run;

        Assert.Equal(["still", "move", "released", "done"], ui.IndicatorLog); // shown without a gap
        Assert.Equal(0, ui.Busy);
    }

    [Theory]
    [InlineData(SecondKeyOutcome.Cancelled, CaptureFailure.None)]
    [InlineData(SecondKeyOutcome.DefaultMode, CaptureFailure.NoText)]
    public async Task The_still_indicator_goes_before_a_message_when_nothing_is_sent(object outcome, object failure)
    {
        var (coordinator, keys, _, ui, _, _) = CreateWithSecondKey(_ => (CaptureFailure)failure);
        keys.Answer.SetResult(new((SecondKeyOutcome)outcome));

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection, Trigger: Trigger));

        Assert.Equal(["still", "released"], ui.IndicatorLog);
        Assert.Equal([0], ui.BusyAtNotify);
    }

    [Fact]
    public async Task The_still_indicator_goes_before_a_question()
    {
        var (coordinator, keys, _, ui, _, _) = CreateWithSecondKey(confirm: true);
        ui.ConfirmSend = false;
        keys.Answer.SetResult(new(SecondKeyOutcome.DefaultMode));

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection, Trigger: Trigger));

        Assert.Equal(["still", "released", "question"], ui.IndicatorLog);
    }

    [Fact]
    public async Task A_superseded_wait_releases_the_indicator()
    {
        var (coordinator, _, _, ui, _, _) = CreateWithSecondKey();

        var first = coordinator.RunAsync(new OperationRequest(CaptureSource.Selection, Trigger: Trigger));
        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection, DefaultModes.GrammarId, Trigger));
        await first;

        Assert.Equal(0, ui.Busy);
        Assert.Single(ui.IndicatorLog, "released");
    }

    [Fact]
    public async Task Only_a_main_shortcut_waits_for_a_second_key()
    {
        var (coordinator, keys, provider, _, _, _) = CreateWithSecondKey();

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection, DefaultModes.GrammarId, Trigger));
        await coordinator.RunAsync(new OperationRequest(CaptureSource.Clipboard)); // from the tray menu

        Assert.Empty(keys.Waits);
        Assert.Equal([DefaultModes.GrammarPrompt, DefaultModes.ImprovePrompt], provider.Prompts);
    }

    [Fact]
    public async Task A_new_rewrite_ends_the_wait_of_the_previous_one()
    {
        var (coordinator, _, provider, _, _, _) = CreateWithSecondKey();

        var first = coordinator.RunAsync(new OperationRequest(CaptureSource.Selection, Trigger: Trigger));
        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection, DefaultModes.GrammarId, Trigger));
        await first;

        Assert.Equal([DefaultModes.GrammarPrompt], provider.Prompts);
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
    public async Task Rewrite_clipboard_never_pastes()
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
        settings.Capture.PasteResult = false;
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
        var onClipboard = Assert.Single(ui.Notifications);
        Assert.Equal((NotificationTexts.ClipboardOnly, NotificationKind.ClipboardOnly), (onClipboard.Message, onClipboard.Kind));
        Assert.Contains("Ctrl+V", onClipboard.Detail, StringComparison.Ordinal);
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
        Assert.Equal([("Cancelled", NotificationKind.Info, (string?)null)], ui.Notifications);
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
        var (coordinator, _, provider, ui) = Create(c => Captured(c, "NEW"), settings: AppConfig.CreateDefault());

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        Assert.Equal(0, ui.ChooseCalls);
        Assert.Equal([DefaultModes.ImprovePrompt], provider.Prompts);
    }

    [Fact]
    public async Task Declined_size_warning_sends_nothing()
    {
        var settings = DefaultMode();
        settings.Capture.CharacterLimit = 3;
        var (coordinator, _, provider, ui) = Create(c => Captured(c, "too long"), settings: settings);
        ui.ConfirmLong = false;

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        Assert.Empty(provider.Inputs);
    }

    // ---------------- Modes ----------------

    [Fact]
    public async Task A_mode_shortcut_uses_its_mode_without_the_popup()
    {
        var (coordinator, _, provider, ui) = Create(c => Captured(c, "NEW"), settings: Popup());

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection, DefaultModes.ProfessionalId));

        Assert.Equal(0, ui.ChooseCalls);
        Assert.Equal([DefaultModes.ProfessionalPrompt], provider.Prompts);
    }

    [Fact]
    public async Task A_mode_that_no_longer_exists_falls_back_to_the_default_mode()
    {
        var (coordinator, _, provider, _) = Create(c => Captured(c, "NEW"));

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection, "m-gone00"));

        Assert.Equal([DefaultModes.ImprovePrompt], provider.Prompts);
    }

    [Fact]
    public async Task The_popup_offers_every_mode_with_its_provider_and_uses_the_chosen_one()
    {
        var config = Popup();
        config.Modes.Add(new Mode { Id = "m-abc123", Name = "Translate", Prompt = "Translate.", Provider = ProviderIds.Gemini, Thinking = ThinkingLevel.Low });
        var (coordinator, _, provider, ui) = Create(c => Captured(c, "NEW"), settings: config);
        ui.ModeChoice = "m-abc123";

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Clipboard));

        Assert.Equal(5, ui.OfferedModes.Count);
        var translate = ui.OfferedModes[^1];
        Assert.Equal("Translate", translate.Name);
        Assert.Equal($"Gemini · {ProviderSettings.DefaultGeminiModel} · thinking low", translate.ProviderLabel);
        Assert.Equal(["Translate."], provider.Prompts);
        Assert.Equal(new RewriteSetup(ProviderIds.Gemini, ProviderSettings.DefaultGeminiModel, ThinkingLevel.Low), provider.Requests[0].Setup);
    }

    [Fact]
    public async Task A_mode_without_provider_or_model_uses_the_defaults()
    {
        var config = DefaultMode();
        config.Providers.Default = ProviderIds.Anthropic;
        config.Providers.ClaudeApi.Model = "claude-opus-5-5";
        var (coordinator, _, provider, _) = Create(c => Captured(c, "NEW"), settings: config);

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        Assert.Equal(new RewriteSetup(ProviderIds.Anthropic, "claude-opus-5-5", ThinkingLevel.Default), provider.Requests[0].Setup);
    }

    [Fact]
    public async Task Thinking_off_on_a_CLI_is_sent_as_default()
    {
        var config = DefaultMode();
        config.DefaultMode.Provider = ProviderIds.ClaudeCli;
        config.DefaultMode.Thinking = ThinkingLevel.Off;
        var (coordinator, _, provider, _) = Create(c => Captured(c, "NEW"), settings: config);

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        Assert.Equal(ThinkingLevel.Default, provider.Requests[0].Setup.Thinking);
    }

    // ---------------- Never a partial result (§3.3) ----------------

    [Fact]
    public async Task A_text_too_long_for_the_model_is_not_sent()
    {
        var (coordinator, clipboard, provider, ui, env) = CreateWithPaste();
        provider.ContextLimit = r => new ContextLimit("tiny-model", Tokens: 50);

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        Assert.Empty(provider.Inputs);
        Assert.Equal("new", clipboard.Text);
        Assert.Equal(0, clipboard.Writes);
        Assert.Empty(env.Pastes);
        var problem = Assert.Single(ui.Notifications);
        Assert.Equal((NotificationTexts.TooLong, NotificationKind.Error), (problem.Message, problem.Kind));
        Assert.Contains("too long for tiny-model", problem.Detail);
        Assert.Contains("Nothing was changed", problem.Detail);
        Assert.Equal(0, ui.Busy);
    }

    [Fact]
    public async Task A_text_that_fits_is_sent()
    {
        var (coordinator, _, provider, ui) = Create(c => Captured(c, "NEW"));
        provider.ContextLimit = _ => new ContextLimit("big-model", Tokens: 100_000);

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        Assert.Equal(["NEW"], provider.Inputs);
        Assert.DoesNotContain(ui.Notifications, n => n.Kind == NotificationKind.Error);
    }

    [Fact]
    public async Task An_incomplete_response_changes_nothing()
    {
        var (coordinator, clipboard, provider, ui, env) = CreateWithPaste();
        provider.Behavior = (_, _) => Task.FromResult(LlmResult.Fail(LlmFailure.Incomplete, ProviderParsers.SawPartOfText));

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        Assert.Equal(0, clipboard.Writes);
        Assert.Empty(env.Pastes);
        Assert.Null(coordinator.LastResult);
        Assert.Contains(ui.Notifications, n => n.Kind == NotificationKind.Error && n.Detail!.Contains("Nothing was changed"));
    }

    private static string LongText => string.Join(" ", Enumerable.Repeat("word", 120)); // 599 characters

    private static (OperationCoordinator, FakeClipboard, FakeProvider, FakeUi, FakeEnvironment) CreateWithLongSelection(
        string output, AppConfig? config = null)
    {
        var clipboard = new FakeClipboard("OLD");
        var provider = new FakeProvider { Behavior = (_, _) => Task.FromResult(LlmResult.Ok(output)) };
        var ui = new FakeUi();
        var env = new FakeEnvironment();
        var source = env.Foreground!.Window;
        var capture = new FakeCapture(() =>
            new CaptureResult(CaptureFailure.None, LongText, clipboard.Copy(LongText), source, "Code - Insiders"));
        var c = config ?? DefaultMode();
        var paster = new ResultPaster(env, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100));
        return (new OperationCoordinator(clipboard, capture, provider, ui, () => c, paster), clipboard, provider, ui, env);
    }

    [Fact]
    public async Task A_much_shorter_result_is_neither_copied_nor_pasted_without_asking()
    {
        var (coordinator, clipboard, _, ui, env) = CreateWithLongSelection("Short.");
        ui.LengthAnswer = LengthDecision.Discard;

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        var (check, canPaste) = Assert.Single(ui.LengthQuestions);
        Assert.True(check.IsShorter);
        Assert.True(canPaste);
        Assert.Equal(LongText, clipboard.Text);
        Assert.Equal(0, clipboard.Writes);
        Assert.Empty(env.Pastes);
        Assert.Equal("Short.", coordinator.LastResult); // still available on request
        Assert.Contains(ui.Notifications, n => n.Message.Contains("Copy last result"));
    }

    [Fact]
    public async Task Copy_only_copies_a_suspicious_result_without_pasting()
    {
        var (coordinator, clipboard, _, ui, env) = CreateWithLongSelection("Short.");
        ui.LengthAnswer = LengthDecision.CopyOnly;

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        Assert.Equal("Short.", clipboard.Text);
        Assert.Empty(env.Pastes);
    }

    [Fact]
    public async Task Paste_anyway_pastes_a_suspicious_result()
    {
        var (coordinator, clipboard, _, ui, env) = CreateWithLongSelection("Short.");
        ui.LengthAnswer = LengthDecision.Paste;

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        Assert.Equal("Short.", clipboard.Text);
        Assert.Single(env.Pastes);
    }

    [Fact]
    public async Task Paste_anyway_after_a_click_or_key_press_during_the_question_only_copies()
    {
        var (coordinator, clipboard, _, ui, env) = CreateWithLongSelection("Short.");
        ui.LengthAnswer = LengthDecision.Paste;
        ui.WhileAskingAboutLength = () => env.UserInput!(); // typed in the source app while the question was open

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        Assert.True(Assert.Single(ui.LengthQuestions).CanPaste);
        Assert.Equal("Short.", clipboard.Text);
        Assert.Empty(env.Pastes);
        Assert.Contains(ui.Notifications, n => n.Kind == NotificationKind.ClipboardOnly && n.Message == NotificationTexts.ClipboardOnly
            && n.Detail!.StartsWith("Result copied, not pasted: you clicked or typed while the question was open", StringComparison.Ordinal)
            && n.Detail.Contains("Ctrl+V", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Paste_anyway_without_input_during_the_question_pastes_through_the_first_watch()
    {
        var (coordinator, _, _, ui, env) = CreateWithLongSelection("Short.");
        ui.LengthAnswer = LengthDecision.Paste;
        var watched = new List<Action?>();
        ui.WhileAskingAboutLength = () => watched.Add(env.UserInput);

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        Assert.NotNull(Assert.Single(watched)); // the watch from before the question was still on
        Assert.Single(env.Pastes);
    }

    [Fact]
    public async Task After_user_input_the_length_question_offers_no_paste()
    {
        var (coordinator, _, provider, ui, env) = CreateWithLongSelection("Short.");
        provider.Behavior = (_, _) =>
        {
            env.UserInput!();
            return Task.FromResult(LlmResult.Ok("Short."));
        };
        ui.LengthAnswer = LengthDecision.Paste;

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        Assert.False(Assert.Single(ui.LengthQuestions).CanPaste);
        Assert.Empty(env.Pastes);
    }

    [Fact]
    public async Task A_mode_with_any_expected_length_is_not_checked()
    {
        var config = DefaultMode();
        config.DefaultMode.ExpectedLength = ExpectedLength.Any;
        var (coordinator, clipboard, _, ui, env) = CreateWithLongSelection("Short.", config);

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        Assert.Empty(ui.LengthQuestions);
        Assert.Equal("Short.", clipboard.Text);
        Assert.Single(env.Pastes);
    }

    [Fact]
    public async Task A_result_of_similar_length_is_used_without_asking()
    {
        var (coordinator, clipboard, _, ui, _) = CreateWithLongSelection(LongText.Replace("word", "Word", StringComparison.Ordinal));

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        Assert.Empty(ui.LengthQuestions);
        Assert.StartsWith("Word", clipboard.Text);
    }

    // ---------------- Notifications ----------------

    private static AppConfig NotificationsOff()
    {
        var config = AppConfig.CreateDefault();
        config.Interface.ShowNotifications = false;
        return config;
    }

    [Fact]
    public async Task With_notifications_off_a_done_or_cancelled_rewrite_shows_nothing()
    {
        var (coordinator, _, provider, ui, env) = CreateWithPaste(NotificationsOff());

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));
        Assert.Single(env.Pastes);

        var release = new TaskCompletionSource<LlmResult>();
        provider.Behavior = (_, _) => release.Task;
        var run = coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));
        coordinator.Cancel();
        release.SetResult(LlmResult.Ok("X"));
        await run;

        provider.Behavior = (t, _) => Task.FromResult(LlmResult.Ok(t)); // no changes needed
        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        Assert.Empty(ui.Notifications);
    }

    [Fact]
    public async Task With_notifications_off_a_result_only_on_the_clipboard_and_an_error_are_still_shown()
    {
        var (coordinator, _, provider, ui, env) = CreateWithPaste(NotificationsOff());
        provider.Behavior = (t, _) =>
        {
            env.UserInput!(); // typed while waiting: copied, not pasted
            return Task.FromResult(LlmResult.Ok(t.ToUpperInvariant()));
        };
        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        provider.Behavior = (_, _) => Task.FromResult(LlmResult.Fail(LlmFailure.Timeout));
        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        Assert.Equal([
            (NotificationTexts.ClipboardOnly, NotificationKind.ClipboardOnly),
            (NotificationTexts.RewriteFailed, NotificationKind.Error),
        ], ui.Notifications.Select(n => (n.Message, n.Kind)));
        Assert.Equal("The provider timed out.", ui.Notifications[1].Detail);
    }

    [Fact]
    public async Task A_failed_paste_keystroke_leaves_the_new_text_on_the_clipboard_and_says_so()
    {
        var (coordinator, clipboard, _, ui, env) = CreateWithPaste();
        env.PasteAccepted = false;

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        Assert.Equal("NEW", clipboard.Text);
        var notification = Assert.Single(ui.Notifications);
        Assert.Equal((NotificationTexts.ClipboardOnly, NotificationKind.ClipboardOnly), (notification.Message, notification.Kind));
        Assert.Contains(OperatingSystem.IsWindows() ? "Windows blocked the paste keystroke" : "the app didn't take it", notification.Detail, StringComparison.Ordinal);
    }
}
