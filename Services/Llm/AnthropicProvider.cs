using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Beta;
using Anthropic.Models.Beta.Messages;
using CopyFixPaste.Core;

namespace CopyFixPaste.Services.Llm;

/// <summary>Claude API through the official Anthropic SDK.</summary>
internal sealed class AnthropicProvider
{
    private const int MaxOutputTokens = 16000;

    private readonly HttpClient? _httpClient;
    private readonly int _maxRetries;
    private readonly string? _baseUrl;
    private readonly object _gate = new();
    private AnthropicClient? _client;
    private string? _clientKey;

    /// <param name="httpClient">Optional transport (tests).</param>
    /// <param name="maxRetries">SDK retries for 429/5xx/connection errors.</param>
    public AnthropicProvider(HttpClient? httpClient = null, int maxRetries = 1, string? baseUrl = null)
    {
        _httpClient = httpClient;
        _maxRetries = maxRetries;
        _baseUrl = baseUrl;
    }

    public async Task<LlmResult> ProcessAsync(string systemPrompt, string userMessage, string model, string apiKey, CancellationToken ct)
    {
        var client = GetClient(apiKey);
        try
        {
            var response = await client.Beta.Messages.Create(new MessageCreateParams
            {
                Model = model,
                MaxTokens = MaxOutputTokens,
                // Server-side refusal fallback; on models without fallback support the request runs unchanged.
                Betas = [AnthropicBeta.ServerSideFallback2026_07_01],
                Fallbacks = new Default(),
                System = systemPrompt,
                Messages = [new BetaUserMessageParam { Content = userMessage }],
            }, ct);

            var texts = new List<string>();
            foreach (var block in response.Content)
            {
                if (block.TryPickText(out var text)) texts.Add(text.Text);
            }

            return ProviderParsers.ParseAnthropic(response.StopReason?.Raw(), texts);
        }
        catch (Exception ex) when (Map(ex, model, ct) is { } failure)
        {
            return failure;
        }
    }

    public async Task<ConnectionCheckResult> CheckAsync(string model, string apiKey, CancellationToken ct)
    {
        var client = GetClient(apiKey);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ProviderDeadlines.Check);
            var info = await client.Models.Retrieve(model, cancellationToken: timeout.Token);
            return new(true, $"The key works and '{info.ID}' is available.");
        }
        catch (Exception ex) when (Map(ex, model, ct) is { } failure)
        {
            return ProviderRouter.CheckFrom(failure, model);
        }
    }

    private AnthropicClient GetClient(string apiKey)
    {
        lock (_gate)
        {
            if (_client is not null && _clientKey == apiKey) return _client;

            // Passing ApiKey means the SDK reads no credential from the environment or profiles.
            var client = new AnthropicClient
            {
                ApiKey = apiKey,
                MaxRetries = _maxRetries,
                Timeout = ProviderDeadlines.Rewrite,
            };
            if (_httpClient is not null) client = (AnthropicClient)client.WithOptions(o => o with { HttpClient = _httpClient });
            if (_baseUrl is not null) client = (AnthropicClient)client.WithOptions(o => o with { BaseUrl = _baseUrl });

            _client = client;
            _clientKey = apiKey;
            return client;
        }
    }

    private static LlmResult? Map(Exception ex, string model, CancellationToken ct) => ex switch
    {
        OperationCanceledException when ct.IsCancellationRequested => LlmResult.Fail(LlmFailure.Cancelled),
        OperationCanceledException => LlmResult.Fail(LlmFailure.Timeout),
        AnthropicUnauthorizedException => LlmResult.Fail(LlmFailure.Unauthorized),
        AnthropicForbiddenException => LlmResult.Fail(LlmFailure.Unauthorized, "permission denied"),
        AnthropicNotFoundException => LlmResult.Fail(LlmFailure.ModelUnavailable, model),
        AnthropicRateLimitException => LlmResult.Fail(LlmFailure.RateLimited),
        Anthropic5xxException => LlmResult.Fail(LlmFailure.ServerError),
        AnthropicBadRequestException => LlmResult.Fail(LlmFailure.BadRequest),
        AnthropicApiException => LlmResult.Fail(LlmFailure.BadRequest),
        AnthropicIOException => LlmResult.Fail(LlmFailure.Network),
        HttpRequestException => LlmResult.Fail(LlmFailure.Network),
        _ => null,
    };
}
