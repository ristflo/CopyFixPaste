using CopyFixPaste.Configuration;
using CopyFixPaste.Services.Statistics;
using Microsoft.Win32;

namespace CopyFixPaste.Services.Installation;

/// <summary>Where an installation goes. Tests pass temporary folders.</summary>
/// <param name="InstallFolder">%LOCALAPPDATA%\Programs\CopyFixPaste: per user, no admin rights.</param>
/// <param name="StartMenuFolder">The per-user Programs folder of the Start menu.</param>
internal sealed record InstallPaths(string InstallFolder, string StartMenuFolder)
{
    public static InstallPaths ForCurrentUser() => new(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "CopyFixPaste"),
        Environment.GetFolderPath(Environment.SpecialFolder.Programs));

    public string ShortcutPath => Path.Combine(StartMenuFolder, "CopyFixPaste.lnk");

    public string InstalledExe => Path.Combine(InstallFolder, AppFiles.ExeName);
}

/// <summary>What removing a copy deletes: files by name, then folders only when they are empty.</summary>
/// <param name="Files">Absolute paths of files CopyFixPaste owns.</param>
/// <param name="Folders">Folders to remove without their contents, deepest first; a folder that isn't empty stays.</param>
internal sealed record RemovalPlan(IReadOnlyList<string> Files, IReadOnlyList<string> Folders);

/// <summary>What an install did.</summary>
/// <param name="Exe">The installed exe.</param>
/// <param name="SettingsCopied">The settings file was copied, so the one of the old copy is no longer needed.</param>
internal sealed record InstallResult(string Exe, bool SettingsCopied);

/// <summary>
/// Installs CopyFixPaste for the current user, and removes an installed or a portable copy. It works only with the
/// files <see cref="AppFiles"/> names and never deletes a folder with its contents: the portable copy may sit in
/// Downloads or on the Desktop. The registry root and the folders come in through the constructor, so the tests use
/// a test registry key and temporary folders.
/// </summary>
internal sealed class InstallationService(RegistryKey root, InstallPaths paths, IShortcutFile shortcuts)
{
    public const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\CopyFixPaste";
    public const string Publisher = "ristflo";

    public InstallPaths Paths => paths;

    public static InstallationService ForCurrentUser() => new(Registry.CurrentUser, InstallPaths.ForCurrentUser(), new ShellLinkFile());

    /// <summary>True when <paramref name="exePath"/> runs from the install folder.</summary>
    public bool IsInstalled(string exePath) => SamePath(Path.GetDirectoryName(exePath)!, paths.InstallFolder);

