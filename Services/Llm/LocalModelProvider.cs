using System.Net;
using System.Net.Http.Json;
using CopyFixPaste.Core;

namespace CopyFixPaste.Services.Llm;

/// <summary>
/// A model served by Ollama, llama.cpp or vLLM. Uses whichever model the server has running and never
/// loads, unloads or switches one: it lists the running models and sends one OpenAI-compatible chat
/// request, with no keep-alive value and no load options, so the server's own settings stay in force.
/// </summary>
internal sealed class LocalModelProvider(HttpClient http)
{
    private enum ServerKind { Ollama, OpenAiCompatible }

    private sealed record RunningModels(ServerKind Kind, IReadOnlyList<string> Ids);

    public async Task<LlmResult> ProcessAsync(string systemPrompt, string userMessage, string serverUrl, string? preferredModel,
        CancellationToken ct)
    {
        if (!TryGetRoot(serverUrl, out var root)) return LlmResult.Fail(LlmFailure.NotConfigured, "invalid server URL");

        var running = await FindRunningAsync(root, ct);
        if (running is null || running.Ids.Count == 0) return LlmResult.Fail(LlmFailure.NoModelRunning, Display(root));

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ProviderDeadlines.LocalRewrite);
        try
        {
            string model = "";
            foreach (var candidate in InOrderOfUse(running, preferredModel))
            {
                model = candidate;
                using var response = await http.PostAsJsonAsync(new Uri(root, "v1/chat/completions"),
                    ChatRequest(running.Kind, model, systemPrompt, userMessage), timeout.Token);

                switch (response.StatusCode)
                {
                    // Not a chat model (an embedding model, for example): try the next one that is running.
                    case HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.NotImplemented:
                        continue;
                    case HttpStatusCode.ServiceUnavailable: // llama.cpp while it loads the model
                        return LlmResult.Fail(LlmFailure.ModelLoading, Display(root));
                    default:
                        var body = await response.Content.ReadAsStringAsync(timeout.Token);
                        return ProviderParsers.ParseChatCompletion((int)response.StatusCode, body);
                }
            }
            return LlmResult.Fail(LlmFailure.ModelNotUsable, model);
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

    public async Task<ConnectionCheckResult> CheckAsync(string serverUrl, string? preferredModel, CancellationToken ct)
    {
        if (!TryGetRoot(serverUrl, out var root)) return new(false, "The server URL is not valid.");

        var running = await FindRunningAsync(root, ct);
        if (running is null || running.Ids.Count == 0)
            return new(false, LlmResult.Fail(LlmFailure.NoModelRunning, Display(root)).UserMessage);

        return new(true, $"Running: {string.Join(", ", running.Ids)}. CopyFixPaste will use {InOrderOfUse(running, preferredModel).First()}.");
    }

    /// <summary>Asks the server which models are in memory. Null means the server did not answer.</summary>
    private async Task<RunningModels?> FindRunningAsync(Uri root, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ProviderDeadlines.LocalDiscovery);
        try
        {
            // Ask Ollama's own list first: its /v1/models names every installed model, loaded or not.
            using (var ps = await http.GetAsync(new Uri(root, "api/ps"), timeout.Token))
            {
                if (ps.StatusCode == HttpStatusCode.OK &&
                    ProviderParsers.OllamaRunningModels(await ps.Content.ReadAsStringAsync(timeout.Token)) is { } names)
                {
                    return new RunningModels(ServerKind.Ollama, names);
                }
            }

            using var models = await http.GetAsync(new Uri(root, "v1/models"), timeout.Token);
            if (!models.IsSuccessStatusCode) return null;
            return ProviderParsers.OpenAiRunningModels(await models.Content.ReadAsStringAsync(timeout.Token)) is { } ids
                ? new RunningModels(ServerKind.OpenAiCompatible, ids)
                : null;
        }
        catch (HttpRequestException)
        {
            return null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>The preferred model first if it is running, then the others. A model that is not running is never named.</summary>
    private static IEnumerable<string> InOrderOfUse(RunningModels running, string? preferredModel)
    {
        var preferred = preferredModel?.Trim();
        if (string.IsNullOrEmpty(preferred)) return running.Ids;

        var match = running.Ids.FirstOrDefault(id =>
            id.Equals(preferred, StringComparison.OrdinalIgnoreCase) ||
            (running.Kind == ServerKind.Ollama && id.Equals(preferred + ":latest", StringComparison.OrdinalIgnoreCase)));
        return match is null ? running.Ids : running.Ids.Where(id => id != match).Prepend(match);
    }

    private static Dictionary<string, object> ChatRequest(ServerKind kind, string model, string systemPrompt, string userMessage)
    {
        var request = new Dictionary<string, object>
        {
            ["model"] = model,
            ["messages"] = new object[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = userMessage },
            },
            ["stream"] = false,
        };

        // Thinking off: a reasoning model otherwise writes its thoughts first, which adds seconds to a rewrite.
        if (kind == ServerKind.Ollama) request["reasoning_effort"] = "none";
        else request["chat_template_kwargs"] = new { enable_thinking = false };
        return request;
    }

    /// <summary>Accepts the address with or without a trailing slash or "/v1".</summary>
    private static bool TryGetRoot(string? url, out Uri root)
    {
        root = null!;
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return false;

        var address = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        if (address.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) address = address[..^3];
        root = new Uri(address.TrimEnd('/') + "/");
        return true;
    }

    private static string Display(Uri root) => root.ToString().TrimEnd('/');
}
