using Tmds.DBus.Protocol;

namespace CopyFixPaste.Linux.Desktop;

/// <summary>Writes the arguments of a D-Bus call.</summary>
internal delegate void WriteBody(ref MessageWriter writer);

/// <summary>Calls and signals on the session bus, without the ceremony of the protocol library.</summary>
internal sealed class Bus(DBusConnection connection)
{
    public DBusConnection Connection => connection;

    public Task CallAsync(string service, string path, string iface, string member, string? signature = null, WriteBody? body = null) =>
        connection.CallMethodAsync(Message(service, path, iface, member, signature, body));

    public Task<T> CallAsync<T>(string service, string path, string iface, string member, string? signature, WriteBody? body,
        MessageValueReader<T> reader) =>
        connection.CallMethodAsync(Message(service, path, iface, member, signature, body), reader, null);

    /// <summary>Calls <paramref name="handler"/> for every such signal, on the connection's own thread.</summary>
    public ValueTask<IDisposable> WatchAsync<T>(string service, string path, string iface, string member, MessageValueReader<T> reader,
        Action<T> handler) =>
        connection.AddMatchAsync(
            new MatchRule { Type = MessageType.Signal, Sender = service, Interface = iface, Member = member, Path = path },
            reader,
            (Notification<T> n) => { if (n.HasValue) handler(n.Value); },
            false, ObserverFlags.None, null);

    private MessageBuffer Message(string service, string path, string iface, string member, string? signature, WriteBody? body)
    {
        var writer = connection.GetMessageWriter();
        try
        {
            writer.WriteMethodCallHeader(service, path, iface, member, signature, MessageFlags.None);
            body?.Invoke(ref writer);
            return writer.CreateMessage();
        }
        finally
        {
            writer.Dispose();
        }
    }
}
