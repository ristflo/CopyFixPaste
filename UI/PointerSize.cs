using System.IO;
using System.Security;
using Microsoft.Win32;

namespace CopyFixPaste;

/// <summary>
/// The pointer size the user chose in Settings > Accessibility > Mouse pointer, which the system metric for the cursor
/// doesn't reflect: <c>HKCU\Control Panel\Cursors\CursorBaseSize</c>, in pixels at 96 DPI.
/// </summary>
internal static class PointerSize
{
    public const int DefaultBaseSize = 32;
    public const string CursorsKey = @"Control Panel\Cursors";
    public const string BaseSizeValue = "CursorBaseSize";

    /// <summary>The base size from the Cursors key, or 32 when the key or the value is missing or not a positive DWORD.</summary>
    public static int BaseSize(RegistryKey? cursors) =>
        cursors?.GetValue(BaseSizeValue) is int size && size > 0 ? size : DefaultBaseSize;

    /// <summary>The current user's base size; 32 when it can't be read.</summary>
    public static int BaseSizeForCurrentUser()
    {
        try
        {
            using var cursors = Registry.CurrentUser.OpenSubKey(CursorsKey);
            return BaseSize(cursors);
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            return DefaultBaseSize;
        }
    }

    /// <summary>
    /// The pointer's height in physical pixels: the larger of the system metric (<paramref name="systemHeight"/>, 0 when
    /// unknown) and the user's base size at <paramref name="scale"/>.
    /// </summary>
    public static int CursorHeight(int systemHeight, int baseSize, double scale) =>
        Math.Max(systemHeight, (int)Math.Round(baseSize * scale));
}