    /// <summary>
    /// True for a build of the source tree: a CopyFixPaste.csproj in the exe's folder or up to five folders above it.
    /// Install, uninstall and updates are off there, so a debug run can't replace or delete the build output.
    /// </summary>
    public static bool IsDevBuild(string exeFolder)
    {
        var folder = new DirectoryInfo(exeFolder);
        for (int level = 0; level <= 5 && folder is not null; level++, folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "CopyFixPaste.csproj"))) return true;
        }
        return false;
    }

    // ---------------- Install ----------------

    /// <summary>
    /// The copies an install makes: the exe and the package documents, and the settings and statistics when they live
    /// next to this exe. A settings file already in the install folder is kept, since it belongs to that installation.
    /// </summary>
    public List<(string Source, string Target)> PlanInstall(string exePath, string dataFolder)
    {
        var from = Path.GetDirectoryName(exePath)!;
        var to = paths.InstallFolder;
        var copies = new List<(string, string)> { (exePath, paths.InstalledExe) };
        foreach (var document in AppFiles.OwnedDocuments(from, installFolder: false))
            copies.Add((document, Path.Combine(to, Path.GetRelativePath(from, document))));

        if (SamePath(dataFolder, from) && !File.Exists(Path.Combine(to, ConfigFormat.FileName)))
        {
            foreach (var name in new[] { ConfigFormat.FileName, StatisticsStore.FileName })
            {
                var source = Path.Combine(from, name);
                if (File.Exists(source)) copies.Add((source, Path.Combine(to, name)));
            }
        }
        return copies;
    }

    /// <summary>
    /// Copies the files, adds the Start-menu shortcut and the entry in Windows' installed apps, and moves Start with
    /// Windows to the installed copy when it is on for this one. The copy that ran this stays where it is.
    /// </summary>
    public InstallResult Install(string exePath, string dataFolder)
    {
        bool settingsCopied = false;
        foreach (var (source, target) in PlanInstall(exePath, dataFolder))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(source, target, overwrite: true);
            settingsCopied |= Path.GetFileName(target) == ConfigFormat.FileName;
        }

        var installed = paths.InstalledExe;
        shortcuts.Create(paths.ShortcutPath, installed, "Rewrites selected text with an AI model from a global shortcut.");
        Register(installed);
        // The entry moves to the installed copy, keeping a "turned off" made in Windows' Startup apps.
        if (new StartupRegistration(root, exePath).PointsHere) new StartupRegistration(root, installed).Retarget();
        return new InstallResult(installed, settingsCopied);
    }

    /// <summary>Writes the entry Windows lists under Settings > Apps > Installed apps.</summary>
    public void Register(string installedExe)
    {
        using var key = root.CreateSubKey(UninstallKey);
        key.SetValue("DisplayName", "CopyFixPaste", RegistryValueKind.String);
        key.SetValue("DisplayVersion", AppInfo.FullVersion, RegistryValueKind.String);
        key.SetValue("Publisher", Publisher, RegistryValueKind.String);
        key.SetValue("InstallLocation", Path.GetDirectoryName(installedExe)!, RegistryValueKind.String);
        key.SetValue("DisplayIcon", installedExe, RegistryValueKind.String);
        key.SetValue("UninstallString", $"\"{installedExe}\" {Core.CommandLine.UninstallArgument}", RegistryValueKind.String);
        key.SetValue("URLInfoAbout", AppInfo.RepositoryUrl, RegistryValueKind.String);
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        key.SetValue("EstimatedSize", EstimatedSizeKb(installedExe), RegistryValueKind.DWord);
    }

    /// <summary>After an update of an installed copy: the version and size in the entry follow the new exe.</summary>
    public void RefreshRegistration(string exePath)
    {
        if (!IsInstalled(exePath) || !RegisteredFor(exePath)) return;
        Register(exePath);
    }

    private static int EstimatedSizeKb(string exe)
    {
        try { return (int)Math.Min(int.MaxValue, new FileInfo(exe).Length / 1024); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }

    // ---------------- Uninstall and delete ----------------

    /// <summary>
    /// The files removing this copy deletes: the running exe, a leftover from an update, the package documents that
    /// are CopyFixPaste's, and with <paramref name="deleteSettings"/> the settings, statistics, logs and downloaded
    /// updates. Folders are removed only when they are empty afterwards, and only folders that are CopyFixPaste's
    /// by name: the exe's own folder is removed when it is the install folder or is called CopyFixPaste…, never
    /// a Downloads or Desktop folder that just happens to be empty.
    /// </summary>
    public RemovalPlan PlanRemoval(string exePath, string dataFolder, bool deleteSettings)
    {
        var exeFolder = Path.GetDirectoryName(exePath)!;
        var files = new List<string> { exePath };
        var old = exePath + AppFiles.OldSuffix;
        if (File.Exists(old)) files.Add(old);
        files.AddRange(AppFiles.OwnedDocuments(exeFolder, IsInstalled(exePath)));

        var folders = new List<string> { Path.Combine(exeFolder, AppFiles.LicensesFolder) };
        if (deleteSettings)
        {
            bool ownFolder = MayRemoveFolder(dataFolder); // the install folder or %LOCALAPPDATA%\CopyFixPaste
            files.AddRange(AppFiles.DataFiles(dataFolder, ownFolder));
            folders.Add(Path.Combine(dataFolder, AppFiles.LogsFolder));
            folders.AddRange(AppFiles.UpdateFolders(dataFolder, ownFolder));
            if (MayRemoveFolder(dataFolder)) folders.Add(dataFolder);
        }
        if (MayRemoveFolder(exeFolder)) folders.Add(exeFolder);

        // The data files are listed whether they exist or not, so a folder with such a name must be left out.
        var distinctFiles = files.Distinct(StringComparer.OrdinalIgnoreCase).Where(file => !Directory.Exists(file)).ToList();
        var distinctFolders = folders.Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(folder => folder.Length) // deeper folders first, so a parent can become empty
            .ToList();
        return new RemovalPlan(distinctFiles, distinctFolders);
    }

    /// <summary>A folder of CopyFixPaste's own: the install folder, or one named CopyFixPaste… (the fallback data folder, an unpacked package).</summary>
    public bool MayRemoveFolder(string folder)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (Path.GetPathRoot(full) is { } drive && SamePath(full, drive)) return false;
        return SamePath(full, paths.InstallFolder) ||
               Path.GetFileName(full).StartsWith("CopyFixPaste", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Removes what points to this copy: the Run entry, the Start-menu shortcut and the installed-apps entry. Each is
    /// removed only when it belongs to <paramref name="exePath"/>, so deleting a portable copy leaves an installed
    /// one working.
    /// </summary>
    public void RemoveRegistration(string exePath)
    {
        var startup = new StartupRegistration(root, exePath);
        if (startup.PointsHere) startup.SetEnabled(false);

        if (shortcuts.ReadTarget(paths.ShortcutPath) is { } target && SamePath(target, exePath)) File.Delete(paths.ShortcutPath);

        if (RegisteredFor(exePath)) root.DeleteSubKeyTree(UninstallKey, throwOnMissingSubKey: false);
    }

    /// <summary>True when the installed-apps entry names the folder of <paramref name="exePath"/>.</summary>
    public bool RegisteredFor(string exePath)
    {
        using var key = root.OpenSubKey(UninstallKey);
        return key?.GetValue("InstallLocation") is string location && SamePath(location, Path.GetDirectoryName(exePath)!);
    }

    public static bool SamePath(string a, string b)
    {
        try
        {
            return string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }
}
