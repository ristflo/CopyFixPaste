using CopyFixPaste.Configuration;

namespace CopyFixPaste.Core;

/// <summary>
/// The provider, model and thinking level a rewrite uses after the mode's "Default" values were resolved. An empty
/// model means the provider's own choice: the running model of a local server, or the CLI's default.
/// </summary>
internal sealed record RewriteSetup(string Provider, string Model, ThinkingLevel Thinking)
{
    /// <summary>For the popup and the confirmation, for example "Claude API · claude-haiku-5-5 · thinking low".</summary>
    public string Label
    {
        get
        {
            var model = Model.Length > 0 ? Model
                : Provider == ProviderIds.Local ? "running model"
                : Provider is ProviderIds.ClaudeCli or ProviderIds.AntigravityCli ? "CLI default"
                : "default model";
            var thinking = ProviderCapabilities.ThinkingLabel(Thinking);
            return thinking.Length > 0
                ? $"{ProviderIds.DisplayName(Provider)} · {model} · {thinking}"
                : $"{ProviderIds.DisplayName(Provider)} · {model}";
        }
    }
}

/// <summary>One rewrite: the text, the mode's prompt and the resolved setup.</summary>
internal sealed record RewriteRequest(string Text, string Prompt, RewriteSetup Setup);

/// <summary>
/// How much a model can take: <see cref="Tokens"/> of context, or <see cref="Characters"/> for a provider whose limit
/// is the prompt's length (the Antigravity CLI's command line). <see cref="MaxOutputTokens"/> is the output cap a
/// provider sets itself, when it has one. <see cref="ThinkingReserve"/> is the room thinking takes from that cap, where
/// thinking tokens count as output (the Claude API).
/// </summary>
internal sealed record ContextLimit(string Model, int? Tokens = null, int? Characters = null, int? MaxOutputTokens = null,
    int ThinkingReserve = 0);

/// <summary>Knows, before anything is sent, how much text the model of a rewrite can take.</summary>
internal interface IContextLimitSource
{
    /// <summary>The limit, or null when it is unknown; then the text is sent and the response is checked instead.</summary>
    Task<ContextLimit?> GetContextLimitAsync(RewriteRequest request, ProviderSettings providers, CancellationToken cancellationToken);
}

/// <summary>Sends a text with a mode's prompt to the provider of the request's setup.</summary>
internal interface ITextProvider : IContextLimitSource
{
    /// <param name="providers">The provider sections, for the server URL, CLI paths and default models.</param>
    Task<LlmResult> ProcessAsync(RewriteRequest request, ProviderSettings providers, CancellationToken cancellationToken);
}
