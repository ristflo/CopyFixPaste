using System.Text.Json;
using System.Text.Json.Nodes;
using CopyFixPaste.Core;

namespace CopyFixPaste.Configuration;

/// <summary>The outcome of <see cref="ConfigMigrator.Migrate"/>.</summary>
/// <param name="Document">The document in the current format, or unchanged when it already was (or is newer).</param>
/// <param name="FromVersion">The version the document had.</param>
/// <param name="Notices">What the migration changed, also added to the document's "ChangeNotices".</param>
/// <param name="LegacyApiKey">A plaintext key a 1.1 file held. It is not in the document.</param>
internal sealed record MigrationResult(JsonObject Document, int FromVersion, IReadOnlyList<ChangeNotice> Notices, string? LegacyApiKey)
{
    public bool Migrated => FromVersion < AppConfig.CurrentVersion;
}

/// <summary>
/// Brings a settings document of any older format up to <see cref="AppConfig.CurrentVersion"/>, one step
/// vN → vN+1 at a time. Each step changes the document and reports what changed meaning or got a new default as
/// <see cref="ChangeNotice"/>s, which the Settings window highlights for three days. The decision rests on the
/// document's format version alone, never on the app version that wrote it.
/// </summary>
internal static class ConfigMigrator
{
    private sealed class Context(DateTimeOffset now)
    {
        public DateTimeOffset Now { get; } = now;
        public List<ChangeNotice> Notices { get; } = [];
        public string? LegacyApiKey { get; set; }

        public void Notice(string field, string message) => Notices.Add(new ChangeNotice(field, message, Now));
    }

    /// <summary>The steps in order. Each takes a document of version From and returns one of version From + 1.</summary>
    private static readonly (int From, Func<JsonObject, Context, JsonObject> Step)[] Steps =
    [
        (2, From2To3),
        (3, From3To4),
    ];

    /// <summary>
    /// The format version of a document. A 1.x file has "SettingsVersion" (1.0 may have none); every version
    /// before 3 is read by the step 2 → 3, which fills what is missing with the 1.1 defaults. 3 is the first with
    /// sections, so a sectioned file without a version counts as 3.
    /// </summary>
    public static int DetectVersion(JsonObject document)
    {
        if (document["ConfigVersion"] is JsonValue v && v.TryGetValue<int>(out var version)) return version;
        if (document["Modes"] is JsonArray || document["Shortcuts"] is JsonObject) return 3;
        return 2;
    }

    public static MigrationResult Migrate(JsonObject document, DateTimeOffset now, string appVersion)
    {
        now = TruncateToSeconds(now);
        int from = DetectVersion(document);
        var context = new Context(now);
        var history = new List<UpgradeRecord>();

        int version = Math.Max(from, Steps[0].From);
        foreach (var (stepFrom, step) in Steps)
        {
            if (stepFrom != version || version >= AppConfig.CurrentVersion) continue;
            document = step(document, context);
            history.Add(new UpgradeRecord(version, version + 1, now, appVersion));
            version++;
        }

        if (history.Count > 0)
        {
            Append(document, "UpgradeHistory", history);
            Append(document, "ChangeNotices", context.Notices);
            document["ConfigVersion"] = version;
        }
        // The step from 2 reads the key of a 1.1 file. In a file of a later format, edited or merged by hand, it is no
        // setting: it would travel along as an unknown field, into every save and export.
        foreach (var name in document.Select(property => property.Key).Where(AppConfig.IsLegacyKeyField).ToList()) document.Remove(name);
        return new MigrationResult(document, from, context.Notices, context.LegacyApiKey);
    }

    public static DateTimeOffset TruncateToSeconds(DateTimeOffset time) =>
        new(time.Ticks - time.Ticks % TimeSpan.TicksPerSecond, time.Offset);

    private static void Append<T>(JsonObject document, string name, IEnumerable<T> items)
    {
        var array = document[name] as JsonArray ?? new JsonArray();
        document.Remove(name); // detach the array before re-adding it
        foreach (var item in items) array.Add(JsonSerializer.SerializeToNode(item, ConfigFormat.Options));
        document[name] = array;
    }

    // ---------------- 2 → 3: CopyFixPaste 1.1 settings.json to the 2.0 format ----------------

