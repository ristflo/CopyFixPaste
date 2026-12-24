using CopyFixPaste.Configuration;

namespace CopyFixPaste.Core;

internal enum CaptureFailure
{
    None,
    NoForegroundWindow,
    OwnWindow,
    TerminalBlocked,
    ElevatedTarget,
    KeysHeld,
    FocusChanged,
    InputBlocked,
    Timeout,
    NoText,
    ClipboardBusy,
    OtherSource,
    Empty,
}

internal sealed record CaptureResult(
    CaptureFailure Failure,
    string? Text = null,
    uint Sequence = 0,
    IntPtr SourceWindow = default,
    string? SourceApp = null,
    bool SourceUncertain = false,
    bool TargetElevationUnknown = false,
    IntPtr SourceFocus = default)
{
    public bool Success => Failure == CaptureFailure.None && Text is not null;

    public static CaptureResult Fail(CaptureFailure failure, IntPtr window = default, bool elevationUnknown = false) =>
        new(failure, SourceWindow: window, TargetElevationUnknown: elevationUnknown);

    public string FailureMessage => Failure switch
    {
        CaptureFailure.NoForegroundWindow => "No active window. Nothing was sent.",
        CaptureFailure.OwnWindow => "Switch to the app with your text first.",
        CaptureFailure.TerminalBlocked => "Terminal detected, so no copy keystroke was sent. Copy the text, then use Rewrite clipboard.",
        CaptureFailure.ElevatedTarget => "That window runs as administrator. Copy the text, then use Rewrite clipboard.",
        CaptureFailure.KeysHeld => "Release the shortcut keys and try again.",
        CaptureFailure.FocusChanged => "Focus changed during capture. Nothing was sent.",
        CaptureFailure.InputBlocked => (OperatingSystem.IsWindows() ? "Windows blocked the copy keystroke." : "The copy keystroke could not be sent.") +
            " Copy the text, then use Rewrite clipboard.",
        CaptureFailure.Timeout when TargetElevationUnknown =>
            "The app copied nothing: no selection, or the window ignores input from normal apps.",
        CaptureFailure.Timeout => "The app copied nothing. Select text first.",
        CaptureFailure.NoText => "The clipboard has no text. Nothing was sent.",
        CaptureFailure.ClipboardBusy => "The clipboard is busy. Try again.",
        CaptureFailure.OtherSource => "Another app changed the clipboard during capture. Nothing was sent.",
        CaptureFailure.Empty => "The copied text is empty. Nothing was sent.",
        _ => "Capture failed. Nothing was sent.",
    };
}

internal interface ISelectionCapture
{
    Task<CaptureResult> CaptureSelectionAsync(HotkeyChord? trigger, CaptureSettings settings, CancellationToken cancellationToken);
}
