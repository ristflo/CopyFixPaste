using System.Diagnostics;
using CopyFixPaste.Configuration;
using CopyFixPaste.Services;

namespace CopyFixPaste.Core;

internal enum CaptureSource
{
    /// <summary>Send a copy keystroke to the focused app, then use the fresh clipboard text.</summary>
    Selection,
    /// <summary>Use what the user already copied; never sends keystrokes.</summary>
    Clipboard,
}

/// <param name="ModeId">The mode to use. Null for the two main shortcuts, which ask or use the default mode.</param>
/// <param name="Trigger">The shortcut that started it; null from the tray menu.</param>
internal sealed record OperationRequest(CaptureSource Source, string? ModeId = null, HotkeyChord? Trigger = null);

/// <summary>
/// Runs one rewrite: capture (while waiting for a second key, if set), confirmation and mode choice, the check that the text fits the model, the provider
/// call, the check of the result's length, clipboard commit and paste-back. The working indicator is shown from
/// the provider call until the result is delivered, and stands still during the wait for a second key. Only one operation is current: starting a new one cancels and
/// invalidates the previous one. A result reaches the clipboard only if the operation is still current and the
/// clipboard still holds the captured item; otherwise it is kept in <see cref="LastResult"/> for an explicit
/// "Copy last result". A result never replaces the text in part: the whole text is sent, and a result that is
/// incomplete, or suspiciously short or long, is not used without the user's say.
/// </summary>
/// <remarks>
/// Call <see cref="RunAsync"/>, <see cref="Cancel"/> and <see cref="CopyLastResultAsync"/> on the UI thread,
/// because they show windows through <see cref="IOperationUi"/>. <see cref="Shutdown"/> may be called from any thread.
/// </remarks>
internal sealed class OperationCoordinator
{
    private readonly IClipboardGateway _clipboard;
    private readonly ISelectionCapture _capture;
    private readonly ITextProvider _provider;
    private readonly IOperationUi _ui;
    private readonly Func<AppConfig> _config;
    private readonly IResultPaster? _paster;
    private readonly IRewriteStatistics? _statistics;
    private readonly ISecondKeyListener? _secondKeys;

    private long _generation;
    private CancellationTokenSource? _active;
    private volatile bool _shutdown;
    private string? _lastResult;

    /// <param name="Detail">Why, for a notification whose own text is short.</param>
    private readonly record struct Notification(string Message, NotificationKind Kind, string? Detail = null)
    {
        /// <summary>Something went wrong; <paramref name="what"/> is one of <see cref="NotificationTexts"/>, <paramref name="detail"/> says why.</summary>
        public static Notification Problem(string what, string detail) => new(what, NotificationKind.Error, detail);

        /// <summary>The result is on the clipboard, but it couldn't replace the text; <paramref name="detail"/> says why.</summary>
        public static Notification ClipboardOnly(string detail) => new(NotificationTexts.ClipboardOnly, NotificationKind.ClipboardOnly, detail);
    }

    /// <summary>The provider's answer: text to deliver, or why there is none.</summary>
    private sealed record Rewritten(string? Output = null, Notification? Stop = null, string? TooLong = null);

    /// <param name="secondKeys">Null where keys can't be intercepted: the main shortcuts then never wait for a second key.</param>
    public OperationCoordinator(IClipboardGateway clipboard, ISelectionCapture capture, ITextProvider provider,
        IOperationUi ui, Func<AppConfig> config, IResultPaster? paster = null, IRewriteStatistics? statistics = null,
        ISecondKeyListener? secondKeys = null)
    {
        _clipboard = clipboard;
        _capture = capture;
        _provider = provider;
        _ui = ui;
        _config = config;
        _paster = paster;
        _statistics = statistics;
        _secondKeys = secondKeys;
    }

    public string? LastResult => Volatile.Read(ref _lastResult);

    /// <summary>True from the start of a rewrite until it has pasted, copied or given up. An update waits for this.</summary>
    public bool IsBusy => Volatile.Read(ref _active) is not null;

