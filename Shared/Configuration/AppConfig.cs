using System.Text.Json;
using System.Text.Json.Serialization;
using CopyFixPaste.Core;

namespace CopyFixPaste.Configuration;

/// <summary>A shortcut of the config: one of the two main shortcuts, or a mode's selection or clipboard shortcut.</summary>
internal sealed record ShortcutEntry(string Name, string Value, CaptureSource Source, string? ModeId);

/// <summary>
/// The contents of CopyFixPaste.settings.jsonc. Property names and values are the file format: a property that is
/// renamed in code keeps its stored name through <see cref="JsonPropertyNameAttribute"/>, and a change of a
/// default or of a meaning raises <see cref="CurrentVersion"/> and adds a step to <see cref="ConfigMigrator"/>.
/// </summary>
internal sealed class AppConfig
{
    /// <summary>The format version this app writes. It continues the 1.1 "SettingsVersion" 2.</summary>
    public const int CurrentVersion = 4;

    public int ConfigVersion { get; set; } = CurrentVersion;
    /// <summary>Set once, when the file is first written.</summary>
    public DateTimeOffset? CreatedAt { get; set; }
    public string CreatedWithApp { get; set; } = "";
    /// <summary>Set on every save.</summary>
    public DateTimeOffset? ModifiedAt { get; set; }
    public string ModifiedWithApp { get; set; } = "";
    public List<UpgradeRecord> UpgradeHistory { get; set; } = [];
    public List<ChangeNotice> ChangeNotices { get; set; } = [];

