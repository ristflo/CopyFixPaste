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
    [InlineData(429, """{"error":null}""", nameof(LlmFailure.RateLimited))]
    [InlineData(404, """{"error":{"status":12,"details":[null]}}""", nameof(LlmFailure.ModelUnavailable))]
    [InlineData(503, "[]", nameof(LlmFailure.ServerError))]
    [InlineData(503, "Service unavailable", nameof(LlmFailure.ServerError))]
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

    [Theory]
    [InlineData("""{"error":{"status":"\uD800"}}""")]
    [InlineData("""{"error":{"status":"UNAUTHENTICATED","details":[{"reason":"\uD800"}]}}""")]
    public void A_google_error_with_an_invalid_string_falls_back_to_the_status_code(string body)
    {
        Assert.Equal(LlmFailure.RateLimited, ProviderParsers.ParseGoogleError(429, body).Failure);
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

    // ---------------- Signs that the model saw only part of the text ----------------

    private const string Ok = """{"role":"assistant","content":"fixed"}""";

    [Theory]
    [InlineData("""{"truncated":true,"choices":[{"message":{"role":"assistant","content":"x"},"finish_reason":"stop"}]}""")]
    [InlineData("""{"choices":[{"message":{"role":"assistant","content":"x"},"finish_reason":"stop","truncated":true}]}""")]
    [InlineData("""{"done_reason":"length","choices":[{"message":{"role":"assistant","content":"x"},"finish_reason":"stop"}]}""")]
    public void Chat_completion_that_was_cut_is_incomplete(string body)
    {
        var r = ProviderParsers.ParseChatCompletion(200, body);
        Assert.Equal(LlmFailure.Incomplete, r.Failure);
        Assert.Equal("Incomplete response (the model saw only part of the text). Nothing was changed.", r.UserMessage);
    }

    [Theory]
    [InlineData(6000, 999, true)]   // below a sixth of the characters
    [InlineData(6000, 1000, false)]
    [InlineData(3000, 10, false)]   // too short a text to judge
    public void A_prompt_much_smaller_than_the_text_means_the_server_cut_it(int characters, int promptTokens, bool cut)
    {
        var body = Chat(Ok).TrimEnd('}') + ",\"usage\":{\"prompt_tokens\":" + promptTokens + ",\"completion_tokens\":5}}";
        var r = ProviderParsers.ParseChatCompletion(200, body, characters);
        Assert.Equal(cut ? LlmFailure.Incomplete : LlmFailure.None, r.Failure);
    }

    [Theory]
    [InlineData("\"prompt_tokens\":10,\"completion_tokens\":5,\"prompt_tokens_details\":{\"cached_tokens\":5000}", "")]
    [InlineData("\"prompt_tokens\":10,\"completion_tokens\":5", ",\"timings\":{\"cache_n\":5000,\"prompt_n\":10}")]
    public void Tokens_taken_from_the_cache_count_as_prompt(string usage, string timings)
    {
        var body = Chat(Ok).TrimEnd('}') + ",\"usage\":{" + usage + "}" + timings + "}";

        var r = ProviderParsers.ParseChatCompletion(200, body, inputCharacters: 18_000);

        Assert.True(r.IsSuccess, r.Failure.ToString());
    }

    [Theory]
    [InlineData(2000, 1800, false, false)] // llama.cpp and vLLM: the cached tokens are among the 2,000
    [InlineData(3800, 1800, false, true)]
    [InlineData(2000, 1800, true, true)]   // Ollama: they come on top
    public void Cached_tokens_are_not_counted_twice_against_the_context(int promptTokens, int cached, bool cacheIsExtra, bool cut)
    {
        var body = Chat(Ok).TrimEnd('}') + ",\"usage\":{\"prompt_tokens\":" + promptTokens + ",\"completion_tokens\":10," +
                   "\"prompt_tokens_details\":{\"cached_tokens\":" + cached + "}}}";

        var r = ProviderParsers.ParseChatCompletion(200, body, inputCharacters: 6000, contextTokens: 4096, cacheIsExtra);

        Assert.Equal(cut ? LlmFailure.Incomplete : LlmFailure.None, r.Failure);
    }

    [Theory]
    [InlineData(3891, true)]  // 95 % of 4,096
    [InlineData(3687, true)]  // 90 %
    [InlineData(2000, false)]
    public void A_prompt_that_filled_the_context_was_cut(int promptTokens, bool cut)
    {
        var body = Chat(Ok).TrimEnd('}') + ",\"usage\":{\"prompt_tokens\":" + promptTokens + ",\"completion_tokens\":5}}";

        var r = ProviderParsers.ParseChatCompletion(200, body, inputCharacters: 6000, contextTokens: 4096);

        Assert.Equal(cut ? LlmFailure.Incomplete : LlmFailure.None, r.Failure);
    }

    [Theory]
    [InlineData("""{"error":{"message":"the request exceeds the available context size, try increasing it"}}""", true)]
    [InlineData("""{"error":{"message":"input is too long for the context"}}""", true)]
    [InlineData("""{"object":"error","message":"This model's maximum context length is 4096 tokens. However, you requested 9000 tokens."}""", true)]
    [InlineData("""{"object":"error","message":"The prompt (total length 9000) is longer than the maximum model length of 4096."}""", true)]
    [InlineData("""{"error":{"message":"invalid model"}}""", false)]
    public void Context_overflow_errors_are_recognised(string body, bool exceeds)
    {
        Assert.Equal(exceeds, ProviderParsers.ExceedsContext(body));
    }

    [Fact]
    public void Context_sizes_are_read_where_each_server_reports_them()
    {
        Assert.Equal(8192, ProviderParsers.OllamaContextLength(
            """{"models":[{"name":"a:latest","model":"a:latest","context_length":4096},{"name":"b:latest","model":"b:latest","context_length":8192}]}""",
            "b:latest"));
        Assert.Null(ProviderParsers.OllamaContextLength("""{"models":[{"name":"a:latest","model":"a:latest"}]}""", "a:latest"));
        Assert.Equal(40960, ProviderParsers.OllamaShowContextLength(
            """{"model_info":{"general.architecture":"qwen3","qwen3.context_length":40960}}"""));
        Assert.Equal(32768, ProviderParsers.OpenAiMaxModelLength("""{"data":[{"id":"q","max_model_len":32768}]}""", "q"));
        Assert.Equal(4096, ProviderParsers.LlamaCppContextLength("""{"default_generation_settings":{"n_ctx":4096}}"""));
        Assert.Null(ProviderParsers.LlamaCppContextLength("not json"));
        Assert.Equal(8192, ProviderParsers.OllamaShowNumCtx("""{"parameters":"stop \"<|im_end|>\"\nnum_ctx                        8192"}"""));
        Assert.Null(ProviderParsers.OllamaShowNumCtx("""{"parameters":"temperature 0.7"}"""));
        Assert.Equal(4096, ProviderParsers.OllamaLoadedContext("""{"model_info":{"llama.context_length":131072}}"""));
        Assert.Equal(2048, ProviderParsers.OllamaLoadedContext("""{"parameters":"num_ctx 8192","model_info":{"llama.context_length":2048}}"""));
        Assert.Null(ProviderParsers.OllamaLoadedContext("""{"error":"model not found"}"""));
    }
}
