using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using TaoView.Controls.Motion;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace TaoView.Controls;

/// <summary>
/// Ultra-lightweight vector circular progress gauge for CPU/RAM rings with zero heavy visual tree overhead.
/// Smoothly sweeps arcs on large jumps (&gt;=1.5%) via GPU-friendly Fluid EaseOut and releases its clock immediately (0% idle CPU).
/// </summary>
public sealed class RingProgressControl : FrameworkElement
{
    public static readonly DependencyProperty PercentageProperty =
        DependencyProperty.Register(nameof(Percentage), typeof(double), typeof(RingProgressControl),
            new FrameworkPropertyMetadata(0.0, OnPercentageChanged));

    private static readonly DependencyProperty DisplayedPercentageProperty =
        DependencyProperty.Register(nameof(DisplayedPercentage), typeof(double), typeof(RingProgressControl),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StrokeThicknessProperty =
        DependencyProperty.Register(nameof(StrokeThickness), typeof(double), typeof(RingProgressControl),
            new FrameworkPropertyMetadata(5.5, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty AccentBrushProperty =
        DependencyProperty.Register(nameof(AccentBrush), typeof(Brush), typeof(RingProgressControl),
            new FrameworkPropertyMetadata(CreateDefaultAccentBrush(), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TrackBrushProperty =
        DependencyProperty.Register(nameof(TrackBrush), typeof(Brush), typeof(RingProgressControl),
            new FrameworkPropertyMetadata(CreateDefaultTrackBrush(), FrameworkPropertyMetadataOptions.AffectsRender));

    private int _animToken;

    private static double NormalizePercentage(double value) =>
        double.IsFinite(value) ? Math.Clamp(value, 0.0, 100.0) : 0.0;

    public RingProgressControl()
    {
        Unloaded += (_, _) =>
        {
            _animToken++;
            BeginAnimation(DisplayedPercentageProperty, null);
            DisplayedPercentage = NormalizePercentage(Percentage);
        };
    }

    public double Percentage
    {
        get => (double)GetValue(PercentageProperty);
        set => SetValue(PercentageProperty, value);
    }

    private double DisplayedPercentage
    {
        get => (double)GetValue(DisplayedPercentageProperty);
        set => SetValue(DisplayedPercentageProperty, value);
    }

    private static void OnPercentageChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not RingProgressControl ring) return;
        double target = e.NewValue is double v ? NormalizePercentage(v) : 0.0;
        double current = ring.DisplayedPercentage;

        if (!ring.IsLoaded || !ring.IsVisible || !TaoMotion.IsMotionEnabled || Math.Abs(target - current) < 1.5)
        {
            ring._animToken++;
            ring.BeginAnimation(DisplayedPercentageProperty, null);
            ring.DisplayedPercentage = target;
            return;
        }

        int token = ++ring._animToken;
        var anim = new DoubleAnimation(target, TaoMotion.Duration(TaoDuration.Fluid))
        {
            EasingFunction = TaoMotion.EaseOut
        };
        anim.Completed += (_, _) =>
        {
            if (ring._animToken != token) return;
            ring.BeginAnimation(DisplayedPercentageProperty, null);
            ring.DisplayedPercentage = target;
        };
        ring.BeginAnimation(DisplayedPercentageProperty, anim, HandoffBehavior.SnapshotAndReplace);
    }

    public double StrokeThickness
    {
        get => (double)GetValue(StrokeThicknessProperty);
        set => SetValue(StrokeThicknessProperty, value);
    }

    public Brush AccentBrush
    {
        get => (Brush)GetValue(AccentBrushProperty);
        set => SetValue(AccentBrushProperty, value);
    }

    public Brush TrackBrush
    {
        get => (Brush)GetValue(TrackBrushProperty);
        set => SetValue(TrackBrushProperty, value);
    }

    private static Brush CreateDefaultAccentBrush()
    {
        var b = new SolidColorBrush(Color.FromRgb(0x3D, 0x7F, 0xFF));
        b.Freeze();
        return b;
    }

    private static Brush CreateDefaultTrackBrush()
    {
        var b = new SolidColorBrush(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF));
        b.Freeze();
        return b;
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        double w = ActualWidth;
        double h = ActualHeight;
        double size = Math.Min(w, h);
        if (size <= StrokeThickness + 2) return;

        double radius = (size - StrokeThickness) * 0.5;
        var center = new Point(w * 0.5, h * 0.5);

        // Background track ring
        var trackPen = new Pen(TrackBrush, StrokeThickness);
        trackPen.Freeze();
        dc.DrawEllipse(null, trackPen, center, radius, radius);

        double pct = NormalizePercentage(DisplayedPercentage);
        if (pct <= 0.1) return;

        var accentPen = new Pen(AccentBrush, StrokeThickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        accentPen.Freeze();

        if (pct >= 99.9)
        {
            dc.DrawEllipse(null, accentPen, center, radius, radius);
            return;
        }

        double sweepRad = pct / 100.0 * Math.PI * 2.0;
        double startAngle = -Math.PI * 0.5;
        double endAngle = startAngle + sweepRad;

        var startPt = new Point(
            center.X + radius * Math.Cos(startAngle),
            center.Y + radius * Math.Sin(startAngle));
        var endPt = new Point(
            center.X + radius * Math.Cos(endAngle),
            center.Y + radius * Math.Sin(endAngle));

        bool isLargeArc = pct > 50.0;
        var geom = new StreamGeometry();
        using (var ctx = geom.Open())
        {
            ctx.BeginFigure(startPt, isFilled: false, isClosed: false);
            ctx.ArcTo(endPt, new Size(radius, radius), 0, isLargeArc, SweepDirection.Clockwise, isStroked: true, isSmoothJoin: true);
        }
        geom.Freeze();
        dc.DrawGeometry(null, accentPen, geom);
    }
}
