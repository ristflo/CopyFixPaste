using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Threading;
using CopyFixPaste.Core;
using CopyFixPaste.Services;

namespace CopyFixPaste;

/// <summary>
/// The popup at the pointer that asks which mode to use. Each mode shows the provider and model it would use. A
/// digit (first nine modes) or the mode's underlined letter chooses it; a click elsewhere or Esc cancels.
/// </summary>
internal partial class PromptSelectionWindow : Window
{
    private const int PreviewChars = 300;

    private readonly IReadOnlyList<ModeChoice> _modes;
    private readonly List<ModeAccessKey> _keys;
    private bool _closing;

    public string? SelectedModeId { get; private set; }

    /// <summary>The first 300 characters and "…", never cutting an emoji or another surrogate pair in half.</summary>
    internal static string Preview(string text)
    {
        if (text.Length <= PreviewChars) return text;
        int cut = char.IsHighSurrogate(text[PreviewChars - 1]) ? PreviewChars - 1 : PreviewChars;
        return text[..cut] + "…";
    }

    public PromptSelectionWindow(SendPreview preview, IReadOnlyList<ModeChoice> modes)
    {
        InitializeComponent();
        Appearance.Follow(this, alwaysDark: true);
        _modes = modes;
        _keys = ModeAccessKeys.Assign([.. modes.Select(m => m.Name)]);

        SourceText.Text = $"{preview.Text.Length:N0} characters" + (preview.SourceApp is { Length: > 0 } app ? $" from {app}" : "");
        PreviewText.Text = Preview(preview.Text);
        if (preview.SourceUncertain) UncertainText.Visibility = Visibility.Visible;

        for (int i = 0; i < modes.Count; i++)
        {
            var button = new Button
            {
                Content = ButtonContent(modes[i], _keys[i]),
                Tag = modes[i].Id,
                Margin = new Thickness(0, 2, 0, 2),
                Padding = new Thickness(6, 4, 6, 4),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
            };
            // The content is a panel of runs, so the accessible name is set: the key, the mode and its provider.
            AutomationProperties.SetName(button, (_keys[i].Digit is { } digit ? $"{digit} " : "") + $"{modes[i].Name}, {modes[i].ProviderLabel}");
            button.Click += Mode_Click;
            ModeButtons.Children.Add(button);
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

    /// <summary>"1  Improve text" with the access letter underlined, and the provider and model below it.</summary>
    private static StackPanel ButtonContent(ModeChoice mode, ModeAccessKey key)
    {
        var name = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis };
        if (key.Digit is { } digit)
        {
            var number = new Run($"{digit}  ");
            number.SetResourceReference(TextElement.ForegroundProperty, "SubtleText");
            name.Inlines.Add(number);
        }
        if (key.LetterIndex >= 0)
        {
            name.Inlines.Add(new Run(mode.Name[..key.LetterIndex]));
            name.Inlines.Add(new Underline(new Run(mode.Name[key.LetterIndex].ToString())));
            name.Inlines.Add(new Run(mode.Name[(key.LetterIndex + 1)..]));
        }
        else
        {
            name.Inlines.Add(new Run(mode.Name));
        }

        var detail = new TextBlock
        {
            Text = mode.ProviderLabel,
            FontSize = 10.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        detail.SetResourceReference(TextBlock.ForegroundProperty, "SubtleText");
        return new StackPanel { Children = { name, detail } };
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
        if (ModeFor(e.Key) is not { } id) return;
        e.Handled = true;
        Choose(id);
    }

    private string? ModeFor(Key key)
    {
        char? pressed = key switch
        {
            >= Key.D1 and <= Key.D9 => (char)('1' + (key - Key.D1)),
            >= Key.NumPad1 and <= Key.NumPad9 => (char)('1' + (key - Key.NumPad1)),
            >= Key.A and <= Key.Z => (char)('A' + (key - Key.A)),
            _ => null,
        };
        if (pressed is null || Keyboard.Modifiers is not (ModifierKeys.None or ModifierKeys.Shift)) return null;

        for (int i = 0; i < _keys.Count; i++)
        {
            if (_keys[i].Digit == pressed || _keys[i].Letter == pressed) return _modes[i].Id;
        }
        return null;
    }

    private void Choose(string modeId)
    {
        if (_closing) return;
        SelectedModeId = modeId;
        _closing = true;
        DialogResult = true;
    }

    private void Mode_Click(object sender, RoutedEventArgs e) => Choose((string)((Button)sender).Tag);

    private void Cancel_Click(object sender, RoutedEventArgs e) => Cancel();
}
