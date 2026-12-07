using System.Text.Json;
using CopyFixPaste.Core;
using CopyFixPaste.Services;

namespace CopyFixPaste.Configuration;

/// <summary>
/// Loads and saves settings. Saves are atomic (temp file + replace, keeping a .bak copy), and
/// <see cref="Current"/> is only replaced after the file was written successfully.
/// </summary>
internal static class SettingsManager
{
    public static readonly string SettingsFolder =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CopyFixPaste");

    public static string SettingsFile => Path.Combine(SettingsFolder, "settings.json");

    private static readonly JsonSerializerOptions FileFormat = new() { WriteIndented = true };

    public static Settings Current { get; private set; } = new();

    /// <summary>Set when the settings file could not be read; shown to the user once at start-up.</summary>
    public static string? LoadProblem { get; private set; }

    public static void Initialize()
    {
        Current = LoadFrom(SettingsFile, out var problem);
        LoadProblem = problem;
    }

    /// <summary>Writes <paramref name="settings"/> to disk and publishes it. Throws on failure.</summary>
    public static void Save(Settings settings)
    {
        SaveTo(SettingsFile, settings);
        Current = settings;
    }

    // Retired model IDs that cannot work any more; migrate them to the current defaults.
    // (Anthropic: Claude 2/3/3.5/3.7, Opus 4/4.1, Sonnet 4/4.5. Gemini: 1.x and 2.0 Flash.)
    private static readonly string[] RetiredAnthropicPrefixes =
    [
        "claude-3-", "claude-2", "claude-instant", "claude-opus-4-0", "claude-opus-4-1", "claude-opus-4-2025",
        "claude-sonnet-4-0", "claude-sonnet-4-2025", "claude-sonnet-4-5",
    ];
    private static readonly string[] RetiredGeminiPrefixes =
        ["gemini-1.0", "gemini-1.5", "gemini-pro", "gemini-2.0-flash"];

    public static Settings LoadFrom(string file, out string? problem)
    {
        problem = null;
        string backup = file + ".bak";

        if (!File.Exists(file))
        {
            if (File.Exists(backup) && TryRead(backup, out var fromBackup))
            {
                problem = "The settings file was missing; the previous saved version was restored.";
                return fromBackup;
            }
            return Migrate(new Settings());
        }

        if (TryRead(file, out var settings)) return settings;

        string damagedCopy = PreserveDamaged(file);
        if (File.Exists(backup) && TryRead(backup, out var restored))
        {
            problem = $"The settings file could not be read. The previous saved version was restored. The damaged file was kept as {damagedCopy}.";
            return restored;
        }

        problem = $"The settings file could not be read and no backup was available, so defaults are in use until you save. The damaged file was kept as {damagedCopy}.";
        return Migrate(new Settings());
    }

    public static void SaveTo(string file, Settings settings)
    {
        var folder = Path.GetDirectoryName(file)!;
        Directory.CreateDirectory(folder);

        var json = JsonSerializer.Serialize(settings, FileFormat);
        string temp = file + ".tmp";

        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(stream))
        {
            writer.Write(json);
            writer.Flush();
            stream.Flush(flushToDisk: true);
        }

        if (File.Exists(file))
            File.Replace(temp, file, file + ".bak", ignoreMetadataErrors: true);
        else
            File.Move(temp, file);
    }

    private static bool TryRead(string path, out Settings settings)
    {
        settings = null!;
        try
        {
            var loaded = JsonSerializer.Deserialize<Settings>(File.ReadAllText(path));
            if (loaded is null) return false;
            settings = Migrate(loaded);
            return true;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Diagnostics.Log("settings", $"read failed: {ex.GetType().Name}");
            return false;
        }
    }

    /// <summary>
    /// Copies the unreadable file aside. The copy is named after the file's last write time, so loading
    /// the same damaged file again (it stays in place until the user saves) makes no second copy.
    /// </summary>
    private static string PreserveDamaged(string file)
    {
        try
        {
            var name = $"settings.damaged-{File.GetLastWriteTime(file):yyyyMMdd-HHmmss}.json";
            var target = Path.Combine(Path.GetDirectoryName(file)!, name);
            if (!File.Exists(target)) File.Copy(file, target);
            return target;
        }
        catch (Exception ex)
        {
            Diagnostics.Log("settings", $"could not preserve damaged file: {ex.GetType().Name}");
            return file;
        }
    }

    /// <summary>Brings settings from any older version up to date. Idempotent.</summary>
    public static Settings Migrate(Settings s)
    {
        // Normalise shortcut strings: "Ctrl+Shift+1" and recorder output "Ctrl+Shift+D1" map to the top-row key.
        s.SelectionHotkey = HotkeyParser.Normalize(s.SelectionHotkey);
        s.ClipboardHotkey = HotkeyParser.Normalize(s.ClipboardHotkey);
        s.HotkeyLevelA = HotkeyParser.Normalize(s.HotkeyLevelA);
        s.HotkeyLevelB = HotkeyParser.Normalize(s.HotkeyLevelB);
        s.HotkeyLevelC = HotkeyParser.Normalize(s.HotkeyLevelC);
        s.HotkeyLevelD = HotkeyParser.Normalize(s.HotkeyLevelD);

        if (string.IsNullOrWhiteSpace(s.AnthropicModel) ||
            RetiredAnthropicPrefixes.Any(p => s.AnthropicModel.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
        {
            s.AnthropicModel = Settings.DefaultAnthropicModel;
        }

        if (string.IsNullOrWhiteSpace(s.GeminiModel) ||
            RetiredGeminiPrefixes.Any(p => s.GeminiModel.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
        {
            s.GeminiModel = Settings.DefaultGeminiModel;
        }

        s.NoCopyKeystrokeApps ??= Settings.DefaultNoCopyKeystrokeApps();
        s.LocalUrl ??= Settings.DefaultLocalUrl;
        s.LocalModel ??= "";
        s.ClaudeCliModel ??= "";
        s.ClaudeCliPath ??= "";
        s.AntigravityCliModel ??= "";
        s.AntigravityCliPath ??= "";
        s.CopyKeystroke ??= Settings.DefaultCopyKeystroke;
        s.PromptSelectionMode ??= Settings.DefaultSelectionMode;
        s.DefaultPromptLevel ??= Settings.DefaultLevel;
        s.LlmProvider ??= Settings.DefaultProvider;
        s.SettingsVersion = Settings.CurrentVersion;
        return s;
    }
}
