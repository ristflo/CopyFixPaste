using System.Windows;
using System.Windows.Controls.Primitives;
using CopyFixPaste.Configuration;
using CopyFixPaste.Services.Installation;
using CopyFixPaste.Services.Updates;

namespace CopyFixPaste.Tests;

internal sealed class FakeInstallationActions(InstallationInfo info) : IInstallationActions
{
    public InstallationInfo Info { get; } = info;
    public int Installs { get; private set; }
    public int Uninstalls { get; private set; }

    public void Install() => Installs++;

    public void Uninstall() => Uninstalls++;
}

/// <summary>The Updates and Installation blocks of the App tab.</summary>
public sealed class SettingsAppTabTests : IDisposable
{
    private readonly TempFolder _temp = new("apptab-");
    private readonly FakeGitHub _github;
    private readonly FakeUpdateHost _host = new();

    public SettingsAppTabTests() => _github = new FakeGitHub(_temp);

    public void Dispose()
    {
        _github.Dispose();
        _temp.Dispose();
    }

    /// <summary>An update manager that has found a newer version. The check runs before the window exists.</summary>
    private Func<ConfigStore, UpdateManager> Checked(string? cannotInstall = null) => store =>
    {
        var manager = new UpdateManager(new UpdateService(_github.Handler), store, _host, _temp.File(@"app\CopyFixPaste.exe", "exe"), "1.0",
            cannotInstall: cannotInstall);
        Task.Run(() => manager.CheckAsync(manual: true)).GetAwaiter().GetResult();
        return manager;
    };

