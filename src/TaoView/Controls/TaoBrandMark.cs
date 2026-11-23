using System.Windows;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace TaoView.Controls;

/// <summary>
/// Crisp 16x16 monochrome white vector brand mark for TopBar ("韬定律 + 视界" dual orbital arcs + luminous vision core).
/// Static frozen geometry -> 0% idle CPU/GPU, razor-sharp at 16 DIP on both 1080p and 4K.
/// </summary>
public sealed class TaoBrandMark : FrameworkElement
{
    public static readonly DependencyProperty ForegroundProperty =
        DependencyProperty.Register(nameof(Foreground), typeof(Brush), typeof(TaoBrandMark),
            new FrameworkPropertyMetadata(CreateDefaultBrush(), FrameworkPropertyMetadataOptions.AffectsRender));

    public Brush Foreground
    {
        get => (Brush)GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    private static readonly Brush CoreBrush = CreateFrozenBrush(Color.FromRgb(0xFF, 0xFF, 0xFF));
    private static readonly StreamGeometry ArcsGeometry = BuildArcsGeometry();

    public TaoBrandMark()
    {
        Width = 16;
        Height = 16;
        IsHitTestVisible = false;
    }

    private static Brush CreateDefaultBrush() => CreateFrozenBrush(Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF));

    private static SolidColorBrush CreateFrozenBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static StreamGeometry BuildArcsGeometry()
    {
        // Canonical 16x16 dual golden orbital arcs (inspired by "韬定律 + 视界")
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            // Upper-left to upper-right sweeping outer orbit arc
            ctx.BeginFigure(new Point(2.3, 9.6), isFilled: false, isClosed: false);
            ctx.ArcTo(new Point(13.2, 4.6), new Size(6.4, 5.6), -24, isLargeArc: false, SweepDirection.Clockwise, isStroked: true, isSmoothJoin: true);

            // Lower-right to lower-left counter orbital arc
            ctx.BeginFigure(new Point(13.7, 6.4), isFilled: false, isClosed: false);
            ctx.ArcTo(new Point(2.8, 11.4), new Size(6.4, 5.6), -24, isLargeArc: false, SweepDirection.Clockwise, isStroked: true, isSmoothJoin: true);
        }
        g.Freeze();
        return g;
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double w = ActualWidth > 0 ? ActualWidth : 16;
        double h = ActualHeight > 0 ? ActualHeight : 16;
        double scale = Math.Min(w, h) / 16.0;

        dc.PushTransform(new ScaleTransform(scale, scale));

        var pen = new Pen(Foreground, 1.5)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        pen.Freeze();

        dc.DrawGeometry(null, pen, ArcsGeometry);
        // Solid luminous vision core at center
        dc.DrawEllipse(CoreBrush, null, new Point(8.0, 8.0), 2.15, 2.15);

        dc.Pop();
    }
}
