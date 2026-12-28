using System.Text;
using System.Text.Json;

namespace CopyFixPaste.Core;

internal static partial class ProviderParsers
{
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
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
            {
                googleStatus = StringOf(error, "status");
                if (error.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Array)
                {
                    foreach (var d in details.EnumerateArray())
                    {
                        if (StringOf(d, "reason") is "API_KEY_INVALID" or "API_KEY_SERVICE_BLOCKED")
                        {
                            invalidKey = true;
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // Not JSON, or a string in it that isn't valid Unicode: only the status code counts.
            (googleStatus, invalidKey) = (null, false);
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
}