    private static void Click(ButtonBase button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    [Fact]
    public void Without_an_updater_or_installer_the_tab_shows_neither() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness();
        var w = h.Window;

        Assert.Equal(Visibility.Collapsed, w.btnCheckNow.Visibility);
        Assert.Equal(Visibility.Collapsed, w.btnInstallUpdate.Visibility);
        Assert.Equal(Visibility.Collapsed, w.pnlInstallation.Visibility);
    });

    [Fact]
    public void An_available_version_is_offered_with_install_release_notes_and_skip() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness(updates: Checked());
        var w = h.Window;
        var version = AppVersions.Display(_github.Version);

        Assert.Equal($"Version {version} is available.", w.txtUpdateStatus.Text);
        Assert.Equal(Visibility.Visible, w.btnInstallUpdate.Visibility);
        Assert.Equal(Visibility.Visible, w.btnReleaseNotes.Visibility);
        Assert.Equal(Visibility.Visible, w.btnSkipVersion.Visibility);
        Assert.True(w.btnInstallUpdate.IsEnabled);
        Assert.True(w.btnCheckNow.IsEnabled);

        Click(w.btnSkipVersion);

        Assert.Equal(version, h.Reload().Updates.SkippedVersion);
        Assert.Equal($"Version {version} is skipped.", w.txtUpdateStatus.Text.Split(" Last checked")[0]);
        Assert.Equal(Visibility.Collapsed, w.btnSkipVersion.Visibility);
        Assert.Equal(Visibility.Visible, w.btnCheckNow.Visibility);
    });

    [Fact]
    public void A_copy_that_cannot_update_itself_offers_the_release_page_only() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness(updates: Checked("A development build doesn't update itself."));
        var w = h.Window;

        Assert.EndsWith("A development build doesn't update itself.", w.txtUpdateStatus.Text);
        Assert.Equal(Visibility.Collapsed, w.btnInstallUpdate.Visibility);
        Assert.Equal(Visibility.Visible, w.btnReleaseNotes.Visibility);
    });

    [Fact]
    public void A_failed_install_with_a_known_release_can_be_tried_again() => UiThread.Run(() =>
    {
        _github.Checksum = new string('0', 64);
        using var h = new SettingsHarness(updates: store =>
        {
            var manager = Checked()(store);
            Task.Run(() => manager.InstallAsync()).GetAwaiter().GetResult();
            return manager;
        });
        var w = h.Window;

        Assert.Equal(UpdateStatus.Failed, h.Updates!.State.Status);
        Assert.Equal(Visibility.Visible, w.btnInstallUpdate.Visibility);
        Assert.True(w.btnInstallUpdate.IsEnabled);
    });

    [Fact]
    public void An_automatic_install_waiting_for_Settings_offers_Install_now() => UiThread.Run(() =>
    {
        _host.SettingsOpen = true;
        using var h = new SettingsHarness(updates: store =>
        {
            var config = store.Current.Clone();
            config.Updates.InstallAutomatically = true;
            store.Save(config);
            var manager = new UpdateManager(new UpdateService(_github.Handler), store, _host, _temp.File(@"app\CopyFixPaste.exe", "exe"), "1.0");
            Task.Run(() => manager.CheckAsync(manual: false)).GetAwaiter().GetResult();
            return manager;
        });
        var w = h.Window;

        Assert.True(h.Updates!.State.WaitsForSettings);
        Assert.EndsWith("It installs when you close Settings.", w.txtUpdateStatus.Text);
        Assert.Equal(Visibility.Visible, w.btnInstallUpdate.Visibility);
        Assert.True(w.btnInstallUpdate.IsEnabled);
    });

    [Fact]
    public void Saving_keeps_a_check_or_skip_made_while_the_window_was_open() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness(config => config.Updates.SkippedVersion = "");
        var w = h.Window;
        var checkedAt = SettingsHarness.Now.AddHours(1);
        var config = h.Store.Current.Clone();
        config.Updates.LastCheck = checkedAt;
        config.Updates.SkippedVersion = "9.9";
        config.Installation.AskedAt = checkedAt;
        h.Store.Save(config);

        w.chkCheckUpdates.IsChecked = false;
        Click(w.btnSave);

        var saved = h.Reload();
        Assert.False(saved.Updates.CheckAutomatically);
        Assert.Equal(checkedAt, saved.Updates.LastCheck);
        Assert.Equal("9.9", saved.Updates.SkippedVersion);
        Assert.Equal(checkedAt, saved.Installation.AskedAt);
    });

    [Fact]
    public void A_portable_copy_offers_install_and_delete() => UiThread.Run(() =>
    {
        var actions = new FakeInstallationActions(new InstallationInfo(false, false, @"D:\Tools\CopyFixPaste", @"C:\Users\me\AppData\Local\Programs\CopyFixPaste"));
        using var h = new SettingsHarness(installation: actions);
        var w = h.Window;

        Assert.Equal(@"Not installed: runs from D:\Tools\CopyFixPaste.", w.txtInstallation.Text);
        Assert.Equal(Visibility.Visible, w.btnInstall.Visibility);
        Assert.Equal(Visibility.Visible, w.btnDeleteCopy.Visibility);
        Assert.Equal(Visibility.Collapsed, w.btnUninstall.Visibility);

        Click(w.btnInstall);
        Click(w.btnDeleteCopy);
        Assert.Equal((1, 1), (actions.Installs, actions.Uninstalls));
    });

    [Fact]
    public void An_installed_copy_offers_uninstall() => UiThread.Run(() =>
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "CopyFixPaste");
        var actions = new FakeInstallationActions(new InstallationInfo(true, false, folder, folder));
        using var h = new SettingsHarness(installation: actions);
        var w = h.Window;

        Assert.Equal(@"Installed for this user in %LOCALAPPDATA%\Programs\CopyFixPaste.", w.txtInstallation.Text);
        Assert.Equal(Visibility.Collapsed, w.btnInstall.Visibility);
        Assert.Equal(Visibility.Collapsed, w.btnDeleteCopy.Visibility);
        Assert.Equal(Visibility.Visible, w.btnUninstall.Visibility);

        Click(w.btnUninstall);
        Assert.Equal(1, actions.Uninstalls);
    });

    [Fact]
    public void A_development_build_hides_install_and_uninstall() => UiThread.Run(() =>
    {
        var actions = new FakeInstallationActions(new InstallationInfo(false, true, @"C:\Dev\CopyFixPaste\bin\Release", @"C:\x"));
        using var h = new SettingsHarness(installation: actions);

        Assert.Equal(Visibility.Collapsed, h.Window.pnlInstallation.Visibility);
        Assert.Contains("development build", h.Window.txtInstallation.Text);
    });

    [Fact]
    public void Show_app_tab_selects_it() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness();

        h.Window.ShowAppTab();

        Assert.Same(h.Window.tabApp, h.Window.tabs.SelectedItem);
    });
}
