using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using CopyFixPaste.Core;
using CopyFixPaste.Services;
using static CopyFixPaste.Services.NativeMethods;

namespace CopyFixPaste;

/// <summary>
/// A small spinner that follows the mouse pointer while a rewrite is running. It never takes focus and
/// lets clicks through, so it can't disturb the app the result is pasted into. Unlike swapping the
/// system cursor, nothing is left behind if CopyFixPaste exits unexpectedly. While the rewrite has waited longer than
/// <see cref="WaitClock.ShowAfter"/> for a network connection, the arc is yellow.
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
    /// Premultiplied BGRA frames by pixel size and colour, drawn once per display scale and kept for the life of the
    /// process: 46 KB at 100 % scale, 186 KB at 200 %. The yellow ones only once a wait was shown.
    /// </summary>
    private static readonly Dictionary<(int Size, bool Wait), int[][]> FrameCache = [];

    private static readonly Color Accent = Color.FromRgb(0x00, 0x78, 0xD4);
    private static readonly Color WaitColor = Color.FromRgb(0xC4, 0x96, 0x2B); // the progress bar's wait fill

    private readonly DispatcherTimer _tick;
    private readonly Stopwatch _spin = new();
    private readonly WaitClock _wait;
    private IntPtr _hwnd, _screenDc, _memDc, _bitmap, _previousBitmap, _bits;
    private int[][]? _frames, _waitFrames;
    private int _size, _frame = -1, _offset;
    private double _scale = 1;
    private IntPtr _monitor;
    private POINT _last;
    private bool _disposed, _waitShown;

    public BusyCursorIndicator()
    {
        _tick = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(1000.0 / 30) };
        _tick.Tick += (_, _) => Update(force: false);
        _wait = new WaitClock(() => _spin.Elapsed);
    }

    /// <summary>Shows the spinner turning. It doesn't use the estimate, and a running spinner keeps turning.</summary>
    public void Start(TimeSpan estimate)
    {
        if (_disposed) return;
        _wait.Restart(); // a new rewrite has not waited yet
        _spin.Start();
        Show();
    }

    public void Hold()
    {
        if (_disposed) return;
        _wait.Restart();
        _spin.Stop(); // the frame follows from this clock, so the spinner stays as it is
        Show();
    }

    /// <summary>For tests: every bitmap fails, as when GDI handles run out. Nothing is drawn then.</summary>
    internal bool FailBitmapsForTest { get; init; }

    /// <summary>Whether the spinner's window exists.</summary>
    internal bool IsShown => _hwnd != IntPtr.Zero;

    /// <summary>Whether the spinner turns.</summary>
    internal bool IsTurning => _spin.IsRunning;

    /// <summary>The spinner just disappears.</summary>
    public void Complete() => Dispose();

    public void SetNetworkWait(bool waiting)
    {
        if (_disposed) return;
        _wait.SetWaiting(waiting);
        Update(force: false);
    }

    private void Show()
    {
        if (_hwnd != IntPtr.Zero) return;

        _hwnd = CreateWindowEx(WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOPMOST | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW,
            "Static", null, WS_POPUP, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (_hwnd == IntPtr.Zero)
        {
            Diagnostics.Log("busy", $"Indicator window failed ({Marshal.GetLastWin32Error()})");
            return;
        }
        _screenDc = GetDC(IntPtr.Zero);
        _memDc = CreateCompatibleDC(_screenDc);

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
        if (_bitmap == IntPtr.Zero) return; // nothing to draw into

        int frame = (int)(_spin.Elapsed.TotalSeconds / TurnSeconds * FrameCount) % FrameCount;
        bool waitShown = _wait.ShowsWait;
        bool moved = cursor.X != _last.X || cursor.Y != _last.Y;
        if (!force && !moved && frame == _frame && waitShown == _waitShown) return;

        if (force || frame != _frame || waitShown != _waitShown)
        {
            var frames = waitShown ? _waitFrames ??= Frames(_size, _scale, wait: true) : _frames!;
            var pixels = frames[frame];
            Marshal.Copy(pixels, 0, _bits, pixels.Length);
            _frame = frame;
            _waitShown = waitShown;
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
        _bitmap = FailBitmapsForTest ? IntPtr.Zero : CreateDIBSection(_screenDc, ref header, DIB_RGB_COLORS, out _bits, IntPtr.Zero, 0);
        if (_bitmap == IntPtr.Zero)
        {
            Diagnostics.Log("busy", $"Indicator bitmap failed ({Marshal.GetLastWin32Error()})");
            return false;
        }
        _previousBitmap = SelectObject(_memDc, _bitmap);
        _size = size;
        _scale = scale;
        _frames = Frames(size, scale, wait: false);
        _waitFrames = null;
        return true;
    }

    private static int[][] Frames(int size, double scale, bool wait)
    {
        if (!FrameCache.TryGetValue((size, wait), out var frames))
        {
            frames = DrawFrames(size, scale, wait ? WaitColor : Accent);
            FrameCache[(size, wait)] = frames;
        }
        return frames;
    }

    private static int[][] DrawFrames(int size, double scale, Color color)
    {
        var rotation = new RotateTransform();
        var spinner = BuildSpinner(rotation, color);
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

    /// <summary>The spinner in <paramref name="color"/>; internal for a test that renders it.</summary>
    internal static System.Windows.Controls.Grid BuildSpinner(RotateTransform rotation, Color color)
    {
        var accent = new SolidColorBrush(color);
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
            Stroke = new SolidColorBrush(Color.FromArgb(0x33, color.R, color.G, color.B)),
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
