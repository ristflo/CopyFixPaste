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

    /// <summary>What the real CLI prints for a whole answer with --output-format json (fields as of 2.1.333, shortened).</summary>
    private const string JsonSuccess =
        """@echo {"type":"result","subtype":"success","is_error":false,"stop_reason":"end_turn","result":"done","usage":{"input_tokens":2,"cache_creation_input_tokens":2723,"cache_read_input_tokens":649,"output_tokens":4}}""" + "\r\n";

    /// <summary>Notes the arguments, the text from stdin and the prompt file next to the stub, then answers like the CLI.</summary>
    private const string Recording =
        "@echo %*>\"%~dp0args.txt\"\r\n@findstr \"^\" >\"%~dp0stdin.txt\"\r\n@if exist prompt.txt copy /y prompt.txt \"%~dp0prompt-copy.txt\" >nul\r\n" + JsonSuccess;

    private string Arguments => File.ReadAllText(Path.Combine(_dir, "args.txt")).Trim();

    private ClaudeCliProvider Stub(string script, TimeSpan? timeout = null)
    {
        // Every stub notes its start, so a test can count how often the CLI ran.
        File.WriteAllText(CliPath, "@echo run>>\"%~dp0calls.txt\"\r\n" + script);
        return new ClaudeCliProvider(timeout, _ => new ResolvedCli(CliPath, IsShellShim: true));
    }

    private int Calls => File.Exists(CallLog) ? File.ReadAllLines(CallLog).Length : 0;

    private static Task<LlmResult> Rewrite(ClaudeCliProvider cli, string text = "hello world",
        ThinkingLevel thinking = ThinkingLevel.Default, CancellationToken ct = default) =>
        cli.ProcessAsync(SystemPrompt, text, "", ProviderSettings.DefaultClaudeCliModel, thinking, ct);

    [Fact]
    public async Task Text_goes_through_stdin()
    {
        var cli = Stub(Recording);
        var result = await Rewrite(cli, "hello world");
        Assert.True(result.IsSuccess, result.Failure.ToString());
        Assert.Equal("hello world", File.ReadAllText(Path.Combine(_dir, "stdin.txt")).TrimEnd('\r', '\n'));
    }

    [Fact]
    public async Task System_prompt_goes_into_the_prompt_file_and_nowhere_else()
    {
        await Rewrite(Stub(Recording));

        Assert.Equal(SystemPrompt, File.ReadAllText(Path.Combine(_dir, "prompt-copy.txt"))); // byte for byte, without the user's text
        Assert.DoesNotContain("grammar", Arguments);
        Assert.DoesNotContain("hello world", Arguments);
    }

    [Fact]
    public async Task Rewrite_runs_isolated_without_tools_or_a_saved_session()
    {
        await Rewrite(Stub(Recording));

        Assert.Equal("-p --output-format json --tools \"\" --no-session-persistence --safe-mode --system-prompt-file prompt.txt " +
                     $"--model {ProviderSettings.DefaultClaudeCliModel}", Arguments);
    }

    [Fact]
    public async Task The_answer_is_the_result_field_exactly_with_its_white_space_and_real_token_counts()
    {
        var cli = Stub("""@echo {"type":"result","subtype":"success","is_error":false,"stop_reason":"end_turn","result":"  Fixed text.\n","usage":{"input_tokens":2,"cache_creation_input_tokens":2723,"cache_read_input_tokens":649,"output_tokens":4}}""" + "\r\n");

        var result = await Rewrite(cli);

        Assert.Equal("  Fixed text.\n", result.Text);
        Assert.Equal(new TokenUsage(2 + 2723 + 649, 4), result.Usage);
    }

    [Fact]
    public async Task An_error_reported_with_exit_code_0_is_no_result()
    {
        var cli = Stub("""@echo {"type":"result","subtype":"success","is_error":true,"stop_reason":"end_turn","result":"API Error: secret details"}""" + "\r\n");

        var result = await Rewrite(cli);

        Assert.False(result.IsSuccess);
        Assert.Null(result.Text);
        Assert.DoesNotContain("secret", result.UserMessage);
    }

    [Fact]
    public async Task An_answer_cut_at_the_output_limit_is_incomplete()
    {
        var cli = Stub("""@echo {"type":"result","subtype":"success","is_error":false,"stop_reason":"max_tokens","result":"The first half"}""" + "\r\n");

        var result = await Rewrite(cli);

        Assert.Equal(LlmFailure.Incomplete, result.Failure);
        Assert.Null(result.Text);
    }

    [Fact]
    public async Task Plain_text_from_a_CLI_that_ignored_the_JSON_flag_is_not_taken()
    {
        var result = await Rewrite(Stub("@echo Fixed text.\r\n"));

        Assert.Equal(LlmFailure.InvalidResponse, result.Failure);
    }

    [Fact]
    public async Task A_CLI_that_does_not_know_the_JSON_flag_is_too_old()
    {
        var cli = Stub("@echo error: unknown option '--output-format' 1>&2\r\n@exit /b 1\r\n");

        var result = await Rewrite(cli);

        Assert.Equal(LlmFailure.CliFailed, result.Failure);
        Assert.Contains("too old", result.UserMessage);
        Assert.Equal(1, Calls);
    }

    [Theory]
    [InlineData(nameof(ThinkingLevel.Low), " --effort low")]
    [InlineData(nameof(ThinkingLevel.Medium), " --effort medium")]
    [InlineData(nameof(ThinkingLevel.High), " --effort high")]
    [InlineData(nameof(ThinkingLevel.Default), "")]
    [InlineData(nameof(ThinkingLevel.Off), "")] // the CLI can't switch thinking off; Default is sent
    public async Task Thinking_level_becomes_the_effort_flag(string level, string expected)
    {
        var thinking = Enum.Parse<ThinkingLevel>(level);
        await Rewrite(Stub(Recording), thinking: thinking);

        Assert.EndsWith($"--model {ProviderSettings.DefaultClaudeCliModel}{expected}", Arguments);
    }

    [Fact]
    public async Task Cli_without_safe_mode_falls_back_to_strict_mcp_config_and_remembers_it()
    {
        var cli = Stub(RejectOption("--safe-mode") + Recording);

        var first = await Rewrite(cli);
        Assert.True(first.IsSuccess, first.Failure.ToString());
        Assert.Contains("--strict-mcp-config", Arguments);
        Assert.DoesNotContain("--safe-mode", Arguments);
        Assert.Equal(2, Calls); // refused once, then accepted

        await Rewrite(cli);
        Assert.Contains("--strict-mcp-config", Arguments);
        Assert.Equal(3, Calls); // the working flag was remembered
    }

    [Fact]
    public async Task Cli_that_knows_neither_isolation_flag_runs_without_them()
    {
        var cli = Stub(RejectOption("--safe-mode") + RejectOption("--strict-mcp-config") + Recording);

        var result = await Rewrite(cli);

        Assert.True(result.IsSuccess, result.Failure.ToString());
        Assert.DoesNotContain("--safe-mode", Arguments);
        Assert.DoesNotContain("--strict-mcp-config", Arguments);
        Assert.Contains("--system-prompt-file prompt.txt", Arguments);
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
        await cli.ProcessAsync(SystemPrompt, "one", "", "", ThinkingLevel.Default, CancellationToken.None);
        await cli.ProcessAsync(SystemPrompt, "two", "", "", ThinkingLevel.Default, CancellationToken.None);
        Assert.Equal(1, lookups);

        // the user set a path: look again
        await cli.ProcessAsync(SystemPrompt, "three", CliPath, "", ThinkingLevel.Default, CancellationToken.None);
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
