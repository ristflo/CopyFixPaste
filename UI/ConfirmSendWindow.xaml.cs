using System.Windows;
using CopyFixPaste.Core;

namespace CopyFixPaste;

/// <summary>Shows the captured text and the provider before anything is sent.</summary>
internal partial class ConfirmSendWindow : Window
{
    private const int MaxPreviewChars = 4000;

    public ConfirmSendWindow(SendPreview preview)
    {
        InitializeComponent();
        Appearance.Follow(this);
        var source = preview.SourceApp is { Length: > 0 } app ? $" from {app}" : "";
        HeaderText.Text = $"Send {preview.Text.Length:N0} characters{source} to {preview.ProviderLabel}?";
        if (preview.SourceUncertain) WarningText.Visibility = Visibility.Visible;
        PreviewBox.Text = preview.Text.Length > MaxPreviewChars
            ? preview.Text[..MaxPreviewChars] + $"\n\n… ({preview.Text.Length - MaxPreviewChars:N0} more characters)"
            : preview.Text;
        Loaded += (_, _) => Activate();
    }

    private void Send_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
