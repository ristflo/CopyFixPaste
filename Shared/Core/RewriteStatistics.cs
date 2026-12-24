namespace CopyFixPaste.Core;

/// <summary>One finished provider call, as the coordinator hands it to the statistics.</summary>
/// <param name="Prompt">The mode's prompt; with <paramref name="Text"/> it gives the estimated input tokens.</param>
/// <param name="Text">The text that was sent. Only counted, never kept.</param>
internal sealed record RewriteRecord(RewriteSetup Setup, string Prompt, string Text, LlmResult Result, TimeSpan Duration);

/// <summary>Where finished rewrites are counted, and where the completion estimate comes from.</summary>
internal interface IRewriteStatistics
{
    /// <summary>How long a rewrite of <paramref name="textLength"/> characters with <paramref name="setup"/> probably takes.</summary>
    TimeSpan Estimate(RewriteSetup setup, int textLength);

    /// <summary>
    /// Keeps the timing sample of a finished call, and with <paramref name="fullStatistics"/> also counts it in the
    /// daily totals. Returns at once: the file is written later, off the calling thread.
    /// </summary>
    void Record(RewriteRecord record, bool fullStatistics);
}
