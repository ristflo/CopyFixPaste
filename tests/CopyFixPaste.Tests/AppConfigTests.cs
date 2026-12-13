using CopyFixPaste.Configuration;
using CopyFixPaste.Core;
using CopyFixPaste.Services;

namespace CopyFixPaste.Tests;

/// <summary>The config model: defaults, validation, repair and how a mode resolves to a provider.</summary>
public class AppConfigTests
{
    [Fact]
    public void A_new_config_has_the_documented_defaults_and_is_valid()
    {
        var config = AppConfig.CreateDefault();

        Assert.Equal(AppConfig.CurrentVersion, config.ConfigVersion);
        Assert.Equal("Ctrl+Shift+Alt+F", config.Shortcuts.RewriteSelection);
        Assert.Equal("Ctrl+Shift+Alt+V", config.Shortcuts.RewriteClipboard);
        Assert.Equal(MainShortcutBehavior.DefaultMode, config.Shortcuts.MainShortcutBehavior);
        Assert.Equal(DefaultModes.ImproveId, config.DefaultMode.Id);
        Assert.Equal(["Grammar only", "Improve text", "Professional rewrite", "Generate prompt"], config.Modes.Select(m => m.Name));
        Assert.Equal([ExpectedLength.Same, ExpectedLength.Same, ExpectedLength.Any, ExpectedLength.Any], config.Modes.Select(m => m.ExpectedLength));
        Assert.All(config.Modes, m => Assert.Equal("", m.SelectionShortcut));
        Assert.Equal(ProviderIds.Local, config.Providers.Default);
        Assert.Equal("claude-haiku-5-5", config.Providers.ClaudeApi.Model);
        Assert.Equal("claude-haiku-5-5", config.Providers.ClaudeCli.Model);
        Assert.True(config.Capture.PasteResult);
        Assert.Empty(config.Validate());
    }

    [Fact]
    public void A_mode_resolves_to_its_own_values_or_the_provider_defaults()
    {
        var config = AppConfig.CreateDefault();
        config.Providers.Default = ProviderIds.Gemini;
        var mode = new Mode { Provider = ProviderIds.Anthropic, Model = " claude-opus-5-5 ", Thinking = ThinkingLevel.Medium };

        Assert.Equal(new RewriteSetup(ProviderIds.Anthropic, "claude-opus-5-5", ThinkingLevel.Medium), config.Resolve(mode));
        Assert.Equal(new RewriteSetup(ProviderIds.Gemini, ProviderSettings.DefaultGeminiModel, ThinkingLevel.Default), config.Resolve(new Mode()));
    }

    [Fact]
    public void Providers_in_use_are_the_default_and_those_modes_name()
    {
        var config = AppConfig.CreateDefault();
        config.Modes[2].Provider = ProviderIds.Gemini;

        Assert.Equal([ProviderIds.Gemini, ProviderIds.Local], config.ProvidersInUse().Order());
    }

    [Fact]
    public void Every_shortcut_is_listed_with_its_mode()
    {
        var config = AppConfig.CreateDefault();
        config.Modes[0].SelectionShortcut = "Ctrl+Shift+1";

        var shortcuts = config.AllShortcuts().ToList();

        Assert.Equal(2 + 2 * config.Modes.Count, shortcuts.Count);
        Assert.Contains(new ShortcutEntry(HotkeyNames.ForMode(DefaultModes.GrammarId, CaptureSource.Selection), "Ctrl+Shift+1",
            CaptureSource.Selection, DefaultModes.GrammarId), shortcuts);
    }

    [Fact]
    public void The_same_chord_twice_is_refused_across_main_and_mode_shortcuts()
    {
        var config = AppConfig.CreateDefault();
        config.Modes[1].ClipboardShortcut = "Shift+Ctrl+Alt+F"; // the main Rewrite selection shortcut in another order

        Assert.Contains(config.Validate(), e => e.Contains("Improve text: rewrite clipboard") && e.Contains("same shortcut"));
    }

