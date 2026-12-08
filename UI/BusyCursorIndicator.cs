using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using CopyFixPaste.Services;
using static CopyFixPaste.Services.NativeMethods;

namespace CopyFixPaste;

/// <summary>
/// A small spinner that follows the mouse pointer while a rewrite is running. It never takes focus and
/// lets clicks through, so it can't disturb the app the result is pasted into. Unlike swapping the
/// system cursor, nothing is left behind if CopyFixPaste exits unexpectedly.
/// </summary>
/// <remarks>
/// Built for minimal cost. The rotation frames are drawn once per display scale and cached as pixels.
/// While shown, one 30 fps timer hands Windows the next frame and position in a single
/// <c>UpdateLayeredWindow</c> call; there is no WPF window, layout or render pass per frame. Dispose
/// destroys the window, the bitmap and the timer, so nothing exists between rewrites.
/// </remarks>
internal sealed class BusyCursorIndicator : IBusyIndicator
{
    private const double Diameter = 22;
    private const double OffsetDip = 14; // below and to the right of the pointer tip, like the "working in background" cursor
    private const double TurnSeconds = 0.8;
    private const int FrameCount = 24;   // 24 frames per 0.8 s turn = 30 fps
    private const uint DIB_RGB_COLORS = 0;

    /// <summary>
    /// Premultiplied BGRA frames by pixel size, drawn once per display scale and kept for the life of the
    /// process: 46 KB at 100 % scale, 186 KB at 200 %.
    /// </summary>
    private static readonly Dictionary<int, int[][]> FrameCache = [];

    private readonly DispatcherTimer _tick;
    private readonly Stopwatch _spin = new();
    private IntPtr _hwnd, _screenDc, _memDc, _bitmap, _previousBitmap, _bits;
    private int[][]? _frames;
    private int _size, _frame = -1, _offset;
    private IntPtr _monitor;
    private POINT _last;
    private bool _disposed;

