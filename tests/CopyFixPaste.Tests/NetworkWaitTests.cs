using System.Net;
using System.Net.Sockets;
using CopyFixPaste.Configuration;
using CopyFixPaste.Core;
using CopyFixPaste.Services.Llm;

namespace CopyFixPaste.Tests;

/// <summary>Waits for a network connection: how they are noticed, passed on and shown by the working indicator.</summary>
public sealed class NetworkWaitTests
{
    private sealed class Recorder : INetworkWaitListener
    {
        public List<string> Events { get; } = [];
        public void WaitStarted() { lock (Events) Events.Add("started"); }
        public void WaitEnded() { lock (Events) Events.Add("ended"); }
    }

    // ---------------- The indicator's clock ----------------

    private static (WaitClock Clock, Action<double> Advance) Clock()
    {
        var now = TimeSpan.Zero;
        var clock = new WaitClock(() => now);
        clock.Restart();
        return (clock, ms => now += TimeSpan.FromMilliseconds(ms));
    }

    [Fact]
    public void A_wait_does_not_count_and_shows_only_after_half_a_second()
    {
        var (clock, advance) = Clock();
        advance(1000);
        Assert.Equal(TimeSpan.FromSeconds(1), clock.Working);

        clock.SetWaiting(true);
        advance(499);
        Assert.False(clock.ShowsWait);
        Assert.Equal(TimeSpan.FromSeconds(1), clock.Working); // the bar stands still
        advance(1);
        Assert.True(clock.ShowsWait);
        advance(2000);
        Assert.Equal(TimeSpan.FromSeconds(1), clock.Working);

        clock.SetWaiting(false);
        Assert.False(clock.ShowsWait);
        advance(500);
        Assert.Equal(TimeSpan.FromSeconds(1.5), clock.Working); // and moves on from where it stood
    }

    [Fact]
    public void A_short_wait_is_never_shown_and_a_restart_forgets_the_waits()
    {
        var (clock, advance) = Clock();
        clock.SetWaiting(true);
        advance(300);
        clock.SetWaiting(true); // a second connection while the first is open: one wait
        advance(100);
        clock.SetWaiting(false);
        Assert.False(clock.ShowsWait);
        Assert.Equal(TimeSpan.Zero, clock.Working);

        clock.SetWaiting(true);
        clock.Restart(); // a new rewrite
        advance(800);
        Assert.False(clock.ShowsWait);
        Assert.Equal(TimeSpan.FromMilliseconds(800), clock.Working);
    }

    // ---------------- The rewrite passes its waits on ----------------

    private static (OperationCoordinator, FakeProvider, FakeUi) Create()
    {
        var clipboard = new FakeClipboard("OLD");
        var provider = new FakeProvider();
        var ui = new FakeUi();
        var capture = new FakeCapture(() => new CaptureResult(CaptureFailure.None, "new", clipboard.Copy("new")));
        var config = AppConfig.CreateDefault();
        return (new OperationCoordinator(clipboard, capture, provider, ui, () => config), provider, ui);
    }

    [Fact]
    public async Task The_working_indicator_hears_of_a_wait_once_while_connections_open()
    {
        var (coordinator, provider, ui) = Create();
        provider.Behavior = (t, _) =>
        {
            var listener = NetworkWaits.Current!;
            listener.WaitStarted();
            listener.WaitStarted(); // two connections at once
            listener.WaitEnded();
            Assert.Equal([true], ui.NetworkWaits); // still waiting for the second
            listener.WaitEnded();
            return Task.FromResult(LlmResult.Ok(t.ToUpperInvariant()));
        };

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        Assert.Equal([true, false], ui.NetworkWaits);
    }

