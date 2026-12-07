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

internal sealed record OperationRequest(CaptureSource Source, string? Level = null, HotkeyChord? Trigger = null);

/// <summary>
/// Runs one rewrite: capture, confirmation and level choice, provider call, clipboard commit and
/// paste-back. The working indicator is shown from the provider call until the result is delivered.
/// Only one operation is current: starting a new one cancels and invalidates the previous one. A result
/// reaches the clipboard only if the operation is still current and the clipboard still holds the
/// captured item; otherwise it is kept in <see cref="LastResult"/> for an explicit "Copy last result".
/// </summary>
/// <remarks>
/// Call <see cref="RunAsync"/>, <see cref="Cancel"/> and <see cref="CopyLastResultAsync"/> on the UI
/// thread, because they show windows through <see cref="IOperationUi"/>. <see cref="Shutdown"/> may be
/// called from any thread.
/// </remarks>
internal sealed class OperationCoordinator
{
    private readonly IClipboardGateway _clipboard;
    private readonly ISelectionCapture _capture;
    private readonly ITextProvider _provider;
    private readonly IOperationUi _ui;
    private readonly Func<Settings> _settings;
    private readonly IResultPaster? _paster;

    private long _generation;
    private CancellationTokenSource? _active;
    private volatile bool _shutdown;
    private string? _lastResult;

    private readonly record struct Notification(string Message, NotificationKind Kind);

    public OperationCoordinator(IClipboardGateway clipboard, ISelectionCapture capture, ITextProvider provider,
        IOperationUi ui, Func<Settings> settings, IResultPaster? paster = null)
    {
        _clipboard = clipboard;
        _capture = capture;
        _provider = provider;
        _ui = ui;
        _settings = settings;
        _paster = paster;
    }

    public string? LastResult => Volatile.Read(ref _lastResult);

    public async Task RunAsync(OperationRequest request)
    {
        if (_shutdown) return;

        var cts = new CancellationTokenSource();
        TryCancel(Interlocked.Exchange(ref _active, cts));
        long generation = Interlocked.Increment(ref _generation);
        var ct = cts.Token;

        bool IsCurrent() => !_shutdown && Interlocked.Read(ref _generation) == generation && !ct.IsCancellationRequested;

        var settings = _settings();
        IntPtr notifyWindow = IntPtr.Zero;
        var stage = "capture";

        try
        {
            CaptureResult capture = request.Source == CaptureSource.Selection
                ? await _capture.CaptureSelectionAsync(request.Trigger, settings, ct)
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
            string? level = await ConfirmAndChooseLevelAsync(request, capture, settings, IsCurrent, ct);
            if (level is null || !IsCurrent()) return;

            // Watch for clicks and typing while waiting: either can move the caret, so pasting afterwards
            // could put the text somewhere else.
            using var watch = request.Source == CaptureSource.Selection && settings.PasteResult ? _paster?.BeginWatch() : null;

            stage = "rewrite";
            Notification? outcome;
            _ui.SetBusy(true);
            try
            {
                outcome = await RewriteAndDeliverAsync(capture, level, settings, watch, IsCurrent, ct);
            }
            finally
            {
                _ui.SetBusy(false);
            }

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
                _ui.Notify(@"Unexpected error. Details are in %LOCALAPPDATA%\CopyFixPaste\logs.", NotificationKind.Error, notifyWindow);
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

        var status = await _clipboard.WriteTextAsync(text, null, _settings().KeepHistory, () => !_shutdown);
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
    /// Asks whatever must be asked before the text leaves the machine. Returns the level to use, or null
    /// when the user declined.
    /// </summary>
    private async Task<string?> ConfirmAndChooseLevelAsync(OperationRequest request, CaptureResult capture, Settings settings,
        Func<bool> isCurrent, CancellationToken ct)
    {
        string text = capture.Text!;
        if (text.Length > settings.CharCountThreshold &&
            !await _ui.ConfirmLongTextAsync(text.Length, settings.CharCountThreshold, ct))
        {
            return null;
        }
        if (!isCurrent()) return null;

        var preview = new SendPreview(text, $"{Providers.DisplayName(settings.LlmProvider)} · {settings.ActiveModel}",
            capture.SourceApp, capture.SourceUncertain);
        bool needsConfirmation = capture.SourceUncertain || settings.ConfirmBeforeSending;

        string? level = request.Level;
        if (level is null && settings.PromptSelectionMode == SelectionModes.Popup)
        {
            level = await _ui.ChooseLevelAsync(preview, ct);
            if (level is null || !isCurrent()) return null;
            needsConfirmation = false; // the popup shows the captured text and provider
        }
        level ??= settings.DefaultPromptLevel;

        if (needsConfirmation && !await _ui.ConfirmSendAsync(preview, ct)) return null;
        return level;
    }

    /// <summary>
    /// Everything that happens while the working indicator is visible: the provider call, the clipboard
    /// commit and the paste. Returns what to tell the user afterwards, or null for nothing.
    /// </summary>
    private async Task<Notification?> RewriteAndDeliverAsync(CaptureResult capture, string level, Settings settings,
        IPasteWatch? watch, Func<bool> isCurrent, CancellationToken ct)
    {
        string text = capture.Text!;
        var clock = Stopwatch.StartNew();
        var result = await _provider.ProcessAsync(text, settings.GetPrompt(level), settings, ct);
        Diagnostics.Log("provider", $"{settings.LlmProvider} level {level}: {result.Failure} in {clock.ElapsedMilliseconds} ms");

        if (!isCurrent()) return null; // superseded or cancelled: discard silently
        if (!result.IsSuccess) return new(result.UserMessage, NotificationKind.Error);

        string output = result.Text!;
        if (string.Equals(output, text, StringComparison.Ordinal)) return new("No changes needed", NotificationKind.Info);

        Volatile.Write(ref _lastResult, output);
        _ui.LastResultChanged(true);

        var status = await _clipboard.WriteTextAsync(output, capture.Sequence, settings.KeepHistory, isCurrent);
        Diagnostics.Log("commit", status.ToString());

        return status switch
        {
            ClipboardWriteStatus.Written when watch is not null => await PasteAsync(capture, settings, watch, isCurrent, ct),
            ClipboardWriteStatus.Written => new("Result copied", NotificationKind.Success),
            ClipboardWriteStatus.Changed => new(
                "The clipboard changed while waiting, so the result wasn't copied. Use tray menu > Copy last result.",
                NotificationKind.Warning),
            ClipboardWriteStatus.Superseded => null,
            _ => new("Couldn't write to the clipboard. Use tray menu > Copy last result.", NotificationKind.Error),
        };
    }

    private async Task<Notification> PasteAsync(CaptureResult capture, Settings settings, IPasteWatch watch, Func<bool> isCurrent,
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
