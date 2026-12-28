using CopyFixPaste.Configuration;
using CopyFixPaste.Core;

namespace CopyFixPaste.Tests;

public class SelectionCapturerTests
{
    private static readonly CaptureTimings Fast = new()
    {
        KeyReleaseTimeout = TimeSpan.FromMilliseconds(200),
        CopyTimeout = TimeSpan.FromMilliseconds(400),
        SettleTime = TimeSpan.FromMilliseconds(20),
        PollInterval = TimeSpan.FromMilliseconds(5),
    };

    private readonly FakeTime _time = new();

    private Task<CaptureResult> Capture(FakeEnvironment env, FakeClipboard clipboard, CaptureSettings? settings = null) =>
        new SelectionCapturer(env, clipboard, Fast, _time).CaptureSelectionAsync(null, settings ?? new CaptureSettings(), () => Task.CompletedTask, null,
            CancellationToken.None);

    [Fact]
    public async Task Control_that_ignores_copy_times_out_instead_of_using_old_text()
    {
        var clipboard = new FakeClipboard("OLD");
        var env = new FakeEnvironment();

        var result = await Capture(env, clipboard);

        Assert.Equal(CaptureFailure.Timeout, result.Failure);
        Assert.Null(result.Text);
        Assert.Equal(1, env.SendCount);
        Assert.True(_time.Now > Fast.CopyTimeout); // it waited the whole deadline on the test clock
    }

    [Fact]
    public async Task Delayed_copy_is_captured()
    {
        var clipboard = new FakeClipboard("OLD");
        var env = new FakeEnvironment();
        env.OnSendCopy = () =>
        {
            _time.After(TimeSpan.FromMilliseconds(150), () => clipboard.Copy("NEW"));
            return true;
        };

        var result = await Capture(env, clipboard);

        Assert.True(result.Success, result.Failure.ToString());
        Assert.Equal("NEW", result.Text);
        Assert.Equal(clipboard.SequenceNumber, result.Sequence);
        Assert.False(result.SourceUncertain);
    }

    [Fact]
    public async Task Copy_from_another_app_during_capture_is_rejected()
    {
        var clipboard = new FakeClipboard("OLD");
        var env = new FakeEnvironment();
        env.OnSendCopy = () =>
        {
            env.ClipboardOwner = "SomeOtherApp";
            clipboard.Copy("OTHER");
            return true;
        };

        var result = await Capture(env, clipboard);

        Assert.Equal(CaptureFailure.OtherSource, result.Failure);
        Assert.Null(result.Text);
    }

    [Fact]
    public async Task Identical_text_copied_twice_is_accepted()
    {
        var clipboard = new FakeClipboard("NEW");
        var env = new FakeEnvironment { OnSendCopy = null };
        env.OnSendCopy = () => { clipboard.Copy("NEW"); return true; };

        var result = await Capture(env, clipboard);

        Assert.True(result.Success);
        Assert.Equal("NEW", result.Text);
    }

    [Theory]
    [InlineData("WindowsTerminal", "CASCADIA_HOSTING_WINDOW_CLASS")]
    [InlineData("conhost", "ConsoleWindowClass")]
    [InlineData("wezterm-gui", "org.wezfurlong.wezterm")]
    public async Task Terminals_never_receive_a_copy_keystroke(string process, string windowClass)
    {
        var clipboard = new FakeClipboard("OLD");
        var env = new FakeEnvironment { Foreground = new(new IntPtr(7), 77, process, windowClass, false) };

        var result = await Capture(env, clipboard);

        Assert.Equal(CaptureFailure.TerminalBlocked, result.Failure);
        Assert.Equal(0, env.SendCount);
    }

    [Fact]
    public async Task User_listed_apps_never_receive_a_copy_keystroke()
    {
        var env = new FakeEnvironment();
        var settings = new CaptureSettings { NoKeystrokeApps = ["Code - Insiders.exe"] };

        var result = await Capture(env, new FakeClipboard("OLD"), settings);

        Assert.Equal(CaptureFailure.TerminalBlocked, result.Failure);
        Assert.Equal(0, env.SendCount);
    }

    [Fact]
    public async Task Held_trigger_keys_abort_without_sending()
    {
        var env = new FakeEnvironment { KeysDown = () => true };
        var result = await Capture(env, new FakeClipboard("OLD"));
        Assert.Equal(CaptureFailure.KeysHeld, result.Failure);
        Assert.Equal(0, env.SendCount);
    }

    [Fact]
    public async Task Keys_released_shortly_after_trigger_are_fine()
    {
        var clipboard = new FakeClipboard("OLD");
        var releaseAt = TimeSpan.FromMilliseconds(60);
        var env = new FakeEnvironment { KeysDown = () => _time.Now < releaseAt };
        env.OnSendCopy = () => { clipboard.Copy("NEW"); return true; };

        var result = await Capture(env, clipboard);

        Assert.True(result.Success, result.Failure.ToString());
    }

