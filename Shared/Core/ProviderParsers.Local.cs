using System.Text.Json;

namespace CopyFixPaste.Core;

internal static partial class ProviderParsers
{
    // ---------------- Local servers: Ollama, llama.cpp, vLLM ----------------

    /// <summary>
    /// The models Ollama has in memory, from <c>GET /api/ps</c>. Returns null when the body is not
    /// Ollama's answer.
    /// </summary>
    public static IReadOnlyList<string>? OllamaRunningModels(string body) => ModelIds(body, "models", "name");

    /// <summary>
    /// The models an OpenAI-compatible server has in memory, from <c>GET /v1/models</c>. llama.cpp in
    /// router mode also lists models it has not loaded; those carry a status other than "loaded".
    /// </summary>
    public static IReadOnlyList<string>? OpenAiRunningModels(string body) => ModelIds(body, "data", "id");

    /// <summary>True for the <c>GET /v1/models</c> of a llama.cpp router: only it gives its models a status.</summary>
    public static bool IsLlamaCppRouter(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array &&
                   data.EnumerateArray().Any(model => model.ValueKind == JsonValueKind.Object &&
                       model.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.Object && status.TryGetProperty("value", out _));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>True when a llama.cpp router refuses a request with "autoload=false" because the model isn't loaded.</summary>
    public static bool IsNotLoaded(string body) => body.Contains("model is not loaded", StringComparison.OrdinalIgnoreCase);

    private static List<string>? ModelIds(string body, string listName, string idName)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty(listName, out var list) || list.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var ids = new List<string>();
            foreach (var model in list.EnumerateArray())
            {
                if (model.ValueKind != JsonValueKind.Object) continue;
                if (model.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.Object &&
                    status.TryGetProperty("value", out var value) && value.GetString() != "loaded")
                {
                    continue;
                }
                if (model.TryGetProperty(idName, out var id) && id.GetString() is { Length: > 0 } text) ids.Add(text);
            }
            return ids;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>The detail of a result rejected because the model got only part of the text.</summary>
    public const string SawPartOfText = "the model saw only part of the text";

    /// <summary>The prompt is compared with the text's length only above this many characters (about 1,000 tokens at three per token).</summary>
    private const int MinimumCharactersForPromptCheck = 3000;

    /// <summary>
    /// An OpenAI-compatible <c>/v1/chat/completions</c> response (stream = false). A response that shows the model
    /// got only part of the text is <see cref="LlmFailure.Incomplete"/>:
    /// <list type="bullet">
    /// <item>llama.cpp's "truncated", or Ollama's native "done_reason": "length";</item>
    /// <item>a prompt that filled 90 % or more of <paramref name="contextTokens"/>, the context of the model that answered.
    /// After the pre-flight a real prompt takes at most about 45 % (room for the answer is kept), so only a prompt the
    /// server cut to fit gets there;</item>
    /// <item>a prompt of fewer tokens than <paramref name="inputCharacters"/> / 6 (half of the three-characters-per-token
    /// estimate, checked only above 3,000 characters). Real tokenizers give about four characters per token for English,
    /// so a whole prompt never comes out that small.</item>
    /// </list>
    /// Servers count tokens taken from their cache ("prompt_tokens_details.cached_tokens", or llama.cpp's
    /// "timings.cache_n") in two ways. llama.cpp and vLLM count them in "prompt_tokens", as OpenAI does; adding them again
    /// would make a prompt with a cached beginning look as if it had filled the context. Ollama may report only the tokens
    /// it evaluated (<paramref name="cacheIsExtra"/>), so there they are added. The check for a prompt that is too small
    /// always adds them: it then errs on the side of accepting.
    /// </summary>
    /// <param name="inputCharacters">The length of the system prompt plus the user message as sent.</param>
    /// <param name="contextTokens">The context of the model that answered, when known.</param>
    /// <param name="cacheIsExtra">Tokens from the cache are not in "prompt_tokens".</param>
    public static LlmResult ParseChatCompletion(int status, string body, int inputCharacters = 0, int? contextTokens = null,
        bool cacheIsExtra = false)
    {
        if (status != 200) return FromStatus(status);

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (!root.TryGetProperty("choices", out var choices) ||
                choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
            {
                return LlmResult.Fail(LlmFailure.InvalidResponse);
            }

            var choice = choices[0];
            if (IsTrue(root, "truncated") || IsTrue(choice, "truncated") ||
                StringOf(root, "done_reason") == "length" || StringOf(choice, "done_reason") == "length")
            {
                return LlmResult.Fail(LlmFailure.Incomplete, SawPartOfText);
            }
            var (prompt, cached) = PromptTokens(root);
            if (prompt + cached > 0)
            {
                if (contextTokens is { } context && prompt + (cacheIsExtra ? cached : 0) >= context * 9L / 10)
                    return LlmResult.Fail(LlmFailure.Incomplete, SawPartOfText);
                if (inputCharacters > MinimumCharactersForPromptCheck && prompt + cached < inputCharacters / 6)
                    return LlmResult.Fail(LlmFailure.Incomplete, SawPartOfText);
            }

            string? finish = choice.TryGetProperty("finish_reason", out var fr) ? fr.GetString() : null;
            if (finish is null) return LlmResult.Fail(LlmFailure.Incomplete, "no finish reason");
            if (finish == "length") return LlmResult.Fail(LlmFailure.Incomplete, "output limit reached");
            if (finish == "content_filter") return LlmResult.Fail(LlmFailure.Blocked, finish);
            if (finish != "stop") return LlmResult.Fail(LlmFailure.Incomplete, finish);

            // The answer is the content alone. Thoughts arrive in message.reasoning_content (llama.cpp) or
            // message.reasoning (vLLM) and are ignored.
            if (!choice.TryGetProperty("message", out var message) ||
                !message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.String)
            {
                return LlmResult.Fail(LlmFailure.Empty);
            }

            return WithUsage(NonEmpty(StripLeadingThoughts(content.GetString()!)), ChatUsage(root));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return LlmResult.Fail(LlmFailure.InvalidResponse);
        }
    }

    /// <summary>"prompt_tokens" and the tokens taken from the server's cache; zeros when the response has no usage.</summary>
    private static (long Prompt, long Cached) PromptTokens(JsonElement root)
    {
        if (!root.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object || Count(usage, "prompt_tokens") is not { } prompt)
            return (0, 0);
        long? cached = usage.TryGetProperty("prompt_tokens_details", out var details) && details.ValueKind == JsonValueKind.Object
            ? Count(details, "cached_tokens")
            : null;
        cached ??= root.TryGetProperty("timings", out var timings) && timings.ValueKind == JsonValueKind.Object ? Count(timings, "cache_n") : null;
        return (prompt, cached ?? 0);
    }

    /// <summary>"usage": {"prompt_tokens", "completion_tokens"} of an OpenAI-compatible response (Ollama, llama.cpp, vLLM).</summary>
    private static TokenUsage? ChatUsage(JsonElement root) =>
        root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object &&
        Count(usage, "prompt_tokens") is { } input && Count(usage, "completion_tokens") is { } output
            ? new TokenUsage(input, output)
            : null;

    /// <summary>
    /// True when an error body says the prompt is larger than the context: llama.cpp ("exceeds the available context
    /// size") and vLLM ("This model's maximum context length is …", "… longer than the maximum model length") answer so
    /// with 400.
    /// </summary>
    public static bool ExceedsContext(string body) =>
        (body.Contains("context", StringComparison.OrdinalIgnoreCase) &&
         (body.Contains("exceed", StringComparison.OrdinalIgnoreCase) || body.Contains("too long", StringComparison.OrdinalIgnoreCase))) ||
        body.Contains("maximum context length", StringComparison.OrdinalIgnoreCase) ||
        body.Contains("longer than the maximum model length", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when a 400 says the model refused the thinking setting ("does not support thinking", a reasoning option).</summary>
    public static bool RefusesThinking(string body) =>
        body.Contains("think", StringComparison.OrdinalIgnoreCase) || body.Contains("reasoning", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The context size Ollama loaded <paramref name="model"/> with, from <c>GET /api/ps</c> ("context_length" per
    /// running model, in Ollama versions that report it). Null when it isn't there.
    /// </summary>
    public static int? OllamaContextLength(string body, string model)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Array) return null;
            foreach (var entry in models.EnumerateArray())
            {
                if (StringOf(entry, "name") != model && StringOf(entry, "model") != model) continue;
                return entry.TryGetProperty("context_length", out var length) && length.TryGetInt32(out int n) && n > 0 ? n : null;
            }
            return null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// The model's context length from Ollama's <c>POST /api/show</c>: "model_info" has it under
    /// "&lt;architecture&gt;.context_length". This is what the model supports, which can be more than Ollama loaded.
    /// </summary>
    public static int? OllamaShowContextLength(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("model_info", out var info) || info.ValueKind != JsonValueKind.Object) return null;
            foreach (var property in info.EnumerateObject())
            {
                if (property.Name.EndsWith(".context_length", StringComparison.Ordinal) && property.Value.TryGetInt32(out int n) && n > 0)
                    return n;
            }
            return null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Ollama's default context, used when a model's parameters don't name one (num_ctx).</summary>
    public const int OllamaDefaultContext = 4096;

    /// <summary>
    /// The "num_ctx" of Ollama's <c>POST /api/show</c> "parameters" (lines such as <c>num_ctx 8192</c>): the context
    /// the model is loaded with when its Modelfile sets one. Null when it doesn't.
    /// </summary>
    public static int? OllamaShowNumCtx(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (StringOf(doc.RootElement, "parameters") is not { } parameters) return null;
            foreach (var line in parameters.Split('\n'))
            {
                var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 2 && parts[0] == "num_ctx" && int.TryParse(parts[1], out int n) && n > 0) return n;
            }
            return null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// The context Ollama runs a model with, from <c>POST /api/show</c>, for Ollama versions whose /api/ps doesn't say:
    /// the model's "num_ctx" or else Ollama's default of 4,096, at most the model's own maximum. The maximum alone
    /// (often 131,072) is not what Ollama loads, and a longer prompt is cut without an error. Null when the body is not
    /// /api/show's answer.
    /// </summary>
    public static int? OllamaLoadedContext(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !(root.TryGetProperty("model_info", out _) || root.TryGetProperty("parameters", out _)))
                return null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
        int loaded = OllamaShowNumCtx(body) ?? OllamaDefaultContext;
        return OllamaShowContextLength(body) is { } maximum ? Math.Min(maximum, loaded) : loaded;
    }

    /// <summary>The context vLLM serves <paramref name="model"/> with: "max_model_len" of its entry in <c>GET /v1/models</c>.</summary>
    public static int? OpenAiMaxModelLength(string body, string model)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return null;
            foreach (var entry in data.EnumerateArray())
            {
                if (StringOf(entry, "id") != model) continue;
                return entry.TryGetProperty("max_model_len", out var length) && length.TryGetInt32(out int n) && n > 0 ? n : null;
            }
            return null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>The context of one llama.cpp slot, from <c>GET /props</c>: "default_generation_settings.n_ctx".</summary>
    public static int? LlamaCppContextLength(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("default_generation_settings", out var settings) &&
                   settings.ValueKind == JsonValueKind.Object &&
                   settings.TryGetProperty("n_ctx", out var nCtx) && nCtx.TryGetInt32(out int n) && n > 0
                ? n
                : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// A server that does not separate thoughts from the answer (vLLM without --reasoning-parser) leaves a
    /// leading <c>&lt;think&gt;…&lt;/think&gt;</c> block in the content. It is not part of the answer.
    /// </summary>
    public static string StripLeadingThoughts(string content)
    {
        const string open = "<think>", close = "</think>";
        var text = content.AsSpan().TrimStart();
        if (!text.StartsWith(open, StringComparison.Ordinal)) return content;

        int end = text.IndexOf(close, StringComparison.Ordinal);
        return end < 0 ? "" : text[(end + close.Length)..].TrimStart().ToString();
    }
}
