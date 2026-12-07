using CopyFixPaste.Core;

namespace CopyFixPaste.Configuration;

/// <summary>The values of <see cref="Settings.LlmProvider"/>. They are stored, so they never change.</summary>
internal static class Providers
{
    /// <summary>A local server: Ollama, llama.cpp or vLLM. The stored value dates from when only Ollama was supported.</summary>
    public const string Local = "Ollama";
    public const string ClaudeCli = "Claude CLI";
    public const string AntigravityCli = "Antigravity CLI";
    public const string Gemini = "Gemini";
    public const string Anthropic = "Claude";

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

/// <summary>The values of <see cref="Settings.PromptSelectionMode"/>.</summary>
internal static class SelectionModes
{
    /// <summary>Ask for the level each time.</summary>
    public const string Popup = "Popup";
    /// <summary>One shortcut per level; the two main shortcuts use the default level.</summary>
    public const string Hotkeys = "Hotkeys";
    /// <summary>Always use the default level.</summary>
    public const string Default = "Default";

    public static readonly string[] All = [Popup, Hotkeys, Default];
}

/// <summary>The values of <see cref="Settings.CopyKeystroke"/>.</summary>
internal static class CopyKeystrokes
{
    public const string CtrlC = "Ctrl+C";
    public const string CtrlInsert = "Ctrl+Insert";
}

/// <summary>The names under which the global shortcuts are registered.</summary>
internal static class HotkeyNames
{
    public const string Selection = "RewriteSelection";
    public const string Clipboard = "RewriteCopiedText";
    private const string LevelPrefix = "Level";

    public static string ForLevel(string levelId) => LevelPrefix + levelId;

    /// <summary>The level a per-level shortcut runs, or null for the two main shortcuts.</summary>
    public static string? Level(string name)
    {
        if (!name.StartsWith(LevelPrefix, StringComparison.Ordinal)) return null;
        var id = name[LevelPrefix.Length..];
        return PromptLevels.IsValid(id) ? id : null;
    }

    /// <summary>The shortcut's name in messages, for example "Rewrite selection" or "Level A".</summary>
    public static string Label(string name) => name switch
    {
        Selection => "Rewrite selection",
        Clipboard => "Rewrite copied text",
        _ => Level(name) is { } level ? $"Level {level}" : name,
    };
}