    public async Task RunAsync(OperationRequest request)
    {
        if (_shutdown) return;

        var cts = new CancellationTokenSource();
        TryCancel(Interlocked.Exchange(ref _active, cts));
        long generation = Interlocked.Increment(ref _generation);
        var ct = cts.Token;

        bool IsCurrent() => !_shutdown && Interlocked.Read(ref _generation) == generation && !ct.IsCancellationRequested;

        var config = _config();
        IntPtr notifyWindow = IntPtr.Zero;
        var stage = "capture";

        // From the wait for a second key the indicator stays until the rewrite sets it in motion, unless the user is
        // asked or told something before that.
        bool indicatorWaits = false;
        void ReleaseWaitingIndicator()
        {
            if (!indicatorWaits) return;
            indicatorWaits = false;
            _ui.SetSecondKeyWait(false);
        }

        // Clicks and typing from the copy on can move the caret, so pasting afterwards could put the text somewhere else.
        bool paste = request.Source == CaptureSource.Selection && config.Capture.PasteResult && _paster is not null;
        using var watch = paste ? new SelectionWatch(_paster!) : null;

        try
        {
            // The wait for a second key and the capture run at the same time, so the wait costs as little as possible.
            // The wait comes first: its time must not depend on how long the capture or the indicator take to start.
            var choosing = WaitForSecondKey(request, config, watch, ct);
            var capturing = CaptureAsync(request, config, watch, held: null, ct);
            SecondKeyChoice? choice = null;
            if (choosing is not null)
            {
                stage = "second-key";
                indicatorWaits = true;
                _ui.SetSecondKeyWait(true);
                choice = await choosing;
                Diagnostics.Log(stage, choice.Outcome.ToString());
                if (!IsCurrent()) return;
                if (choice.Outcome == SecondKeyOutcome.Cancelled)
                {
                    TryCancel(cts); // also ends a capture that still runs
                    ReleaseWaitingIndicator();
                    Show(new("Cancelled", NotificationKind.Info), notifyWindow);
                    return;
                }
                if (choice.UserActed) watch?.NoteInput();
                request = request with { ModeId = choice.ModeId };
                stage = "capture";
            }

            var capture = await capturing;
            // The shortcut's modifiers may stay down until the second key is pressed, longer than a capture waits for them.
            // The second try copies only from the control the shortcut was pressed in.
            if (choice is not null && capture.Failure == CaptureFailure.KeysHeld && IsCurrent())
                capture = await CaptureAsync(request, config, watch, held: capture, ct);

            notifyWindow = capture.SourceWindow;
            if (!IsCurrent()) return;

            if (!capture.Success)
            {
                Diagnostics.Log("capture", $"{request.Source} failed: {capture.Failure}");
                ReleaseWaitingIndicator();
                Show(Notification.Problem(NotificationTexts.NoText, capture.FailureMessage), notifyWindow);
                return;
            }
            Diagnostics.Log("capture", $"{request.Source} ok: {capture.Text!.Length} chars, uncertain source: {capture.SourceUncertain}");

            stage = "confirm";
            var mode = await ConfirmAndChooseModeAsync(request, capture, config, ReleaseWaitingIndicator, IsCurrent, ct);
            if (mode is null || !IsCurrent()) return;
            watch?.QuestionsAnswered();
            var rewrite = new RewriteRequest(capture.Text!, mode.Prompt, config.Resolve(mode));

            stage = "rewrite";
            Rewritten rewritten;
            LengthCheck? suspicious = null;
            Notification? outcome = null;
            _ui.SetBusy(true, EstimateDuration(rewrite));
            ReleaseWaitingIndicator(); // after SetBusy, so that it never disappears in between
            try
            {
                rewritten = await RewriteAsync(rewrite, config, IsCurrent, ct);
                if (rewritten.Output is { } output)
                {
                    suspicious = LengthRule.Check(mode.ExpectedLength, rewrite.Text, output);
                    if (suspicious is null) outcome = await DeliverAsync(capture, output, config, watch, IsCurrent, ct);
                }
            }
            finally
            {
                _ui.SetBusy(false);
            }
            if (!IsCurrent()) return;

            if (rewritten.TooLong is { } tooLong)
            {
                Show(Notification.Problem(NotificationTexts.TooLong, tooLong), notifyWindow);
                return;
            }
            if (suspicious is not null)
            {
                stage = "length";
                outcome = await DecideAboutLengthAsync(capture, rewritten.Output!, suspicious, config, watch, IsCurrent, ct);
            }
            outcome ??= rewritten.Stop;

            if (outcome is { } o && IsCurrent()) Show(o, notifyWindow);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Diagnostics.Log(stage, "cancelled");
        }
        catch (Exception ex)
        {
            Diagnostics.Error(stage, ex);
            ReleaseWaitingIndicator();
            if (IsCurrent())
            {
                var where = Diagnostics.LogDirectory is { } folder ? $" Details are in {folder}." : "";
                Show(Notification.Problem(NotificationTexts.RewriteFailed, "Unexpected error." + where), notifyWindow);
            }
        }
        finally
        {
            ReleaseWaitingIndicator();
            Interlocked.CompareExchange(ref _active, null, cts);
            cts.Dispose();
        }
    }

