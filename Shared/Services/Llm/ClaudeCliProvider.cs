using CopyFixPaste.Configuration;
using CopyFixPaste.Core;

namespace CopyFixPaste.Services.Llm;

/// <summary>
/// Runs a one-off "claude -p" rewrite in an empty temporary directory: no tools, no saved session and none
/// of the user's Claude Code customisations. The instruction goes in a system-prompt file and the text
/// through stdin, so neither appears on the command line. The answer comes as JSON, so an error or an answer cut
/// at the CLI's output limit is told apart from a whole rewrite (see <see cref="ProviderParsers.ParseClaudeCli"/>).
/// </summary>
internal sealed class ClaudeCliProvider
{
    public const string Name = "Claude CLI";
    private const string SystemPromptFile = "prompt.txt";

    /// <summary>The CLI's own cap on one answer (CLAUDE_CODE_MAX_OUTPUT_TOKENS defaults to 32,000).</summary>
    public const int MaxOutputTokens = 32_000;

    // Flags that keep MCP servers, CLAUDE.md, skills, plugins and hooks out of the rewrite. Starting the
    // user's MCP servers alone took 4 of 7.5 seconds. An older CLI knows only the second flag, or neither;
    // the first set the installed CLI accepts is remembered in _isolation.
    private static readonly string[][] IsolationFlags = [["--safe-mode"], ["--strict-mcp-config"], []];

    private readonly TimeSpan _timeout;
    private readonly Func<string?, ResolvedCli?> _resolver;
    private readonly CliRunner _run;
    private volatile CachedCli? _cached;
    private int _isolation;

    private sealed record CachedCli(string ConfiguredPath, ResolvedCli Cli);

    /// <param name="timeout">The deadline at thinking Default; a higher level lengthens it.</param>
    /// <param name="resolver">Finds the CLI from the configured path (empty: search); tests pass a fake.</param>
    public ClaudeCliProvider(TimeSpan? timeout = null, Func<string?, ResolvedCli?>? resolver = null, CliRunner? run = null)
    {
        _timeout = timeout ?? ProviderDeadlines.Rewrite;
        _resolver = resolver ?? Resolve;
        _run = run ?? CliProcess.RunAsync;
    }

