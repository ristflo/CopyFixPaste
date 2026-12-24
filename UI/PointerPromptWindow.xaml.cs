using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using CopyFixPaste.Services;
using static CopyFixPaste.Services.NativeMethods;

namespace CopyFixPaste;

/// <summary>
/// A short message with buttons at the pointer, for questions and warnings during a rewrite. A non-activating
/// prompt keeps the keyboard focus in the app the text came from, so a paste afterwards still lands there; it is
/// answered with the mouse. No answer within the timeout, Esc, or a click elsewhere (activating prompt) gives null.
/// </summary>
internal partial class PointerPromptWindow : Window
{
    private readonly bool _activate;
    private readonly TaskCompletionSource<int?> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly DispatcherTimer? _timer;
    private bool _closed;

    /// <param name="buttons">The answers; the result is the index of the one clicked.</param>
    /// <param name="defaultButton">The answer for Enter in an activating prompt, shown in the accent colour, or -1.</param>
    /// <param name="timeout">How long the prompt waits for an answer; null waits until it is answered.</param>
    /// <param name="activate">Whether the prompt takes the keyboard focus.</param>
    public PointerPromptWindow(string message, IReadOnlyList<string> buttons, int defaultButton = -1, TimeSpan? timeout = null,
        bool activate = false)
    {
        InitializeComponent();
        Appearance.Follow(this, alwaysDark: true);
        _activate = activate;
        ShowActivated = activate;
        MessageText.Text = message;

        for (int i = 0; i < buttons.Count; i++)
        {
            int index = i;
            var button = new Button
            {
                Content = buttons[i],
                MinWidth = 80,
                Margin = new Thickness(6, 0, 0, 0),
                IsDefault = activate && i == defaultButton,
                Focusable = activate,
            };
            if (button.IsDefault) button.SetResourceReference(StyleProperty, "AccentButton");
            button.Click += (_, _) => Finish(index);
            Buttons.Children.Add(button);
        }

        if (timeout is { } t)
        {
            _timer = new DispatcherTimer { Interval = t };
            _timer.Tick += (_, _) => Finish(null);
        }

        Loaded += (_, _) =>
        {
            Place();
            // A move to a monitor with a different DPI rescales the window; place it once more afterwards.
            Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                Place();
                Opacity = 1;
            });
            _timer?.Start();
            if (_activate)
            {
                Activate();
                Deactivated += (_, _) => Finish(null);
            }
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != System.Windows.Input.Key.Escape) return;
            e.Handled = true;
            Finish(null);
        };
        Closed += (_, _) =>
        {
            _closed = true;
            Finish(null);
        };
    }

    /// <summary>Shows the prompt and waits for the answer: the button's index, or null.</summary>
    public async Task<int?> AskAsync(CancellationToken cancellationToken)
    {
        using var registration = cancellationToken.Register(() => Dispatcher.BeginInvoke(() => Finish(null)));
        Show();
        return await _answer.Task;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (_activate) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        long exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(exStyle | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW));
    }

    private void Finish(int? answer)
    {
        if (!_answer.TrySetResult(answer)) return;
        _timer?.Stop();
        if (!_closed) Close();
    }

    private void Place()
    {
        var monitor = WindowPlacement.MonitorForCursor(out var cursor);
        var (work, scale) = WindowPlacement.Describe(monitor);
        var (w, h) = WindowPlacement.PhysicalSize(this, scale);
        var (x, y) = WindowPlacement.Clamp(cursor.X, cursor.Y, w, h, work);
        WindowPlacement.MoveTo(this, x, y);
    }
}
