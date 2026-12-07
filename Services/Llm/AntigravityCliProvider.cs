using CopyFixPaste.Configuration;
using CopyFixPaste.Core;

namespace CopyFixPaste.Services.Llm;

/// <summary>
/// Runs a one-off "agy -p" rewrite with the Antigravity CLI, the successor of the Gemini CLI, in an empty
/// temporary directory. The CLI has no option for a system prompt and doesn't document plain-text stdin,
/// so the level prompt and the text go together in the -p argument. It is an agent: actions the user
/// hasn't approved are refused in headless mode, and the empty folder gives it no files to work on.
/// The CLI saves every run as a conversation, which holds the text; the provider deletes it afterwards.
/// </summary>
internal sealed class AntigravityCliProvider
{
    public const string Name = "Antigravity CLI";

    /// <summary>
    /// Windows limits a command line to 32,767 characters. Quotes and backslashes in the text are escaped,
    /// so the prompt keeps a margin below that.
    /// </summary>
    public const int MaxPromptLength = 30_000;

    private readonly TimeSpan _timeout;
    private readonly Func<Settings, ResolvedCli?> _resolver;
    private readonly CliRunner _run;

    /// <summary>The deletion of the last rewrite's conversation, which runs after the result is returned.</summary>
    internal Task PendingCleanup { get; private set; } = Task.CompletedTask;

    public AntigravityCliProvider(TimeSpan? timeout = null, Func<Settings, ResolvedCli?>? resolver = null, CliRunner? run = null)
    {
        _timeout = timeout ?? ProviderDeadlines.Rewrite;
        _resolver = resolver ?? (s => Resolve(s.AntigravityCliPath));
        _run = run ?? CliProcess.RunAsync;
    }

    /// <summary>The installer puts agy in %LOCALAPPDATA%\agy\bin.</summary>
    public static ResolvedCli? Resolve(string? configuredPath)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return CliProcess.Find("agy", configuredPath, [Path.Combine(local, "agy", "bin")]);
    }

    public Task<LlmResult> ProcessAsync(string systemPrompt, string userMessage, Settings settings, CancellationToken ct) =>
        // Finding the CLI and starting the process both block, so they stay off the UI thread.
        Task.Run(() => ProcessCoreAsync(systemPrompt, userMessage, settings, ct), CancellationToken.None);

    private async Task<LlmResult> ProcessCoreAsync(string systemPrompt, string userMessage, Settings settings, CancellationToken ct)
    {
        var cli = _resolver(settings);
        if (cli is null) return LlmResult.Fail(LlmFailure.CliNotFound, Name);
        if (cli.IsShellShim) return LlmResult.Fail(LlmFailure.CliFailed, "set its path to agy.exe; a .cmd launcher can't take the text");

        var model = settings.AntigravityCliModel?.Trim() ?? "";
        if (model.Length > 0 && !Settings.IsSafeCliToken(model)) return LlmResult.Fail(LlmFailure.NotConfigured, "invalid CLI model");

        var prompt = $"{systemPrompt}\n\n{userMessage}";
        if (prompt.Length > MaxPromptLength)
            return LlmResult.Fail(LlmFailure.BadRequest, $"over {MaxPromptLength:N0} characters, the limit of a Windows command line");

        var run = await _run(cli, Arguments(prompt, model), null, null, _timeout, ct);
        Diagnostics.Log("agy", $"{run.Outcome} exit {run.ExitCode}");
        if (run.Outcome == CliOutcome.Exited && ProviderParsers.AntigravityConversationId(run.Stdout) is { } id)
            PendingCleanup = DeleteConversationAsync(cli, id);

        return run.Outcome switch
        {
            CliOutcome.Cancelled => LlmResult.Fail(LlmFailure.Cancelled),
            CliOutcome.TimedOut => LlmResult.Fail(LlmFailure.Timeout),
            CliOutcome.StartFailed => LlmResult.Fail(LlmFailure.CliNotFound, Name),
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
            Diagnostics.Log("agy", $"conversation deleted: {run.Outcome} exit {run.ExitCode}");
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
    public static List<string> Arguments(string prompt, string model)
    {
        var args = new List<string> { "-p", prompt, "--output-format", "json", "--disable-slash-commands" };
        if (model.Length > 0)
        {
            args.Add("--model");
            args.Add(model);
        }
        return args;
    }

    public async Task<ConnectionCheckResult> CheckAsync(Settings settings, CancellationToken ct)
    {
        var cli = _resolver(settings);
        if (cli is null) return new(false, @"Antigravity CLI (agy) not found on PATH or in %LOCALAPPDATA%\agy\bin. Set its path.");
        return await CliProcess.CheckVersionAsync(_run, cli, ct);
    }
}
