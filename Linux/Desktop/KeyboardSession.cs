using System.Diagnostics.CodeAnalysis;
using CopyFixPaste.Core;
using CopyFixPaste.Services;
using Tmds.DBus.Protocol;

namespace CopyFixPaste.Linux.Desktop;

/// <summary>
/// The permission to press keys in other apps and to use the clipboard. The desktop calls it "Remote Desktop".
/// </summary>
/// <remarks>
/// The desktop can end it, for example when the user stops it in the top bar. <see cref="OpenAsync"/> opens it again,
/// so it is called before every use; the saved permission makes that possible without a dialog.
/// </remarks>
[SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable",
    Justification = "The semaphore holds nothing to free: its wait handle is never used.")]
internal sealed class KeyboardSession(Portal portal, string tokenFile)
{
    private const uint Keyboard = 1;
    private const uint KeepUntilRevoked = 2;

    // Linux key codes. They name positions on the keyboard, not characters; on layouts with C or V elsewhere,
    // such as Dvorak, the Insert keystrokes work.
    private const int KeyLeftCtrl = 29, KeyLeftShift = 42, KeyC = 46, KeyV = 47, KeyInsert = 110;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile string? _handle;

    /// <summary>Called on the bus thread when the desktop ended the session.</summary>
    public event Action? Closed;

    /// <summary>The open session, opening one if needed.</summary>
    /// <exception cref="PermissionException">The user didn't allow it, or only a part.</exception>
    public async Task<string> OpenAsync()
    {
        if (_handle is { } open) return open;
        await _gate.WaitAsync();
        try
        {
            return _handle ?? await OpenNewAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<string> OpenNewAsync()
    {
        var session = await portal.CreateSessionAsync(Portal.RemoteDesktop);
        IDisposable? watch = null;
        try
        {
            bool ended = false;
            watch = await portal.WatchClosedAsync(session, () =>
            {
                Volatile.Write(ref ended, true);
                if (_handle != session) return;
                _handle = null;
                Diagnostics.Log("keyboard", "the desktop ended the session");
                Closed?.Invoke();
            });

            var options = new Dictionary<string, VariantValue>
            {
                ["types"] = VariantValue.UInt32(Keyboard),
                ["persist_mode"] = VariantValue.UInt32(KeepUntilRevoked),
            };
            if (ReadToken() is { } saved) options["restore_token"] = VariantValue.String(saved);
            await portal.RequestAsync(Portal.RemoteDesktop, "SelectDevices", "oa{sv}", options, (ref MessageWriter w) => w.WriteObjectPath(session));
            await portal.CallAsync(Portal.Clipboard, "RequestClipboard", "oa{sv}", (ref MessageWriter w) =>
            {
                w.WriteObjectPath(session);
                w.WriteDictionary(new Dictionary<string, VariantValue>());
            });
            var granted = await portal.RequestAsync(Portal.RemoteDesktop, "Start", "osa{sv}", [], (ref MessageWriter w) =>
            {
                w.WriteObjectPath(session);
                w.WriteString("");
            });

            bool keyboard = granted.TryGetValue("devices", out var devices) && (devices.GetUInt32() & Keyboard) != 0;
            bool clipboard = granted.TryGetValue("clipboard_enabled", out var enabled) && enabled.GetBool();
            if (!keyboard || !clipboard)
            {
                // A saved partial permission would come back without a dialog, so it is dropped.
                ForgetPermission(tokenFile);
                throw new PermissionException(
                    "CopyFixPaste needs both \"Allow Remote Interaction\" and \"Allow Clipboard Access\" in the dialog. Try again.");
            }
            // Each token works once, so the new one replaces it at every start.
            if (granted.TryGetValue("restore_token", out var token)) WriteToken(token.GetString());
            else Diagnostics.Log("keyboard", "the permission was not saved; the dialog comes back at the next start");

            _handle = session;
            if (Volatile.Read(ref ended))
            {
                _handle = null;
                throw new PermissionException("The desktop ended the permission at once. Try again.");
            }
            return session;
        }
        catch
        {
            watch?.Dispose();
            try { await portal.CloseSessionAsync(session); }
            catch (DBusErrorReplyException) { } // the portal closed it already
            throw;
        }
    }

    public Task SendCopyAsync(KeystrokeStyle style) =>
        style == KeystrokeStyle.Insert ? PressAsync(KeyLeftCtrl, KeyInsert) : PressAsync(KeyLeftCtrl, KeyC);

    public Task SendPasteAsync(KeystrokeStyle style) =>
        style == KeystrokeStyle.Insert ? PressAsync(KeyLeftShift, KeyInsert) : PressAsync(KeyLeftCtrl, KeyV);

    private async Task PressAsync(int modifier, int key)
    {
        var session = await OpenAsync();
        await KeyAsync(session, modifier, true);
        try
        {
            await KeyAsync(session, key, true);
            await Task.Delay(20);
            await KeyAsync(session, key, false);
        }
        finally
        {
            await KeyAsync(session, modifier, false); // never leave Ctrl down
        }
    }

    private Task KeyAsync(string session, int code, bool down) =>
        portal.CallAsync(Portal.RemoteDesktop, "NotifyKeyboardKeycode", "oa{sv}iu", (ref MessageWriter w) =>
        {
            w.WriteObjectPath(session);
            w.WriteDictionary(new Dictionary<string, VariantValue>());
            w.WriteInt32(code);
            w.WriteUInt32(down ? 1u : 0u);
        });

    private string? ReadToken() => File.Exists(tokenFile) ? File.ReadAllText(tokenFile).Trim() : null;

    /// <summary>The token opens the session without a dialog, so only the user may read the file.</summary>
    private void WriteToken(string token)
    {
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var writer = new StreamWriter(tokenFile, options);
        writer.Write(token);
    }

    /// <summary>The next start asks again. Returns false when no permission was saved.</summary>
    public static bool ForgetPermission(string tokenFile)
    {
        if (!File.Exists(tokenFile)) return false;
        File.Delete(tokenFile);
        return true;
    }
}
