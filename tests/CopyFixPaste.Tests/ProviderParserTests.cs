using CopyFixPaste.Core;

namespace CopyFixPaste.Tests;

public class ProviderParserTests
{
    private static string Chat(string message, string finish = "stop") =>
        $$"""{"choices":[{"index":0,"message":{{message}},"finish_reason":"{{finish}}"}]}""";

    [Fact]
    public void Chat_completion_success_keeps_white_space()
    {
        var r = ProviderParsers.ParseChatCompletion(200, Chat("""{"role":"assistant","content":"  fixed\n"}"""));
        Assert.True(r.IsSuccess);
        Assert.Equal("  fixed\n", r.Text);
    }

    [Theory]
    [InlineData("length", nameof(LlmFailure.Incomplete))]
    [InlineData("content_filter", nameof(LlmFailure.Blocked))]
    [InlineData("tool_calls", nameof(LlmFailure.Incomplete))]
    public void Chat_completion_finish_reasons(string finish, string expected)
    {
        var r = ProviderParsers.ParseChatCompletion(200, Chat("""{"role":"assistant","content":"partial"}""", finish));
        Assert.Equal(Enum.Parse<LlmFailure>(expected), r.Failure);
        Assert.Null(r.Text);
    }

    [Fact]
    public void Chat_completion_without_content_is_empty()
    {
        Assert.Equal(LlmFailure.Empty, ProviderParsers.ParseChatCompletion(200, Chat("""{"role":"assistant","content":null}""")).Failure);
        Assert.Equal(LlmFailure.Empty, ProviderParsers.ParseChatCompletion(200, Chat("""{"role":"assistant","content":"  "}""")).Failure);
    }

    [Fact]
    public void Chat_completion_thoughts_in_their_own_field_are_ignored()
    {
        var r = ProviderParsers.ParseChatCompletion(200,
            Chat("""{"role":"assistant","reasoning_content":"thinking...","reasoning":"more","content":"Fixed."}"""));
        Assert.Equal("Fixed.", r.Text);
    }

    [Theory]
    [InlineData("<think>plan</think>Fixed.", "Fixed.")]
    [InlineData("<think>\nplan\n</think>\n\nFixed.\n", "Fixed.\n")]
    [InlineData("\n<think>plan</think>  Fixed.", "Fixed.")]
    [InlineData("Fixed. <think>not at the start</think>", "Fixed. <think>not at the start</think>")]
    [InlineData("  no thoughts\n", "  no thoughts\n")]
    [InlineData("<think>never closed", "")]
    public void Leading_thoughts_are_removed(string content, string expected)
    {
        Assert.Equal(expected, ProviderParsers.StripLeadingThoughts(content));
    }

    [Theory]
    [InlineData(500, nameof(LlmFailure.ServerError))]
    [InlineData(401, nameof(LlmFailure.Unauthorized))]
    public void Chat_completion_errors_are_categorized(int status, string expected)
    {
        Assert.Equal(Enum.Parse<LlmFailure>(expected), ProviderParsers.ParseChatCompletion(status, """{"error":{"message":"x"}}""").Failure);
    }

    [Fact]
    public void Chat_completion_that_is_not_json_is_invalid()
    {
        Assert.Equal(LlmFailure.InvalidResponse, ProviderParsers.ParseChatCompletion(200, "<html>proxy error</html>").Failure);
    }

    [Fact]
    public void Running_models_are_read_from_ollama_and_openai_lists()
    {
        Assert.Equal(["a:latest", "b"], ProviderParsers.OllamaRunningModels("""{"models":[{"name":"a:latest"},{"name":"b"}]}"""));
        Assert.Equal(["profile"], ProviderParsers.OpenAiRunningModels("""{"object":"list","data":[{"id":"profile","meta":null}]}"""));
        Assert.Equal([], ProviderParsers.OllamaRunningModels("""{"models":[]}"""));
    }

    [Theory]
    [InlineData("""{"error":"not found"}""")]   // another server's answer to /api/ps
    [InlineData("""{"models":"none"}""")]
    [InlineData("<html>404</html>")]
    [InlineData("[]")]
    public void Answer_that_is_not_a_model_list_is_not_mistaken_for_an_empty_one(string body)
    {
        Assert.Null(ProviderParsers.OllamaRunningModels(body));
    }

