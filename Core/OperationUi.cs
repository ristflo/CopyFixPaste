namespace CopyFixPaste.Core;

internal enum NotificationKind { Success, Info, Warning, Error }

/// <param name="ProviderLabel">The effective provider, model and thinking level, as <see cref="RewriteSetup.Label"/> gives it.</param>
internal sealed record SendPreview(string Text, string ProviderLabel, string? SourceApp, bool SourceUncertain);

/// <summary>A mode as the popup lists it.</summary>
internal sealed record ModeChoice(string Id, string Name, string ProviderLabel);

/// <summary>Everything a rewrite shows to or asks of the user.</summary>
internal interface IOperationUi
{
    /// <summary>Asks which mode to use (the popup). Returns the mode's ID, or null when cancelled.</summary>
    Task<string?> ChooseModeAsync(SendPreview preview, IReadOnlyList<ModeChoice> modes, CancellationToken cancellationToken);

    /// <summary>Asks before sending a text longer than the character limit.</summary>
    Task<bool> ConfirmLongTextAsync(int length, int threshold, CancellationToken cancellationToken);

    /// <summary>Shows the captured text and provider and asks before anything is sent.</summary>
    Task<bool> ConfirmSendAsync(SendPreview preview, CancellationToken cancellationToken);

    /// <summary>Says at the pointer that the text doesn't fit the model. Nothing was sent; the message says so.</summary>
    void WarnTooLong(string message);

    /// <summary>
    /// Asks what to do with a result whose length is suspicious. <paramref name="canPaste"/> offers pasting it.
    /// No answer counts as <see cref="LengthDecision.Discard"/>.
    /// </summary>
    Task<LengthDecision> AskAboutLengthAsync(LengthCheck check, bool canPaste, CancellationToken cancellationToken);

    void Notify(string message, NotificationKind kind, IntPtr sourceWindow);

    void LastResultChanged(bool available);

    /// <summary>
    /// Shows (true) or releases (false) the working indicator; calls are paired per operation. <paramref name="estimate"/>
    /// is how long the rewrite probably takes, for the progress bar; null when it is unknown.
    /// </summary>
    void SetBusy(bool busy, TimeSpan? estimate = null);
}
