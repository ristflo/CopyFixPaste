using System.Collections.Concurrent;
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

    /// <param name="ListBody">The answer to the list request, which can also hold each model's context size.</param>
    private sealed record RunningModels(ServerKind Kind, IReadOnlyList<string> Ids, string ListBody);

    /// <summary>Context sizes asked from the server, per server and model, for the rest of the session. 0 means unknown.</summary>
    private readonly ConcurrentDictionary<(string Root, string Model), int> _contextSizes = new();

    /// <summary>
    /// Models that refused a thinking level with 400, per server, model and level, for the rest of the session: they
    /// get the request without any thinking setting from then on.
    /// </summary>
    private readonly ConcurrentDictionary<(string Root, string Model, ThinkingLevel Level), bool> _thinkingRefused = new();

    private const string LongerThanContext = "the text is longer than the model's context";

    /// <summary>
    /// Sends the rewrite to a running model: the preferred one, else the first. A model that can't chat (400, 404, 501)
    /// passes it on to the next running model, which must fit the text too: the pre-flight checked only the first.
    /// </summary>
    public async Task<LlmResult> ProcessAsync(RewriteRequest request, string serverUrl, CancellationToken ct)
    {
        if (!TryGetRoot(serverUrl, out var root)) return LlmResult.Fail(LlmFailure.NotConfigured, "invalid server URL");

        var running = await FindRunningAsync(root, ct);
        if (running is null || running.Ids.Count == 0) return LlmResult.Fail(LlmFailure.NoModelRunning, Display(root));

        var systemPrompt = PromptFormat.SystemPrompt(request.Prompt);
        var userMessage = PromptFormat.UserMessage(request.Text);
        var thinking = request.Setup.Thinking;
        int inputCharacters = systemPrompt.Length + userMessage.Length;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ProviderDeadlines.ForThinking(ProviderDeadlines.LocalRewrite, thinking));
        try
        {
            string model = "";
            bool tooSmall = false;
            int index = 0;
            foreach (var candidate in InOrderOfUse(running, request.Setup.Model))
            {
                // The first is the one the pre-flight checked, and its size is cached by then; any other is checked here.
                bool first = index++ == 0;
                int? context = await ContextForAsync(running, root, candidate, ask: !first, timeout.Token);
                if (!first && context is { } n && ContextBudget.Check(request, new ContextLimit(candidate, Tokens: n)) is { Fits: false })
                {
                    Diagnostics.Log("local", $"skipped {candidate}: its context is too small for the text");
                    tooSmall = true;
                    continue;
                }

                model = candidate;
                var thinkingKey = (root.ToString(), candidate, thinking);
                bool plain = _thinkingRefused.ContainsKey(thinkingKey);
                while (true)
                {
                    using var response = await http.PostAsJsonAsync(new Uri(root, "v1/chat/completions"),
                        ChatRequest(running.Kind, model, systemPrompt, userMessage, thinking, plain), timeout.Token);
                    if (response.StatusCode == HttpStatusCode.BadRequest)
                    {
                        var error = await response.Content.ReadAsStringAsync(timeout.Token);
                        // llama.cpp and vLLM refuse a prompt larger than the context with 400; the text is never cut.
                        if (ProviderParsers.ExceedsContext(error)) return LlmResult.Fail(LlmFailure.Incomplete, LongerThanContext);
                        if (!plain && ProviderParsers.RefusesThinking(error))
                        {
                            // A model without thinking, or one that doesn't take this level: the same model once more
                            // without any thinking setting, and so for the rest of the session.
                            plain = true;
                            _thinkingRefused[thinkingKey] = true;
                            Diagnostics.Log("local", $"{model} refused thinking {thinking}; sent without a thinking setting");
                            continue;
                        }
                        break; // not a chat model (an embedding model, for example): try the next one that is running
                    }
                    if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NotImplemented) break;
                    if (response.StatusCode == HttpStatusCode.ServiceUnavailable) // llama.cpp while it loads the model
                        return LlmResult.Fail(LlmFailure.ModelLoading, Display(root));

                    var body = await response.Content.ReadAsStringAsync(timeout.Token);
                    return ProviderParsers.ParseChatCompletion((int)response.StatusCode, body, inputCharacters, context);
                }
            }
            return tooSmall ? LlmResult.Fail(LlmFailure.Incomplete, LongerThanContext) : LlmResult.Fail(LlmFailure.ModelNotUsable, model);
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

    /// <summary>
    /// The context of the model a rewrite would use, read from the server: Ollama's /api/ps (or /api/show), vLLM's
    /// "max_model_len" in /v1/models, llama.cpp's /props. Null when the server doesn't say; then the response is
    /// checked instead. Only reads: nothing here loads or changes a model.
    /// </summary>
    public async Task<ContextLimit?> GetContextLimitAsync(string serverUrl, string? preferredModel, CancellationToken ct)
    {
        if (!TryGetRoot(serverUrl, out var root)) return null;
        var running = await FindRunningAsync(root, ct);
        if (running is null || running.Ids.Count == 0) return null;

        var model = InOrderOfUse(running, preferredModel).First();
        return await ContextForAsync(running, root, model, ask: true, ct) is { } n ? new ContextLimit(model, Tokens: n) : null;
    }

    /// <summary>
    /// The context of one running model: what the list already says (Ollama's /api/ps, vLLM's /v1/models), else the
    /// session's cached answer of /api/show or /props. With <paramref name="ask"/> false, nothing new is requested.
    /// </summary>
    private async Task<int?> ContextForAsync(RunningModels running, Uri root, string model, bool ask, CancellationToken ct)
    {
        int? listed = running.Kind == ServerKind.Ollama
            ? ProviderParsers.OllamaContextLength(running.ListBody, model)
            : ProviderParsers.OpenAiMaxModelLength(running.ListBody, model);
        if (listed is not null) return listed;
        if (ask) return await CachedContextSizeAsync(root, model, running.Kind, ct);
        return _contextSizes.TryGetValue((root.ToString(), model), out int cached) && cached > 0 ? cached : null;
    }

    private async Task<int?> CachedContextSizeAsync(Uri root, string model, ServerKind kind, CancellationToken ct)
    {
        var key = (root.ToString(), model);
        if (_contextSizes.TryGetValue(key, out int cached)) return cached > 0 ? cached : null;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ProviderDeadlines.LocalDiscovery);
        try
        {
            int? size = kind == ServerKind.Ollama
                // What Ollama loads (num_ctx, else its default), not the model's maximum. num_ctx is never sent:
                // that would reload the model.
                ? await ReadAsync(await http.PostAsJsonAsync(new Uri(root, "api/show"), new { model }, timeout.Token),
                    ProviderParsers.OllamaLoadedContext, timeout.Token)
                : await ReadAsync(await http.GetAsync(new Uri(root, "props"), timeout.Token), ProviderParsers.LlamaCppContextLength, timeout.Token)
                  // A llama.cpp router serves several models and answers /props per model.
                  ?? await ReadAsync(await http.GetAsync(new Uri(root, "props?model=" + Uri.EscapeDataString(model)), timeout.Token),
                      ProviderParsers.LlamaCppContextLength, timeout.Token);
            _contextSizes[key] = size ?? 0; // 0: the server doesn't say; don't ask again this session
            return size;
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

    private static async Task<int?> ReadAsync(HttpResponseMessage response, Func<string, int?> parse, CancellationToken ct)
    {
        using (response)
        {
            return response.IsSuccessStatusCode ? parse(await response.Content.ReadAsStringAsync(ct)) : null;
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

    /// <summary>The models the server has running, for the model list in Settings. Empty when it doesn't answer.</summary>
    public async Task<IReadOnlyList<string>> ListRunningAsync(string serverUrl, CancellationToken ct)
    {
        if (!TryGetRoot(serverUrl, out var root)) return [];
        return (await FindRunningAsync(root, ct))?.Ids ?? [];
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
                if (ps.StatusCode == HttpStatusCode.OK)
                {
                    var body = await ps.Content.ReadAsStringAsync(timeout.Token);
                    if (ProviderParsers.OllamaRunningModels(body) is { } names) return new RunningModels(ServerKind.Ollama, names, body);
                }
            }

            using var models = await http.GetAsync(new Uri(root, "v1/models"), timeout.Token);
            if (!models.IsSuccessStatusCode) return null;
            var list = await models.Content.ReadAsStringAsync(timeout.Token);
            return ProviderParsers.OpenAiRunningModels(list) is { } ids ? new RunningModels(ServerKind.OpenAiCompatible, ids, list) : null;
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

    /// <summary>
    /// Default and Off switch thinking off, as 1.1 did: a reasoning model otherwise writes its thoughts first, which
    /// adds seconds to a rewrite. Low, Medium and High ask for that much reasoning effort. <paramref name="plain"/>
    /// leaves every thinking setting out, for a model that refused one.
    /// </summary>
    private static Dictionary<string, object> ChatRequest(ServerKind kind, string model, string systemPrompt, string userMessage,
        ThinkingLevel thinking, bool plain = false)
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

        if (plain) return request;
        if (thinking is ThinkingLevel.Low or ThinkingLevel.Medium or ThinkingLevel.High)
        {
            request["reasoning_effort"] = thinking.ToString().ToLowerInvariant();
            if (kind == ServerKind.OpenAiCompatible) request["chat_template_kwargs"] = new { enable_thinking = true };
        }
        else if (kind == ServerKind.Ollama)
        {
            request["reasoning_effort"] = "none";
        }
        else
        {
            request["chat_template_kwargs"] = new { enable_thinking = false };
        }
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
