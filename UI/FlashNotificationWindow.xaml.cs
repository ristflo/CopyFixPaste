using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using CopyFixPaste.Core;
using CopyFixPaste.Services;
using static CopyFixPaste.Services.NativeMethods;

namespace CopyFixPaste;

/// <summary>Non-activating status flash shown on the monitor of the window the text came from.</summary>
internal partial class FlashNotificationWindow : Window
{
    private const int MarginPx = 20;
    private readonly IntPtr _sourceWindow;

    public FlashNotificationWindow(string message, NotificationKind kind, IntPtr sourceWindow)
    {
        InitializeComponent();
        _sourceWindow = sourceWindow;
        NotificationText.Text = message;
        var (background, foreground) = Palette(kind);
        Frame.Background = new SolidColorBrush(background);
        NotificationText.Foreground = new SolidColorBrush(foreground);

        var timer = new DispatcherTimer
        {
            Interval = kind switch
            {
                NotificationKind.Error => TimeSpan.FromSeconds(4),
                NotificationKind.ClipboardOnly => TimeSpan.FromSeconds(3),
                _ => TimeSpan.FromSeconds(2),
            },
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            Close();
        };

        Loaded += (_, _) =>
        {
            Place();
            Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                Place();
                Opacity = 1;
            });
            timer.Start();
        };
    }

    /// <summary>
    /// Muted colours, slightly see-through: a forest green, a soft sand yellow with dark text, a brick red and a
    /// grey. Each text has a contrast of at least 4.5:1 on its colour.
    /// </summary>
    internal static (Color Background, Color Foreground) Palette(NotificationKind kind) => kind switch
    {
        NotificationKind.Success => (Color.FromArgb(0xEE, 0x2E, 0x6B, 0x3A), Colors.White),
        NotificationKind.ClipboardOnly => (Color.FromArgb(0xF2, 0xDD, 0xC2, 0x6E), Color.FromRgb(0x3D, 0x32, 0x12)),
        NotificationKind.Error => (Color.FromArgb(0xEE, 0xB0, 0x4A, 0x45), Colors.White),
        _ => (Color.FromArgb(0xEE, 0x33, 0x33, 0x33), Colors.White),
    };

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        long exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(exStyle | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW));
    }

    private void Place()
    {
        var monitor = WindowPlacement.MonitorForWindowOrCursor(_sourceWindow);
        var (work, scale) = WindowPlacement.Describe(monitor);
        var (w, h) = WindowPlacement.PhysicalSize(this, scale);
        int margin = (int)Math.Round(MarginPx * scale);
        var (x, y) = WindowPlacement.Clamp(work.Right - w - margin, work.Bottom - h - margin, w, h, work);
        WindowPlacement.MoveTo(this, x, y);
    }
}
