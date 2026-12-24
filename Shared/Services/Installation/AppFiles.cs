using CopyFixPaste.Configuration;
using CopyFixPaste.Services.Statistics;

namespace CopyFixPaste.Services.Installation;

/// <summary>
/// The files CopyFixPaste owns, by name. Install, update, uninstall and delete work only with these: CopyFixPaste may
/// sit in a folder the user chose, such as Downloads or the Desktop, and must never touch anything else there.
/// </summary>
internal static class AppFiles
{
    public const string ExeName = "CopyFixPaste.exe";
    public const string Readme = "README.md";
    public const string License = "LICENSE.txt";
    public const string Notices = "THIRD-PARTY-NOTICES.txt";
    public const string LicensesFolder = "licenses";
    public const string LogsFolder = "logs";
    public const string UpdatesFolder = "updates";

    /// <summary>The suffix of the previous exe, renamed during an update.</summary>
    public const string OldSuffix = ".old";

    /// <summary>The license texts tools\make-portable.ps1 puts into the package's licenses folder.</summary>
    public static readonly string[] LicenseFiles = ["Apache-2.0.txt", "dotnet-LICENSE.txt", "dotnet-THIRD-PARTY-NOTICES.txt"];

    /// <summary>Everything in the portable package besides the exe, as paths relative to its folder.</summary>
    public static IEnumerable<string> PackageDocuments() =>
        [Readme, License, Notices, .. LicenseFiles.Select(name => Path.Combine(LicensesFolder, name))];

    public const string LogFile = "CopyFixPaste.diagnostics.log";
    public const string RotatedLogFile = "CopyFixPaste.diagnostics.1.log";

    /// <summary>The prefix of a folder in updates that holds an unpacked package: updates\CopyFixPaste-2.1.</summary>
    public const string StagingPrefix = "CopyFixPaste-";

    public static readonly string[] LogFiles = [LogFile, RotatedLogFile];

    /// <summary>
    /// The generic log names of earlier 2.0 builds. They are CopyFixPaste's only in a folder that is CopyFixPaste's
    /// own (see <c>ownFolder</c>), never in a Downloads or Desktop folder where another program may have written them.
    /// </summary>
    public static readonly string[] OldLogFiles = ["diagnostics.log", "diagnostics.1.log"];

    /// <summary>
    /// The package documents in <paramref name="folder"/> that are CopyFixPaste's own. In a folder CopyFixPaste
    /// installed, all of them; elsewhere only those whose text says so: a README.md or a THIRD-PARTY-NOTICES.txt of
    /// another program next to the exe is left alone, and the license texts count only beside CopyFixPaste's notices.
    /// </summary>
    public static List<string> OwnedDocuments(string folder, bool installFolder)
    {
        var owned = new List<string>();
        bool notesAreOurs = installFolder || StartsWith(Path.Combine(folder, Notices), "CopyFixPaste includes");
        foreach (var document in PackageDocuments())
        {
            var path = Path.Combine(folder, document);
            if (!File.Exists(path)) continue;
            bool ours = installFolder || document switch
            {
                Readme => StartsWith(path, "# CopyFixPaste"),
                _ => notesAreOurs,
            };
            if (ours) owned.Add(path);
        }
        return owned;
    }

    /// <summary>
    /// The files of the data folder: the settings with their backups and copies, the statistics, the logs and the
    /// downloaded updates. Every name carries "CopyFixPaste" or sits in a folder only CopyFixPaste writes to. The
    /// settings, statistics and log files are listed even when they don't exist yet: the app writes them as it exits,
    /// after this list was made. With <paramref name="ownFolder"/> (the install folder, or a folder named CopyFixPaste…),
    /// the generic names earlier 2.0 builds used are listed too.
    /// </summary>
    public static List<string> DataFiles(string dataFolder, bool ownFolder = false)
    {
        var config = Path.Combine(dataFolder, ConfigFormat.FileName);
        var stats = Path.Combine(dataFolder, StatisticsStore.FileName);
        var files = new List<string> { config, ConfigStore.BackupPath(config), stats };
        files.AddRange(LogFiles.Select(log => Path.Combine(dataFolder, LogsFolder, log)));
        if (ownFolder) files.AddRange(OldLogFiles.Select(log => Path.Combine(dataFolder, LogsFolder, log)).Where(File.Exists));
        files.AddRange(new[] { config + ".tmp", stats + ".tmp" }.Where(File.Exists));
        files.AddRange(Matching(dataFolder, "CopyFixPaste.settings.v*.bak.jsonc"));
        files.AddRange(Matching(dataFolder, "CopyFixPaste.settings.damaged-*.jsonc"));
        files.AddRange(Matching(dataFolder, "CopyFixPaste.stats.damaged-*.json"));
        files.AddRange(UpdateFiles(dataFolder, ownFolder));
        return files;
    }

