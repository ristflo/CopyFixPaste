using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using CopyFixPaste.Core;
using CopyFixPaste.Services;

namespace CopyFixPaste;

/// <summary>The popup at the pointer that asks which level to use. A click elsewhere or Esc cancels it.</summary>
internal partial class PromptSelectionWindow : Window
{
    private const int PreviewChars = 300;
    private bool _closing;

    public string? SelectedLevel { get; private set; }

    public PromptSelectionWindow(SendPreview preview)
    {
        InitializeComponent();

        ProviderText.Text = preview.ProviderLabel;
        SourceText.Text = $"{preview.Text.Length:N0} characters" + (preview.SourceApp is { Length: > 0 } app ? $" from {app}" : "");
        PreviewText.Text = preview.Text.Length > PreviewChars ? preview.Text[..PreviewChars] + "…" : preview.Text;
        if (preview.SourceUncertain) UncertainText.Visibility = Visibility.Visible;

        foreach (var level in PromptLevels.All)
        {
            // The underscore makes the level's letter the button's access key.
            var button = new Button { Content = "_" + level.Label, Tag = level.Id, Margin = new Thickness(0, 2, 0, 2), Padding = new Thickness(5) };
            button.Click += Level_Click;
            LevelButtons.Children.Add(button);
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

            Activate(); // so that Deactivated fires when the user clicks elsewhere
            Focus();
            Deactivated += (_, _) => Cancel();
        };

        PreviewKeyDown += OnPreviewKeyDown;
    }

    /// <summary>Closes the popup without a selection (also used when the operation is superseded).</summary>
    public void Cancel()
    {
        if (_closing || !IsVisible) return;
        _closing = true;
        try { DialogResult = false; }
        catch (InvalidOperationException) { Close(); }
    }

    private void Place()
    {
        var monitor = WindowPlacement.MonitorForCursor(out var cursor);
        var (work, scale) = WindowPlacement.Describe(monitor);
        var (w, h) = WindowPlacement.PhysicalSize(this, scale);
        var (x, y) = WindowPlacement.Clamp(cursor.X, cursor.Y, w, h, work);
        WindowPlacement.MoveTo(this, x, y);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (LevelFor(e.Key) is not { } level) return;
        e.Handled = true;
        Choose(level);
    }

    /// <summary>A level is chosen with its letter or with its position: A or 1, B or 2, and so on.</summary>
    private static string? LevelFor(Key key)
    {
        for (int i = 0; i < PromptLevels.All.Count; i++)
        {
            var id = PromptLevels.All[i].Id;
            if (key == Key.D1 + i || key == Key.NumPad1 + i || key.ToString() == id) return id;
        }
        return null;
    }

    private void Choose(string level)
    {
        if (_closing) return;
        SelectedLevel = level;
        _closing = true;
        DialogResult = true;
    }

    private void Level_Click(object sender, RoutedEventArgs e) => Choose((string)((Button)sender).Tag);

    private void Cancel_Click(object sender, RoutedEventArgs e) => Cancel();
}
