namespace CopyFixPaste.Configuration;

internal enum ConfigOrigin
{
    /// <summary>Found next to the exe: the portable layout, which is also used when installed.</summary>
    NextToExe,
    /// <summary>Found in %LOCALAPPDATA%\CopyFixPaste, used when the exe folder is not writable.</summary>
    Fallback,
    /// <summary>No config anywhere: <see cref="ConfigLocation.FilePath"/> is where the new one goes.</summary>
    FirstStart,
}

/// <param name="FilePath">The config file, existing or to be created.</param>
/// <param name="LegacyFile">On a first start, the 1.1 settings.json to import, if there is one.</param>
internal sealed record ConfigLocation(string FilePath, ConfigOrigin Origin, string? LegacyFile = null)
{
    /// <summary>The folder that holds the config, and also the statistics, logs, backups and downloaded updates.</summary>
    public string DataFolder => Path.GetDirectoryName(FilePath)!;
}

/// <summary>
/// Finds the config file on start-up: next to the exe first, then in the fallback folder. The paths come in
/// through the constructor, so tests run in temporary folders and never see the real ones.
/// </summary>
internal sealed class ConfigLocator(string exeFolder, string localAppData)
{
    public string ExeFolderFile => Path.Combine(exeFolder, ConfigFormat.FileName);

    public string FallbackFolder => Path.Combine(localAppData, "CopyFixPaste");

    public string FallbackFile => Path.Combine(FallbackFolder, ConfigFormat.FileName);

    /// <summary>The settings file of CopyFixPaste 1.1. It is imported once and never changed, so 1.1 still runs.</summary>
    public string LegacyFile => Path.Combine(FallbackFolder, "settings.json");

    public ConfigLocation Locate()
    {
        if (HasConfig(ExeFolderFile)) return new(ExeFolderFile, ConfigOrigin.NextToExe);
        if (HasConfig(FallbackFile)) return new(FallbackFile, ConfigOrigin.Fallback);

        var target = IsWritable(exeFolder) ? ExeFolderFile : FallbackFile;
        return new(target, ConfigOrigin.FirstStart, File.Exists(LegacyFile) ? LegacyFile : null);
    }

    /// <summary>A config whose file is gone but whose backup is left counts as found: loading restores it.</summary>
    private static bool HasConfig(string file) => File.Exists(file) || File.Exists(ConfigStore.BackupPath(file));

    /// <summary>Creates and deletes a temporary file. Program Files, for example, is not writable without admin rights.</summary>
    public static bool IsWritable(string folder)
    {
        try
        {
            var probe = Path.Combine(folder, $".CopyFixPaste-{Guid.NewGuid():N}.tmp");
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
        {
            return false;
        }
    }
}
