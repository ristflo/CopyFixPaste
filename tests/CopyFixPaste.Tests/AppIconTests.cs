using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CopyFixPaste.Tests;

public class AppIconTests
{
    /// <summary>Windows picks the image by display scale: title bar, taskbar, Explorer. A missing size is scaled and blurs.</summary>
    [Fact]
    public void The_program_icon_has_an_image_for_each_size_in_full_colour()
    {
        var uri = new Uri("/CopyFixPaste;component/app.ico", UriKind.Relative);
        using var stream = System.Windows.Application.GetResourceStream(uri).Stream;
        var frames = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames;

        Assert.Equal([16, 20, 24, 32, 40, 48, 64, 128, 256], frames.Select(frame => frame.PixelWidth).Order());
        Assert.All(frames, frame =>
        {
            Assert.Equal(frame.PixelWidth, frame.PixelHeight);
            Assert.Equal(PixelFormats.Bgra32, frame.Format);
        });
    }
}