    public ShortcutSettings Shortcuts { get; set; } = new();
    public List<Mode> Modes { get; set; } = DefaultModes.Create();
    public ProviderSettings Providers { get; set; } = new();
    public CaptureSettings Capture { get; set; } = new();
    public ClipboardSettings Clipboard { get; set; } = new();
    public InterfaceSettings Interface { get; set; } = new();
    public StatisticsSettings Statistics { get; set; } = new();
    public UpdateSettings Updates { get; set; } = new();
    public InstallationSettings Installation { get; set; } = new();

    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }

    /// <summary>
    /// A plaintext key from a 1.1 settings file, found by the migration. It is never written to the config: the app
    /// moves it to Windows Credential Manager on start-up and then forgets it.
    /// </summary>
    [JsonIgnore]
    public string? LegacyApiKey { get; set; }

    /// <summary>The root field that held the plaintext API key in a 1.1 file, in any spelling of its case.</summary>
    public static bool IsLegacyKeyField(string name) => name.Equals("ApiKey", StringComparison.OrdinalIgnoreCase);

    public static AppConfig CreateDefault() => new();

    /// <summary>A deep copy, including the fields this version doesn't know. <see cref="LegacyApiKey"/> is not copied.</summary>
    public AppConfig Clone() =>
        JsonSerializer.Deserialize<AppConfig>(JsonSerializer.Serialize(this, ConfigFormat.Options), ConfigFormat.Options) ?? new AppConfig();

    /// <summary>
    /// Clears what describes this copy on this computer rather than the user's choices: whether the install question
    /// was answered, the last update check, a skipped version and which change notices the user dismissed. Exports
    /// and loaded files leave them out.
    /// </summary>
    public void ClearMachineState()
    {
        Installation.AskedAt = null;
        Updates.LastCheck = null;
        Updates.SkippedVersion = "";
        ChangeNotices = [.. ChangeNotices.Select(n => n with { Dismissed = false })];
    }

    public Mode? FindMode(string? id) => id is null ? null : Modes.FirstOrDefault(m => m.Id == id);

    /// <summary>The mode the main shortcuts use when they don't ask. Falls back to the first mode.</summary>
    public Mode DefaultMode => FindMode(Shortcuts.DefaultModeId) ?? Modes[0];

    /// <summary>The provider, model and thinking level a rewrite with <paramref name="mode"/> uses.</summary>
    public RewriteSetup Resolve(Mode mode)
    {
        var provider = string.IsNullOrWhiteSpace(mode.Provider) ? Providers.Default : mode.Provider.Trim();
        var model = string.IsNullOrWhiteSpace(mode.Model) ? Providers.ModelFor(provider).Trim() : mode.Model.Trim();
        return new RewriteSetup(provider, model, ProviderCapabilities.EffectiveThinking(provider, mode.Thinking));
    }

    /// <summary>Every shortcut, set or not: the two main ones first, then each mode's in mode order.</summary>
    public IEnumerable<ShortcutEntry> AllShortcuts()
    {
        yield return new(HotkeyNames.Selection, Shortcuts.RewriteSelection, CaptureSource.Selection, null);
        yield return new(HotkeyNames.Clipboard, Shortcuts.RewriteClipboard, CaptureSource.Clipboard, null);
        foreach (var mode in Modes)
        {
            yield return new(HotkeyNames.ForMode(mode.Id, CaptureSource.Selection), mode.SelectionShortcut, CaptureSource.Selection, mode.Id);
            yield return new(HotkeyNames.ForMode(mode.Id, CaptureSource.Clipboard), mode.ClipboardShortcut, CaptureSource.Clipboard, mode.Id);
        }
    }

    /// <summary>The second keys that are set and valid, with their modes' IDs. The first mode keeps a key used twice.</summary>
    public Dictionary<HotkeyChord, string> SecondKeys()
    {
        var keys = new Dictionary<HotkeyChord, string>();
        foreach (var mode in Modes)
        {
            if (HotkeyParser.TryParseSecondKey(mode.SecondKey, out var chord, out _)) keys.TryAdd(chord, mode.Id);
        }
        return keys;
    }

    /// <summary>Why the mode's second key can't be saved, or null.</summary>
    public string? SecondKeyProblem(Mode mode)
    {
        if (string.IsNullOrWhiteSpace(mode.SecondKey)) return null;
        if (!HotkeyParser.TryParseSecondKey(mode.SecondKey, out var chord, out var error)) return error;
        foreach (var main in AllShortcuts().Where(s => s.ModeId is null))
        {
            if (HotkeyParser.TryParse(main.Value, out var other, out _) && other == chord)
                return $"{HotkeyNames.Label(main.Name)} uses the same keys.";
        }
        var twin = Modes.FirstOrDefault(m => m != mode && HotkeyParser.TryParseSecondKey(m.SecondKey, out var other, out _) && other == chord);
        return twin is null ? null : $"The mode '{twin.Name.Trim()}' has the same second key.";
    }

    /// <summary>The providers a rewrite can reach: the default one and every one a mode names.</summary>
    public IEnumerable<string> ProvidersInUse() =>
        Modes.Select(Resolve).Select(setup => setup.Provider).Append(Providers.Default).Distinct();

    /// <summary>Returns human-readable problems; an empty list means the config can be saved.</summary>
    public List<string> Validate()
    {
        var errors = new List<string>();
        ValidateModes(errors);
        ValidateShortcuts(errors);

        if (Capture.CharacterLimit <= 0) errors.Add(CaptureSettings.CharacterLimitError);
        if (Capture.CopyKeystroke is not (CopyKeystrokes.CtrlC or CopyKeystrokes.CtrlInsert))
            errors.Add("Choose the keystrokes for Rewrite selection.");

        if (!ProviderIds.IsKnown(Providers.Default)) errors.Add("Choose a default AI provider.");
        foreach (var provider in ProvidersInUse().Where(ProviderIds.IsKnown)) ValidateProvider(provider, errors);
        return errors;
    }

    private void ValidateModes(List<string> errors)
    {
        if (Modes.Count == 0)
        {
            errors.Add("Add at least one mode.");
            return;
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mode in Modes)
        {
            var name = mode.Name.Trim();
            if (name.Length == 0) errors.Add("Every mode needs a name.");
            else if (!names.Add(name)) errors.Add($"Two modes are called '{name}'. Mode names must be different.");
            if (string.IsNullOrWhiteSpace(mode.Prompt)) errors.Add($"Mode '{name}' needs a prompt.");
            if (mode.Provider.Length > 0 && !ProviderIds.IsKnown(mode.Provider)) errors.Add($"Mode '{name}' names an unknown provider.");

            var setup = Resolve(mode);
            if (setup.Provider is ProviderIds.ClaudeCli or ProviderIds.AntigravityCli && setup.Model.Length > 0 && !IsSafeCliToken(setup.Model))
                errors.Add($"Mode '{name}': the CLI model may only contain letters, digits and . _ - : [ ]");
        }

        if (FindMode(Shortcuts.DefaultModeId) is null) errors.Add("Choose a default mode.");
    }

    private void ValidateShortcuts(List<string> errors)
    {
        var seen = new Dictionary<HotkeyChord, string>();
        foreach (var shortcut in AllShortcuts())
        {
            if (string.IsNullOrWhiteSpace(shortcut.Value)) continue;
            var label = HotkeyNames.Label(shortcut.Name, this);
            if (!HotkeyParser.TryParse(shortcut.Value, out var chord, out var error))
            {
                errors.Add($"{label} shortcut: {error}");
                continue;
            }
            if (seen.TryGetValue(chord, out var other))
                errors.Add($"{label} and {other} use the same shortcut ({chord}).");
            else
                seen[chord] = label;
        }

        // Only while they are in use: otherwise Settings doesn't show them.
        if (Shortcuts.MainShortcutBehavior != MainShortcutBehavior.SecondKey) return;
        if (Shortcuts.SecondKeyWaitMs is < ShortcutSettings.MinSecondKeyWaitMs or > ShortcutSettings.MaxSecondKeyWaitMs)
            errors.Add(ShortcutSettings.SecondKeyWaitError);
        foreach (var mode in Modes)
        {
            if (SecondKeyProblem(mode) is { } problem) errors.Add($"Second key of '{mode.Name.Trim()}' ({mode.SecondKey}): {problem}");
        }
    }

    private void ValidateProvider(string provider, List<string> errors)
    {
        switch (provider)
        {
            case ProviderIds.Local:
                if (!Uri.TryCreate(Providers.Local.Url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                    errors.Add("The server URL must start with http:// or https://.");
                break;
            case ProviderIds.Gemini:
                if (string.IsNullOrWhiteSpace(Providers.Gemini.Model)) errors.Add("Enter a Gemini model.");
                break;
            case ProviderIds.Anthropic:
                if (string.IsNullOrWhiteSpace(Providers.ClaudeApi.Model)) errors.Add("Enter a Claude model.");
                break;
            case ProviderIds.ClaudeCli:
                if (!IsSafeCliToken(Providers.ClaudeCli.Model.Trim()))
                    errors.Add("The Claude CLI model may only contain letters, digits and . _ - : [ ]");
                break;
            case ProviderIds.AntigravityCli:
                if (!IsSafeCliToken(Providers.AntigravityCli.Model.Trim()))
                    errors.Add("The Antigravity CLI model may only contain letters, digits and . _ - : [ ]");
                break;
        }
    }

    /// <summary>True when the value can be passed to cmd.exe unquoted (the CLI may be a .cmd shim).</summary>
    public static bool IsSafeCliToken(string value) =>
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or ':' or '[' or ']');

    /// <summary>
    /// Repairs what a hand-edited or partly written file can leave behind, so the rest of the app can rely on
    /// the structure: missing sections, null values, no modes, duplicate mode IDs and a default mode that doesn't
    /// exist. Shortcut strings are brought into their canonical form. Idempotent.
    /// </summary>
    public void Normalize()
    {
        UpgradeHistory ??= [];
        ChangeNotices ??= [];
        CreatedWithApp ??= "";
        ModifiedWithApp ??= "";
        Shortcuts ??= new();
        Providers ??= new();
        Capture ??= new();
        Clipboard ??= new();
        Interface ??= new();
        Statistics ??= new();
        Updates ??= new();
        Installation ??= new();
        ChangeNotices.RemoveAll(n => n is null || n.Field is null || n.Message is null);
        UpgradeHistory.RemoveAll(u => u is null);

        Shortcuts.RewriteSelection = HotkeyParser.Normalize(Shortcuts.RewriteSelection);
        Shortcuts.RewriteClipboard = HotkeyParser.Normalize(Shortcuts.RewriteClipboard);

        Modes = Modes?.Where(m => m is not null).ToList() ?? [];
        if (Modes.Count == 0) Modes = DefaultModes.Create();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var mode in Modes)
        {
            mode.Name = mode.Name?.Trim() ?? "";
            mode.Prompt ??= "";
            mode.Provider = mode.Provider?.Trim() ?? "";
            mode.Model = mode.Model?.Trim() ?? "";
            mode.SelectionShortcut = HotkeyParser.Normalize(mode.SelectionShortcut);
            mode.ClipboardShortcut = HotkeyParser.Normalize(mode.ClipboardShortcut);
            mode.SecondKey = HotkeyParser.NormalizeSecondKey(mode.SecondKey);
            if (string.IsNullOrWhiteSpace(mode.Id) || !ids.Add(mode.Id))
            {
                mode.Id = Mode.NewId();
                ids.Add(mode.Id);
            }
        }
        Shortcuts.DefaultModeId ??= "";
        if (FindMode(Shortcuts.DefaultModeId) is null) Shortcuts.DefaultModeId = Modes[0].Id;

        var p = Providers;
        p.Local ??= new();
        p.ClaudeApi ??= new();
        p.Gemini ??= new();
        p.ClaudeCli ??= new();
        p.AntigravityCli ??= new();
        if (string.IsNullOrWhiteSpace(p.Default)) p.Default = ProviderIds.Local;
        p.Local.Url ??= ProviderSettings.DefaultLocalUrl;
        p.Local.Model ??= "";
        if (string.IsNullOrWhiteSpace(p.ClaudeApi.Model)) p.ClaudeApi.Model = ProviderSettings.DefaultAnthropicModel;
        if (string.IsNullOrWhiteSpace(p.Gemini.Model)) p.Gemini.Model = ProviderSettings.DefaultGeminiModel;
        p.ClaudeCli.Model ??= "";
        p.ClaudeCli.Path ??= "";
        p.AntigravityCli.Model ??= "";
        p.AntigravityCli.Path ??= "";

        Capture.CopyKeystroke ??= CopyKeystrokes.CtrlC;
        Capture.NoKeystrokeApps ??= CaptureSettings.DefaultNoKeystrokeApps();
        Capture.NoKeystrokeApps.RemoveAll(string.IsNullOrWhiteSpace);
        Updates.SkippedVersion ??= "";
    }
}
