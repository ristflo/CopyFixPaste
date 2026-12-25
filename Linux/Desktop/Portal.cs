using Tmds.DBus.Protocol;

namespace CopyFixPaste.Linux.Desktop;

/// <summary>The user or the desktop refused something the app needs. The message is for the user.</summary>
internal sealed class PermissionException(string message) : Exception(message);

/// <summary>
/// The XDG desktop portal: the only way a normal app on Wayland gets global shortcuts, sends keystrokes to other apps
/// and reads the clipboard without a window of its own. The user allows each of them in a dialog of the desktop.
/// </summary>
internal sealed class Portal(Bus bus)
{
    private const string Service = "org.freedesktop.portal.Desktop";
    private const string Root = "/org/freedesktop/portal/desktop";
    public const string GlobalShortcuts = "org.freedesktop.portal.GlobalShortcuts";
    public const string RemoteDesktop = "org.freedesktop.portal.RemoteDesktop";
    public const string Clipboard = "org.freedesktop.portal.Clipboard";

    private int _token;

    private string NextToken() => $"copyfixpaste{Environment.ProcessId}_{Interlocked.Increment(ref _token)}";

    public Task CallAsync(string iface, string member, string signature, WriteBody body) =>
        bus.CallAsync(Service, Root, iface, member, signature, body);

    public Task<T> CallAsync<T>(string iface, string member, string signature, WriteBody body, MessageValueReader<T> reader) =>
        bus.CallAsync(Service, Root, iface, member, signature, body, reader);

    public ValueTask<IDisposable> WatchAsync<T>(string iface, string member, MessageValueReader<T> reader, Action<T> handler) =>
        bus.WatchAsync(Service, Root, iface, member, reader, handler);

    /// <summary>
    /// Tells the portal which app this is, so that it can remember permissions and shortcuts. It must come before any
    /// other portal call, and a .desktop file of that name must exist (<see cref="DesktopEntry"/>).
    /// </summary>
    public Task RegisterAsync(string appId) =>
        CallAsync("org.freedesktop.host.portal.Registry", "Register", "sa{sv}", (ref MessageWriter w) =>
        {
            w.WriteString(appId);
            w.WriteDictionary(new Dictionary<string, VariantValue>());
        });

    /// <summary>
    /// Makes a call that the portal answers with a signal, possibly only after the user closed a dialog.
    /// <paramref name="before"/> writes the arguments in front of the options.
    /// </summary>
    /// <exception cref="PermissionException">The user declined, or the desktop ended the request.</exception>
    public async Task<Dictionary<string, VariantValue>> RequestAsync(string iface, string member, string signature,
        Dictionary<string, VariantValue> options, WriteBody? before = null)
    {
        var token = NextToken();
        options["handle_token"] = VariantValue.String(token);
        var sender = bus.Connection.UniqueName!.TrimStart(':').Replace('.', '_');
        var done = new TaskCompletionSource<(uint Code, Dictionary<string, VariantValue> Results)>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Watching starts before the call, since the answer can come before the call returns.
        using var watch = await bus.WatchAsync(Service, $"{Root}/request/{sender}/{token}", "org.freedesktop.portal.Request", "Response",
            static (Message m, object? _) =>
            {
                var reader = m.GetBodyReader();
                return (reader.ReadUInt32(), reader.ReadDictionaryOfStringToVariantValue());
            },
            answer => done.TrySetResult(answer));
        await CallAsync(iface, member, signature, (ref MessageWriter w) =>
        {
            before?.Invoke(ref w);
            w.WriteDictionary(options);
        });

        var (code, results) = await done.Task;
        return code switch
        {
            0 => results,
            1 => throw new PermissionException("You declined the permission, or closed its dialog."),
            _ => throw new PermissionException("The desktop ended the permission request."),
        };
    }

    public async Task<string> CreateSessionAsync(string iface)
    {
        var results = await RequestAsync(iface, "CreateSession", "a{sv}", new() { ["session_handle_token"] = VariantValue.String(NextToken()) });
        var handle = results["session_handle"];
        return handle.Type == VariantValueType.ObjectPath ? handle.GetObjectPathAsString() : handle.GetString();
    }

    /// <summary>Reports the end of a session: the user stopped it in the top bar, the screen was locked, or the portal ended.</summary>
    public ValueTask<IDisposable> WatchClosedAsync(string session, Action closed) =>
        bus.WatchAsync(Service, session, "org.freedesktop.portal.Session", "Closed", static (Message _, object? _) => true, _ => closed());

    public Task CloseSessionAsync(string session) =>
        bus.CallAsync(Service, session, "org.freedesktop.portal.Session", "Close");
}
