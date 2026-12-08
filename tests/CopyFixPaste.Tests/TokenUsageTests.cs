using System.Net;
using CopyFixPaste.Configuration;
using CopyFixPaste.Core;
using CopyFixPaste.Services.Llm;

namespace CopyFixPaste.Tests;

/// <summary>The token counts the providers report reach the result, for the statistics.</summary>
public class TokenUsageTests
{
    private static RewriteRequest Request(string provider, string model) =>
        new("text", "prompt", new RewriteSetup(provider, model, ThinkingLevel.Default));

    [Fact]
    public void Chat_completion_usage_is_read()
    {
        const string body = """
        {"choices":[{"message":{"content":"Fixed"},"finish_reason":"stop"}],"usage":{"prompt_tokens":120,"completion_tokens":30,"total_tokens":150}}
        """;

        var result = ProviderParsers.ParseChatCompletion(200, body);

        Assert.True(result.IsSuccess);
        Assert.Equal(new TokenUsage(120, 30), result.Usage);
    }

    [Theory]
    [InlineData("""{"choices":[{"message":{"content":"Fixed"},"finish_reason":"stop"}]}""")]
    [InlineData("""{"choices":[{"message":{"content":"Fixed"},"finish_reason":"stop"}],"usage":{"prompt_tokens":"many"}}""")]
    [InlineData("""{"choices":[{"message":{"content":"Fixed"},"finish_reason":"stop"}],"usage":{"prompt_tokens":-1,"completion_tokens":3}}""")]
    public void Missing_or_odd_chat_usage_is_none(string body) => Assert.Null(ProviderParsers.ParseChatCompletion(200, body).Usage);

    [Fact]
    public void A_failed_chat_completion_carries_no_usage()
    {
        const string body = """{"choices":[{"message":{"content":"Fi"},"finish_reason":"length"}],"usage":{"prompt_tokens":5,"completion_tokens":9}}""";
        var result = ProviderParsers.ParseChatCompletion(200, body);

        Assert.Equal(LlmFailure.Incomplete, result.Failure);
        Assert.Null(result.Usage);
    }

    [Fact]
    public void Gemini_usage_counts_thoughts_as_output()
    {
        const string body = """
        {"candidates":[{"content":{"parts":[{"text":"Fixed"}]},"finishReason":"STOP"}],
         "usageMetadata":{"promptTokenCount":200,"candidatesTokenCount":40,"thoughtsTokenCount":60,"totalTokenCount":300}}
        """;

        Assert.Equal(new TokenUsage(200, 100), ProviderParsers.ParseGemini(200, body).Usage);
    }

    [Fact]
    public void Gemini_usage_without_thinking_is_the_candidates()
    {
        const string body = """
        {"candidates":[{"content":{"parts":[{"text":"Fixed"}]},"finishReason":"STOP"}],
         "usageMetadata":{"promptTokenCount":200,"candidatesTokenCount":40,"totalTokenCount":240}}
        """;

        Assert.Equal(new TokenUsage(200, 40), ProviderParsers.ParseGemini(200, body).Usage);
    }

    [Fact]
    public void Anthropic_usage_is_kept_only_on_success()
    {
        var usage = new TokenUsage(10, 20);
        Assert.Equal(usage, ProviderParsers.ParseAnthropic("end_turn", ["Hi"], usage).Usage);
        Assert.Null(ProviderParsers.ParseAnthropic("max_tokens", ["Hi"], usage).Usage);
    }

    [Fact]
    public async Task The_router_keeps_the_usage_after_unwrapping_the_answer()
    {
        const string body = """
        {"candidates":[{"content":{"parts":[{"text":"<text>\nFixed\n</text>"}]},"finishReason":"STOP"}],
         "usageMetadata":{"promptTokenCount":7,"candidatesTokenCount":3}}
        """;
        var keys = new MemoryCredentialStore();
        keys.Set(CredentialIds.Gemini, "AIza-test");
        var router = new ProviderRouter(keys, new StubHandler(_ => StubHandler.Json(HttpStatusCode.OK, body)));

        var result = await router.ProcessAsync(Request(ProviderIds.Gemini, "gemini-3.8-flash"), new ProviderSettings(), CancellationToken.None);

        Assert.Equal("Fixed", result.Text);
        Assert.Equal(new TokenUsage(7, 3), result.Usage);
    }

    [Fact]
    public async Task The_Claude_API_reports_its_usage()
    {
        const string body = """
        {"id":"msg_1","type":"message","role":"assistant","model":"claude-haiku-5-5","content":[{"type":"text","text":"Fixed"}],
         "stop_reason":"end_turn","stop_sequence":null,"usage":{"input_tokens":123,"output_tokens":45}}
        """;
        var provider = new AnthropicProvider(new HttpClient(new StubHandler(_ => StubHandler.Json(HttpStatusCode.OK, body))), maxRetries: 0);

        var result = await provider.ProcessAsync("system", "user", "claude-haiku-5-5", ThinkingLevel.Default, "sk-ant-test", CancellationToken.None);

        Assert.Equal(new TokenUsage(123, 45), result.Usage);
    }
}
