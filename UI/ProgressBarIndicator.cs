using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using CopyFixPaste.Core;
using CopyFixPaste.Services;
using static CopyFixPaste.Services.NativeMethods;

namespace CopyFixPaste;

/// <summary>
/// A thin progress bar below the mouse pointer while a rewrite runs, filled from left to right by the completion
/// estimate. Like the spinner it never takes focus and lets clicks through. Time spent waiting for a network
/// connection doesn't count, so the bar stands still then; a wait longer than <see cref="WaitClock.ShowAfter"/> turns
/// it yellow.
/// </summary>
/// <remarks>
/// Built for minimal cost, the same way as <see cref="BusyCursorIndicator"/>: one layered window, pixels written
/// straight into its bitmap (no WPF rendering per frame), and one 30 fps timer while shown that repaints only when
/// the fill grows by a pixel and moves the window only when the pointer moves. On <see cref="Complete"/> the bar fills
/// up, stays 150 ms, and disposes itself: then no window, bitmap or timer is left.
/// </remarks>
internal sealed class ProgressBarIndicator : IBusyIndicator
{
    private const int HideAfterMs = 150;
    private const uint DIB_RGB_COLORS = 0;

    private readonly DispatcherTimer _tick;
    private readonly Stopwatch _clock = new();
    private readonly WaitClock _wait;
    private Stopwatch? _completed;
    private TimeSpan _estimate;
    private IntPtr _hwnd, _screenDc, _memDc, _bitmap, _previousBitmap, _bits;
    private int[] _track = [], _waitTrack = [], _pixels = [];
    private ProgressBarGeometry _geometry;
    private RECT _work;
    private IntPtr _monitor;
    private POINT _last;
    private int _fill = -1;
    private int _pointerBaseSize = PointerSize.DefaultBaseSize;
    private bool _disposed, _bitmapFailed, _waitShown;

