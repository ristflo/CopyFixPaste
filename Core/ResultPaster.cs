using CopyFixPaste.Configuration;

namespace CopyFixPaste.Core;

internal enum PasteOutcome
{
    Pasted,
    /// <summary>The user clicked or typed while waiting; the caret or selection may have moved.</summary>
    UserActed,
    /// <summary>The source window or its focused control is no longer in front.</summary>
    FocusChanged,
    KeysHeld,
    /// <summary>The clipboard no longer holds the result, or the operation was superseded.</summary>
    ClipboardChanged,
    Failed,
}

internal interface IPasteWatch : IDisposable
{
    bool UserActed { get; }
}

internal interface IResultPaster
{
    /// <summary>Starts noting user clicks and key presses; call right before waiting for the provider.</summary>
    IPasteWatch BeginWatch();

    /// <summary>
    /// Pastes the clipboard over the original selection if that is still safe. <paramref name="clipboardHoldsResult"/>
    /// is checked immediately before the paste keystroke.
    /// </summary>
    Task<PasteOutcome> PasteAsync(CaptureResult capture, CaptureSettings settings, IPasteWatch watch, Func<bool> clipboardHoldsResult,
        CancellationToken ct);
}

/// <summary>
/// Pastes the rewritten text back into the app it came from, replacing the selection. It refuses when the
/// user clicked or typed in the meantime or the original window can't be brought back, so text never
/// lands somewhere unexpected; the result then simply stays on the clipboard.
/// </summary>
internal sealed class ResultPaster : IResultPaster
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(15);

    private readonly IInputEnvironment _env;
    private readonly TimeSpan _activationTimeout;
    private readonly TimeSpan _keyReleaseTimeout;
    private readonly TimeProvider _time;

    public ResultPaster(IInputEnvironment env, TimeSpan? activationTimeout = null, TimeSpan? keyReleaseTimeout = null,
        TimeProvider? time = null)
    {
        _env = env;
        _activationTimeout = activationTimeout ?? TimeSpan.FromMilliseconds(600);
        _keyReleaseTimeout = keyReleaseTimeout ?? TimeSpan.FromSeconds(1);
        _time = time ?? TimeProvider.System;
    }

    public IPasteWatch BeginWatch() => new Watch(_env);

    public async Task<PasteOutcome> PasteAsync(CaptureResult capture, CaptureSettings settings, IPasteWatch watch,
        Func<bool> clipboardHoldsResult, CancellationToken ct)
    {
        if (watch.UserActed) return PasteOutcome.UserActed;
        if (capture.SourceWindow == IntPtr.Zero) return PasteOutcome.FocusChanged;

        // After the mode popup closes, bring the source window back to the front.
        if (_env.ForegroundWindow != capture.SourceWindow)
        {
            _env.ActivateWindow(capture.SourceWindow);
            long activation = _time.GetTimestamp();
            while (_env.ForegroundWindow != capture.SourceWindow)
            {
                if (_time.GetElapsedTime(activation) > _activationTimeout) return PasteOutcome.FocusChanged;
                await Task.Delay(PollInterval, _time, ct);
            }
        }

        var fg = _env.GetForeground();
        if (fg?.Window != capture.SourceWindow) return PasteOutcome.FocusChanged;
        if (capture.SourceFocus != IntPtr.Zero && fg.Focus != IntPtr.Zero && fg.Focus != capture.SourceFocus)
            return PasteOutcome.FocusChanged;

        long release = _time.GetTimestamp();
        while (_env.AnyKeyDown(VirtualKeys.Modifiers))
        {
            if (_time.GetElapsedTime(release) > _keyReleaseTimeout) return PasteOutcome.KeysHeld;
            await Task.Delay(PollInterval, _time, ct);
        }

        if (watch.UserActed) return PasteOutcome.UserActed;
        if (!clipboardHoldsResult()) return PasteOutcome.ClipboardChanged;

        return _env.SendPaste(settings.KeystrokeStyle) ? PasteOutcome.Pasted : PasteOutcome.Failed;
    }

    private sealed class Watch : IPasteWatch
    {
        private readonly IDisposable _subscription;
        private volatile bool _userActed;

        public Watch(IInputEnvironment env) => _subscription = env.WatchUserInput(() => _userActed = true);

        public bool UserActed => _userActed;

        public void Dispose() => _subscription.Dispose();
    }
}
