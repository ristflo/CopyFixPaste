using CopyFixPaste.Configuration;
using CopyFixPaste.Core;
using CopyFixPaste.Services;

namespace CopyFixPaste;

internal partial class App
{
    // ---------------- IOperationUi ----------------

    public bool ModeChoiceConfirmsSend => true;

    public Task<string?> ChooseModeAsync(SendPreview preview, IReadOnlyList<ModeChoice> modes, CancellationToken cancellationToken)
    {
        var popup = new PromptSelectionWindow(preview, modes);
        using var registration = cancellationToken.Register(() => popup.Dispatcher.BeginInvoke(popup.Cancel));
        bool? result = popup.ShowDialog();
        return Task.FromResult(result == true ? popup.SelectedModeId : null);
    }

    public async Task<bool> ConfirmLongTextAsync(int length, int threshold, CancellationToken cancellationToken)
    {
        var prompt = new PointerPromptWindow($"This text has {length:N0} characters; your limit is {threshold:N0}. Send it anyway?",
            ["Send anyway", "Cancel"], defaultButton: 1, activate: true);
        return await prompt.AskAsync(cancellationToken) == 0 && !cancellationToken.IsCancellationRequested;
    }

    public async Task<LengthDecision> AskAboutLengthAsync(LengthCheck check, bool canPaste, CancellationToken cancellationToken)
    {
        // Non-activating, so the keyboard focus stays where the result would be pasted.
        string[] buttons = canPaste ? ["Paste anyway", "Copy only", "Discard"] : ["Copy", "Discard"];
        var answer = await new PointerPromptWindow(check.Message, buttons, timeout: TimeSpan.FromSeconds(20)).AskAsync(cancellationToken);
        return (canPaste, answer) switch
        {
            (true, 0) => LengthDecision.Paste,
            (true, 1) or (false, 0) => LengthDecision.CopyOnly,
            _ => LengthDecision.Discard,
        };
    }

    public Task<bool> ConfirmSendAsync(SendPreview preview, CancellationToken cancellationToken)
    {
        var window = new ConfirmSendWindow(preview);
        using var registration = cancellationToken.Register(() => window.Dispatcher.BeginInvoke(() =>
        {
            if (window.IsVisible) window.DialogResult = false;
        }));
        return Task.FromResult(window.ShowDialog() == true && !cancellationToken.IsCancellationRequested);
    }

    public void Notify(string message, NotificationKind kind, IntPtr sourceWindow, string? detail = null)
    {
        ShowLastOutcome(kind, detail);
        try
        {
            new FlashNotificationWindow(message, kind, sourceWindow).Show();
        }
        catch (Exception ex)
        {
            Diagnostics.Error("notify", ex);
        }
    }

    /// <summary>
    /// The short notifications don't say why; the tray icon's tooltip does, until the next rewrite is done. Windows
    /// shows at most 127 characters of it.
    /// </summary>
    private void ShowLastOutcome(NotificationKind kind, string? detail)
    {
        if (_notifyIcon is null) return;
        var text = TrayText;
        if (kind is NotificationKind.Error or NotificationKind.ClipboardOnly && !string.IsNullOrEmpty(detail))
            text = $"{TrayText}\n{(kind == NotificationKind.Error ? "Last error" : "Last rewrite")}: {detail}";
        else if (kind != NotificationKind.Success)
            return; // "Cancelled" and the like keep the reason of the last problem
        _notifyIcon.Text = text.Length <= 127 ? text : text[..126] + "…";
    }

    internal static string TrayText => $"CopyFixPaste {AppInfo.Version}";

    public void LastResultChanged(bool available)
    {
        if (_copyLastResultItem is not null) _copyLastResultItem.Enabled = available;
    }

    public void SetBusy(bool busy, TimeSpan? estimate = null)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => SetBusy(busy, estimate));
            return;
        }

        _busyCount = Math.Max(0, _busyCount + (busy ? 1 : -1));
        if (_cancelItem is not null) _cancelItem.Enabled = _busyCount > 0;
        try
        {
            if (busy)
            {
                // A rewrite that starts while another is still shown restarts the indicator with its own estimate.
                UseBusyIndicator().Start(estimate ?? FallbackEstimate);
            }
            else if (_busyCount == 0)
            {
                // The progress bar fills up and goes 150 ms later; the spinner goes at once.
                var indicator = _busyIndicator;
                _busyIndicator = null;
                indicator?.Complete();
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Error("busy", ex);
        }
    }

    /// <summary>
    /// Counted with the rewrites. Nothing was done when the wait ends without a rewrite, so the indicator then goes at
    /// once, without the progress bar filling up.
    /// </summary>
    public void SetSecondKeyWait(bool waiting)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => SetSecondKeyWait(waiting));
            return;
        }

        _busyCount = Math.Max(0, _busyCount + (waiting ? 1 : -1));
        if (_cancelItem is not null) _cancelItem.Enabled = _busyCount > 0;
        try
        {
            if (waiting) UseBusyIndicator().Hold();
            else if (_busyCount == 0) CloseBusyIndicator();
        }
        catch (Exception ex)
        {
            Diagnostics.Error("busy", ex);
        }
    }

    /// <summary>The indicator on the screen, or a new one of the kind chosen in Settings.</summary>
    private IBusyIndicator UseBusyIndicator() =>
        _busyIndicator ??= _store?.Current.Interface.WorkingIndicator == WorkingIndicator.ProgressBar
            ? new ProgressBarIndicator()
            : new BusyCursorIndicator();

    public void SetNetworkWait(bool waiting)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => SetNetworkWait(waiting));
            return;
        }
        try
        {
            _busyIndicator?.SetNetworkWait(waiting);
        }
        catch (Exception ex)
        {
            Diagnostics.Error("busy", ex);
        }
    }

    /// <summary>Gone at once. Between rewrites nothing exists either: an indicator disposes itself when complete.</summary>
    private void CloseBusyIndicator()
    {
        var indicator = _busyIndicator;
        _busyIndicator = null;
        indicator?.Dispose();
    }
}
