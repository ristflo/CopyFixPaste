using System.Net;
using System.Runtime.CompilerServices;
using CopyFixPaste.Configuration;
using CopyFixPaste.Core;
using CopyFixPaste.Services;

namespace CopyFixPaste.Tests;

internal static class TestSetup
{
    [ModuleInitializer]
    internal static void Init()
    {
        // Keep test diagnostics out of the real %LOCALAPPDATA%.
        Diagnostics.LogDirectory = Path.Combine(Path.GetTempPath(), "CopyFixPaste.Tests", "logs");
    }
}

/// <summary>Stands in for non-text clipboard content such as an image.</summary>
internal sealed record FakeImage(string Name);

/// <summary>In-memory clipboard with Windows-like sequence numbers.</summary>
internal sealed class FakeClipboard : IClipboardGateway
{
    private readonly object _gate = new();
    private object? _content;
    private uint _sequence = 100;

    public FakeClipboard(object? initial = null)
    {
        if (initial is not null) Copy(initial);
    }

    public object? Content { get { lock (_gate) return _content; } }
    public string? Text => Content as string;
    public int Writes { get; private set; }
    public uint SequenceNumber { get { lock (_gate) return _sequence; } }

    /// <summary>Simulates another program copying something.</summary>
    public uint Copy(object content)
    {
        lock (_gate)
        {
            _content = content;
            return ++_sequence;
        }
    }

    public Task<ClipboardReadResult> ReadTextAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult(_content is string s
                ? new ClipboardReadResult(ClipboardReadStatus.Ok, s, _sequence)
                : new ClipboardReadResult(ClipboardReadStatus.NoText, null, _sequence));
        }
    }

    public Task<ClipboardWriteStatus> WriteTextAsync(string text, uint? expectedSequence, bool includeInHistory, Func<bool>? stillValid)
    {
        if (stillValid is not null && !stillValid()) return Task.FromResult(ClipboardWriteStatus.Superseded);
        lock (_gate)
        {
            if (expectedSequence is { } expected && expected != _sequence) return Task.FromResult(ClipboardWriteStatus.Changed);
            _content = text;
            _sequence++;
            Writes++;
            return Task.FromResult(ClipboardWriteStatus.Written);
        }
    }
}

internal sealed class FakeEnvironment : IInputEnvironment
{
    public ForegroundInfo? Foreground { get; set; } = new(new IntPtr(42), 4242, "Code - Insiders", "Chrome_WidgetWin_1", false);
    public Func<bool> KeysDown { get; set; } = () => false;
    public Func<bool>? OnSendCopy { get; set; }
    public string? ClipboardOwner { get; set; } = "Code - Insiders";
    public int SendCount { get; private set; }
    public bool SelfIsElevated { get; set; }
    public int SelfProcessId { get; set; } = 1;

    /// <summary>Overrides the name-based relation, e.g. to model a WebView2 helper child process.</summary>
    public ClipboardOwnerRelation? Relation { get; set; }
    public int MaskKeys { get; private set; }

    public ForegroundInfo? GetForeground() => Foreground;
    public IntPtr ForegroundWindow => Foreground?.Window ?? IntPtr.Zero;
    public bool AnyKeyDown(IReadOnlyList<int> virtualKeys) => KeysDown();
    public void SendMaskKey() => MaskKeys++;

    public ClipboardOwnerRelation GetClipboardOwnerRelation(ForegroundInfo foreground) =>
        Relation ?? (ClipboardOwner is null ? ClipboardOwnerRelation.Unknown
            : ClipboardOwner.Equals(foreground.ProcessName, StringComparison.OrdinalIgnoreCase) ? ClipboardOwnerRelation.SameApp
            : ClipboardOwnerRelation.OtherApp);

    public bool SendCopy(KeystrokeStyle style)
    {
        SendCount++;
        return OnSendCopy?.Invoke() ?? true;
    }

    // Paste-back
    public List<KeystrokeStyle> Pastes { get; } = [];
    public bool PasteAccepted { get; set; } = true;
    /// <summary>What activating a window does; by default it brings the window to the front.</summary>
    public Action<IntPtr>? OnActivate { get; set; }
    public int Activations { get; private set; }
    public Action? UserInput { get; private set; }

    public bool SendPaste(KeystrokeStyle style)
    {
        Pastes.Add(style);
        return PasteAccepted;
    }

    public bool ActivateWindow(IntPtr window)
    {
        Activations++;
        if (OnActivate is not null) OnActivate(window);
        else if (Foreground is not null) Foreground = Foreground with { Window = window };
        return true;
    }

