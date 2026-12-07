namespace CopyFixPaste.Services.Llm;

/// <summary>How long each kind of provider call may take before it is reported as timed out.</summary>
internal static class ProviderDeadlines
{
    /// <summary>A rewrite through an API or the Claude CLI.</summary>
    public static readonly TimeSpan Rewrite = TimeSpan.FromSeconds(90);

    /// <summary>A rewrite by a local model, which can be slow on a long text.</summary>
    public static readonly TimeSpan LocalRewrite = TimeSpan.FromSeconds(120);

    /// <summary>Asking a local server which models are running. It answers in milliseconds when it is up.</summary>
    public static readonly TimeSpan LocalDiscovery = TimeSpan.FromSeconds(3);

    /// <summary>One "Check connection" request to an API, or the CLI's --version.</summary>
    public static readonly TimeSpan Check = TimeSpan.FromSeconds(15);

    /// <summary>The Settings window's limit for a whole connection check.</summary>
    public static readonly TimeSpan CheckOverall = TimeSpan.FromSeconds(30);
}