    [Fact]
    public async Task A_different_control_after_key_release_never_receives_copy()
    {
        var env = new FakeEnvironment();
        env.Foreground = env.Foreground! with { Focus = new IntPtr(5) };
        env.KeysDown = () => _time.Now < TimeSpan.FromMilliseconds(10);
        _time.After(TimeSpan.FromMilliseconds(5), () => env.Foreground = env.Foreground with { Focus = new IntPtr(8) });

        var result = await Capture(env, new FakeClipboard());

        Assert.Equal(CaptureFailure.FocusChanged, result.Failure);
        Assert.Equal(0, env.SendCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_change_during_the_read_invalidates_the_capture(bool focusChanged)
    {
        var clipboard = new FakeClipboard();
        var env = new FakeEnvironment { OnSendCopy = () => { clipboard.Copy("selected"); return true; } };
        clipboard.AfterRead = () =>
        {
            if (focusChanged) env.Foreground = null;
            else clipboard.Copy("different");
        };

        var result = await Capture(env, clipboard);
        Assert.Equal(focusChanged ? CaptureFailure.FocusChanged : CaptureFailure.OtherSource, result.Failure);
        Assert.Null(result.Text);
    }

    [Fact]
    public async Task Focus_change_during_capture_aborts()
    {
        var clipboard = new FakeClipboard("OLD");
        var env = new FakeEnvironment();
        env.OnSendCopy = () =>
        {
            env.Foreground = env.Foreground! with { Window = new IntPtr(99) };
            clipboard.Copy("NEW");
            return true;
        };

        var result = await Capture(env, clipboard);

        Assert.Equal(CaptureFailure.FocusChanged, result.Failure);
    }

    [Fact]
    public async Task Elevated_target_is_reported_before_sending()
    {
        var env = new FakeEnvironment { Foreground = new(new IntPtr(5), 55, "notepad", "Notepad", true) };
        var result = await Capture(env, new FakeClipboard("OLD"));
        Assert.Equal(CaptureFailure.ElevatedTarget, result.Failure);
        Assert.Equal(0, env.SendCount);
    }

    [Fact]
    public async Task Blocked_input_is_a_capture_failure()
    {
        var env = new FakeEnvironment { OnSendCopy = () => false };
        var result = await Capture(env, new FakeClipboard("OLD"));
        Assert.Equal(CaptureFailure.InputBlocked, result.Failure);
    }

    [Fact]
    public async Task Unknown_clipboard_owner_marks_the_source_uncertain()
    {
        var clipboard = new FakeClipboard("OLD");
        var env = new FakeEnvironment { ClipboardOwner = null };
        env.OnSendCopy = () => { clipboard.Copy("NEW"); return true; };

        var result = await Capture(env, clipboard);

        Assert.True(result.Success);
        Assert.True(result.SourceUncertain);
    }

    [Fact]
    public async Task Copy_written_by_a_child_process_of_the_focused_app_is_accepted()
    {
        // e.g. a WebView2 app whose msedgewebview2.exe helper owns the clipboard
        var clipboard = new FakeClipboard("OLD");
        var env = new FakeEnvironment
        {
            Foreground = new(new IntPtr(8), 88, "Codex", "Chrome_WidgetWin_1", false),
            ClipboardOwner = "msedgewebview2",
            Relation = ClipboardOwnerRelation.SameApp,
        };
        env.OnSendCopy = () => { clipboard.Copy("from panel"); return true; };

        var result = await Capture(env, clipboard);

        Assert.True(result.Success, result.Failure.ToString());
        Assert.False(result.SourceUncertain);
        Assert.Equal("from panel", result.Text);
    }

    [Theory]
    [InlineData("Code - Insiders")]   // editor and the Claude Code / Codex / Antigravity webview panels
    [InlineData("chrome")]            // ChatGPT in a browser
    [InlineData("msedge")]
    [InlineData("Codex")]             // Codex desktop app
    public async Task Supported_apps_are_not_treated_as_terminals(string process)
    {
        var clipboard = new FakeClipboard("OLD");
        var env = new FakeEnvironment
        {
            Foreground = new(new IntPtr(9), 99, process, "Chrome_WidgetWin_1", false),
            ClipboardOwner = process,
        };
        env.OnSendCopy = () => { clipboard.Copy("selected"); return true; };

        var result = await Capture(env, clipboard);

        Assert.True(result.Success, result.Failure.ToString());
        Assert.Equal(1, env.SendCount);
    }

    [Fact]
    public async Task Non_text_copy_is_not_text()
    {
        var clipboard = new FakeClipboard("OLD");
        var env = new FakeEnvironment();
        env.OnSendCopy = () => { clipboard.Copy(new FakeImage("png")); return true; };

        var result = await Capture(env, clipboard);

        Assert.Equal(CaptureFailure.NoText, result.Failure);
    }

    [Fact]
    public async Task Own_window_is_refused()
    {
        var env = new FakeEnvironment { SelfProcessId = 4242 };
        var result = await Capture(env, new FakeClipboard("OLD"));
        Assert.Equal(CaptureFailure.OwnWindow, result.Failure);
        Assert.Equal(0, env.SendCount);
    }
}
