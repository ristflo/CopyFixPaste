using System.Text.Json;
using System.Text.Json.Serialization;
using CopyFixPaste.Core;

namespace CopyFixPaste.Configuration;

// The sections of the config file. Property names and values are the file format. Every section keeps the
// fields it doesn't know in Extra, so a file written by a newer version survives a round trip through this one.

/// <summary>What the two main shortcuts do when they are pressed.</summary>
internal enum MainShortcutBehavior
{
    /// <summary>Rewrite with the default mode, without asking.</summary>
    DefaultMode,
    /// <summary>Ask for the mode with the popup at the pointer.</summary>
    Popup,
    /// <summary>Wait a moment for a mode's second key, then rewrite with that mode or else the default one.</summary>
    SecondKey,
}

/// <summary>How long a mode's result is expected to be compared with the text (§3.3 of the 2.0 plan).</summary>
internal enum ExpectedLength
{
    /// <summary>About as long as the text. A much shorter or longer result is not pasted without asking.</summary>
    Same,
    /// <summary>Any length, for modes that summarise or expand.</summary>
    Any,
}

internal enum WorkingIndicator
{
    Spinner,
    ProgressBar,
}

internal sealed class ShortcutSettings
{
    // As of December 2026, Ctrl+Shift+Alt+<key> is free in VS Code (Insiders), the Claude Code, Codex and
    // Antigravity extensions, Chromium browsers and PowerToys, and produces no AltGr character on German or
    // US layouts.
    public const string DefaultRewriteSelection = "Ctrl+Shift+Alt+F";
    public const string DefaultRewriteClipboard = "Ctrl+Shift+Alt+V";

    public const int DefaultSecondKeyWaitMs = 1000;
    public const int MinSecondKeyWaitMs = 100;
    public const int MaxSecondKeyWaitMs = 10_000;
    public static readonly string SecondKeyWaitError =
        $"The wait for the second key must be a whole number from {MinSecondKeyWaitMs} to {MaxSecondKeyWaitMs} milliseconds.";

    /// <summary>Copies the selection, rewrites it and pastes the result over it. Empty means no shortcut.</summary>
    public string RewriteSelection { get; set; } = DefaultRewriteSelection;
    /// <summary>Rewrites the text on the clipboard. Empty means no shortcut.</summary>
    public string RewriteClipboard { get; set; } = DefaultRewriteClipboard;
    public MainShortcutBehavior MainShortcutBehavior { get; set; } = MainShortcutBehavior.DefaultMode;
    public string DefaultModeId { get; set; } = DefaultModes.ImproveId;
    /// <summary>With <see cref="MainShortcutBehavior.SecondKey"/>: how long to wait for the second key.</summary>
    public int SecondKeyWaitMs { get; set; } = DefaultSecondKeyWaitMs;
    public bool WarnAboutConflicts { get; set; } = true;

    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>A rewrite preset: a prompt with its own provider, model, thinking level and shortcuts.</summary>
internal sealed class Mode
{
    /// <summary>Stable and never shown. The global shortcuts are registered under names derived from it.</summary>
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Prompt { get; set; } = "";
    /// <summary>One of <see cref="ProviderIds"/>, or empty for the default provider.</summary>
    public string Provider { get; set; } = "";
    /// <summary>Empty for the provider's default model.</summary>
    public string Model { get; set; } = "";
    public ExpectedLength ExpectedLength { get; set; } = ExpectedLength.Same;
    public ThinkingLevel Thinking { get; set; } = ThinkingLevel.Default;
    /// <summary>Runs Rewrite selection with this mode. Always registered when set.</summary>
    public string SelectionShortcut { get; set; } = "";
    /// <summary>Runs Rewrite clipboard with this mode. Always registered when set.</summary>
    public string ClipboardShortcut { get; set; } = "";
    /// <summary>
    /// The key that chooses this mode after a main shortcut, with <see cref="MainShortcutBehavior.SecondKey"/>. Empty
    /// means none. In files without it, from 2.3 and earlier, the built-in modes get theirs (<see cref="ConfigFormat"/>).
    /// </summary>
    public string SecondKey { get; set; } = "";

    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }

    /// <summary>A short random ID for a mode the user adds, for example "m-3f9a2c".</summary>
    public static string NewId() => "m-" + Guid.NewGuid().ToString("N")[..6];
}

internal sealed class ProviderSettings
{
    public const string DefaultLocalUrl = "http://127.0.0.1:11434";
    public const string DefaultAnthropicModel = "claude-haiku-5-5";
    public const string DefaultClaudeCliModel = "claude-haiku-5-5";
    public const string DefaultGeminiModel = "gemini-3.8-flash";