    public ProgressBarIndicator()
    {
        _tick = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(1000.0 / 30) };
        _tick.Tick += (_, _) => Update(force: false);
        _wait = new WaitClock(() => _clock.Elapsed);
    }

    /// <summary>For tests: every bitmap fails, as when GDI handles run out. Nothing is drawn then.</summary>
    internal bool FailBitmapsForTest { get; init; }

    /// <summary>Where the user's pointer size comes from: the current user's registry; tests give a value.</summary>
    internal Func<int> PointerBaseSize { get; init; } = PointerSize.BaseSizeForCurrentUser;

    /// <summary>Whether the bar's window exists.</summary>
    internal bool IsShown => _hwnd != IntPtr.Zero;

    /// <summary>How full the bar is now, 0 to 1.</summary>
    internal double Progress => _completed is not null ? 1 : CompletionEstimator.Progress(_wait.Working, _estimate);

    /// <summary>Whether the frame timer runs.</summary>
    internal bool IsTicking => _tick.IsEnabled;

    /// <summary>For tests: one frame, as the timer would run it.</summary>
    internal void TickForTest() => Update(force: false);

    public void Start(TimeSpan estimate)
    {
        if (_disposed) return;
        _estimate = estimate;
        _clock.Restart();
        Show();
    }

    public void Hold()
    {
        if (_disposed) return;
        _clock.Reset(); // without time passing the bar stays empty
        Show();
    }

    /// <summary>Shows the bar, or draws it again, for what <see cref="_clock"/> now says.</summary>
    private void Show()
    {
        _pointerBaseSize = PointerBaseSize(); // once per rewrite, not per frame
        _completed = null;
        _wait.Restart();

        if (_hwnd == IntPtr.Zero)
        {
            _hwnd = CreateWindowEx(WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOPMOST | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW,
                "Static", null, WS_POPUP, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero)
            {
                Diagnostics.Log("busy", $"Progress bar window failed ({Marshal.GetLastWin32Error()})");
                return;
            }
            _screenDc = GetDC(IntPtr.Zero);
            _memDc = CreateCompatibleDC(_screenDc);
            Update(force: true); // first frame and position before showing, so it never flashes at 0,0
            ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
            _tick.Start();
        }
        else
        {
            Update(force: true);
        }
    }

    public void SetNetworkWait(bool waiting)
    {
        if (_disposed) return;
        _wait.SetWaiting(waiting);
        Update(force: false);
    }

    public void Complete()
    {
        if (_disposed) return;
        if (_hwnd == IntPtr.Zero)
        {
            Dispose();
            return;
        }
        _completed = Stopwatch.StartNew();
        Update(force: false);
    }

    private void Update(bool force)
    {
        if (_hwnd == IntPtr.Zero) return;
        if (_completed is { ElapsedMilliseconds: >= HideAfterMs })
        {
            Dispose();
            return;
        }
        if (!GetCursorPos(out var cursor)) return;

        // Scale and size are looked up only when the pointer moves to another monitor.
        var monitor = MonitorFromPoint(cursor, MONITOR_DEFAULTTONEAREST);
        if (force || monitor != _monitor)
        {
            _monitor = monitor;
            (_work, double scale) = WindowPlacement.Describe(monitor);
            // The system metric is the nominal size; an enlarged pointer (accessibility setting) is only in the registry.
            int cursorHeight = PointerSize.CursorHeight(Math.Max(0, GetSystemMetricsForDpi(SM_CYCURSOR, (uint)Math.Round(96 * scale))),
                _pointerBaseSize, scale);
            var geometry = ProgressBarGeometry.For(cursorHeight, scale);
            if (geometry != _geometry && !UseSize(geometry))
            {
                _monitor = IntPtr.Zero; // try again on the next frame
                return;
            }
            force = true;
        }
        if (_bitmap == IntPtr.Zero) return; // nothing to draw into

        int fill = ProgressBarPixels.FillWidth(Progress, _geometry.Width);
        bool waitShown = _completed is null && _wait.ShowsWait;
        bool moved = cursor.X != _last.X || cursor.Y != _last.Y;
        if (!force && !moved && fill == _fill && waitShown == _waitShown) return;

        if (force || fill != _fill || waitShown != _waitShown)
        {
            if (waitShown)
                ProgressBarPixels.Compose(_waitTrack, _pixels, _geometry.Width, _geometry.Height, fill, ProgressBarPixels.WaitFill);
            else
                ProgressBarPixels.Compose(_track, _pixels, _geometry.Width, _geometry.Height, fill);
            Marshal.Copy(_pixels, 0, _bits, _pixels.Length);
            _fill = fill;
            _waitShown = waitShown;
        }
        _last = cursor;

        var (x, y) = _geometry.Place(cursor.X, cursor.Y, _work);
        var dst = new POINT { X = x, Y = y };
        var size = new SIZE { cx = _geometry.Width, cy = _geometry.Height };
        var src = new POINT();
        var blend = new BLENDFUNCTION { BlendOp = AC_SRC_OVER, SourceConstantAlpha = 255, AlphaFormat = AC_SRC_ALPHA };
        UpdateLayeredWindow(_hwnd, _screenDc, ref dst, ref size, _memDc, ref src, 0, ref blend, ULW_ALPHA);
    }

    /// <summary>Replaces the drawing surface with one of the geometry's size and draws its empty track.</summary>
    private bool UseSize(ProgressBarGeometry geometry)
    {
        FreeBitmap();
        var header = new BITMAPINFOHEADER
        {
            biSize = Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = geometry.Width,
            biHeight = -geometry.Height, // top-down
            biPlanes = 1,
            biBitCount = 32,
        };
        _bitmap = FailBitmapsForTest ? IntPtr.Zero : CreateDIBSection(_screenDc, ref header, DIB_RGB_COLORS, out _bits, IntPtr.Zero, 0);
        if (_bitmap == IntPtr.Zero)
        {
            _bits = IntPtr.Zero;
            if (!_bitmapFailed) Diagnostics.Log("busy", $"Progress bar bitmap failed ({Marshal.GetLastWin32Error()})"); // once, not per frame
            _bitmapFailed = true;
            return false;
        }
        _previousBitmap = SelectObject(_memDc, _bitmap);
        _geometry = geometry;
        _track = ProgressBarPixels.Track(geometry.Width, geometry.Height);
        _waitTrack = ProgressBarPixels.Track(geometry.Width, geometry.Height, ProgressBarPixels.WaitTrack);
        _pixels = new int[_track.Length];
        _fill = -1;
        return true;
    }

    private void FreeBitmap()
    {
        if (_bitmap == IntPtr.Zero) return;
        SelectObject(_memDc, _previousBitmap);
        DeleteObject(_bitmap);
        _bitmap = _bits = IntPtr.Zero;
        _geometry = default;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _tick.Stop();
        _clock.Stop();
        if (_hwnd != IntPtr.Zero) DestroyWindow(_hwnd);
        FreeBitmap();
        if (_memDc != IntPtr.Zero) DeleteDC(_memDc);
        if (_screenDc != IntPtr.Zero) _ = ReleaseDC(IntPtr.Zero, _screenDc);
        _hwnd = _memDc = _screenDc = IntPtr.Zero;
    }
}

