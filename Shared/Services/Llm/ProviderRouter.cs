using CopyFixPaste.Configuration;
using CopyFixPaste.Core;

namespace CopyFixPaste.Services.Llm;

/// <summary>
/// Dispatches a rewrite to the provider of its mode. Each API provider reads only its own credential,
/// so switching providers can never send one provider's key to another.
/// </summary>
internal sealed class ProviderRouter : ITextProvider
{
    private readonly ICredentialStore _credentials;
    private readonly LocalModelProvider _local;
    private readonly GeminiProvider _gemini;
    private readonly AnthropicProvider _anthropic;
    private readonly ClaudeCliProvider _cli;
    private readonly AntigravityCliProvider _agy;

    public ProviderRouter(ICredentialStore credentials, HttpMessageHandler? handler = null,
        AnthropicProvider? anthropic = null, ClaudeCliProvider? cli = null, AntigravityCliProvider? agy = null)
    {
        _credentials = credentials;
        var http = handler is null ? CreateHttpClient() : new HttpClient(handler, disposeHandler: false);
        http.Timeout = Timeout.InfiniteTimeSpan; // deadlines are applied per call
        _local = new LocalModelProvider(http);
        _gemini = new GeminiProvider(http);
        _anthropic = anthropic ?? new AnthropicProvider(http); // the shared client, so its network waits are seen too
        _cli = cli ?? new ClaudeCliProvider();
        _agy = agy ?? new AntigravityCliProvider();
    }

    /// <summary>
    /// The client used outside tests. See <see cref="LocalhostConnector"/> for how it connects, and
    /// <see cref="NetworkWaitHandler"/> for how a rewrite learns that it waits for a connection.
    /// </summary>
    public static HttpClient CreateHttpClient() => new(new NetworkWaitHandler(new SocketsHttpHandler
    {
        // A redirect must never forward the rewrite or provider-specific headers elsewhere.
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(15),
        ConnectCallback = NetworkWaitHandler.ConnectAsync,
        PlaintextStreamFilter = NetworkWaitHandler.ConnectedAsync,
    }));

    public async Task<LlmResult> ProcessAsync(RewriteRequest request, ProviderSettings providers, CancellationToken ct)
    {
        try
        {
            var format = PromptFormat.For(request);
            var result = await SendAsync(request, format, providers, ct);
            if (!result.IsSuccess) return result;
            var unwrapped = ProviderParsers.NonEmpty(format.Unwrap(result.Text!));
            return unwrapped.IsSuccess ? unwrapped with { Usage = result.Usage } : unwrapped;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return LlmResult.Fail(LlmFailure.Cancelled);
        }
        catch (Exception ex)
        {
            Diagnostics.Error("provider", ex);
            return LlmResult.Fail(LlmFailure.InvalidResponse);
        }
    }

    private async Task<LlmResult> SendAsync(RewriteRequest request, PromptFormat format, ProviderSettings providers, CancellationToken ct)
    {
        var (systemPrompt, userMessage) = (format.SystemPrompt, format.UserMessage);
        var setup = request.Setup;
        switch (setup.Provider)
        {
            case ProviderIds.Local:
                return await _local.ProcessAsync(request, format, providers.Local.Url, ct);
            case ProviderIds.Gemini:
            {
                var key = _credentials.Get(CredentialIds.Gemini);
                if (string.IsNullOrWhiteSpace(key)) return LlmResult.Fail(LlmFailure.MissingCredential, "Gemini");
                return await _gemini.ProcessAsync(systemPrompt, userMessage, setup.Model, setup.Thinking, key, ct);
            }
            case ProviderIds.Anthropic:
            {
                var key = _credentials.Get(CredentialIds.Anthropic);
                if (string.IsNullOrWhiteSpace(key)) return LlmResult.Fail(LlmFailure.MissingCredential, "Claude API");
                return await _anthropic.ProcessAsync(systemPrompt, userMessage, setup.Model, setup.Thinking, key, ct);
            }
            case ProviderIds.ClaudeCli:
                return await _cli.ProcessAsync(systemPrompt, userMessage, providers.ClaudeCli.Path, setup.Model, setup.Thinking, ct);
            case ProviderIds.AntigravityCli:
                return await _agy.ProcessAsync(systemPrompt, userMessage, providers.AntigravityCli.Path, setup.Model, setup.Thinking, ct);
            default:
                return LlmResult.Fail(LlmFailure.NotConfigured, "unknown provider");
        }
    }

