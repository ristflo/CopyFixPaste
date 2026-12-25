using System.Diagnostics;
using CopyFixPaste.Configuration;
using CopyFixPaste.Services;
using CopyFixPaste.Services.Installation;
using CopyFixPaste.Services.Updates;

namespace CopyFixPaste;

internal partial class App
{
    // ---------------- Updates ----------------

    private void StartUpdates()
    {
        var exeFolder = ExeFolder();
        var cannotInstall = InstallationService.IsDevBuild(exeFolder) ? "A development build doesn't update itself."
            : !ConfigLocator.IsWritable(exeFolder) ? "CopyFixPaste can't write to its folder, so it can't update itself."
            : null;
        _updates = new UpdateManager(new UpdateService(), _store!, this, _exePath, AppInfo.FullVersion, cannotInstall: cannotInstall,
            installFolder: _installation.IsInstalled(_exePath));
        _updates.Schedule();
    }

    /// <summary>The first start after an update: the old exe and the download go, and Windows' entry shows the new version.</summary>
    private void FinishUpdate()
    {
        UpdateSwap.CleanUp(_exePath, _store!.DataFolder, _installation.MayRemoveFolder(_store.DataFolder));
        try
        {
            _installation.RefreshRegistration(_exePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Diagnostics.Error("update", ex);
        }
        Diagnostics.Log("update", $"now running {AppInfo.FullVersion}");
    }

    public bool IsBusy => _coordinator?.IsBusy == true;

    public bool SettingsOpen => _settingsWindow is not null;

    /// <summary>
    /// Shows the update question once no rewrite runs, since a window that opens between the copy and the paste could
    /// take the focus from the app the result goes to. After an automatic check it also waits while a full-screen app,
    /// a game or a presentation runs. The waits poll only while one of those lasts.
    /// </summary>
    public async Task<UpdateChoice> AskAsync(ReleaseInfo release, bool manual, string? cannotInstall, CancellationToken ct)
    {
        try
        {
            while (IsBusy || (!manual && FullScreenAppRuns()))
                await Task.Delay(IsBusy ? TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(30), ct);
        }
        catch (OperationCanceledException)
        {
            return UpdateChoice.Later;
        }
        if (_quitting || ct.IsCancellationRequested) return UpdateChoice.Later;

        // A manual check comes from Settings: the question opens in front of it. An automatic one goes to the corner.
        var prompt = new UpdatePromptWindow(release, AppInfo.FullVersion, cannotInstall, manual ? _settingsWindow : null,
            remindsLater: _store!.Current.Updates.CheckAutomatically);
        using var closeWhenCancelled = ct.Register(() => prompt.Dispatcher.BeginInvoke(prompt.Close));
        _updatePrompt = prompt;
        if (_updateItem is not null)
        {
            _updateItem.Text = $"CopyFixPaste {release.DisplayVersion} is available…";
            _updateItem.Visible = true;
        }
        prompt.Closed += (_, _) =>
        {
            if (_updatePrompt != prompt) return;
            _updatePrompt = null;
            if (_updateItem is not null) _updateItem.Visible = false;
        };
        prompt.Show();
        return await prompt.Answer;
    }

    private static bool FullScreenAppRuns() =>
        NativeMethods.SHQueryUserNotificationState(out int state) == 0
        && state is NativeMethods.QUNS_BUSY or NativeMethods.QUNS_RUNNING_D3D_FULL_SCREEN or NativeMethods.QUNS_PRESENTATION_MODE;

    public void StartProcess(string exePath, IReadOnlyList<string> arguments)
    {
        var start = new ProcessStartInfo(exePath)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(exePath)!,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        Process.Start(start)?.Dispose();
    }

    public void ExitApp() => Quit();
}
