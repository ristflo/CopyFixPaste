using System.Net;
using CopyFixPaste.Configuration;
using CopyFixPaste.Services.Installation;
using CopyFixPaste.Services.Updates;

namespace CopyFixPaste.Tests;

public sealed class UpdateSwapTests : IDisposable
{
    private readonly TempFolder _temp = new("swap-");

    public void Dispose() => _temp.Dispose();

    private (string Exe, string Staged) Layout()
    {
        var exe = _temp.File(@"app\CopyFixPaste.exe", "old exe");
        _temp.File(@"app\README.md", "# CopyFixPaste old");
        var staged = Path.Combine(_temp.Path, @"data\updates\CopyFixPaste-2.1");
        _temp.File(@"data\updates\CopyFixPaste-2.1\CopyFixPaste.exe", "new exe");
        _temp.File(@"data\updates\CopyFixPaste-2.1\README.md", "# CopyFixPaste new");
        _temp.File(@"data\updates\CopyFixPaste-2.1\licenses\Apache-2.0.txt", "license");
        return (exe, staged);
    }

    [Fact]
    public void The_running_exe_becomes_old_and_the_new_files_move_in()
    {
        var (exe, staged) = Layout();

        UpdateSwap.Apply(exe, staged, installFolder: false);

        Assert.Equal("new exe", File.ReadAllText(exe));
        Assert.Equal("old exe", File.ReadAllText(exe + ".old"));
        Assert.Equal("# CopyFixPaste new", File.ReadAllText(Path.Combine(_temp.Path, @"app\README.md")));
        Assert.Equal("license", File.ReadAllText(Path.Combine(_temp.Path, @"app\licenses\Apache-2.0.txt")));
        Assert.False(File.Exists(Path.Combine(staged, "CopyFixPaste.exe")));
    }

    [Fact]
    public void A_renamed_exe_keeps_its_name()
    {
        var (_, staged) = Layout();
        var renamed = _temp.File(@"app\CFP.exe", "old renamed");

        UpdateSwap.Apply(renamed, staged, installFolder: false);

        Assert.Equal("new exe", File.ReadAllText(renamed));
        Assert.Equal("old renamed", File.ReadAllText(renamed + ".old"));
    }

