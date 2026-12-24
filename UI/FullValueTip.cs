using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace CopyFixPaste;

/// <summary>
/// A tooltip with the whole value of a list whose chosen text is cut with "…", above the setting's hover help. It
/// appears with hover help off, too, like every text that is cut. A list whose value fits keeps the tooltip of its
/// row, and one with a hover help of its own keeps that. The theme turns this on for every list.
/// </summary>
internal static class FullValueTip
{
    public static readonly DependencyProperty IsOnProperty =
        DependencyProperty.RegisterAttached("IsOn", typeof(bool), typeof(FullValueTip), new PropertyMetadata(false, OnIsOnChanged));

    public static bool GetIsOn(DependencyObject element) => (bool)element.GetValue(IsOnProperty);

    public static void SetIsOn(DependencyObject element, bool value) => element.SetValue(IsOnProperty, value);

    private static void OnIsOnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ComboBox box) return;
        box.MouseEnter -= OnMouseEnter;
        if (e.NewValue is true) box.MouseEnter += OnMouseEnter;
    }

    // Only when the pointer arrives: until then nobody needs to know whether the text fits.
    private static void OnMouseEnter(object sender, RoutedEventArgs e) => Refresh((ComboBox)sender);

    internal static void Refresh(ComboBox box)
    {
        if (Help.GetKey(box) is not null || Help.GetText(box) is not null) return;
        if (!IsCut(box))
        {
            box.ClearValue(FrameworkElement.ToolTipProperty);
            return;
        }

        var help = Help.GetIsOn(box) ? AutomationProperties.GetHelpText(box) : "";
        box.ToolTip = help.Length > 0 ? $"{Value(box)}{Environment.NewLine}{Environment.NewLine}{help}" : Value(box);
        ToolTipService.SetInitialShowDelay(box, Help.InitialDelayMs);
        ToolTipService.SetShowDuration(box, int.MaxValue);
        ToolTipService.SetShowOnDisabled(box, true);
    }

    /// <summary>Whether the chosen text needs more room than the list has beside its arrow.</summary>
    internal static bool IsCut(ComboBox box)
    {
        var text = new TextBlock
        {
            Text = Value(box),
            FontFamily = box.FontFamily,
            FontSize = box.FontSize,
            FontWeight = box.FontWeight,
        };
        text.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return text.DesiredSize.Width > box.ActualWidth - box.Padding.Left - box.Padding.Right + 0.5;
    }

    private static string Value(ComboBox box) => box.IsEditable ? box.Text : box.SelectionBoxItem as string ?? "";
}