    /// <summary>Cancels the running operation, if there is one, and says so. It then writes and pastes nothing.</summary>
    public void Cancel()
    {
        var active = Interlocked.Exchange(ref _active, null);
        if (active is null) return;

        TryCancel(active);
        // The operation itself ends silently, because it is no longer current.
        Show(new("Cancelled", NotificationKind.Info), IntPtr.Zero);
    }

    /// <summary>Explicit user action: writes the last completed result regardless of clipboard state.</summary>
    public async Task<ClipboardWriteStatus> CopyLastResultAsync(IntPtr notifyWindow = default)
    {
        var text = LastResult;
        if (text is null)
        {
            Show(new("No result yet", NotificationKind.Info), notifyWindow);
            return ClipboardWriteStatus.Failed;
        }

        var (status, _) = await _clipboard.WriteTextAsync(text, null, _config().Clipboard.KeepHistory, () => !_shutdown);
        Show(status == ClipboardWriteStatus.Written
            ? new("Result copied", NotificationKind.Success)
            : Notification.Problem(NotificationTexts.NotCopied, "Couldn't write to the clipboard."), notifyWindow);
        return status;
    }

    /// <summary>
    /// Shows a notification. Those that only confirm (done, cancelled, no changes) are left out when the user turned
    /// notifications off; a result only on the clipboard and an error are always shown.
    /// </summary>
    private void Show(Notification notification, IntPtr window)
    {
        if (notification.Kind is NotificationKind.Success or NotificationKind.Info && !_config().Interface.ShowNotifications) return;
        _ui.Notify(notification.Message, notification.Kind, window, notification.Detail);
    }

    /// <summary>Cancels the active operation and invalidates every pending clipboard write.</summary>
    public void Shutdown()
    {
        _shutdown = true;
        TryCancel(Interlocked.Exchange(ref _active, null));
    }

    /// <summary>Starts the wait for a second key, or returns null when this rewrite doesn't wait for one.</summary>
    private Task<SecondKeyChoice>? WaitForSecondKey(OperationRequest request, AppConfig config, SelectionWatch? watch, CancellationToken ct)
    {
        var shortcuts = config.Shortcuts;
        if (_secondKeys is null || shortcuts.MainShortcutBehavior != MainShortcutBehavior.SecondKey ||
            request is not { ModeId: null, Trigger: { } trigger })
        {
            return null;
        }
        int wait = Math.Clamp(shortcuts.SecondKeyWaitMs, ShortcutSettings.MinSecondKeyWaitMs, ShortcutSettings.MaxSecondKeyWaitMs);
        watch?.KeysTaken();
        return _secondKeys.WaitAsync(trigger, config.SecondKeys(), TimeSpan.FromMilliseconds(wait),
            () => watch?.KeysReleasedAsync(ct) ?? Task.CompletedTask, ct);
    }

    private Task<CaptureResult> CaptureAsync(OperationRequest request, AppConfig config, SelectionWatch? watch, CaptureResult? held,
        CancellationToken ct) =>
        request.Source == CaptureSource.Selection
            ? _capture.CaptureSelectionAsync(request.Trigger, config.Capture, () => watch?.BeforeCopyAsync(ct) ?? Task.CompletedTask, held, ct)
            : ReadCopiedTextAsync(ct);

