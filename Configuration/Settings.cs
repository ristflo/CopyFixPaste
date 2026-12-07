using System.Text.Json;
using System.Text.Json.Serialization;
using CopyFixPaste.Core;

namespace CopyFixPaste.Configuration;

/// <summary>
/// The contents of settings.json. Property names and values are the file format: a property that is
/// renamed in code keeps its stored name through <see cref="JsonPropertyNameAttribute"/>.
/// </summary>
internal sealed class Settings
{
    public const int CurrentVersion = 2;

    public const string DefaultSelectionMode = SelectionModes.Default;
    public const string DefaultLevel = "B"; // Improve text
    public const string DefaultCopyKeystroke = CopyKeystrokes.CtrlC;
    public const string DefaultProvider = Providers.Local;
    public const string DefaultLocalUrl = "http://127.0.0.1:11434";
    public const string DefaultAnthropicModel = "claude-haiku-5-5";
    public const string DefaultClaudeCliModel = "claude-haiku-5-5";
    public const string DefaultGeminiModel = "gemini-3.8-flash";

    public const string CharacterLimitError = "The character limit must be a positive whole number.";

    public int SettingsVersion { get; set; } = CurrentVersion;

    // Shortcuts. An empty shortcut is not registered.
    // As of December 2026, Ctrl+Shift+Alt+<key> is free in VS Code (Insiders), the Claude Code, Codex and
    // Antigravity extensions, Chromium browsers and PowerToys, and produces no AltGr character on German
    // or US layouts.
    [JsonPropertyName("GlobalHotkey")]
    public string SelectionHotkey { get; set; } = "Ctrl+Shift+Alt+F";
    public string ClipboardHotkey { get; set; } = "Ctrl+Shift+Alt+V";
    public string HotkeyLevelA { get; set; } = "Ctrl+Shift+1";
    public string HotkeyLevelB { get; set; } = "Ctrl+Shift+2";
    public string HotkeyLevelC { get; set; } = "Ctrl+Shift+3";
    public string HotkeyLevelD { get; set; } = "Ctrl+Shift+4";
    public int CharCountThreshold { get; set; } = 4000;

    // Selection capture
    /// <summary>One of <see cref="CopyKeystrokes"/>. It also selects the paste keystroke; see <see cref="KeystrokeStyle"/>.</summary>
    public string CopyKeystroke { get; set; } = DefaultCopyKeystroke;
    public List<string> NoCopyKeystrokeApps { get; set; } = DefaultNoCopyKeystrokeApps();
    public bool ConfirmBeforeSending { get; set; }
    /// <summary>Rewrite selection pastes the result over the selection (when that is still safe).</summary>
    public bool PasteResult { get; set; } = true;

    // Provider
    public string LlmProvider { get; set; } = DefaultProvider;
    [JsonPropertyName("OllamaUrl")]
    public string LocalUrl { get; set; } = DefaultLocalUrl;
    /// <summary>The model to prefer when the local server has several running. Empty means the first one.</summary>
    [JsonPropertyName("OllamaModel")]
    public string LocalModel { get; set; } = "";
    public string AnthropicModel { get; set; } = DefaultAnthropicModel;
    public string GeminiModel { get; set; } = DefaultGeminiModel;
    public string ClaudeCliModel { get; set; } = DefaultClaudeCliModel;
    public string ClaudeCliPath { get; set; } = "";
    /// <summary>Empty means the CLI's own default model.</summary>
    public string AntigravityCliModel { get; set; } = "";
    public string AntigravityCliPath { get; set; } = "";

    /// <summary>
    /// Plaintext key written by older versions. It is moved to Windows Credential Manager on start-up
    /// and then removed from the file; it is never written back.
    /// </summary>
    [JsonPropertyName("ApiKey")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LegacyApiKey { get; set; }

    // Prompts
    public string PromptLevelA { get; set; } = "Fix spelling and obvious grammar mistakes only. Output only the corrected text without any preamble or explanation.";
    public string PromptLevelB { get; set; } = "Improve the following text, fixing grammar and making it flow better while staying close to the original meaning. Output only the improved text.";
    public string PromptLevelC { get; set; } = "Rewrite the following text in a short, concise, professional but not formal, scientific, or academic style. It should be easy to read and not sound like LLM generated. Output only the rewritten text.";
    public string PromptLevelD { get; set; } = "Analyze the following text and generate a well-structured prompt based on it. Output only the generated prompt without any preamble or explanation.";

    // Levels and clipboard
    /// <summary>Whether the rewritten output CopyFixPaste writes may appear in Windows clipboard history.</summary>
    public bool KeepHistory { get; set; } = true;
    public string PromptSelectionMode { get; set; } = DefaultSelectionMode;
    public string DefaultPromptLevel { get; set; } = DefaultLevel;

    public static List<string> DefaultNoCopyKeystrokeApps() =>
    [
        "WindowsTerminal", "OpenConsole", "conhost", "cmd", "powershell", "pwsh",
        "wezterm-gui", "alacritty", "mintty", "putty", "kitty", "Hyper", "Tabby", "ConEmu", "ConEmu64",
    ];

    /// <summary>The copy and paste keystrokes that Rewrite selection sends.</summary>
    [JsonIgnore]
    public KeystrokeStyle KeystrokeStyle =>
        CopyKeystroke == CopyKeystrokes.CtrlInsert ? KeystrokeStyle.Insert : KeystrokeStyle.Standard;

    /// <summary>The model shown next to the provider's name before a text is sent.</summary>
    [JsonIgnore]
    public string ActiveModel => LlmProvider switch
    {
        Providers.Local => string.IsNullOrWhiteSpace(LocalModel) ? "running model" : LocalModel,
        Providers.Gemini => GeminiModel,
        Providers.Anthropic => AnthropicModel,
        Providers.ClaudeCli => string.IsNullOrWhiteSpace(ClaudeCliModel) ? "CLI default" : ClaudeCliModel,
        Providers.AntigravityCli => string.IsNullOrWhiteSpace(AntigravityCliModel) ? "CLI default" : AntigravityCliModel,
        _ => "",
    };

    public string GetPrompt(string? level) => level switch
    {
        "B" => PromptLevelB,
        "C" => PromptLevelC,
        "D" => PromptLevelD,
        _ => PromptLevelA,
    };

    public string GetLevelHotkey(string level) => level switch
    {
        "B" => HotkeyLevelB,
        "C" => HotkeyLevelC,
        "D" => HotkeyLevelD,
        _ => HotkeyLevelA,
    };

    public Settings Clone() =>
        JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(this)) ?? new Settings();

