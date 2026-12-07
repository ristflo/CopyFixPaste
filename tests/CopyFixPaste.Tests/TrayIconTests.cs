using System.Drawing;

namespace CopyFixPaste.Tests;

public class TrayIconTests
{
    /// <summary>The tray icon is 16 px at 100 % display scale, 24 px at 150 % and so on.</summary>
    [Theory]
    [InlineData(16)]
    [InlineData(20)]
    [InlineData(24)]
    [InlineData(32)]
    [InlineData(40)]
    [InlineData(48)]
    [InlineData(64)]
    public void Both_icons_have_an_image_for_each_display_scale(int size)
    {
        foreach (bool lightTaskbar in new[] { true, false })
        {
            using var icon = TrayIcons.Load(lightTaskbar, new Size(size, size));
            Assert.Equal(new Size(size, size), icon.Size);
        }
    }

    [Fact]
    public void Lines_are_black_for_a_light_taskbar_and_white_for_a_dark_one()
    {
        var light = OpaqueColors(lightTaskbar: true);
        Assert.Contains(Color.Black.ToArgb(), light);
        Assert.DoesNotContain(Color.White.ToArgb(), light);

        var dark = OpaqueColors(lightTaskbar: false);
        Assert.Contains(Color.White.ToArgb(), dark);
        Assert.DoesNotContain(Color.Black.ToArgb(), dark);
    }

    [Fact]
    public void Both_icons_show_the_green_check_mark()
    {
        foreach (bool lightTaskbar in new[] { true, false })
        {
            Assert.Contains(OpaqueColors(lightTaskbar), argb =>
            {
                var color = Color.FromArgb(argb);
                return color.G > color.R + 60 && color.G > color.B + 60;
            });
        }
    }

    private static HashSet<int> OpaqueColors(bool lightTaskbar)
    {
        using var icon = TrayIcons.Load(lightTaskbar, new Size(24, 24));
        using var bitmap = icon.ToBitmap();
        var colors = new HashSet<int>();
        for (int y = 0; y < bitmap.Height; y++)
        {
            for (int x = 0; x < bitmap.Width; x++)
            {
                var pixel = bitmap.GetPixel(x, y);
                if (pixel.A == 255) colors.Add(pixel.ToArgb());
            }
        }
        return colors;
    }
}
