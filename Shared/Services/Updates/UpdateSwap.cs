using System.Security.Cryptography;
using CopyFixPaste.Services.Installation;

namespace CopyFixPaste.Services.Updates;

/// <summary>
/// Swaps a prepared update into the app folder while the old exe still runs: Windows lets a running exe be renamed,
/// not overwritten. The running exe becomes &lt;name&gt;.old, the new files move in, the new exe starts and the old
/// one exits; the new one then removes the .old file and the downloads. Every step can be undone up to the start of
/// the new exe. Pure file-system work, tested in temporary folders.
/// </summary>
internal static class UpdateSwap
{
    /// <summary>
    /// Renames <paramref name="exePath"/> to .old and moves the package files from <paramref name="stagedFolder"/>
    /// into its folder; the new exe takes the running exe's name. The exe is then checked against
    /// <paramref name="exeSha256"/>, since it may have lain unpacked for hours; the documents follow only when it is the
    /// right one. Returns the open file: until it is disposed, no other program can change or replace the exe, so start it
    /// before. On failure, everything is put back and the error is thrown. A document replaces only a file CopyFixPaste
    /// owns (see <see cref="AppFiles.OwnedDocuments"/>): a portable exe in Downloads may sit next to another program's README.md.
    /// </summary>
    /// <param name="installFolder">The exe runs from the folder CopyFixPaste installed, where every package file is its own.</param>
    /// <exception cref="UpdateException">The staged exe is missing, or not the one of the verified package.</exception>
    /// <exception cref="RollbackException">The old exe could not be put back after a failure.</exception>
    public static IDisposable Apply(string exePath, string stagedFolder, bool installFolder, string exeSha256)
    {
        var folder = Path.GetDirectoryName(exePath)!;
        var old = OldPath(exePath);
        var newExe = Path.Combine(stagedFolder, AppFiles.ExeName);
        if (!File.Exists(newExe)) throw new UpdateException("The unpacked update has no CopyFixPaste.exe.");

        // Which documents are ours is decided before anything moves.
        var owned = AppFiles.OwnedDocuments(folder, installFolder).ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (File.Exists(old)) File.Delete(old); // left over from an earlier update
        File.Move(exePath, old);
        FileStream? exe = null;
        try
        {
            File.Move(newExe, exePath);
            exe = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (Checksums.ToHex(SHA256.HashData(exe)) != exeSha256)
                throw new UpdateException("The unpacked update was changed after it was checked.");
        }
        catch
        {
            exe?.Dispose();
            Undo(exePath);
            throw;
        }

        // The documents are not needed to run, so a failure here is logged and the update goes on.
        foreach (var document in AppFiles.PackageDocuments())
        {
            var source = Path.Combine(stagedFolder, document);
            if (!File.Exists(source)) continue;
            var target = Path.Combine(folder, document);
            if (File.Exists(target) && !owned.Contains(target))
            {
                // Left in the staging folder; CleanUp deletes it there.
                Diagnostics.Log("update", $"{document}: kept a file of another program");
                continue;
            }
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Move(source, target, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Diagnostics.Log("update", $"{document} not replaced: {ex.GetType().Name}");
            }
        }
        return exe;
    }

    /// <summary>
    /// Puts the old exe back: after a failure in <see cref="Apply"/>, or when the new one could not be started. When it
    /// can't be renamed back, it is copied.
    /// </summary>
    /// <exception cref="RollbackException">Neither worked. The message says what to do.</exception>
    public static void Undo(string exePath)
    {
        var old = OldPath(exePath);
        if (!File.Exists(old)) return;
        try
        {
            try
            {
                File.Move(old, exePath, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                File.Copy(old, exePath, overwrite: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new RollbackException($"The update failed and the previous version could not be put back. Quit CopyFixPaste, delete " +
                                        $"{Path.GetFileName(exePath)} if it is there, and rename {Path.GetFileName(old)} to {Path.GetFileName(exePath)}.", ex);
        }
    }

    /// <summary>
    /// Run by the new exe once the old one has exited: deletes the old exe and what the updater put into the data
    /// folder's updates folder, by name. Failures are only logged; the next update cleans up again. With
    /// <paramref name="ownFolder"/> (the data folder is CopyFixPaste's own) it also removes what earlier 2.0 builds
    /// staged under a bare version name.
    /// </summary>
    public static void CleanUp(string exePath, string dataFolder, bool ownFolder = false)
    {
        var files = new List<string>();
        if (File.Exists(OldPath(exePath))) files.Add(OldPath(exePath));
        files.AddRange(AppFiles.UpdateFiles(dataFolder, ownFolder));
        foreach (var file in files)
        {
            try { File.Delete(file); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Diagnostics.Log("update", $"cleanup: {Path.GetFileName(file)} not deleted ({ex.GetType().Name})");
            }
        }

        foreach (var folder in AppFiles.UpdateFolders(dataFolder, ownFolder))
        {
            try
            {
                if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Diagnostics.Log("update", $"cleanup: a folder was not removed ({ex.GetType().Name})");
            }
        }
    }

    public static string OldPath(string exePath) => exePath + AppFiles.OldSuffix;
}
