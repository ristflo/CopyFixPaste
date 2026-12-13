using CopyFixPaste.Core;
using static CopyFixPaste.Services.NativeMethods;

namespace CopyFixPaste.Tests;

/// <summary>The progress bar: its geometry, pixels, pointer size and life cycle.</summary>
public class ProgressIndicatorTests
{
    private static RECT Work(int width = 1920, int height = 1040) => new() { Left = 0, Top = 0, Right = width, Bottom = height };

    [Theory]
    [InlineData(32, 1.0, 112, 6, 28)]
    [InlineData(48, 1.5, 168, 9, 42)]
    [InlineData(64, 2.0, 224, 12, 56)]
    public void The_bar_is_three_and_a_half_cursor_heights_long_and_sits_below_the_pointer(int cursor, double scale, int width, int height, int below)
    {
        var geometry = ProgressBarGeometry.For(cursor, scale);

        Assert.Equal(width, geometry.Width);
        Assert.Equal(height, geometry.Height);
        Assert.Equal(below, geometry.Below);
        Assert.Equal((500, 300 + below), geometry.Place(500, 300, Work()));
    }

    [Fact]
    public void Near_the_bottom_it_goes_above_the_pointer_and_at_the_right_edge_it_moves_left()
    {
        var geometry = ProgressBarGeometry.For(32, 1.0);

        Assert.Equal((100, 1030 - 4 - 6), geometry.Place(100, 1030, Work()));
        Assert.Equal((1920 - 112, 300 + 28), geometry.Place(1900, 300, Work()));
    }

    [Fact]
    public void The_empty_track_is_white_with_a_soft_outline_and_round_ends()
    {
        var track = ProgressBarPixels.Track(160, 6);

        Assert.Equal(0, Alpha(track[0])); // a rounded corner is transparent
        int middle = 3 * 160 + 80;
        Assert.Equal(0xF0, Alpha(track[middle]));
        Assert.Equal(0xF0, Red(track[middle])); // white, premultiplied
        Assert.InRange(Alpha(track[80]), 0x40, 0x60); // the top edge is the dark outline
        Assert.Equal(0, Red(track[80]));
        Assert.All(track, p => Assert.True(Red(p) <= Alpha(p))); // premultiplied
    }

    [Fact]
    public void The_fill_grows_from_the_left_in_the_accent_colour()
    {
        var track = ProgressBarPixels.Track(160, 6);
        var pixels = new int[track.Length];
        int row = 3 * 160;

        ProgressBarPixels.Compose(track, pixels, 160, 6, ProgressBarPixels.FillWidth(0, 160));
        Assert.Equal(track, pixels);

        int half = ProgressBarPixels.FillWidth(0.5, 160);
        Assert.Equal(79, half);
        ProgressBarPixels.Compose(track, pixels, 160, 6, half);
        Assert.Equal(0xD4, Blue(pixels[row + 40]));
        Assert.Equal(0x78, Green(pixels[row + 40]));
        Assert.Equal(0xFF, Alpha(pixels[row + 40]));
        Assert.Equal(track[row + 120], pixels[row + 120]); // the right half is still the track

        ProgressBarPixels.Compose(track, pixels, 160, 6, ProgressBarPixels.FillWidth(1, 160));
        Assert.Equal(0xD4, Blue(pixels[row + 150]));
        Assert.All(pixels, p => Assert.True(Blue(p) <= Alpha(p) && Green(p) <= Alpha(p)));
    }

    [Fact]
    public void A_failed_bitmap_draws_nothing_and_a_frame_does_not_throw() => UiThread.Run(() =>
    {
        var bar = new ProgressBarIndicator { FailBitmapsForTest = true, PointerBaseSize = () => 32 };
        try
        {
            bar.Start(TimeSpan.FromSeconds(5));
            Assert.True(bar.IsShown);

            for (int i = 0; i < 3; i++) bar.TickForTest(); // each frame tries the bitmap again
            bar.Complete();
            bar.TickForTest();
        }
        finally
        {
            bar.Dispose();
        }

        Assert.False(bar.IsShown);
        Assert.False(bar.IsTicking);
    });

    [Fact]
    public void After_start_and_dispose_no_window_or_timer_is_left() => UiThread.Run(() =>
    {
        // A failing bitmap keeps the layered window empty, so nothing appears on the screen during the test.
        var bar = new ProgressBarIndicator { FailBitmapsForTest = true, PointerBaseSize = () => 32 };
        Assert.False(bar.IsShown);

        bar.Start(TimeSpan.FromSeconds(5));
        Assert.True(bar.IsShown);
        Assert.True(bar.IsTicking);

        bar.Dispose();
        Assert.False(bar.IsShown);
        Assert.False(bar.IsTicking);

        bar.Start(TimeSpan.FromSeconds(5)); // a disposed bar stays gone
        Assert.False(bar.IsShown);
    });

    [Fact]
    public void During_the_wait_for_a_second_key_the_indicators_are_shown_but_stand_still() => UiThread.Run(() =>
    {
        using var bar = new ProgressBarIndicator { FailBitmapsForTest = true, PointerBaseSize = () => 32 };
        bar.Hold();
        Assert.True(bar.IsShown);
        Thread.Sleep(60);
        Assert.Equal(0, bar.Progress);

        bar.Start(TimeSpan.FromMilliseconds(50)); // the rewrite starts
        Thread.Sleep(60);
        Assert.True(bar.Progress > 0);

        bar.Hold(); // another rewrite waits for its key
        Assert.Equal(0, bar.Progress);

        using var spinner = new BusyCursorIndicator { FailBitmapsForTest = true };
        spinner.Hold();
        Assert.True(spinner.IsShown);
        Assert.False(spinner.IsTurning);
        spinner.Start(TimeSpan.Zero);
        Assert.True(spinner.IsTurning);
        spinner.Hold();
        Assert.False(spinner.IsTurning);
    });

    [Fact]
    public void An_enlarged_pointer_sets_the_bar_size()
    {
        using var registry = new TestRegistry();
        Assert.Equal(PointerSize.DefaultBaseSize, PointerSize.BaseSize(registry.Root)); // no value: the standard pointer
        Assert.Equal(PointerSize.DefaultBaseSize, PointerSize.BaseSize(null));

        registry.Root.SetValue(PointerSize.BaseSizeValue, 64, Microsoft.Win32.RegistryValueKind.DWord);
        int baseSize = PointerSize.BaseSize(registry.Root);
        Assert.Equal(64, baseSize);

        // At 150 %, the system metric says 48 but the pointer is 96 pixels high.
        Assert.Equal(96, PointerSize.CursorHeight(48, baseSize, 1.5));
        Assert.Equal(48, PointerSize.CursorHeight(48, PointerSize.DefaultBaseSize, 1.5));
        Assert.Equal(336, ProgressBarGeometry.For(PointerSize.CursorHeight(48, baseSize, 1.5), 1.5).Width);
    }

    private static int Alpha(int p) => (p >> 24) & 0xFF;
    private static int Red(int p) => (p >> 16) & 0xFF;
    private static int Green(int p) => (p >> 8) & 0xFF;
    private static int Blue(int p) => p & 0xFF;
}
