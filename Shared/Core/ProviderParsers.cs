using System.Text.Json;

namespace CopyFixPaste.Core;

/// <summary>
/// Pure response interpretation for each provider, separated from transport so it can be
/// tested against fixtures. Text is returned exactly as produced (no trimming).
/// </summary>
internal static partial class ProviderParsers
{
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

    public static LlmResult NonEmpty(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return LlmResult.Fail(LlmFailure.Empty);
        // Clipboard consumers can treat an embedded NUL as the end of the result.
        return text.Contains('\0', StringComparison.Ordinal) ? LlmResult.Fail(LlmFailure.InvalidResponse) : LlmResult.Ok(text);
    }
}
