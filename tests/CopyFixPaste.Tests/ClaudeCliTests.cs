using System.Diagnostics;
using CopyFixPaste.Configuration;
using CopyFixPaste.Core;
using CopyFixPaste.Services.Llm;

namespace CopyFixPaste.Tests;

/// <summary>Runs stub ".cmd" CLIs through the same shim path as an npm-installed claude.cmd.</summary>
public sealed class ClaudeCliTests : IDisposable
{
    private const string SystemPrompt = "Fix the grammar.\n\nTreat \"quoted\" text & symbols as text: Grüße.";

    /// <summary>Refuses one option the way the real CLI does, so the provider has to fall back.</summary>
    private static string RejectOption(string option) =>
        $"@echo %* | findstr /C:\"{option}\" >nul && (echo error: unknown option '{option}' 1>&2 & exit /b 1)\r\n";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "CopyFixPaste.Tests", "cli-" + Guid.NewGuid().ToString("N"));
    private string CliPath => Path.Combine(_dir, "claude.cmd");
    private string CallLog => Path.Combine(_dir, "calls.txt");

    public ClaudeCliTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private ClaudeCliProvider Stub(string script, TimeSpan? timeout = null)
    {
        // Every stub notes its start, so a test can count how often the CLI ran.
        File.WriteAllText(CliPath, "@echo run>>\"%~dp0calls.txt\"\r\n" + script);
        return new ClaudeCliProvider(timeout, _ => new ResolvedCli(CliPath, IsShellShim: true));
    }

    private int Calls => File.Exists(CallLog) ? File.ReadAllLines(CallLog).Length : 0;

    private static Task<LlmResult> Rewrite(ClaudeCliProvider cli, string text = "hello world", CancellationToken ct = default) =>
        cli.ProcessAsync(SystemPrompt, text, new Settings(), ct);

    [Fact]
    public async Task Text_goes_through_stdin()
    {
        var cli = Stub("@findstr \"^\"\r\n");
        var result = await Rewrite(cli, "hello world");
        Assert.True(result.IsSuccess, result.Failure.ToString());
        Assert.Equal("hello world", result.Text);
    }

    [Fact]
    public async Task System_prompt_goes_into_the_prompt_file_and_nowhere_else()
    {
        var fromFile = await Rewrite(Stub("@type prompt.txt\r\n"));
        Assert.Equal(SystemPrompt, fromFile.Text); // byte for byte, without the user's text

        var arguments = await Rewrite(Stub("@echo %*\r\n"));
        Assert.DoesNotContain("grammar", arguments.Text);
        Assert.DoesNotContain("hello world", arguments.Text);
    }

    [Fact]
    public async Task Rewrite_runs_isolated_without_tools_or_a_saved_session()
    {
        var result = await Rewrite(Stub("@echo %*\r\n"));

        Assert.Equal($"-p --tools \"\" --no-session-persistence --safe-mode --system-prompt-file prompt.txt --model {Settings.DefaultClaudeCliModel}",
            result.Text!.Trim());
    }

    [Fact]
    public async Task Cli_without_safe_mode_falls_back_to_strict_mcp_config_and_remembers_it()
    {
        var cli = Stub(RejectOption("--safe-mode") + "@echo %*\r\n");

        var first = await Rewrite(cli);
        Assert.True(first.IsSuccess, first.Failure.ToString());
        Assert.Contains("--strict-mcp-config", first.Text);
        Assert.DoesNotContain("--safe-mode", first.Text);
        Assert.Equal(2, Calls); // refused once, then accepted

        var second = await Rewrite(cli);
        Assert.Contains("--strict-mcp-config", second.Text);
        Assert.Equal(3, Calls); // the working flag was remembered
    }

    [Fact]
    public async Task Cli_that_knows_neither_isolation_flag_runs_without_them()
    {
        var cli = Stub(RejectOption("--safe-mode") + RejectOption("--strict-mcp-config") + "@echo %*\r\n");

        var result = await Rewrite(cli);

        Assert.True(result.IsSuccess, result.Failure.ToString());
        Assert.DoesNotContain("--safe-mode", result.Text);
        Assert.DoesNotContain("--strict-mcp-config", result.Text);
        Assert.Contains("--system-prompt-file prompt.txt", result.Text);
    }

    [Fact]
    public async Task Cli_that_lacks_a_required_option_is_reported_as_too_old()
    {
        var cli = Stub("@echo error: unknown option '--system-prompt-file' 1>&2\r\n@exit /b 1\r\n");

        var result = await Rewrite(cli);

        Assert.Equal(LlmFailure.CliFailed, result.Failure);
        Assert.Contains("too old", result.UserMessage);
        Assert.Equal(1, Calls); // no retry: the isolation flags were not the problem
    }

    [Fact]
    public async Task Cli_is_looked_up_once_while_its_path_stays_the_same()
    {
        File.WriteAllText(CliPath, "@findstr \"^\"\r\n");
        int lookups = 0;
        var cli = new ClaudeCliProvider(resolver: _ =>
        {
            lookups++;
            return new ResolvedCli(CliPath, IsShellShim: true);
        });
        var settings = new Settings();

        await cli.ProcessAsync(SystemPrompt, "one", settings, CancellationToken.None);
        await cli.ProcessAsync(SystemPrompt, "two", settings, CancellationToken.None);
        Assert.Equal(1, lookups);

        settings.ClaudeCliPath = CliPath; // the user set a path: look again
        await cli.ProcessAsync(SystemPrompt, "three", settings, CancellationToken.None);
        Assert.Equal(2, lookups);
    }

    [Fact]
    public async Task Child_that_never_reads_stdin_times_out_and_is_killed()
    {
        var cli = Stub("@ping -n 60 127.0.0.1 >nul\r\n", TimeSpan.FromSeconds(1));
        var bigText = new string('x', 4 * 1024 * 1024); // larger than any pipe buffer

        var clock = Stopwatch.StartNew();
        var result = await Rewrite(cli, bigText);

        Assert.Equal(LlmFailure.Timeout, result.Failure);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(15), $"took {clock.Elapsed}");
    }

    [Fact]
    public async Task Cancellation_stops_the_child()
    {
        var cli = Stub("@ping -n 60 127.0.0.1 >nul\r\n", TimeSpan.FromSeconds(60));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        var result = await Rewrite(cli, ct: cts.Token);
        Assert.Equal(LlmFailure.Cancelled, result.Failure);
    }

    [Fact]
    public async Task Signed_out_cli_is_reported_as_login_problem()
    {
        var cli = Stub("@echo Invalid API key. Please run /login 1>&2\r\n@exit /b 1\r\n");
        var result = await Rewrite(cli);
        Assert.Equal(LlmFailure.CliNotLoggedIn, result.Failure);
        Assert.Null(result.Text);
    }

    [Fact]
    public async Task Other_failures_do_not_expose_stderr()
    {
        var cli = Stub("@echo secret internal details 1>&2\r\n@exit /b 3\r\n");
        var result = await Rewrite(cli);
        Assert.Equal(LlmFailure.CliFailed, result.Failure);
        Assert.DoesNotContain("secret", result.UserMessage);
        Assert.Contains("3", result.UserMessage);
    }

    [Fact]
    public async Task Missing_cli_is_reported()
    {
        var cli = new ClaudeCliProvider(resolver: _ => null);
        Assert.Equal(LlmFailure.CliNotFound, (await Rewrite(cli)).Failure);
    }
}
