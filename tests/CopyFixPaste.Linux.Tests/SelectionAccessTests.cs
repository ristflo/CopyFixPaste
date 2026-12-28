using CopyFixPaste.Configuration;
using CopyFixPaste.Core;
using CopyFixPaste.Tests;

namespace CopyFixPaste.Linux.Tests;

public class SelectionAccessTests
{
    private sealed class FakeKeys : IDesktopKeys
    {
        public bool Released { get; set; } = true;
        public bool Accepted { get; set; } = true;
        public Action? OnCopy { get; set; }
        public List<string> Sent { get; } = [];

        public Task<bool> WaitForReleaseAsync(TimeSpan timeout, CancellationToken ct) => Task.FromResult(Released);

        public Task<bool> SendCopyAsync(KeystrokeStyle style)
        {
            Sent.Add($"copy {style}");
            OnCopy?.Invoke();
            return Task.FromResult(Accepted);
        }

        public Task<bool> SendPasteAsync(KeystrokeStyle style, CancellationToken ct)
        {
            Sent.Add($"paste {style}");
            return Task.FromResult(Accepted);
        }
    }

    private readonly FakeKeys _keys = new();
    private readonly FakeClipboard _clipboard = new("old text");
    private readonly FakeTime _time = new();

    private Task<CaptureResult> CaptureAsync(CaptureSettings? settings = null) =>
        new PortalSelectionCapture(_keys, _clipboard, _time).CaptureSelectionAsync(null, settings ?? new CaptureSettings(), () => Task.CompletedTask, null,
            CancellationToken.None);

    [Fact]
    public async Task The_text_copied_after_the_keystroke_is_captured()
    {
        _keys.OnCopy = () => _time.After(TimeSpan.FromMilliseconds(80), () => _clipboard.Copy("selected"));

        var result = await CaptureAsync();

        Assert.True(result.Success);
        Assert.Equal("selected", result.Text);
        Assert.Equal(_clipboard.SequenceNumber, result.Sequence);
        Assert.False(result.SourceUncertain);
    }

    [Fact]
    public async Task Text_that_was_on_the_clipboard_before_is_never_used()
    {
        var result = await CaptureAsync();

        Assert.Equal(CaptureFailure.Timeout, result.Failure);
        Assert.Null(result.Text);
    }

    [Fact]
    public async Task The_last_of_several_quick_copies_counts()
    {
        _keys.OnCopy = () =>
        {
            _time.After(TimeSpan.FromMilliseconds(30), () => _clipboard.Copy("first"));
            _time.After(TimeSpan.FromMilliseconds(60), () => _clipboard.Copy("second"));
        };

        Assert.Equal("second", (await CaptureAsync()).Text);
    }

    [Fact]
    public async Task Held_shortcut_keys_stop_the_capture_before_any_keystroke()
    {
        _keys.Released = false;

        Assert.Equal(CaptureFailure.KeysHeld, (await CaptureAsync()).Failure);
        Assert.Empty(_keys.Sent);
    }

    [Fact]
    public async Task A_refused_keystroke_is_reported()
    {
        _keys.Accepted = false;

        Assert.Equal(CaptureFailure.InputBlocked, (await CaptureAsync()).Failure);
    }

    [Fact]
    public async Task A_copied_image_is_no_text()
    {
        _keys.OnCopy = () => _clipboard.Copy(new FakeImage("photo"));

        Assert.Equal(CaptureFailure.NoText, (await CaptureAsync()).Failure);
    }

    [Fact]
    public async Task Copied_spaces_count_as_empty()
    {
        _keys.OnCopy = () => _clipboard.Copy("  \n ");

        Assert.Equal(CaptureFailure.Empty, (await CaptureAsync()).Failure);
    }

    [Fact]
    public async Task The_keystroke_of_the_settings_is_sent()
    {
        _keys.OnCopy = () => _clipboard.Copy("selected");
        var settings = new CaptureSettings { CopyKeystroke = CopyKeystrokes.CtrlInsert };

        var captured = await CaptureAsync(settings);
        var paster = new PortalResultPaster(_keys);
        var outcome = await paster.PasteAsync(captured, settings, paster.BeginWatch(), () => true, CancellationToken.None);

        Assert.Equal(PasteOutcome.Pasted, outcome);
        Assert.Equal(["copy Insert", "paste Insert"], _keys.Sent);
    }

    [Fact]
    public async Task Nothing_is_pasted_when_the_clipboard_no_longer_holds_the_result()
    {
        var paster = new PortalResultPaster(_keys);

        var outcome = await paster.PasteAsync(new CaptureResult(CaptureFailure.None, "x"), new CaptureSettings(), paster.BeginWatch(),
            () => false, CancellationToken.None);

        Assert.Equal(PasteOutcome.ClipboardChanged, outcome);
        Assert.Empty(_keys.Sent);
    }

    [Fact]
    public async Task A_paste_no_app_took_leaves_the_result_on_the_clipboard_and_says_so()
    {
        _keys.OnCopy = () => _clipboard.Copy("selected");
        var ui = new FakeUi();
        var config = AppConfig.CreateDefault();
        var keys = new RefusingPaste(_keys);
        var coordinator = new OperationCoordinator(_clipboard, new PortalSelectionCapture(keys, _clipboard, _time), new FakeProvider(), ui,
            () => config, new PortalResultPaster(keys));

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        Assert.Equal("SELECTED", _clipboard.Text);
        var notification = Assert.Single(ui.Notifications);
        Assert.Equal(NotificationKind.ClipboardOnly, notification.Kind);
    }

    private sealed class RefusingPaste(FakeKeys keys) : IDesktopKeys
    {
        public Task<bool> WaitForReleaseAsync(TimeSpan timeout, CancellationToken ct) => keys.WaitForReleaseAsync(timeout, ct);
        public Task<bool> SendCopyAsync(KeystrokeStyle style) => keys.SendCopyAsync(style);
        public Task<bool> SendPasteAsync(KeystrokeStyle style, CancellationToken ct) => Task.FromResult(false);
    }
}
