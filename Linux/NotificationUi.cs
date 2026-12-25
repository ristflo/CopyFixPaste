using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using CopyFixPaste.Configuration;
using CopyFixPaste.Core;
using CopyFixPaste.Linux.Desktop;
using CopyFixPaste.Services;

namespace CopyFixPaste.Linux;

/// <summary>
/// Everything a rewrite shows or asks, as desktop notifications: the working indicator, the results and the questions.
/// A question is answered with its buttons; closing it means no.
/// </summary>
/// <remarks>
/// Only one notification exists at a time; the one before is closed first. Otherwise GNOME would make the new banner
/// wait until the old one is gone, and a question would stay hidden behind an old "Rewritten".
/// All members run on the app's thread, except <see cref="SetNetworkWait"/>. Nothing here shows or logs the user's text:
/// the desktop keeps notifications in a list.
/// </remarks>
[SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable",
    Justification = "The semaphore holds nothing to free: its wait handle is never used.")]
internal sealed class NotificationUi : IOperationUi
{
    private const string CancelKey = "cancel";
    private const string CopyLastKey = "copy-last";
    private const string LastResultButton = "Copy last result";
    /// <summary>GNOME shows at most three buttons.</summary>
    private const int MaxButtons = 3;

    /// <summary>A rewrite faster than this shows only its result.</summary>
    internal static readonly TimeSpan BusyDelay = TimeSpan.FromMilliseconds(700);
    /// <summary>How long the working indicator waits for a result before it closes.</summary>
    internal static readonly TimeSpan BusyLinger = TimeSpan.FromMilliseconds(300);

    private readonly INotifier _notifier;
    private readonly Func<AppConfig> _config;
    private readonly Action<string> _print;
    private readonly TimeProvider _time;

    /// <summary>One call to the desktop at a time, in order, so that a result always comes after its "Rewriting".</summary>
    private readonly SemaphoreSlim _order = new(1, 1);
    private readonly Dictionary<uint, TaskCompletionSource<string?>> _questions = [];
    /// <summary>The ID of the notification on the screen or in the desktop's list, or 0.</summary>
    private uint _status;
    private bool _statusIsBusy;
    private int _busy;
    private int _busyVersion;

    /// <param name="print">Writes a line to the terminal.</param>
    public NotificationUi(INotifier notifier, Func<AppConfig> config, Action<string> print, TimeProvider? time = null)
    {
        _notifier = notifier;
        _config = config;
        _print = print;
        _time = time ?? TimeProvider.System;
        notifier.Clicked += OnClicked;
        notifier.Closed += OnClosed;
    }

    /// <summary>The user clicked Cancel.</summary>
    public event Action? CancelRequested;
    /// <summary>The user clicked "Copy last result".</summary>
    public event Action? CopyLastRequested;

    public string LastResultCommand => $"the button \"{LastResultButton}\"";

    // ---------------- What the app says ----------------

    public void Notify(string message, NotificationKind kind, IntPtr sourceWindow, string? detail = null)
    {
        _print(detail is null ? message : $"{message}: {detail}");
        bool offersLastResult = $"{message} {detail}".Contains(LastResultCommand, StringComparison.Ordinal);
        bool keep = kind is NotificationKind.Error or NotificationKind.ClipboardOnly || offersLastResult;
        _ = ShowStatusAsync(new DesktopNotification(message, detail ?? "",
            offersLastResult ? [new(CopyLastKey, LastResultButton)] : [], Keep: keep), busy: false, () => true);
    }

    public void LastResultChanged(bool available) { }

    public void SetBusy(bool busy, TimeSpan? estimate = null)
    {
        _busy += busy ? 1 : -1;
        int version = ++_busyVersion;
        _ = busy ? ShowBusyAsync(version, estimate) : HideBusyAsync(version);
    }

    public void SetNetworkWait(bool waiting) => Diagnostics.Log("network", waiting ? "waiting for a connection" : "connected");

    private async Task ShowBusyAsync(int version, TimeSpan? estimate)
    {
        await Task.Delay(BusyDelay, _time);
        var body = estimate is { } time && time >= TimeSpan.FromSeconds(1)
            ? string.Create(CultureInfo.InvariantCulture, $"This takes about {Math.Round(time.TotalSeconds):0} s.") : "";
        await ShowStatusAsync(new DesktopNotification("Rewriting…", body, [new(CancelKey, "Cancel")], Keep: false), busy: true,
            () => _busy > 0 && version == _busyVersion);
    }

    private async Task HideBusyAsync(int version)
    {
        await Task.Delay(BusyLinger, _time);
        await InOrderAsync(async () =>
        {
            if (_statusIsBusy && version == _busyVersion) await CloseStatusAsync();
        });
    }

