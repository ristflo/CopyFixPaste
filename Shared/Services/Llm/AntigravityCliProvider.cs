using CopyFixPaste.Configuration;
using CopyFixPaste.Core;

namespace CopyFixPaste.Services.Llm;

/// <summary>
/// Runs a one-off "agy -p" rewrite with the Antigravity CLI, the successor of the Gemini CLI, in an empty
/// temporary directory. The CLI has no option for a system prompt and doesn't document plain-text stdin,
/// so the mode's prompt and the text go together in the -p argument. It is an agent: actions the user
/// hasn't approved are refused in headless mode, and the empty folder gives it no files to work on.
/// The CLI saves every run as a conversation, which holds the text; the provider deletes it afterwards.
/// </summary>
internal sealed class AntigravityCliProvider
{
    public const string Name = "Antigravity CLI";

    /// <summary>
    /// The longest prompt, as it is written on the command line: Windows limits a command line to 32,767 characters,
    /// and the program's path and the other arguments need the rest. Quotes and some backslashes in the text are
    /// escaped and so count twice; see <see cref="EscapeOverhead"/>.
    /// </summary>
    public const int MaxPromptLength = 30_000;

    /// <summary>The prompt as it is sent: the mode's prompt and the wrapped text in one argument.</summary>
    public static string Prompt(string systemPrompt, string userMessage) => $"{systemPrompt}\n\n{userMessage}";

    /// <summary>How many characters the command line's escaping adds to <paramref name="prompt"/>.</summary>
    public static int EscapeOverhead(string prompt) => CliProcess.EscapedLength(prompt) - prompt.Length;

    private readonly TimeSpan _timeout;
    private readonly Func<string?, ResolvedCli?> _resolver;
    private readonly CliRunner _run;

    /// <summary>The deletion of the last rewrite's conversation, which runs after the result is returned.</summary>
    internal Task PendingCleanup { get; private set; } = Task.CompletedTask;

    /// <param name="timeout">The deadline at thinking Default; a higher level lengthens it.</param>
    /// <param name="resolver">Finds the CLI from the configured path (empty: search); tests pass a fake.</param>
    public AntigravityCliProvider(TimeSpan? timeout = null, Func<string?, ResolvedCli?>? resolver = null, CliRunner? run = null)
    {
        _timeout = timeout ?? ProviderDeadlines.Rewrite;
        _resolver = resolver ?? Resolve;
        _run = run ?? CliProcess.RunAsync;
    }

    /// <summary>The installer puts agy in %LOCALAPPDATA%\agy\bin.</summary>
    public static ResolvedCli? Resolve(string? configuredPath)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return CliProcess.Find("agy", configuredPath, [Path.Combine(local, "agy", "bin")]);
    }

    /// <param name="configuredPath">The CLI's path from the config; empty to search for it.</param>
    /// <param name="model">Empty for the CLI's own default.</param>
    public Task<LlmResult> ProcessAsync(string systemPrompt, string userMessage, string? configuredPath, string model,
        ThinkingLevel thinking, CancellationToken ct) =>
        // Finding the CLI and starting the process both block, so they stay off the UI thread.
        Task.Run(() => ProcessCoreAsync(systemPrompt, userMessage, configuredPath, model.Trim(), thinking, ct), CancellationToken.None);

    private async Task<LlmResult> ProcessCoreAsync(string systemPrompt, string userMessage, string? configuredPath, string model,
        ThinkingLevel thinking, CancellationToken ct)
    {
        var cli = _resolver(configuredPath ?? "");
        if (cli is null) return LlmResult.Fail(LlmFailure.CliNotFound, Name);
        if (cli.IsShellShim) return LlmResult.Fail(LlmFailure.CliFailed, "set its path to agy.exe; a .cmd launcher can't take the text");
        if (model.Length > 0 && !AppConfig.IsSafeCliToken(model)) return LlmResult.Fail(LlmFailure.NotConfigured, "invalid CLI model");

        var prompt = Prompt(systemPrompt, userMessage);
        var arguments = Arguments(prompt, model, thinking);
        if (CliProcess.EscapedLength(prompt) > MaxPromptLength || CliProcess.CommandLineLength(cli.Path, arguments) > CliProcess.MaxCommandLine)
            return LlmResult.Fail(LlmFailure.BadRequest, CliProcess.TooLongForCommandLine);

        var run = await _run(cli, arguments, null, null, ProviderDeadlines.ForThinking(_timeout, thinking), ct);
        Diagnostics.Log("agy", $"{run.Outcome} exit {run.ExitCode}");
        if (run.Outcome == CliOutcome.Exited && ProviderParsers.AntigravityConversationId(run.Stdout) is { } id)
            PendingCleanup = DeleteConversationAsync(cli, id);

        return run.Outcome switch
        {
            CliOutcome.Cancelled => LlmResult.Fail(LlmFailure.Cancelled),
            CliOutcome.TimedOut => LlmResult.Fail(LlmFailure.Timeout),
            CliOutcome.StartFailed => LlmResult.Fail(LlmFailure.CliNotFound, Name),
            CliOutcome.CommandTooLong => LlmResult.Fail(LlmFailure.BadRequest, CliProcess.TooLongForCommandLine),
            _ => ProviderParsers.ParseAntigravity(run.ExitCode, run.Stdout, run.Stderr),
        };
    }

    /// <summary>
    /// Deletes the conversation the rewrite saved, so the text doesn't stay in the CLI's history. It takes
    /// about half a second and runs while the result is pasted. A rewrite that was cancelled or timed out
    /// reported no ID, so its conversation, if any, stays.
    /// </summary>
    private async Task DeleteConversationAsync(ResolvedCli cli, Guid id)
    {
        try
        {
            var run = await _run(cli, ["conversations", "clean", "--yes", id.ToString()], null, null, TimeSpan.FromSeconds(30), CancellationToken.None);
            Diagnostics.Log("agy", run is { Outcome: CliOutcome.Exited, ExitCode: 0 }
                ? "conversation deleted"
                : $"conversation not deleted: {run.Outcome} exit {run.ExitCode}");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            Diagnostics.Log("agy", $"conversation not deleted: {ex.GetType().Name}");
        }
    }

    /// <summary>
    /// -p runs one prompt headless. JSON output separates the answer from errors, and with slash commands
    /// off a text that starts with "/" is sent as it is.
    /// </summary>
    public static List<string> Arguments(string prompt, string model, ThinkingLevel thinking = ThinkingLevel.Default)
    {
        var args = new List<string> { "-p", prompt, "--output-format", "json", "--disable-slash-commands" };
        if (model.Length > 0)
        {
            args.Add("--model");
            args.Add(model);
        }
        // "agy --help" (1.5) lists --effort low|medium|high|xhigh|max, the same values as the Claude CLI.
        if (ClaudeCliProvider.EffortFlag(thinking) is { } effort)
        {
            args.Add("--effort");
            args.Add(effort);
        }
        return args;
    }

    public async Task<ConnectionCheckResult> CheckAsync(string? configuredPath, CancellationToken ct)
    {
        var cli = _resolver(configuredPath ?? "");
        if (cli is null) return new(false, @"Antigravity CLI (agy) not found on PATH or in %LOCALAPPDATA%\agy\bin. Set its path.");
        return await CliProcess.CheckVersionAsync(_run, cli, ct);
    }
}
