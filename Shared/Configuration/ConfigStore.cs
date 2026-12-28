using System.Text;
using System.Text.Json;
using CopyFixPaste.Services;

namespace CopyFixPaste.Configuration;

/// <summary>What loading the config found, for the start-up messages.</summary>
/// <param name="Migrated">The file was in an older format and was brought up to date.</param>
/// <param name="Notices">What the migration changed. The Settings window highlights these fields.</param>
/// <param name="Problem">A file that couldn't be read or written, shown to the user once.</param>
/// <param name="NewerVersionWarning">Set when a newer CopyFixPaste wrote the file.</param>
internal sealed record LoadReport(
    bool Migrated = false,
    IReadOnlyList<ChangeNotice>? Notices = null,
    string? Problem = null,
    string? NewerVersionWarning = null);

/// <summary>A config read from a file the user chose: migrated, repaired and checked, but not yet in use.</summary>
/// <param name="Problems">What <see cref="AppConfig.Validate"/> reports; the user fixes it in Settings before saving.</param>
/// <param name="LegacyApiKey">A plaintext key the file held (a 1.1 settings.json). It is not in <paramref name="Config"/>.</param>
/// <param name="FromNewerVersion">A newer CopyFixPaste wrote the file; settings this version doesn't know are kept.</param>
internal sealed record ImportResult(AppConfig Config, IReadOnlyList<ChangeNotice> Notices, IReadOnlyList<string> Problems,
    string? LegacyApiKey = null, bool FromNewerVersion = false);

/// <summary>An export to one of the files CopyFixPaste keeps its own settings in. The message is for the user.</summary>
internal sealed class ExportRefusedException(string message) : IOException(message);

/// <summary>
/// Loads, migrates and saves the config file. Saves are atomic (temp file + replace, keeping a .bak copy), and
/// <see cref="Current"/> is only replaced after the file was written. A damaged file is copied aside and the
/// backup restored; a file from a newer version is kept as a copy before this version first saves over it.
/// </summary>
internal sealed class ConfigStore
{
    /// <summary>A file another program holds open is retried this often, this far apart, before it counts as unreadable.</summary>
    private const int LockRetries = 3;
    private static readonly TimeSpan DefaultLockRetryDelay = TimeSpan.FromMilliseconds(200);

    private readonly TimeProvider _time;
    private readonly string? _programPath;
    private readonly TimeSpan _lockRetryDelay;

    /// <summary>The version of a file a newer CopyFixPaste wrote, until a copy of it is kept.</summary>
    private int? _newerVersion;

    /// <param name="programPath">The exe, named in the live file's header. Null leaves the line out.</param>
    public ConfigStore(string filePath, TimeProvider? time = null, string? programPath = null)
        : this(filePath, time, programPath, DefaultLockRetryDelay)
    {
    }

    /// <param name="lockRetryDelay">The wait between reads of a locked file. Tests pass a short one.</param>
    internal ConfigStore(string filePath, TimeProvider? time, string? programPath, TimeSpan lockRetryDelay)
    {
        FilePath = filePath;
        _time = time ?? TimeProvider.System;
        _programPath = programPath;
        _lockRetryDelay = lockRetryDelay;
    }

    public string FilePath { get; }

    /// <summary>The folder that holds the config, the statistics, the logs and downloaded updates.</summary>
    public string DataFolder => Path.GetDirectoryName(FilePath)!;

    /// <summary>The config in use. It is the saved one, except after a load problem or a failed migration save.</summary>
    public AppConfig Current { get; private set; } = AppConfig.CreateDefault();

    /// <summary>
    /// True while Current is not what FilePath holds: a restored backup, defaults after a failed or missing read, a
    /// new or migrated config that couldn't be written, or a newer version's file. App-made state is then kept in memory only; an explicit
    /// <see cref="Save"/> (Settings, an import, a first start) writes and clears it.
    /// </summary>
    public bool IsProvisional { get; private set; }

    /// <summary>
    /// The settings in use are not in the file (a restored backup, defaults after a failed or missing read, or a failed
    /// first write), and the user was told they are written when saved in Settings. Not for a newer version's file that
    /// could be read, which stays as it is until a change is saved; but for one restored from the backup.
    /// </summary>
    public bool WaitsForSave => IsProvisional && (_newerVersion is null || RestoredFromBackup);

    /// <summary>
    /// The settings in use came from the backup, because the file is missing, damaged or can't be opened. Until they are
    /// saved, only the backup holds them: a copy of the file alone, as an install makes, would lose them.
    /// </summary>
    public bool RestoredFromBackup { get; private set; }

