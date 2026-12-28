using System.Globalization;
using System.Runtime.InteropServices;
using CopyFixPaste.Configuration;
using CopyFixPaste.Core;
using CopyFixPaste.Services;
using CopyFixPaste.Services.Installation;

namespace CopyFixPaste;

internal partial class App
{
    // ---------------- Install, uninstall, delete ----------------

    public InstallationInfo Info => new(_installation.IsInstalled(_exePath), InstallationService.IsDevBuild(ExeFolder()), ExeFolder(),
        _installation.Paths.InstallFolder);

    /// <summary>From Settings: installs and restarts from the installed copy.</summary>
    public void Install()
    {
        if (Info is { IsInstalled: false, IsDevBuild: false }) InstallAndRestart(openSettings: false);
    }

    /// <summary>
    /// Copies this copy to the install folder, registers it, offers to delete this copy, starts the installed one and
    /// exits. Returns false when installing failed or can't be done now; this copy then keeps running.
    /// </summary>
    private bool InstallAndRestart(bool openSettings)
    {
        var oldFolder = ExeFolder();
        var dataFolder = _store!.DataFolder;
        if (_store.RestoredFromBackup)
        {
            // An install copies the settings file, not its backup, and the old copy may be deleted afterwards.
            AppDialogs.Show("Save your settings first",
                "The settings file could not be read, so CopyFixPaste uses the previous saved version of your settings. " +
                "Open Settings, check them and choose Save. Then install CopyFixPaste.");
            return false;
        }
        _statistics?.Flush(); // the statistics file is copied with the settings

        InstallResult installed;
        try
        {
            installed = _installation.Install(_exePath, dataFolder);
            Diagnostics.Log("install", "installed for this user");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException or System.Security.SecurityException)
        {
            Diagnostics.Error("install", ex);
            AppDialogs.Show("CopyFixPaste could not be installed", $"Installing failed ({ex.GetType().Name}). CopyFixPaste keeps running from {oldFolder}.");
            return false;
        }

        // Asked before the installed copy starts: it waits only 15 seconds for this one to exit.
        if (AppDialogs.AskDeleteOldCopy(SettingsWindow.ShortPath(_installation.Paths.InstallFolder), oldFolder))
        {
            // The settings go only when they were copied; the API keys stay, the installed copy uses them.
            try
            {
                StartCleanup(_installation.PlanRemoval(_exePath, dataFolder, deleteSettings: installed.SettingsCopied));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                Diagnostics.Error("install", ex); // the old copy stays; the installed one starts anyway
            }
        }

        try
        {
            List<string> arguments = [CommandLine.WaitPidArgument, Environment.ProcessId.ToString(CultureInfo.InvariantCulture)];
            if (openSettings) arguments.Add(CommandLine.SettingsArgument);
            StartProcess(installed.Exe, arguments);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Diagnostics.Error("install", ex);
            AppDialogs.Show("CopyFixPaste is installed", "The installed copy could not be started. Start CopyFixPaste from the Start menu.");
        }
        Quit();
        return true;
    }

    /// <summary>
    /// Uninstalls the installed copy or deletes this one, after asking, and exits. Only CopyFixPaste's own files are
    /// deleted, by name, by a script that runs once this process has gone; see <see cref="InstallationService.PlanRemoval"/>.
    /// </summary>
    public void Uninstall()
    {
        var info = Info;
        if (info.IsDevBuild)
        {
            AppDialogs.Show("Not available in a development build", "A build of the source tree is never uninstalled or deleted by CopyFixPaste.");
            return;
        }
        if (_store is null || !AppDialogs.ConfirmRemoval(info.IsInstalled, info.ExeFolder)) return;
        if (AppDialogs.AskDeleteSettings(_store.DataFolder) is not { } deleteSettings) return;

        try
        {
            // The script first: if it can't be written or started, the registration and the keys are still there.
            StartCleanup(_installation.PlanRemoval(_exePath, _store.DataFolder, deleteSettings));
            _installation.RemoveRegistration(_exePath);
            if (deleteSettings)
            {
                foreach (var id in new[] { CredentialIds.Anthropic, CredentialIds.Gemini }) _credentials.Delete(id);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                       or System.Security.SecurityException or System.ComponentModel.Win32Exception)
        {
            Diagnostics.Error("uninstall", ex);
            AppDialogs.Show("CopyFixPaste could not be removed", $"Removing failed ({ex.GetType().Name}). Nothing more was changed.");
            return;
        }
        Diagnostics.Log("uninstall", deleteSettings ? "removing with settings" : "removing, settings kept");
        Quit();
    }

    private void StartCleanup(RemovalPlan plan) =>
        CleanupScript.Start(CleanupScript.Build(Environment.ProcessId, Path.GetFileName(_exePath), plan));
}
