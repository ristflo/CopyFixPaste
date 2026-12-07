using CopyFixPaste.Configuration;
using CopyFixPaste.Core;
using CopyFixPaste.Services;

namespace CopyFixPaste.Tests;

public sealed class SettingsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "CopyFixPaste.Tests", Guid.NewGuid().ToString("N"));
    private string File_ => Path.Combine(_dir, "settings.json");

    public SettingsTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    [Fact]
    public void Legacy_settings_are_migrated()
    {
        File.WriteAllText(File_, """
        {
          "GlobalHotkey": "Ctrl+Shift+Space",
          "HotkeyLevelA": "Ctrl+Shift+1",
          "HotkeyLevelB": "Ctrl+Shift+D2",
          "ApiKey": "sk-ant-legacy",
          "LlmProvider": "Claude",
          "PromptSelectionMode": "Hotkeys"
        }
        """);

        var s = SettingsManager.LoadFrom(File_, out var problem);

        Assert.Null(problem);
        Assert.Equal("Ctrl+Shift+Space", s.SelectionHotkey); // the user's main shortcut is kept
        Assert.Equal("Ctrl+Shift+1", s.HotkeyLevelA);
        Assert.Equal("Ctrl+Shift+2", s.HotkeyLevelB);
        Assert.True(HotkeyParser.TryParse(s.HotkeyLevelA, out var a, out _));
        Assert.Equal(49, a.VirtualKey);
        Assert.Equal(Settings.DefaultAnthropicModel, s.AnthropicModel);
        Assert.Equal(Settings.DefaultGeminiModel, s.GeminiModel);
        Assert.Equal("sk-ant-legacy", s.LegacyApiKey);
        Assert.Equal(Settings.CurrentVersion, s.SettingsVersion);
    }

    [Theory]
    [InlineData("claude-3-5-sonnet-20240620", Settings.DefaultAnthropicModel)]
    [InlineData("claude-sonnet-4-5", Settings.DefaultAnthropicModel)]
    [InlineData("claude-opus-4-8", "claude-opus-4-8")]
    [InlineData("claude-haiku-5-5", "claude-haiku-5-5")]
    public void Retired_anthropic_models_are_replaced(string stored, string expected)
    {
        File.WriteAllText(File_, $$"""{ "AnthropicModel": "{{stored}}" }""");
        Assert.Equal(expected, SettingsManager.LoadFrom(File_, out _).AnthropicModel);
    }

    [Theory]
    [InlineData("gemini-1.5-flash", Settings.DefaultGeminiModel)]
    [InlineData("gemini-3.6-flash", "gemini-3.6-flash")]
    public void Retired_gemini_models_are_replaced(string stored, string expected)
    {
        File.WriteAllText(File_, $$"""{ "GeminiModel": "{{stored}}" }""");
        Assert.Equal(expected, SettingsManager.LoadFrom(File_, out _).GeminiModel);
    }

    [Fact]
    public void New_installs_default_to_haiku_and_a_free_shortcut()
    {
        var s = SettingsManager.LoadFrom(File_, out _); // no file yet
        Assert.Equal("claude-haiku-5-5", s.AnthropicModel);
        Assert.Equal("claude-haiku-5-5", s.ClaudeCliModel);
        Assert.Equal("Ctrl+Shift+Alt+F", s.SelectionHotkey);
        Assert.Equal("Ctrl+Shift+Alt+V", s.ClipboardHotkey);
        Assert.Equal(SelectionModes.Default, s.PromptSelectionMode); // no level popup
        Assert.Equal("B", s.DefaultPromptLevel);                     // Improve text
        Assert.True(s.PasteResult);
        Assert.Empty(s.Validate());
    }

    [Fact]
    public void Saving_never_writes_a_plaintext_key()
    {
        var s = new Settings { LegacyApiKey = null };
        SettingsManager.SaveTo(File_, s);
        Assert.DoesNotContain("ApiKey", File.ReadAllText(File_));
    }

    [Fact]
    public void Damaged_file_recovers_from_backup_and_keeps_a_copy()
    {
        SettingsManager.SaveTo(File_, new Settings { LocalModel = "first" });
        SettingsManager.SaveTo(File_, new Settings { LocalModel = "second" }); // first -> .bak
        File.WriteAllText(File_, "{ this is not json");

        var s = SettingsManager.LoadFrom(File_, out var problem);

        Assert.Equal("first", s.LocalModel);
        Assert.NotNull(problem);
        Assert.Single(Directory.GetFiles(_dir, "settings.damaged-*.json"));
    }

    [Fact]
    public void Damaged_file_without_backup_reports_and_uses_defaults()
    {
        File.WriteAllText(File_, "\0\0garbage");
        var s = SettingsManager.LoadFrom(File_, out var problem);
        Assert.NotNull(problem);
        Assert.Equal(Settings.DefaultLocalUrl, s.LocalUrl);
        Assert.Equal("\0\0garbage", File.ReadAllText(File_)); // not overwritten until the user saves

        // The damaged file stays until the user saves, so the next start reads it again: still one copy.
        SettingsManager.LoadFrom(File_, out _);
        Assert.Single(Directory.GetFiles(_dir, "settings.damaged-*.json"));
    }

    [Fact]
    public void Settings_written_before_the_renames_still_load()
    {
        File.WriteAllText(File_, """
        {
          "GlobalHotkey": "Ctrl+Shift+Alt+G",
          "CopyKeystroke": "Ctrl+Insert",
          "LlmProvider": "Ollama",
          "OllamaUrl": "http://localhost:11434",
          "OllamaModel": "llama3",
          "ActiveModel": "llama3"
        }
        """);

        var s = SettingsManager.LoadFrom(File_, out var problem);

        Assert.Null(problem);
        Assert.Equal("Ctrl+Shift+Alt+G", s.SelectionHotkey);
        Assert.Equal(KeystrokeStyle.Insert, s.KeystrokeStyle);
        Assert.Equal(Providers.Local, s.LlmProvider);
        Assert.Equal("http://localhost:11434", s.LocalUrl);
        Assert.Equal("llama3", s.LocalModel);
        Assert.Empty(s.Validate());
    }

    [Fact]
    public void Saved_file_keeps_the_stored_names()
    {
        SettingsManager.SaveTo(File_, new Settings { LlmProvider = Providers.Local });
        var json = File.ReadAllText(File_);

        foreach (var stored in new[] { "\"GlobalHotkey\"", "\"OllamaUrl\"", "\"OllamaModel\"", "\"CopyKeystroke\"", "\"LlmProvider\": \"Ollama\"" })
            Assert.Contains(stored, json);
        foreach (var codeOnly in new[] { "SelectionHotkey", "LocalUrl", "LocalModel", "KeystrokeStyle", "ActiveModel" })
            Assert.DoesNotContain(codeOnly, json);
    }

    [Fact]
    public void Missing_values_fall_back_to_the_same_defaults_as_a_new_install()
    {
        File.WriteAllText(File_, """
        { "PromptSelectionMode": null, "DefaultPromptLevel": null, "CopyKeystroke": null, "LlmProvider": null, "OllamaUrl": null, "OllamaModel": null }
        """);

        var s = SettingsManager.LoadFrom(File_, out _);
        var defaults = new Settings();

        Assert.Equal(defaults.PromptSelectionMode, s.PromptSelectionMode);
        Assert.Equal(defaults.DefaultPromptLevel, s.DefaultPromptLevel);
        Assert.Equal(defaults.CopyKeystroke, s.CopyKeystroke);
        Assert.Equal(defaults.LlmProvider, s.LlmProvider);
        Assert.Equal(defaults.LocalUrl, s.LocalUrl);
        Assert.Equal(defaults.LocalModel, s.LocalModel);
    }

    [Fact]
    public void Duplicate_active_chords_are_detected_after_normalization()
    {
        var s = new Settings
        {
            PromptSelectionMode = SelectionModes.Hotkeys,
            HotkeyLevelA = "Ctrl+Shift+1",
            HotkeyLevelB = "Shift+Ctrl+D1",
        };
        Assert.Contains(s.Validate(), e => e.Contains("same shortcut"));
    }

    [Fact]
    public void Inactive_level_shortcuts_do_not_count_as_duplicates()
    {
        var s = new Settings
        {
            PromptSelectionMode = SelectionModes.Popup,
            HotkeyLevelA = "Ctrl+Shift+1",
            HotkeyLevelB = "Ctrl+Shift+1",
        };
        Assert.DoesNotContain(s.Validate(), e => e.Contains("same shortcut"));
    }

    [Fact]
    public void Empty_main_shortcuts_are_allowed()
    {
        var s = new Settings { SelectionHotkey = "", ClipboardHotkey = "" };
        Assert.Empty(s.Validate());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void Threshold_must_be_positive(int threshold)
    {
        Assert.Contains(Settings.CharacterLimitError, new Settings { CharCountThreshold = threshold }.Validate());
    }

    [Theory]
    [InlineData("localhost:11434")]
    [InlineData("ftp://localhost")]
    [InlineData("")]
    public void Local_server_url_must_be_http(string url)
    {
        Assert.Contains("The server URL must start with http:// or https://.",
            new Settings { LlmProvider = Providers.Local, LocalUrl = url }.Validate());
    }

    [Fact]
    public void Local_model_is_optional()
    {
        Assert.Empty(new Settings { LlmProvider = Providers.Local, LocalModel = "" }.Validate());
        Assert.Equal("running model", new Settings { LlmProvider = Providers.Local }.ActiveModel);
    }

    [Theory]
    [InlineData("sk-ant-api03-abc", CredentialIds.Anthropic)]
    [InlineData("AIzaSyD-example", CredentialIds.Gemini)]
    [InlineData("some-other-key", null)]
    public void Legacy_keys_are_associated_only_when_identifiable(string key, string? expected)
    {
        Assert.Equal(expected, CredentialMigration.Identify(key));
    }
}
