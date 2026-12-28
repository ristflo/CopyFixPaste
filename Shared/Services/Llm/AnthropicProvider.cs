using System.Collections.Concurrent;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Beta;
using Anthropic.Models.Beta.Messages;
using CopyFixPaste.Core;

namespace CopyFixPaste.Services.Llm;

/// <summary>Claude API through the official Anthropic SDK.</summary>
internal sealed class AnthropicProvider
{
    /// <summary>The output cap of a rewrite. A text whose rewrite can't fit is refused before it is sent.</summary>
    public const int MaxOutputTokens = 16000;

    // Models with a 200K context; every current one takes 1M.
    private static readonly string[] SmallContextPrefixes =
    [
        "claude-haiku-4", "claude-3", "claude-2", "claude-instant", "claude-opus-4-0", "claude-opus-4-1", "claude-opus-4-5",
        "claude-opus-4-2025", "claude-sonnet-4-0", "claude-sonnet-4-5", "claude-sonnet-4-2025",
    ];

    /// <summary>
    /// How thinking "Off" is sent, from the best to the plainest. Claude Opus 5.5 and Sonnet 5.5 refuse "disabled"
    /// with a 400; Sonnet 5.5 has "between_tools" as its "off" instead. When a model refuses a way, the next one
    /// is used and remembered for that model.
    /// </summary>
    private enum OffRequest { Disabled, BetweenTools, LowEffortOnly, Plain }

    private readonly HttpClient? _httpClient;
    private readonly int _maxRetries;
    private readonly string _baseUrl;
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<string, OffRequest> _offRequests = new(StringComparer.OrdinalIgnoreCase);
    private AnthropicClient? _client;
    private string? _clientKey;

    /// <param name="httpClient">Optional transport (tests).</param>
    /// <param name="maxRetries">SDK retries for 429/5xx/connection errors.</param>
    /// <param name="baseUrl">Another server (tests); null is Anthropic's.</param>
    public AnthropicProvider(HttpClient? httpClient = null, int maxRetries = 1, string? baseUrl = null)
    {
        _httpClient = httpClient;
        _maxRetries = maxRetries;
        _baseUrl = baseUrl ?? "https://api.anthropic.com";
    }

    /// <summary>
    /// The room kept for thinking within <see cref="MaxOutputTokens"/>, whose thinking tokens count as output: a text is
    /// refused before sending when its answer and this reserve don't fit, rather than coming back cut. Default and Off
    /// ask for no thinking of their own.
    /// </summary>
    public static int ThinkingReserve(ThinkingLevel thinking) => thinking switch
    {
        ThinkingLevel.Low => 2_000,
        ThinkingLevel.Medium => 4_000,
        ThinkingLevel.High => 8_000,
        _ => 0,
    };

    public static ContextLimit ContextLimitFor(string model) => new(model,
        Tokens: SmallContextPrefixes.Any(p => model.StartsWith(p, StringComparison.OrdinalIgnoreCase)) ? 200_000 : 1_000_000,
        MaxOutputTokens: MaxOutputTokens);

    public async Task<LlmResult> ProcessAsync(string systemPrompt, string userMessage, string model, ThinkingLevel thinking, string apiKey,
        CancellationToken ct)
    {
        var client = GetClient(apiKey);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(ProviderDeadlines.ForThinking(ProviderDeadlines.Rewrite, thinking));

        OffRequest? off = thinking == ThinkingLevel.Off ? FirstOffRequest(model) : null;
        while (true)
        {
            try
            {
                var response = await client.Beta.Messages.Create(Parameters(systemPrompt, userMessage, model, thinking, off), deadline.Token);

                var texts = new List<string>();
                foreach (var block in response.Content)
                {
                    if (block.TryPickText(out var text)) texts.Add(text.Text);
                }
                // Top-level usage covers only the attempt that produced this message; with a server-side fallback,
                // usage.iterations has the counts of each attempt. The cache fields stay 0 without caching.
                var usage = response.Usage is { } u ? new TokenUsage(u.InputTokens, u.OutputTokens) : null;
                return ProviderParsers.ParseAnthropic(response.StopReason?.Raw(), texts, usage);
            }
            catch (AnthropicBadRequestException ex) when (off is { } current && current != OffRequest.Plain && NamesThinking(ex))
            {
                off = current is OffRequest.Disabled or OffRequest.BetweenTools ? OffRequest.LowEffortOnly : OffRequest.Plain;
                _offRequests[model] = off.Value;
                Diagnostics.Log("anthropic", $"thinking off refused ({current}); retrying with {off}");
            }
            catch (Exception ex) when (Map(ex, model, ct) is { } failure)
            {
                return failure;
            }
        }
    }

