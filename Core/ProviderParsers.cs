using System.Text;
using System.Text.Json;

namespace CopyFixPaste.Core;

/// <summary>
/// Pure response interpretation for each provider, separated from transport so it can be
/// tested against fixtures. Text is returned exactly as produced (no trimming).
/// </summary>
internal static class ProviderParsers
{
    // ---------------- Local servers: Ollama, llama.cpp, vLLM ----------------

    /// <summary>
    /// The models Ollama has in memory, from <c>GET /api/ps</c>. Returns null when the body is not
    /// Ollama's answer, so the caller can try the OpenAI-compatible list instead.
    /// </summary>
    public static IReadOnlyList<string>? OllamaRunningModels(string body) => ModelIds(body, "models", "name");

    /// <summary>
    /// The models an OpenAI-compatible server has in memory, from <c>GET /v1/models</c>. llama.cpp in
    /// router mode also lists models it has not loaded; those carry a status other than "loaded".
    /// </summary>
    public static IReadOnlyList<string>? OpenAiRunningModels(string body) => ModelIds(body, "data", "id");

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
    /// The reported prompt counts the tokens a server took from its cache, too ("prompt_tokens_details.cached_tokens",
    /// or llama.cpp's "timings.cache_n"): Ollama reports only the tokens it evaluated, so a prompt that repeats a
    /// cached beginning would otherwise look cut.
    /// </summary>
    /// <param name="inputCharacters">The length of the system prompt plus the user message as sent.</param>
    /// <param name="contextTokens">The context of the model that answered, when known.</param>
    public static LlmResult ParseChatCompletion(int status, string body, int inputCharacters = 0, int? contextTokens = null)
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
            if (PromptTokens(root) is { } promptTokens and > 0)
            {
                if (contextTokens is { } context && promptTokens >= context * 9L / 10)
                    return LlmResult.Fail(LlmFailure.Incomplete, SawPartOfText);
                if (inputCharacters > MinimumCharactersForPromptCheck && promptTokens < inputCharacters / 6)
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

    /// <summary>The prompt's tokens, those taken from the server's cache included; null when the response has no usage.</summary>
    private static long? PromptTokens(JsonElement root)
    {
        if (!root.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object || Count(usage, "prompt_tokens") is not { } prompt)
            return null;
        long? cached = usage.TryGetProperty("prompt_tokens_details", out var details) && details.ValueKind == JsonValueKind.Object
            ? Count(details, "cached_tokens")
            : null;
        cached ??= root.TryGetProperty("timings", out var timings) && timings.ValueKind == JsonValueKind.Object ? Count(timings, "cache_n") : null;
        return prompt + (cached ?? 0);
    }

    /// <summary>"usage": {"prompt_tokens", "completion_tokens"} of an OpenAI-compatible response (Ollama, llama.cpp, vLLM).</summary>
    private static TokenUsage? ChatUsage(JsonElement root) =>
        root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object &&
        Count(usage, "prompt_tokens") is { } input && Count(usage, "completion_tokens") is { } output
            ? new TokenUsage(input, output)
            : null;

    /// <summary>A non-negative whole number, or null when the property is missing or something else.</summary>
    private static long? Count(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long n) && n >= 0
            ? n
            : null;

    /// <summary>Attaches the reported usage to a successful result; a failure stays as it is.</summary>
    private static LlmResult WithUsage(LlmResult result, TokenUsage? usage) =>
        result.IsSuccess && usage is not null ? result with { Usage = usage } : result;

    private static bool IsTrue(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static string? StringOf(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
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

    // ---------------- Gemini (generateContent) ----------------

    private static readonly HashSet<string> GeminiBlockedReasons = new(StringComparer.Ordinal)
    {
        "SAFETY", "RECITATION", "BLOCKLIST", "PROHIBITED_CONTENT", "SPII", "LANGUAGE", "IMAGE_SAFETY",
    };

    public static LlmResult ParseGemini(int status, string body)
    {
        if (status != 200) return ParseGoogleError(status, body);

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            if (root.TryGetProperty("promptFeedback", out var feedback) &&
                feedback.TryGetProperty("blockReason", out var blockReason))
            {
                return LlmResult.Fail(LlmFailure.Blocked, blockReason.GetString());
            }

            if (!root.TryGetProperty("candidates", out var candidates) ||
                candidates.ValueKind != JsonValueKind.Array || candidates.GetArrayLength() == 0)
            {
                return LlmResult.Fail(LlmFailure.Empty);
            }

            var candidate = candidates[0];
            string? finish = candidate.TryGetProperty("finishReason", out var fr) ? fr.GetString() : null;

            if (finish is null) return LlmResult.Fail(LlmFailure.Incomplete, "no finish reason");
            if (finish == "MAX_TOKENS") return LlmResult.Fail(LlmFailure.Incomplete, "output token limit");
            if (GeminiBlockedReasons.Contains(finish)) return LlmResult.Fail(LlmFailure.Blocked, finish);
            if (finish != "STOP") return LlmResult.Fail(LlmFailure.Incomplete, finish);

            var text = new StringBuilder();
            if (candidate.TryGetProperty("content", out var content) &&
                content.TryGetProperty("parts", out var parts) && parts.ValueKind == JsonValueKind.Array)
            {
                foreach (var part in parts.EnumerateArray())
                {
                    // Thought summaries are not part of the answer.
                    if (part.TryGetProperty("thought", out var thought) && thought.ValueKind == JsonValueKind.True)
                        continue;
                    if (part.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                        text.Append(t.GetString());
                }
            }

            return WithUsage(NonEmpty(text.ToString()), GeminiUsage(root));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return LlmResult.Fail(LlmFailure.InvalidResponse);
        }
    }

    /// <summary>
    /// "usageMetadata": "promptTokenCount" in, "candidatesTokenCount" plus "thoughtsTokenCount" out, since thinking is
    /// billed as output. A response without thinking has no "thoughtsTokenCount".
    /// </summary>
    private static TokenUsage? GeminiUsage(JsonElement root) =>
        root.TryGetProperty("usageMetadata", out var usage) && usage.ValueKind == JsonValueKind.Object &&
        Count(usage, "promptTokenCount") is { } input && Count(usage, "candidatesTokenCount") is { } output
            ? new TokenUsage(input, output + (Count(usage, "thoughtsTokenCount") ?? 0))
            : null;

    public static LlmResult ParseGoogleError(int status, string body)
    {
        string? googleStatus = null;
        bool invalidKey = false;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var error))
            {
                if (error.TryGetProperty("status", out var s)) googleStatus = s.GetString();
                if (error.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Array)
                {
                    foreach (var d in details.EnumerateArray())
                    {
                        if (d.TryGetProperty("reason", out var reason) &&
                            reason.GetString() is "API_KEY_INVALID" or "API_KEY_SERVICE_BLOCKED")
                        {
                            invalidKey = true;
                        }
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Fall back to the status code.
        }

        if (invalidKey || status == 401 || googleStatus == "UNAUTHENTICATED")
            return LlmResult.Fail(LlmFailure.Unauthorized);
        if (status == 403 || googleStatus == "PERMISSION_DENIED")
            return LlmResult.Fail(LlmFailure.Unauthorized, "permission denied");
        if (status == 404 || googleStatus == "NOT_FOUND")
            return LlmResult.Fail(LlmFailure.ModelUnavailable);
        if (status == 429 || googleStatus == "RESOURCE_EXHAUSTED")
            return LlmResult.Fail(LlmFailure.RateLimited);
        return FromStatus(status);
    }

    // ---------------- Anthropic Messages API ----------------

    /// <summary>
    /// Interprets a Messages API response: <paramref name="textBlocks"/> are the text blocks in order
    /// (thinking and other block types already removed); <paramref name="usage"/> is the response's token count.
    /// </summary>
    public static LlmResult ParseAnthropic(string? stopReason, IEnumerable<string> textBlocks, TokenUsage? usage = null)
    {
        switch (stopReason)
        {
            case "end_turn":
            case "stop_sequence":
                return WithUsage(NonEmpty(string.Concat(textBlocks)), usage);
            case "max_tokens":
                return LlmResult.Fail(LlmFailure.Incomplete, "output token limit");
            case "model_context_window_exceeded":
                return LlmResult.Fail(LlmFailure.Incomplete, "context window exceeded");
            case "refusal":
                return LlmResult.Fail(LlmFailure.Blocked, "refusal");
            case null:
                return LlmResult.Fail(LlmFailure.Incomplete, "no stop reason");
            default:
                return LlmResult.Fail(LlmFailure.Incomplete, stopReason);
        }
    }

    // ---------------- Claude CLI ----------------

    /// <summary>
    /// The CLI frames its answer with one trailing newline. Remove exactly that one and keep
    /// any other leading or trailing whitespace the model produced.
    /// </summary>
    public static string StripCliFramingNewline(string stdout)
    {
        if (stdout.EndsWith("\r\n", StringComparison.Ordinal)) return stdout[..^2];
        if (stdout.EndsWith('\n')) return stdout[..^1];
        return stdout;
    }

    /// <summary>
    /// Interprets "claude -p --output-format json" (checked against Claude Code 2.1.333): one result object with
    /// "type": "result", "subtype" ("success" or an error kind), "is_error", "stop_reason", "result" (the answer, with
    /// no framing newline) and "usage". A success needs all of: not an error, subtype "success", and a stop reason
    /// that ended the answer ("end_turn" or "stop_sequence"; a CLI that reports none must say "terminal_reason":
    /// "completed"). "max_tokens" and a full context are <see cref="LlmFailure.Incomplete"/>. Output that isn't the
    /// JSON result is never taken as the answer. The error text in "result" is matched for a login problem only and
    /// never shown or logged: it can quote the prompt.
    /// </summary>
    public static LlmResult ParseClaudeCli(string stdout)
    {
        int start = stdout.IndexOf('{', StringComparison.Ordinal);
        if (start < 0) return LlmResult.Fail(LlmFailure.InvalidResponse);
        try
        {
            using var doc = JsonDocument.Parse(stdout.AsMemory(start));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || StringOf(root, "type") != "result") return LlmResult.Fail(LlmFailure.InvalidResponse);

            string? result = StringOf(root, "result");
            if (IsTrue(root, "is_error"))
            {
                if (result is not null && LooksLikeCliLoginProblem(result)) return LlmResult.Fail(LlmFailure.CliNotLoggedIn, "Claude CLI");
                return root.TryGetProperty("api_error_status", out var api) && api.ValueKind == JsonValueKind.Number && api.TryGetInt32(out int status)
                    ? FromStatus(status)
                    : LlmResult.Fail(LlmFailure.CliFailed, "the CLI reported an error");
            }
            if (StringOf(root, "subtype") is not "success") return LlmResult.Fail(LlmFailure.CliFailed, StringOf(root, "subtype") ?? "no result type");

            switch (StringOf(root, "stop_reason"))
            {
                case "end_turn" or "stop_sequence":
                    break;
                case "max_tokens":
                    return LlmResult.Fail(LlmFailure.Incomplete, "output token limit");
                case "model_context_window_exceeded":
                    return LlmResult.Fail(LlmFailure.Incomplete, "context window exceeded");
                case "refusal":
                    return LlmResult.Fail(LlmFailure.Blocked, "refusal");
                case null when StringOf(root, "terminal_reason") == "completed":
                    break;
                case var other:
                    return LlmResult.Fail(LlmFailure.Incomplete, other ?? "no stop reason");
            }
            return WithUsage(NonEmpty(result), ClaudeCliUsage(root));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return LlmResult.Fail(LlmFailure.InvalidResponse);
        }
    }

    /// <summary>"usage" of the CLI's result: everything the model read (cached or not) in, the answer out.</summary>
    private static TokenUsage? ClaudeCliUsage(JsonElement root) =>
        root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object &&
        Count(usage, "input_tokens") is { } input && Count(usage, "output_tokens") is { } output
            ? new TokenUsage(input + (Count(usage, "cache_creation_input_tokens") ?? 0) + (Count(usage, "cache_read_input_tokens") ?? 0), output)
            : null;

    private static readonly string[] CliLoginMarkers = ["log in", "login", "not logged in", "authentication", "invalid api key", "oauth"];

    public static bool LooksLikeCliLoginProblem(string stderrOrStdout) =>
        CliLoginMarkers.Any(m => stderrOrStdout.Contains(m, StringComparison.OrdinalIgnoreCase));

    // ---------------- Antigravity CLI ----------------

    /// <summary>
    /// Interprets "agy -p --output-format json": one JSON object with status, response and, on failure,
    /// error. The error text is matched for known causes and never shown or logged, because it can quote
    /// the prompt.
    /// </summary>
    public static LlmResult ParseAntigravity(int exitCode, string stdout, string stderr)
    {
        string? status = null, response = null, error = null;
        int start = stdout.IndexOf('{', StringComparison.Ordinal);
        if (start >= 0)
        {
            try
            {
                using var doc = JsonDocument.Parse(stdout.AsMemory(start));
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    status = root.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
                    response = root.TryGetProperty("response", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
                    error = root.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
                }
            }
            catch (JsonException)
            {
                // Not the JSON envelope; decided below from the exit code and stderr.
            }
        }

        // The response ends in a newline, which would be pasted too.
        if (exitCode == 0 && status == "SUCCESS") return NonEmpty(response is null ? null : StripCliFramingNewline(response));

        var problem = $"{error}\n{stderr}";
        if (problem.Contains("authentication required", StringComparison.OrdinalIgnoreCase) || LooksLikeCliLoginProblem(problem))
            return LlmResult.Fail(LlmFailure.CliNotLoggedIn, "Antigravity CLI");
        if (problem.Contains("invalid model", StringComparison.OrdinalIgnoreCase))
            return LlmResult.Fail(LlmFailure.ModelUnavailable);
        if (problem.Contains("quota", StringComparison.OrdinalIgnoreCase) ||
            problem.Contains("rate limit", StringComparison.OrdinalIgnoreCase) ||
            problem.Contains("resource_exhausted", StringComparison.OrdinalIgnoreCase))
        {
            return LlmResult.Fail(LlmFailure.RateLimited);
        }
        if (status is "CANCELED" or "INTERRUPTED") return LlmResult.Fail(LlmFailure.Incomplete, status.ToLowerInvariant());
        if (status is null && exitCode == 0) return LlmResult.Fail(LlmFailure.InvalidResponse);
        return LlmResult.Fail(LlmFailure.CliFailed, status is null ? $"exit code {exitCode}" : $"status {status}, exit code {exitCode}");
    }

    /// <summary>The ID of the conversation an "agy -p" run saved, or null when the output names none.</summary>
    public static Guid? AntigravityConversationId(string stdout)
    {
        int start = stdout.IndexOf('{', StringComparison.Ordinal);
        if (start < 0) return null;
        try
        {
            using var doc = JsonDocument.Parse(stdout.AsMemory(start));
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                   doc.RootElement.TryGetProperty("conversation_id", out var c) && c.ValueKind == JsonValueKind.String &&
                   Guid.TryParse(c.GetString(), out var id)
                ? id
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // ---------------- Shared ----------------

    public static LlmResult FromStatus(int status) => status switch
    {
        401 or 403 => LlmResult.Fail(LlmFailure.Unauthorized),
        404 => LlmResult.Fail(LlmFailure.ModelUnavailable),
        408 => LlmResult.Fail(LlmFailure.Timeout),
        429 => LlmResult.Fail(LlmFailure.RateLimited),
        >= 500 => LlmResult.Fail(LlmFailure.ServerError, $"HTTP {status}"),
        _ => LlmResult.Fail(LlmFailure.BadRequest, $"HTTP {status}"),
    };

    public static LlmResult NonEmpty(string? text) =>
        string.IsNullOrWhiteSpace(text) ? LlmResult.Fail(LlmFailure.Empty) : LlmResult.Ok(text);
}
