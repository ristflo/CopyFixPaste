using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using CopyFixPaste.Core;

namespace CopyFixPaste.Services.Llm;

/// <summary>Google Gemini API. The key goes in the x-goog-api-key header, never in the URL.</summary>
internal sealed class GeminiProvider(HttpClient http)
{
    private const string BaseUrl = "https://generativelanguage.googleapis.com/v1beta/";

    /// <summary>Gemini models take up to about a million tokens of input.</summary>
    public const int ContextTokens = 1_048_576;

    /// <summary>Thinking settings a model refused with a 400; they are left out for the rest of the session.</summary>
    private readonly ConcurrentDictionary<(string Model, ThinkingLevel Thinking), bool> _refused = new();

    public async Task<LlmResult> ProcessAsync(string systemPrompt, string userMessage, string model, ThinkingLevel thinking, string apiKey,
        CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ProviderDeadlines.ForThinking(ProviderDeadlines.Rewrite, thinking));

        try
        {
            var config = _refused.ContainsKey((model, thinking)) ? null : ThinkingConfig(model, thinking);
            var (status, body) = await SendAsync(systemPrompt, userMessage, model, config, apiKey, timeout.Token);

            // Which levels a model accepts changes between models; the request without them is what 1.1 sent.
            if (config is not null && status == (int)HttpStatusCode.BadRequest && body.Contains("thinking", StringComparison.OrdinalIgnoreCase))
            {
                Diagnostics.Log("gemini", $"thinking {thinking} refused; retrying without it");
                _refused[(model, thinking)] = true;
                (status, body) = await SendAsync(systemPrompt, userMessage, model, null, apiKey, timeout.Token);
            }

            var result = ProviderParsers.ParseGemini(status, body);
            return result.Failure == LlmFailure.ModelUnavailable ? result with { Detail = model } : result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return LlmResult.Fail(LlmFailure.Timeout);
        }
        catch (HttpRequestException)
        {
            return LlmResult.Fail(LlmFailure.Network);
        }
    }

    private async Task<(int Status, string Body)> SendAsync(string systemPrompt, string userMessage, string model, object? thinkingConfig,
        string apiKey, CancellationToken ct)
    {
        var content = new Dictionary<string, object>
        {
            ["systemInstruction"] = new { parts = new[] { new { text = systemPrompt } } },
            ["contents"] = new[] { new { role = "user", parts = new[] { new { text = userMessage } } } },
        };
        if (thinkingConfig is not null) content["generationConfig"] = new { thinkingConfig };

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}{ModelPath(model)}:generateContent")
        {
            Content = JsonContent.Create(content),
        };
        request.Headers.Add("x-goog-api-key", apiKey);

        using var response = await http.SendAsync(request, ct);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(ct));
    }

    /// <summary>
    /// generationConfig.thinkingConfig for a level, or null for Default (the model's own choice, as in 1.1).
    /// Gemini 3 and later take "thinkingLevel"; "minimal" is their least thinking, since they can't switch it off.
    /// Gemini 2.5 takes "thinkingBudget" in tokens, where 0 switches thinking off (2.5 Pro refuses that, and the
    /// request is then sent without it).
    /// </summary>
    public static object? ThinkingConfig(string model, ThinkingLevel thinking)
    {
        if (thinking == ThinkingLevel.Default) return null;
        if (IsGemini2(model))
        {
            return new
            {
                thinkingBudget = thinking switch
                {
                    ThinkingLevel.Off => 0,
                    ThinkingLevel.Low => 1024,
                    ThinkingLevel.Medium => 8192,
                    _ => 24576,
                },
            };
        }
        return new { thinkingLevel = thinking == ThinkingLevel.Off ? "minimal" : thinking.ToString().ToLowerInvariant() };
    }

    private static bool IsGemini2(string model)
    {
        var m = model.Trim();
        if (m.StartsWith("models/", StringComparison.Ordinal)) m = m["models/".Length..];
        return m.StartsWith("gemini-2", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<ConnectionCheckResult> CheckAsync(string model, string apiKey, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ProviderDeadlines.Check);

        using var request = new HttpRequestMessage(HttpMethod.Get, $"{BaseUrl}{ModelPath(model)}");
        request.Headers.Add("x-goog-api-key", apiKey);
        try
        {
            using var response = await http.SendAsync(request, timeout.Token);
            if (response.IsSuccessStatusCode) return new(true, $"The key works and '{model}' is available.");
            var body = await response.Content.ReadAsStringAsync(timeout.Token);
            return ProviderRouter.CheckFrom(ProviderParsers.ParseGoogleError((int)response.StatusCode, body), model);
        }
        catch (HttpRequestException)
        {
            return new(false, "Can't reach the Gemini API.");
        }
    }

    public static string ModelPath(string model)
    {
        var m = model.Trim();
        if (m.StartsWith("models/", StringComparison.Ordinal)) m = m["models/".Length..];
        return "models/" + Uri.EscapeDataString(m);
    }
}
