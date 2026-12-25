using System.Diagnostics;
using System.Text;
using CopyFixPaste.Configuration;
using CopyFixPaste.Core;

namespace CopyFixPaste.Services.Llm;

internal sealed record ResolvedCli(string Path, bool IsShellShim);

internal enum CliOutcome
{
    Exited,
    TimedOut,
    Cancelled,
    StartFailed,
    /// <summary>The system refused the command line as too long; nothing ran.</summary>
    CommandTooLong,
}

internal sealed record CliRun(CliOutcome Outcome, int ExitCode = -1, string Stdout = "", string Stderr = "");

/// <summary>Starts a one-off CLI process. Matches <see cref="CliProcess.RunAsync"/>; tests pass a fake.</summary>
internal delegate Task<CliRun> CliRunner(ResolvedCli cli, IReadOnlyList<string> args, string? stdin,
    IReadOnlyDictionary<string, string>? files, TimeSpan timeout, CancellationToken ct);

/// <summary>
/// Finds and runs the command-line tools the CLI providers use. Each run gets a new, empty temporary folder
/// as its working directory, which is deleted afterwards, and the process tree is killed on cancel or timeout.
/// </summary>
internal static class CliProcess
{
    private static readonly string[] Endings = OperatingSystem.IsWindows() ? [".exe", ".cmd", ".bat"] : [""];

    /// <summary>
    /// The longest command line CopyFixPaste starts. Windows allows 32,767 characters with the program's path; the
    /// rest is a margin.
    /// </summary>
    public const int MaxCommandLine = 32_000;

    /// <summary>The detail of a rewrite refused because its text would make the command line too long.</summary>
    public const string TooLongForCommandLine = "the text is too long for a command line";

    /// <summary>
    /// How long <paramref name="argument"/> gets on the command line, quoted and escaped as .NET's
    /// <see cref="ProcessStartInfo.ArgumentList"/> writes it: wrapped in quotes when empty or holding white space or
    /// a quote; each quote escaped with a backslash; a run of backslashes doubled before a quote or at the end.
    /// </summary>
    public static int EscapedLength(string argument)
    {
        if (argument.Length > 0 && !argument.Any(c => char.IsWhiteSpace(c) || c == '"')) return argument.Length;

        int length = 2; // the quotes around it
        for (int i = 0; i < argument.Length; i++)
        {
            char c = argument[i];
            if (c == '\\')
            {
                int run = 1;
                while (i + 1 < argument.Length && argument[i + 1] == '\\')
                {
                    run++;
                    i++;
                }
                bool beforeQuoteOrEnd = i + 1 == argument.Length || argument[i + 1] == '"';
                length += beforeQuoteOrEnd ? run * 2 : run;
                continue;
            }
            length += c == '"' ? 2 : 1;
        }
        return length;
    }

    /// <summary>The whole command line for <paramref name="program"/> and <paramref name="args"/>, as Windows gets it.</summary>
    public static int CommandLineLength(string program, IReadOnlyList<string> args) =>
        EscapedLength(program) + args.Sum(arg => 1 + EscapedLength(arg));