    [Fact]
    public async Task A_wait_that_never_ends_ends_with_the_call_and_later_news_is_ignored()
    {
        var (coordinator, provider, ui) = Create();
        INetworkWaitListener? listener = null;
        provider.Behavior = (_, _) =>
        {
            listener = NetworkWaits.Current!;
            listener.WaitStarted(); // a TLS handshake that fails: no "connected"
            return Task.FromResult(LlmResult.Fail(LlmFailure.Network));
        };

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));
        listener!.WaitStarted();
        listener.WaitEnded();

        Assert.Equal([true, false], ui.NetworkWaits);
        Assert.Null(NetworkWaits.Current); // the listener stays inside the call
    }

    [Fact]
    public async Task A_cancelled_rewrite_shows_no_wait()
    {
        var (coordinator, provider, ui) = Create();
        provider.Behavior = (_, _) =>
        {
            coordinator.Cancel();
            NetworkWaits.Current!.WaitStarted();
            return Task.FromResult(LlmResult.Fail(LlmFailure.Cancelled));
        };

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        Assert.Empty(ui.NetworkWaits);
    }

    // ---------------- The HTTP client notices the connect ----------------

    [Fact]
    public async Task Opening_a_connection_is_a_wait_and_a_request_without_a_listener_reports_nothing()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        var serving = ServeAsync(server, requests: 2);
        using var http = ProviderRouter.CreateHttpClient();
        var url = $"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/";
        var recorder = new Recorder();

        Assert.Equal("ok", await GetWithListenerAsync(http, url, recorder));
        Assert.Equal("ok", await http.GetStringAsync(url)); // no rewrite: nobody listens

        Assert.Equal(["started", "ended"], recorder.Events);
        await serving;
    }

    [Fact]
    public async Task A_refused_connection_ends_its_wait()
    {
        int port;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        } // nothing listens there now
        using var http = ProviderRouter.CreateHttpClient();
        var recorder = new Recorder();

        await Assert.ThrowsAsync<HttpRequestException>(() => GetWithListenerAsync(http, $"http://127.0.0.1:{port}/", recorder));

        Assert.Equal(["started", "ended"], recorder.Events);
    }

    /// <summary>Like a rewrite: the listener is set in an async method of its own, so it stays there.</summary>
    private static async Task<string> GetWithListenerAsync(HttpClient http, string url, INetworkWaitListener listener)
    {
        NetworkWaits.Current = listener;
        return await http.GetStringAsync(url);
    }

    private static Task ServeAsync(TcpListener listener, int requests)
    {
        listener.Start();
        return Task.Run(async () =>
        {
            for (int i = 0; i < requests; i++)
            {
                using var client = await listener.AcceptTcpClientAsync();
                var stream = client.GetStream();
                using var reader = new StreamReader(stream, leaveOpen: true);
                while (!string.IsNullOrEmpty(await reader.ReadLineAsync())) { } // the request head ends with an empty line
                await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"u8.ToArray());
            }
        });
    }

    // ---------------- Yellow ----------------

    [Fact]
    public void A_shown_wait_paints_the_track_pale_yellow_and_the_fill_muted_yellow()
    {
        var track = ProgressBarPixels.Track(112, 6, ProgressBarPixels.WaitTrack);
        var pixels = new int[track.Length];
        ProgressBarPixels.Compose(track, pixels, 112, 6, 40, ProgressBarPixels.WaitFill);
        int row = 3 * 112;

        Assert.True(Red(track[row + 80]) > Blue(track[row + 80]) + 40); // the empty track is yellowish, not white
        Assert.Equal((0xC4, 0x96, 0x2B), (Red(pixels[row + 20]), Green(pixels[row + 20]), Blue(pixels[row + 20])));
        Assert.All(pixels, p => Assert.True(Red(p) <= Alpha(p) && Green(p) <= Alpha(p) && Blue(p) <= Alpha(p))); // premultiplied
    }

    [Fact]
    public void The_indicators_take_a_wait_at_any_time() => UiThread.Run(() =>
    {
        var bar = new ProgressBarIndicator { FailBitmapsForTest = true, PointerBaseSize = () => 32 };
        bar.SetNetworkWait(true); // before the start
        bar.Start(TimeSpan.FromSeconds(5));
        bar.SetNetworkWait(true);
        bar.TickForTest();
        bar.SetNetworkWait(false);
        bar.Dispose();
        bar.SetNetworkWait(true); // after the end

        using var spinner = new BusyCursorIndicator();
        spinner.SetNetworkWait(true);
        spinner.Dispose();
        spinner.SetNetworkWait(false);
    });

    private static int Alpha(int p) => (p >> 24) & 0xFF;
    private static int Red(int p) => (p >> 16) & 0xFF;
    private static int Green(int p) => (p >> 8) & 0xFF;
    private static int Blue(int p) => p & 0xFF;
}
