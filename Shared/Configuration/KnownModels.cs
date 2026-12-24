namespace CopyFixPaste.Configuration;

/// <summary>
/// Model IDs offered in the model lists of Settings, as of December 2026. The lists are editable, so any other ID the
/// account or the CLI accepts can be typed. A local server is asked for its running models instead.
/// </summary>
internal static class KnownModels
{
    private static readonly string[] Claude = ["claude-haiku-5-5", "claude-sonnet-5-5", "claude-opus-5-5", "claude-fable-5-2"];

    public static IReadOnlyList<string> For(string provider) => provider switch
    {
        ProviderIds.Anthropic or ProviderIds.ClaudeCli => Claude,
        ProviderIds.Gemini => [ProviderSettings.DefaultGeminiModel],
        _ => [],
    };
}
