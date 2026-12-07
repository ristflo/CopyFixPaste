using Microsoft.Win32;

namespace CopyFixPaste;

/// <summary>
/// The tray icon in the variant that contrasts with the taskbar: black lines for a light taskbar, white
/// lines for a dark one. Both files are made from Assets\copy-check.svg by tools\make-icons.ps1.
/// </summary>
internal static class TrayIcons
{
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    /// <summary>
    /// True when the Windows mode is Light. The taskbar is dark in every other case, including Windows
    /// versions that have no such setting.
    /// </summary>
    public static bool TaskbarIsLight()
    {
        using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKey);
        return key?.GetValue("SystemUsesLightTheme") is int value && value != 0;
    }

    /// <summary>Loads the image closest to <paramref name="size"/>; the file has one per display scale.</summary>
    public static System.Drawing.Icon Load(bool lightTaskbar, System.Drawing.Size size)
    {
        var file = lightTaskbar ? "tray.ico" : "tray-dark.ico";
        var uri = new Uri($"/CopyFixPaste;component/Assets/{file}", UriKind.Relative);
        using var stream = System.Windows.Application.GetResourceStream(uri).Stream;
        return new System.Drawing.Icon(stream, size);
    }
}
