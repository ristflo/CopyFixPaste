namespace CopyFixPaste.Core;

/// <summary>
/// Told when a provider call starts and stops waiting for a network connection: the name lookup, the TCP connect and
/// the TLS handshake. A call that reuses an open connection doesn't wait. Called from any thread.
/// </summary>
internal interface INetworkWaitListener
{
    void WaitStarted();
    void WaitEnded();
}

/// <summary>
/// The listener of the rewrite that runs in this async flow. The coordinator sets it around the provider call; the
/// HTTP stack hands it on to the connection the call opens (<c>NetworkWaitHandler</c>).
/// </summary>
internal static class NetworkWaits
{
    private static readonly AsyncLocal<INetworkWaitListener?> Ambient = new();

    public static INetworkWaitListener? Current
    {
        get => Ambient.Value;
        set => Ambient.Value = value;
    }
}

/// <summary>
/// The working indicator's clock for one rewrite. Time spent waiting for the network doesn't count, so the progress
/// bar stands still meanwhile; a wait longer than <see cref="ShowAfter"/> is shown (in yellow).
/// </summary>
internal sealed class WaitClock(Func<TimeSpan> now)
{
    /// <summary>Shorter waits are not shown: they are normal for a new connection.</summary>
    public static readonly TimeSpan ShowAfter = TimeSpan.FromMilliseconds(500);

    private TimeSpan _start, _waited;
    private TimeSpan? _waitStart;

    /// <summary>A new rewrite: nothing worked and nothing waited yet.</summary>
    public void Restart()
    {
        _start = now();
        _waited = TimeSpan.Zero;
        _waitStart = null;
    }

    public void SetWaiting(bool waiting)
    {
        var at = now();
        if (waiting)
        {
            _waitStart ??= at;
        }
        else if (_waitStart is { } since)
        {
            _waited += at - since;
            _waitStart = null;
        }
    }

    /// <summary>The time since <see cref="Restart"/> not spent waiting for the network: what the progress bar fills by.</summary>
    public TimeSpan Working
    {
        get
        {
            var at = now();
            var waiting = _waitStart is { } since ? at - since : TimeSpan.Zero;
            return at - _start - _waited - waiting;
        }
    }

    /// <summary>Waiting for the network for longer than <see cref="ShowAfter"/>.</summary>
    public bool ShowsWait => _waitStart is { } since && now() - since >= ShowAfter;
}
