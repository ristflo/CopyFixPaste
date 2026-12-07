using CopyFixPaste.Configuration;
using CopyFixPaste.Core;
using CopyFixPaste.Services.Llm;

namespace CopyFixPaste.Tests;

/// <summary>The Antigravity CLI is driven through a fake runner that records the call and returns canned output.</summary>
public class AntigravityCliTests
{
    private const string Agy = @"C:\Users\me\AppData\Local\agy\bin\agy.exe";

    private sealed record Call(ResolvedCli Cli, IReadOnlyList<string> Args, string? Stdin);

    private readonly List<Call> _calls = [];

    private AntigravityCliProvider Provider(CliRun result, bool shim = false) =>
        new(resolver: _ => new ResolvedCli(Agy, shim), run: (cli, args, stdin, _, _, _) =>
        {
            _calls.Add(new Call(cli, args, stdin));
            return Task.FromResult(result);
        });

    private static CliRun Json(string json, int exitCode = 0) => new(CliOutcome.Exited, exitCode, json);

    private static Task<LlmResult> Rewrite(AntigravityCliProvider agy, string text = "hello world", string model = "") =>
        agy.ProcessAsync("Fix the grammar.", PromptFormat.UserMessage(text), new Settings { AntigravityCliModel = model }, CancellationToken.None);

    [Fact]
    public async Task Rewrite_returns_the_response_field()
    {
        var agy = Provider(Json("""{"conversation_id":"c1","status":"SUCCESS","response":"Hello, world.","num_turns":1}"""));

        var result = await Rewrite(agy);

        Assert.True(result.IsSuccess);
        Assert.Equal("Hello, world.", result.Text);
    }

    // Output of agy 1.5.25, as printed for a level A rewrite.
    private const string RealSuccess =
        """{"conversation_id":"cca7264a-cb4d-4572-9a9a-13b628479dcc","status":"SUCCESS","response":"He went to school yesterday and bought an apple.\n","duration_seconds":4.7771287000000004,"num_turns":1,"usage":{"input_tokens":17340,"output_tokens":135,"thinking_tokens":124,"cache_read_tokens":0,"total_tokens":17475}}""";

    [Fact]
    public async Task The_real_output_gives_the_text_without_the_final_newline()
    {
        var agy = Provider(Json(RealSuccess + "\n"));

        var result = await Rewrite(agy);

        Assert.Equal("He went to school yesterday and bought an apple.", result.Text);
    }

    [Fact]
    public async Task The_saved_conversation_is_deleted_afterwards()
    {
        var agy = Provider(Json(RealSuccess));

        await Rewrite(agy);
        await agy.PendingCleanup;

        Assert.Equal(2, _calls.Count);
        Assert.Equal(["conversations", "clean", "--yes", "cca7264a-cb4d-4572-9a9a-13b628479dcc"], _calls[1].Args);
    }

    [Theory]
    [InlineData("""{"conversation_id":"","status":"ERROR","response":"","error":"invalid model selection"}""")]
    [InlineData("""{"conversation_id":"--all","status":"SUCCESS","response":"x"}""")]
    [InlineData("not json")]
    public async Task Nothing_is_deleted_without_a_conversation_id(string stdout)
    {
        var agy = Provider(Json(stdout, exitCode: 1));

        await Rewrite(agy);
        await agy.PendingCleanup;

        Assert.Single(_calls);
    }

    [Fact]
    public async Task Prompt_and_text_go_in_one_argument_with_json_output_and_no_slash_commands()
    {
        var agy = Provider(Json("""{"status":"SUCCESS","response":"x"}"""));

        await Rewrite(agy, "line one\n\"quoted\" & /help", model: "gemini-4-hydrogen-low");

        var call = Assert.Single(_calls);
        Assert.Null(call.Stdin);
        Assert.Equal(
            ["-p", "Fix the grammar.\n\n<text>\nline one\n\"quoted\" & /help\n</text>", "--output-format", "json",
             "--disable-slash-commands", "--model", "gemini-4-hydrogen-low"],
            call.Args);
    }

    [Fact]
    public async Task No_model_flag_when_the_model_is_empty()
    {
        var agy = Provider(Json("""{"status":"SUCCESS","response":"x"}"""));

        await Rewrite(agy);

        Assert.DoesNotContain("--model", Assert.Single(_calls).Args);
    }

