using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace CopyFixPaste;

/// <summary>
/// One setting in the Settings window: its label and its control, with the field key in <see cref="Help.KeyProperty"/>
/// for the hover help and the change highlight. While a change notice for the field is active, the row shows an accent
/// bar and an "Updated" badge whose tooltip, independent of the hover-help switch, gives the notice. The row's first
/// input gets the label as its accessible name, so a screen reader says "Model" rather than "combo box", and the row's
/// help text.
/// </summary>
internal sealed class SettingRow : ContentControl
{
    public static readonly DependencyProperty LabelProperty =
        DependencyProperty.Register(nameof(Label), typeof(string), typeof(SettingRow), new PropertyMetadata(null));

    public static readonly DependencyProperty LabelWidthProperty =
        DependencyProperty.Register(nameof(LabelWidth), typeof(double), typeof(SettingRow), new PropertyMetadata(140.0));

    public static readonly DependencyProperty LabelOnTopProperty =
        DependencyProperty.Register(nameof(LabelOnTop), typeof(bool), typeof(SettingRow), new PropertyMetadata(false));

    public static readonly DependencyProperty NoticeProperty =
        DependencyProperty.Register(nameof(Notice), typeof(string), typeof(SettingRow), new PropertyMetadata(null, OnNoticeChanged));

    /// <summary>Set on a row with an active notice, and on the tab that holds one, which then shows a dot.</summary>
    public static readonly DependencyProperty HasNoticeProperty =
        DependencyProperty.RegisterAttached("HasNotice", typeof(bool), typeof(SettingRow), new PropertyMetadata(false));

    public string? Label
    {
        get => (string?)GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    public double LabelWidth
    {
        get => (double)GetValue(LabelWidthProperty);
        set => SetValue(LabelWidthProperty, value);
    }

    /// <summary>A small label above the control instead of beside it, for narrow columns.</summary>
    public bool LabelOnTop
    {
        get => (bool)GetValue(LabelOnTopProperty);
        set => SetValue(LabelOnTopProperty, value);
    }

    /// <summary>The text of the active change notice, or null when the field is not highlighted.</summary>
    public string? Notice
    {
        get => (string?)GetValue(NoticeProperty);
        set => SetValue(NoticeProperty, value);
    }

    public static bool GetHasNotice(DependencyObject element) => (bool)element.GetValue(HasNoticeProperty);

    public static void SetHasNotice(DependencyObject element, bool value) => element.SetValue(HasNoticeProperty, value);

    protected override void OnInitialized(EventArgs e)
    {
        base.OnInitialized(e);
        if (string.IsNullOrEmpty(Label) || FirstInput(Content as DependencyObject) is not { } input) return; // a check box names itself
        if (string.IsNullOrEmpty(AutomationProperties.GetName(input))) AutomationProperties.SetName(input, Label);
        if (string.IsNullOrEmpty(AutomationProperties.GetHelpText(input)) && AutomationProperties.GetHelpText(this) is { Length: > 0 } help)
            AutomationProperties.SetHelpText(input, help);
    }

    /// <summary>The first text box, password box or combo box in the row's content, searched in the logical tree.</summary>
    private static Control? FirstInput(DependencyObject? element)
    {
        if (element is TextBox or PasswordBox or ComboBox) return (Control)element;
        if (element is null) return null;
        foreach (var child in LogicalTreeHelper.GetChildren(element).OfType<DependencyObject>())
        {
            if (FirstInput(child) is { } input) return input;
        }
        return null;
    }

    private static void OnNoticeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        SetHasNotice(d, !string.IsNullOrEmpty(e.NewValue as string));
}
