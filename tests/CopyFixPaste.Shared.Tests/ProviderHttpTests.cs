using System.Net;
using System.Text.Json;
using CopyFixPaste.Configuration;
using CopyFixPaste.Core;
using CopyFixPaste.Services.Llm;

namespace CopyFixPaste.Tests;

public class ProviderHttpTests
{
    private const string AnthropicKey = "sk-ant-test-ANTHROPIC";
    private const string GeminiKey = "AIza-test-GEMINI";
    private const string LevelPrompt = "Fix the grammar.";
    private const string Text = "can you tell me what time it is?";

    private static MemoryCredentialStore BothKeys()
    {
        var store = new MemoryCredentialStore();
        store.Set(CredentialIds.Anthropic, AnthropicKey);
        store.Set(CredentialIds.Gemini, GeminiKey);
        return store;
    }

    private static ProviderSettings Providers(string defaultProvider) => new() { Default = defaultProvider };

    private static RewriteRequest Request(string provider, string model, ThinkingLevel thinking = ThinkingLevel.Default,
        string text = Text, string prompt = LevelPrompt) => new(text, prompt, new RewriteSetup(provider, model, thinking));

    private const string GeminiOk = """{"candidates":[{"content":{"parts":[{"text":"Fixed text"}]},"finishReason":"STOP"}]}""";

    private const string AnthropicOk = """
    {"id":"msg_1","type":"message","role":"assistant","model":"claude-opus-5-5",
     "content":[{"type":"thinking","thinking":"","signature":"sig"},{"type":"text","text":"Hello "},{"type":"text","text":"world"}],
     "stop_reason":"end_turn","stop_sequence":null,"usage":{"input_tokens":1,"output_tokens":2}}
    """;