    private async Task<CaptureResult> ReadCopiedTextAsync(CancellationToken ct)
    {
        var read = await _clipboard.ReadTextAsync(ct);
        return read.Status switch
        {
            ClipboardReadStatus.Busy => CaptureResult.Fail(CaptureFailure.ClipboardBusy),
            ClipboardReadStatus.NoText => CaptureResult.Fail(CaptureFailure.NoText),
            _ when string.IsNullOrWhiteSpace(read.Text) => CaptureResult.Fail(CaptureFailure.Empty),
            _ => new CaptureResult(CaptureFailure.None, read.Text, read.Sequence),
        };
    }

    /// <summary>
    /// Asks whatever must be asked before the text leaves the machine. Returns the mode to use, or null when the
    /// user declined.
    /// </summary>
    /// <param name="beforeAsking">Runs before each question.</param>
    private async Task<Mode?> ConfirmAndChooseModeAsync(OperationRequest request, CaptureResult capture, AppConfig config,
        Action beforeAsking, Func<bool> isCurrent, CancellationToken ct)
    {
        string text = capture.Text!;
        int limit = config.Capture.CharacterLimit;
        if (text.Length > limit)
        {
            beforeAsking();
            if (!await _ui.ConfirmLongTextAsync(text.Length, limit, ct)) return null;
        }
        if (!isCurrent()) return null;

        var mode = config.FindMode(request.ModeId);
        if (request.ModeId is not null && mode is null) Diagnostics.Log("confirm", "the shortcut's mode no longer exists; using the default mode");
        mode ??= config.DefaultMode;

        SendPreview Preview(Mode m) => new(text, config.Resolve(m).Label, capture.SourceApp, capture.SourceUncertain);
        bool needsConfirmation = capture.SourceUncertain || config.Capture.ConfirmBeforeSending;

        if (request.ModeId is null && config.Shortcuts.MainShortcutBehavior == MainShortcutBehavior.Popup)
        {
            var choices = config.Modes.Select(m => new ModeChoice(m.Id, m.Name, config.Resolve(m).Label)).ToList();
            beforeAsking();
            var chosen = await _ui.ChooseModeAsync(Preview(config.DefaultMode), choices, ct);
            if (chosen is null || !isCurrent()) return null;
            mode = config.FindMode(chosen);
            if (mode is null) return null;
            if (_ui.ModeChoiceConfirmsSend) needsConfirmation = false;
        }

        if (needsConfirmation)
        {
            beforeAsking();
            if (!await _ui.ConfirmSendAsync(Preview(mode), ct)) return null;
        }
        return mode;
    }

    /// <summary>
    /// Checks that the whole text fits the model, then sends it. Nothing is sent when it doesn't fit: a model that
    /// saw only part of the text would return a result that replaces all of it.
    /// </summary>
    /// <remarks>
    /// The network waits of both calls reach the working indicator: the check opens the connection to a local server,
    /// the rewrite the one to an API. Setting the listener here keeps it to this call, since this method is async.
    /// </remarks>
    private async Task<Rewritten> RewriteAsync(RewriteRequest rewrite, AppConfig config, Func<bool> isCurrent, CancellationToken ct)
    {
        var waits = new WaitListener(_ui, isCurrent);
        NetworkWaits.Current = waits;
        try
        {
            return await CheckAndSendAsync(rewrite, config, isCurrent, ct);
        }
        finally
        {
            waits.Close();
        }
    }