    [Fact]
    public async Task Missing_sign_in_asks_to_run_agy()
    {
        var agy = Provider(Json("""{"conversation_id":"","status":"ERROR","response":"","error":"authentication required"}""", exitCode: 1));

        var result = await Rewrite(agy);

        Assert.Equal(LlmFailure.CliNotLoggedIn, result.Failure);
        Assert.Equal("Antigravity CLI needs a sign-in. Run 'agy' once in a terminal and sign in.", result.UserMessage);
    }

    [Fact]
    public async Task Unknown_model_is_reported_as_unavailable()
    {
        var agy = Provider(Json("""{"conversation_id":"","status":"ERROR","response":"","error":"invalid model selection \"x\""}""", exitCode: 1));

        Assert.Equal(LlmFailure.ModelUnavailable, (await Rewrite(agy, model: "x")).Failure);
    }

    [Fact]
    public async Task Quota_errors_are_rate_limits()
    {
        var agy = Provider(Json("""{"status":"ERROR","response":"","error":"RESOURCE_EXHAUSTED: quota exceeded"}""", exitCode: 1));

        Assert.Equal(LlmFailure.RateLimited, (await Rewrite(agy)).Failure);
    }

    [Fact]
    public async Task Other_errors_never_show_the_error_text()
    {
        var agy = Provider(Json("""{"status":"ERROR","response":"","error":"failed on: secret user text"}""", exitCode: 1));

        var result = await Rewrite(agy);

        Assert.Equal(LlmFailure.CliFailed, result.Failure);
        Assert.Equal("The CLI failed (status ERROR, exit code 1).", result.UserMessage);
    }

    [Fact]
    public async Task Output_that_is_not_json_is_unexpected()
    {
        var agy = Provider(Json("Hello, world."));

        Assert.Equal(LlmFailure.InvalidResponse, (await Rewrite(agy)).Failure);
    }

    [Fact]
    public async Task Text_beyond_the_command_line_limit_is_not_sent()
    {
        var agy = Provider(Json("""{"status":"SUCCESS","response":"x"}"""));

        var result = await Rewrite(agy, new string('a', AntigravityCliProvider.MaxPromptLength));

        Assert.Equal(LlmFailure.BadRequest, result.Failure);
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task A_cmd_launcher_is_refused()
    {
        var agy = Provider(Json("""{"status":"SUCCESS","response":"x"}"""), shim: true);

        var result = await Rewrite(agy);

        Assert.Equal(LlmFailure.CliFailed, result.Failure);
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task Missing_cli_says_which_one()
    {
        var agy = new AntigravityCliProvider(resolver: _ => null);

        var result = await Rewrite(agy);

        Assert.Equal("Antigravity CLI not found. Install it or set its path in Settings.", result.UserMessage);
    }

    [Theory]
    [InlineData(nameof(CliOutcome.TimedOut), nameof(LlmFailure.Timeout))]
    [InlineData(nameof(CliOutcome.Cancelled), nameof(LlmFailure.Cancelled))]
    [InlineData(nameof(CliOutcome.StartFailed), nameof(LlmFailure.CliNotFound))]
    public async Task Process_outcomes_map_to_failures(string outcome, string failure)
    {
        var agy = Provider(new CliRun(Enum.Parse<CliOutcome>(outcome)));

        Assert.Equal(Enum.Parse<LlmFailure>(failure), (await Rewrite(agy)).Failure);
    }

    [Fact]
    public async Task Check_reports_the_version()
    {
        var agy = Provider(new CliRun(CliOutcome.Exited, 0, "agy 1.5.30\n"));

        var check = await agy.CheckAsync(new Settings(), CancellationToken.None);

        Assert.True(check.Success);
        Assert.Equal($"Found {Agy} (version agy 1.5.30).", check.Message);
        Assert.Equal(["--version"], Assert.Single(_calls).Args);
    }

    [Fact]
    public void Model_must_be_a_safe_token()
    {
        Assert.NotEmpty(new Settings { LlmProvider = Providers.AntigravityCli, AntigravityCliModel = "a b" }.Validate());
        Assert.Empty(new Settings { LlmProvider = Providers.AntigravityCli, AntigravityCliModel = "gemini-4-hydrogen-low" }.Validate());
        Assert.Equal("CLI default", new Settings { LlmProvider = Providers.AntigravityCli }.ActiveModel);
    }
}