    /// <summary>The shortcuts that are registered with the current selection mode.</summary>
    public IEnumerable<(string Name, string Value)> ActiveHotkeys() =>
        PromptSelectionMode == SelectionModes.Hotkeys ? MainHotkeys().Concat(LevelHotkeys()) : MainHotkeys();

    private IEnumerable<(string Name, string Value)> MainHotkeys() =>
        [(HotkeyNames.Selection, SelectionHotkey), (HotkeyNames.Clipboard, ClipboardHotkey)];

    private IEnumerable<(string Name, string Value)> LevelHotkeys() =>
        PromptLevels.All.Select(level => (HotkeyNames.ForLevel(level.Id), GetLevelHotkey(level.Id)));

    /// <summary>Returns human-readable problems; an empty list means the settings can be saved.</summary>
    public List<string> Validate()
    {
        var errors = new List<string>();

        foreach (var (name, value) in MainHotkeys().Concat(LevelHotkeys()))
        {
            if (string.IsNullOrWhiteSpace(value)) continue;
            if (!HotkeyParser.TryParse(value, out _, out var error))
                errors.Add($"{HotkeyNames.Label(name)} shortcut: {error}");
        }

        var seen = new Dictionary<HotkeyChord, string>();
        foreach (var (name, value) in ActiveHotkeys())
        {
            if (string.IsNullOrWhiteSpace(value) || !HotkeyParser.TryParse(value, out var chord, out _)) continue;
            if (seen.TryGetValue(chord, out var other))
                errors.Add($"{HotkeyNames.Label(name)} and {HotkeyNames.Label(other)} use the same shortcut ({chord}).");
            else
                seen[chord] = name;
        }

        if (PromptSelectionMode == SelectionModes.Hotkeys && LevelHotkeys().All(hotkey => string.IsNullOrWhiteSpace(hotkey.Value)))
            errors.Add("Per-level mode needs at least one level shortcut.");

        if (!SelectionModes.All.Contains(PromptSelectionMode))
            errors.Add("Choose a level selection mode.");
        if (!PromptLevels.IsValid(DefaultPromptLevel))
            errors.Add("Choose a default level (A–D).");
        if (CharCountThreshold <= 0)
            errors.Add(CharacterLimitError);
        if (CopyKeystroke is not (CopyKeystrokes.CtrlC or CopyKeystrokes.CtrlInsert))
            errors.Add("Choose the keystrokes for Rewrite selection.");

        switch (LlmProvider)
        {
            case Providers.Local:
                if (!Uri.TryCreate(LocalUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                    errors.Add("The server URL must start with http:// or https://.");
                break;
            case Providers.Gemini:
                if (string.IsNullOrWhiteSpace(GeminiModel)) errors.Add("Enter a Gemini model.");
                break;
            case Providers.Anthropic:
                if (string.IsNullOrWhiteSpace(AnthropicModel)) errors.Add("Enter a Claude model.");
                break;
            case Providers.ClaudeCli:
                if (!string.IsNullOrWhiteSpace(ClaudeCliModel) && !IsSafeCliToken(ClaudeCliModel))
                    errors.Add("The Claude CLI model may only contain letters, digits and . _ - : [ ]");
                break;
            case Providers.AntigravityCli:
                if (!string.IsNullOrWhiteSpace(AntigravityCliModel) && !IsSafeCliToken(AntigravityCliModel))
                    errors.Add("The Antigravity CLI model may only contain letters, digits and . _ - : [ ]");
                break;
            default:
                errors.Add("Choose an AI provider.");
                break;
        }

        return errors;
    }

    /// <summary>True when the value can be passed to cmd.exe unquoted (the CLI may be a .cmd shim).</summary>
    public static bool IsSafeCliToken(string value) =>
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or ':' or '[' or ']');
}