    private async Task<Rewritten> CheckAndSendAsync(RewriteRequest rewrite, AppConfig config, Func<bool> isCurrent, CancellationToken ct)
    {
        var setup = rewrite.Setup;
        var limit = await _provider.GetContextLimitAsync(rewrite, config.Providers, ct);
        if (ContextBudget.Check(rewrite, limit) is { Fits: false } tooLong)
        {
            Diagnostics.Log("preflight", $"{setup.Provider}: too long, about {tooLong.Needed} of {tooLong.Available} {tooLong.Unit}");
            return new Rewritten(TooLong: tooLong.Message);
        }
        if (!isCurrent()) return new Rewritten();

        var clock = Stopwatch.StartNew();
        var result = await _provider.ProcessAsync(rewrite, config.Providers, ct);
        Diagnostics.Log("provider", $"{setup.Provider} thinking {setup.Thinking}: {result.Failure} in {clock.ElapsedMilliseconds} ms");
        RecordStatistics(new RewriteRecord(setup, rewrite.Prompt, rewrite.Text, result, clock.Elapsed), config);

        if (!isCurrent()) return new Rewritten(); // superseded or cancelled: discard silently
        if (!result.IsSuccess) return new Rewritten(Stop: Notification.Problem(NotificationTexts.RewriteFailed, result.UserMessage));
        if (string.Equals(result.Text, rewrite.Text, StringComparison.Ordinal))
            return new Rewritten(Stop: new("No changes needed", NotificationKind.Info));
        return new Rewritten(result.Text);
    }

    /// <summary>The expected duration for the progress bar, or null without statistics (the indicator then guesses).</summary>
    private TimeSpan? EstimateDuration(RewriteRequest rewrite)
    {
        try
        {
            return _statistics?.Estimate(rewrite.Setup, rewrite.Text.Length);
        }
        catch (Exception ex)
        {
            Diagnostics.Error("estimate", ex);
            return null;
        }
    }

    /// <summary>
    /// Counts a finished call. A cancelled one says nothing about the provider and is left out. Statistics never stop
    /// a rewrite: a failure here is only logged.
    /// </summary>
    private void RecordStatistics(RewriteRecord record, AppConfig config)
    {
        if (_statistics is null || record.Result.Failure == LlmFailure.Cancelled) return;
        try
        {
            _statistics.Record(record, config.Statistics.Enabled);
        }
        catch (Exception ex)
        {
            Diagnostics.Error("statistics", ex);
        }
    }

    /// <summary>
    /// A result much shorter or longer than its text may be incomplete. It is kept under "Copy last result" and used
    /// only as the user decides; without an answer it is discarded.
    /// </summary>
    private async Task<Notification?> DecideAboutLengthAsync(CaptureResult capture, string output, LengthCheck check, AppConfig config,
        IPasteWatch? watch, Func<bool> isCurrent, CancellationToken ct)
    {
        Diagnostics.Log("length", $"result {check.OutputLength} of {check.InputLength} chars; asking");
        Volatile.Write(ref _lastResult, output);
        _ui.LastResultChanged(true);

        // A click or key press while waiting already rules out pasting.
        bool canPaste = watch is { UserActed: false, Watching: true };
        var decision = await _ui.AskAboutLengthAsync(check, canPaste, ct);
        Diagnostics.Log("length", decision.ToString());
        if (!isCurrent()) return null;

        switch (decision)
        {
            case LengthDecision.Paste when canPaste:
            {
                // The same watch as before the question: a click on the question itself doesn't count (it is our own
                // window), but a click or key press in the source app while it was open does, since the caret may
                // have moved. The question doesn't take the focus, so typing goes to the source app.
                if (watch is { UserActed: false }) return await DeliverAsync(capture, output, config, watch, isCurrent, ct);
                var copied = await DeliverAsync(capture, output, config, null, isCurrent, ct);
                string paste = config.Capture.KeystrokeStyle == KeystrokeStyle.Insert ? "Shift+Insert" : "Ctrl+V";
                return copied?.Kind == NotificationKind.Success
                    ? Notification.ClipboardOnly(
                        $"Result copied, not pasted: you clicked or typed while the question was open. Press {paste} to paste it.")
                    : copied;
            }
            case LengthDecision.Paste or LengthDecision.CopyOnly:
                return await DeliverAsync(capture, output, config, null, isCurrent, ct);
            default:
                return new($"Result not used. It is under {_ui.LastResultCommand}.", NotificationKind.Info);
        }
    }

