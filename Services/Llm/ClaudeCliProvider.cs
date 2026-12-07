using CopyFixPaste.Configuration;
using CopyFixPaste.Core;

namespace CopyFixPaste.Services.Llm;

/// <summary>
/// Runs a one-off "claude -p" rewrite in an empty temporary directory: no tools, no saved session and none
/// of the user's Claude Code customisations. The instruction goes in a system-prompt file and the text
/// through stdin, so neither appears on the command line.
/// </summary>
internal sealed class ClaudeCliProvider
{
    public const string Name = "Claude CLI";
    private const string SystemPromptFile = "prompt.txt";

    // Flags that keep MCP servers, CLAUDE.md, skills, plugins and hooks out of the rewrite. Starting the
    // user's MCP servers alone took 4 of 7.5 seconds. An older CLI knows only the second flag, or neither;
    // the first set the installed CLI accepts is remembered in _isolation.
    private static readonly string[][] IsolationFlags = [["--safe-mode"], ["--strict-mcp-config"], []];

    private readonly TimeSpan _timeout;
    private readonly Func<Settings, ResolvedCli?> _resolver;
    private readonly CliRunner _run;
    private volatile CachedCli? _cached;
    private int _isolation;

    private sealed record CachedCli(string ConfiguredPath, ResolvedCli Cli);

    public ClaudeCliProvider(TimeSpan? timeout = null, Func<Settings, ResolvedCli?>? resolver = null, CliRunner? run = null)
    {
        _timeout = timeout ?? ProviderDeadlines.Rewrite;
        _resolver = resolver ?? (s => Resolve(s.ClaudeCliPath));
        _run = run ?? CliProcess.RunAsync;
    }

    public static ResolvedCli? Resolve(string? configuredPath)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var npm = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm");
        return CliProcess.Find("claude", configuredPath, [Path.Combine(home, ".local", "bin"), npm]);
    }

    public Task<LlmResult> ProcessAsync(string systemPrompt, string text, Settings settings, CancellationToken ct) =>
        // Finding the CLI and starting the process both block, so they stay off the UI thread.
        Task.Run(() => ProcessCoreAsync(systemPrompt, text, settings, ct), CancellationToken.None);

    private async Task<LlmResult> ProcessCoreAsync(string systemPrompt, string text, Settings settings, CancellationToken ct)
    {
        var cli = ResolveCached(settings);
        if (cli is null) return LlmResult.Fail(LlmFailure.CliNotFound, Name);

        var model = settings.ClaudeCliModel?.Trim() ?? "";
        if (model.Length > 0 && !Settings.IsSafeCliToken(model)) return LlmResult.Fail(LlmFailure.NotConfigured, "invalid CLI model");

        var files = new Dictionary<string, string> { [SystemPromptFile] = systemPrompt };
        while (true)
        {
            int isolation = Volatile.Read(ref _isolation);
            var run = await _run(cli, Arguments(IsolationFlags[isolation], model), text, files, _timeout, ct);
            Diagnostics.Log("cli", $"{run.Outcome} exit {run.ExitCode}");

            bool flagUnknown = run.Outcome == CliOutcome.Exited && run.ExitCode != 0 &&
                               IsolationFlags[isolation].Any(flag => RejectsOption(run.Stderr, flag));
            if (!flagUnknown) return ToResult(run);

            // An older CLI: try the next, weaker set of flags and remember it.
            Interlocked.CompareExchange(ref _isolation, isolation + 1, isolation);
        }
    }

    private static List<string> Arguments(string[] isolationFlags, string model)
    {
        var args = new List<string> { "-p", "--tools", "", "--no-session-persistence" };
        args.AddRange(isolationFlags);
        args.Add("--system-prompt-file");
        args.Add(SystemPromptFile);
        if (model.Length > 0)
        {
            args.Add("--model");
            args.Add(model);
        }
        return args;
    }

    private static bool RejectsOption(string stderr, string option) =>
        stderr.Contains("unknown option", StringComparison.OrdinalIgnoreCase) && stderr.Contains(option, StringComparison.Ordinal);

    private static LlmResult ToResult(CliRun run) => run.Outcome switch
    {
        CliOutcome.Cancelled => LlmResult.Fail(LlmFailure.Cancelled),
        CliOutcome.TimedOut => LlmResult.Fail(LlmFailure.Timeout),
        CliOutcome.StartFailed => LlmResult.Fail(LlmFailure.CliNotFound, Name),
        _ when run.ExitCode != 0 && ProviderParsers.LooksLikeCliLoginProblem(run.Stderr + "\n" + run.Stdout)
            => LlmResult.Fail(LlmFailure.CliNotLoggedIn, Name),
        _ when run.ExitCode != 0 && run.Stderr.Contains("unknown option", StringComparison.OrdinalIgnoreCase)
            => LlmResult.Fail(LlmFailure.CliFailed, "this CLI version is too old; update it"),
        _ when run.ExitCode != 0 => LlmResult.Fail(LlmFailure.CliFailed, $"exit code {run.ExitCode}"),
        _ => ProviderParsers.NonEmpty(ProviderParsers.StripCliFramingNewline(run.Stdout)),
    };

    /// <summary>
    /// The search reads PATH from the process and the registry and probes every directory on it, so the
    /// result is reused while the configured path is the same and the file still exists.
    /// </summary>
    private ResolvedCli? ResolveCached(Settings settings)
    {
        var configured = settings.ClaudeCliPath ?? "";
        if (_cached is { } cached && cached.ConfiguredPath == configured && File.Exists(cached.Cli.Path)) return cached.Cli;

        var cli = _resolver(settings);
        _cached = cli is null ? null : new CachedCli(configured, cli);
        return cli;
    }

    public async Task<ConnectionCheckResult> CheckAsync(Settings settings, CancellationToken ct)
    {
        var cli = _resolver(settings);
        if (cli is null)
            return new(false, @"Claude CLI not found on PATH, in %USERPROFILE%\.local\bin or in %APPDATA%\npm. Set its path.");
        return await CliProcess.CheckVersionAsync(_run, cli, ct);
    }
}