    /// <summary>The provider of every mode that doesn't name its own. One of <see cref="ProviderIds"/>.</summary>
    public string Default { get; set; } = ProviderIds.Local;
    public LocalProviderSettings Local { get; set; } = new();
    public ModelProviderSettings ClaudeApi { get; set; } = new() { Model = DefaultAnthropicModel };
    public ModelProviderSettings Gemini { get; set; } = new() { Model = DefaultGeminiModel };
    public CliProviderSettings ClaudeCli { get; set; } = new() { Model = DefaultClaudeCliModel };
    /// <summary>An empty model means the CLI's own default.</summary>
    public CliProviderSettings AntigravityCli { get; set; } = new();

    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }

    /// <summary>The model a mode gets when it names none: the provider's own setting.</summary>
    public string ModelFor(string provider) => provider switch
    {
        ProviderIds.Local => Local.Model,
        ProviderIds.Anthropic => ClaudeApi.Model,
        ProviderIds.Gemini => Gemini.Model,
        ProviderIds.ClaudeCli => ClaudeCli.Model,
        ProviderIds.AntigravityCli => AntigravityCli.Model,
        _ => "",
    };
}

internal class ModelProviderSettings
{
    public string Model { get; set; } = "";

    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

internal sealed class LocalProviderSettings : ModelProviderSettings
{
    public string Url { get; set; } = ProviderSettings.DefaultLocalUrl;
}

internal sealed class CliProviderSettings : ModelProviderSettings
{
    /// <summary>Empty means: search PATH and the installer's folders.</summary>
    public string Path { get; set; } = "";
}

internal sealed class CaptureSettings
{
    public const int DefaultCharacterLimit = 4000;
    public const string CharacterLimitError = "The character limit must be a positive whole number.";

    /// <summary>One of <see cref="CopyKeystrokes"/>. It also selects the paste keystroke; see <see cref="KeystrokeStyle"/>.</summary>
    public string CopyKeystroke { get; set; } = CopyKeystrokes.CtrlC;
    public List<string> NoKeystrokeApps { get; set; } = DefaultNoKeystrokeApps();
    /// <summary>Ask before sending a text longer than this.</summary>
    public int CharacterLimit { get; set; } = DefaultCharacterLimit;
    public bool ConfirmBeforeSending { get; set; }
    /// <summary>Rewrite selection pastes the result over the selection (when that is still safe).</summary>
    public bool PasteResult { get; set; } = true;

    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }

    /// <summary>The copy and paste keystrokes that Rewrite selection sends.</summary>
    [JsonIgnore]
    public KeystrokeStyle KeystrokeStyle => CopyKeystroke == CopyKeystrokes.CtrlInsert ? KeystrokeStyle.Insert : KeystrokeStyle.Standard;

    public static List<string> DefaultNoKeystrokeApps() =>
    [
        "WindowsTerminal", "OpenConsole", "conhost", "cmd", "powershell", "pwsh",
        "wezterm-gui", "alacritty", "mintty", "putty", "kitty", "Hyper", "Tabby", "ConEmu", "ConEmu64",
    ];
}

internal sealed class ClipboardSettings
{
    /// <summary>Whether the rewritten output CopyFixPaste writes may appear in Windows clipboard history.</summary>
    public bool KeepHistory { get; set; } = true;

    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

internal sealed class InterfaceSettings
{
    public bool HoverHelp { get; set; } = true;
    public WorkingIndicator WorkingIndicator { get; set; } = WorkingIndicator.Spinner;

    /// <summary>
    /// The notifications that only confirm, such as "Rewritten". A result only on the clipboard and an error are
    /// shown either way. Files without it, from 2.1 and earlier, get the default.
    /// </summary>
    public bool ShowNotifications { get; set; } = true;

    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

internal sealed class StatisticsSettings
{
    /// <summary>Full local statistics. The minimal timing samples for the completion estimate are kept either way.</summary>
    public bool Enabled { get; set; } = true;

    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

internal sealed class UpdateSettings
{
    public bool CheckAutomatically { get; set; } = true;
    public bool InstallAutomatically { get; set; }
    public string SkippedVersion { get; set; } = "";
    public DateTimeOffset? LastCheck { get; set; }

    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>What the first start asked about installing, so the question comes only once.</summary>
internal sealed class InstallationSettings
{
    /// <summary>
    /// When the user chose "Run from this folder" at the first start. Null means not asked yet; an installed copy
    /// is never asked.
    /// </summary>
    public DateTimeOffset? AskedAt { get; set; }

    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>One migration step that was applied to the file, for its "UpgradeHistory".</summary>
internal sealed record UpgradeRecord(int From, int To, DateTimeOffset At, string App);