    /// <summary>The config file or its backup is on the disk.</summary>
    public bool FileOrBackupExists => File.Exists(FilePath) || File.Exists(BackupPath(FilePath));

    public static string BackupPath(string file) => file + ".bak";

    /// <summary>
    /// Reads the existing file, or its backup when it is missing, damaged or can't be opened, and migrates it. Anything
    /// but a successful read of the file itself leaves the store <see cref="IsProvisional"/>.
    /// </summary>
    public LoadReport Load()
    {
        var backup = BackupPath(FilePath);
        RestoredFromBackup = false;
        if (!File.Exists(FilePath))
        {
            if (File.Exists(backup) && TryRead(backup, out var fromBackup) == ReadOutcome.Ok)
                return Restore(fromBackup, "The settings file was missing; the previous saved version was restored.");
            return UseDefaults("The settings file was missing, so defaults are in use until you save.");
        }

        var outcome = TryRead(FilePath, out var read);
        if (outcome == ReadOutcome.Ok) return Accept(read, null);

        if (outcome == ReadOutcome.Unreadable)
        {
            // Locked by another program, or not accessible: not damaged, so no copy is made and nothing is written.
            if (File.Exists(backup) && TryRead(backup, out var previous) == ReadOutcome.Ok)
            {
                return Restore(previous,
                    "The settings file could not be opened. The previous saved version is used for now, and nothing is written until you save in Settings.");
            }
            return UseDefaults(
                "The settings file could not be opened, so the defaults are used for now, and nothing is written until you save in Settings.");
        }

        var damagedCopy = PreserveDamaged(FilePath);
        var kept = damagedCopy is null ? "A copy of the damaged file could not be made." : $"The damaged file was kept as {damagedCopy}.";
        if (File.Exists(backup) && TryRead(backup, out var restored) == ReadOutcome.Ok)
        {
            return Restore(restored, $"The settings file could not be read. The previous saved version was restored. {kept}");
        }

        return UseDefaults($"The settings file could not be read and no backup was available, so defaults are in use until you save. {kept}");
    }

    private LoadReport Restore(Read backup, string problem)
    {
        RestoredFromBackup = true;
        return Accept(backup, problem);
    }

    /// <summary>Uses the defaults in memory, provisionally: nothing is written until an explicit save.</summary>
    public void UseDefaultsInMemory()
    {
        Current = AppConfig.CreateDefault();
        IsProvisional = true;
    }

    private LoadReport UseDefaults(string problem)
    {
        UseDefaultsInMemory();
        return new LoadReport(Problem: problem);
    }

    /// <summary>
    /// First start with a CopyFixPaste 1.1 settings.json: migrates it and writes the result to <see cref="FilePath"/>.
    /// The 1.1 file is only read, so 1.1 still runs for a rollback. Its plaintext API key, if any, ends up in
    /// <see cref="AppConfig.LegacyApiKey"/> of <see cref="Current"/>, never in the file.
    /// </summary>
    public LoadReport ImportLegacy(string legacyFile)
    {
        if (TryRead(legacyFile, out var read) != ReadOutcome.Ok)
        {
            var created = CreateNew();
            return created with { Problem = "The settings of CopyFixPaste 1.1 could not be read, so defaults are in use." };
        }
        return Accept(read, null);
    }

    /// <summary>First start without any config: writes the defaults, so the file exists from now on.</summary>
    public LoadReport CreateNew()
    {
        var config = AppConfig.CreateDefault();
        Current = config;
        return TrySave(config) is { } problem ? new LoadReport(Problem: problem) : new LoadReport();
    }

    /// <summary>Writes <paramref name="config"/> and makes it <see cref="Current"/>. Throws when the file can't be written.</summary>
    public void Save(AppConfig config)
    {
        var now = ConfigMigrator.TruncateToSeconds(_time.GetLocalNow());
        config.CreatedAt ??= now;
        if (config.CreatedWithApp.Length == 0) config.CreatedWithApp = AppInfo.Version;
        config.ModifiedAt = now;
        config.ModifiedWithApp = AppInfo.Version;
        config.ConfigVersion = Math.Max(config.ConfigVersion, AppConfig.CurrentVersion);
        config.ChangeNotices.RemoveAll(notice => !ChangeNotices.IsActive(notice, now));

        if (_newerVersion is { } version)
        {
            var copy = Path.Combine(DataFolder, $"CopyFixPaste.settings.v{version}.bak.jsonc");
            // After a recovery, the newer version's settings are in the backup, which the write below replaces.
            var source = RestoredFromBackup ? BackupPath(FilePath) : FilePath;
            if (File.Exists(source) && !File.Exists(copy)) File.Copy(source, copy);
            _newerVersion = null;
        }

        WriteAtomic(FilePath, ConfigFormat.Serialize(config, _programPath));
        Current = config;
        IsProvisional = false;
        RestoredFromBackup = false;
    }

