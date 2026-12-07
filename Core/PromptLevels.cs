namespace CopyFixPaste.Core;

/// <summary>One of the four prompt presets. <see cref="Id"/> is the value stored in the settings.</summary>
internal sealed record PromptLevel(string Id, string Title)
{
    /// <summary>The level as every list and button shows it, for example "B: Improve text".</summary>
    public string Label => $"{Id}: {Title}";
}

internal static class PromptLevels
{
    public static readonly IReadOnlyList<PromptLevel> All =
    [
        new("A", "Grammar only"), new("B", "Improve text"),
        new("C", "Professional rewrite"), new("D", "Generate prompt"),
    ];

    public static bool IsValid(string? id) => All.Any(level => level.Id == id);
}
