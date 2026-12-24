namespace CopyFixPaste.Tests;

/// <summary>How the two working indicators show that the network is slow.</summary>
public class NetworkWaitIndicatorTests
{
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