    /// <summary>
    /// Claude Opus 5.5 and Claude Fable 5 (5.1, 5.2) refuse "disabled" at every effort level, so they start with low
    /// effort only and need no refused request first; Sonnet 5.5 starts with "between_tools".
    /// </summary>
    private OffRequest FirstOffRequest(string model) =>
        _offRequests.TryGetValue(model, out var known) ? known
        : model.StartsWith("claude-sonnet-5-5", StringComparison.OrdinalIgnoreCase) ? OffRequest.BetweenTools
        : model.StartsWith("claude-opus-5-5", StringComparison.OrdinalIgnoreCase) ||
          model.StartsWith("claude-fable-5", StringComparison.OrdinalIgnoreCase) ? OffRequest.LowEffortOnly
        : OffRequest.Disabled;

    /// <summary>Claude Haiku 5.5 has no server-side refusal fallback, so its requests carry neither the beta nor the field.</summary>
    private static bool HasServerFallback(string model) => !model.StartsWith("claude-haiku-5-5", StringComparison.OrdinalIgnoreCase);

    private static bool NamesThinking(AnthropicServiceException ex) =>
        ex.ApiMessage is { } message &&
        (message.Contains("thinking", StringComparison.OrdinalIgnoreCase) || message.Contains("effort", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The request. Default sends no thinking and no effort, as 1.1 did. Low, Medium and High send adaptive thinking
    /// with that effort; Off sends <paramref name="off"/> with effort low.
    /// </summary>
    private static MessageCreateParams Parameters(string systemPrompt, string userMessage, string model, ThinkingLevel thinking,
        OffRequest? off)
    {
        var parameters = new MessageCreateParams
        {
            Model = model,
            MaxTokens = MaxOutputTokens,
            System = systemPrompt,
            Messages = [new BetaUserMessageParam { Content = userMessage }],
        };
        if (HasServerFallback(model))
        {
            // Server-side refusal fallback; on other models without fallback support the request runs unchanged.
            parameters = parameters with { Betas = [AnthropicBeta.ServerSideFallback2026_07_01], Fallbacks = new Default() };
        }

        switch (thinking)
        {
            case ThinkingLevel.Low or ThinkingLevel.Medium or ThinkingLevel.High:
                parameters = parameters with
                {
                    Thinking = new BetaThinkingConfigAdaptive(),
                    OutputConfig = new BetaOutputConfig
                    {
                        Effort = thinking switch
                        {
                            ThinkingLevel.Low => Effort.Low,
                            ThinkingLevel.Medium => Effort.Medium,
                            _ => Effort.High,
                        },
                    },
                };
                break;
            case ThinkingLevel.Off when off is OffRequest.Disabled:
                parameters = parameters with { Thinking = new BetaThinkingConfigDisabled(), OutputConfig = LowEffort() };
                break;
            case ThinkingLevel.Off when off is OffRequest.BetweenTools:
                parameters = parameters with { Thinking = new BetaThinkingConfigBetweenTools(), OutputConfig = LowEffort() };
                break;
            case ThinkingLevel.Off when off is OffRequest.LowEffortOnly:
                parameters = parameters with { OutputConfig = LowEffort() };
                break;
        }
        return parameters;
    }

    private static BetaOutputConfig LowEffort() => new() { Effort = Effort.Low };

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

            // Passing ApiKey means the SDK reads no credential from the environment or profiles, and passing BaseUrl
            // that it doesn't take ANTHROPIC_BASE_URL, which another tool may have set to its own gateway: the key and
            // the text go to Anthropic only. The client's own timeout is the longest deadline; each rewrite applies its own.
            var client = new AnthropicClient
            {
                ApiKey = apiKey,
                MaxRetries = _maxRetries,
                Timeout = ProviderDeadlines.LongestRewrite,
            };
            if (_httpClient is not null) client = (AnthropicClient)client.WithOptions(o => o with { HttpClient = _httpClient });
            client = (AnthropicClient)client.WithOptions(o => o with { BaseUrl = _baseUrl });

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
