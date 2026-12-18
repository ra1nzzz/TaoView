using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using TaoView.Controls.Motion;

namespace TaoView.Controls;

/// <summary>
/// Gooey two-capsule pill. <see cref="MoveTo"/> retargets a fast leading capsule and a
/// slower trailing capsule through <see cref="TaoMotion.SpringTo"/>, so the smooth-min
/// shader visibly stretches a liquid neck mid-flight and heals it on settle.
/// </summary>
public sealed class LiquidPillSminLayer : FrameworkElement
{
    public static readonly DependencyProperty PillColorProperty =
        DependencyProperty.Register(nameof(PillColor), typeof(Color), typeof(LiquidPillSminLayer),
            new FrameworkPropertyMetadata(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF), OnVisualChanged));

    public static readonly DependencyProperty BlendKProperty =
        DependencyProperty.Register(nameof(BlendK), typeof(double), typeof(LiquidPillSminLayer),
            new FrameworkPropertyMetadata(9.0, OnVisualChanged));

    public static readonly DependencyProperty RimStrengthProperty =
        DependencyProperty.Register(nameof(RimStrength), typeof(double), typeof(LiquidPillSminLayer),
            new FrameworkPropertyMetadata(0.28, OnVisualChanged));

    private readonly LiquidPillSminEffect _effect = new();
    private double _centerX = 12.0;
    private double _trailX = 12.0;
    private bool _hasPosition;

    public Color PillColor
    {
        get => (Color)GetValue(PillColorProperty);
        set => SetValue(PillColorProperty, value);
    }

    public double BlendK
    {
        get => (double)GetValue(BlendKProperty);
        set => SetValue(BlendKProperty, value);
    }

    public double RimStrength
    {
        get => (double)GetValue(RimStrengthProperty);
        set => SetValue(RimStrengthProperty, value);
    }

    public LiquidPillSminLayer()
    {
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;
        Effect = _effect;
        SizeChanged += (_, _) => UpdateVisual();
        Loaded += (_, _) => UpdateVisual();
    }

    private static void OnVisualChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((LiquidPillSminLayer)d).UpdateVisual();

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        // The smooth-min shader ignores this input; it only needs a rendered surface to run on.
        drawingContext.DrawRectangle(Brushes.White, null, new Rect(0, 0, ActualWidth, ActualHeight));
    }

    /// <summary>Moves the pill so its centre is at <paramref name="centerX"/> in parent DIPs.</summary>
    public void MoveTo(double centerX, bool instant = false)
    {
        if (!_hasPosition || instant || !TaoMotion.IsMotionEnabled)
        {
            _hasPosition = true;
            _centerX = centerX;
            _trailX = centerX;
            Snap("liquid-pill-a", centerX);
            Snap("liquid-pill-b", centerX);
            UpdateVisual();
            return;
        }

        TaoMotion.SpringTo(this, "liquid-pill-a", new SpringSpec(0.18, 0.04),
            _centerX, centerX, value => { _centerX = value; UpdateVisual(); });
        TaoMotion.SpringTo(this, "liquid-pill-b", new SpringSpec(0.30, 0.12),
            _trailX, centerX, value => { _trailX = value; UpdateVisual(); });
    }

    private void Snap(string channel, double value)
    {
        TaoMotion.SpringTo(this, channel, new SpringSpec(0, 0), value, value, _ => { });
    }

    private void UpdateVisual()
    {
        if (_effect is null) return;
        double w = Math.Max(1, ActualWidth);
        double h = Math.Max(1, ActualHeight);
        double radius = Math.Clamp(h * 0.5, 1, 12);
        double halfWidth = radius + 5.0; // 18 DIP total width for the 6 DIP Page pill
        _effect.ElementSize = new Size(w, h);
        _effect.CapsuleA = new Point4D(_centerX, h * 0.5, halfWidth, radius);
        _effect.CapsuleB = new Point4D(_trailX, h * 0.5, halfWidth, radius);
        _effect.BlendParams = new Point(BlendK, RimStrength);
        _effect.FillColor = PillColor;
    }
}