    // Retired model IDs that cannot work any more; they become the current defaults, as 1.1 did on every load.
    // (Anthropic: Claude 2/3/3.5/3.7, Opus 4/4.1, Sonnet 4/4.5. Gemini: 1.x and 2.0 Flash.)
    private static readonly string[] RetiredAnthropicPrefixes =
    [
        "claude-3-", "claude-2", "claude-instant", "claude-opus-4-0", "claude-opus-4-1", "claude-opus-4-2025",
        "claude-sonnet-4-0", "claude-sonnet-4-2025", "claude-sonnet-4-5",
    ];
    private static readonly string[] RetiredGeminiPrefixes = ["gemini-1.0", "gemini-1.5", "gemini-pro", "gemini-2.0-flash"];

    /// <summary>
    /// Reads the flat 1.1 file, with its stored names (GlobalHotkey, OllamaUrl, OllamaModel, ApiKey, …), and builds
    /// the sectioned config. The levels A–D become the four default modes. Of the three 1.1 level-selection modes,
    /// "Hotkeys" becomes "use the default mode" with the level shortcuts kept on the modes; "Popup" and "Default"
    /// had those shortcuts inactive, so they are cleared, or Ctrl+Shift+1…4 would suddenly be registered.
    /// </summary>
    private static JsonObject From2To3(JsonObject old, Context context)
    {
        string Text(string name, string fallback) => old[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : fallback;
        bool Flag(string name, bool fallback) => old[name] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : fallback;
        int Number(string name, int fallback) => old[name] is JsonValue v && v.TryGetValue<int>(out var i) ? i : fallback;

        var config = new AppConfig();
        var selectionMode = Text("PromptSelectionMode", "Default");
        bool levelShortcutsWereActive = selectionMode == "Hotkeys";

        // Modes from the levels, in their order.
        var levels = new[] { ("A", "Ctrl+Shift+1"), ("B", "Ctrl+Shift+2"), ("C", "Ctrl+Shift+3"), ("D", "Ctrl+Shift+4") };
        bool clearedShortcuts = false;
        for (int i = 0; i < levels.Length; i++)
        {
            var (level, defaultShortcut) = levels[i];
            var mode = config.Modes[i];
            var prompt = Text("PromptLevel" + level, "");
            if (!string.IsNullOrWhiteSpace(prompt)) mode.Prompt = prompt;

            var shortcut = HotkeyParser.Normalize(Text("HotkeyLevel" + level, defaultShortcut));
            if (levelShortcutsWereActive) mode.SelectionShortcut = shortcut;
            else clearedShortcuts |= shortcut.Length > 0;
        }

        var s = config.Shortcuts;
        s.RewriteSelection = HotkeyParser.Normalize(Text("GlobalHotkey", ShortcutSettings.DefaultRewriteSelection));
        s.RewriteClipboard = HotkeyParser.Normalize(Text("ClipboardHotkey", ShortcutSettings.DefaultRewriteClipboard));
        s.MainShortcutBehavior = selectionMode == "Popup" ? MainShortcutBehavior.Popup : MainShortcutBehavior.DefaultMode;
        s.DefaultModeId = Text("DefaultPromptLevel", "B") switch
        {
            "A" => DefaultModes.GrammarId,
            "C" => DefaultModes.ProfessionalId,
            "D" => DefaultModes.PromptId,
            _ => DefaultModes.ImproveId,
        };

        var p = config.Providers;
        p.Default = Text("LlmProvider", ProviderIds.Local);
        if (!ProviderIds.IsKnown(p.Default)) p.Default = ProviderIds.Local;
        p.Local.Url = Text("OllamaUrl", ProviderSettings.DefaultLocalUrl);
        p.Local.Model = Text("OllamaModel", "");
        p.ClaudeApi.Model = Replaced(Text("AnthropicModel", ""), RetiredAnthropicPrefixes, ProviderSettings.DefaultAnthropicModel,
            "Providers.ClaudeApi.Model", context);
        p.Gemini.Model = Replaced(Text("GeminiModel", ""), RetiredGeminiPrefixes, ProviderSettings.DefaultGeminiModel,
            "Providers.Gemini.Model", context);
        p.ClaudeCli.Model = Text("ClaudeCliModel", ProviderSettings.DefaultClaudeCliModel);
        p.ClaudeCli.Path = Text("ClaudeCliPath", "");
        p.AntigravityCli.Model = Text("AntigravityCliModel", "");
        p.AntigravityCli.Path = Text("AntigravityCliPath", "");

        var c = config.Capture;
        c.CopyKeystroke = Text("CopyKeystroke", CopyKeystrokes.CtrlC);
        if (old["NoCopyKeystrokeApps"] is JsonArray apps)
            c.NoKeystrokeApps = apps.Select(a => a is JsonValue v && v.TryGetValue<string>(out var name) ? name : null).OfType<string>().ToList();
        c.CharacterLimit = Number("CharCountThreshold", CaptureSettings.DefaultCharacterLimit);
        c.ConfirmBeforeSending = Flag("ConfirmBeforeSending", false);
        c.PasteResult = Flag("PasteResult", true);
        config.Clipboard.KeepHistory = Flag("KeepHistory", true);

        var key = Text("ApiKey", "");
        if (key.Length > 0) context.LegacyApiKey = key;

        AddNotices(context, selectionMode, clearedShortcuts);
        config.Normalize();
        return JsonSerializer.SerializeToNode(config, ConfigFormat.Options)!.AsObject();
    }

    private static string Replaced(string model, string[] retiredPrefixes, string fallback, string field, Context context)
    {
        if (string.IsNullOrWhiteSpace(model)) return fallback;
        if (!retiredPrefixes.Any(prefix => model.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))) return model;

        context.Notice(field, $"The model {model} is retired, so it was replaced by {fallback}.");
        return fallback;
    }