    /// <summary>
    /// For state the app keeps (last check, skipped version, install question): applies the change to a clone of
    /// Current and saves it, or, while provisional, keeps it in memory only. False when nothing was written.
    /// </summary>
    public bool SaveState(Action<AppConfig> change)
    {
        var config = Current.Clone();
        change(config);
        if (IsProvisional)
        {
            Current = config;
            Diagnostics.Log("settings", "state kept in memory (settings not loaded from the file)");
            return false;
        }
        try
        {
            Save(config);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Diagnostics.Log("settings", $"state not saved: {ex.GetType().Name}");
            return false;
        }
    }

    /// <summary>
    /// Writes the saved config with its header, for another machine or a backup: without the program path, this
    /// computer's state (<see cref="AppConfig.ClearMachineState"/>) and any API key. A file that is already there is
    /// replaced only once the new one is complete. Throws <see cref="ExportRefusedException"/> for the settings file in
    /// use and its copies: an export would replace them without the backups <see cref="Save"/> makes.
    /// </summary>
    public void ExportTo(string path)
    {
        path = Path.GetFullPath(path);
        if (IsOwnSettingsFile(path))
            throw new ExportRefusedException("CopyFixPaste keeps its own settings in this file. Choose another name or folder for the export.");

        var export = Current.Clone();
        export.ClearMachineState();
        if (export.Extra is { } extra)
        {
            foreach (var name in extra.Keys.Where(AppConfig.IsLegacyKeyField).ToList()) extra.Remove(name);
        }

        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            WriteNew(temp, ConfigFormat.Serialize(export, programPath: null), FileMode.CreateNew);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary>
    /// The settings file, its backup, or a copy kept of a damaged or newer file. Compared by name: a folder reached
    /// through a link has another name, and is not recognised.
    /// </summary>
    private bool IsOwnSettingsFile(string fullPath)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(Path.GetDirectoryName(fullPath), Path.GetDirectoryName(Path.GetFullPath(FilePath)), comparison)) return false;
        var name = Path.GetFileName(fullPath);
        var live = Path.GetFileName(FilePath);
        return name.Equals(live, comparison) || name.Equals(BackupPath(live), comparison) || name.Equals(live + ".tmp", comparison) ||
               name.StartsWith("CopyFixPaste.settings.damaged-", comparison) ||
               name.StartsWith("CopyFixPaste.settings.v", comparison) && name.EndsWith(".bak.jsonc", comparison);
    }

    /// <summary>
    /// Reads a settings file of any version (a 2.0 .jsonc or a 1.1 settings.json) for the Settings window, which
    /// loads it into its draft; nothing changes until the user saves. API keys are never imported into the config; a
    /// 1.1 file's key is reported in <see cref="ImportResult.LegacyApiKey"/>. Throws
    /// <see cref="JsonException"/> or <see cref="IOException"/> when the file can't be read.
    /// </summary>
    public ImportResult ImportFrom(string path)
    {
        var migration = ConfigMigrator.Migrate(ConfigFormat.ParseObject(File.ReadAllText(path)), _time.GetLocalNow(), AppInfo.Version);
        var config = ConfigFormat.ToConfig(migration.Document);
        return new ImportResult(config, migration.Notices, config.Validate(), migration.LegacyApiKey,
            migration.FromVersion > AppConfig.CurrentVersion);
    }

    private sealed record Read(AppConfig Config, MigrationResult Migration);

    /// <summary>What reading a file gave: the config, a file that couldn't be opened, or one that couldn't be parsed.</summary>
    private enum ReadOutcome
    {
        Ok,
        /// <summary>Locked by another program, or access denied: the content may be fine.</summary>
        Unreadable,
        Damaged,
    }

    private ReadOutcome TryRead(string path, out Read read)
    {
        read = null!;
        if (ReadText(path) is not { } text) return ReadOutcome.Unreadable;
        try
        {
            var migration = ConfigMigrator.Migrate(ConfigFormat.ParseObject(text), _time.GetLocalNow(), AppInfo.Version);
            var config = ConfigFormat.ToConfig(migration.Document);
            config.LegacyApiKey = migration.LegacyApiKey;
            read = new Read(config, migration);
            return ReadOutcome.Ok;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or FormatException)
        {
            Diagnostics.Log("settings", $"read failed: {ex.GetType().Name}");
            return ReadOutcome.Damaged;
        }
    }

    /// <summary>The file's text, or null when it can't be opened. A sharing or lock violation is retried a few times.</summary>
    private string? ReadText(string path)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return File.ReadAllText(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                bool locked = ex is UnauthorizedAccessException || IsSharingViolation(ex);
                if (!locked || attempt == LockRetries)
                {
                    Diagnostics.Log("settings", $"read failed: {ex.GetType().Name}");
                    return null;
                }
                Thread.Sleep(_lockRetryDelay);
            }
        }
    }

    private static bool IsSharingViolation(Exception ex) =>
        ex.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021);

    /// <summary>
    /// The newer app that wrote a file of format <paramref name="formatVersion"/>: the one that last raised the file
    /// to that format, else the one that last saved it if that is newer than this one. Null when neither says, for
    /// example when this version saved over a newer file.
    /// </summary>
    internal static string? NewerApp(AppConfig config, int formatVersion)
    {
        var raised = config.UpgradeHistory.Where(u => u.To == formatVersion && !string.IsNullOrWhiteSpace(u.App)).MaxBy(u => u.At);
        if (raised is not null) return raised.App;
        return Services.Updates.AppVersions.Parse(config.ModifiedWithApp) is { } saved && Services.Updates.AppVersions.IsNewer(saved, AppInfo.FullVersion)
            ? config.ModifiedWithApp
            : null;
    }

    /// <summary>
    /// Makes a read config current. A migrated one is written at once, so the next start reads the new format, unless
    /// it came from the backup (<paramref name="problem"/> is set): it then stays in memory, provisional.
    /// </summary>
    private LoadReport Accept(Read read, string? problem)
    {
        var (config, migration) = read;
        Current = config;
        IsProvisional = problem is not null;

        if (migration.FromVersion > AppConfig.CurrentVersion)
        {
            _newerVersion = migration.FromVersion;
            IsProvisional = true;
            var app = NewerApp(config, migration.FromVersion) is { } name ? $" {name}" : "";
            return new LoadReport(Problem: problem, NewerVersionWarning:
                $"These settings were made by a newer CopyFixPaste{app}. Settings this version doesn't know are kept.");
        }

        if (!migration.Migrated) return new LoadReport(Problem: problem);
        if (problem is not null) return new LoadReport(true, migration.Notices, problem);

        Diagnostics.Log("settings", $"migrated from version {migration.FromVersion} with {migration.Notices.Count} notice(s)");
        var saveProblem = TrySave(config);
        return new LoadReport(true, migration.Notices, problem ?? saveProblem);
    }

    /// <summary>
    /// The first write of a new or migrated config: null, or why it failed. The config then stays in use, provisionally.
    /// </summary>
    private string? TrySave(AppConfig config)
    {
        try
        {
            Save(config);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Diagnostics.Error("settings-save", ex);
            IsProvisional = true; // so nothing the app keeps writes them later, and Settings offers Save
            return $"The settings could not be saved to {FilePath} ({ex.GetType().Name}). They apply until CopyFixPaste exits, " +
                   "or save them in Settings.";
        }
    }

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private static void WriteAtomic(string file, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temp = file + ".tmp";
        WriteNew(temp, text, FileMode.Create);
        if (File.Exists(file)) File.Replace(temp, file, BackupPath(file), ignoreMetadataErrors: true);
        else File.Move(temp, file);
    }

    /// <summary>Writes a temporary file and waits until it is on the disk, so what replaces a file is complete.</summary>
    private static void WriteNew(string file, string text, FileMode mode)
    {
        using var stream = new FileStream(file, mode, FileAccess.Write, FileShare.None);
        using var writer = new StreamWriter(stream, Utf8);
        writer.Write(text);
        writer.Flush();
        stream.Flush(flushToDisk: true);
    }

    /// <summary>
    /// Copies the unreadable file aside. The copy is named after the file's last write time, so loading the same
    /// damaged file again (it stays in place until the user saves) makes no second copy.
    /// </summary>
    private static string? PreserveDamaged(string file)
    {
        try
        {
            var name = $"CopyFixPaste.settings.damaged-{File.GetLastWriteTime(file):yyyyMMdd-HHmmss}.jsonc";
            var target = Path.Combine(Path.GetDirectoryName(file)!, name);
            if (!File.Exists(target)) File.Copy(file, target);
            return target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Diagnostics.Log("settings", $"could not preserve damaged file: {ex.GetType().Name}");
            return null;
        }
    }
}
