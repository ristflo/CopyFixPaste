using CopyFixPaste.Configuration;
using CopyFixPaste.Core;

namespace CopyFixPaste.Services.Llm;

/// <summary>
/// Dispatches to the provider selected in settings. Each API provider reads only its own credential,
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
        _anthropic = anthropic ?? new AnthropicProvider();
        _cli = cli ?? new ClaudeCliProvider();
        _agy = agy ?? new AntigravityCliProvider();
    }

    /// <summary>The client used outside tests. See <see cref="LocalhostConnector"/> for the connect callback.</summary>
    public static HttpClient CreateHttpClient() => new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(15),
        ConnectCallback = LocalhostConnector.ConnectAsync,
    });

    public async Task<LlmResult> ProcessAsync(string text, string promptTemplate, Settings settings, CancellationToken ct)
    {
        try
        {
            var result = await SendAsync(PromptFormat.SystemPrompt(promptTemplate), PromptFormat.UserMessage(text), settings, ct);
            return result.IsSuccess ? ProviderParsers.NonEmpty(PromptFormat.Unwrap(result.Text!)) : result;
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

    private async Task<LlmResult> SendAsync(string systemPrompt, string userMessage, Settings settings, CancellationToken ct)
    {
        switch (settings.LlmProvider)
        {
            case Providers.Local:
                return await _local.ProcessAsync(systemPrompt, userMessage, settings.LocalUrl, settings.LocalModel, ct);
            case Providers.Gemini:
            {
                var key = _credentials.Get(CredentialIds.Gemini);
                if (string.IsNullOrWhiteSpace(key)) return LlmResult.Fail(LlmFailure.MissingCredential, "Gemini");
                return await _gemini.ProcessAsync(systemPrompt, userMessage, settings.GeminiModel, key, ct);
            }
            case Providers.Anthropic:
            {
                var key = _credentials.Get(CredentialIds.Anthropic);
                if (string.IsNullOrWhiteSpace(key)) return LlmResult.Fail(LlmFailure.MissingCredential, "Claude API");
                return await _anthropic.ProcessAsync(systemPrompt, userMessage, settings.AnthropicModel, key, ct);
            }
            case Providers.ClaudeCli:
                return await _cli.ProcessAsync(systemPrompt, userMessage, settings, ct);
            case Providers.AntigravityCli:
                return await _agy.ProcessAsync(systemPrompt, userMessage, settings, ct);
            default:
                return LlmResult.Fail(LlmFailure.NotConfigured, "unknown provider");
        }
    }

    /// <summary>
    /// Settings "Check connection": validates the selected provider and model. <paramref name="apiKeyOverride"/>
    /// lets the user test a key typed into Settings before saving it.
    /// </summary>
    public async Task<ConnectionCheckResult> CheckAsync(Settings settings, string? apiKeyOverride, CancellationToken ct)
    {
        try
        {
            switch (settings.LlmProvider)
            {
                case Providers.Local:
                    return await _local.CheckAsync(settings.LocalUrl, settings.LocalModel, ct);
                case Providers.Gemini:
                {
                    var key = Coalesce(apiKeyOverride, _credentials.Get(CredentialIds.Gemini));
                    if (key is null) return new(false, "No Gemini API key entered or saved.");
                    return await _gemini.CheckAsync(settings.GeminiModel, key, ct);
                }
                case Providers.Anthropic:
                {
                    var key = Coalesce(apiKeyOverride, _credentials.Get(CredentialIds.Anthropic));
                    if (key is null) return new(false, "No Claude API key entered or saved.");
                    return await _anthropic.CheckAsync(settings.AnthropicModel, key, ct);
                }
                case Providers.ClaudeCli:
                    return await _cli.CheckAsync(settings, ct);
                case Providers.AntigravityCli:
                    return await _agy.CheckAsync(settings, ct);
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