    [Fact]
    public void Gemini_collects_all_text_parts_in_order_and_skips_thoughts()
    {
        var r = ProviderParsers.ParseGemini(200, """
        {"candidates":[{"content":{"parts":[
            {"text":"thinking...","thought":true},
            {"text":"Hello, "},
            {"text":"world"}]},"finishReason":"STOP"}]}
        """);
        Assert.True(r.IsSuccess);
        Assert.Equal("Hello, world", r.Text);
    }

    [Theory]
    [InlineData("MAX_TOKENS", nameof(LlmFailure.Incomplete))]
    [InlineData("SAFETY", nameof(LlmFailure.Blocked))]
    [InlineData("RECITATION", nameof(LlmFailure.Blocked))]
    [InlineData("OTHER", nameof(LlmFailure.Incomplete))]
    public void Gemini_finish_reasons(string reason, string expected)
    {
        var body = $$"""{"candidates":[{"content":{"parts":[{"text":"partial"}]},"finishReason":"{{reason}}"}]}""";
        var r = ProviderParsers.ParseGemini(200, body);
        Assert.Equal(Enum.Parse<LlmFailure>(expected), r.Failure);
        Assert.Null(r.Text);
    }

    [Fact]
    public void Gemini_blocked_prompt_and_empty_candidates()
    {
        Assert.Equal(LlmFailure.Blocked, ProviderParsers.ParseGemini(200, """{"promptFeedback":{"blockReason":"SAFETY"}}""").Failure);
        Assert.Equal(LlmFailure.Empty, ProviderParsers.ParseGemini(200, """{"candidates":[]}""").Failure);
    }

    [Theory]
    [InlineData(400, """{"error":{"code":400,"status":"INVALID_ARGUMENT","details":[{"reason":"API_KEY_INVALID"}]}}""", nameof(LlmFailure.Unauthorized))]
    [InlineData(403, """{"error":{"code":403,"status":"PERMISSION_DENIED"}}""", nameof(LlmFailure.Unauthorized))]
    [InlineData(404, """{"error":{"code":404,"status":"NOT_FOUND"}}""", nameof(LlmFailure.ModelUnavailable))]
    [InlineData(429, """{"error":{"code":429,"status":"RESOURCE_EXHAUSTED"}}""", nameof(LlmFailure.RateLimited))]
    [InlineData(503, """{"error":{"code":503,"status":"UNAVAILABLE"}}""", nameof(LlmFailure.ServerError))]
    [InlineData(400, """{"error":{"code":400,"status":"INVALID_ARGUMENT"}}""", nameof(LlmFailure.BadRequest))]
    public void Gemini_errors_are_categorized(int status, string body, string expected)
    {
        Assert.Equal(Enum.Parse<LlmFailure>(expected), ProviderParsers.ParseGemini(status, body).Failure);
    }

    [Fact]
    public void Anthropic_concatenates_text_blocks()
    {
        var r = ProviderParsers.ParseAnthropic("end_turn", ["Hello ", "world"]);
        Assert.Equal("Hello world", r.Text);
    }

    [Theory]
    [InlineData("max_tokens", nameof(LlmFailure.Incomplete))]
    [InlineData("refusal", nameof(LlmFailure.Blocked))]
    [InlineData("pause_turn", nameof(LlmFailure.Incomplete))]
    [InlineData(null, nameof(LlmFailure.Incomplete))]
    public void Anthropic_stop_reasons(string? stop, string expected)
    {
        Assert.Equal(Enum.Parse<LlmFailure>(expected), ProviderParsers.ParseAnthropic(stop, ["partial"]).Failure);
    }

    [Fact]
    public void Text_that_looks_like_an_old_error_string_is_still_text()
    {
        var r = ProviderParsers.ParseAnthropic("end_turn", ["[LLM Error: this is my actual text]"]);
        Assert.True(r.IsSuccess);
        Assert.Equal("[LLM Error: this is my actual text]", r.Text);
    }

    [Theory]
    [InlineData("answer\n", "answer")]
    [InlineData("answer\r\n", "answer")]
    [InlineData("answer\n\n", "answer\n")]
    [InlineData("    indented first line\n", "    indented first line")]
    [InlineData("```js\ncode\n```\n", "```js\ncode\n```")]
    [InlineData("Grüße 👋", "Grüße 👋")]
    public void Cli_framing_newline_only_is_removed(string stdout, string expected)
    {
        Assert.Equal(expected, ProviderParsers.StripCliFramingNewline(stdout));
    }
}
