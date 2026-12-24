using System.Security;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using CopyFixPaste.Services;
using Microsoft.Win32;

namespace CopyFixPaste;

/// <summary>The palettes of the windows; each has its file, <c>UI\Palette.*.xaml</c>.</summary>
internal enum Palette
{
    Light,
    Dark,
    HighContrast,
}

/// <summary>
/// Gives a window the colours Windows is set to, and changes them while it is open: a contrast theme, or else the app
/// mode (light or dark). The windows at the pointer are dark in both modes. <c>Theme.xaml</c> uses the colours by name
/// only, so a change exchanges one resource dictionary.
/// </summary>
internal static class Appearance
{
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    /// <summary>What Windows is set to now.</summary>
    public static Palette Current(bool alwaysDark = false) => Choose(SystemParameters.HighContrast, alwaysDark || !AppsUseLightTheme());

    /// <summary>A contrast theme comes before the app mode.</summary>
    internal static Palette Choose(bool highContrast, bool dark) =>
        highContrast ? Palette.HighContrast : dark ? Palette.Dark : Palette.Light;

    /// <summary>
    /// Applies the current palette, and again after each change in Windows until the window is closed. Call it in the
    /// constructor, after <c>InitializeComponent</c>.
    /// </summary>
    /// <param name="alwaysDark">For the windows at the pointer.</param>
    /// <param name="changed">Runs after a change, for what is drawn or listed with colours of its own.</param>
    public static void Follow(Window window, bool alwaysDark = false, Action? changed = null)
    {
        var shown = Current(alwaysDark);
        Apply(window, shown);

        // SystemEvents holds its listeners for the life of the process, so only a window that is really open listens.
        window.SourceInitialized += (_, _) =>
        {
            SetTitleBar(window, shown);
            SystemEvents.UserPreferenceChanged += OnPreferenceChanged;
        };
        window.Closed += (_, _) => SystemEvents.UserPreferenceChanged -= OnPreferenceChanged;

        // Later, on the window's thread: WPF then has read the new system colours, too.
        void OnPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
        {
            if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.Accessibility
                or UserPreferenceCategory.VisualStyle)
                window.Dispatcher.BeginInvoke(DispatcherPriority.Background, Refresh);
        }

        void Refresh()
        {
            var palette = Current(alwaysDark);
            // One contrast theme can follow another, so that palette is always read again.
            if (palette == shown && palette != Palette.HighContrast) return;
            shown = palette;
            Apply(window, palette);
            SetTitleBar(window, palette);
            changed?.Invoke();
        }
    }

    /// <summary>Puts a palette on top of the window's resources, in place of the one put there before.</summary>
    internal static void Apply(Window window, Palette palette)
    {
        var dictionaries = window.Resources.MergedDictionaries;
        var colours = Load(palette);
        int old = dictionaries.ToList().FindIndex(d => d is PaletteDictionary);
        if (old >= 0) dictionaries[old] = colours;
        else dictionaries.Add(colours);
    }

    /// <summary>Reads the palette's file; for a contrast theme this reads the system colours of this moment.</summary>
    internal static ResourceDictionary Load(Palette palette) =>
        new PaletteDictionary { Source = new Uri($"/CopyFixPaste;component/UI/Palette.{palette}.xaml", UriKind.Relative) };

    /// <summary>Marks the dictionary that <see cref="Apply"/> put in place.</summary>
    private sealed class PaletteDictionary : ResourceDictionary;

    /// <summary>False only when the app mode is Dark: Windows versions without the setting are light.</summary>
    private static bool AppsUseLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKey);
            return key?.GetValue("AppsUseLightTheme") is not 0;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            return true;
        }
    }

    /// <summary>Windows draws the title bar; it is dark only when the window asks. Older versions of Windows 10 ignore this.</summary>
    private static void SetTitleBar(Window window, Palette palette)
    {
        if (window.WindowStyle == WindowStyle.None) return;
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        int dark = palette == Palette.Dark ? 1 : 0;
        _ = NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
    }
}