    [Fact]
    public async Task Gemini_sends_only_its_own_key_in_a_header()
    {
        var stub = new StubHandler(_ => StubHandler.Json(HttpStatusCode.OK, GeminiOk));
        var router = new ProviderRouter(BothKeys(), stub);
        var result = await router.ProcessAsync(Request(ProviderIds.Gemini, "gemini-3.8-flash"), Providers(ProviderIds.Gemini),
            CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("Fixed text", result.Text);
        var request = Assert.Single(stub.Requests);

        // The level prompt is the system instruction; the text travels alone, between tags, as the user message.
        using var body = JsonDocument.Parse(request.Body);
        var system = body.RootElement.GetProperty("systemInstruction").GetProperty("parts")[0].GetProperty("text").GetString();
        var content = Assert.Single(body.RootElement.GetProperty("contents").EnumerateArray());
        Assert.Equal(PromptFormat.For(LevelPrompt, Text).SystemPrompt, system);
        Assert.DoesNotContain(Text, system);
        Assert.Equal("user", content.GetProperty("role").GetString());
        Assert.Equal(PromptFormat.For(LevelPrompt, Text).UserMessage, content.GetProperty("parts")[0].GetProperty("text").GetString());

        Assert.Equal(GeminiKey, request.Headers["x-goog-api-key"]);
        Assert.DoesNotContain("key=", request.Uri.Query);
        Assert.DoesNotContain(GeminiKey, request.Uri.ToString());
        Assert.Contains("models/gemini-3.8-flash:generateContent", request.Uri.ToString());
        Assert.DoesNotContain(stub.Requests, r => r.Headers.Values.Any(v => v.Contains(AnthropicKey)) || r.Body.Contains(AnthropicKey));
    }

    [Fact]
    public async Task Tags_of_the_text_itself_survive_an_unchanged_answer()
    {
        const string Xml = "<text>sample</text>";
        var stub = new StubHandler(_ => StubHandler.Json(HttpStatusCode.OK, GeminiOk.Replace("Fixed text", Xml)));
        var router = new ProviderRouter(BothKeys(), stub);

        var result = await router.ProcessAsync(Request(ProviderIds.Gemini, "gemini-3.8-flash", text: Xml), Providers(ProviderIds.Gemini),
            CancellationToken.None);

        Assert.Equal(Xml, result.Text);
    }

    [Fact]
    public async Task Claude_sends_only_its_own_key_with_selected_model_and_fallback()
    {
        var stub = new StubHandler(_ => StubHandler.Json(HttpStatusCode.OK, AnthropicOk));
        var anthropic = new AnthropicProvider(new HttpClient(stub), maxRetries: 0);
        var router = new ProviderRouter(BothKeys(), new StubHandler(_ => throw new InvalidOperationException()), anthropic);
        var result = await router.ProcessAsync(Request(ProviderIds.Anthropic, "claude-opus-5-5"), Providers(ProviderIds.Anthropic),
            CancellationToken.None);

        Assert.True(result.IsSuccess, result.Failure.ToString());
        Assert.Equal("Hello world", result.Text);
        var request = Assert.Single(stub.Requests);

        using var body = JsonDocument.Parse(request.Body);
        var system = SystemText(body.RootElement.GetProperty("system"));
        var message = Assert.Single(body.RootElement.GetProperty("messages").EnumerateArray());
        Assert.Equal(PromptFormat.For(LevelPrompt, Text).SystemPrompt, system);
        Assert.DoesNotContain(Text, system);
        Assert.Equal("user", message.GetProperty("role").GetString());
        Assert.Equal(PromptFormat.For(LevelPrompt, Text).UserMessage, SystemText(message.GetProperty("content")));

        // SDK 13.x sends the API key as a bearer token.
        Assert.Equal("Bearer " + AnthropicKey, request.Headers["authorization"]);
        Assert.Contains("\"claude-opus-5-5\"", request.Body);
        Assert.Contains("\"fallbacks\":\"default\"", request.Body);
        Assert.Contains("server-side-fallback", request.Headers["anthropic-beta"]);
        Assert.False(body.RootElement.TryGetProperty("thinking", out _)); // Default sends what 1.1 sent
        Assert.False(body.RootElement.TryGetProperty("output_config", out _));
        Assert.DoesNotContain(stub.Requests, r => r.Headers.Values.Any(v => v.Contains(GeminiKey)) || r.Body.Contains(GeminiKey));
    }

    /// <summary>The Messages API accepts a string or a list of text blocks for these fields.</summary>
    private static string SystemText(JsonElement value) => value.ValueKind == JsonValueKind.String
        ? value.GetString()!
        : string.Concat(value.EnumerateArray().Select(block => block.GetProperty("text").GetString()));

    [Theory]
    [InlineData(HttpStatusCode.NotFound, """{"type":"error","error":{"type":"not_found_error","message":"model: x"}}""", nameof(LlmFailure.ModelUnavailable))]
    [InlineData(HttpStatusCode.Unauthorized, """{"type":"error","error":{"type":"authentication_error","message":"invalid x-api-key"}}""", nameof(LlmFailure.Unauthorized))]
    [InlineData((HttpStatusCode)429, """{"type":"error","error":{"type":"rate_limit_error","message":"slow down"}}""", nameof(LlmFailure.RateLimited))]
    public async Task Claude_errors_are_categorized(HttpStatusCode status, string body, string expected)
    {
        var stub = new StubHandler(_ => StubHandler.Json(status, body));
        var provider = new AnthropicProvider(new HttpClient(stub), maxRetries: 0);

        var result = await provider.ProcessAsync("system", "user", "claude-opus-5-5", ThinkingLevel.Default, AnthropicKey, CancellationToken.None);

        Assert.Equal(Enum.Parse<LlmFailure>(expected), result.Failure);
        Assert.Null(result.Text);
    }

    [Fact]
    public async Task Claude_output_limit_is_not_success()
    {
        var body = AnthropicOk.Replace("\"end_turn\"", "\"max_tokens\"");
        var provider = new AnthropicProvider(new HttpClient(new StubHandler(_ => StubHandler.Json(HttpStatusCode.OK, body))), maxRetries: 0);
        var result = await provider.ProcessAsync("system", "user", "claude-opus-5-5", ThinkingLevel.Default, AnthropicKey, CancellationToken.None);
        Assert.Equal(LlmFailure.Incomplete, result.Failure);
    }

    [Fact]
    public async Task Missing_provider_key_is_not_replaced_by_the_other_providers_key()
    {
        var store = new MemoryCredentialStore();
        store.Set(CredentialIds.Anthropic, AnthropicKey);
        var stub = new StubHandler(_ => StubHandler.Json(HttpStatusCode.OK, GeminiOk));
        var router = new ProviderRouter(store, stub);

        var result = await router.ProcessAsync(Request(ProviderIds.Gemini, "gemini-3.8-flash", text: "text", prompt: "prompt"),
            Providers(ProviderIds.Gemini), CancellationToken.None);

        Assert.Equal(LlmFailure.MissingCredential, result.Failure);
        Assert.Empty(stub.Requests);
    }

    [Fact]
    public async Task Tags_that_a_model_repeats_around_its_answer_are_removed()
    {
        var wrapped = GeminiOk.Replace("Fixed text", "<text>\\nFixed text\\n</text>");
        var router = new ProviderRouter(BothKeys(), new StubHandler(_ => StubHandler.Json(HttpStatusCode.OK, wrapped)));

        var result = await router.ProcessAsync(Request(ProviderIds.Gemini, "gemini-3.8-flash"), Providers(ProviderIds.Gemini),
            CancellationToken.None);

        Assert.Equal("Fixed text", result.Text);
    }

    [Fact]
    public async Task Embedded_nul_in_the_answer_is_invalid_clipboard_text()
    {
        var body = GeminiOk.Replace("Fixed text", "first\\u0000last", StringComparison.Ordinal);
        var router = new ProviderRouter(BothKeys(), new StubHandler(_ => StubHandler.Json(HttpStatusCode.OK, body)));
        var result = await router.ProcessAsync(Request(ProviderIds.Gemini, "gemini-3.8-flash"), Providers(ProviderIds.Gemini),
            CancellationToken.None);
        Assert.Equal(LlmFailure.InvalidResponse, result.Failure);
        Assert.Null(result.Text);
    }

    // ---------------- Thinking ----------------

    private static JsonElement? GeminiThinking(RecordedRequest request)
    {
        using var body = JsonDocument.Parse(request.Body);
        return body.RootElement.TryGetProperty("generationConfig", out var config)
            ? config.GetProperty("thinkingConfig").Clone()
            : null;
    }

    [Theory]
    [InlineData("gemini-3.8-flash", nameof(ThinkingLevel.Low), """{"thinkingLevel":"low"}""")]
    [InlineData("gemini-3.8-flash", nameof(ThinkingLevel.High), """{"thinkingLevel":"high"}""")]
    [InlineData("gemini-3.8-flash", nameof(ThinkingLevel.Off), """{"thinkingLevel":"low"}""")]
    [InlineData("models/gemini-3.8-flash", nameof(ThinkingLevel.Off), """{"thinkingLevel":"low"}""")]
    [InlineData("gemini-3.1-pro-preview", nameof(ThinkingLevel.Off), """{"thinkingLevel":"low"}""")]
    [InlineData("gemini-4-hydrogen", nameof(ThinkingLevel.Off), """{"thinkingLevel":"low"}""")]
    [InlineData("gemini-3.6-flash", nameof(ThinkingLevel.Off), """{"thinkingLevel":"minimal"}""")]
    [InlineData("gemini-2.5-flash", nameof(ThinkingLevel.Off), """{"thinkingBudget":0}""")]
    [InlineData("models/gemini-2.5-pro", nameof(ThinkingLevel.Medium), """{"thinkingBudget":8192}""")]
    public async Task Gemini_thinking_levels_become_thinking_config(string model, string level, string expected)
    {
        var thinking = Enum.Parse<ThinkingLevel>(level);
        var stub = new StubHandler(_ => StubHandler.Json(HttpStatusCode.OK, GeminiOk));
        var router = new ProviderRouter(BothKeys(), stub);

        await router.ProcessAsync(Request(ProviderIds.Gemini, model, thinking), Providers(ProviderIds.Gemini), CancellationToken.None);

        Assert.Equal(expected, GeminiThinking(Assert.Single(stub.Requests))!.Value.GetRawText());
    }

    [Fact]
    public async Task Gemini_default_sends_no_thinking_config()
    {
        var stub = new StubHandler(_ => StubHandler.Json(HttpStatusCode.OK, GeminiOk));
        var router = new ProviderRouter(BothKeys(), stub);

        await router.ProcessAsync(Request(ProviderIds.Gemini, "gemini-3.8-flash"), Providers(ProviderIds.Gemini), CancellationToken.None);

        Assert.Null(GeminiThinking(Assert.Single(stub.Requests)));
    }

    [Fact]
    public async Task Gemini_retries_once_without_a_refused_thinking_level_and_remembers_it()
    {
        var stub = new StubHandler(request => request.Content!.ReadAsStringAsync().GetAwaiter().GetResult().Contains("thinkingConfig")
            ? StubHandler.Json(HttpStatusCode.BadRequest,
                """{"error":{"code":400,"message":"Thinking level minimal is not supported for this model.","status":"INVALID_ARGUMENT"}}""")
            : StubHandler.Json(HttpStatusCode.OK, GeminiOk));
        var router = new ProviderRouter(BothKeys(), stub);
        var request = Request(ProviderIds.Gemini, "gemini-4-pro", ThinkingLevel.Off);

        var first = await router.ProcessAsync(request, Providers(ProviderIds.Gemini), CancellationToken.None);
        var second = await router.ProcessAsync(request, Providers(ProviderIds.Gemini), CancellationToken.None);

        Assert.True(first.IsSuccess);
        Assert.True(second.IsSuccess);
        Assert.Equal([true, false, false], stub.Requests.Select(r => GeminiThinking(r) is not null));
    }

    /// <param name="respond">The answer to a request body, or null for a success.</param>
    private static (AnthropicProvider Provider, StubHandler Stub) Claude(Func<string, HttpResponseMessage?>? respond = null)
    {
        var stub = new StubHandler(request =>
            respond?.Invoke(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult()) ?? StubHandler.Json(HttpStatusCode.OK, AnthropicOk));
        return (new AnthropicProvider(new HttpClient(stub), maxRetries: 0), stub);
    }

    private static (string? Thinking, string? Effort) ThinkingOf(RecordedRequest request)
    {
        using var body = JsonDocument.Parse(request.Body);
        var root = body.RootElement;
        string? thinking = root.TryGetProperty("thinking", out var t) ? t.GetProperty("type").GetString() : null;
        string? effort = root.TryGetProperty("output_config", out var o) && o.TryGetProperty("effort", out var e) ? e.GetString() : null;
        return (thinking, effort);
    }

    [Theory]
    [InlineData(nameof(ThinkingLevel.Low), "low")]
    [InlineData(nameof(ThinkingLevel.Medium), "medium")]
    [InlineData(nameof(ThinkingLevel.High), "high")]
    public async Task Claude_thinking_levels_send_adaptive_thinking_with_that_effort(string level, string effort)
    {
        var thinking = Enum.Parse<ThinkingLevel>(level);
        var (provider, stub) = Claude();

        var result = await provider.ProcessAsync("system", "user", "claude-opus-5-5", thinking, AnthropicKey, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Failure.ToString());
        Assert.Equal(("adaptive", effort), ThinkingOf(Assert.Single(stub.Requests)));
    }

    [Fact]
    public async Task Claude_thinking_off_sends_disabled_where_the_model_takes_it()
    {
        var (provider, stub) = Claude();

        await provider.ProcessAsync("system", "user", "claude-haiku-5-5", ThinkingLevel.Off, AnthropicKey, CancellationToken.None);

        Assert.Equal(("disabled", "low"), ThinkingOf(Assert.Single(stub.Requests)));
    }

    [Fact]
    public async Task Claude_sonnet_thinking_off_is_between_tools()
    {
        var (provider, stub) = Claude();

        await provider.ProcessAsync("system", "user", "claude-sonnet-5-5", ThinkingLevel.Off, AnthropicKey, CancellationToken.None);

        Assert.Equal(("between_tools", "low"), ThinkingOf(Assert.Single(stub.Requests)));
    }

    [Theory]
    [InlineData("claude-opus-5-5")]
    [InlineData("claude-fable-5-2")]
    public async Task Claude_thinking_off_on_models_that_refuse_disabled_is_one_low_effort_request(string model)
    {
        var (provider, stub) = Claude();

        var result = await provider.ProcessAsync("system", "user", model, ThinkingLevel.Off, AnthropicKey, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Failure.ToString());
        Assert.Equal((null, "low"), ThinkingOf(Assert.Single(stub.Requests)));
    }

    [Fact]
    public async Task Claude_haiku_5_5_requests_carry_no_fallback_and_no_beta()
    {
        var (provider, stub) = Claude();

        await provider.ProcessAsync("system", "user", "claude-haiku-5-5", ThinkingLevel.Default, AnthropicKey, CancellationToken.None);

        var request = Assert.Single(stub.Requests);
        Assert.DoesNotContain("fallbacks", request.Body, StringComparison.Ordinal);
        Assert.False(request.Headers.TryGetValue("anthropic-beta", out var beta) && beta.Contains("server-side-fallback", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Claude_thinking_off_falls_back_to_low_effort_when_refused_and_remembers_it()
    {
        const string refused = """{"type":"error","error":{"type":"invalid_request_error","message":"thinking.type.disabled is not supported for this model"}}""";
        var (provider, stub) = Claude(body => body.Contains("\"disabled\"") ? StubHandler.Json(HttpStatusCode.BadRequest, refused) : null);

        var first = await provider.ProcessAsync("system", "user", "claude-opus-5", ThinkingLevel.Off, AnthropicKey, CancellationToken.None);
        var second = await provider.ProcessAsync("system", "user", "claude-opus-5", ThinkingLevel.Off, AnthropicKey, CancellationToken.None);

        Assert.True(first.IsSuccess, first.Failure.ToString());
        Assert.True(second.IsSuccess);
        Assert.Equal([("disabled", "low"), (null, "low"), (null, "low")], stub.Requests.Select(ThinkingOf));
    }

    [Fact]
    public async Task Claude_thinking_off_ends_with_the_plain_request()
    {
        const string refused = """{"type":"error","error":{"type":"invalid_request_error","message":"effort is not supported for this model"}}""";
        var (provider, stub) = Claude(body => body.Contains("output_config") ? StubHandler.Json(HttpStatusCode.BadRequest, refused) : null);

        var result = await provider.ProcessAsync("system", "user", "claude-opus-5", ThinkingLevel.Off, AnthropicKey, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Failure.ToString());
        Assert.Equal([("disabled", "low"), (null, "low"), (null, null)], stub.Requests.Select(ThinkingOf));
    }

    [Fact]
    public async Task Claude_errors_that_are_not_about_thinking_are_not_retried()
    {
        const string other = """{"type":"error","error":{"type":"invalid_request_error","message":"messages: text content blocks must be non-empty"}}""";
        var (provider, stub) = Claude(_ => StubHandler.Json(HttpStatusCode.BadRequest, other));

        var result = await provider.ProcessAsync("system", "user", "claude-opus-5-5", ThinkingLevel.Off, AnthropicKey, CancellationToken.None);

        Assert.Equal(LlmFailure.BadRequest, result.Failure);
        Assert.Single(stub.Requests);
    }

    // ---------------- Context limits ----------------

    [Theory]
    [InlineData(ProviderIds.Anthropic, "claude-opus-5-5", 1_000_000, null, AnthropicProvider.MaxOutputTokens)]
    [InlineData(ProviderIds.Anthropic, "claude-haiku-4-5", 200_000, null, AnthropicProvider.MaxOutputTokens)]
    [InlineData(ProviderIds.ClaudeCli, "claude-haiku-5-5", 1_000_000, null, ClaudeCliProvider.MaxOutputTokens)]
    [InlineData(ProviderIds.ClaudeCli, "", 200_000, null, ClaudeCliProvider.MaxOutputTokens)]
    [InlineData(ProviderIds.Gemini, "gemini-3.8-flash", GeminiProvider.ContextTokens, null, null)]
    [InlineData(ProviderIds.AntigravityCli, "", null, AntigravityCliProvider.MaxPromptLength - 2, null)] // the quotes around the prompt
    public async Task Api_and_cli_limits_are_known_without_asking(string provider, string model, int? tokens, int? characters, int? output)
    {
        var stub = new StubHandler(_ => throw new InvalidOperationException("no request expected"));
        var router = new ProviderRouter(BothKeys(), stub);

        var limit = await router.GetContextLimitAsync(Request(provider, model), Providers(provider), CancellationToken.None);

        Assert.Equal((tokens, characters, output), (limit!.Tokens, limit.Characters, limit.MaxOutputTokens));
        Assert.Empty(stub.Requests);
    }
}