    private static void AddNotices(Context context, string selectionMode, bool clearedShortcuts)
    {
        context.Notice("Shortcuts.MainShortcutBehavior", selectionMode switch
        {
            "Popup" => $"Level selection \"Popup\" is now \"{ShortcutTexts.MainBehaviorLabel}: Ask with the popup\". The levels are now modes.",
            "Hotkeys" => "The per-level mode is gone: each mode can have its own shortcut, which is always active when set. " +
                         "Your level shortcuts were kept on the modes, and the main shortcuts use the default mode.",
            _ => $"\"Default level\" is now \"{ShortcutTexts.MainBehaviorLabel}: Use the default mode\". The levels are now modes.",
        });
        if (clearedShortcuts)
        {
            context.Notice("Modes[*].SelectionShortcut",
                "The level shortcuts were not active in your setup, so they were cleared. A mode's shortcut is always active when set.");
        }
        context.Notice("Modes[*].Thinking", "New: a thinking level for each mode. \"Default\" sends what CopyFixPaste 1.1 sent.");
        context.Notice("Modes[*].ExpectedLength",
            "New: when a result is much shorter or longer than your text, CopyFixPaste asks before pasting it.");
        context.Notice("Shortcuts.WarnAboutConflicts", "New: warnings about shortcuts that other apps or Windows probably use. On by default.");
        context.Notice("Interface.HoverHelp", "New: help appears when you point at a setting. On by default.");
        context.Notice("Interface.WorkingIndicator", "New: a progress bar below the pointer can replace the spinner.");
        context.Notice("Statistics.Enabled", "New: statistics about your rewrites, kept only on this computer. On by default.");
        context.Notice("Updates.CheckAutomatically", "New: CopyFixPaste checks GitHub for a new version once a day. On by default.");
        context.Notice("Updates.InstallAutomatically", "New: updates can be installed automatically. Off by default.");
    }

    // ---------------- 3 → 4: a shorter default wait for the second key ----------------

    /// <summary>
    /// The default wait for the second key went from 1,000 to 500 ms. Version 2.4 wrote the old default into every file,
    /// so 1,000 becomes 500 and any other value was set by the user and stays. Only who uses the wait is told.
    /// </summary>
    private static JsonObject From3To4(JsonObject document, Context context)
    {
        const int OldDefault = 1000, NewDefault = 500;
        if (document["Shortcuts"] is not JsonObject shortcuts ||
            shortcuts["SecondKeyWaitMs"] is not JsonValue value || !value.TryGetValue<int>(out var wait) || wait != OldDefault)
        {
            return document;
        }

        shortcuts["SecondKeyWaitMs"] = NewDefault;
        if (shortcuts["MainShortcutBehavior"] is JsonValue behavior && behavior.TryGetValue<string>(out var name) &&
            name == nameof(MainShortcutBehavior.SecondKey))
        {
            context.Notice("Shortcuts.SecondKeyWaitMs", "The default wait for the second key is now 500 ms instead of 1,000 ms.");
        }
        return document;
    }
}
