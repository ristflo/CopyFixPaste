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

    /// <summary>An OpenAI-compatible <c>/v1/chat/completions</c> response (stream = false).</summary>
    public static LlmResult ParseChatCompletion(int status, string body)
    {
        if (status != 200) return FromStatus(status);

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("choices", out var choices) ||
                choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
            {
                return LlmResult.Fail(LlmFailure.InvalidResponse);
            }

            var choice = choices[0];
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

            return NonEmpty(StripLeadingThoughts(content.GetString()!));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return LlmResult.Fail(LlmFailure.InvalidResponse);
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

            return NonEmpty(text.ToString());
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return LlmResult.Fail(LlmFailure.InvalidResponse);
        }
    }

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
    /// (thinking and other block types already removed).
    /// </summary>
    public static LlmResult ParseAnthropic(string? stopReason, IEnumerable<string> textBlocks)
    {
        switch (stopReason)
        {
            case "end_turn":
            case "stop_sequence":
                return NonEmpty(string.Concat(textBlocks));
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
