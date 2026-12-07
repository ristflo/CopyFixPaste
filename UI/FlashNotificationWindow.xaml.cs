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
        Frame.Background = new SolidColorBrush(kind switch
        {
            NotificationKind.Success => Color.FromArgb(0xEE, 0x2E, 0x6B, 0x3A),
            NotificationKind.Warning => Color.FromArgb(0xEE, 0x7A, 0x5A, 0x12),
            NotificationKind.Error => Color.FromArgb(0xEE, 0x8A, 0x2B, 0x2B),
            _ => Color.FromArgb(0xEE, 0x33, 0x33, 0x33),
        });

        var timer = new DispatcherTimer
        {
            Interval = kind is NotificationKind.Warning or NotificationKind.Error ? TimeSpan.FromSeconds(5) : TimeSpan.FromSeconds(2),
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
