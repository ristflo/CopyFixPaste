namespace CopyFixPaste.Core;

/// <summary>Why a text doesn't fit.</summary>
internal enum ContextCheckReason
{
    /// <summary>The model's context (or the command line) can't take the request.</summary>
    InputContext,
    /// <summary>The answer would be longer than the output cap of one request; a larger model doesn't help.</summary>
    OutputCap,
}

/// <summary>The pre-flight decision for one rewrite: whether the whole text fits the model.</summary>
/// <param name="Needed">The estimated need, in <see cref="Unit"/>.</param>
/// <param name="Available">What the model can take, in <see cref="Unit"/>.</param>
internal sealed record ContextCheck(bool Fits, int Needed, int Available, string Unit, string Model,
    ContextCheckReason Reason = ContextCheckReason.InputContext)
{
    /// <summary>Why the text was not sent: the detail of the Error notification. Nothing was sent at that point.</summary>
    public string Message => Reason == ContextCheckReason.OutputCap
        ? $"This text is too long for one rewrite: the answer would need about {Needed:N0} tokens, and a rewrite can have at most " +
          $"{Available:N0}. Nothing was changed. Select less text."
        : $"This text is too long for {Model} (about {Needed:N0} {Unit}; it can take about {Available:N0}). Nothing was changed. " +
          "Select less text or choose a mode with a larger model.";
}

/// <summary>
/// Decides before sending whether a text fits the model's context, because a local server can silently drop the
/// part that doesn't: a rewrite covers the whole text or nothing is replaced (§3.3 of the 2.0 plan). The estimate
/// is deliberately conservative.
/// </summary>
internal static class ContextBudget
{
    /// <summary>
    /// A conservative token count for <paramref name="text"/>, so the estimate errs on the side of "too long" rather
    /// than letting a text be cut:
    /// <list type="bullet">
    /// <item>ASCII at three characters per token (real tokenizers average about four for English);</item>
    /// <item>CJK ideographs, kana, Hangul syllables and characters outside the BMP (emoji) at one token each, which is
    /// what tokenizers use for them, often more;</item>
    /// <item>other non-ASCII letters (accented Latin, Cyrillic, Greek, …) at two characters per token.</item>
    /// </list>
    /// Pure, no allocation.
    /// </summary>
    public static int EstimateTokens(string text)
    {
        long ascii = 0, dense = 0, other = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c < 0x80) ascii++;
            else if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                dense++; // one character in two UTF-16 units
                i++;
            }
            else if (IsDense(c)) dense++;
            else other++;
        }
        return (int)Math.Min(int.MaxValue, (ascii + 2) / 3 + dense + (other + 1) / 2);
    }

    /// <summary>Scripts with about one token per character: CJK ideographs and punctuation, kana, Hangul.</summary>
    private static bool IsDense(char c) =>
        c is >= '\u2E80' and <= '\u9FFF'   // CJK radicals, punctuation, kana, Bopomofo, Hangul compatibility jamo, ideographs
        or >= '\uAC00' and <= '\uD7AF'     // Hangul syllables
        or >= '\uF900' and <= '\uFAFF'     // CJK compatibility ideographs
        or >= '\uFF00' and <= '\uFFEF';    // full-width and half-width forms

    /// <summary>The tokens the request itself takes: the system prompt with the framing, and the wrapped text.</summary>
    public static int InputTokens(string prompt, string text)
    {
        var format = PromptFormat.For(prompt, text);
        return EstimateTokens(format.SystemPrompt) + EstimateTokens(format.UserMessage);
    }

    /// <summary>Room for the answer: a rewrite is about as long as the text, so its tokens × 1.3 plus a margin.</summary>
    public static int OutputTokens(string text) => (int)((EstimateTokens(text) * 13L + 9) / 10) + 256;

    /// <summary>The decision, or null when the limit is unknown.</summary>
    public static ContextCheck? Check(RewriteRequest request, ContextLimit? limit)
    {
        if (limit is null) return null;

        if (limit.Characters is { } characters)
        {
            var format = PromptFormat.For(request);
            int length = format.SystemPrompt.Length + 2 + format.UserMessage.Length;
            if (length > characters) return new ContextCheck(false, length, characters, "characters", limit.Model);
        }

        // Thinking, where it counts as output, needs room next to the answer.
        int output = OutputTokens(request.Text) + limit.ThinkingReserve;
        if (limit.MaxOutputTokens is { } maxOutput && output > maxOutput)
        {
            // The answer would hit the output cap and come back incomplete, after the whole wait.
            return new ContextCheck(false, output, maxOutput, "tokens of output", limit.Model, ContextCheckReason.OutputCap);
        }

        if (limit.Tokens is { } tokens)
        {
            int needed = InputTokens(request.Prompt, request.Text) + output;
            return new ContextCheck(needed <= tokens, needed, tokens, "tokens", limit.Model);
        }

        return new ContextCheck(true, 0, 0, "characters", limit.Model);
    }
}
