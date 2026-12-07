using CopyFixPaste.Configuration;

namespace CopyFixPaste.Core;

/// <summary>Sends a text with a level prompt to the provider chosen in the settings.</summary>
internal interface ITextProvider
{
    Task<LlmResult> ProcessAsync(string text, string promptTemplate, Settings settings, CancellationToken cancellationToken);
}
