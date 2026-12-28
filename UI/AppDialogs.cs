using Forms = System.Windows.Forms;

namespace CopyFixPaste;

internal enum SettingsSource
{
    Defaults,
    LoadFile,
}

internal enum InstallChoice
{
    Install,
    RunHere,
    /// <summary>The dialog was closed: ask again next time.</summary>
    Undecided,
}

/// <summary>
/// The questions of the first start, install, uninstall and delete, as Windows task dialogs. They come before any
/// window of the app exists, or end with its exit, so they are system dialogs rather than themed windows.
/// </summary>
internal static class AppDialogs
{
    private const string Caption = "CopyFixPaste";

    /// <summary>First start without any settings: start fresh or load a file, such as an export from another computer.</summary>
    public static SettingsSource AskSettingsSource()
    {
        var defaults = new Forms.TaskDialogCommandLinkButton("Start with the default settings",
            "Four modes to start with and a local model server as the provider. You can change everything in Settings.");
        var load = new Forms.TaskDialogCommandLinkButton("Load a settings file…",
            "A file exported from CopyFixPaste on another computer, or the settings.json of CopyFixPaste 1.1.");
        var page = new Forms.TaskDialogPage
        {
            Caption = Caption,
            Heading = "Welcome to CopyFixPaste",
            Text = "No settings were found. How do you want to start?",
            Icon = Forms.TaskDialogIcon.Information,
            Buttons = { defaults, load },
            DefaultButton = defaults,
            AllowCancel = true,
        };
        return Forms.TaskDialog.ShowDialog(page) == load ? SettingsSource.LoadFile : SettingsSource.Defaults;
    }

    public static InstallChoice AskInstall(string exeFolder, string installFolder)
    {
        var install = new Forms.TaskDialogCommandLinkButton("Install CopyFixPaste for this user (recommended)",
            $"Copies it to {installFolder}, adds it to the Start menu and to Windows' installed apps. No admin rights needed.");
        var runHere = new Forms.TaskDialogCommandLinkButton("Run it from this folder",
            $"Keeps it in {exeFolder}, with its settings next to it. You can install it later in Settings > App.");
        var page = new Forms.TaskDialogPage
        {
            Caption = Caption,
            Heading = "Install CopyFixPaste?",
            Text = "CopyFixPaste runs from any folder. Installed, it has a Start-menu entry and can be uninstalled in Windows Settings.",
            Icon = Forms.TaskDialogIcon.Information,
            Buttons = { install, runHere },
            DefaultButton = install,
            AllowCancel = true,
        };
        var result = Forms.TaskDialog.ShowDialog(page);
        if (result == install) return InstallChoice.Install;
        return result == runHere ? InstallChoice.RunHere : InstallChoice.Undecided;
    }

    /// <summary>After an install: the copy that ran it is no longer needed. True deletes it once it has exited.</summary>
    public static bool AskDeleteOldCopy(string installFolder, string oldFolder)
    {
        var delete = new Forms.TaskDialogButton("Delete this copy");
        var keep = new Forms.TaskDialogButton("Keep it");
        var page = new Forms.TaskDialogPage
        {
            Caption = Caption,
            Heading = "CopyFixPaste is installed",
            Text = $"The installed copy in {installFolder} starts next. Later, start it from the Start menu.\n\n" +
                   $"The copy in {oldFolder} is no longer needed. Delete it? Only CopyFixPaste's own files are deleted.",
            Icon = Forms.TaskDialogIcon.ShieldSuccessGreenBar,
            Buttons = { delete, keep },
            DefaultButton = keep,
        };
        return Forms.TaskDialog.ShowDialog(page) == delete;
    }

    /// <summary>Closing Settings with unsaved changes: true discards them, false (the default button) keeps editing.</summary>
    public static bool ConfirmDiscard(IntPtr owner)
    {
        var discard = new Forms.TaskDialogButton("Discard");
        var keep = new Forms.TaskDialogButton("Keep editing");
        var page = new Forms.TaskDialogPage
        {
            Caption = Caption,
            Heading = "Discard your changes?",
            Text = "The changes you made in Settings are not saved yet.",
            Icon = Forms.TaskDialogIcon.Warning,
            Buttons = { discard, keep },
            DefaultButton = keep,
        };
        return Forms.TaskDialog.ShowDialog(owner, page) == discard;
    }

    /// <summary>Step 1 of uninstall or delete: confirm.</summary>
    public static bool ConfirmRemoval(bool installed, string exeFolder)
    {
        var remove = new Forms.TaskDialogButton(installed ? "Uninstall" : "Delete");
        var page = new Forms.TaskDialogPage
        {
            Caption = Caption,
            Heading = installed ? "Uninstall CopyFixPaste?" : "Delete this copy of CopyFixPaste?",
            Text = $"CopyFixPaste exits and its files in {exeFolder} are deleted, with its Start-menu entry, its start-up " +
                   "entry and its entry in Windows' installed apps where they belong to this copy. Other files in the folder stay.",
            Icon = Forms.TaskDialogIcon.Warning,
            Buttons = { remove, Forms.TaskDialogButton.Cancel },
            DefaultButton = Forms.TaskDialogButton.Cancel,
        };
        return Forms.TaskDialog.ShowDialog(page) == remove;
    }

    /// <summary>Step 2 of uninstall or delete: true deletes the settings too, false keeps them, null cancels.</summary>
    public static bool? AskDeleteSettings(string dataFolder)
    {
        var page = new Forms.TaskDialogPage
        {
            Caption = Caption,
            Heading = "Also delete your settings, statistics and logs?",
            Text = $"They are in {dataFolder}.\n\nYes also removes your API keys from Windows Credential Manager. No keeps " +
                   "everything, so CopyFixPaste starts with your settings when you use it again.",
            Icon = Forms.TaskDialogIcon.Warning,
            Buttons = { Forms.TaskDialogButton.Yes, Forms.TaskDialogButton.No, Forms.TaskDialogButton.Cancel },
            DefaultButton = Forms.TaskDialogButton.No,
        };
        var result = Forms.TaskDialog.ShowDialog(page);
        if (result == Forms.TaskDialogButton.Yes) return true;
        return result == Forms.TaskDialogButton.No ? false : null;
    }

    public static void Show(string heading, string text, bool warning = true)
    {
        Forms.TaskDialog.ShowDialog(new Forms.TaskDialogPage
        {
            Caption = Caption,
            Heading = heading,
            Text = text,
            Icon = warning ? Forms.TaskDialogIcon.Warning : Forms.TaskDialogIcon.Information,
            Buttons = { Forms.TaskDialogButton.OK },
        });
    }
}
