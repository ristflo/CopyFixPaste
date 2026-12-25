using CopyFixPaste.Core;

namespace CopyFixPaste.Configuration;

/// <summary>
/// The provider values stored in <see cref="ProviderSettings.Default"/> and <see cref="Mode.Provider"/>. They are
/// stored, so they never change: they are the values CopyFixPaste 1.1 wrote.
/// </summary>
internal static class ProviderIds
{
    /// <summary>A local server: Ollama, llama.cpp or vLLM. The stored value dates from when only Ollama was supported.</summary>
    public const string Local = "Ollama";
    public const string ClaudeCli = "Claude CLI";
    public const string AntigravityCli = "Antigravity CLI";
    public const string Gemini = "Gemini";
    public const string Anthropic = "Claude";

    public static readonly IReadOnlyList<string> All = [Local, ClaudeCli, AntigravityCli, Gemini, Anthropic];

    public static bool IsKnown(string? provider) => provider is not null && All.Contains(provider);

    /// <summary>Credential-store id for providers that use an API key, otherwise null.</summary>
    public static string? CredentialId(string provider) => provider switch
    {
        Anthropic => CredentialIds.Anthropic,
        Gemini => CredentialIds.Gemini,
        _ => null,
    };

    public static string DisplayName(string provider) => provider switch
    {
        Local => "Local model",
        Anthropic => "Claude API",
        _ => provider,
    };
}

internal static class CredentialIds
{
    public const string Anthropic = "Anthropic";
    public const string Gemini = "Gemini";
}

/// <summary>The values of <see cref="CaptureSettings.CopyKeystroke"/>.</summary>
internal static class CopyKeystrokes
{
    public const string CtrlC = "Ctrl+C";
    public const string CtrlInsert = "Ctrl+Insert";
}

/// <summary>Shortcut texts that the Settings window and the migration notices share, so they always match.</summary>
internal static class ShortcutTexts
{
    /// <summary>The label of the "Shortcuts.MainShortcutBehavior" row.</summary>
    public const string MainBehaviorLabel = "When a main shortcut is pressed";
}

/// <summary>
/// The names under which the global shortcuts are registered. A mode's names derive from its stable ID, so
/// renaming a mode keeps its registration.
/// </summary>
internal static class HotkeyNames
{
    public const string Selection = "RewriteSelection";
    public const string Clipboard = "RewriteClipboard";
    private const string ModePrefix = "Mode:";

    public static string ForMode(string modeId, CaptureSource source) => $"{ModePrefix}{modeId}:{source}";

    /// <summary>What a shortcut name runs: the capture source, and the mode for a mode shortcut (null for the two main ones).</summary>
    public static (CaptureSource Source, string? ModeId)? Parse(string name)
    {
        if (name == Selection) return (CaptureSource.Selection, null);
        if (name == Clipboard) return (CaptureSource.Clipboard, null);
        if (!name.StartsWith(ModePrefix, StringComparison.Ordinal)) return null;

        int split = name.LastIndexOf(':');
        if (split <= ModePrefix.Length) return null;
        var id = name[ModePrefix.Length..split];
        return Enum.TryParse<CaptureSource>(name[(split + 1)..], out var source) ? (source, id) : null;
    }

    /// <summary>The shortcut's name in messages, for example "Rewrite selection" or "Grammar only: rewrite clipboard".</summary>
    public static string Label(string name, AppConfig? config = null)
    {
        if (name == Selection) return "Rewrite selection";
        if (name == Clipboard) return "Rewrite clipboard";
        if (Parse(name) is not ({ } source, { } id)) return name;

        var modeName = config?.FindMode(id)?.Name ?? id;
        return source == CaptureSource.Selection ? $"{modeName}: rewrite selection" : $"{modeName}: rewrite clipboard";
    }
}