    /// <summary>
    /// Writes the result to the clipboard and, with a <paramref name="watch"/>, pastes it over the selection. Returns
    /// what to tell the user afterwards, or null for nothing.
    /// </summary>
    private async Task<Notification?> DeliverAsync(CaptureResult capture, string output, AppConfig config, IPasteWatch? watch,
        Func<bool> isCurrent, CancellationToken ct)
    {
        Volatile.Write(ref _lastResult, output);
        _ui.LastResultChanged(true);

        var (status, written) = await _clipboard.WriteTextAsync(output, capture.Sequence, config.Clipboard.KeepHistory, isCurrent);
        Diagnostics.Log("commit", status.ToString());

        return status switch
        {
            ClipboardWriteStatus.Written when watch is not null => await PasteAsync(capture, config.Capture, watch, written, isCurrent, ct),
            ClipboardWriteStatus.Written => new("Result copied", NotificationKind.Success),
            ClipboardWriteStatus.Changed => Notification.Problem(NotificationTexts.NotCopied,
                $"The clipboard changed while waiting, so the result wasn't copied. Use {_ui.LastResultCommand}."),
            ClipboardWriteStatus.Superseded => null,
            _ => Notification.Problem(NotificationTexts.NotCopied, $"Couldn't write to the clipboard. Use {_ui.LastResultCommand}."),
        };
    }

    private async Task<Notification> PasteAsync(CaptureResult capture, CaptureSettings settings, IPasteWatch watch,
        uint written, Func<bool> isCurrent, CancellationToken ct)
    {
        var outcome = await _paster!.PasteAsync(capture, settings, watch,
            () => isCurrent() && _clipboard.SequenceNumber == written, ct);
        Diagnostics.Log("paste", outcome.ToString());

        string paste = settings.KeystrokeStyle == KeystrokeStyle.Insert ? "Shift+Insert" : "Ctrl+V";
        return outcome switch
        {
            PasteOutcome.Pasted => new("Rewritten", NotificationKind.Success),
            PasteOutcome.UserActed =>
                Notification.ClipboardOnly($"Result copied, not pasted: you clicked or typed while waiting. Press {paste} to paste it."),
            PasteOutcome.NotWatched =>
                Notification.ClipboardOnly($"Result copied, not pasted: clicks and typing couldn't be checked, so the cursor may have moved. Press {paste} to paste it."),
            PasteOutcome.FocusChanged =>
                Notification.ClipboardOnly($"Result copied, not pasted: the original window isn't in front. Press {paste} to paste it."),
            PasteOutcome.KeysHeld =>
                Notification.ClipboardOnly($"Result copied, not pasted: keys were held down. Press {paste} to paste it."),
            PasteOutcome.ClipboardChanged =>
                Notification.Problem(NotificationTexts.NotPasted, $"The clipboard changed before pasting. Use {_ui.LastResultCommand}."),
            _ => Notification.ClipboardOnly(OperatingSystem.IsWindows()
                ? $"Result copied, but Windows blocked the paste keystroke. Press {paste} to paste it."
                : $"Result copied, but the app didn't take it. Press {paste} to paste it."),
        };
    }

    /// <summary>
    /// Passes one rewrite's network waits to the working indicator: one "waiting" while any connection is being opened,
    /// none after the rewrite is no longer current. <see cref="Close"/> ends a wait that is still open, such as one
    /// whose TLS handshake failed.
    /// </summary>
    private sealed class WaitListener(IOperationUi ui, Func<bool> isCurrent) : INetworkWaitListener
    {
        private readonly Lock _lock = new();
        private int _open;
        private bool _closed;

        public void WaitStarted()
        {
            lock (_lock)
            {
                if (_closed || !isCurrent()) return;
                if (_open++ == 0) ui.SetNetworkWait(true);
            }
        }

        public void WaitEnded()
        {
            lock (_lock)
            {
                if (_closed || _open == 0) return;
                if (--_open == 0) ui.SetNetworkWait(false);
            }
        }

        public void Close()
        {
            lock (_lock)
            {
                if (_closed) return;
                _closed = true;
                if (_open == 0) return;
                _open = 0;
                ui.SetNetworkWait(false);
            }
        }
    }

    private static void TryCancel(CancellationTokenSource? cts)
    {
        try { cts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }
}
