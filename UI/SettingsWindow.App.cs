using System.Text.Json;
using System.Windows;
using CopyFixPaste.Configuration;
using CopyFixPaste.Services;
using CopyFixPaste.Services.Installation;
using CopyFixPaste.Services.Updates;
using Microsoft.Win32;

namespace CopyFixPaste;

// The App tab (start-up, hover help, indicator, updates, installation and the settings file) and the Windows
// settings the window shows: Start with Windows and the Windows clipboard features.
internal partial class SettingsWindow
{
    private const string FileFilter = "CopyFixPaste settings (*.jsonc;*.json)|*.jsonc;*.json|All files (*.*)|*.*";

    private readonly bool _startsWithWindows;

    /// <summary>The Windows clipboard features when the window opened; null when they couldn't be read.</summary>
    private readonly ClipboardFeatureState? _clipboardState;

    private bool ReadStartup()
    {
        try { return _ctx.Startup.IsEnabled; }
        catch (Exception ex) { Diagnostics.Error("startup", ex); return false; }
    }

    private ClipboardFeatureState? ReadClipboardFeatures()
    {
        try { return _ctx.ClipboardFeatures.Read(); }
        catch (Exception ex) { Diagnostics.Error("clipboard-features", ex); return null; }
    }

    private void LoadClipboardFeatures()
    {
        var state = _clipboardState;
        chkWindowsHistory.IsChecked = state?.History == true;
        chkWindowsSync.IsChecked = state?.Sync == true;
        chkWindowsHistory.IsEnabled = state is { HistoryBlocked: null };
        chkWindowsSync.IsEnabled = state is { SyncBlocked: null };
        warnWindowsClipboard.Text = state is null ? "The Windows clipboard settings could not be read."
            : state.HistoryBlocked ?? state.SyncBlocked ?? "";
    }

    private void HoverHelp_Changed(object sender, RoutedEventArgs e) => Help.SetIsOn(this, chkHoverHelp.IsChecked == true);

    // ---------------- Settings file ----------------

    private void OpenFolder_Click(object sender, RoutedEventArgs e) => OpenShell("explorer.exe", $"/select,\"{_ctx.Store.FilePath}\"");

