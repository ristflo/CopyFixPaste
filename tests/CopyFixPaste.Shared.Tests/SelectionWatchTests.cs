using CopyFixPaste.Configuration;
using CopyFixPaste.Core;

namespace CopyFixPaste.Tests;

/// <summary>
/// A whole rewrite with the real capture and paste: the user clicks, types or goes elsewhere between the shortcut and
/// the paste. The hooks themselves need a desktop and are not covered.
/// </summary>
public class SelectionWatchTests
{
    private static readonly HotkeyChord Trigger = TestChords.Parse(ShortcutSettings.DefaultRewriteSelection);
    private static readonly IntPtr Editor = new(420);

    private readonly FakeTime _time = new();
    private readonly FakeClipboard _clipboard = new("OLD");
    private readonly FakeProvider _provider = new();
    private readonly FakeUi _ui = new();
    private readonly FakeSecondKeys _keys = new();
    private readonly FakeEnvironment _env = new();
    private readonly AppConfig _config = AppConfig.CreateDefault();

    public SelectionWatchTests()
    {
        _env.Foreground = _env.Foreground! with { Focus = Editor };
        _env.OnSendCopy = () =>
        {
            _clipboard.Copy($"text of {_env.ForegroundWindow}");
            return true;
        };
    }

    private Task Run(CaptureSource source = CaptureSource.Selection)
    {
        var coordinator = new OperationCoordinator(_clipboard, new SelectionCapturer(_env, _clipboard, time: _time), _provider, _ui,
            () => _config, new ResultPaster(_env, time: _time), secondKeys: _keys);
        return coordinator.RunAsync(new OperationRequest(source, Trigger: Trigger)).WaitAsync(TimeSpan.FromSeconds(10));
    }

    private void WaitForSecondKey() => _config.Shortcuts.MainShortcutBehavior = MainShortcutBehavior.SecondKey;

    private void AssertOnlyCopied(string reason)
    {
        Assert.Empty(_env.Pastes);
        Assert.Equal("TEXT OF 42", _clipboard.Text);
        Assert.Contains(reason, Assert.Single(_ui.Notifications).Detail);
        Assert.Null(_env.UserInput); // no longer watched
    }

    [Fact]
    public async Task Without_input_the_result_is_pasted_and_the_watch_runs_from_before_the_copy()
    {
        bool watchedAtCopy = false;
        var copy = _env.OnSendCopy!;
        _env.OnSendCopy = () =>
        {
            watchedAtCopy = _env.UserInput is not null;
            return copy();
        };

        await Run();

        Assert.True(watchedAtCopy);
        Assert.Single(_env.Pastes);
        Assert.Equal(1, _env.Watches);
        Assert.Null(_env.UserInput);
    }

    [Fact]
    public async Task A_click_while_the_copy_settles_prevents_the_paste()
    {
        // In the same control, so that neither the window nor the focus changes.
        _time.After(TimeSpan.FromMilliseconds(30), () => _env.UserInput?.Invoke());

        await Run();

        AssertOnlyCopied("you clicked or typed");
    }

    [Fact]
    public async Task Typing_while_the_text_is_read_prevents_the_paste()
    {
        _clipboard.AfterRead = () => _env.UserInput?.Invoke();

        await Run();

        AssertOnlyCopied("you clicked or typed");
    }

    [Fact]
    public async Task Without_a_working_watch_the_result_is_only_copied()
    {
        _env.WatchStarts = Task.FromResult(false);

        await Run();

        AssertOnlyCopied("couldn't be checked");
    }

    [Fact]
    public async Task A_watch_that_starts_too_late_does_not_count()
    {
        var starts = new TaskCompletionSource<bool>();
        _env.WatchStarts = starts.Task;
        _provider.Behavior = (text, _) =>
        {
            starts.SetResult(true);
            return Task.FromResult(LlmResult.Ok(text.ToUpperInvariant()));
        };

        await Run();

        AssertOnlyCopied("couldn't be checked");
    }

    [Fact]
    public async Task Going_elsewhere_while_the_watch_starts_copies_nothing()
    {
        var starts = new TaskCompletionSource<bool>();
        _env.WatchStarts = starts.Task;

        var run = Run();
        _env.Foreground = _env.Foreground! with { Focus = new IntPtr(421) };
        starts.SetResult(true);
        await run;

        Assert.Equal(0, _env.SendCount);
        Assert.Empty(_provider.Inputs);
        Assert.Null(_env.UserInput);
    }

    [Fact]
    public async Task Nothing_is_watched_when_nothing_will_be_pasted()
    {
        await Run(CaptureSource.Clipboard);
        _config.Capture.PasteResult = false;
        await Run();

        Assert.Equal(0, _env.Watches);
        Assert.Equal(2, _provider.Inputs.Count);
    }

    [Fact]
    public async Task Keys_that_answer_a_question_before_sending_do_not_count_and_later_ones_do()
    {
        _config.Shortcuts.MainShortcutBehavior = MainShortcutBehavior.Popup;
        bool? whileAsking = null, whileWaiting = null;
        _ui.WhileChoosing = () => whileAsking = _env.OwnWindowKeysCount;
        _provider.Behavior = (text, _) =>
        {
            whileWaiting = _env.OwnWindowKeysCount;
            return Task.FromResult(LlmResult.Ok(text.ToUpperInvariant()));
        };

        await Run();

        Assert.False(whileAsking);
        Assert.True(whileWaiting);
        Assert.Single(_env.Pastes);
    }

    [Fact]
    public async Task The_watch_starts_only_when_the_second_key_wait_gives_the_keys_back()
    {
        WaitForSecondKey();

        var run = Run();
        Assert.Equal(1, _env.SendCount); // copied during the wait
        Assert.Equal(0, _env.Watches); // it would take the second key for typing
        _keys.Answer.SetResult(new(SecondKeyOutcome.DefaultMode));
        await run;

        Assert.Equal(1, _env.Watches);
        Assert.Single(_env.Pastes);
    }

    [Theory]
    [InlineData(99, 990)] // another window
    [InlineData(42, 421)] // another control of the same window
    public async Task A_second_try_copies_only_from_where_the_shortcut_was_pressed(int window, int focus)
    {
        // The shortcut's modifiers stay down for longer than the capture waits, and the user goes elsewhere meanwhile.
        WaitForSecondKey();
        _env.KeysDown = () => _time.Now < TimeSpan.FromSeconds(1.6);
        _time.After(TimeSpan.FromSeconds(1), () =>
            _env.Foreground = _env.Foreground! with { Window = new IntPtr(window), Focus = new IntPtr(focus) });
        _keys.Answer.SetResult(new(SecondKeyOutcome.DefaultMode, UserActed: true));

        await Run();

        Assert.Equal(0, _env.SendCount);
        Assert.Empty(_provider.Inputs);
        Assert.Equal("OLD", _clipboard.Text);
        Assert.Contains("Focus changed", Assert.Single(_ui.Notifications).Detail);
    }

    [Fact]
    public async Task A_second_try_in_the_same_control_is_pasted()
    {
        WaitForSecondKey();
        _env.KeysDown = () => _time.Now < TimeSpan.FromSeconds(1.6);
        _keys.Answer.SetResult(new(SecondKeyOutcome.DefaultMode));

        await Run();

        Assert.Equal(1, _env.SendCount);
        Assert.Single(_env.Pastes);
    }
}
