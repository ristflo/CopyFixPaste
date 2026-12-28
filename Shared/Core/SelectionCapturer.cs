using CopyFixPaste.Configuration;

namespace CopyFixPaste.Core;

internal sealed class CaptureTimings
{
    public TimeSpan KeyReleaseTimeout { get; init; } = TimeSpan.FromMilliseconds(1500);
    public TimeSpan CopyTimeout { get; init; } = TimeSpan.FromMilliseconds(1200);
    /// <summary>Apps often put several formats on the clipboard one after another; wait until the sequence is quiet.</summary>
    public TimeSpan SettleTime { get; init; } = TimeSpan.FromMilliseconds(40);
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(15);
}

/// <summary>
/// "Rewrite selection": injects a copy keystroke into the foreground app and accepts the result only if
/// a fresh, readable text item arrives within a deadline while focus stays put. Never falls back to
/// whatever was already on the clipboard.
/// </summary>
internal sealed class SelectionCapturer : ISelectionCapture
{
    private static readonly string[] TerminalWindowClasses =
    [
        "ConsoleWindowClass", "CASCADIA_HOSTING_WINDOW_CLASS", "PseudoConsoleWindow", "mintty", "PuTTY", "VirtualConsoleClass",
    ];

    private readonly IInputEnvironment _env;
    private readonly IClipboardGateway _clipboard;
    private readonly CaptureTimings _timings;
    private readonly TimeProvider _time;

    public SelectionCapturer(IInputEnvironment env, IClipboardGateway clipboard, CaptureTimings? timings = null,
        TimeProvider? time = null)
    {
        _env = env;
        _clipboard = clipboard;
        _timings = timings ?? new CaptureTimings();
        _time = time ?? TimeProvider.System;
    }

    public static bool IsTerminal(ForegroundInfo fg, IEnumerable<string> noCopyKeystrokeApps) =>
        TerminalWindowClasses.Contains(fg.WindowClass, StringComparer.OrdinalIgnoreCase) ||
        noCopyKeystrokeApps.Any(app => string.Equals(StripExe(app), fg.ProcessName, StringComparison.OrdinalIgnoreCase));

    public async Task<CaptureResult> CaptureSelectionAsync(HotkeyChord? trigger, CaptureSettings settings, Func<Task> beforeCopy,
        CaptureResult? held, CancellationToken ct)
    {
        var fg = _env.GetForeground();
        if (fg is null || fg.Window == IntPtr.Zero) return CaptureResult.Fail(CaptureFailure.NoForegroundWindow);
        if (held is not null && (held.SourceWindow == IntPtr.Zero || !fg.Matches(held.SourceWindow, held.SourceFocus)))
            return CaptureResult.Fail(CaptureFailure.FocusChanged, fg.Window);
        if (fg.ProcessId == _env.SelfProcessId) return CaptureResult.Fail(CaptureFailure.OwnWindow, fg.Window);
        if (IsTerminal(fg, settings.NoKeystrokeApps)) return CaptureResult.Fail(CaptureFailure.TerminalBlocked, fg.Window);
        if (fg.IsElevated == true && !_env.SelfIsElevated) return CaptureResult.Fail(CaptureFailure.ElevatedTarget, fg.Window);

        // Wait for the physical trigger keys to be released, so the target sees plain Ctrl+C
        // rather than e.g. Ctrl+Shift+C.
        var keys = new List<int>(VirtualKeys.Modifiers);
        if (trigger is { } chord && chord.VirtualKey != 0) keys.Add(chord.VirtualKey);

        long start = _time.GetTimestamp();
        async Task<bool> ReleasedAsync()
        {
            while (_env.AnyKeyDown(keys))
            {
                if (_time.GetElapsedTime(start) > _timings.KeyReleaseTimeout) return false;
                await Task.Delay(_timings.PollInterval, _time, ct);
            }
            return true;
        }

        if (!await ReleasedAsync()) return CaptureResult.Fail(CaptureFailure.KeysHeld, fg.Window, focus: fg.Focus);
        await beforeCopy();
        // A key may have gone down again meanwhile.
        if (!await ReleasedAsync()) return CaptureResult.Fail(CaptureFailure.KeysHeld, fg.Window, focus: fg.Focus);

        ct.ThrowIfCancellationRequested();
        if (_env.GetForeground()?.Matches(fg.Window, fg.Focus) != true) return CaptureResult.Fail(CaptureFailure.FocusChanged, fg.Window);

        uint before = _clipboard.SequenceNumber;
        if (!_env.SendCopy(settings.KeystrokeStyle)) return CaptureResult.Fail(CaptureFailure.InputBlocked, fg.Window);

        bool elevationUnknown = fg.IsElevated is null;
        start = _time.GetTimestamp();
        uint lastSeen = before;
        var lastChange = TimeSpan.Zero;

        while (true)
        {
            await Task.Delay(_timings.PollInterval, _time, ct);

            if (_env.ForegroundWindow != fg.Window) return CaptureResult.Fail(CaptureFailure.FocusChanged, fg.Window);

            uint seq = _clipboard.SequenceNumber;
            if (seq != lastSeen)
            {
                lastSeen = seq;
                lastChange = _time.GetElapsedTime(start);
            }
            else if (seq != before && _time.GetElapsedTime(start) - lastChange >= _timings.SettleTime)
            {
                var read = await _clipboard.ReadTextAsync(ct);
                if (read.Status == ClipboardReadStatus.Busy) return CaptureResult.Fail(CaptureFailure.ClipboardBusy, fg.Window);
                if (_env.GetForeground()?.Matches(fg.Window, fg.Focus) != true) return CaptureResult.Fail(CaptureFailure.FocusChanged, fg.Window);
                if (_time.GetElapsedTime(start) > _timings.CopyTimeout) return CaptureResult.Fail(CaptureFailure.Timeout, fg.Window, elevationUnknown);

                // Changed again between settling and reading: keep waiting for it to settle.
                if (read.Sequence != lastSeen)
                {
                    lastSeen = read.Sequence;
                    lastChange = _time.GetElapsedTime(start);
                    continue;
                }

                if (read.Status == ClipboardReadStatus.NoText) return CaptureResult.Fail(CaptureFailure.NoText, fg.Window);

                var relation = _env.GetClipboardOwnerRelation(fg);
                if (_clipboard.SequenceNumber != read.Sequence) return CaptureResult.Fail(CaptureFailure.OtherSource, fg.Window);
                if (relation == ClipboardOwnerRelation.OtherApp &&
                    !fg.ProcessName.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
                {
                    return CaptureResult.Fail(CaptureFailure.OtherSource, fg.Window);
                }
                bool uncertain = relation != ClipboardOwnerRelation.SameApp;

                if (string.IsNullOrWhiteSpace(read.Text)) return CaptureResult.Fail(CaptureFailure.Empty, fg.Window);

                return new CaptureResult(CaptureFailure.None, read.Text, read.Sequence, fg.Window, fg.ProcessName, uncertain,
                    SourceFocus: fg.Focus);
            }

            if (_time.GetElapsedTime(start) > _timings.CopyTimeout)
                return CaptureResult.Fail(CaptureFailure.Timeout, fg.Window, elevationUnknown);
        }
    }

    private static string StripExe(string app)
    {
        var a = app.Trim();
        return a.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? a[..^4] : a;
    }
}