    /// <summary>
    /// Finds <paramref name="name"/> (on Windows .exe, .cmd or .bat; elsewhere without an ending). Besides this process's PATH, the current user and
    /// machine PATH from the registry are searched, because a tray app started from Explorer can carry a
    /// PATH older than the CLI install; <paramref name="extraDirs"/> are searched last.
    /// </summary>
    public static ResolvedCli? Find(string name, string? configuredPath, IEnumerable<string> extraDirs)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            var p = Environment.ExpandEnvironmentVariables(configuredPath.Trim().Trim('"'));
            return File.Exists(p) ? FromPath(p) : null;
        }

        var dirs = new List<string>();
        foreach (var target in new[] { EnvironmentVariableTarget.Process, EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine })
        {
            var path = Environment.GetEnvironmentVariable("PATH", target);
            if (path is not null) dirs.AddRange(path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }
        dirs.AddRange(extraDirs);

        foreach (var dir in dirs.Select(Environment.ExpandEnvironmentVariables).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (var ext in Endings)
            {
                try
                {
                    var candidate = Path.Combine(dir, name + ext);
                    if (File.Exists(candidate)) return FromPath(candidate);
                }
                catch (ArgumentException)
                {
                    // Malformed PATH entry.
                }
            }
        }

        return null;
    }

    private static ResolvedCli? FromPath(string path)
    {
        if (!OperatingSystem.IsWindows()) return new ResolvedCli(path, false); // Linux starts scripts directly too
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".exe" => new ResolvedCli(path, false),
            ".cmd" or ".bat" => new ResolvedCli(path, true),
            _ => null, // .ps1 and extensionless scripts cannot be started directly
        };
    }

    /// <summary>
    /// Runs the CLI in a new temporary folder that holds <paramref name="files"/> (name to UTF-8 content),
    /// writes <paramref name="stdin"/> and closes it, and returns the outputs once the process exits.
    /// </summary>
    public static async Task<CliRun> RunAsync(ResolvedCli cli, IReadOnlyList<string> args, string? stdin,
        IReadOnlyDictionary<string, string>? files, TimeSpan timeout, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return new CliRun(CliOutcome.Cancelled);
        string tempDir = Path.Combine(Path.GetTempPath(), "CopyFixPaste", Guid.NewGuid().ToString("N"));
        Process? process = null;
        try
        {
            Directory.CreateDirectory(tempDir);
            foreach (var (name, content) in files ?? new Dictionary<string, string>())
                File.WriteAllText(Path.Combine(tempDir, name), content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            var psi = CreateStartInfo(cli, args);
            if (ct.IsCancellationRequested) return new CliRun(CliOutcome.Cancelled);
            if (psi is null) return new CliRun(CliOutcome.StartFailed);
            psi.WorkingDirectory = tempDir;

            try
            {
                process = Process.Start(psi);
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == ErrorCommandTooLong)
            {
                return new CliRun(CliOutcome.CommandTooLong);
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return new CliRun(CliOutcome.StartFailed);
            }
            if (process is null) return new CliRun(CliOutcome.StartFailed);

            // Start the deadline and both output drains before writing stdin, so a child that never reads
            // its input cannot stall us before the timer runs.
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(timeout);
            var proc = process;
            using var killOnCancel = deadline.Token.Register(() => KillTree(proc));

            using var stdout = process.StandardOutput;
            using var stderr = process.StandardError;
            var output = Task.WhenAll(stdout.ReadToEndAsync(deadline.Token), stderr.ReadToEndAsync(deadline.Token));

            try
            {
                if (stdin is not null) await process.StandardInput.WriteAsync(stdin.AsMemory(), deadline.Token);
                process.StandardInput.Close();
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
            {
                // The child exited or was killed; the outcome is decided below.
            }

            try
            {
                await process.WaitForExitAsync(deadline.Token);
                // A descendant may still hold the output pipes after the direct child exits.
                var streams = await output.WaitAsync(deadline.Token);
                return new CliRun(CliOutcome.Exited, process.ExitCode, streams[0], streams[1]);
            }
            catch (OperationCanceledException)
            {
                KillTree(process);
                await WaitBriefly(process);
                return new CliRun(ct.IsCancellationRequested ? CliOutcome.Cancelled : CliOutcome.TimedOut);
            }
        }
        finally
        {
            if (process is not null)
            {
                if (!HasExited(process))
                {
                    KillTree(process);
                    await WaitBriefly(process);
                }
                process.Dispose();
            }

            try
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best effort.
            }
        }
    }

    /// <summary>
    /// What starting a process says to a command line that is too long. Windows: ERROR_FILENAME_EXCED_RANGE, over
    /// 32,767 characters. Linux: E2BIG, for one argument over 128 KB.
    /// </summary>
    private static readonly int ErrorCommandTooLong = OperatingSystem.IsWindows() ? 206 : 7;

    /// <summary>Asks the CLI for its version, for Settings' "Check connection".</summary>
    public static async Task<ConnectionCheckResult> CheckVersionAsync(CliRunner run, ResolvedCli cli, CancellationToken ct)
    {
        var result = await run(cli, ["--version"], null, null, ProviderDeadlines.Check, ct);
        if (result.Outcome != CliOutcome.Exited || result.ExitCode != 0)
            return new(false, $"Found {cli.Path}, but '--version' failed.");

        var version = result.Stdout.Trim();
        if (version.Length > 80) version = version[..80];
        return new(true, $"Found {cli.Path} (version {version}).");
    }

    private static ProcessStartInfo? CreateStartInfo(ResolvedCli cli, IReadOnlyList<string> args)
    {
        var psi = new ProcessStartInfo
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        };

        if (!cli.IsShellShim)
        {
            psi.FileName = cli.Path;
            foreach (var a in args) psi.ArgumentList.Add(a);
        }
        else
        {
            // npm-style .cmd shims need cmd.exe, which can't carry arbitrary text safely. Each argument must be
            // empty or a safe token (an option, a file name, a validated model name); the path is quoted, and
            // paths that cmd would expand are refused.
            if (cli.Path.IndexOfAny(['%', '"', '^', '!']) >= 0) return null;
            var sb = new StringBuilder();
            sb.Append("/d /s /c \"\"").Append(cli.Path).Append('"');
            foreach (var a in args)
            {
                sb.Append(' ');
                if (a.Length == 0) sb.Append("\"\"");
                else if (AppConfig.IsSafeCliToken(a)) sb.Append(a);
                else return null;
            }
            sb.Append('"');
            psi.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            psi.Arguments = sb.ToString();
        }

        // Don't let the child inherit editor or repository context, or think it runs inside another agent.
        var remove = psi.Environment.Keys.Where(k =>
            k.StartsWith("VSCODE", StringComparison.OrdinalIgnoreCase) ||
            k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase) ||
            k.Equals("CLAUDECODE", StringComparison.OrdinalIgnoreCase) ||
            k.Equals("CLAUDE_CODE_ENTRYPOINT", StringComparison.OrdinalIgnoreCase) ||
            k.Equals("INIT_CWD", StringComparison.OrdinalIgnoreCase) ||
            k.Equals("PWD", StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var k in remove) psi.Environment.Remove(k);

        return psi;
    }

    private static bool HasExited(Process p)
    {
        try { return p.HasExited; }
        catch (InvalidOperationException) { return true; }
    }

    private static void KillTree(Process p)
    {
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
    }

    private static async Task WaitBriefly(Process p)
    {
        try { await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException) { }
    }
}
