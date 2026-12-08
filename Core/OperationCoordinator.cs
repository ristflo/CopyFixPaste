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
internal sealed record OperationRequest(CaptureSource Source, string? ModeId = null, HotkeyChord? Trigger = null);

/// <summary>
/// Runs one rewrite: capture, confirmation and mode choice, the check that the text fits the model, the provider
/// call, the check of the result's length, clipboard commit and paste-back. The working indicator is shown from
/// the provider call until the result is delivered. Only one operation is current: starting a new one cancels and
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

    private long _generation;
    private CancellationTokenSource? _active;
    private volatile bool _shutdown;
    private string? _lastResult;

    private readonly record struct Notification(string Message, NotificationKind Kind);

    /// <summary>The provider's answer: text to deliver, or why there is none.</summary>
    private sealed record Rewritten(string? Output = null, Notification? Stop = null, string? TooLong = null);

    public OperationCoordinator(IClipboardGateway clipboard, ISelectionCapture capture, ITextProvider provider,
        IOperationUi ui, Func<AppConfig> config, IResultPaster? paster = null, IRewriteStatistics? statistics = null)
    {
        _clipboard = clipboard;
        _capture = capture;
        _provider = provider;
        _ui = ui;
        _config = config;
        _paster = paster;
        _statistics = statistics;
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

        try
        {
            CaptureResult capture = request.Source == CaptureSource.Selection
                ? await _capture.CaptureSelectionAsync(request.Trigger, config.Capture, ct)
                : await ReadCopiedTextAsync(ct);

            notifyWindow = capture.SourceWindow;
            if (!IsCurrent()) return;

            if (!capture.Success)
            {
                Diagnostics.Log("capture", $"{request.Source} failed: {capture.Failure}");
                _ui.Notify(capture.FailureMessage, NotificationKind.Warning, notifyWindow);
                return;
            }
            Diagnostics.Log("capture", $"{request.Source} ok: {capture.Text!.Length} chars, uncertain source: {capture.SourceUncertain}");

            stage = "confirm";
            var mode = await ConfirmAndChooseModeAsync(request, capture, config, IsCurrent, ct);
            if (mode is null || !IsCurrent()) return;
            var rewrite = new RewriteRequest(capture.Text!, mode.Prompt, config.Resolve(mode));

            // Watch for clicks and typing while waiting: either can move the caret, so pasting afterwards
            // could put the text somewhere else.
            bool paste = request.Source == CaptureSource.Selection && config.Capture.PasteResult && _paster is not null;
            using var watch = paste ? _paster!.BeginWatch() : null;

            stage = "rewrite";
            Rewritten rewritten;
            LengthCheck? suspicious = null;
            Notification? outcome = null;
            _ui.SetBusy(true, EstimateDuration(rewrite));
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
                _ui.WarnTooLong(tooLong);
                return;
            }
            if (suspicious is not null)
            {
                stage = "length";
                outcome = await DecideAboutLengthAsync(capture, rewritten.Output!, suspicious, config, watch, IsCurrent, ct);
            }
            outcome ??= rewritten.Stop;

            if (outcome is { } o && IsCurrent()) _ui.Notify(o.Message, o.Kind, notifyWindow);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Diagnostics.Log(stage, "cancelled");
        }
        catch (Exception ex)
        {
            Diagnostics.Error(stage, ex);
            if (IsCurrent())
            {
                var where = Diagnostics.LogDirectory is { } folder ? $" Details are in {folder}." : "";
                _ui.Notify("Unexpected error." + where, NotificationKind.Error, notifyWindow);
            }
        }
        finally
        {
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
        _ui.Notify("Cancelled", NotificationKind.Info, IntPtr.Zero);
    }

    /// <summary>Explicit user action: writes the last completed result regardless of clipboard state.</summary>
    public async Task<ClipboardWriteStatus> CopyLastResultAsync(IntPtr notifyWindow = default)
    {
        var text = LastResult;
        if (text is null)
        {
            _ui.Notify("No result yet", NotificationKind.Info, notifyWindow);
            return ClipboardWriteStatus.Failed;
        }

        var status = await _clipboard.WriteTextAsync(text, null, _config().Clipboard.KeepHistory, () => !_shutdown);
        if (status == ClipboardWriteStatus.Written) _ui.Notify("Result copied", NotificationKind.Success, notifyWindow);
        else _ui.Notify("Couldn't write to the clipboard", NotificationKind.Error, notifyWindow);
        return status;
    }

    /// <summary>Cancels the active operation and invalidates every pending clipboard write.</summary>
    public void Shutdown()
    {
        _shutdown = true;
        TryCancel(Interlocked.Exchange(ref _active, null));
    }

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
    private async Task<Mode?> ConfirmAndChooseModeAsync(OperationRequest request, CaptureResult capture, AppConfig config,
        Func<bool> isCurrent, CancellationToken ct)
    {
        string text = capture.Text!;
        int limit = config.Capture.CharacterLimit;
        if (text.Length > limit && !await _ui.ConfirmLongTextAsync(text.Length, limit, ct)) return null;
        if (!isCurrent()) return null;

        var mode = config.FindMode(request.ModeId);
        if (request.ModeId is not null && mode is null) Diagnostics.Log("confirm", "the shortcut's mode no longer exists; using the default mode");
        mode ??= config.DefaultMode;

        SendPreview Preview(Mode m) => new(text, config.Resolve(m).Label, capture.SourceApp, capture.SourceUncertain);
        bool needsConfirmation = capture.SourceUncertain || config.Capture.ConfirmBeforeSending;

        if (request.ModeId is null && config.Shortcuts.MainShortcutBehavior == MainShortcutBehavior.Popup)
        {
            var choices = config.Modes.Select(m => new ModeChoice(m.Id, m.Name, config.Resolve(m).Label)).ToList();
            var chosen = await _ui.ChooseModeAsync(Preview(config.DefaultMode), choices, ct);
            if (chosen is null || !isCurrent()) return null;
            mode = config.FindMode(chosen);
            if (mode is null) return null;
            needsConfirmation = false; // the popup shows the captured text and provider
        }

        if (needsConfirmation && !await _ui.ConfirmSendAsync(Preview(mode), ct)) return null;
        return mode;
    }

    /// <summary>
    /// Checks that the whole text fits the model, then sends it. Nothing is sent when it doesn't fit: a model that
    /// saw only part of the text would return a result that replaces all of it.
    /// </summary>
    private async Task<Rewritten> RewriteAsync(RewriteRequest rewrite, AppConfig config, Func<bool> isCurrent, CancellationToken ct)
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
        if (!result.IsSuccess) return new Rewritten(Stop: new(result.UserMessage, NotificationKind.Error));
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
        bool canPaste = watch is { UserActed: false };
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
                    ? new($"Result copied, not pasted: you clicked or typed while the question was open. Press {paste} to paste it.",
                        NotificationKind.Info)
                    : copied;
            }
            case LengthDecision.Paste or LengthDecision.CopyOnly:
                return await DeliverAsync(capture, output, config, null, isCurrent, ct);
            default:
                return new("Result not used. It is under tray menu > Copy last result.", NotificationKind.Info);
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

        var status = await _clipboard.WriteTextAsync(output, capture.Sequence, config.Clipboard.KeepHistory, isCurrent);
        Diagnostics.Log("commit", status.ToString());

        return status switch
        {
            ClipboardWriteStatus.Written when watch is not null => await PasteAsync(capture, config.Capture, watch, isCurrent, ct),
            ClipboardWriteStatus.Written => new("Result copied", NotificationKind.Success),
            ClipboardWriteStatus.Changed => new(
                "The clipboard changed while waiting, so the result wasn't copied. Use tray menu > Copy last result.",
                NotificationKind.Warning),
            ClipboardWriteStatus.Superseded => null,
            _ => new("Couldn't write to the clipboard. Use tray menu > Copy last result.", NotificationKind.Error),
        };
    }

    private async Task<Notification> PasteAsync(CaptureResult capture, CaptureSettings settings, IPasteWatch watch, Func<bool> isCurrent,
        CancellationToken ct)
    {
        uint written = _clipboard.SequenceNumber;
        var outcome = await _paster!.PasteAsync(capture, settings, watch,
            () => isCurrent() && _clipboard.SequenceNumber == written, ct);
        Diagnostics.Log("paste", outcome.ToString());

        string paste = settings.KeystrokeStyle == KeystrokeStyle.Insert ? "Shift+Insert" : "Ctrl+V";
        return outcome switch
        {
            PasteOutcome.Pasted => new("Rewritten", NotificationKind.Success),
            PasteOutcome.UserActed =>
                new($"Result copied, not pasted: you clicked or typed while waiting. Press {paste} to paste it.", NotificationKind.Info),
            PasteOutcome.FocusChanged =>
                new($"Result copied, not pasted: the original window isn't in front. Press {paste} to paste it.", NotificationKind.Info),
            PasteOutcome.KeysHeld =>
                new($"Result copied, not pasted: keys were held down. Press {paste} to paste it.", NotificationKind.Info),
            PasteOutcome.ClipboardChanged =>
                new("The clipboard changed before pasting. Use tray menu > Copy last result.", NotificationKind.Warning),
            _ => new($"Result copied, but Windows blocked the paste keystroke. Press {paste} to paste it.", NotificationKind.Warning),
        };
    }

    private static void TryCancel(CancellationTokenSource? cts)
    {
        try { cts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }
}
