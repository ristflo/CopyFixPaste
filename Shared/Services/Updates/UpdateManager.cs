using System.Globalization;
using System.Text.Json;
using CopyFixPaste.Configuration;

namespace CopyFixPaste.Services.Updates;

internal enum UpdateStatus
{
    /// <summary>Not checked in this session.</summary>
    NotChecked,
    Checking,
    UpToDate,
    Available,
    Downloading,
    /// <summary>Downloaded and verified; waits until no rewrite runs (and, when automatic, until Settings is closed).</summary>
    Waiting,
    Installing,
    Failed,
}

/// <param name="Release">The newer release, while one is known.</param>
/// <param name="Message">What to show in Settings: an error, or why nothing is offered.</param>
/// <param name="WaitsForSettings">Waiting: an automatic install that goes on when Settings closes.</param>
internal sealed record UpdateState(UpdateStatus Status, ReleaseInfo? Release = null, string? Message = null, bool WaitsForSettings = false);

/// <summary>The answer to "a new version is available".</summary>
internal enum UpdateChoice
{
    /// <summary>Download, check and install it now.</summary>
    Install,
    /// <summary>Don't offer this version again; a newer one is offered.</summary>
    Skip,
    /// <summary>Ask again at the next daily check. Also when the question is closed or opens the download page.</summary>
    Later,
}

/// <summary>What the update needs from the app.</summary>
internal interface IUpdateHost
{
    /// <summary>A rewrite is running; the swap waits for it.</summary>
    bool IsBusy { get; }

    bool SettingsOpen { get; }

    /// <summary>
    /// Asks what to do with a new version, once no rewrite runs. An automatic check asks without taking the keyboard
    /// focus; a check the user started may. Completes with the answer, <see cref="UpdateChoice.Later"/> when the question
    /// is closed, and closes the question with that answer when <paramref name="ct"/> is cancelled.
    /// </summary>
    /// <param name="cannotInstall">Why this copy can't install it, or null; then the question offers the download page instead.</param>
    Task<UpdateChoice> AskAsync(ReleaseInfo release, bool manual, string? cannotInstall, CancellationToken ct);

    /// <summary>Starts the new exe. Throws when it can't be started.</summary>
    void StartProcess(string exePath, IReadOnlyList<string> arguments);

    /// <summary>Exits the app, so the new exe can take over.</summary>
    void ExitApp();
}

/// <summary>
/// Checks for updates and installs them, as the user chose on the App tab: a check 2 minutes after start and then
/// at most once a day. A new version that wasn't skipped is offered in a question (install, skip this version, remind
/// me later); with "Install automatically" it is downloaded, checked and swapped in without asking, as soon as no
/// rewrite runs and Settings is closed. A check that fails is logged and otherwise silent, unless the user asked for
/// it. Runs on the UI thread; the network and the disk work are awaited.
/// </summary>
internal sealed class UpdateManager : IDisposable
{
    /// <summary>The first automatic check after start; nothing competes with start-up for the network then.</summary>
    public static readonly TimeSpan FirstCheckDelay = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan CheckInterval = TimeSpan.FromHours(24);
    /// <summary>After a check that failed (offline, GitHub down), the next one waits this long rather than a day.</summary>
    public static readonly TimeSpan RetryInterval = TimeSpan.FromHours(1);
    /// <summary>The shortest wait the timer is set to, so nothing can make it fire over and over.</summary>
    public static readonly TimeSpan MinimumTimerDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DefaultBusyRetry = TimeSpan.FromSeconds(2);

    private readonly UpdateService _service;
    private readonly ConfigStore _store;
    private readonly IUpdateHost _host;
    private readonly string _exePath;
    private readonly string _currentVersion;
    private readonly TimeProvider _time;
    private readonly string? _cannotInstall;
    private readonly bool _installFolder;
    private readonly TimeSpan _busyRetry;
    private readonly DateTimeOffset _startedAt;
    private ITimer? _timer;
    /// <summary>The open question about a new version, cancelled when its answer no longer matters.</summary>
    private CancellationTokenSource? _question;
    /// <summary>The version <see cref="_question"/> offers.</summary>
    private Version? _questionVersion;
    /// <summary>The last check that was started, successful or not, so a failing check doesn't repeat at once.</summary>
    private DateTimeOffset? _lastAttempt;
    private (PreparedUpdate Update, InstallStart Start)? _pending;
    /// <summary>The app exits: a download ends, and nothing is swapped in or started any more.</summary>
    private readonly CancellationTokenSource _stopping = new();