/// <summary>
/// The bar's size and place in physical pixels: three and a half cursor heights long, 6 DIP thick, its top-left corner below the
/// pointer's tip by three quarters of the cursor height plus 4 DIP, so it clears the arrow.
/// </summary>
internal readonly record struct ProgressBarGeometry(int Width, int Height, int Below, int Above)
{
    public const double ThicknessDip = 6, GapDip = 4, LengthInCursorHeights = 3.5;

    public static ProgressBarGeometry For(int cursorHeight, double scale) => new(
        Width: (int)Math.Round(LengthInCursorHeights * cursorHeight),
        Height: Math.Max(4, (int)Math.Round(ThicknessDip * scale)),
        Below: (int)Math.Round(cursorHeight * 0.75 + GapDip * scale),
        Above: (int)Math.Round(GapDip * scale));

    /// <summary>
    /// The top-left corner for a pointer at (<paramref name="x"/>, <paramref name="y"/>): below it, or above it when it
    /// is too close to the bottom of the work area, and moved left at the right edge.
    /// </summary>
    public (int X, int Y) Place(int x, int y, RECT work)
    {
        int top = y + Below;
        if (top + Height > work.Bottom) top = y - Above - Height;
        int left = Math.Max(work.Left, Math.Min(x, work.Right - Width));
        return (left, top);
    }
}

/// <summary>
/// The bar's pixels, premultiplied BGRA, top-down. A white track with a soft dark outline (visible on light and dark
/// backgrounds) and rounded ends; the accent fill inside it, rounded at both ends too. Anti-aliased by the distance
/// of each pixel's centre from the rounded shape. While a network wait shows, the track is a pale and the fill a
/// muted yellow. Colours are 0xRRGGBB.
/// </summary>
internal static class ProgressBarPixels
{
    private const double TrackAlpha = 0xF0 / 255.0, OutlineAlpha = 0x55 / 255.0;
    public const int White = 0xFFFFFF, Accent = 0x0078D4, WaitTrack = 0xF4E6B4, WaitFill = 0xC4962B;

    /// <summary>The fill's width in pixels inside the outline for a progress of 0 to 1.</summary>
    public static int FillWidth(double progress, int width) =>
        (int)Math.Round(Math.Clamp(progress, 0, 1) * Math.Max(0, width - 2));

    public static int[] Track(int width, int height, int color = White)
    {
        int red = (color >> 16) & 0xFF, green = (color >> 8) & 0xFF, blue = color & 0xFF;
        var pixels = new int[width * height];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                double outer = Coverage(x, y, 0, width, 0, height);
                double inner = Coverage(x, y, 1, width - 1, 1, height - 1);
                double alpha = inner * TrackAlpha + Math.Max(0, outer - inner) * OutlineAlpha;
                double paint = inner * TrackAlpha;
                pixels[y * width + x] = Pack(alpha: (int)Math.Round(255 * alpha),
                    r: (int)Math.Round(red * paint), g: (int)Math.Round(green * paint), b: (int)Math.Round(blue * paint));
            }
        }
        return pixels;
    }

    /// <summary>Writes the track with <paramref name="fill"/> pixels of <paramref name="color"/> from the left into <paramref name="target"/>.</summary>
    public static void Compose(int[] track, int[] target, int width, int height, int fill, int color = Accent)
    {
        int red = (color >> 16) & 0xFF, green = (color >> 8) & 0xFF, blue = color & 0xFF;
        Array.Copy(track, target, track.Length);
        if (fill <= 0) return;

        // The fill is a rounded bar inside the outline, at least as long as it is high so its ends stay round,
        // cut off at its width.
        double right = 1 + fill;
        double shapeRight = Math.Max(right, 1 + (height - 2));
        for (int y = 1; y < height - 1; y++)
        {
            for (int x = 1; x < Math.Min(width - 1, (int)Math.Ceiling(right)); x++)
            {
                double cover = Coverage(x, y, 1, shapeRight, 1, height - 1) * Math.Clamp(right - x, 0, 1);
                if (cover <= 0) continue;
                int i = y * width + x;
                int under = target[i];
                double keep = 1 - cover;
                target[i] = Pack(
                    alpha: (int)Math.Round(255 * cover + ((under >> 24) & 0xFF) * keep),
                    r: (int)Math.Round(red * cover + ((under >> 16) & 0xFF) * keep),
                    g: (int)Math.Round(green * cover + ((under >> 8) & 0xFF) * keep),
                    b: (int)Math.Round(blue * cover + (under & 0xFF) * keep));
            }
        }
    }

    /// <summary>How much of pixel (x, y) a capsule (a rectangle with fully rounded left and right ends) covers, 0 to 1.</summary>
    private static double Coverage(int x, int y, double left, double right, double top, double bottom)
    {
        double radius = (bottom - top) / 2;
        if (radius <= 0 || right <= left) return 0;
        double cx = x + 0.5, cy = y + 0.5, mid = top + radius;
        double from = left + radius, to = Math.Max(from, right - radius);
        double nearest = Math.Clamp(cx, from, to);
        double distance = Math.Sqrt((cx - nearest) * (cx - nearest) + (cy - mid) * (cy - mid));
        return Math.Clamp(radius - distance + 0.5, 0, 1);
    }

    private static int Pack(int alpha, int r, int g, int b) =>
        (Math.Clamp(alpha, 0, 255) << 24) | (Math.Clamp(r, 0, 255) << 16) | (Math.Clamp(g, 0, 255) << 8) | Math.Clamp(b, 0, 255);
}
