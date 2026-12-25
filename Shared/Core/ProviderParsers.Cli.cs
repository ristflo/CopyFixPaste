using System.Text.Json;

namespace CopyFixPaste.Core;

internal static partial class ProviderParsers
{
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
}