    /// <param name="cannotInstall">Why this copy can't replace itself (a development build, a folder it can't write), or null.</param>
    /// <param name="installFolder">The exe runs from the folder CopyFixPaste installed; elsewhere only its own documents are replaced.</param>
    public UpdateManager(UpdateService service, ConfigStore store, IUpdateHost host, string exePath, string currentVersion,
        TimeProvider? time = null, string? cannotInstall = null, bool installFolder = false, TimeSpan? busyRetry = null)
    {
        _service = service;
        _store = store;
        _host = host;
        _exePath = exePath;
        _currentVersion = currentVersion;
        _time = time ?? TimeProvider.System;
        _cannotInstall = cannotInstall;
        _installFolder = installFolder;
        _busyRetry = busyRetry ?? DefaultBusyRetry;
        _startedAt = _time.GetUtcNow();
    }

    public UpdateState State { get; private set; } = new(UpdateStatus.NotChecked);

    /// <summary>Raised on the UI thread whenever <see cref="State"/> changes.</summary>
    public event Action? StateChanged;

    public DateTimeOffset? LastCheck => _store.Current.Updates.LastCheck;

    /// <summary>Null when updates can be installed here; otherwise the reason, for the App tab.</summary>
    public string? CannotInstall => _cannotInstall;

    private bool IsWorking => State.Status is UpdateStatus.Checking or UpdateStatus.Downloading or UpdateStatus.Waiting or UpdateStatus.Installing;

    /// <summary>The question asked last and what was done with its answer; tests await it.</summary>
    internal Task Question { get; private set; } = Task.CompletedTask;

    /// <summary>What an install waits for, besides a running rewrite.</summary>
    private enum InstallStart
    {
        /// <summary>The user chose it in Settings: at once.</summary>
        Now,
        /// <summary>The user chose it in the question while Settings was open: when Settings closes.</summary>
        AfterSettings,
        /// <summary>Nobody chose it: when Settings closes, if "Install automatically" is still on then.</summary>
        Automatic,
    }

    private void Set(UpdateState state)
    {
        State = state;
        // Skipped, or downloading from Settings while the question is open: it has no answer left to give.
        if (state.Status is UpdateStatus.UpToDate or UpdateStatus.Downloading or UpdateStatus.Waiting or UpdateStatus.Installing)
            _question?.Cancel();
        StateChanged?.Invoke();
    }

    // ---------------- Schedule ----------------

    /// <summary>
    /// When the next automatic check is due: 2 minutes after start, 24 hours after the last successful check, and an
    /// hour after the last attempt, so a check that fails (offline) is not repeated at once.
    /// </summary>
    public static DateTimeOffset NextCheck(DateTimeOffset startedAt, DateTimeOffset? lastCheck, DateTimeOffset now,
        DateTimeOffset? lastAttempt = null)
    {
        var due = startedAt + FirstCheckDelay;
        // A last check in the future (the clock was changed) counts as now, so the checks don't stop for long.
        if (lastCheck is { } last) due = Max(due, Min(last, now) + CheckInterval);
        if (lastAttempt is { } attempt) due = Max(due, attempt + RetryInterval);
        return due;

        static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;
        static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;
    }

    /// <summary>
    /// Sets the one timer for the next automatic check, or none when automatic checks are off. Call it at start-up
    /// and after Settings was saved. The timer fires on the thread pool; the check runs on the captured UI context.
    /// It never fires sooner than <see cref="MinimumTimerDelay"/>.
    /// </summary>
    public void Schedule()
    {
        _timer?.Dispose();
        _timer = null;
        if (_stopping.IsCancellationRequested || !_store.Current.Updates.CheckAutomatically) return;

        var delay = DelayUntilNextCheck();
        var context = SynchronizationContext.Current;
        _timer = _time.CreateTimer(_ =>
        {
            void Run() => _ = RunScheduledAsync();
            if (context is null) Run();
            else context.Post(_ => Run(), null);
        }, null, delay, Timeout.InfiniteTimeSpan);
    }