    public BusyCursorIndicator()
    {
        _tick = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(1000.0 / 30) };
        _tick.Tick += (_, _) => Update(force: false);
    }

    /// <summary>Shows the spinner. It doesn't use the estimate, and a running spinner keeps turning.</summary>
    public void Start(TimeSpan estimate) => Start();

    /// <summary>The spinner just disappears.</summary>
    public void Complete() => Dispose();

    public void Start()
    {
        if (_disposed || _hwnd != IntPtr.Zero) return;

        _hwnd = CreateWindowEx(WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOPMOST | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW,
            "Static", null, WS_POPUP, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (_hwnd == IntPtr.Zero)
        {
            Diagnostics.Log("busy", $"Indicator window failed ({Marshal.GetLastWin32Error()})");
            return;
        }
        _screenDc = GetDC(IntPtr.Zero);
        _memDc = CreateCompatibleDC(_screenDc);

        _spin.Restart();
        Update(force: true); // first frame and position before showing, so it never flashes at 0,0
        ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
        _tick.Start();
    }

    private void Update(bool force)
    {
        if (_hwnd == IntPtr.Zero || !GetCursorPos(out var cursor)) return;

        // Scale and frame size are looked up only when the pointer moves to another monitor.
        var monitor = MonitorFromPoint(cursor, MONITOR_DEFAULTTONEAREST);
        if (force || monitor != _monitor)
        {
            _monitor = monitor;
            double scale = WindowPlacement.Describe(monitor).Scale;
            _offset = (int)Math.Round(OffsetDip * scale);
            int size = (int)Math.Ceiling(Diameter * scale);
            if (size != _size && !UseSize(size, scale)) return;
            force = true;
        }

        int frame = (int)(_spin.Elapsed.TotalSeconds / TurnSeconds * FrameCount) % FrameCount;
        bool moved = cursor.X != _last.X || cursor.Y != _last.Y;
        if (!force && !moved && frame == _frame) return;

        if (force || frame != _frame)
        {
            var pixels = _frames![frame];
            Marshal.Copy(pixels, 0, _bits, pixels.Length);
            _frame = frame;
        }
        _last = cursor;

        var dst = new POINT { X = cursor.X + _offset, Y = cursor.Y + _offset };
        var size2 = new SIZE { cx = _size, cy = _size };
        var src = new POINT();
        var blend = new BLENDFUNCTION { BlendOp = AC_SRC_OVER, SourceConstantAlpha = 255, AlphaFormat = AC_SRC_ALPHA };
        UpdateLayeredWindow(_hwnd, _screenDc, ref dst, ref size2, _memDc, ref src, 0, ref blend, ULW_ALPHA);
    }

    /// <summary>Replaces the drawing surface with one of <paramref name="size"/> pixels.</summary>
    private bool UseSize(int size, double scale)
    {
        FreeBitmap();

        var header = new BITMAPINFOHEADER
        {
            biSize = Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = size,
            biHeight = -size, // top-down, matching WPF's pixel order
            biPlanes = 1,
            biBitCount = 32,
        };
        _bitmap = CreateDIBSection(_screenDc, ref header, DIB_RGB_COLORS, out _bits, IntPtr.Zero, 0);
        if (_bitmap == IntPtr.Zero)
        {
            Diagnostics.Log("busy", $"Indicator bitmap failed ({Marshal.GetLastWin32Error()})");
            return false;
        }
        _previousBitmap = SelectObject(_memDc, _bitmap);
        _size = size;

        if (!FrameCache.TryGetValue(size, out _frames))
        {
            _frames = DrawFrames(size, scale);
            FrameCache[size] = _frames;
        }
        return true;
    }

    private static int[][] DrawFrames(int size, double scale)
    {
        var rotation = new RotateTransform();
        var spinner = BuildSpinner(rotation);
        spinner.Measure(new Size(Diameter, Diameter));
        spinner.Arrange(new Rect(0, 0, Diameter, Diameter));

        var frames = new int[FrameCount][];
        for (int i = 0; i < FrameCount; i++)
        {
            rotation.Angle = i * 360.0 / FrameCount;
            var bitmap = new RenderTargetBitmap(size, size, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
            bitmap.Render(spinner);
            frames[i] = new int[size * size];
            bitmap.CopyPixels(frames[i], size * 4, 0);
        }
        return frames;
    }

    private void FreeBitmap()
    {
        if (_bitmap == IntPtr.Zero) return;
        SelectObject(_memDc, _previousBitmap);
        DeleteObject(_bitmap);
        _bitmap = _bits = IntPtr.Zero;
        _size = 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _tick.Stop();
        _spin.Stop();
        if (_hwnd != IntPtr.Zero) DestroyWindow(_hwnd);
        FreeBitmap();
        if (_memDc != IntPtr.Zero) DeleteDC(_memDc);
        if (_screenDc != IntPtr.Zero) _ = ReleaseDC(IntPtr.Zero, _screenDc);
        _hwnd = _memDc = _screenDc = IntPtr.Zero;
    }

    private static System.Windows.Controls.Grid BuildSpinner(RotateTransform rotation)
    {
        var accent = new SolidColorBrush(Color.FromRgb(0x00, 0x78, 0xD4));
        var grid = new System.Windows.Controls.Grid { Width = Diameter, Height = Diameter };

        // White disc with a soft outline, so the spinner is visible on dark and light backgrounds.
        grid.Children.Add(new Ellipse
        {
            Fill = new SolidColorBrush(Color.FromArgb(0xF0, 0xFF, 0xFF, 0xFF)),
            Stroke = new SolidColorBrush(Color.FromArgb(0x55, 0x00, 0x00, 0x00)),
            StrokeThickness = 1,
        });
        grid.Children.Add(new Ellipse
        {
            Margin = new Thickness(4),
            Stroke = new SolidColorBrush(Color.FromArgb(0x33, 0x00, 0x78, 0xD4)),
            StrokeThickness = 2.5,
        });

        // A 270° arc; each cached frame renders it at a different angle.
        const double r = (Diameter - 8) / 2 - 1.25;
        const double c = Diameter / 2;
        grid.Children.Add(new System.Windows.Shapes.Path
        {
            Stroke = accent,
            StrokeThickness = 2.5,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Data = new PathGeometry([
                new PathFigure(new Point(c, c - r),
                    [new ArcSegment(new Point(c - r, c), new Size(r, r), 0, true, SweepDirection.Clockwise, true)], false),
            ]),
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = rotation,
        });

        return grid;
    }
}
