using System.Windows;
using System.Windows.Interop;
using static CopyFixPaste.Services.NativeMethods;

namespace CopyFixPaste.Services;

/// <summary>
/// Places WPF windows in physical pixels on a specific monitor, using that monitor's DPI
/// (the app is per-monitor DPI aware via app.manifest).
/// </summary>
internal static class WindowPlacement
{
    public static IntPtr MonitorForWindowOrCursor(IntPtr window)
    {
        if (window != IntPtr.Zero) return MonitorFromWindow(window, MONITOR_DEFAULTTONEAREST);
        GetCursorPos(out var pt);
        return MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST);
    }

    public static IntPtr MonitorForCursor(out POINT cursor)
    {
        GetCursorPos(out cursor);
        return MonitorFromPoint(cursor, MONITOR_DEFAULTTONEAREST);
    }

    public static (RECT Work, double Scale) Describe(IntPtr monitor)
    {
        var info = new MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFO>() };
        GetMonitorInfo(monitor, ref info);
        double scale = GetDpiForMonitor(monitor, 0, out uint dpiX, out _) == 0 && dpiX > 0 ? dpiX / 96.0 : 1.0;
        return (info.rcWork, scale);
    }

    /// <summary>Size of the window's measured content in physical pixels on a monitor with <paramref name="scale"/>.</summary>
    public static (int Width, int Height) PhysicalSize(Window window, double scale) =>
        ((int)Math.Ceiling(window.ActualWidth * scale), (int)Math.Ceiling(window.ActualHeight * scale));

    public static void MoveTo(Window window, int x, int y)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd != IntPtr.Zero) SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
    }

    /// <summary>Keeps a rectangle of the given size inside the work area.</summary>
    public static (int X, int Y) Clamp(int x, int y, int width, int height, RECT work)
    {
        x = Math.Min(x, work.Right - width);
        y = Math.Min(y, work.Bottom - height);
        x = Math.Max(x, work.Left);
        y = Math.Max(y, work.Top);
        return (x, y);
    }
}