    /// <summary>How long the timer waits from now: until <see cref="NextCheck"/>, but at least <see cref="MinimumTimerDelay"/>.</summary>
    internal TimeSpan DelayUntilNextCheck()
    {
        var now = _time.GetUtcNow();
        var delay = NextCheck(_startedAt, LastCheck, now, _lastAttempt) - now;
        return delay < MinimumTimerDelay ? MinimumTimerDelay : delay;
    }

    private async Task RunScheduledAsync()
    {
        try
        {
            if (_store.Current.Updates.CheckAutomatically) await CheckAsync(manual: false);
        }
        catch (Exception ex)
        {
            Diagnostics.Error("update", ex);
        }
        Schedule();
    }

    // ---------------- Check ----------------

    /// <summary>
    /// Asks GitHub for the latest release. An automatic check is silent when it fails and doesn't offer a skipped
    /// version; a manual one reports both. A new version is offered in a question (<see cref="IUpdateHost.AskAsync"/>),
    /// which this doesn't wait for: an automatic install goes ahead without one.
    /// </summary>
    public async Task CheckAsync(bool manual, CancellationToken ct = default)
    {
        // Counted even when skipped below, so a due check during a download or a wait is not due again at once.
        _lastAttempt = _time.GetUtcNow();
        if (IsWorking) return;
        var before = State;
        Set(new UpdateState(UpdateStatus.Checking));

        ReleaseInfo? release;
        try
        {
            release = await _service.GetLatestAsync(ct);
        }
        catch (Exception ex) when (ex is UpdateException or HttpRequestException or OperationCanceledException or JsonException or IOException)
        {
            Diagnostics.Log("update", $"check failed: {ex.GetType().Name}");
            Set(manual ? new UpdateState(UpdateStatus.Failed, Message: "The check for updates failed. Check your connection, or try again later.")
                : before);
            return;
        }

        RecordCheck();
        if (release is null || !AppVersions.IsNewer(release.Version, _currentVersion))
        {
            Diagnostics.Log("update", "up to date");
            Set(new UpdateState(UpdateStatus.UpToDate));
            return;
        }

        Diagnostics.Log("update", $"version {release.DisplayVersion} is available");
        if (!manual && AppVersions.Parse(_store.Current.Updates.SkippedVersion) == release.Version) // "2.1" from an older version is 2.1.0
        {
            Set(new UpdateState(UpdateStatus.UpToDate, Message: $"Version {release.DisplayVersion} is skipped."));
            return;
        }

        Set(new UpdateState(UpdateStatus.Available, release));
        if (!manual && _store.Current.Updates.InstallAutomatically && _cannotInstall is null)
        {
            await InstallAsync(InstallStart.Automatic, ct);
            return;
        }
        // One question at a time. An open one is replaced when it offers an older version, or when the check was
        // started in Settings, where the question opens in front of Settings rather than wherever the open one is.
        if (_question is { } open)
        {
            if (!manual && _questionVersion == release.Version) return;
            open.Cancel();
        }
        Question = AskAsync(release, manual);
    }

