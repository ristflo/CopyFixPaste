using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace CopyFixPaste;

/// <summary>One bar: its value, its axis label (null for none) and the text of its hover card.</summary>
internal sealed record ChartBar(double Value, string? Label, string Details);

/// <summary>
/// The column chart of the Statistics tab: one series, drawn in <see cref="OnRender"/> without a chart library. The
/// look follows the data-visualisation rules the app uses: thin columns (at most 24 DIP) in the accent colour with
/// 4-DIP rounded tops and square bases, at least 2 DIP of surface between neighbours, hairline grid lines, a value
/// axis with clean ticks, sparse axis labels and text in the text colours, never in the bar colour. Pointing at a
/// column (anywhere in its slot, which is wider than the bar) or moving with the arrow keys shows a card with the
/// details; the card's text is also the control's accessible name.
/// </summary>
internal sealed class StatisticsChart : FrameworkElement
{
    private const double MaxBarWidth = 24, MinGap = 2, Corner = 4;
    private const double TopPad = 8, AxisGap = 8, LabelHeight = 18, FontSize = 11;

    // These colours mirror Accent, AccentPressed, the hover fill, Text, SubtleText, the card and the borders in
    // Theme.xaml: OnRender draws without resource lookups. Change both together.
    private static readonly Brush Bar = Frozen(Color.FromRgb(0x00, 0x78, 0xD4));
    private static readonly Brush BarHover = Frozen(Color.FromRgb(0x00, 0x5A, 0x9E));
    private static readonly Brush SlotHover = Frozen(Color.FromRgb(0xF0, 0xF0, 0xF0));
    private static readonly Brush TextBrush = Frozen(Color.FromRgb(0x1B, 0x1B, 0x1B));
    private static readonly Brush SubtleText = Frozen(Color.FromRgb(0x61, 0x61, 0x61));
    private static readonly Brush CardFill = Frozen(Colors.White);
    private static readonly Brush GridBrush = Frozen(Color.FromRgb(0xE7, 0xE7, 0xE7));
    private static readonly Brush BaselineBrush = Frozen(Color.FromRgb(0xC2, 0xC2, 0xC2));
    private static readonly Brush CardBorderBrush = Frozen(Color.FromRgb(0xD1, 0xD1, 0xD1));

    private static readonly double[] StepMultiples = [1, 2, 5, 10];

    private IReadOnlyList<ChartBar> _bars = [];
    private string _emptyText = "";
    private int _hover = -1;

    /// <summary>The plot area and the slot width of the last render, for hit testing.</summary>
    private Rect _plot;
    private double _slot;

    public StatisticsChart()
    {
        Focusable = true;
        FocusVisualStyle = null; // the highlighted column shows the focus
        ClipToBounds = true;
        SnapsToDevicePixels = true;
    }

    /// <summary>The bars, oldest first, and the text shown when they are all zero.</summary>
    public void SetData(IReadOnlyList<ChartBar> bars, string emptyText)
    {
        _bars = bars;
        _emptyText = emptyText;
        _hover = -1;
        AutomationProperties.SetName(this, bars.Any(b => b.Value > 0) ? "Chart. Use the arrow keys to read each column." : emptyText);
        InvalidateVisual();
    }

    /// <summary>The highlighted column, or -1.</summary>
    internal int Hover => _hover;

    internal IReadOnlyList<ChartBar> Bars => _bars;