    [Fact]
    public void When_the_new_exe_cannot_move_in_the_old_one_is_put_back()
    {
        var (exe, staged) = Layout();
        using (File.Open(Path.Combine(staged, "CopyFixPaste.exe"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.ThrowsAny<IOException>(() => UpdateSwap.Apply(exe, staged, installFolder: false));
        }

        Assert.Equal("old exe", File.ReadAllText(exe));
        Assert.False(File.Exists(exe + ".old"));
    }

    [Fact]
    public void A_foreign_readme_next_to_a_portable_exe_is_kept()
    {
        var (exe, staged) = Layout();
        var readme = _temp.File(@"app\README.md", "# Some other program");

        UpdateSwap.Apply(exe, staged, installFolder: false);

        Assert.Equal("# Some other program", File.ReadAllText(readme));
        Assert.Equal("new exe", File.ReadAllText(exe));
        Assert.True(File.Exists(Path.Combine(staged, "README.md"))); // left for the clean-up
    }

    [Fact]
    public void Foreign_license_texts_next_to_foreign_notices_are_kept()
    {
        var (exe, staged) = Layout();
        var notices = _temp.File(@"app\THIRD-PARTY-NOTICES.txt", "Other program's notices");
        var license = _temp.File(@"app\licenses\Apache-2.0.txt", "their license");
        _temp.File(@"data\updates\CopyFixPaste-2.1\THIRD-PARTY-NOTICES.txt", "CopyFixPaste includes new");

        UpdateSwap.Apply(exe, staged, installFolder: false);

        Assert.Equal("Other program's notices", File.ReadAllText(notices));
        Assert.Equal("their license", File.ReadAllText(license));
        Assert.Equal("new exe", File.ReadAllText(exe));
    }

    [Fact]
    public void In_the_install_folder_every_package_file_is_replaced()
    {
        var (exe, staged) = Layout();
        var readme = _temp.File(@"app\README.md", "edited by hand");

        UpdateSwap.Apply(exe, staged, installFolder: true);

        Assert.Equal("# CopyFixPaste new", File.ReadAllText(readme));
    }

    [Fact]
    public void Undo_puts_the_old_exe_back_after_a_failed_start()
    {
        var (exe, staged) = Layout();
        UpdateSwap.Apply(exe, staged, installFolder: false);

        UpdateSwap.Undo(exe);

        Assert.Equal("old exe", File.ReadAllText(exe));
        Assert.False(File.Exists(exe + ".old"));
    }

    [Fact]
    public void A_staged_folder_without_an_exe_changes_nothing()
    {
        var (exe, _) = Layout();
        var empty = Directory.CreateDirectory(Path.Combine(_temp.Path, "empty")).FullName;

        Assert.Throws<UpdateException>(() => UpdateSwap.Apply(exe, empty, installFolder: false));
        Assert.Equal("old exe", File.ReadAllText(exe));
    }

    [Fact]
    public void Clean_up_deletes_the_old_exe_and_the_downloads_by_name_and_keeps_anything_else()
    {
        var (exe, staged) = Layout();
        UpdateSwap.Apply(exe, staged, installFolder: false);
        var data = Path.Combine(_temp.Path, "data");
        _temp.File(@"data\updates\CopyFixPaste-2.1-win-x64-portable.zip", "zip");
        _temp.File(@"data\updates\CopyFixPaste-2.1-win-x64-portable.zip.sha256", "hash");
        var foreign = _temp.File(@"data\updates\notes.txt", "the user's");
        var settings = _temp.File(@"data\CopyFixPaste.settings.jsonc", "{}");

        UpdateSwap.CleanUp(exe, data);

        Assert.False(File.Exists(exe + ".old"));
        Assert.True(File.Exists(exe));
        Assert.False(Directory.Exists(staged));
        Assert.False(File.Exists(Path.Combine(data, @"updates\CopyFixPaste-2.1-win-x64-portable.zip")));
        Assert.True(File.Exists(foreign)); // and so the updates folder stays
        Assert.True(File.Exists(settings));
    }

    [Fact]
    public void Clean_up_removes_a_bare_version_folder_of_an_earlier_build_only_in_an_own_folder()
    {
        var (exe, staged) = Layout();
        UpdateSwap.Apply(exe, staged, installFolder: false);
        var data = Path.Combine(_temp.Path, "data");
        var earlier = _temp.File(@"data\updates\2.0.9\CopyFixPaste.exe", "staged by an earlier 2.0 build");

        UpdateSwap.CleanUp(exe, data);
        Assert.True(File.Exists(earlier)); // a folder like Downloads: a bare version name may be another program's

        UpdateSwap.CleanUp(exe, data, ownFolder: true);
        Assert.False(File.Exists(earlier));
        Assert.False(Directory.Exists(Path.Combine(data, "updates")));
    }

    [Fact]
    public void Clean_up_removes_the_empty_updates_folder()
    {
        var (exe, staged) = Layout();
        UpdateSwap.Apply(exe, staged, installFolder: false);
        var data = Path.Combine(_temp.Path, "data");

        UpdateSwap.CleanUp(exe, data);

        Assert.False(Directory.Exists(Path.Combine(data, "updates")));
    }
}

internal sealed class FakeUpdateHost : IUpdateHost
{
    // Read by the install loop on another thread while the test changes them.
    private volatile bool _isBusy;
    private volatile bool _settingsOpen;

    public bool IsBusy { get => _isBusy; set => _isBusy = value; }
    public bool SettingsOpen { get => _settingsOpen; set => _settingsOpen = value; }
    /// <summary>Every question asked: the release, whether the user started the check, and why it can't be installed.</summary>
    public List<(ReleaseInfo Release, bool Manual, string? CannotInstall)> Asked { get; } = [];
    /// <summary>The answer every question gets at once; null leaves it open until <see cref="Answer"/>.</summary>
    public UpdateChoice? AnswerAtOnce { get; set; }
    /// <summary>Questions closed because their answer no longer mattered.</summary>
    public int Withdrawn { get; private set; }
    private TaskCompletionSource<UpdateChoice>? _open;
    public List<(string Exe, IReadOnlyList<string> Arguments)> Started { get; } = [];
    public bool FailToStart { get; set; }
    public int Exits { get; private set; }

    public Task<UpdateChoice> AskAsync(ReleaseInfo release, bool manual, string? cannotInstall, CancellationToken ct)
    {
        Asked.Add((release, manual, cannotInstall));
        var answer = new TaskCompletionSource<UpdateChoice>(TaskCreationOptions.RunContinuationsAsynchronously);
        ct.Register(() =>
        {
            if (answer.TrySetResult(UpdateChoice.Later)) Withdrawn++;
        });
        if (AnswerAtOnce is { } choice) answer.TrySetResult(choice);
        _open = answer;
        return answer.Task;
    }

    /// <summary>Answers the open question, as a click in it would.</summary>
    public void Answer(UpdateChoice choice) => _open!.TrySetResult(choice);

    public void StartProcess(string exePath, IReadOnlyList<string> arguments)
    {
        if (FailToStart) throw new System.ComponentModel.Win32Exception(2);
        Started.Add((exePath, arguments));
    }

    public void ExitApp() => Exits++;
}

public sealed class UpdateManagerTests : IDisposable
{
    private readonly TempFolder _temp = new("updates-");
    private readonly FakeGitHub _github;
    private readonly ConfigStore _store;
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero));
    private readonly FakeUpdateHost _host = new();
    private readonly string _exe;

