namespace CopyFixPaste.Core;

internal enum LlmFailure
{
    None,
    Cancelled,
    Timeout,
    NotConfigured,
    MissingCredential,
    Network,
    Unauthorized,
    RateLimited,
    ModelUnavailable,
    BadRequest,
    ServerError,
    Blocked,
    Incomplete,
    Empty,
    InvalidResponse,
    CliNotFound,
    CliNotLoggedIn,
    CliFailed,
    /// <summary>The local server does not answer, or it has no model in memory.</summary>
    NoModelRunning,
    /// <summary>The local server answered, but not with the list of its running models.</summary>
    ModelListFailed,
    /// <summary>The local server is still loading its model.</summary>
    ModelLoading,
    /// <summary>The local server rejected the chat request for every running model.</summary>
    ModelNotUsable,
}

/// <summary>
/// The tokens a provider reports for one request. Output includes thinking tokens where the provider counts them
/// separately (Gemini's "thoughtsTokenCount"), since they are billed as output.
/// </summary>
internal sealed record TokenUsage(long InputTokens, long OutputTokens);

/// <summary>
/// Either completed text or a failure category. Only a successful result may reach the clipboard.
/// <see cref="Detail"/> is a short, safe hint (status code, finish reason, model name, server address) —
/// never a raw response body, stderr or prompt content. <see cref="Usage"/> is the provider's own token count, when
/// it reports one, for the statistics.
/// </summary>
internal sealed record LlmResult(string? Text, LlmFailure Failure, string? Detail = null, TokenUsage? Usage = null)
{
    public bool IsSuccess => Failure == LlmFailure.None && Text is not null;

    public static LlmResult Ok(string text, TokenUsage? usage = null) => new(text, LlmFailure.None, Usage: usage);

    public static LlmResult Fail(LlmFailure failure, string? detail = null) => new(null, failure, detail);

    /// <summary>Why it failed, in one sentence: the detail of the Error notification, shown in the tray icon's tooltip.</summary>
    public string UserMessage => Failure switch
    {
        LlmFailure.None => "Done",
        LlmFailure.Cancelled => "Cancelled",
        LlmFailure.Timeout => "The provider timed out.",
        LlmFailure.NotConfigured => $"Provider not configured{Suffix()}",
        LlmFailure.MissingCredential => $"No API key saved for {Detail ?? "this provider"}. Add one in Settings.",
        LlmFailure.Network => "Can't reach the provider. Check the connection or URL.",
        LlmFailure.Unauthorized => "The provider rejected the API key.",
        LlmFailure.RateLimited => "Rate limit or quota reached. Try again shortly.",
        LlmFailure.ModelUnavailable => $"Model not available{Suffix()}. Choose another model in Settings.",
        LlmFailure.BadRequest => $"The provider rejected the request{Suffix()}.",
        LlmFailure.ServerError => "The provider had an error. Try again.",
        LlmFailure.Blocked => $"The provider blocked the response{Suffix()}.",
        LlmFailure.Incomplete => $"Incomplete response{Suffix()}. Nothing was changed.",
        LlmFailure.Empty => "The provider returned an empty response.",
        LlmFailure.InvalidResponse => "Unexpected response from the provider.",
        LlmFailure.CliNotFound => $"{Detail ?? "The CLI"} not found. Install it or set its path in Settings.",
        LlmFailure.CliNotLoggedIn => $"{Detail ?? "The CLI"} needs a sign-in. Run {CliCommand()} once in a terminal and sign in.",
        LlmFailure.CliFailed => $"The CLI failed{Suffix()}.",
        LlmFailure.NoModelRunning => $"No model is running{At()}. Start one and try again.",
        LlmFailure.ModelListFailed => $"The local server didn't say which models are running{Suffix()}, so nothing was sent. Check its URL and its log.",
        LlmFailure.ModelLoading => $"The model{At()} is still loading. Try again shortly.",
        LlmFailure.ModelNotUsable => $"The running model{Suffix()} can't rewrite text. Load a chat model and try again.",
        _ => "Provider error",
    };

    private string Suffix() => string.IsNullOrEmpty(Detail) ? "" : $" ({Detail})";

    private string At() => string.IsNullOrEmpty(Detail) ? "" : $" at {Detail}";

    /// <summary>The command that starts the CLI named in <see cref="Detail"/>.</summary>
    private string CliCommand() => Detail switch
    {
        "Claude CLI" => "'claude'",
        "Antigravity CLI" => "'agy'",
        _ => "it",
    };
}

/// <summary>Outcome of the Settings "Check connection" action.</summary>
internal sealed record ConnectionCheckResult(bool Success, string Message);
