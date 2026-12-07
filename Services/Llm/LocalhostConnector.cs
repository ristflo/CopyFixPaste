using System.Net;
using System.Net.Sockets;

namespace CopyFixPaste.Services.Llm;

/// <summary>
/// Opens HTTP connections, trying 127.0.0.1 before ::1 for the host name "localhost". Windows resolves
/// that name to ::1 first and takes two seconds to report a refused connection, while local model
/// servers usually listen on 127.0.0.1 only. Without this, each new connection to them costs two seconds.
/// </summary>
internal static class LocalhostConnector
{
    public static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var target = context.DnsEndPoint;
        if (!target.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return await OpenAsync(target, ct);

        try
        {
            return await OpenAsync(new IPEndPoint(IPAddress.Loopback, target.Port), ct);
        }
        catch (SocketException)
        {
            return await OpenAsync(new IPEndPoint(IPAddress.IPv6Loopback, target.Port), ct);
        }
    }

    private static async ValueTask<Stream> OpenAsync(EndPoint endPoint, CancellationToken ct)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(endPoint, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