    /// <summary>
    /// What the model of a rewrite can take. A local server is asked; the APIs' limits are known per model. For the
    /// Claude CLI with its own default model the smaller 200K context is assumed, and its answers stop at the CLI's
    /// own output cap. The Antigravity CLI's limit is the command line's, less what escaping this text adds.
    /// </summary>
    public async Task<ContextLimit?> GetContextLimitAsync(RewriteRequest request, ProviderSettings providers, CancellationToken ct)
    {
        var setup = request.Setup;
        var format = PromptFormat.For(request);
        try
        {
            return setup.Provider switch
            {
                ProviderIds.Local => await _local.GetContextLimitAsync(providers.Local.Url, setup.Model, ct),
                ProviderIds.Gemini => new ContextLimit(setup.Model, Tokens: GeminiProvider.ContextTokens),
                ProviderIds.Anthropic => AnthropicProvider.ContextLimitFor(setup.Model) with
                {
                    ThinkingReserve = AnthropicProvider.ThinkingReserve(setup.Thinking),
                },
                ProviderIds.ClaudeCli => setup.Model.Length > 0
                    ? AnthropicProvider.ContextLimitFor(setup.Model) with { MaxOutputTokens = ClaudeCliProvider.MaxOutputTokens }
                    : new ContextLimit("the Claude CLI's default model", Tokens: 200_000, MaxOutputTokens: ClaudeCliProvider.MaxOutputTokens),
                ProviderIds.AntigravityCli => new ContextLimit(setup.Model.Length > 0 ? setup.Model : "the Antigravity CLI",
                    Characters: AntigravityCliProvider.MaxPromptLength - AntigravityCliProvider.EscapeOverhead(
                        AntigravityCliProvider.Prompt(format.SystemPrompt, format.UserMessage))),
                _ => null,
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // An unknown limit only means the response is checked instead.
            Diagnostics.Error("context", ex);
            return null;
        }
    }

    /// <summary>
    /// Settings "Check connection" for one provider and its model. <paramref name="apiKeyOverride"/> lets the user
    /// test a key typed into Settings before saving it.
    /// </summary>
    public async Task<ConnectionCheckResult> CheckAsync(string provider, ProviderSettings providers, string? apiKeyOverride,
        CancellationToken ct)
    {
        try
        {
            switch (provider)
            {
                case ProviderIds.Local:
                    return await _local.CheckAsync(providers.Local.Url, providers.Local.Model, ct);
                case ProviderIds.Gemini:
                {
                    var key = Coalesce(apiKeyOverride, _credentials.Get(CredentialIds.Gemini));
                    if (key is null) return new(false, "No Gemini API key entered or saved.");
                    return await _gemini.CheckAsync(providers.Gemini.Model, key, ct);
                }
                case ProviderIds.Anthropic:
                {
                    var key = Coalesce(apiKeyOverride, _credentials.Get(CredentialIds.Anthropic));
                    if (key is null) return new(false, "No Claude API key entered or saved.");
                    return await _anthropic.CheckAsync(providers.ClaudeApi.Model, key, ct);
                }
                case ProviderIds.ClaudeCli:
                    return await _cli.CheckAsync(providers.ClaudeCli.Path, ct);
                case ProviderIds.AntigravityCli:
                    return await _agy.CheckAsync(providers.AntigravityCli.Path, ct);
                default:
                    return new(false, "Choose a provider.");
            }
        }
        catch (OperationCanceledException)
        {
            return new(false, "The check timed out.");
        }
        catch (Exception ex)
        {
            Diagnostics.Error("check", ex);
            return new(false, "The check failed unexpectedly.");
        }
    }

    /// <summary>The models a local server has running, for the model list in Settings. Only reads.</summary>
    public async Task<IReadOnlyList<string>> ListLocalModelsAsync(string serverUrl, CancellationToken ct)
    {
        try
        {
            return await _local.ListRunningAsync(serverUrl, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Diagnostics.Error("models", ex);
            return [];
        }
    }

    private static string? Coalesce(string? a, string? b) =>
        !string.IsNullOrWhiteSpace(a) ? a.Trim() : !string.IsNullOrWhiteSpace(b) ? b.Trim() : null;

    public static ConnectionCheckResult CheckFrom(LlmResult failure, string model) => failure.Failure switch
    {
        LlmFailure.ModelUnavailable => new(false, $"Model '{model}' is not available to this account."),
        LlmFailure.Unauthorized => new(false, "The API key was rejected."),
        LlmFailure.RateLimited => new(false, "Rate limited or out of quota. The key works, but try again later."),
        LlmFailure.Network => new(false, "Can't reach the provider."),
        _ => new(false, failure.UserMessage),
    };
}
