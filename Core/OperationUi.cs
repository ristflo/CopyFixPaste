namespace CopyFixPaste.Core;

internal enum NotificationKind { Success, Info, Warning, Error }

internal sealed record SendPreview(string Text, string ProviderLabel, string? SourceApp, bool SourceUncertain);

/// <summary>Everything a rewrite shows to or asks of the user.</summary>
internal interface IOperationUi
{
    /// <summary>Asks which level to use (popup mode). Returns the level's ID, or null when cancelled.</summary>
    Task<string?> ChooseLevelAsync(SendPreview preview, CancellationToken cancellationToken);

    Task<bool> ConfirmLongTextAsync(int length, int threshold, CancellationToken cancellationToken);

    /// <summary>Shows the captured text and provider and asks before anything is sent.</summary>
    Task<bool> ConfirmSendAsync(SendPreview preview, CancellationToken cancellationToken);

    void Notify(string message, NotificationKind kind, IntPtr sourceWindow);

    void LastResultChanged(bool available);

    /// <summary>Shows (true) or releases (false) the working indicator; calls are paired per operation.</summary>
    void SetBusy(bool busy);
}
