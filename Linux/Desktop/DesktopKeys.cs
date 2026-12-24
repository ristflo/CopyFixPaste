using CopyFixPaste.Core;
using CopyFixPaste.Services;
using Tmds.DBus.Protocol;

namespace CopyFixPaste.Linux.Desktop;

/// <summary>Copy and paste keystrokes through the portal.</summary>
internal sealed class DesktopKeys(Shortcuts shortcuts, KeyboardSession keyboard, PortalClipboard clipboard) : IDesktopKeys
{
    private static readonly TimeSpan PasteTimeout = TimeSpan.FromSeconds(1.5);

    private long _lastCopy;

    /// <summary>
    /// True shortly after the copy keystroke. Ctrl+C reaches this app as an interrupt when its own terminal is in
    /// front, and then must not end it.
    /// </summary>
    public bool JustCopied => Volatile.Read(ref _lastCopy) is not 0 and var sent &&
        TimeProvider.System.GetElapsedTime(sent) < TimeSpan.FromSeconds(1);

    public Task<bool> WaitForReleaseAsync(TimeSpan timeout, CancellationToken ct) => shortcuts.WaitForReleaseAsync(timeout, ct);

    public Task<bool> SendCopyAsync(KeystrokeStyle style)
    {
        Volatile.Write(ref _lastCopy, TimeProvider.System.GetTimestamp());
        return TryAsync(() => keyboard.SendCopyAsync(style));
    }

    public async Task<bool> SendPasteAsync(KeystrokeStyle style, CancellationToken ct)
    {
        int before = clipboard.Transfers;
        return await TryAsync(() => keyboard.SendPasteAsync(style)) && await clipboard.WaitForTransferAsync(before, PasteTimeout, ct);
    }

    private static async Task<bool> TryAsync(Func<Task> send)
    {
        try
        {
            await send();
            return true;
        }
        catch (Exception ex) when (ex is DBusErrorReplyException or PermissionException)
        {
            Diagnostics.Error("keyboard", ex);
            return false;
        }
    }
}
