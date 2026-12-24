using System.Windows.Controls.Primitives;
using System.Windows;
using System.Windows.Media;
using CopyFixPaste.Configuration;
using CopyFixPaste.Core;

namespace CopyFixPaste.Tests;

/// <summary>The notification colours and the setting that turns the confirmations off.</summary>
public sealed class NotificationTests
{
    [Theory]
    [InlineData(nameof(NotificationKind.Success))]
    [InlineData(nameof(NotificationKind.Info))]
    [InlineData(nameof(NotificationKind.ClipboardOnly))]
    [InlineData(nameof(NotificationKind.Error))]
    public void Every_notification_text_is_readable_on_its_colour(string kind)
    {
        var (background, foreground) = FlashNotificationWindow.Palette(Enum.Parse<NotificationKind>(kind));

        Assert.True(Contrast(background, foreground) >= 4.5, $"{kind}: {Contrast(background, foreground):F2}");
    }

    [Fact]
    public void The_yellow_and_the_red_are_muted()
    {
        // Muted: well below full saturation, and not the brightest yellow or red.
        foreach (var kind in new[] { NotificationKind.ClipboardOnly, NotificationKind.Error })
        {
            var (background, _) = FlashNotificationWindow.Palette(kind);
            Assert.InRange(Saturation(background), 0.3, 0.65);
        }
    }

    [Fact]
    public void Notifications_are_on_by_default_also_for_files_without_the_setting()
    {
        Assert.True(AppConfig.CreateDefault().Interface.ShowNotifications);
        var old = ConfigFormat.ToConfig(ConfigFormat.ParseObject("""{ "ConfigVersion": 3, "Interface": { "HoverHelp": true } }"""));
        Assert.True(old.Interface.ShowNotifications);
    }

    [Fact]
    public void Settings_turns_notifications_off_and_on() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness();
        var w = h.Window;
        Assert.True(w.chkNotifications.IsChecked);

        w.chkNotifications.IsChecked = false;
        w.btnSave.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

        Assert.False(h.Reload().Interface.ShowNotifications);
        Assert.False(h.Store.Current.Interface.ShowNotifications);
    });

    /// <summary>The WCAG contrast ratio of two colours, the background taken as opaque.</summary>
    internal static double Contrast(Color a, Color b)
    {
        double la = Luminance(a), lb = Luminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static double Luminance(Color c) => 0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B);

    private static double Linear(byte channel)
    {
        double v = channel / 255.0;
        return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
    }

    /// <summary>The HSL saturation, 0 to 1.</summary>
    private static double Saturation(Color c)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
        double lightness = (max + min) / 2;
        return max == min ? 0 : (max - min) / (1 - Math.Abs(2 * lightness - 1));
    }
}
