using CopyFixPaste.Core;

namespace CopyFixPaste.Services.Llm;

/// <summary>
/// Tells the rewrite's <see cref="INetworkWaitListener"/> while a connection is being opened for it: from the start
/// of the name lookup and TCP connect to the end of the TLS handshake. Connections are opened by the connection
/// pool, perhaps outside the request's async flow, so the listener travels with the request that asked for the
/// connection.
/// </summary>
internal sealed class NetworkWaitHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
{
    private static readonly HttpRequestOptionsKey<INetworkWaitListener> Key = new("CopyFixPaste.NetworkWait");

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (NetworkWaits.Current is { } listener) request.Options.Set(Key, listener);
        return base.SendAsync(request, cancellationToken);
    }

    /// <summary>The connect callback: opens the connection (see <see cref="LocalhostConnector"/>) as a wait.</summary>
    public static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var listener = For(context.InitialRequestMessage);
        listener?.WaitStarted();
        try
        {
            return await LocalhostConnector.ConnectAsync(context, ct);
        }
        catch
        {
            listener?.WaitEnded();
            throw;
        }
    }

    /// <summary>Runs when the connection is ready, after the TLS handshake for HTTPS: the wait is over.</summary>
    public static ValueTask<Stream> ConnectedAsync(SocketsHttpPlaintextStreamFilterContext context, CancellationToken ct)
    {
        For(context.InitialRequestMessage)?.WaitEnded();
        return ValueTask.FromResult(context.PlaintextStream);
    }

    private static INetworkWaitListener? For(HttpRequestMessage? request) =>
        request is not null && request.Options.TryGetValue(Key, out var listener) ? listener : null;
}
