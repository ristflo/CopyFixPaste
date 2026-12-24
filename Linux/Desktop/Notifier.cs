using Tmds.DBus.Protocol;

namespace CopyFixPaste.Linux.Desktop;

/// <param name="Key">What comes back when the user clicks the button.</param>
internal sealed record NotificationButton(string Key, string Label);

/// <param name="Stay">Stay on the screen until the user reacts.</param>
/// <param name="Keep">Keep it in the desktop's notification list afterwards.</param>
internal sealed record DesktopNotification(string Title, string Body, IReadOnlyList<NotificationButton> Buttons, bool Stay = false, bool Keep = true);

/// <summary>Shows notifications and reports clicks. Tests replace it.</summary>
internal interface INotifier
{
    /// <summary>A button was clicked: the notification's ID and the button's key.</summary>
    event Action<uint, string>? Clicked;
    /// <summary>A notification went away, whoever closed it.</summary>
    event Action<uint>? Closed;
    Task<uint> ShowAsync(DesktopNotification notification);
    Task CloseAsync(uint id);
}

/// <summary>The desktop's own notifications.</summary>
internal sealed class Notifier(Bus bus) : INotifier
{
    private const string Service = "org.freedesktop.Notifications";
    private const string Root = "/org/freedesktop/Notifications";

    public event Action<uint, string>? Clicked;
    public event Action<uint>? Closed;

    /// <summary>The events are raised through <paramref name="post"/>, so on the app's thread.</summary>
    public async Task StartAsync(Action<Action> post)
    {
        await bus.WatchAsync(Service, Root, Service, "ActionInvoked",
            static (Message m, object? _) =>
            {
                var reader = m.GetBodyReader();
                return (Id: reader.ReadUInt32(), Key: reader.ReadString());
            },
            click => post(() => Clicked?.Invoke(click.Id, click.Key)));
        await bus.WatchAsync(Service, Root, Service, "NotificationClosed",
            static (Message m, object? _) => m.GetBodyReader().ReadUInt32(),
            id => post(() => Closed?.Invoke(id)));
    }

    public Task<uint> ShowAsync(DesktopNotification notification) =>
        bus.CallAsync(Service, Root, Service, "Notify", "susssasa{sv}i", (ref MessageWriter w) =>
        {
            w.WriteString("CopyFixPaste");
            // Always a new one. GNOME 50 breaks when a notification is replaced just while its banner slides away: then
            // no app's banners appear any more until GNOME Shell starts again.
            w.WriteUInt32(0);
            w.WriteString(""); // icon: the desktop takes the app's
            w.WriteString(notification.Title);
            w.WriteString(EscapeMarkup(notification.Body));
            w.WriteArray(notification.Buttons.SelectMany(b => new[] { b.Key, b.Label }).ToArray());
            w.WriteDictionary(new Dictionary<string, VariantValue>
            {
                ["desktop-entry"] = VariantValue.String(DesktopEntry.AppId),
                ["urgency"] = VariantValue.Byte((byte)(notification.Stay ? 2 : 1)),
                ["transient"] = VariantValue.Bool(!notification.Keep),
            });
            w.WriteInt32(-1);
        }, static (Message m, object? _) => m.GetBodyReader().ReadUInt32());

    public Task CloseAsync(uint id) =>
        bus.CallAsync(Service, Root, Service, "CloseNotification", "u", (ref MessageWriter w) => w.WriteUInt32(id));

    /// <summary>The body may hold simple markup, so the characters it uses are written as entities.</summary>
    internal static string EscapeMarkup(string text) =>
        text.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal);
}
