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
        var settings = new Settings { LlmProvider = Providers.Gemini, GeminiModel = "gemini-3.8-flash" };

        var result = await router.ProcessAsync(Text, LevelPrompt, settings, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("Fixed text", result.Text);
        var request = Assert.Single(stub.Requests);

        // The level prompt is the system instruction; the text travels alone, between tags, as the user message.
        using var body = JsonDocument.Parse(request.Body);
        var system = body.RootElement.GetProperty("systemInstruction").GetProperty("parts")[0].GetProperty("text").GetString();
        var content = Assert.Single(body.RootElement.GetProperty("contents").EnumerateArray());
        Assert.Equal(PromptFormat.SystemPrompt(LevelPrompt), system);
        Assert.DoesNotContain(Text, system);
        Assert.Equal("user", content.GetProperty("role").GetString());
        Assert.Equal(PromptFormat.UserMessage(Text), content.GetProperty("parts")[0].GetProperty("text").GetString());

        Assert.Equal(GeminiKey, request.Headers["x-goog-api-key"]);
        Assert.DoesNotContain("key=", request.Uri.Query);
        Assert.DoesNotContain(GeminiKey, request.Uri.ToString());
        Assert.Contains("models/gemini-3.8-flash:generateContent", request.Uri.ToString());
        Assert.DoesNotContain(stub.Requests, r => r.Headers.Values.Any(v => v.Contains(AnthropicKey)) || r.Body.Contains(AnthropicKey));
    }

    [Fact]
    public async Task Claude_sends_only_its_own_key_with_selected_model_and_fallback()
    {
        var stub = new StubHandler(_ => StubHandler.Json(HttpStatusCode.OK, AnthropicOk));
        var anthropic = new AnthropicProvider(new HttpClient(stub), maxRetries: 0);
        var router = new ProviderRouter(BothKeys(), new StubHandler(_ => throw new InvalidOperationException()), anthropic);
        var settings = new Settings { LlmProvider = Providers.Anthropic, AnthropicModel = "claude-haiku-5-5" };

        var result = await router.ProcessAsync(Text, LevelPrompt, settings, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Failure.ToString());
        Assert.Equal("Hello world", result.Text);
        var request = Assert.Single(stub.Requests);

        using var body = JsonDocument.Parse(request.Body);
        var system = SystemText(body.RootElement.GetProperty("system"));
        var message = Assert.Single(body.RootElement.GetProperty("messages").EnumerateArray());
        Assert.Equal(PromptFormat.SystemPrompt(LevelPrompt), system);
        Assert.DoesNotContain(Text, system);
        Assert.Equal("user", message.GetProperty("role").GetString());
        Assert.Equal(PromptFormat.UserMessage(Text), SystemText(message.GetProperty("content")));

        // SDK 13.x sends the API key as a bearer token.
        Assert.Equal("Bearer " + AnthropicKey, request.Headers["authorization"]);
        Assert.Contains("\"claude-haiku-5-5\"", request.Body);
        Assert.Contains("\"fallbacks\":\"default\"", request.Body);
        Assert.Contains("server-side-fallback", request.Headers["anthropic-beta"]);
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

        var result = await provider.ProcessAsync("system", "user", "claude-opus-5-5", AnthropicKey, CancellationToken.None);

        Assert.Equal(Enum.Parse<LlmFailure>(expected), result.Failure);
        Assert.Null(result.Text);
    }

    [Fact]
    public async Task Claude_output_limit_is_not_success()
    {
        var body = AnthropicOk.Replace("\"end_turn\"", "\"max_tokens\"");
        var provider = new AnthropicProvider(new HttpClient(new StubHandler(_ => StubHandler.Json(HttpStatusCode.OK, body))), maxRetries: 0);
        var result = await provider.ProcessAsync("system", "user", "claude-opus-5-5", AnthropicKey, CancellationToken.None);
        Assert.Equal(LlmFailure.Incomplete, result.Failure);
    }

    [Fact]
    public async Task Missing_provider_key_is_not_replaced_by_the_other_providers_key()
    {
        var store = new MemoryCredentialStore();
        store.Set(CredentialIds.Anthropic, AnthropicKey);
        var stub = new StubHandler(_ => StubHandler.Json(HttpStatusCode.OK, GeminiOk));
        var router = new ProviderRouter(store, stub);

        var result = await router.ProcessAsync("text", "prompt", new Settings { LlmProvider = Providers.Gemini }, CancellationToken.None);

        Assert.Equal(LlmFailure.MissingCredential, result.Failure);
        Assert.Empty(stub.Requests);
    }

    [Fact]
    public async Task Tags_that_a_model_repeats_around_its_answer_are_removed()
    {
        var wrapped = GeminiOk.Replace("Fixed text", "<text>\\nFixed text\\n</text>");
        var router = new ProviderRouter(BothKeys(), new StubHandler(_ => StubHandler.Json(HttpStatusCode.OK, wrapped)));

        var result = await router.ProcessAsync(Text, LevelPrompt, new Settings { LlmProvider = Providers.Gemini }, CancellationToken.None);

        Assert.Equal("Fixed text", result.Text);
    }
}