    [Fact]
    public void Empty_main_shortcuts_are_allowed()
    {
        var config = AppConfig.CreateDefault();
        config.Shortcuts.RewriteSelection = "";
        config.Shortcuts.RewriteClipboard = "";

        Assert.Empty(config.Validate());
    }

    [Fact]
    public void Mode_names_must_be_present_and_different()
    {
        var config = AppConfig.CreateDefault();
        config.Modes[1].Name = "grammar ONLY";
        config.Modes[2].Name = " ";
        config.Modes[3].Prompt = "";

        var errors = config.Validate();

        Assert.Contains(errors, e => e.Contains("Two modes are called 'grammar ONLY'"));
        Assert.Contains("Every mode needs a name.", errors);
        Assert.Contains("Mode 'Generate prompt' needs a prompt.", errors);
    }

    [Fact]
    public void A_mode_with_an_unsafe_cli_model_is_refused()
    {
        var config = AppConfig.CreateDefault();
        config.Modes[0].Provider = ProviderIds.ClaudeCli;
        config.Modes[0].Model = "haiku & calc";

        Assert.Contains(config.Validate(), e => e.StartsWith("Mode 'Grammar only': the CLI model", StringComparison.Ordinal));
    }

    [Fact]
    public void Provider_settings_are_checked_only_for_providers_in_use()
    {
        var config = AppConfig.CreateDefault();
        config.Providers.Gemini.Model = " ";
        Assert.Empty(config.Validate());

        config.Modes[0].Provider = ProviderIds.Gemini;
        Assert.Contains("Enter a Gemini model.", config.Validate());
    }

