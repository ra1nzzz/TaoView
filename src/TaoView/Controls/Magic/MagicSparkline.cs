using System.Collections.Immutable;
using System.Windows;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;

namespace TaoView.Controls.Magic;

/// <summary>
/// Lightweight native vector sparkline for Magic Widgets.
/// Renders a single StreamGeometry polyline + subtle vertical gradient area fill (max 32 sampled points, 0% idle CPU).
/// </summary>
public sealed class MagicSparkline : FrameworkElement
{
    private ImmutableArray<double> _values = ImmutableArray<double>.Empty;
    private Color _strokeColor = Color.FromRgb(0x3D, 0x7F, 0xFF);

    public ImmutableArray<double> Values
    {
        get => _values;
        set
        {
            _values = value.IsDefault ? ImmutableArray<double>.Empty : value;
            InvalidateVisual();
        }
    }

    public Color StrokeColor
    {
        get => _strokeColor;
        set
        {
            if (_strokeColor == value) return;
            _strokeColor = value;
            InvalidateVisual();
        }
    }

    public MagicSparkline()
    {
        IsHitTestVisible = false;
        Height = 40;
        SnapsToDevicePixels = false;
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        double w = ActualWidth > 0 ? ActualWidth : Width;
        double h = ActualHeight > 0 ? ActualHeight : Height;
        if (double.IsNaN(w) || double.IsNaN(h) || w < 8 || h < 8) return;

        // Collect finite points and downsample uniformly to <= 32 points
        var finite = new List<double>(_values.Length);
        foreach (double v in _values)
        {
            if (double.IsFinite(v)) finite.Add(v);
        }

        if (finite.Count == 0)
        {
            // Subtle muted baseline when waiting for first data pull
            var basePen = new Pen(FreezeBrush(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF)), 1.0);
            basePen.Freeze();
            dc.DrawLine(basePen, new Point(0, h * 0.5), new Point(w, h * 0.5));
            return;
        }

        if (finite.Count == 1)
        {
            finite.Add(finite[0]);
        }

        const int maxSamples = 32;
        var pts = new List<double>(Math.Min(finite.Count, maxSamples));
        if (finite.Count <= maxSamples)
        {
            pts.AddRange(finite);
        }
        else
        {
            double step = (double)(finite.Count - 1) / (maxSamples - 1);
            for (int i = 0; i < maxSamples; i++)
            {
                int idx = Math.Clamp((int)Math.Round(i * step), 0, finite.Count - 1);
                pts.Add(finite[idx]);
            }
        }

        double min = double.MaxValue;
        double max = double.MinValue;
        foreach (double v in pts)
        {
            if (v < min) min = v;
            if (v > max) max = v;
        }

        double range = max - min;
        const double padY = 3.0;
        double usableH = Math.Max(4.0, h - padY * 2.0);
        double dx = w / Math.Max(1, pts.Count - 1);

        var mapped = new Point[pts.Count];
        for (int i = 0; i < pts.Count; i++)
        {
            double norm = range > 1e-9 ? (pts[i] - min) / range : 0.5;
            double x = i * dx;
            double y = padY + (1.0 - norm) * usableH;
            mapped[i] = new Point(x, y);
        }

        // 18% -> 0% vertical area fill
        var area = new StreamGeometry();
        using (var ctx = area.Open())
        {
            ctx.BeginFigure(new Point(mapped[0].X, h), isFilled: true, isClosed: true);
            ctx.LineTo(mapped[0], isStroked: false, isSmoothJoin: false);
            for (int i = 1; i < mapped.Length; i++)
            {
                ctx.LineTo(mapped[i], isStroked: false, isSmoothJoin: true);
            }
            ctx.LineTo(new Point(mapped[^1].X, h), isStroked: false, isSmoothJoin: false);
        }
        area.Freeze();

        var fillBrush = new LinearGradientBrush(
            Color.FromArgb(0x30, _strokeColor.R, _strokeColor.G, _strokeColor.B),
            Color.FromArgb(0x00, _strokeColor.R, _strokeColor.G, _strokeColor.B),
            new Point(0, 0),
            new Point(0, 1));
        fillBrush.Freeze();
        dc.DrawGeometry(fillBrush, null, area);

        // Crisp 1.6 DIP rounded polyline
        var line = new StreamGeometry();
        using (var ctx = line.Open())
        {
            ctx.BeginFigure(mapped[0], isFilled: false, isClosed: false);
            for (int i = 1; i < mapped.Length; i++)
            {
                ctx.LineTo(mapped[i], isStroked: true, isSmoothJoin: true);
            }
        }
        line.Freeze();

        var strokePen = new Pen(FreezeBrush(_strokeColor), 1.6)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        strokePen.Freeze();
        dc.DrawGeometry(null, strokePen, line);
    }

    private static SolidColorBrush FreezeBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