    /// <summary>Closes the notification before and shows a new one, unless <paramref name="stillWanted"/> says no by then.</summary>
    private Task ShowStatusAsync(DesktopNotification notification, bool busy, Func<bool> stillWanted) => InOrderAsync(async () =>
    {
        if (!stillWanted()) return;
        await CloseStatusAsync();
        _status = await _notifier.ShowAsync(notification);
        _statusIsBusy = busy;
    });

    private async Task InOrderAsync(Func<Task> action)
    {
        await _order.WaitAsync();
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            Diagnostics.Error("notification", ex); // a rewrite goes on without its notifications
        }
        finally
        {
            _order.Release();
        }
    }

    /// <summary>Takes the last notification away. At the end of the app, since its buttons would do nothing any more.</summary>
    public Task CloseAsync() => InOrderAsync(CloseStatusAsync);

    private async Task CloseStatusAsync()
    {
        if (_status == 0) return;
        uint id = _status;
        (_status, _statusIsBusy) = (0, false);
        if (_questions.Remove(id, out var question)) question.TrySetResult(null);
        await _notifier.CloseAsync(id);
    }

    // ---------------- What the app asks ----------------

    /// <summary>The default mode first, then the others in their order, as far as there are buttons.</summary>
    public Task<string?> ChooseModeAsync(SendPreview preview, IReadOnlyList<ModeChoice> modes, CancellationToken cancellationToken)
    {
        var defaultId = _config().DefaultMode.Id;
        var buttons = modes.OrderBy(m => m.Id == defaultId ? 0 : 1).Take(MaxButtons).Select(m => new NotificationButton(m.Id, m.Name)).ToList();
        var more = modes.Count > MaxButtons ? " To use the other modes, give them shortcuts of their own." : "";
        return AskAsync("Rewrite with which mode?", $"{Characters(preview.Text.Length)}.{more}", buttons, cancellationToken);
    }

    public async Task<bool> ConfirmLongTextAsync(int length, int threshold, CancellationToken cancellationToken) =>
        await AskAsync("Send a long text?", $"{Characters(length)}. The limit in the settings is {threshold.ToString("N0", CultureInfo.InvariantCulture)}.",
            [new("send", "Send")], cancellationToken) == "send";

    public async Task<bool> ConfirmSendAsync(SendPreview preview, CancellationToken cancellationToken) =>
        await AskAsync("Send the text?", $"{Characters(preview.Text.Length)} to {preview.ProviderLabel}.",
            [new("send", "Send")], cancellationToken) == "send";

    public async Task<LengthDecision> AskAboutLengthAsync(LengthCheck check, bool canPaste, CancellationToken cancellationToken)
    {
        List<NotificationButton> buttons = canPaste ? [new("paste", "Paste")] : [];
        buttons.Add(new("copy", "Copy only"));
        return await AskAsync("Use this result?", check.Message, buttons, cancellationToken) switch
        {
            "paste" => LengthDecision.Paste,
            "copy" => LengthDecision.CopyOnly,
            _ => LengthDecision.Discard,
        };
    }

    private static string Characters(int count) => string.Create(CultureInfo.InvariantCulture, $"{count:N0} characters");

    /// <summary>The key of the clicked button, or null when the question was closed.</summary>
    private async Task<string?> AskAsync(string title, string body, IReadOnlyList<NotificationButton> buttons, CancellationToken ct)
    {
        _print($"{title} {body} (Answer in the notification.)");
        var answer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        uint id = 0;
        await InOrderAsync(async () =>
        {
            if (ct.IsCancellationRequested) return;
            await CloseStatusAsync();
            id = await _notifier.ShowAsync(new DesktopNotification(title, body, buttons, Stay: true));
            _status = id;
            if (id != 0) _questions[id] = answer;
        });
        if (id == 0) return null; // a question that can't be shown counts as no
        try
        {
            var key = await answer.Task.WaitAsync(ct);
            return buttons.Any(button => button.Key == key) ? key : null;
        }
        catch (OperationCanceledException)
        {
            await InOrderAsync(async () =>
            {
                if (_status == id && _questions.GetValueOrDefault(id) == answer) await CloseStatusAsync();
            });
            throw;
        }
        finally
        {
            if (_questions.GetValueOrDefault(id) == answer) _questions.Remove(id);
        }
    }

    private void OnClicked(uint id, string key)
    {
        if (_questions.TryGetValue(id, out var question)) question.TrySetResult(key);
        else if (id != _status) return;
        else if (key == CancelKey) CancelRequested?.Invoke();
        else if (key == CopyLastKey) CopyLastRequested?.Invoke();
    }

    private void OnClosed(uint id)
    {
        if (_questions.TryGetValue(id, out var question)) question.TrySetResult(null);
        if (id == _status) (_status, _statusIsBusy) = (0, false);
    }
}
