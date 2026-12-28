using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace CopyFixPaste.Services.Installation;

/// <summary>
/// The batch file that removes a copy of CopyFixPaste after it has exited: a running exe can't be deleted. It waits
/// for the process, deletes each file of the <see cref="RemovalPlan"/> by its full name, removes the plan's folders
/// with a plain rmdir (no /s, so a folder that still holds anything stays), and deletes itself. It holds no wildcard
/// and no recursive delete. The Windows tools have full paths, because PATH may lead to others with the same names: with
/// Git's find, the script didn't wait for the process and deleted too early.
/// </summary>
internal static class CleanupScript
{
    /// <summary>How long the script waits for the process before it tries anyway (deleting a running exe just fails).</summary>
    public const int MaxWaitSeconds = 60;

    public static string Build(int processId, string exeName, RemovalPlan plan)
    {
        var text = new StringBuilder();
        text.AppendLine("@echo off");
        // A "!" in a path is literal even where delayed expansion is on by default (a registry setting).
        text.AppendLine("setlocal DisableDelayedExpansion");
        // UTF-8 for the paths that follow: cmd reads a batch file line by line in the console code page.
        text.AppendLine("chcp 65001 >NUL");
        text.AppendLine("rem Removes CopyFixPaste after it has exited. Written by CopyFixPaste; it deletes itself when done.");
        text.AppendLine("set tries=0");
        text.AppendLine(@"set tools=%SystemRoot%\System32");
        text.AppendLine(":wait");
        text.AppendLine(CultureInfo.InvariantCulture, $"\"%tools%\\tasklist.exe\" /FI \"PID eq {processId}\" /FO CSV /NH 2>NUL | \"%tools%\\find.exe\" /I \"{Escape(exeName)}\" >NUL");
        text.AppendLine("if errorlevel 1 goto remove");
        text.AppendLine("set /a tries+=1");
        text.AppendLine(CultureInfo.InvariantCulture, $"if %tries% GEQ {MaxWaitSeconds} goto remove");
        text.AppendLine("\"%tools%\\ping.exe\" -n 2 127.0.0.1 >NUL");
        text.AppendLine("goto wait");
        text.AppendLine(":remove");
        foreach (var file in plan.Files.Select(Escape))
        {
            // Given a folder, del deletes the files in it. Only a folder exists as "name\", and the plan names files that
            // didn't exist when it was made, so a folder with such a name is caught here.
            text.AppendLine(CultureInfo.InvariantCulture, $"if exist \"{file}\" if not exist \"{file}\\\" del /f /q \"{file}\" 2>NUL");
        }
        foreach (var folder in plan.Folders) text.AppendLine(CultureInfo.InvariantCulture, $"rmdir \"{Escape(folder)}\" 2>NUL");
        // Deletes this file; "(goto)" ends the script first, so cmd doesn't try to read the next line of a deleted file.
        text.AppendLine("(goto) 2>NUL & del /f /q \"%~f0\"");
        return text.ToString();
    }

    /// <summary>In a batch file "%" starts a variable even inside quotes; "%%" is a literal one.</summary>
    private static string Escape(string path) => path.Replace("%", "%%", StringComparison.Ordinal);

    /// <summary>Writes the script to the temp folder and starts it without a window. The caller exits next.</summary>
    public static void Start(string script)
    {
        var temp = Path.GetTempPath();
        var file = Path.Combine(temp, $"CopyFixPaste-cleanup-{Guid.NewGuid():N}.cmd");
        File.WriteAllText(file, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        Process.Start(StartInfo(file))?.Dispose();
    }

    /// <summary>
    /// How cmd runs the script: no AutoRun commands (/d), no delayed expansion (/v:off), and /s with the path in a
    /// second pair of quotes, so cmd strips only the outer pair and a path with "&amp;" or "^" (a user name like
    /// "Anna &amp; Ben") stays one quoted argument. cmd has its full path too: by name alone, Windows looks in the folder
    /// of the running exe and in the current folder before System32, and a portable copy may sit next to anything.
    /// </summary>
    internal static ProcessStartInfo StartInfo(string file) => new(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
    {
        Arguments = $"/d /v:off /s /c \"\"{file}\"\"",
        UseShellExecute = false,
        CreateNoWindow = true,
        // Not the folder being removed: a process's working folder can't be deleted.
        WorkingDirectory = Path.GetDirectoryName(file)!,
    };
}