    /// <summary>
    /// Offers the version and does what the user chose. The answer may come hours later, so it counts only while that
    /// version is still the one offered and nothing else started. An answer given while a check runs waits for it.
    /// </summary>
    private async Task AskAsync(ReleaseInfo release, bool manual)
    {
        using var question = new CancellationTokenSource();
        _question = question;
        _questionVersion = release.Version;
        try
        {
            var choice = await _host.AskAsync(release, manual, _cannotInstall, question.Token);
            if (question.IsCancellationRequested) return; // withdrawn: its answer is Later
            if (State.Status == UpdateStatus.Checking) await LeavesAsync(UpdateStatus.Checking);
            if (State.Release?.Version != release.Version || State.Status is not (UpdateStatus.Available or UpdateStatus.Failed)) return;

            Diagnostics.Log("update", $"version {release.DisplayVersion}: {choice}");
            switch (choice)
            {
                case UpdateChoice.Install when _cannotInstall is null:
                    // With Settings open, the restart waits until it closes, as an automatic install does: a restart
                    // now would lose changes not saved there. Install now in Settings installs at once.
                    await InstallAsync(_host.SettingsOpen ? InstallStart.AfterSettings : InstallStart.Now, CancellationToken.None);
                    break;
                case UpdateChoice.Skip:
                    Skip();
                    break;
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Error("update", ex);
        }
        finally
        {
            // A newer question may have replaced this one already.
            if (_question == question) _question = null;
        }
    }

    /// <summary>Completes when <see cref="State"/> is no longer <paramref name="status"/>.</summary>
    private Task LeavesAsync(UpdateStatus status)
    {
        var left = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChange()
        {
            if (State.Status == status) return;
            StateChanged -= OnChange;
            left.TrySetResult();
        }
        StateChanged += OnChange;
        OnChange();
        return left.Task;
    }

    /// <summary>
    /// Stores the time of the check, so the next start waits for the rest of the day. Kept in memory only while the
    /// settings didn't come from their file (see <see cref="ConfigStore.SaveState"/>).
    /// </summary>
    private void RecordCheck()
    {
        var now = _time.GetLocalNow();
        _store.SaveState(c => c.Updates.LastCheck = now);
    }

    /// <summary>Stops offering the available version; a newer one is offered again.</summary>
    public void Skip()
    {
        if (State.Release is not { } release) return;
        _store.SaveState(c => c.Updates.SkippedVersion = release.DisplayVersion);
        Set(new UpdateState(UpdateStatus.UpToDate, Message: $"Version {release.DisplayVersion} is skipped."));
    }

    // ---------------- Install ----------------

    /// <summary>
    /// Downloads, verifies and unpacks the available release, then swaps it in as soon as no rewrite runs. On any
    /// problem nothing is changed and the state says to use the release page.
    /// </summary>
    public Task InstallAsync(CancellationToken ct = default) => InstallAsync(InstallStart.Now, ct);

    private async Task InstallAsync(InstallStart start, CancellationToken ct)
    {
        if (State.Release is not { } release || IsWorking || _stopping.IsCancellationRequested) return;
        if (_cannotInstall is not null)
        {
            Set(new UpdateState(UpdateStatus.Failed, release, $"{_cannotInstall} Download the new version from the release page."));
            return;
        }

        Set(new UpdateState(UpdateStatus.Downloading, release));
        try
        {
            using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, _stopping.Token);
            var prepared = await _service.PrepareAsync(release, _store.DataFolder, either.Token);
            if (_stopping.IsCancellationRequested) return;
            Diagnostics.Log("update", $"version {release.DisplayVersion} downloaded and verified");
            _pending = (prepared, start);
        }
        catch (Exception) when (_stopping.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex) when (ex is UpdateException or HttpRequestException or OperationCanceledException or IOException
                                       or UnauthorizedAccessException)
        {
            Diagnostics.Log("update", $"download failed: {ex.GetType().Name}");
            var reason = ex is UpdateException ? ex.Message : "The download failed.";
            Set(new UpdateState(UpdateStatus.Failed, release, $"{reason} Nothing was installed; download it from the release page."));
            return;
        }

        Set(new UpdateState(UpdateStatus.Waiting, release, WaitsForSettings: start != InstallStart.Now && _host.SettingsOpen));
        await InstallWhenIdleAsync(ct);
    }

    /// <summary>
    /// Call before the app closes its windows to exit, for whatever reason. An update that waits is dropped: closing
    /// Settings would otherwise install it and start the app again. The next check offers it anew.
    /// </summary>
    public void Stop()
    {
        if (_stopping.IsCancellationRequested) return;
        _pending = null;
        _timer?.Dispose();
        _timer = null;
        _stopping.Cancel();
        _question?.Cancel();
    }

    /// <summary>Call when Settings closes: an install can wait for that.</summary>
    public void OnSettingsClosed()
    {
        if (_pending is not null) _ = InstallWhenIdleAsync(CancellationToken.None);
    }

    /// <summary>
    /// Install now for an install that waits for Settings to close: the user asked for it, so it no longer
    /// waits (only for a running rewrite). The app restarts; unsaved changes in Settings are lost.
    /// </summary>
    public Task InstallWaitingNow()
    {
        if (_pending is not { } pending) return Task.CompletedTask;
        _pending = (pending.Update, InstallStart.Now);
        Set(new UpdateState(UpdateStatus.Waiting, pending.Update.Release));
        return InstallWhenIdleAsync(CancellationToken.None);
    }

