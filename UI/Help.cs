using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;

namespace CopyFixPaste;

/// <summary>
/// Hover help. <c>Help.Key="Modes.Prompt"</c> on a control gives it the text of that key in <see cref="HelpTexts"/> as
/// its tooltip; <see cref="TextProperty"/> gives one directly, for texts made at run time. The window sets
/// <see cref="IsOnProperty"/>, which its controls inherit, so the "Hover help" switch applies at once and only to that
/// window. Warnings that must always be visible don't use this: they are inline text or a plain tooltip. The text is
/// also the control's accessible help text, which screen readers give whether hover help is on or not.
/// </summary>
internal static class Help
{
    public static readonly DependencyProperty KeyProperty =
        DependencyProperty.RegisterAttached("Key", typeof(string), typeof(Help), new PropertyMetadata(null, OnKeyChanged));

    public static readonly DependencyProperty TextProperty =
        DependencyProperty.RegisterAttached("Text", typeof(string), typeof(Help), new PropertyMetadata(null, OnTextChanged));

    public static readonly DependencyProperty IsOnProperty =
        DependencyProperty.RegisterAttached("IsOn", typeof(bool), typeof(Help),
            new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.Inherits));

    /// <summary>The delay before a help text appears. Long enough not to flicker while the pointer crosses the window.</summary>
    public const int InitialDelayMs = 400;

    public static string? GetKey(DependencyObject element) => (string?)element.GetValue(KeyProperty);

    public static void SetKey(DependencyObject element, string? value) => element.SetValue(KeyProperty, value);

    public static string? GetText(DependencyObject element) => (string?)element.GetValue(TextProperty);

    public static void SetText(DependencyObject element, string? value) => element.SetValue(TextProperty, value);

    public static bool GetIsOn(DependencyObject element) => (bool)element.GetValue(IsOnProperty);

    public static void SetIsOn(DependencyObject element, bool value) => element.SetValue(IsOnProperty, value);

    private static void OnKeyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        Apply(d, e.NewValue is string key ? HelpTexts.Get(key) : null);

    private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => Apply(d, e.NewValue as string);

    private static void Apply(DependencyObject element, string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            element.ClearValue(FrameworkElement.ToolTipProperty);
            element.ClearValue(AutomationProperties.HelpTextProperty);
            BindingOperations.ClearBinding(element, ToolTipService.IsEnabledProperty);
            return;
        }

        element.SetValue(FrameworkElement.ToolTipProperty, text);
        element.SetValue(AutomationProperties.HelpTextProperty, text);
        ToolTipService.SetInitialShowDelay(element, InitialDelayMs);
        ToolTipService.SetShowDuration(element, int.MaxValue); // stays while the pointer is over the control
        ToolTipService.SetShowOnDisabled(element, true); // explains why a choice is greyed out
        BindingOperations.SetBinding(element, ToolTipService.IsEnabledProperty,
            new Binding { Path = new PropertyPath(IsOnProperty), RelativeSource = RelativeSource.Self });
    }
}
