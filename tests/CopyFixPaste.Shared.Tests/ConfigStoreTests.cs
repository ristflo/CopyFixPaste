using System.Text.Json;
using CopyFixPaste.Configuration;
using CopyFixPaste.Core;

namespace CopyFixPaste.Tests;

/// <summary>Loading, saving and migrating the config file, in a temporary folder.</summary>
public sealed class ConfigStoreTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 12, 8, 9, 0, 0, TimeSpan.Zero);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "CopyFixPaste.Tests", "config-" + Guid.NewGuid().ToString("N"));
    private readonly ManualClock _clock = new(Start);

    public ConfigStoreTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private string FilePath => Path.Combine(_dir, ConfigFormat.FileName);

    private ConfigStore Store(string? programPath = @"C:\Apps\CopyFixPaste\CopyFixPaste.exe") => new(FilePath, _clock, programPath);

    private string[] Files(string pattern) => Directory.GetFiles(_dir, pattern);

    [Fact]
    public void A_newer_file_with_null_list_members_still_loads()
    {
        File.WriteAllText(FilePath, """
            { "ConfigVersion": 100, "UpgradeHistory": [{"To": 100, "App": null}],
              "Capture": {"NoKeystrokeApps": [null, " ", "editor.exe"]} }
            """);
        var store = Store();
        var report = store.Load();

        Assert.NotNull(report.NewerVersionWarning);
        Assert.Equal(["editor.exe"], store.Current.Capture.NoKeystrokeApps);
    }

    [Fact]
    public void Duplicate_keys_use_the_backup_on_load_and_are_rejected_on_import()
    {
        var store = Store();
        File.WriteAllText(ConfigStore.BackupPath(FilePath), """{"ConfigVersion":4,"Capture":{"CharacterLimit":123}}""");
        File.WriteAllText(FilePath, """{"ConfigVersion":4,"Capture":{"CharacterLimit":11,"CharacterLimit":12}}""");

        Assert.NotNull(store.Load().Problem);
        Assert.Equal(123, store.Current.Capture.CharacterLimit);
        Assert.ThrowsAny<JsonException>(() => store.ImportFrom(FilePath));
    }

    [Fact]
    public void A_first_start_writes_the_defaults_with_the_header()
    {
        var store = Store();

        var report = store.CreateNew();

        Assert.Null(report.Problem);
        var text = File.ReadAllText(FilePath);
        Assert.StartsWith("// CopyFixPaste settings", text);
        Assert.Contains(@"// Program:  C:\Apps\CopyFixPaste\CopyFixPaste.exe", text);
        Assert.Contains("API keys are not stored here", text);
        Assert.Contains("\"ConfigVersion\": 4", text);
        Assert.Equal(Start, store.Current.CreatedAt);
        Assert.Equal(AppInfo.Version, store.Current.CreatedWithApp);
        Assert.Empty(store.Current.Validate());
    }

    [Fact]
    public void A_saved_config_loads_back_the_same()
    {
        var store = Store();
        store.CreateNew();
        var config = store.Current.Clone();
        config.Modes.Add(new Mode { Id = "m-abc123", Name = "Translate", Prompt = "Translate to German.", Provider = ProviderIds.Gemini,
            Model = "gemini-4-pro", Thinking = ThinkingLevel.High, ExpectedLength = ExpectedLength.Any, ClipboardShortcut = "Ctrl+Shift+Alt+T" });
        config.Shortcuts.MainShortcutBehavior = MainShortcutBehavior.Popup;
        config.Providers.Local.Url = "http://127.0.0.1:8080";
        store.Save(config);

        var loaded = Store();
        var report = loaded.Load();

        Assert.Null(report.Problem);
        Assert.False(report.Migrated);
        Assert.Equal(JsonSerializer.Serialize(config, ConfigFormat.Options), JsonSerializer.Serialize(loaded.Current, ConfigFormat.Options));
        Assert.Equal(ThinkingLevel.High, loaded.Current.FindMode("m-abc123")!.Thinking);
    }

    [Fact]
    public void Enums_are_written_as_names()
    {
        var store = Store();
        store.CreateNew();
        var text = File.ReadAllText(FilePath);

        Assert.Contains("\"MainShortcutBehavior\": \"DefaultMode\"", text);
        Assert.Contains("\"Thinking\": \"Default\"", text);
        Assert.Contains("\"ExpectedLength\": \"Same\"", text);
        Assert.Contains("\"RewriteSelection\": \"Ctrl+Shift+Alt+F\"", text); // readable, not +
    }

    [Fact]
    public void Saving_stamps_the_change_and_keeps_the_creation()
    {
        var store = Store();
        store.CreateNew();
        _clock.Now = Start.AddHours(5);

        store.Save(store.Current.Clone());

        Assert.Equal(Start, store.Current.CreatedAt);
        Assert.Equal(Start.AddHours(5), store.Current.ModifiedAt);
        Assert.Equal(AppInfo.Version, store.Current.ModifiedWithApp);
    }

    [Fact]
    public void Saving_keeps_the_previous_file_as_backup()
    {
        var store = Store();
        store.CreateNew();
        var config = store.Current.Clone();
        config.Providers.Local.Model = "second";

        store.Save(config);

        Assert.True(File.Exists(ConfigStore.BackupPath(FilePath)));
        Assert.Contains("\"Model\": \"second\"", File.ReadAllText(FilePath));
        Assert.DoesNotContain("second", File.ReadAllText(ConfigStore.BackupPath(FilePath)));
        Assert.Empty(Files("*.tmp"));
    }

    [Fact]
    public void Comments_and_trailing_commas_written_by_hand_are_accepted()
    {
        File.WriteAllText(FilePath, """
        // my notes
        {
          "ConfigVersion": 3,
          /* the server */
          "Providers": { "Local": { "Url": "http://127.0.0.1:8080", }, },
        }
        """);

        var store = Store();
        var report = store.Load();

        Assert.Null(report.Problem);
        Assert.Equal("http://127.0.0.1:8080", store.Current.Providers.Local.Url);
        Assert.Equal(4, store.Current.Modes.Count); // a missing section gets its defaults
    }

    [Fact]
    public void Settings_from_a_newer_version_are_kept_through_a_save()
    {
        File.WriteAllText(FilePath, """
        {
          "ConfigVersion": 5,
          "ModifiedWithApp": "99.0.1",
          "FutureSection": { "Answer": 42 },
          "Shortcuts": { "MainShortcutBehavior": "SomethingNew", "FutureShortcut": "Ctrl+Q" },
          "Modes": [ { "Id": "grammar", "Name": "Grammar only", "Prompt": "Fix.", "Thinking": "Extreme", "FutureField": true } ]
        }
        """);
        var original = File.ReadAllText(FilePath);

        var store = Store();
        var report = store.Load();

        Assert.Contains("99.0.1", report.NewerVersionWarning);
        Assert.Equal(MainShortcutBehavior.DefaultMode, store.Current.Shortcuts.MainShortcutBehavior); // unknown name: the default
        Assert.Equal(ThinkingLevel.Default, store.Current.Modes[0].Thinking);
        Assert.Empty(Files("*.v5.bak.jsonc")); // nothing is written until the user saves

        store.Save(store.Current.Clone());

        var saved = File.ReadAllText(FilePath);
        Assert.Contains("\"ConfigVersion\": 5", saved);
        Assert.Contains("\"FutureSection\"", saved);
        Assert.Contains("\"FutureShortcut\": \"Ctrl+Q\"", saved);
        Assert.Contains("\"FutureField\": true", saved);
        Assert.Equal(original, File.ReadAllText(Assert.Single(Files("CopyFixPaste.settings.v5.bak.jsonc"))));
    }

    [Fact]
    public void A_newer_file_saved_by_this_version_does_not_claim_a_newer_app()
    {
        // A newer format that this version saved over: the file names this version as the last to save it.
        File.WriteAllText(FilePath, $$"""
        { "ConfigVersion": 5, "ModifiedWithApp": "{{AppInfo.Version}}" }
        """);
        var report = Store().Load();
        Assert.Equal("These settings were made by a newer CopyFixPaste. Settings this version doesn't know are kept.",
            report.NewerVersionWarning);

        // The app that raised the format is named, even when an older one saved last.
        File.WriteAllText(FilePath, $$"""
        {
          "ConfigVersion": 5,
          "ModifiedWithApp": "{{AppInfo.Version}}",
          "UpgradeHistory": [
            { "From": 2, "To": 3, "At": "2026-11-01T10:00:00+00:00", "App": "2.0" },
            { "From": 4, "To": 5, "At": "2026-12-01T10:00:00+00:00", "App": "99.0" }
          ]
        }
        """);
        Assert.Contains("a newer CopyFixPaste 99.0.", Store().Load().NewerVersionWarning, StringComparison.Ordinal);
    }

    [Fact]
    public void Importing_a_newer_file_says_so()
    {
        var file = Path.Combine(_dir, "newer.jsonc");
        File.WriteAllText(file, """{ "ConfigVersion": 5, "ModifiedWithApp": "99.0" }""");
        var store = Store();
        store.CreateNew();

        Assert.True(store.ImportFrom(file).FromNewerVersion);
        store.ExportTo(file);
        Assert.False(store.ImportFrom(file).FromNewerVersion);
    }

    [Fact]
    public void A_damaged_file_is_kept_and_the_backup_restored()
    {
        var store = Store();
        store.CreateNew();
        var config = store.Current.Clone();
        config.Providers.Local.Model = "first";
        store.Save(config);
        config = store.Current.Clone();
        config.Providers.Local.Model = "second";
        store.Save(config); // "first" is now the backup
        File.WriteAllText(FilePath, "{ this is not json");

        var reloaded = Store();
        var report = reloaded.Load();

        Assert.Equal("first", reloaded.Current.Providers.Local.Model);
        Assert.Contains("restored", report.Problem);
        Assert.Single(Files("CopyFixPaste.settings.damaged-*.jsonc"));
        Assert.Equal("{ this is not json", File.ReadAllText(FilePath)); // untouched until the user saves
    }

    [Fact]
    public void A_damaged_file_without_backup_gives_defaults_and_one_copy()
    {
        File.WriteAllText(FilePath, "\0\0garbage");

        var store = Store();
        var report = store.Load();
        Store().Load(); // the next start reads the same damaged file

        Assert.NotNull(report.Problem);
        Assert.Equal(ProviderSettings.DefaultLocalUrl, store.Current.Providers.Local.Url);
        Assert.Equal("\0\0garbage", File.ReadAllText(FilePath));
        Assert.Single(Files("CopyFixPaste.settings.damaged-*.jsonc"));
    }

    [Fact]
    public void A_missing_file_is_restored_from_its_backup()
    {
        var store = Store();
        store.CreateNew();
        store.Save(store.Current.Clone());
        File.Delete(FilePath);

        var reloaded = Store();
        var report = reloaded.Load();

        Assert.Contains("missing", report.Problem);
        Assert.Equal(4, reloaded.Current.Modes.Count);
    }

    [Fact]
    public void The_1_1_file_is_imported_and_left_unchanged()
    {
        var legacy = Path.Combine(_dir, "settings.json");
        const string legacyText = """{ "SettingsVersion": 2, "GlobalHotkey": "Ctrl+Shift+Alt+G", "ApiKey": "sk-ant-legacy", "PromptSelectionMode": "Popup" }""";
        File.WriteAllText(legacy, legacyText);

        var store = Store();
        var report = store.ImportLegacy(legacy);

        Assert.True(report.Migrated);
        Assert.NotEmpty(report.Notices!);
        Assert.Equal(legacyText, File.ReadAllText(legacy));
        Assert.Equal("sk-ant-legacy", store.Current.LegacyApiKey);
        var written = File.ReadAllText(FilePath);
        Assert.DoesNotContain("sk-ant-legacy", written);
        Assert.DoesNotContain("ApiKey", written);
        Assert.Contains("\"UpgradeHistory\"", written);

        // The next start reads the new file without migrating again, and the notices are still there.
        var next = Store();
        var nextReport = next.Load();
        Assert.False(nextReport.Migrated);
        Assert.Equal(MainShortcutBehavior.Popup, next.Current.Shortcuts.MainShortcutBehavior);
        Assert.Equal(report.Notices!.Count, next.Current.ChangeNotices.Count);
        Assert.Null(next.Current.LegacyApiKey);
    }

    [Fact]
    public void Expired_notices_are_removed_on_the_next_save()
    {
        var legacy = Path.Combine(_dir, "settings.json");
        File.WriteAllText(legacy, """{ "SettingsVersion": 2 }""");
        var store = Store();
        store.ImportLegacy(legacy);
        Assert.NotEmpty(store.Current.ChangeNotices);

        _clock.Now = Start.AddDays(2);
        store.Save(store.Current.Clone());
        Assert.NotEmpty(store.Current.ChangeNotices);

        _clock.Now = Start.AddDays(3);
        store.Save(store.Current.Clone());
        Assert.Empty(store.Current.ChangeNotices);
    }

    [Fact]
    public void Export_leaves_out_the_program_path_and_import_reads_it_back()
    {
        var store = Store();
        store.CreateNew();
        var config = store.Current.Clone();
        config.Modes[0].Prompt = "Exported prompt.";
        store.Save(config);
        var export = Path.Combine(_dir, "export.jsonc");

        store.ExportTo(export);
        var imported = Store().ImportFrom(export);

        Assert.DoesNotContain("// Program:", File.ReadAllText(export));
        Assert.Equal("Exported prompt.", imported.Config.Modes[0].Prompt);
        Assert.Empty(imported.Notices);
        Assert.Empty(imported.Problems);
    }

    [Fact]
    public void Export_leaves_out_machine_state()
    {
        var store = Store();
        store.CreateNew();
        var config = store.Current.Clone();
        config.Installation.AskedAt = Start;
        config.Updates.LastCheck = Start;
        config.Updates.SkippedVersion = "2.1";
        store.Save(config);
        var export = Path.Combine(_dir, "export.jsonc");

        store.ExportTo(export);
        var imported = Store().ImportFrom(export);

        Assert.Null(imported.Config.Installation.AskedAt);
        Assert.Null(imported.Config.Updates.LastCheck);
        Assert.Equal("", imported.Config.Updates.SkippedVersion);
        Assert.Equal(Start, store.Current.Installation.AskedAt); // the saved config keeps them
    }

    [Fact]
    public void Importing_a_1_1_file_reports_its_key_without_putting_it_in_the_config()
    {
        var legacy = Path.Combine(_dir, "old-settings.json");
        File.WriteAllText(legacy, """{ "PromptLevelA": "Typos only.", "ApiKey": "sk-ant-legacy", "PromptSelectionMode": "Hotkeys" }""");
        var store = Store();

        var imported = store.ImportFrom(legacy);
        store.Save(imported.Config);

        Assert.Equal("sk-ant-legacy", imported.LegacyApiKey);
        Assert.DoesNotContain("sk-ant-legacy", File.ReadAllText(FilePath), StringComparison.Ordinal);
    }

    [Fact]
    public void Importing_a_1_1_file_migrates_it_without_the_key()
    {
        var legacy = Path.Combine(_dir, "old-settings.json");
        File.WriteAllText(legacy, """{ "PromptLevelA": "Typos only.", "ApiKey": "sk-ant-legacy", "PromptSelectionMode": "Hotkeys" }""");

        var imported = Store().ImportFrom(legacy);

        Assert.Equal("Typos only.", imported.Config.Modes[0].Prompt);
        Assert.Equal("Ctrl+Shift+1", imported.Config.Modes[0].SelectionShortcut);
        Assert.Null(imported.Config.LegacyApiKey);
        Assert.NotEmpty(imported.Notices);
        Assert.False(File.Exists(FilePath)); // nothing is saved by an import
    }

    [Fact]
    public void Importing_something_that_is_not_a_config_throws()
    {
        var file = Path.Combine(_dir, "list.json");
        File.WriteAllText(file, "[1, 2, 3]");

        Assert.Throws<JsonException>(() => Store().ImportFrom(file));
    }

    // ---------------- Provisional loads (review A-1) ----------------

    private ConfigStore QuickRetryStore() => new(FilePath, _clock, null, TimeSpan.FromMilliseconds(1));

    /// <summary>A saved file with "latest" as the local model, and "older" in its backup.</summary>
    private (string File, string Backup) SaveTwoVersions()
    {
        var store = Store();
        store.CreateNew();
        var config = store.Current.Clone();
        config.Providers.Local.Model = "older";
        store.Save(config);
        config = store.Current.Clone();
        config.Providers.Local.Model = "latest";
        store.Save(config);
        return (File.ReadAllText(FilePath), File.ReadAllText(ConfigStore.BackupPath(FilePath)));
    }

    [Fact]
    public void A_locked_file_is_not_treated_as_damaged_and_state_saves_never_overwrite_it()
    {
        var (file, backup) = SaveTwoVersions();
        var store = QuickRetryStore();
        LoadReport report;
        using (new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            report = store.Load();
        }

        Assert.True(store.IsProvisional);
        Assert.Contains("could not be opened", report.Problem);
        Assert.Equal("older", store.Current.Providers.Local.Model); // the backup, for now
        Assert.Empty(Files("CopyFixPaste.settings.damaged-*.jsonc"));

        Assert.False(store.SaveState(c => c.Updates.LastCheck = Start));
        Assert.False(store.SaveState(c => c.Updates.SkippedVersion = "9.9"));

        Assert.Equal(file, File.ReadAllText(FilePath));
        Assert.Equal(backup, File.ReadAllText(ConfigStore.BackupPath(FilePath)));
        Assert.Equal("9.9", store.Current.Updates.SkippedVersion); // kept in memory
        Assert.Equal(Start, store.Current.Updates.LastCheck);
    }

    [Fact]
    public void A_newer_versions_file_is_not_rewritten_by_a_state_save()
    {
        File.WriteAllText(FilePath, """{ "ConfigVersion": 5, "FutureSection": { "Answer": 42 } }""");
        var bytes = File.ReadAllBytes(FilePath);
        var store = Store();
        store.Load();

        Assert.True(store.IsProvisional);
        Assert.False(store.SaveState(c => c.Updates.LastCheck = Start));
        Assert.Equal(bytes, File.ReadAllBytes(FilePath));
        Assert.False(File.Exists(ConfigStore.BackupPath(FilePath)));
    }

    [Fact]
    public void A_damaged_file_still_restores_the_backup_provisionally()
    {
        SaveTwoVersions();
        File.WriteAllText(FilePath, "{ this is not json");

        var store = Store();
        store.Load();

        Assert.True(store.IsProvisional);
        Assert.Equal("older", store.Current.Providers.Local.Model);
        Assert.Single(Files("CopyFixPaste.settings.damaged-*.jsonc"));
        Assert.False(store.SaveState(c => c.Updates.LastCheck = Start));
        Assert.Equal("{ this is not json", File.ReadAllText(FilePath));
    }

    [Fact]
    public void An_explicit_save_after_a_provisional_load_writes_and_ends_it()
    {
        SaveTwoVersions();
        File.WriteAllText(FilePath, "{ this is not json");
        var store = Store();
        store.Load();

        var config = store.Current.Clone();
        config.Providers.Local.Model = "chosen";
        store.Save(config);

        Assert.False(store.IsProvisional);
        Assert.Contains("\"chosen\"", File.ReadAllText(FilePath));
        Assert.True(store.SaveState(c => c.Updates.SkippedVersion = "9.9"));
        Assert.Contains("\"9.9\"", File.ReadAllText(FilePath));
    }

    [Fact]
    public void A_file_read_normally_is_not_provisional_and_state_is_saved()
    {
        SaveTwoVersions();
        var store = Store();
        store.Load();

        Assert.False(store.IsProvisional);
        Assert.True(store.SaveState(c => c.Updates.SkippedVersion = "9.9"));
        Assert.Contains("\"9.9\"", File.ReadAllText(FilePath));
    }

    [Fact]
    public void An_older_backup_is_not_migrated_onto_the_disk()
    {
        // A 1.1-format backup next to a damaged file: restored and migrated in memory, but nothing is written.
        File.WriteAllText(ConfigStore.BackupPath(FilePath), """{ "PromptLevelA": "Typos only." }""");
        File.WriteAllText(FilePath, "{ damaged");

        var store = Store();
        var report = store.Load();

        Assert.True(report.Migrated);
        Assert.True(store.IsProvisional);
        Assert.Equal("{ damaged", File.ReadAllText(FilePath));
        Assert.Equal("Typos only.", store.Current.Modes[0].Prompt);
    }
}
