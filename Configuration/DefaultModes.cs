namespace CopyFixPaste.Configuration;

/// <summary>
/// The four built-in modes, which were the levels A–D of CopyFixPaste 1.1. Their IDs are stable and never shown;
/// their prompts can be restored from here.
/// </summary>
internal static class DefaultModes
{
    public const string GrammarId = "grammar";
    public const string ImproveId = "improve";
    public const string ProfessionalId = "professional";
    public const string PromptId = "prompt";

    public const string GrammarPrompt =
        "Fix spelling and obvious grammar mistakes only. Output only the corrected text without any preamble or explanation.";
    public const string ImprovePrompt =
        "Improve the following text, fixing grammar and making it flow better while staying close to the original meaning. Output only the improved text.";
    public const string ProfessionalPrompt =
        "Rewrite the following text in a short, concise, professional but not formal, scientific, or academic style. It should be easy to read and not sound like LLM generated. Output only the rewritten text.";
    public const string PromptPrompt =
        "Analyze the following text and generate a well-structured prompt based on it. Output only the generated prompt without any preamble or explanation.";

    /// <summary>The built-in modes in their default order, as new objects.</summary>
    public static List<Mode> Create() =>
    [
        new() { Id = GrammarId, Name = "Grammar only", Prompt = GrammarPrompt, ExpectedLength = ExpectedLength.Same, SecondKey = DefaultSecondKey(GrammarId) },
        new() { Id = ImproveId, Name = "Improve text", Prompt = ImprovePrompt, ExpectedLength = ExpectedLength.Same, SecondKey = DefaultSecondKey(ImproveId) },
        new() { Id = ProfessionalId, Name = "Professional rewrite", Prompt = ProfessionalPrompt, ExpectedLength = ExpectedLength.Any, SecondKey = DefaultSecondKey(ProfessionalId) },
        new() { Id = PromptId, Name = "Generate prompt", Prompt = PromptPrompt, ExpectedLength = ExpectedLength.Any, SecondKey = DefaultSecondKey(PromptId) },
    ];

    /// <summary>The second key a built-in mode comes with; empty for a mode the user added.</summary>
    public static string DefaultSecondKey(string modeId) => modeId switch
    {
        GrammarId => "G",
        ImproveId => "I",
        ProfessionalId => "R",
        PromptId => "P",
        _ => "",
    };

    /// <summary>The built-in prompt of a built-in mode, or null for a mode the user added.</summary>
    public static string? DefaultPrompt(string modeId) => modeId switch
    {
        GrammarId => GrammarPrompt,
        ImproveId => ImprovePrompt,
        ProfessionalId => ProfessionalPrompt,
        PromptId => PromptPrompt,
        _ => null,
    };
}
