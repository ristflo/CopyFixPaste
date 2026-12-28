using CopyFixPaste.Configuration;
using CopyFixPaste.Core;

namespace CopyFixPaste.Linux;

/// <summary>What copying the selection and pasting the result need from the desktop. Tests replace it.</summary>
internal interface IDesktopKeys
{
    /// <summary>False when the keys of the shortcut are still down after <paramref name="timeout"/>.</summary>
    Task<bool> WaitForReleaseAsync(TimeSpan timeout, CancellationToken ct);
    /// <summary>False when the desktop did not accept the keystroke.</summary>
    Task<bool> SendCopyAsync(KeystrokeStyle style);
    /// <summary>False when the desktop did not accept the keystroke, or no app fetched the text after it.</summary>
    Task<bool> SendPasteAsync(KeystrokeStyle style, CancellationToken ct);
}

/// <summary>
/// "Rewrite selection" on Wayland: presses the copy keys and accepts only a copy made after them. An app on Wayland
/// can't see which window is in front, so unlike on Windows this can't recognise a terminal, where Ctrl+C stops the
/// running program.
/// </summary>
internal sealed class PortalSelectionCapture(IDesktopKeys keys, IClipboardGateway clipboard, TimeProvider? time = null) : ISelectionCapture
{
    /// <summary>The desktop may report the release of the first key only; the others follow within this time.</summary>
    internal static readonly TimeSpan AfterRelease = TimeSpan.FromMilliseconds(150);

    private readonly CaptureTimings _timings = new();
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <remarks><paramref name="held"/> means nothing here: the wait for a second key, which leads to a second try, is Windows only.</remarks>
    public async Task<CaptureResult> CaptureSelectionAsync(HotkeyChord? trigger, CaptureSettings settings, Func<Task> beforeCopy,
        CaptureResult? held, CancellationToken cancellationToken)
    {
        if (!await keys.WaitForReleaseAsync(_timings.KeyReleaseTimeout, cancellationToken)) return CaptureResult.Fail(CaptureFailure.KeysHeld);
        await Task.Delay(AfterRelease, _time, cancellationToken);
        await beforeCopy();

        uint before = clipboard.SequenceNumber;
        if (!await keys.SendCopyAsync(settings.KeystrokeStyle)) return CaptureResult.Fail(CaptureFailure.InputBlocked);

        long start = _time.GetTimestamp();
        uint lastSeen = before;
        var lastChange = TimeSpan.Zero;
        while (true)
        {
            uint sequence = clipboard.SequenceNumber;
            if (sequence != lastSeen)
            {
                lastSeen = sequence;
                lastChange = _time.GetElapsedTime(start);
            }
            else if (sequence != before && _time.GetElapsedTime(start) - lastChange >= _timings.SettleTime)
            {
                var read = await clipboard.ReadTextAsync(cancellationToken);
                if (read.Status == ClipboardReadStatus.Busy) return CaptureResult.Fail(CaptureFailure.ClipboardBusy);
                if (read.Sequence == lastSeen)
                {
                    if (read.Status == ClipboardReadStatus.NoText) return CaptureResult.Fail(CaptureFailure.NoText);
                    if (string.IsNullOrWhiteSpace(read.Text)) return CaptureResult.Fail(CaptureFailure.Empty);
                    return new CaptureResult(CaptureFailure.None, read.Text, read.Sequence);
                }
                // Copied again while reading: wait until it settles.
            }

            if (_time.GetElapsedTime(start) > _timings.CopyTimeout) return CaptureResult.Fail(CaptureFailure.Timeout);
            await Task.Delay(_timings.PollInterval, _time, cancellationToken);
        }
    }
}

/// <summary>
/// Pastes the result into the app in front. Wayland shows this app neither which window that is nor whether the user
/// clicked or typed while waiting, so the checks that protect the paste on Windows are not possible here.
/// </summary>
internal sealed class PortalResultPaster(IDesktopKeys keys) : IResultPaster
{
    public IPasteWatch BeginWatch() => new NoWatch();

    public async Task<PasteOutcome> PasteAsync(CaptureResult capture, CaptureSettings settings, IPasteWatch watch,
        Func<bool> clipboardHoldsResult, CancellationToken ct)
    {
        if (!clipboardHoldsResult()) return PasteOutcome.ClipboardChanged;
        return await keys.SendPasteAsync(settings.KeystrokeStyle, ct) ? PasteOutcome.Pasted : PasteOutcome.Failed;
    }

    private sealed class NoWatch : IPasteWatch
    {
        public bool UserActed => false;
        public bool Watching => true; // as far as this app can: see above
        public Task Started => Task.CompletedTask;
        public void QuestionsAnswered() { }
        public void Dispose() { }
    }
}