    // ---------------- Interaction ----------------

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        SetHover(IndexAt(e.GetPosition(this)));
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (!IsKeyboardFocused) SetHover(-1);
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_bars.Count == 0) return;
        int last = _bars.Count - 1;
        int? target = e.Key switch
        {
            Key.Left => _hover < 0 ? last : Math.Max(0, _hover - 1),
            Key.Right => _hover < 0 ? last : Math.Min(last, _hover + 1),
            Key.Home => 0,
            Key.End => last,
            Key.Escape => -1,
            _ => null,
        };
        if (target is { } index)
        {
            SetHover(index);
            e.Handled = true;
        }
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnLostKeyboardFocus(e);
        if (!IsMouseOver) SetHover(-1);
    }

    internal void SetHover(int index)
    {
        if (index == _hover) return;
        _hover = index;
        if (index >= 0)
        {
            var old = AutomationProperties.GetName(this);
            var name = _bars[index].Details.Replace(Environment.NewLine, ". ", StringComparison.Ordinal);
            AutomationProperties.SetName(this, name);
            // Tells a listening screen reader that the name changed; there is no peer while nobody asked for one.
            UIElementAutomationPeer.FromElement(this)?.RaisePropertyChangedEvent(AutomationElementIdentifiers.NameProperty, old, name);
        }
        InvalidateVisual();
    }

    /// <summary>A plain FrameworkElement has no automation peer, so the chart brings its own: an image with a name.</summary>
    protected override AutomationPeer OnCreateAutomationPeer() => new ChartAutomationPeer(this);

    private sealed class ChartAutomationPeer(StatisticsChart chart) : FrameworkElementAutomationPeer(chart)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image;

        protected override string GetClassNameCore() => nameof(StatisticsChart);

        protected override string GetNameCore() => AutomationProperties.GetName(Owner);

        protected override bool IsContentElementCore() => true;

        protected override bool IsControlElementCore() => true;
    }

    /// <summary>The column under a point: its whole slot from top to bottom counts, so thin columns are easy to hit.</summary>
    internal int IndexAt(Point point)
    {
        if (_bars.Count == 0 || _slot <= 0 || point.X < _plot.Left || point.X >= ActualWidth || point.Y < 0 || point.Y > ActualHeight)
            return -1;
        return Math.Min(_bars.Count - 1, (int)((point.X - _plot.Left) / _slot));
    }

    // ---------------- Drawing ----------------

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth, height = ActualHeight;
        if (width <= 0 || height <= 0) return;
        double pixel = 1 / VisualTreeHelper.GetDpi(this).DpiScaleX;
        // Hairlines one device pixel wide at every scale.
        var grid = FrozenPen(GridBrush, pixel);
        var baseline = FrozenPen(BaselineBrush, pixel);

        double max = _bars.Count == 0 ? 0 : _bars.Max(b => b.Value);
        var (top, step) = NiceScale(max);

        // The value axis: tick labels on the left, as wide as the widest one.
        var ticks = new List<(double Value, FormattedText Text)>();
        for (double v = 0; v <= top + step / 2; v += step) ticks.Add((v, Text(Tick(v), SubtleText)));
        double gutter = ticks.Max(t => t.Text.Width) + AxisGap;

        _plot = new Rect(gutter, TopPad, Math.Max(0, width - gutter - 2), Math.Max(0, height - TopPad - LabelHeight));
        _slot = _bars.Count > 0 ? _plot.Width / _bars.Count : 0;
        double Y(double value) => _plot.Bottom - value / top * _plot.Height;

        foreach (var (value, text) in ticks)
        {
            double y = Snap(Y(value), pixel);
            dc.DrawLine(value == 0 ? baseline : grid, new Point(_plot.Left, y), new Point(_plot.Right, y));
            dc.DrawText(text, new Point(gutter - AxisGap - text.Width, Y(value) - text.Height / 2));
        }

        if (_hover >= 0 && _hover < _bars.Count)
            dc.DrawRectangle(SlotHover, null, new Rect(_plot.Left + _hover * _slot, _plot.Top, _slot, _plot.Height));

        double barWidth = Math.Max(1, Math.Min(MaxBarWidth, _slot - MinGap));
        double BarLeft(int i) => _plot.Left + i * _slot + (_slot - barWidth) / 2;
        for (int i = 0; i < _bars.Count; i++)
        {
            var bar = _bars[i];
            if (bar.Value <= 0) continue;
            double barTop = Math.Min(Y(bar.Value), _plot.Bottom - pixel); // a tiny value still shows a sliver
            dc.DrawGeometry(i == _hover ? BarHover : Bar, null, Column(BarLeft(i), barTop, barWidth, Snap(_plot.Bottom, pixel) - pixel / 2));
        }

        // Axis labels from the newest backwards, so the newest always has one; a label that would touch the one to
        // its right is left out.
        double labelLeft = double.PositiveInfinity;
        for (int i = _bars.Count - 1; i >= 0; i--)
        {
            if (_bars[i].Label is not { } text) continue;
            var label = Text(text, SubtleText);
            double left = Math.Clamp(BarLeft(i) + barWidth / 2 - label.Width / 2, 0, Math.Max(0, width - label.Width));
            if (left + label.Width + 6 > labelLeft) continue;
            dc.DrawText(label, new Point(left, _plot.Bottom + 3));
            labelLeft = left;
        }

        if (max <= 0 && _emptyText.Length > 0)
        {
            var empty = Text(_emptyText, SubtleText);
            empty.MaxTextWidth = Math.Max(1, _plot.Width - 16);
            empty.TextAlignment = TextAlignment.Center;
            dc.DrawText(empty, new Point(_plot.Left + 8, _plot.Top + (_plot.Height - empty.Height) / 2));
        }

        if (_hover >= 0 && _hover < _bars.Count) DrawCard(dc, _bars[_hover], Y(_bars[_hover].Value), FrozenPen(CardBorderBrush, pixel));
    }

    /// <summary>The hover card above the column, kept inside the chart.</summary>
    private void DrawCard(DrawingContext dc, ChartBar bar, double barTop, Pen border)
    {
        var text = Text(bar.Details, TextBrush);
        text.SetFontWeight(FontWeights.SemiBold, 0, bar.Details.IndexOf(Environment.NewLine, StringComparison.Ordinal) is int n and >= 0 ? n : bar.Details.Length);
        const double padX = 8, padY = 6;
        double w = text.Width + 2 * padX, h = text.Height + 2 * padY;
        double centre = _plot.Left + (_hover + 0.5) * _slot;
        double x = Math.Clamp(centre - w / 2, 0, Math.Max(0, ActualWidth - w));
        double y = Math.Clamp(Math.Min(barTop, _plot.Bottom) - h - 6, 0, Math.Max(0, ActualHeight - h));
        dc.DrawRoundedRectangle(CardFill, border, new Rect(x + 0.5, y + 0.5, w, h), Corner, Corner);
        dc.DrawText(text, new Point(x + padX + 0.5, y + padY + 0.5));
    }

    /// <summary>A column with rounded top corners and a square base on the baseline.</summary>
    private static StreamGeometry Column(double x, double top, double width, double bottom)
    {
        double r = Math.Min(Corner, Math.Min(width / 2, bottom - top));
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            g.BeginFigure(new Point(x, bottom), isFilled: true, isClosed: true);
            g.LineTo(new Point(x, top + r), false, false);
            g.ArcTo(new Point(x + r, top), new Size(r, r), 0, false, SweepDirection.Clockwise, false, false);
            g.LineTo(new Point(x + width - r, top), false, false);
            g.ArcTo(new Point(x + width, top + r), new Size(r, r), 0, false, SweepDirection.Clockwise, false, false);
            g.LineTo(new Point(x + width, bottom), false, false);
        }
        geometry.Freeze();
        return geometry;
    }

    /// <summary>
    /// The top of the value axis and its tick step: 1, 2 or 5 times a power of ten, for about four ticks. Whole
    /// numbers only, since every value is a count.
    /// </summary>
    internal static (double Top, double Step) NiceScale(double max)
    {
        if (max <= 0) return (4, 1);
        double raw = Math.Max(1, max / 4);
        double power = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        double step = StepMultiples.Select(m => m * power).First(s => s >= raw);
        return (Math.Ceiling(max / step) * step, step);
    }

    /// <summary>Tick labels: in full below 10,000, compact from there (10K, 20K).</summary>
    private static string Tick(double value) => Services.Statistics.StatisticsText.Compact(value, CultureInfo.CurrentCulture);

    /// <summary>A 1-pixel line centred on a device pixel, so it stays sharp at any scale.</summary>
    private static double Snap(double y, double pixel) => Math.Round(y / pixel) * pixel + pixel / 2;

    private FormattedText Text(string text, Brush brush) => new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
        new Typeface(TextElement.GetFontFamily(this), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), FontSize, brush,
        VisualTreeHelper.GetDpi(this).PixelsPerDip);

    private static SolidColorBrush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Pen FrozenPen(Brush brush, double thickness)
    {
        var pen = new Pen(brush, thickness);
        pen.Freeze();
        return pen;
    }
}
