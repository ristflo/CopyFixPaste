namespace CopyFixPaste.Core;

/// <summary>What a notification reports. Its kind sets its colour.</summary>
internal enum NotificationKind
{
    /// <summary>Done as asked: green. Off with Settings > App > "Show a notification when a rewrite is done".</summary>
    Success,
    /// <summary>Neutral news, such as "Cancelled" or "No changes needed": grey. Off with the same setting.</summary>
    Info,
    /// <summary>The result is on the clipboard but couldn't replace the text: yellow, always shown.</summary>
    ClipboardOnly,
    /// <summary>Something went wrong: red, always shown.</summary>
    Error,
}

/// <summary>The short texts of the notifications that report a problem: what didn't work. Why it happened goes with them as their detail.</summary>
internal static class NotificationTexts
{
    public const string ClipboardOnly = "New text on clipboard";
    /// <summary>There is no text to send: nothing could be copied, or the clipboard holds none.</summary>
    public const string NoText = "No text to rewrite";
    public const string TooLong = "Text too long";
    public const string RewriteFailed = "Rewrite failed";
    /// <summary>There is a result, but it is not on the clipboard.</summary>
    public const string NotCopied = "Result not copied";
    public const string NotPasted = "Result not pasted";
}

/// <param name="ProviderLabel">The effective provider, model and thinking level, as <see cref="RewriteSetup.Label"/> gives it.</param>
internal sealed record SendPreview(string Text, string ProviderLabel, string? SourceApp, bool SourceUncertain);

/// <summary>A mode as the popup lists it.</summary>
internal sealed record ModeChoice(string Id, string Name, string ProviderLabel);

/// <summary>Everything a rewrite shows to or asks of the user.</summary>
internal interface IOperationUi
{
    /// <summary>Where the user finds "Copy last result", for messages such as "Use tray menu > Copy last result."</summary>
    string LastResultCommand => "tray menu > Copy last result";

    /// <summary>True only if the chooser previews both the text and the effective provider.</summary>
    bool ModeChoiceConfirmsSend => false;

    /// <summary>Asks which mode to use (the popup). Returns the mode's ID, or null when cancelled.</summary>
    Task<string?> ChooseModeAsync(SendPreview preview, IReadOnlyList<ModeChoice> modes, CancellationToken cancellationToken);

    /// <summary>Asks before sending a text longer than the character limit.</summary>
    Task<bool> ConfirmLongTextAsync(int length, int threshold, CancellationToken cancellationToken);

    /// <summary>Shows the captured text and provider and asks before anything is sent.</summary>
    Task<bool> ConfirmSendAsync(SendPreview preview, CancellationToken cancellationToken);

    /// <summary>
    /// Asks what to do with a result whose length is suspicious. <paramref name="canPaste"/> offers pasting it.
    /// No answer counts as <see cref="LengthDecision.Discard"/>.
    /// </summary>
    Task<LengthDecision> AskAboutLengthAsync(LengthCheck check, bool canPaste, CancellationToken cancellationToken);

    /// <summary>
    /// Shows a short notification on the monitor of <paramref name="sourceWindow"/>. <paramref name="detail"/> says
    /// why, for a notification whose own text is short (<see cref="NotificationTexts"/>).
    /// </summary>
    void Notify(string message, NotificationKind kind, IntPtr sourceWindow, string? detail = null);

    void LastResultChanged(bool available);

    /// <summary>
    /// Shows (true) or releases (false) the working indicator; calls are paired per operation. <paramref name="estimate"/>
    /// is how long the rewrite probably takes, for the progress bar; null when it is unknown.
    /// </summary>
    void SetBusy(bool busy, TimeSpan? estimate = null);

    /// <summary>
    /// A main shortcut waits for its second key: shows (true) the working indicator standing still, or releases (false)
    /// it; calls are paired per operation. <see cref="SetBusy"/> sets the indicator in motion. Does nothing where no
    /// second key can arrive.
    /// </summary>
    void SetSecondKeyWait(bool waiting) { }

    /// <summary>
    /// The rewrite waits for a network connection (true) or no longer does (false); the working indicator shows a
    /// long wait. Called from any thread, in order.
    /// </summary>
    void SetNetworkWait(bool waiting);
}
