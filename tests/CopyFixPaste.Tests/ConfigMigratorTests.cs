using System.Text.Json.Nodes;
using CopyFixPaste.Configuration;
using CopyFixPaste.Core;

namespace CopyFixPaste.Tests;

/// <summary>The step from a CopyFixPaste 1.1 settings.json to the 2.0 config, on files as 1.1 wrote them.</summary>
public class ConfigMigratorTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 10, 30, 15, TimeSpan.Zero);

    /// <summary>A complete 1.1 file, as 1.1 saved it, with the selection mode and a few values set by a user.</summary>
    private static string Legacy(string selectionMode, string defaultLevel = "B", string extra = "") => $$"""
    {
      "SettingsVersion": 2,
      "GlobalHotkey": "Ctrl+Shift+Alt+G",
      "ClipboardHotkey": "Ctrl+Shift+Alt+V",
      "HotkeyLevelA": "Ctrl+Shift+1",
      "HotkeyLevelB": "Ctrl+Shift+D2",
      "HotkeyLevelC": "Ctrl+Shift+3",
      "HotkeyLevelD": "",
      "CharCountThreshold": 2500,
      "CopyKeystroke": "Ctrl+Insert",
      "NoCopyKeystrokeApps": [ "WindowsTerminal.exe", "mintty.exe" ],
      "ConfirmBeforeSending": true,
      "PasteResult": false,
      "LlmProvider": "Claude",
      "OllamaUrl": "http://127.0.0.1:8080/v1",
      "OllamaModel": "qwen36",
      "AnthropicModel": "claude-opus-4-8",
      "GeminiModel": "gemini-3.6-flash",
      "ClaudeCliModel": "",
      "ClaudeCliPath": "C:\\Tools\\claude.exe",
      "AntigravityCliModel": "gemini-4-hydrogen-low",
      "AntigravityCliPath": "",
      "PromptLevelA": "Fix only typos.",
      "PromptLevelB": "Improve it.",
      "PromptLevelC": "Make it formal.",
      "PromptLevelD": "Write a prompt.",
      "KeepHistory": false,
      "PromptSelectionMode": "{{selectionMode}}",
      "DefaultPromptLevel": "{{defaultLevel}}"{{extra}}
    }
    """;

    private static (AppConfig Config, MigrationResult Result) Migrate(string json)
    {
        var result = ConfigMigrator.Migrate(ConfigFormat.ParseObject(json), Now, "2.0.0");
        return (ConfigFormat.ToConfig(result.Document), result);
    }

    [Fact]
    public void Every_value_of_a_1_1_file_arrives_in_its_new_place()
    {
        var (config, result) = Migrate(Legacy("Default", "C"));

        Assert.True(result.Migrated);
        Assert.Equal(2, result.FromVersion);
        Assert.Equal(AppConfig.CurrentVersion, config.ConfigVersion);
        Assert.Equal("Ctrl+Shift+Alt+G", config.Shortcuts.RewriteSelection);
        Assert.Equal("Ctrl+Shift+Alt+V", config.Shortcuts.RewriteClipboard);
        Assert.Equal(MainShortcutBehavior.DefaultMode, config.Shortcuts.MainShortcutBehavior);
        Assert.Equal(DefaultModes.ProfessionalId, config.Shortcuts.DefaultModeId);

        Assert.Equal([DefaultModes.GrammarId, DefaultModes.ImproveId, DefaultModes.ProfessionalId, DefaultModes.PromptId],
            config.Modes.Select(m => m.Id));
        Assert.Equal(["Fix only typos.", "Improve it.", "Make it formal.", "Write a prompt."], config.Modes.Select(m => m.Prompt));
        Assert.All(config.Modes, m =>
        {
            Assert.Equal("", m.Provider);
            Assert.Equal("", m.Model);
            Assert.Equal(ThinkingLevel.Default, m.Thinking);
        });

        Assert.Equal(ProviderIds.Anthropic, config.Providers.Default);
        Assert.Equal("http://127.0.0.1:8080/v1", config.Providers.Local.Url);
        Assert.Equal("qwen36", config.Providers.Local.Model);
        Assert.Equal("claude-opus-4-8", config.Providers.ClaudeApi.Model);
        Assert.Equal("gemini-3.6-flash", config.Providers.Gemini.Model);
        Assert.Equal("", config.Providers.ClaudeCli.Model); // the user chose the CLI's own default
        Assert.Equal(@"C:\Tools\claude.exe", config.Providers.ClaudeCli.Path);
        Assert.Equal("gemini-4-hydrogen-low", config.Providers.AntigravityCli.Model);

        Assert.Equal(CopyKeystrokes.CtrlInsert, config.Capture.CopyKeystroke);
        Assert.Equal(["WindowsTerminal.exe", "mintty.exe"], config.Capture.NoKeystrokeApps);
        Assert.Equal(2500, config.Capture.CharacterLimit);
        Assert.True(config.Capture.ConfirmBeforeSending);
        Assert.False(config.Capture.PasteResult);
        Assert.False(config.Clipboard.KeepHistory);
        Assert.Empty(config.Validate());
    }

    [Fact]
    public void Default_mode_users_get_no_mode_shortcuts_and_are_told_so()
    {
        var (config, result) = Migrate(Legacy("Default"));

        Assert.All(config.Modes, m => Assert.Equal("", m.SelectionShortcut));
        Assert.Contains(result.Notices, n => n.Field == "Modes[*].SelectionShortcut");
        Assert.Contains(result.Notices, n => n.Field == "Shortcuts.MainShortcutBehavior" && n.Message.Contains("Use the default mode"));
        // The notice names the row as the Settings window labels it.
        Assert.Contains(result.Notices, n => n.Field == "Shortcuts.MainShortcutBehavior" &&
            n.Message.Contains($"\"{ShortcutTexts.MainBehaviorLabel}: Use the default mode\"", StringComparison.Ordinal));
    }

    [Fact]
    public void Popup_users_keep_the_popup_without_mode_shortcuts()
    {
        var (config, result) = Migrate(Legacy("Popup"));

        Assert.Equal(MainShortcutBehavior.Popup, config.Shortcuts.MainShortcutBehavior);
        Assert.All(config.Modes, m => Assert.Equal("", m.SelectionShortcut));
        Assert.Contains(result.Notices, n => n.Field == "Shortcuts.MainShortcutBehavior" && n.Message.Contains("Ask with the popup"));
        Assert.Contains(result.Notices, n => n.Field == "Shortcuts.MainShortcutBehavior" &&
            n.Message.Contains($"\"{ShortcutTexts.MainBehaviorLabel}: Ask with the popup\"", StringComparison.Ordinal));
    }

    [Fact]
    public void Hotkeys_users_keep_their_level_shortcuts_on_the_modes()
    {
        var (config, result) = Migrate(Legacy("Hotkeys"));

        Assert.Equal(MainShortcutBehavior.DefaultMode, config.Shortcuts.MainShortcutBehavior);
        Assert.Equal(["Ctrl+Shift+1", "Ctrl+Shift+2", "Ctrl+Shift+3", ""], config.Modes.Select(m => m.SelectionShortcut));
        Assert.All(config.Modes, m => Assert.Equal("", m.ClipboardShortcut));
        Assert.DoesNotContain(result.Notices, n => n.Field == "Modes[*].SelectionShortcut");
        Assert.Contains(result.Notices, n => n.Field == "Shortcuts.MainShortcutBehavior" && n.Message.Contains("kept on the modes"));
        Assert.Empty(config.Validate());
    }

    [Fact]
    public void New_settings_are_announced_with_the_migration_time()
    {
        var (config, result) = Migrate(Legacy("Default"));

        foreach (var field in new[] { "Modes[*].Thinking", "Modes[*].ExpectedLength", "Shortcuts.WarnAboutConflicts", "Interface.HoverHelp",
                     "Interface.WorkingIndicator", "Statistics.Enabled", "Updates.CheckAutomatically", "Updates.InstallAutomatically" })
        {
            Assert.Contains(result.Notices, n => n.Field == field);
        }
        Assert.All(result.Notices, n => Assert.Equal(Now, n.Since));
        Assert.Equal(result.Notices, config.ChangeNotices);
        Assert.Equal([new UpgradeRecord(2, 3, Now, "2.0.0"), new UpgradeRecord(3, 4, Now, "2.0.0")], config.UpgradeHistory);
    }

    [Theory]
    [InlineData("claude-3-5-sonnet-20240620", ProviderSettings.DefaultAnthropicModel, true)]
    [InlineData("claude-sonnet-4-5", ProviderSettings.DefaultAnthropicModel, true)]
    [InlineData("claude-opus-4-8", "claude-opus-4-8", false)]
    [InlineData("", ProviderSettings.DefaultAnthropicModel, false)]
    public void Retired_claude_models_are_replaced_with_a_notice(string stored, string expected, bool notice)
    {
        var (config, result) = Migrate($$"""{ "AnthropicModel": "{{stored}}" }""");

        Assert.Equal(expected, config.Providers.ClaudeApi.Model);
        Assert.Equal(notice, result.Notices.Any(n => n.Field == "Providers.ClaudeApi.Model"));
    }

    [Theory]
    [InlineData("gemini-1.5-flash", ProviderSettings.DefaultGeminiModel)]
    [InlineData("gemini-2.0-flash", ProviderSettings.DefaultGeminiModel)]
    [InlineData("gemini-3.6-flash", "gemini-3.6-flash")]
    public void Retired_gemini_models_are_replaced(string stored, string expected)
    {
        Assert.Equal(expected, Migrate($$"""{ "GeminiModel": "{{stored}}" }""").Config.Providers.Gemini.Model);
    }

    [Fact]
    public void A_plaintext_key_is_taken_out_and_never_written()
    {
        var (config, result) = Migrate(Legacy("Default", extra: """, "ApiKey": "sk-ant-legacy" """));

        Assert.Equal("sk-ant-legacy", result.LegacyApiKey);
        Assert.DoesNotContain("sk-ant-legacy", result.Document.ToJsonString());
        Assert.DoesNotContain("sk-ant-legacy", ConfigFormat.Serialize(config, null));
    }

    [Fact]
    public void A_nearly_empty_1_0_file_gets_the_1_1_defaults()
    {
        var (config, result) = Migrate("""{ "GlobalHotkey": "Ctrl+Shift+Space" }""");

        Assert.Equal(2, result.FromVersion);
        Assert.Equal("Ctrl+Shift+Space", config.Shortcuts.RewriteSelection);
        Assert.Equal(DefaultModes.ImproveId, config.Shortcuts.DefaultModeId);
        Assert.Equal(DefaultModes.GrammarPrompt, config.Modes[0].Prompt);
        Assert.Equal(ProviderSettings.DefaultClaudeCliModel, config.Providers.ClaudeCli.Model);
        Assert.Equal(ProviderIds.Local, config.Providers.Default);
        Assert.Empty(config.Validate());
    }

    [Fact]
    public void An_unknown_provider_becomes_the_local_model()
    {
        Assert.Equal(ProviderIds.Local, Migrate("""{ "LlmProvider": "OpenAI" }""").Config.Providers.Default);
    }

    [Fact]
    public void Migrating_twice_changes_nothing_the_second_time()
    {
        var (_, first) = Migrate(Legacy("Hotkeys"));
        var text = first.Document.ToJsonString();

        var second = ConfigMigrator.Migrate(ConfigFormat.ParseObject(text), Now.AddDays(1), "2.0.1");

        Assert.False(second.Migrated);
        Assert.Empty(second.Notices);
        Assert.Equal(text, second.Document.ToJsonString());
    }

    [Theory]
    [InlineData("""{ "SettingsVersion": 2 }""", 2)]
    [InlineData("""{ }""", 2)]
    [InlineData("""{ "ConfigVersion": 3 }""", 3)]
    [InlineData("""{ "Modes": [] }""", 3)]
    [InlineData("""{ "ConfigVersion": 7, "Modes": [] }""", 7)]
    public void The_format_version_decides_alone(string json, int version)
    {
        Assert.Equal(version, ConfigMigrator.DetectVersion((JsonObject)JsonNode.Parse(json)!));
    }

    [Theory]
    [InlineData("SecondKey", 1000, 500, 1)] // the old default, in use: changed, and the user is told
    [InlineData("DefaultMode", 1000, 500, 0)] // not in use: nothing to tell
    [InlineData("SecondKey", 300, 300, 0)] // set by the user
    public void The_old_default_wait_for_the_second_key_becomes_the_new_one(string behavior, int before, int after, int notices)
    {
        var (config, result) = Migrate($$"""
            { "ConfigVersion": 3, "Shortcuts": { "MainShortcutBehavior": "{{behavior}}", "SecondKeyWaitMs": {{before}} } }
            """);

        Assert.True(result.Migrated);
        Assert.Equal(4, config.ConfigVersion);
        Assert.Equal(after, config.Shortcuts.SecondKeyWaitMs);
        Assert.Equal(notices, result.Notices.Count(n => n.Field == "Shortcuts.SecondKeyWaitMs"));
        Assert.Equal(notices, config.ChangeNotices.Count);
    }

    [Fact]
    public void A_file_from_before_the_second_key_gets_the_new_default_wait()
    {
        var (config, result) = Migrate("""{ "ConfigVersion": 3, "Shortcuts": { "MainShortcutBehavior": "Popup" } }""");

        Assert.Equal(500, config.Shortcuts.SecondKeyWaitMs);
        Assert.Empty(result.Notices);
    }

    [Fact]
    public void A_newer_file_is_left_as_it_is()
    {
        const string json = """{ "ConfigVersion": 9, "Modes": [], "FutureSection": { "X": 1 } }""";

        var result = ConfigMigrator.Migrate(ConfigFormat.ParseObject(json), Now, "2.0.0");

        Assert.False(result.Migrated);
        Assert.Equal(9, result.FromVersion);
        Assert.Equal(JsonNode.Parse(json)!.ToJsonString(), result.Document.ToJsonString());
    }
}