    /// <summary>Writes the saved settings, without the API keys, which never leave Credential Manager.</summary>
    private void Export_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Export the saved settings (API keys are not included)",
            FileName = "CopyFixPaste.settings-export.jsonc", // not the name of the file in use, which can't be replaced
            Filter = FileFilter,
            DefaultExt = ".jsonc",
        };
        if (dialog.ShowDialog(this) != true) return;

        try
        {
            _ctx.Store.ExportTo(dialog.FileName);
            ReadForm();
            ShowStatus($"Exported to {dialog.FileName}. API keys are not included." +
                       (HasUnsavedChanges() ? " Changes you haven't saved yet are not included either." : ""), StatusKind.Success);
        }
        catch (ExportRefusedException ex)
        {
            ShowStatus(ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowStatus($"The settings could not be exported ({ex.GetType().Name}).");
        }
    }

    /// <summary>Loads a settings file of any version into the draft. Nothing changes until the user saves.</summary>
    private void Import_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Import settings", Filter = FileFilter };
        if (dialog.ShowDialog(this) == true) ImportFrom(dialog.FileName);
    }

    /// <summary>Loads a settings file into the draft; nothing is saved until the user saves.</summary>
    internal void ImportFrom(string path)
    {
        ImportResult result;
        try
        {
            result = _ctx.Store.ImportFrom(path);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException
                                       or InvalidOperationException or FormatException)
        {
            ShowStatus($"This file could not be read as CopyFixPaste settings ({ex.GetType().Name}). Nothing was changed.");
            return;
        }

        ReplaceDraft(result.Config);
        var message = $"Imported {Path.GetFileName(path)}. Check the settings and save to use them." +
                      (result.LegacyApiKey is { Length: > 0 } ? " API keys are not loaded from files; enter them on the Providers page." : "") +
                      (result.FromNewerVersion ? " This file was made by a newer CopyFixPaste. Settings this version doesn't know are kept." : "");
        if (result.Problems.Count > 0) ShowStatus(message + " Fix first: " + string.Join(" ", result.Problems));
        else ShowStatus(message, StatusKind.Success);
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        var answer = MessageBox.Show(this,
            "Reset all settings to their defaults? Your modes and prompts are replaced by the four built-in modes. " +
            "API keys, statistics and the Windows settings stay as they are. Nothing changes until you save.",
            "CopyFixPaste", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
        if (answer == MessageBoxResult.OK) LoadDefaults();
    }

    /// <summary>Puts the defaults into the draft; nothing is saved until the user saves.</summary>
    internal void LoadDefaults()
    {
        ReplaceDraft(AppConfig.CreateDefault());
        ShowStatus("The defaults are loaded. Save to use them.", StatusKind.Success);
    }

    /// <summary>
    /// Puts an imported or default config into the draft. The file's own history (created, upgrades) stays with this
    /// file, and its active change notices stay highlighted next to the imported ones.
    /// </summary>
    private void ReplaceDraft(AppConfig config)
    {
        EndRecording();
        var saved = _ctx.Store.Current;
        config.CreatedAt = saved.CreatedAt;
        config.CreatedWithApp = saved.CreatedWithApp;
        config.ModifiedAt = saved.ModifiedAt;
        config.ModifiedWithApp = saved.ModifiedWithApp;
        config.UpgradeHistory = [.. saved.UpgradeHistory];
        config.ChangeNotices = [.. ChangeNotices.Active(saved.ChangeNotices, _ctx.Time.GetLocalNow()), .. config.ChangeNotices];
        config.ConfigVersion = Math.Max(config.ConfigVersion, saved.ConfigVersion);
        _draft = config;
        LoadDraft();
    }

    /// <summary>True when the draft differs from the saved config. Call <see cref="ReadForm"/> first.</summary>
    private bool HasUnsavedChanges() => Comparable(_draft) != Comparable(_ctx.Store.Current);

    /// <summary>
    /// The config as JSON without what a save sets by itself (when and by which version, the upgrade history, the
    /// change notices), so the app writing its own state while the window is open is no change.
    /// </summary>
    private static string Comparable(AppConfig config)
    {
        var copy = config.Clone();
        copy.CreatedAt = null;
        copy.CreatedWithApp = "";
        copy.ModifiedAt = null;
        copy.ModifiedWithApp = "";
        copy.UpgradeHistory = [];
        copy.ChangeNotices = [];
        return JsonSerializer.Serialize(copy, ConfigFormat.Options);
    }

    private void RefreshConfigInfo()
    {
        var c = _ctx.Store.Current;
        var parts = new List<string> { $"Settings format {c.ConfigVersion}" };
        if (c.CreatedAt is { } created) parts.Add($"created {created.LocalDateTime:d}{Version(c.CreatedWithApp)}");
        if (c.ModifiedAt is { } modified) parts.Add($"saved {modified.LocalDateTime:d}{Version(c.ModifiedWithApp)}");
        txtConfigInfo.Text = string.Join(" · ", parts);
        // The times are in the file; the version of the app that wrote it is in brackets.
        static string Version(string app) => app.Length > 0 ? $" (v{app})" : "";
    }

    // ---------------- Updates ----------------

    /// <summary>Follows the update state while the window is open; the window adds nothing to the app while closed.</summary>
    private void WatchUpdates()
    {
        if (_ctx.Updates is { } updates)
        {
            updates.StateChanged += RefreshUpdateState;
            Closed += (_, _) => updates.StateChanged -= RefreshUpdateState;
        }
        RefreshUpdateState();
    }

    private void RefreshUpdateState()
    {
        if (_ctx.Updates is not { } updates)
        {
            txtUpdateStatus.Text = "";
            foreach (var button in new[] { btnInstallUpdate, btnReleaseNotes, btnSkipVersion, btnCheckNow }) button.Visibility = Visibility.Collapsed;
            return;
        }

        var state = updates.State;
        txtUpdateStatus.Text = UpdateText.Describe(state, updates.LastCheck, AppInfo.Version, updates.CannotInstall);
        bool offered = state.Release is not null && state.Status is UpdateStatus.Available or UpdateStatus.Failed;
        // An automatic install waiting for this window to close can be started at once, too.
        bool waitsForUs = state is { Status: UpdateStatus.Waiting, WaitsForSettings: true };
        btnInstallUpdate.Visibility = VisibleIf((offered || waitsForUs) && updates.CannotInstall is null);
        btnInstallUpdate.IsEnabled = state.Status is UpdateStatus.Available or UpdateStatus.Failed || waitsForUs;
        btnReleaseNotes.Visibility = VisibleIf(offered);
        btnSkipVersion.Visibility = VisibleIf(offered);
        btnCheckNow.Visibility = Visibility.Visible;
        btnCheckNow.IsEnabled = state.Status is not (UpdateStatus.Checking or UpdateStatus.Downloading or UpdateStatus.Waiting
            or UpdateStatus.Installing);
    }

    private async void CheckNow_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_ctx.Updates is { } updates) await updates.CheckAsync(manual: true);
        }
        catch (Exception ex)
        {
            Diagnostics.Error("update", ex);
        }
    }

    /// <summary>Installs at once (after a running rewrite); the app restarts, so unsaved changes here are lost.</summary>
    private async void InstallUpdate_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_ctx.Updates is not { } updates) return;
            if (updates.State is { Status: UpdateStatus.Waiting, WaitsForSettings: true }) await updates.InstallWaitingNow();
            else await updates.InstallAsync();
        }
        catch (Exception ex)
        {
            Diagnostics.Error("update", ex);
        }
    }

    private void ReleaseNotes_Click(object sender, RoutedEventArgs e)
    {
        if (_ctx.Updates?.State.Release is { } release) OpenShell(release.Page.AbsoluteUri);
    }

    private void SkipVersion_Click(object sender, RoutedEventArgs e) => _ctx.Updates?.Skip();

    // ---------------- Installation ----------------

    private void RefreshInstallation()
    {
        if (_ctx.Installation is not { } installation)
        {
            txtInstallation.Text = "";
            pnlInstallation.Visibility = Visibility.Collapsed;
            return;
        }

        var info = installation.Info;
        if (info.IsDevBuild)
        {
            txtInstallation.Text = "This is a development build: install, uninstall and updates are off.";
            pnlInstallation.Visibility = Visibility.Collapsed;
            return;
        }

        txtInstallation.Text = info.IsInstalled
            ? $"Installed for this user in {ShortPath(info.InstallFolder)}."
            : $"Not installed: runs from {ShortPath(info.ExeFolder)}.";
        btnInstall.Visibility = VisibleIf(!info.IsInstalled);
        btnUninstall.Visibility = VisibleIf(info.IsInstalled);
        btnDeleteCopy.Visibility = VisibleIf(!info.IsInstalled);
    }

    /// <summary>A path under the user's local app data, written as %LOCALAPPDATA%\…, which is shorter and the same for everyone.</summary>
    internal static string ShortPath(string path)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return local.Length > 0 && path.StartsWith(local + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            ? "%LOCALAPPDATA%" + path[local.Length..]
            : path;
    }

    private void Install_Click(object sender, RoutedEventArgs e) => _ctx.Installation?.Install();

    private void Uninstall_Click(object sender, RoutedEventArgs e) => _ctx.Installation?.Uninstall();
}