    /// <summary>
    /// Waits while a rewrite runs, checking every 2 seconds only while an update is waiting. The swap follows its last
    /// check without a wait between them, and takes the pending update away, so calling this again starts nothing twice.
    /// </summary>
    private async Task InstallWhenIdleAsync(CancellationToken ct)
    {
        while (_pending is { } pending)
        {
            if (pending.Start == InstallStart.Automatic && !_host.SettingsOpen && !_store.Current.Updates.InstallAutomatically)
            {
                // Turned off since the download began. The user can still install it from the App tab.
                Diagnostics.Log("update", "automatic installs were turned off; not installed");
                _pending = null;
                Set(new UpdateState(UpdateStatus.Available, pending.Update.Release));
                return;
            }
            bool forSettings = pending.Start != InstallStart.Now && _host.SettingsOpen;
            if (State is { Status: UpdateStatus.Waiting } waiting && waiting.WaitsForSettings != forSettings)
                Set(waiting with { WaitsForSettings = forSettings });
            if (forSettings) return; // OnSettingsClosed resumes
            if (!_host.IsBusy)
            {
                SwapAndRestart(pending.Update);
                return;
            }
            await Task.Delay(_busyRetry, _time, ct);
        }
    }

    private void SwapAndRestart(PreparedUpdate update)
    {
        _pending = null;
        var release = update.Release;
        Set(new UpdateState(UpdateStatus.Installing, release));

        IDisposable verified;
        try
        {
            verified = UpdateSwap.Apply(_exePath, update.Folder, _installFolder, update.ExeSha256);
        }
        catch (Exception ex) when (ex is UpdateException or IOException or UnauthorizedAccessException)
        {
            Diagnostics.Error("update", ex);
            var reason = ex is UpdateException ? ex.Message : "The new version could not be put in place.";
            Set(new UpdateState(UpdateStatus.Failed, release, ex is RollbackException ? ex.Message
                : $"{reason} Nothing was changed; download it from the release page."));
            return;
        }

        try
        {
            using (verified) // nothing can change the exe between its check and its start
            {
                _host.StartProcess(_exePath, [Core.CommandLine.AfterUpdateArgument, _currentVersion,
                    Core.CommandLine.WaitPidArgument, Environment.ProcessId.ToString(CultureInfo.InvariantCulture)]);
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Error("update", ex);
            var message = "The new version could not be started, so the current one was kept. Download it from the release page.";
            try
            {
                UpdateSwap.Undo(_exePath);
            }
            catch (RollbackException undo)
            {
                Diagnostics.Error("update-undo", undo);
                message = undo.Message;
            }
            Set(new UpdateState(UpdateStatus.Failed, release, message));
            return;
        }

        Diagnostics.Log("update", $"swapped in version {release.DisplayVersion}; exiting");
        _host.ExitApp();
    }

    public void Dispose()
    {
        Stop();
        _service.Dispose();
    }
}

/// <summary>The status line of the Updates block on the App tab.</summary>
internal static class UpdateText
{
    public static string Describe(UpdateState state, DateTimeOffset? lastCheck, string currentVersion, string? cannotInstall)
    {
        var version = state.Release?.DisplayVersion;
        var checkedAt = lastCheck is { } at ? $" Last checked {at.LocalDateTime.ToString("g", CultureInfo.CurrentCulture)}." : "";
        return state.Status switch
        {
            UpdateStatus.Checking => "Checking for updates…",
            UpdateStatus.UpToDate => (state.Message ?? $"CopyFixPaste {currentVersion} is the latest version.") + checkedAt,
            UpdateStatus.Available => $"Version {version} is available." + (cannotInstall is null ? "" : " " + cannotInstall),
            UpdateStatus.Downloading => $"Downloading and checking version {version}…",
            UpdateStatus.Waiting when state.WaitsForSettings => $"Version {version} is downloaded and checked. It installs when you close Settings.",
            UpdateStatus.Waiting => $"Version {version} is downloaded and checked. It installs when no rewrite runs.",
            UpdateStatus.Installing => $"Installing version {version}…",
            UpdateStatus.Failed => state.Message ?? "The update failed.",
            _ => lastCheck is null ? "Not checked yet." : checkedAt.TrimStart(),
        };
    }
}
