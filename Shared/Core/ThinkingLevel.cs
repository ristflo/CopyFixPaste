using CopyFixPaste.Configuration;

namespace CopyFixPaste.Core;

/// <summary>
/// How much a model may think before it answers. The names are stored in the config. <see cref="Default"/>
/// sends what CopyFixPaste 1.1 sent: no thinking parameter for the API and CLI providers, thinking off for a
/// local model. So a migrated config behaves exactly as before.
/// </summary>
internal enum ThinkingLevel
{
    Default,
    Off,
    Low,
    Medium,
    High,
}

/// <summary>What each provider can do with a thinking level, and why it can't when it can't.</summary>
internal static class ProviderCapabilities
{
    /// <summary>
    /// Null when <paramref name="provider"/> maps <paramref name="level"/> to a parameter of its own, otherwise
    /// the reason it can't, for the hover help next to the greyed-out choice.
    /// </summary>
    public static string? ThinkingUnsupportedReason(string provider, ThinkingLevel level) => (provider, level) switch
    {
        (_, ThinkingLevel.Default) => null,
        // Both CLIs offer --effort low|medium|high but no way to switch thinking off.
        (ProviderIds.ClaudeCli, ThinkingLevel.Off) => "The Claude CLI can't switch thinking off. Choose Low for the least thinking.",
        (ProviderIds.AntigravityCli, ThinkingLevel.Off) =>
            "The Antigravity CLI can't switch thinking off. Choose Low, or a model variant that thinks less.",
        _ => null,
    };

    public static bool SupportsThinking(string provider, ThinkingLevel level) => ThinkingUnsupportedReason(provider, level) is null;

    /// <summary>The level that is sent: an unsupported one falls back to <see cref="ThinkingLevel.Default"/>.</summary>
    public static ThinkingLevel EffectiveThinking(string provider, ThinkingLevel level) =>
        SupportsThinking(provider, level) ? level : ThinkingLevel.Default;

    /// <summary>The level as part of a label such as "Claude API · claude-haiku-5-5 · thinking low".</summary>
    public static string ThinkingLabel(ThinkingLevel level) => level switch
    {
        ThinkingLevel.Default => "",
        ThinkingLevel.Off => "thinking off",
        _ => $"thinking {level.ToString().ToLowerInvariant()}",
    };
}