    /// <summary>
    /// What the updater left in the updates folder: the downloaded packages and their checksums, and the package
    /// files it unpacked into a folder per version. Nothing else in there is touched.
    /// </summary>
    public static List<string> UpdateFiles(string dataFolder, bool ownFolder = false)
    {
        var updates = Path.Combine(dataFolder, UpdatesFolder);
        var files = new List<string>();
        if (!Directory.Exists(updates)) return files;

        files.AddRange(Matching(updates, "CopyFixPaste-*-portable.zip"));
        files.AddRange(Matching(updates, "CopyFixPaste-*-portable.zip.sha256"));
        files.AddRange(Matching(updates, "CopyFixPaste-*-portable.zip.partial"));
        foreach (var staged in UpdateStagingFolders(dataFolder, ownFolder))
        {
            foreach (var name in PackageDocuments().Prepend(ExeName))
            {
                var path = Path.Combine(staged, name);
                if (File.Exists(path)) files.Add(path);
            }
        }
        return files;
    }

    /// <summary>The folders, deepest first, that are removed when empty after their files went.</summary>
    public static List<string> UpdateFolders(string dataFolder, bool ownFolder = false)
    {
        var folders = new List<string>();
        foreach (var staged in UpdateStagingFolders(dataFolder, ownFolder))
        {
            folders.Add(Path.Combine(staged, LicensesFolder));
            folders.Add(staged);
        }
        folders.Add(Path.Combine(dataFolder, UpdatesFolder));
        return folders;
    }

    /// <summary>The folder the updater unpacks a version into: updates\CopyFixPaste-2.1.</summary>
    public static string StagingFolder(string dataFolder, string displayVersion) =>
        Path.Combine(dataFolder, UpdatesFolder, StagingPrefix + displayVersion);

    /// <summary>
    /// The folders the updater unpacks into: updates\CopyFixPaste-&lt;version&gt;, and with <paramref name="ownFolder"/>
    /// also updates\&lt;version&gt;, the name earlier 2.0 builds used.
    /// </summary>
    private static IEnumerable<string> UpdateStagingFolders(string dataFolder, bool ownFolder)
    {
        var updates = Path.Combine(dataFolder, UpdatesFolder);
        if (!Directory.Exists(updates)) return [];
        return Directory.EnumerateDirectories(updates)
            .Where(folder => IsStagingName(Path.GetFileName(folder), ownFolder))
            .Order(StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsStagingName(string name, bool ownFolder) =>
        name.StartsWith(StagingPrefix, StringComparison.OrdinalIgnoreCase)
            ? Version.TryParse(name[StagingPrefix.Length..], out _)
            : ownFolder && Version.TryParse(name, out _);

    private static IEnumerable<string> Matching(string folder, string pattern) =>
        Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder, pattern, SearchOption.TopDirectoryOnly).Order(StringComparer.OrdinalIgnoreCase)
            : [];

    private static bool StartsWith(string path, string text)
    {
        try
        {
            if (!File.Exists(path)) return false;
            using var reader = new StreamReader(path);
            var buffer = new char[text.Length + 1];
            int read = reader.ReadBlock(buffer, 0, buffer.Length);
            return new string(buffer, 0, read).TrimStart('﻿').StartsWith(text, StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