    [Theory]
    [InlineData("localhost:11434")]
    [InlineData("ftp://localhost")]
    [InlineData("")]
    public void The_local_server_url_must_be_http(string url)
    {
        var config = AppConfig.CreateDefault();
        config.Providers.Local.Url = url;

        Assert.Contains("The server URL must start with http:// or https://.", config.Validate());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void The_character_limit_must_be_positive(int limit)
    {
        var config = AppConfig.CreateDefault();
        config.Capture.CharacterLimit = limit;

        Assert.Contains(CaptureSettings.CharacterLimitError, config.Validate());
    }

    [Fact]
    public void Repair_fills_what_a_hand_edited_file_left_out()
    {
        var config = ConfigFormat.ToConfig(ConfigFormat.ParseObject("""
        {
          "ConfigVersion": 3,
          "Shortcuts": { "DefaultModeId": "gone", "RewriteSelection": "Shift+Ctrl+Alt+F" },
          "Modes": [
            { "Id": "a", "Name": " First ", "Prompt": "One." },
            { "Id": "a", "Name": "Second", "Prompt": "Two.", "SelectionShortcut": "Ctrl+Shift+D2" },
            { "Name": "Third", "Prompt": "Three." },
            null
          ],
          "Providers": null,
          "Capture": { "NoKeystrokeApps": null }
        }
        """));

        Assert.Equal(3, config.Modes.Count);
        Assert.Equal("First", config.Modes[0].Name);
        Assert.Equal(3, config.Modes.Select(m => m.Id).Distinct().Count());
        Assert.All(config.Modes.Skip(1), m => Assert.Matches("^m-[0-9a-f]{6}$", m.Id));
        Assert.Equal("a", config.Shortcuts.DefaultModeId);
        Assert.Equal("Ctrl+Shift+Alt+F", config.Shortcuts.RewriteSelection);
        Assert.Equal("Ctrl+Shift+2", config.Modes[1].SelectionShortcut);
        Assert.Equal(ProviderIds.Local, config.Providers.Default);
        Assert.Equal(CaptureSettings.DefaultNoKeystrokeApps(), config.Capture.NoKeystrokeApps);
        Assert.Empty(config.Validate());
    }

    [Fact]
    public void A_config_without_modes_gets_the_default_modes()
    {
        var config = ConfigFormat.ToConfig(ConfigFormat.ParseObject("""{ "ConfigVersion": 3, "Modes": [] }"""));

        Assert.Equal(4, config.Modes.Count);
    }

    [Fact]
    public void Repair_is_idempotent()
    {
        var config = AppConfig.CreateDefault();
        config.Normalize();
        var once = ConfigFormat.Serialize(config, null);
        config.Normalize();

        Assert.Equal(once, ConfigFormat.Serialize(config, null));
    }

    [Fact]
    public void A_clone_is_independent()
    {
        var config = AppConfig.CreateDefault();
        var clone = config.Clone();
        clone.Modes[0].Prompt = "changed";
        clone.Providers.Local.Url = "http://other";

        Assert.Equal(DefaultModes.GrammarPrompt, config.Modes[0].Prompt);
        Assert.Equal(ProviderSettings.DefaultLocalUrl, config.Providers.Local.Url);
    }

    [Fact]
    public void New_mode_ids_are_short_and_distinct()
    {
        var ids = Enumerable.Range(0, 50).Select(_ => Mode.NewId()).ToList();

        Assert.All(ids, id => Assert.Matches("^m-[0-9a-f]{6}$", id));
        Assert.Equal(ids.Count, ids.Distinct().Count());
    }

    [Theory]
    [InlineData("sk-ant-api03-abc", CredentialIds.Anthropic)]
    [InlineData("AIzaSyD-example", CredentialIds.Gemini)]
    [InlineData("some-other-key", null)]
    public void Legacy_keys_are_associated_only_when_identifiable(string key, string? expected)
    {
        Assert.Equal(expected, CredentialMigration.Identify(key));
    }

    [Fact]
    public void Second_keys_are_off_by_default_and_filled_in_for_older_files()
    {
        Assert.Equal(1000, AppConfig.CreateDefault().Shortcuts.SecondKeyWaitMs);

        // A file from 2.3 has no second keys. One set by hand keeps its key; the built-in mode then goes without.
        var config = ConfigFormat.ToConfig(ConfigFormat.ParseObject("""
            { "ConfigVersion": 3, "Modes": [
              { "Id": "grammar", "Name": "Grammar only", "Prompt": "x" },
              { "Id": "prompt", "Name": "Generate prompt", "Prompt": "x" },
              { "Id": "m-1", "Name": "Mine", "Prompt": "x", "SecondKey": "g" },
              { "Id": "m-2", "Name": "Other", "Prompt": "x" } ] }
            """));

        Assert.Equal(MainShortcutBehavior.DefaultMode, config.Shortcuts.MainShortcutBehavior);
        Assert.Equal(["", "P", "G", ""], config.Modes.Select(m => m.SecondKey));
    }

    [Theory]
    [InlineData("P", "'Generate prompt' has the same second key")]
    [InlineData("Ctrl+Shift+Alt+V", "Rewrite clipboard uses the same keys")]
    [InlineData("Esc", "Esc cancels")]
    [InlineData("Ctrl", "no main key")]
    public void Second_keys_are_checked_only_while_they_are_in_use(string key, string problem)
    {
        var config = AppConfig.CreateDefault();
        config.Modes[0].SecondKey = key;
        Assert.Empty(config.Validate());

        config.Shortcuts.MainShortcutBehavior = MainShortcutBehavior.SecondKey;
        Assert.Contains(config.Validate(), e => e.Contains(problem, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(99, false)]
    [InlineData(100, true)]
    [InlineData(10_000, true)]
    [InlineData(10_001, false)]
    public void The_wait_for_a_second_key_has_limits(int milliseconds, bool valid)
    {
        var config = AppConfig.CreateDefault();
        config.Shortcuts.MainShortcutBehavior = MainShortcutBehavior.SecondKey;
        config.Shortcuts.SecondKeyWaitMs = milliseconds;

        Assert.Equal(valid, config.Validate().Count == 0);
    }
}
