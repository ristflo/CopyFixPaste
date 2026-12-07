using System.Net.Http.Json;
using CopyFixPaste.Core;

namespace CopyFixPaste.Services.Llm;

/// <summary>Google Gemini API. The key goes in the x-goog-api-key header, never in the URL.</summary>
internal sealed class GeminiProvider(HttpClient http)
{
    private const string BaseUrl = "https://generativelanguage.googleapis.com/v1beta/";

    public async Task<LlmResult> ProcessAsync(string systemPrompt, string userMessage, string model, string apiKey, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ProviderDeadlines.Rewrite);

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}{ModelPath(model)}:generateContent")
        {
            Content = JsonContent.Create(new
            {
                systemInstruction = new { parts = new[] { new { text = systemPrompt } } },
                contents = new[] { new { role = "user", parts = new[] { new { text = userMessage } } } },
            }),
        };
        request.Headers.Add("x-goog-api-key", apiKey);

        try
        {
            using var response = await http.SendAsync(request, timeout.Token);
            var body = await response.Content.ReadAsStringAsync(timeout.Token);
            var result = ProviderParsers.ParseGemini((int)response.StatusCode, body);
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
