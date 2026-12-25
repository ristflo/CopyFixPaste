using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace CopyFixPaste.Configuration;

/// <summary>
/// How the config is written and read: indented JSON after a generated header comment. Comments and trailing
/// commas are accepted when reading, so a hand-edited file still loads; saving rewrites the file, and only the
/// header survives.
/// </summary>
internal static class ConfigFormat
{
    public const string FileName = "CopyFixPaste.settings.jsonc";

    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        // The file is read by people, not by a browser: "Ctrl+Shift+Alt+F" and "ü" stay as they are instead of
        // + escapes. Quotes, backslashes and control characters are still escaped.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new LenientEnumConverterFactory() },
    };

    public static readonly JsonDocumentOptions DocumentOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowDuplicateProperties = false,
        AllowTrailingCommas = true,
    };

    /// <summary>
    /// The header comment. <paramref name="programPath"/> is the exe that wrote the live file; exports leave it
    /// out, because it means nothing on another machine.
    /// </summary>
    public static string Header(string? programPath)
    {
        var text = new StringBuilder();
        text.AppendLine("// CopyFixPaste settings");
        bool windows = OperatingSystem.IsWindows();
        text.AppendLine("// CopyFixPaste " + (windows ? "is a Windows tray app that rewrites" : "rewrites") + " selected or copied text with an AI model");
        text.AppendLine("// (local model, Claude, Gemini) from global keyboard shortcuts.");
        if (!string.IsNullOrEmpty(programPath)) text.AppendLine("// Program:  " + programPath);
        text.AppendLine("// Website, documentation and updates: " + AppInfo.RepositoryUrl);
        if (windows)
        {
            text.AppendLine("// Change these settings in the app: tray icon > Settings. Saving there rewrites this file; only this");
            text.AppendLine("// header is kept, other comments are not. API keys are not stored here but in Windows Credential Manager.");
        }
        else
        {
            text.AppendLine("// The app on Linux has no settings window yet: change this file, then start the app again.");
            text.AppendLine("// API keys are not stored here but in the desktop's password store: copyfixpaste --set-key claude (or gemini).");
        }
        text.AppendLine("// \"ConfigVersion\" is the version of this file's format, independent of the app version.");
        return text.ToString();
    }

    public static string Serialize(AppConfig config, string? programPath) =>
        Header(programPath) + JsonSerializer.Serialize(config, Options) + Environment.NewLine;

    /// <summary>Parses a settings file of any version into a JSON object. Throws <see cref="JsonException"/> when it isn't one.</summary>
    public static JsonObject ParseObject(string text) =>
        JsonNode.Parse(text, documentOptions: DocumentOptions) as JsonObject ?? throw new JsonException("The settings file is not a JSON object.");

    /// <summary>Turns a migrated JSON object into the config and repairs its structure.</summary>
    public static AppConfig ToConfig(JsonObject document)
    {
        var config = document.Deserialize<AppConfig>(Options) ?? throw new JsonException("The settings file is empty.");
        config.Normalize();
        AddDefaultSecondKeys(document, config);
        return config;
    }

    /// <summary>Gives the built-in modes of a file without second keys their default ones, unless another mode has the key.</summary>
    private static void AddDefaultSecondKeys(JsonObject document, AppConfig config)
    {
        if (document["Modes"] is not JsonArray modes) return;
        foreach (var entry in modes.OfType<JsonObject>().Where(m => !m.ContainsKey(nameof(Mode.SecondKey))))
        {
            if (entry["Id"] is not JsonValue value || !value.TryGetValue<string>(out var id) || config.FindMode(id) is not { } mode) continue;
            var key = DefaultModes.DefaultSecondKey(id);
            if (!config.Modes.Any(m => m.SecondKey == key)) mode.SecondKey = key;
        }
    }
}

/// <summary>
/// Writes enums by name and reads them without case. A name this version doesn't know, written by a newer one,
/// reads as the default value instead of making the whole file unreadable.
/// </summary>
internal sealed class LenientEnumConverterFactory : JsonConverterFactory
{
    public override bool CanConvert(Type typeToConvert) => typeToConvert.IsEnum;

    public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options) =>
        (JsonConverter)Activator.CreateInstance(typeof(LenientEnumConverter<>).MakeGenericType(typeToConvert))!;

    private sealed class LenientEnumConverter<T> : JsonConverter<T> where T : struct, Enum
    {
        public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String &&
                Enum.TryParse<T>(reader.GetString(), ignoreCase: true, out var value) && Enum.IsDefined(value))
            {
                return value;
            }
            reader.Skip();
            return default;
        }

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) => writer.WriteStringValue(value.ToString());
    }
}