    public IDisposable WatchUserInput(Action onUserInput)
    {
        UserInput = onUserInput;
        return new Unsubscribe(() => UserInput = null);
    }

    private sealed class Unsubscribe(Action action) : IDisposable
    {
        public void Dispose() => action();
    }
}

/// <summary>
/// A clock that tests control. A delay completes at once and moves the clock forward by its length,
/// so code that polls with <c>Task.Delay</c> runs through its timeouts instantly and deterministically.
/// </summary>
internal sealed class FakeTime : TimeProvider
{
    private readonly List<(TimeSpan Due, Action Action)> _scheduled = [];

    public TimeSpan Now { get; private set; }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Now.Ticks;
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch + Now;

    /// <summary>Runs <paramref name="action"/> once the clock has moved forward by <paramref name="delay"/>.</summary>
    public void After(TimeSpan delay, Action action) => _scheduled.Add((Now + delay, action));

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        Now += dueTime;
        foreach (var due in _scheduled.Where(s => s.Due <= Now).OrderBy(s => s.Due).ToList())
        {
            _scheduled.Remove(due);
            due.Action();
        }

        callback(state);
        return new ElapsedTimer();
    }

    private sealed class ElapsedTimer : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => false;
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

internal sealed class FakeCapture(Func<CaptureResult> result) : ISelectionCapture
{
    public int Calls { get; private set; }

    public Task<CaptureResult> CaptureSelectionAsync(HotkeyChord? trigger, Settings settings, CancellationToken cancellationToken)
    {
        Calls++;
        return Task.FromResult(result());
    }
}

internal sealed class FakeProvider : ITextProvider
{
    public List<string> Inputs { get; } = [];
    public List<string> Prompts { get; } = [];
    public Func<string, CancellationToken, Task<LlmResult>> Behavior { get; set; } =
        (text, _) => Task.FromResult(LlmResult.Ok(text.ToUpperInvariant()));

    public Task<LlmResult> ProcessAsync(string text, string promptTemplate, Settings settings, CancellationToken cancellationToken)
    {
        lock (Inputs)
        {
            Inputs.Add(text);
            Prompts.Add(promptTemplate);
        }
        return Behavior(text, cancellationToken);
    }
}

internal sealed class FakeUi : IOperationUi
{
    public List<(string Message, NotificationKind Kind)> Notifications { get; } = [];
    public string? LevelChoice { get; set; } = "A";
    public bool ConfirmSend { get; set; } = true;
    public bool ConfirmLong { get; set; } = true;
    public int ConfirmSendCalls { get; private set; }
    public int ChooseCalls { get; private set; }

    public Task<string?> ChooseLevelAsync(SendPreview preview, CancellationToken cancellationToken)
    {
        ChooseCalls++;
        return Task.FromResult(LevelChoice);
    }

    public Task<bool> ConfirmLongTextAsync(int length, int threshold, CancellationToken cancellationToken) => Task.FromResult(ConfirmLong);

    public Task<bool> ConfirmSendAsync(SendPreview preview, CancellationToken cancellationToken)
    {
        ConfirmSendCalls++;
        return Task.FromResult(ConfirmSend);
    }

    public void Notify(string message, NotificationKind kind, IntPtr sourceWindow)
    {
        lock (Notifications)
        {
            Notifications.Add((message, kind));
            BusyAtNotify.Add(Busy);
        }
    }

    public void LastResultChanged(bool available) { }

    public int Busy { get; private set; }
    public int BusyStarts { get; private set; }
    /// <summary>The busy count when each notification was shown.</summary>
    public List<int> BusyAtNotify { get; } = [];

    public void SetBusy(bool busy)
    {
        if (busy) BusyStarts++;
        Busy += busy ? 1 : -1;
    }
}

internal sealed class MemoryCredentialStore : ICredentialStore
{
    private readonly Dictionary<string, string> _values = [];
    public string? Get(string id) => _values.TryGetValue(id, out var v) ? v : null;
    public void Set(string id, string secret) => _values[id] = secret;
    public void Delete(string id) => _values.Remove(id);
}

internal sealed record RecordedRequest(HttpMethod Method, Uri Uri, Dictionary<string, string> Headers, string Body);

/// <summary>HTTP handler returning canned responses and recording every request.</summary>
internal sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    public List<RecordedRequest> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var headers = request.Headers.ToDictionary(h => h.Key.ToLowerInvariant(), h => string.Join(",", h.Value));
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Add(new RecordedRequest(request.Method, request.RequestUri!, headers, body));
        return respond(request);
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string json) => new(status)
    {
        Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
    };
}
