using System.Net;
using System.Runtime.CompilerServices;
using CopyFixPaste.Configuration;
using CopyFixPaste.Core;
using CopyFixPaste.Services;
using CopyFixPaste.Services.Installation;

namespace CopyFixPaste.Tests;

internal static class TestSetup
{
    /// <summary>Counts as a license text of a CopyFixPaste package.</summary>
    public const string License = "a license of the CopyFixPaste package";

    [ModuleInitializer]
    internal static void Init()
    {
        // Keep test diagnostics out of the app's data folder.
        Diagnostics.Initialize(Path.Combine(Path.GetTempPath(), "CopyFixPaste.Tests", "logs"));

        // Test packages hold this short text in place of the real licenses.
        foreach (var hashes in AppFiles.KnownLicenses.Values) hashes.Add(AppFiles.LicenseHash(System.Text.Encoding.UTF8.GetBytes(License)));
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
    public Action? AfterWrite { get; set; }
    public Action? AfterRead { get; set; }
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
            var result = _content is string s
                ? new ClipboardReadResult(ClipboardReadStatus.Ok, s, _sequence)
                : new ClipboardReadResult(ClipboardReadStatus.NoText, null, _sequence);
            AfterRead?.Invoke();
            return Task.FromResult(result);
        }
    }

    public Task<ClipboardWriteResult> WriteTextAsync(string text, uint? expectedSequence, bool includeInHistory, Func<bool>? stillValid)
    {
        if (stillValid is not null && !stillValid()) return Task.FromResult(new ClipboardWriteResult(ClipboardWriteStatus.Superseded));
        lock (_gate)
        {
            if (expectedSequence is { } expected && expected != _sequence) return Task.FromResult(new ClipboardWriteResult(ClipboardWriteStatus.Changed));
            _content = text;
            _sequence++;
            Writes++;
            var result = new ClipboardWriteResult(ClipboardWriteStatus.Written, _sequence);
            AfterWrite?.Invoke();
            return Task.FromResult(result);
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
    public bool AnyKeyDown(IReadOnlyList<int> virtualKeys) => Down is null ? KeysDown() : virtualKeys.Any(Down.Contains);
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

    /// <summary>Whether the watch can start; a task that doesn't complete is one that hangs.</summary>
    public Task<bool> WatchStarts { get; set; } = Task.FromResult(true);
    public int Watches { get; private set; }
    public bool OwnWindowKeysCount { get; private set; }

    public IInputWatch WatchUserInput(Action onUserInput)
    {
        Watches++;
        UserInput = onUserInput;
        OwnWindowKeysCount = false;
        return new InputWatch(this);
    }

    private sealed class InputWatch(FakeEnvironment env) : IInputWatch
    {
        public Task<bool> Started => env.WatchStarts;
        public void CountKeysInOwnWindows() => env.OwnWindowKeysCount = true;
        public void Dispose() => env.UserInput = null;
    }

    // The keyboard taken for a second key
    /// <summary>The handlers while the keys are intercepted, otherwise null.</summary>
    public Func<int, bool, bool>? OnKey { get; private set; }
    public Action? OnClick { get; private set; }
    public bool CanIntercept { get; set; } = true;
    /// <summary>The keys Windows sees as down. While it is null, <see cref="KeysDown"/> answers.</summary>
    public HashSet<int>? Down { get; set; }

    public IDisposable? InterceptKeys(Func<int, bool, bool> onKey, Action onClick)
    {
        if (!CanIntercept) return null;
        (OnKey, OnClick) = (onKey, onClick);
        return new Unsubscribe(() => (OnKey, OnClick) = (null, null));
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

    public async Task<CaptureResult> CaptureSelectionAsync(HotkeyChord? trigger, CaptureSettings settings, Func<Task> beforeCopy,
        CaptureResult? held, CancellationToken cancellationToken)
    {
        Calls++;
        var captured = result();
        if (captured.Failure != CaptureFailure.KeysHeld) await beforeCopy();
        return captured;
    }
}

/// <summary>Answers the wait for a second key when the test sets <see cref="Answer"/>.</summary>
internal sealed class FakeSecondKeys : ISecondKeyListener
{
    public TaskCompletionSource<SecondKeyChoice> Answer { get; } = new();
    public List<(HotkeyChord Trigger, IReadOnlyDictionary<HotkeyChord, string> Keys, TimeSpan Timeout)> Waits { get; } = [];

    public async Task<SecondKeyChoice> WaitAsync(HotkeyChord trigger, IReadOnlyDictionary<HotkeyChord, string> keys, TimeSpan timeout,
        Func<Task> keysReleased, CancellationToken ct)
    {
        Waits.Add((trigger, keys, timeout));
        var choice = await Answer.Task.WaitAsync(ct);
        await keysReleased();
        return choice;
    }
}

internal sealed class FakeProvider : ITextProvider
{
    public List<string> Inputs { get; } = [];
    public List<string> Prompts { get; } = [];
    public List<RewriteRequest> Requests { get; } = [];
    public Func<string, CancellationToken, Task<LlmResult>> Behavior { get; set; } =
        (text, _) => Task.FromResult(LlmResult.Ok(text.ToUpperInvariant()));

    /// <summary>The model's limit as the pre-flight check sees it; null (the default) means unknown.</summary>
    public Func<RewriteRequest, ContextLimit?> ContextLimit { get; set; } = _ => null;
    public int ContextQueries { get; private set; }

    public Task<LlmResult> ProcessAsync(RewriteRequest request, ProviderSettings providers, CancellationToken cancellationToken)
    {
        lock (Inputs)
        {
            Inputs.Add(request.Text);
            Prompts.Add(request.Prompt);
            Requests.Add(request);
        }
        return Behavior(request.Text, cancellationToken);
    }

    public Task<ContextLimit?> GetContextLimitAsync(RewriteRequest request, ProviderSettings providers, CancellationToken cancellationToken)
    {
        ContextQueries++;
        return Task.FromResult(ContextLimit(request));
    }
}

internal sealed class FakeUi : IOperationUi
{
    public List<(string Message, NotificationKind Kind, string? Detail)> Notifications { get; } = [];
    /// <summary>The mode the popup returns; null cancels it.</summary>
    public string? ModeChoice { get; set; } = DefaultModes.GrammarId;
    public IReadOnlyList<ModeChoice> OfferedModes { get; private set; } = [];
    public List<(LengthCheck Check, bool CanPaste)> LengthQuestions { get; } = [];
    public LengthDecision LengthAnswer { get; set; } = LengthDecision.Discard;
    public bool ModeChoiceConfirmsSend { get; set; } = true;
    public bool ConfirmSend { get; set; } = true;
    public bool ConfirmLong { get; set; } = true;
    public int ConfirmSendCalls { get; private set; }
    public int ChooseCalls { get; private set; }

    public Task<string?> ChooseModeAsync(SendPreview preview, IReadOnlyList<ModeChoice> modes, CancellationToken cancellationToken)
    {
        ChooseCalls++;
        OfferedModes = modes;
        WhileChoosing?.Invoke();
        return Task.FromResult(ModeChoice);
    }

    public Action? WhileChoosing { get; set; }

    /// <summary>Runs while the length question is open, before it is answered: to model a click or key press then.</summary>
    public Action? WhileAskingAboutLength { get; set; }

    public Task<LengthDecision> AskAboutLengthAsync(LengthCheck check, bool canPaste, CancellationToken cancellationToken)
    {
        LengthQuestions.Add((check, canPaste));
        WhileAskingAboutLength?.Invoke();
        return Task.FromResult(LengthAnswer);
    }

    public Task<bool> ConfirmLongTextAsync(int length, int threshold, CancellationToken cancellationToken) => Task.FromResult(ConfirmLong);

    public Task<bool> ConfirmSendAsync(SendPreview preview, CancellationToken cancellationToken)
    {
        ConfirmSendCalls++;
        IndicatorLog.Add("question");
        return Task.FromResult(ConfirmSend);
    }

    public void Notify(string message, NotificationKind kind, IntPtr sourceWindow, string? detail = null)
    {
        lock (Notifications)
        {
            Notifications.Add((message, kind, detail));
            BusyAtNotify.Add(Busy);
        }
    }

    public void LastResultChanged(bool available) { }

    /// <summary>What the working indicator was told about network waits, in order.</summary>
    public List<bool> NetworkWaits { get; } = [];

    public void SetNetworkWait(bool waiting)
    {
        lock (NetworkWaits) NetworkWaits.Add(waiting);
    }

    public int Busy { get; private set; }
    public int BusyStarts { get; private set; }
    /// <summary>The busy count when each notification was shown.</summary>
    public List<int> BusyAtNotify { get; } = [];

    /// <summary>The estimate of each SetBusy(true).</summary>
    public List<TimeSpan?> Estimates { get; } = [];

    public void SetBusy(bool busy, TimeSpan? estimate = null)
    {
        if (busy)
        {
            BusyStarts++;
            Estimates.Add(estimate);
        }
        Busy += busy ? 1 : -1;
        IndicatorLog.Add(busy ? "move" : "done");
    }

    /// <summary>What the working indicator was told, in order: "still" and "released" for the wait for a second key, "move" and "done" for the rewrite.</summary>
    public List<string> IndicatorLog { get; } = [];

    public void SetSecondKeyWait(bool waiting)
    {
        Busy += waiting ? 1 : -1;
        IndicatorLog.Add(waiting ? "still" : "released");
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

/// <summary>A wall clock that tests set and move, in UTC, for code that stamps or ages dates.</summary>
internal sealed class ManualClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;

    public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();

    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
}

/// <summary>Answers with <paramref name="respond"/> once <paramref name="gate"/> ends, whatever the cancellation says.</summary>
internal sealed class GatedHandler(Task gate, Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await gate.ConfigureAwait(false);
        return respond(request);
    }
}

/// <summary>
/// A wall clock whose timers (and so <c>Task.Delay(…, clock)</c>) fire only when the test moves it with
/// <see cref="Advance"/>. One-shot timers only, which is what <c>Task.Delay</c> creates.
/// </summary>
internal sealed class SteppedClock(DateTimeOffset now) : TimeProvider
{
    private readonly Lock _gate = new();
    private readonly List<SteppedTimer> _timers = [];
    private DateTimeOffset _now = now;

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate) return _now;
    }

    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

    /// <summary>Timers waiting to fire.</summary>
    public int PendingTimers
    {
        get
        {
            lock (_gate) return _timers.Count(t => t.Due is not null);
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new SteppedTimer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>Moves the clock and fires the timers that are due by then.</summary>
    public void Advance(TimeSpan by)
    {
        List<SteppedTimer> due;
        lock (_gate)
        {
            _now += by;
            due = _timers.Where(t => t.Due <= _now).ToList();
            foreach (var timer in due) timer.Due = null;
        }
        foreach (var timer in due) timer.Fire();
    }

    private sealed class SteppedTimer(SteppedClock clock, TimerCallback callback, object? state) : ITimer
    {
        public DateTimeOffset? Due { get; set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock._gate)
            {
                if (!clock._timers.Contains(this)) clock._timers.Add(this);
                Due = dueTime == Timeout.InfiniteTimeSpan ? null : clock._now + dueTime;
            }
            return true;
        }

        public void Fire() => callback(state);

        public void Dispose()
        {
            lock (clock._gate) clock._timers.Remove(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

internal static class TestChords
{
    public static HotkeyChord Parse(string text) =>
        HotkeyParser.TryParse(text, out var chord, out var error) ? chord : throw new ArgumentException(error);
}