    public UpdateManagerTests()
    {
        _github = new FakeGitHub(_temp);
        _exe = _temp.File(@"app\CopyFixPaste.exe", "old exe");
        _store = new ConfigStore(Path.Combine(_temp.Path, "data", ConfigFormat.FileName), _clock);
        _store.Save(AppConfig.CreateDefault());
    }

    public void Dispose()
    {
        _github.Dispose();
        _temp.Dispose();
    }

    private UpdateManager Manager(string current = "1.0", string? cannotInstall = null, Action<AppConfig>? setup = null)
    {
        if (setup is not null)
        {
            var config = _store.Current.Clone();
            setup(config);
            _store.Save(config);
        }
        return new UpdateManager(new UpdateService(_github.Handler), _store, _host, _exe, current, _clock, cannotInstall,
            busyRetry: TimeSpan.FromMilliseconds(10));
    }

    private string Available => AppVersions.Display(_github.Version);

    [Fact]
    public void The_first_check_is_2_minutes_after_start_and_then_once_a_day()
    {
        var start = new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);

        Assert.Equal(start.AddMinutes(2), UpdateManager.NextCheck(start, null, start));
        Assert.Equal(start.AddMinutes(2), UpdateManager.NextCheck(start, start.AddDays(-2), start));
        Assert.Equal(start.AddHours(20), UpdateManager.NextCheck(start, start.AddHours(-4), start));
        // A last check in the future (the clock went back) waits a day from now at most.
        Assert.Equal(start.AddDays(1), UpdateManager.NextCheck(start, start.AddDays(30), start));
        // A check that failed is tried again an hour later, not at once.
        var later = start.AddHours(3);
        Assert.Equal(later.AddHours(1), UpdateManager.NextCheck(start, start.AddDays(-2), later, lastAttempt: later));
    }

    [Fact]
    public async Task A_newer_version_is_offered_in_one_question_and_the_check_time_saved()
    {
        using var manager = Manager();
        int changes = 0;
        manager.StateChanged += () => changes++;

        await manager.CheckAsync(manual: false);
        await manager.CheckAsync(manual: false); // the question is still open: no second one

        Assert.Equal(UpdateStatus.Available, manager.State.Status);
        Assert.Equal(Available, manager.State.Release!.DisplayVersion);
        var (release, manual, cannotInstall) = Assert.Single(_host.Asked);
        Assert.Equal(Available, release.DisplayVersion);
        Assert.False(manual);
        Assert.Null(cannotInstall);
        Assert.Equal(_clock.Now, _store.Current.Updates.LastCheck);
        Assert.True(changes >= 4);
        Assert.Empty(_host.Started); // installing is off by default
        Assert.False(Directory.Exists(Path.Combine(_store.DataFolder, "updates")));
    }

    [Fact]
    public async Task The_same_or_an_older_version_is_up_to_date()
    {
        using var manager = Manager(current: "99.0");

        await manager.CheckAsync(manual: false);

        Assert.Equal(UpdateStatus.UpToDate, manager.State.Status);
        Assert.Empty(_host.Asked);
        Assert.Contains("CopyFixPaste 99.0 is the latest version", UpdateText.Describe(manager.State, manager.LastCheck, "99.0", null));
    }

    [Theory]
    [InlineData("2.0.1", nameof(UpdateStatus.UpToDate))]
    [InlineData("2.0", nameof(UpdateStatus.Available))] // what a 2.0.1 build compared before it passed its full version
    public async Task A_patch_release_is_not_offered_again_once_installed(string current, string expected)
    {
        using var temp = new TempFolder();
        using var github = new FakeGitHub(temp, "v2.0.1");
        using var manager = new UpdateManager(new UpdateService(github.Handler), _store, _host, _exe, current, _clock);

        await manager.CheckAsync(manual: true);

        Assert.Equal(expected, manager.State.Status.ToString());
    }

    [Fact]
    public void The_full_version_keeps_a_patch_part()
    {
        Assert.Equal(AppVersions.Display(typeof(AppInfo).Assembly.GetName().Version!), AppInfo.FullVersion);
        Assert.StartsWith(AppInfo.Version, AppInfo.FullVersion, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_automatic_check_is_silent_and_a_manual_one_says_so()
    {
        _github.ApiStatus = HttpStatusCode.InternalServerError;
        using var manager = Manager();

        await manager.CheckAsync(manual: false);
        Assert.Equal(UpdateStatus.NotChecked, manager.State.Status);
        Assert.Null(_store.Current.Updates.LastCheck);

        await manager.CheckAsync(manual: true);
        Assert.Equal(UpdateStatus.Failed, manager.State.Status);
        Assert.Contains("failed", manager.State.Message);
    }

    [Fact]
    public async Task A_skipped_version_is_not_offered_automatically_but_a_manual_check_shows_it()
    {
        using var manager = Manager();
        await manager.CheckAsync(manual: true);
        Assert.True(Assert.Single(_host.Asked).Manual);

        manager.Skip(); // in Settings, while the question is open: it closes
        await manager.Question;
        Assert.Equal(1, _host.Withdrawn);
        Assert.Equal(Available, _store.Current.Updates.SkippedVersion);
        Assert.Equal(UpdateStatus.UpToDate, manager.State.Status);

        await manager.CheckAsync(manual: false);
        Assert.Equal(UpdateStatus.UpToDate, manager.State.Status);
        Assert.Single(_host.Asked);

        await manager.CheckAsync(manual: true);
        Assert.Equal(UpdateStatus.Available, manager.State.Status);
        Assert.Equal(2, _host.Asked.Count);
    }

    [Fact]
    public async Task Answering_install_downloads_swaps_and_restarts()
    {
        _host.AnswerAtOnce = UpdateChoice.Install;
        using var manager = Manager();

        await manager.CheckAsync(manual: false);
        await manager.Question.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(UpdateStatus.Installing, manager.State.Status);
        Assert.Single(_host.Started);
        Assert.Equal(1, _host.Exits);
    }

    [Fact]
    public async Task Answering_skip_stores_the_version_and_the_next_check_does_not_ask()
    {
        _host.AnswerAtOnce = UpdateChoice.Skip;
        using var manager = Manager();

        await manager.CheckAsync(manual: false);
        await manager.Question;

        Assert.Equal(Available, _store.Current.Updates.SkippedVersion);
        Assert.Equal(UpdateStatus.UpToDate, manager.State.Status);
        Assert.Equal(0, _host.Withdrawn);

        _clock.Now += TimeSpan.FromDays(1);
        await manager.CheckAsync(manual: false);
        Assert.Single(_host.Asked);
        Assert.Empty(_host.Started);
    }

    [Fact]
    public async Task Answering_later_changes_nothing_and_the_next_check_asks_again()
    {
        _host.AnswerAtOnce = UpdateChoice.Later;
        using var manager = Manager();

        await manager.CheckAsync(manual: false);
        await manager.Question;

        Assert.Equal(UpdateStatus.Available, manager.State.Status);
        Assert.Equal("", _store.Current.Updates.SkippedVersion);
        Assert.Empty(_host.Started);

        _clock.Now += TimeSpan.FromDays(1);
        await manager.CheckAsync(manual: false);
        await manager.Question;
        Assert.Equal(2, _host.Asked.Count);
    }

    [Fact]
    public async Task Installing_from_Settings_withdraws_the_open_question()
    {
        using var manager = Manager();
        await manager.CheckAsync(manual: false);

        _host.IsBusy = true; // the install waits after its download
        var install = manager.InstallAsync();
        await manager.Question.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, _host.Withdrawn);
        Assert.Equal("", _store.Current.Updates.SkippedVersion);

        _host.IsBusy = false;
        await install.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Single(_host.Started);
    }

    [Fact]
    public async Task Installing_from_the_question_while_Settings_is_open_waits_for_it_to_close()
    {
        _host.AnswerAtOnce = UpdateChoice.Install;
        _host.SettingsOpen = true;
        using var manager = Manager();

        await manager.CheckAsync(manual: true);
        await manager.Question.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(manager.State is { Status: UpdateStatus.Waiting, WaitsForSettings: true }); // unsaved changes there aren't lost
        Assert.Empty(_host.Started);

        _host.SettingsOpen = false;
        manager.OnSettingsClosed();
        Assert.Single(_host.Started);
    }

    [Fact]
    public async Task A_newer_version_replaces_an_open_question_for_an_older_one()
    {
        using var manager = Manager();
        await manager.CheckAsync(manual: false);
        var first = manager.Question;

        _github.Tag = "v99.0";
        _clock.Now += TimeSpan.FromDays(1);
        await manager.CheckAsync(manual: false);
        await first.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, _host.Withdrawn);
        Assert.Equal(["99.0"], _host.Asked.Select(a => a.Release.DisplayVersion).Skip(1));

        _host.Answer(UpdateChoice.Skip); // the new question still counts
        await manager.Question.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("99.0", _store.Current.Updates.SkippedVersion);
    }

    [Fact]
    public async Task A_manual_check_asks_again_in_front_of_Settings_and_an_automatic_one_does_not()
    {
        using var manager = Manager();
        await manager.CheckAsync(manual: false);
        await manager.CheckAsync(manual: false);
        Assert.Single(_host.Asked);

        await manager.CheckAsync(manual: true);

        Assert.Equal([false, true], _host.Asked.Select(a => a.Manual));
        Assert.Equal(1, _host.Withdrawn);
    }

    [Fact]
    public async Task An_answer_given_while_a_check_hangs_counts_once_the_check_is_done()
    {
        using var manager = Manager();
        await manager.CheckAsync(manual: false);

        // The next daily check hangs (a stalled connection) and then fails, which restores the offer silently.
        using var gate = new ManualResetEventSlim();
        _github.ApiGate = gate;
        _github.ApiStatus = HttpStatusCode.InternalServerError;
        _clock.Now += TimeSpan.FromDays(1);
        var checking = WaitFor(manager, UpdateStatus.Checking);
        var check = Task.Run(() => manager.CheckAsync(manual: false));
        await checking.WaitAsync(TimeSpan.FromSeconds(10));

        _host.Answer(UpdateChoice.Skip);
        await Task.Delay(50);
        Assert.Equal("", _store.Current.Updates.SkippedVersion); // waits for the check

        gate.Set();
        await check.WaitAsync(TimeSpan.FromSeconds(10));
        await manager.Question.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(Available, _store.Current.Updates.SkippedVersion); // not lost
        Assert.Single(_host.Asked);
    }

    [Fact]
    public async Task Dispose_withdraws_an_open_question()
    {
        var manager = Manager();
        await manager.CheckAsync(manual: false);

        manager.Dispose();
        await manager.Question.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, _host.Withdrawn);
        Assert.Empty(_host.Started);
    }

    [Fact]
    public async Task Installing_automatically_asks_nothing()
    {
        using var manager = Manager(setup: c => c.Updates.InstallAutomatically = true);

        await manager.CheckAsync(manual: false);

        Assert.Empty(_host.Asked);
        Assert.Single(_host.Started);
    }

    [Fact]
    public async Task A_copy_that_cannot_update_itself_asks_with_the_reason_and_install_downloads_nothing()
    {
        _host.AnswerAtOnce = UpdateChoice.Install; // the question opens the release page instead
        using var manager = Manager(cannotInstall: "A development build doesn't update itself.",
            setup: c => c.Updates.InstallAutomatically = true);

        await manager.CheckAsync(manual: false);
        int requests = _github.Handler.Requests.Count;
        await manager.Question;

        Assert.Equal("A development build doesn't update itself.", Assert.Single(_host.Asked).CannotInstall);
        Assert.Equal(UpdateStatus.Available, manager.State.Status);
        Assert.Equal(requests, _github.Handler.Requests.Count);
        Assert.Empty(_host.Started);
    }

    [Fact]
    public async Task Install_downloads_swaps_starts_the_new_exe_and_exits()
    {
        using var manager = Manager();
        await manager.CheckAsync(manual: true);

        await manager.InstallAsync();

        Assert.Equal(UpdateStatus.Installing, manager.State.Status);
        var (exe, arguments) = Assert.Single(_host.Started);
        Assert.Equal(_exe, exe);
        Assert.Equal(["--after-update", "1.0", "--wait-pid", Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture)], arguments);
        Assert.Equal(1, _host.Exits);
        Assert.Equal("old exe", File.ReadAllText(_exe + ".old"));
        Assert.NotEqual("old exe", File.ReadAllText(_exe));
    }

    [Fact]
    public async Task When_the_new_exe_does_not_start_the_old_one_is_put_back()
    {
        _host.FailToStart = true;
        using var manager = Manager();
        await manager.CheckAsync(manual: true);

        await manager.InstallAsync();

        Assert.Equal(UpdateStatus.Failed, manager.State.Status);
        Assert.Contains("current one was kept", manager.State.Message);
        Assert.Equal("old exe", File.ReadAllText(_exe));
        Assert.False(File.Exists(_exe + ".old"));
        Assert.Equal(0, _host.Exits);
    }

    [Fact]
    public async Task A_package_that_fails_its_check_installs_nothing_and_points_to_the_release_page()
    {
        _github.Checksum = new string('0', 64);
        using var manager = Manager();
        await manager.CheckAsync(manual: true);

        await manager.InstallAsync();

        Assert.Equal(UpdateStatus.Failed, manager.State.Status);
        Assert.Contains("release page", manager.State.Message);
        Assert.Empty(_host.Started);
        Assert.Equal("old exe", File.ReadAllText(_exe));
    }

    [Fact]
    public async Task A_copy_that_cannot_update_itself_says_why_and_downloads_nothing()
    {
        using var manager = Manager(cannotInstall: "A development build doesn't update itself.");
        await manager.CheckAsync(manual: true);
        int requests = _github.Handler.Requests.Count;

        await manager.InstallAsync();

        Assert.Equal(UpdateStatus.Failed, manager.State.Status);
        Assert.StartsWith("A development build", manager.State.Message);
        Assert.Equal(requests, _github.Handler.Requests.Count);
    }

    [Fact]
    public async Task An_automatic_install_waits_for_Settings_to_close()
    {
        _host.SettingsOpen = true;
        using var manager = Manager(setup: c => c.Updates.InstallAutomatically = true);

        await manager.CheckAsync(manual: false);

        Assert.Equal(UpdateStatus.Waiting, manager.State.Status);
        Assert.Empty(_host.Started);

        _host.SettingsOpen = false;
        manager.OnSettingsClosed();

        Assert.Single(_host.Started);
        Assert.Equal(1, _host.Exits);
    }

    [Fact]
    public async Task An_install_waits_while_a_rewrite_runs()
    {
        _host.IsBusy = true;
        using var manager = Manager();
        await manager.CheckAsync(manual: true);

        var waiting = WaitFor(manager, UpdateStatus.Waiting);
        var install = manager.InstallAsync();
        await waiting.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(50); // a few polls while busy
        Assert.Equal(UpdateStatus.Waiting, manager.State.Status);
        Assert.Empty(_host.Started);

        _host.IsBusy = false;
        await install.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Single(_host.Started);
    }

    [Fact]
    public async Task A_check_after_a_provisional_load_leaves_the_file_alone()
    {
        _store.Save(_store.Current.Clone()); // so a backup exists
        File.WriteAllText(_store.FilePath, "{ damaged");
        var bytes = File.ReadAllBytes(_store.FilePath);
        var backup = File.ReadAllBytes(ConfigStore.BackupPath(_store.FilePath));
        var store = new ConfigStore(_store.FilePath, _clock);
        store.Load();
        using var manager = new UpdateManager(new UpdateService(_github.Handler), store, _host, _exe, "1.0", _clock);

        await manager.CheckAsync(manual: true);
        manager.Skip();

        Assert.True(store.IsProvisional);
        Assert.Equal(bytes, File.ReadAllBytes(store.FilePath));
        Assert.Equal(backup, File.ReadAllBytes(ConfigStore.BackupPath(store.FilePath)));
        Assert.Equal(_clock.Now, store.Current.Updates.LastCheck); // in memory
    }

    /// <summary>Completes when the manager enters <paramref name="status"/>; subscribe before starting the work.</summary>
    private static Task WaitFor(UpdateManager manager, UpdateStatus status)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.StateChanged += () =>
        {
            if (manager.State.Status == status) reached.TrySetResult();
        };
        return reached.Task;
    }

    [Fact]
    public async Task A_due_check_while_an_update_waits_does_not_spin()
    {
        _host.SettingsOpen = true;
        using var manager = Manager(setup: c => c.Updates.InstallAutomatically = true);
        await manager.CheckAsync(manual: false);
        Assert.Equal(UpdateStatus.Waiting, manager.State.Status);

        // The next check is due, and the timer's check finds the update still waiting: that attempt counts, so the
        // timer waits an hour rather than firing again at once.
        _clock.Now += TimeSpan.FromHours(25);
        await manager.CheckAsync(manual: false);

        Assert.Equal(UpdateStatus.Waiting, manager.State.Status);
        Assert.Equal(UpdateManager.RetryInterval, manager.DelayUntilNextCheck());
    }

    [Fact]
    public void The_timer_never_fires_sooner_than_30_seconds()
    {
        using var manager = Manager();

        _clock.Now += TimeSpan.FromMinutes(3); // the first check is overdue

        Assert.Equal(TimeSpan.FromSeconds(30), manager.DelayUntilNextCheck());
    }

    [Fact]
    public async Task An_automatic_install_waiting_for_Settings_says_so_and_Install_now_starts_it()
    {
        _host.SettingsOpen = true;
        using var manager = Manager(setup: c => c.Updates.InstallAutomatically = true);
        await manager.CheckAsync(manual: false);

        Assert.True(manager.State.WaitsForSettings);
        Assert.EndsWith("It installs when you close Settings.", UpdateText.Describe(manager.State, null, "1.0", null));

        await manager.InstallWaitingNow();

        Assert.Single(_host.Started);
        Assert.Equal(1, _host.Exits);
    }

    [Fact]
    public void The_status_line_describes_each_state()
    {
        var release = ReleaseParser.Parse(_github.ReleaseJson())!;
        var at = new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);

        Assert.Equal("Not checked yet.", UpdateText.Describe(new UpdateState(UpdateStatus.NotChecked), null, "2.0", null));
        Assert.StartsWith("Last checked ", UpdateText.Describe(new UpdateState(UpdateStatus.NotChecked), at, "2.0", null));
        Assert.Equal($"Version {Available} is available.", UpdateText.Describe(new UpdateState(UpdateStatus.Available, release), at, "2.0", null));
        Assert.Equal($"Version {Available} is available. No.", UpdateText.Describe(new UpdateState(UpdateStatus.Available, release), at, "2.0", "No."));
        Assert.Equal("Broken.", UpdateText.Describe(new UpdateState(UpdateStatus.Failed, release, "Broken."), at, "2.0", null));
        Assert.Equal($"Version {Available} is downloaded and checked. It installs when no rewrite runs.",
            UpdateText.Describe(new UpdateState(UpdateStatus.Waiting, release), at, "2.0", null));
        Assert.Equal($"Version {Available} is downloaded and checked. It installs when you close Settings.",
            UpdateText.Describe(new UpdateState(UpdateStatus.Waiting, release, WaitsForSettings: true), at, "2.0", null));
    }
}