    public static ResolvedCli? Resolve(string? configuredPath)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var npm = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm");
        return CliProcess.Find("claude", configuredPath, [Path.Combine(home, ".local", "bin"), npm]);
    }

    /// <param name="configuredPath">The CLI's path from the config; empty to search for it.</param>
    /// <param name="model">Empty for the CLI's own default.</param>
    public Task<LlmResult> ProcessAsync(string systemPrompt, string text, string? configuredPath, string model, ThinkingLevel thinking,
        CancellationToken ct) =>
        // Finding the CLI and starting the process both block, so they stay off the UI thread.
        Task.Run(() => ProcessCoreAsync(systemPrompt, text, configuredPath, model.Trim(), thinking, ct), CancellationToken.None);

    private async Task<LlmResult> ProcessCoreAsync(string systemPrompt, string text, string? configuredPath, string model,
        ThinkingLevel thinking, CancellationToken ct)
    {
        var cli = ResolveCached(configuredPath);
        if (cli is null) return LlmResult.Fail(LlmFailure.CliNotFound, Name);
        if (model.Length > 0 && !AppConfig.IsSafeCliToken(model)) return LlmResult.Fail(LlmFailure.NotConfigured, "invalid CLI model");
        var timeout = ProviderDeadlines.ForThinking(_timeout, thinking);

        var files = new Dictionary<string, string> { [SystemPromptFile] = systemPrompt };
        while (true)
        {
            int isolation = Volatile.Read(ref _isolation);
            var run = await _run(cli, Arguments(IsolationFlags[isolation], model, thinking), text, files, timeout, ct);
            Diagnostics.Log("cli", $"{run.Outcome} exit {run.ExitCode}");

            bool flagUnknown = run.Outcome == CliOutcome.Exited && run.ExitCode != 0 &&
                               IsolationFlags[isolation].Any(flag => RejectsOption(run.Stderr, flag));
            if (!flagUnknown) return ToResult(run);

            // An older CLI: try the next, weaker set of flags and remember it.
            Interlocked.CompareExchange(ref _isolation, isolation + 1, isolation);
        }
    }

    private static List<string> Arguments(string[] isolationFlags, string model, ThinkingLevel thinking)
    {
        var args = new List<string> { "-p", "--output-format", "json", "--tools", "", "--no-session-persistence" };
        args.AddRange(isolationFlags);
        args.Add("--system-prompt-file");
        args.Add(SystemPromptFile);
        if (model.Length > 0)
        {
            args.Add("--model");
            args.Add(model);
        }
        if (EffortFlag(thinking) is { } effort)
        {
            args.Add("--effort");
            args.Add(effort);
        }
        return args;
    }

    /// <summary>
    /// The value of "--effort" (low|medium|high|xhigh|max, as "claude --help" lists it in version 2.1) for a level,
    /// or null to leave the flag out. The CLI has no way to switch thinking off.
    /// </summary>
    public static string? EffortFlag(ThinkingLevel thinking) =>
        thinking is ThinkingLevel.Low or ThinkingLevel.Medium or ThinkingLevel.High ? thinking.ToString().ToLowerInvariant() : null;

    private static bool RejectsOption(string stderr, string option) =>
        stderr.Contains("unknown option", StringComparison.OrdinalIgnoreCase) && stderr.Contains(option, StringComparison.Ordinal);

    private static LlmResult ToResult(CliRun run) => run.Outcome switch
    {
        CliOutcome.Cancelled => LlmResult.Fail(LlmFailure.Cancelled),
        CliOutcome.TimedOut => LlmResult.Fail(LlmFailure.Timeout),
        CliOutcome.StartFailed => LlmResult.Fail(LlmFailure.CliNotFound, Name),
        CliOutcome.CommandTooLong => LlmResult.Fail(LlmFailure.BadRequest, CliProcess.TooLongForCommandLine),
        _ when run.ExitCode != 0 && ProviderParsers.LooksLikeCliLoginProblem(run.Stderr + "\n" + run.Stdout)
            => LlmResult.Fail(LlmFailure.CliNotLoggedIn, Name),
        // Also an old CLI that doesn't know --output-format: its plain text is never taken unchecked.
        _ when run.ExitCode != 0 && run.Stderr.Contains("unknown option", StringComparison.OrdinalIgnoreCase)
            => LlmResult.Fail(LlmFailure.CliFailed, "this CLI version is too old; update it"),
        _ when run.ExitCode != 0 => LlmResult.Fail(LlmFailure.CliFailed, $"exit code {run.ExitCode}"),
        _ => ProviderParsers.ParseClaudeCli(run.Stdout),
    };

    /// <summary>
    /// The search reads PATH from the process and the registry and probes every directory on it, so the
    /// result is reused while the configured path is the same and the file still exists.
    /// </summary>
    private ResolvedCli? ResolveCached(string? configuredPath)
    {
        var configured = configuredPath ?? "";
        if (_cached is { } cached && cached.ConfiguredPath == configured && File.Exists(cached.Cli.Path)) return cached.Cli;

        var cli = _resolver(configured);
        _cached = cli is null ? null : new CachedCli(configured, cli);
        return cli;
    }

    public async Task<ConnectionCheckResult> CheckAsync(string? configuredPath, CancellationToken ct)
    {
        var cli = _resolver(configuredPath ?? "");
        if (cli is null)
            return new(false, @"Claude CLI not found on PATH, in %USERPROFILE%\.local\bin or in %APPDATA%\npm. Set its path.");
        return await CliProcess.CheckVersionAsync(_run, cli, ct);
    }
}
