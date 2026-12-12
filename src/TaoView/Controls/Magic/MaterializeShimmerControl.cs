using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using TaoView.Controls.Motion;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;

namespace TaoView.Controls.Magic;

/// <summary>
/// Gemini/ChatGPT-style AI materialization shimmer: iridescent diagonal sheen bands sweeping
/// across frosted noise, a breathing accent rim, and sparse rising stardust sparks.
/// Explicitly Start()/Stop()-ed by the host so idle CPU stays at zero when hidden.
/// </summary>
public sealed class MaterializeShimmerControl : Grid
{
    public static readonly DependencyProperty AccentColorProperty =
        DependencyProperty.Register(nameof(AccentColor), typeof(Color), typeof(MaterializeShimmerControl),
            new FrameworkPropertyMetadata(Color.FromRgb(0x59, 0xA4, 0xFF), FrameworkPropertyMetadataOptions.AffectsRender, (d, _) => ((MaterializeShimmerControl)d).RebuildAccents()));

    public Color AccentColor
    {
        get => (Color)GetValue(AccentColorProperty);
        set => SetValue(AccentColorProperty, value);
    }

    private readonly Border _auroraWash;
    private readonly Border _sheenBandA;
    private readonly Border _sheenBandB;
    private readonly TranslateTransform _sheenTxA = new();
    private readonly TranslateTransform _sheenTxB = new();
    private readonly RotateTransform _auroraRot = new();
    private readonly Border _rimGlow;
    private readonly Canvas _sparkCanvas;
    private readonly List<Shape> _sparks = new();
    private bool _running;

    public MaterializeShimmerControl()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;

        var noiseBed = new Border
        {
            Background = FrostedNoiseHelper.NoiseBrush,
            Opacity = 0.9
        };

        _auroraWash = new Border { Opacity = 0.5, RenderTransformOrigin = new Point(0.5, 0.5) };
        _auroraWash.RenderTransform = _auroraRot;

        _sheenBandA = new Border
        {
            RenderTransform = _sheenTxA,
            LayoutTransform = new RotateTransform(16.0),
            VerticalAlignment = VerticalAlignment.Stretch
        };
        _sheenBandB = new Border
        {
            RenderTransform = _sheenTxB,
            LayoutTransform = new RotateTransform(-12.0),
            VerticalAlignment = VerticalAlignment.Stretch,
            Opacity = 0.65
        };

        _rimGlow = new Border { BorderThickness = new Thickness(1.5), Opacity = 0.4 };
        _sparkCanvas = new Canvas { IsHitTestVisible = false, ClipToBounds = true };

        Children.Add(noiseBed);
        Children.Add(_auroraWash);
        Children.Add(_sheenBandA);
        Children.Add(_sheenBandB);
        Children.Add(_sparkCanvas);
        Children.Add(_rimGlow);

        RebuildAccents();

        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && _running) StartAnimations();
            else PauseAnimations();
        };
    }

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        var size = base.ArrangeOverride(arrangeSize);
        // Sheen bands: extra-wide strips so the rotated sweep edges never peek inside the frame.
        double bandW = Math.Max(90.0, size.Width * 0.5);
        foreach (var band in new[] { _sheenBandA, _sheenBandB })
        {
            band.Width = bandW;
            band.HorizontalAlignment = HorizontalAlignment.Left;
            band.Margin = new Thickness(0, -size.Height * 0.8, 0, -size.Height * 0.8);
        }
        _auroraWash.Margin = new Thickness(-size.Width * 0.3, -size.Height * 0.3, -size.Width * 0.3, -size.Height * 0.3);
        _rimGlow.CornerRadius = new CornerRadius(Math.Min(16, Math.Min(size.Width, size.Height) / 6));
        return size;
    }

    private void RebuildAccents()
    {
        Color accent = AccentColor;

        var aurora = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 1),
            Opacity = 0.55
        };
        aurora.GradientStops.Add(new GradientStop(Color.FromArgb(0x2E, accent.R, accent.G, accent.B), 0.0));
        aurora.GradientStops.Add(new GradientStop(Color.FromArgb(0x24, 0xBB, 0x9A, 0xF7), 0.42));
        aurora.GradientStops.Add(new GradientStop(Color.FromArgb(0x20, 0x7D, 0xCF, 0xFF), 0.72));
        aurora.GradientStops.Add(new GradientStop(Color.FromArgb(0x2A, accent.R, accent.G, accent.B), 1.0));
        _auroraWash.Background = aurora;

        foreach (var (band, alpha) in new[] { (_sheenBandA, (byte)0x38), (_sheenBandB, (byte)0x22) })
        {
            var sheen = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0.5),
                EndPoint = new Point(1, 0.5)
            };
            sheen.GradientStops.Add(new GradientStop(Color.FromArgb(0, 0xFF, 0xFF, 0xFF), 0.0));
            sheen.GradientStops.Add(new GradientStop(Color.FromArgb((byte)(alpha * 0.45), accent.R, accent.G, accent.B), 0.30));
            sheen.GradientStops.Add(new GradientStop(Color.FromArgb(alpha, 0xFF, 0xFF, 0xFF), 0.5));
            sheen.GradientStops.Add(new GradientStop(Color.FromArgb((byte)(alpha * 0.45), 0xBB, 0x9A, 0xF7), 0.70));
            sheen.GradientStops.Add(new GradientStop(Color.FromArgb(0, 0xFF, 0xFF, 0xFF), 1.0));
            band.Background = sheen;
        }

        _rimGlow.BorderBrush = new SolidColorBrush(Color.FromArgb(0xB0, accent.R, accent.G, accent.B));
    }

    public void Start()
    {
        if (_running) return;
        _running = true;
        if (IsVisible) StartAnimations();
    }

    public void Stop()
    {
        _running = false;
        PauseAnimations();
    }

    private void StartAnimations()
    {
        PauseAnimations();
        if (!TaoMotion.IsMotionEnabled)
        {
            _rimGlow.Opacity = 0.55;
            return;
        }

        double w = Math.Max(120.0, ActualWidth);
        double travel = w + 200.0;

        var sweepA = new DoubleAnimation(-180.0, travel, TimeSpan.FromMilliseconds(2600))
        {
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        _sheenTxA.BeginAnimation(TranslateTransform.XProperty, sweepA);

        var sweepB = new DoubleAnimation(-240.0, travel, TimeSpan.FromMilliseconds(3900))
        {
            RepeatBehavior = RepeatBehavior.Forever,
            BeginTime = TimeSpan.FromMilliseconds(950),
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        _sheenTxB.BeginAnimation(TranslateTransform.XProperty, sweepB);

        var rotAnim = new DoubleAnimation(0.0, 360.0, TimeSpan.FromMilliseconds(16000))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        _auroraRot.BeginAnimation(RotateTransform.AngleProperty, rotAnim);

        var rimPulse = new DoubleAnimation(0.25, 0.75, TimeSpan.FromMilliseconds(1350))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        _rimGlow.BeginAnimation(OpacityProperty, rimPulse);

        EnsureSparks();
    }

    private void EnsureSparks()
    {
        if (_sparks.Count > 0 || ActualWidth < 40 || ActualHeight < 30) return;
        var rnd = new Random(Environment.TickCount);
        int count = (int)Math.Clamp(ActualWidth / 46.0, 3, 9);
        for (int i = 0; i < count; i++)
        {
            double size = 2.0 + rnd.NextDouble() * 2.4;
            bool accentColored = i % 2 == 0;
            var spark = new Ellipse
            {
                Width = size,
                Height = size,
                Fill = new SolidColorBrush(accentColored
                    ? Color.FromArgb(0xD0, AccentColor.R, AccentColor.G, AccentColor.B)
                    : Color.FromArgb(0xC0, 0xFF, 0xFF, 0xFF)),
                Opacity = 0
            };
            double x = rnd.NextDouble() * Math.Max(20, ActualWidth - 10) + 5;
            Canvas.SetLeft(spark, x);
            Canvas.SetTop(spark, ActualHeight + 6);
            _sparkCanvas.Children.Add(spark);
            _sparks.Add(spark);

            double riseDur = 2100 + rnd.NextDouble() * 1900;
            var tt = new TranslateTransform();
            spark.RenderTransform = tt;
            double delay = rnd.NextDouble() * 2400;
            double riseRange = -(ActualHeight + 18);

            var rise = new DoubleAnimation(0, riseRange, TimeSpan.FromMilliseconds(riseDur))
            {
                RepeatBehavior = RepeatBehavior.Forever,
                BeginTime = TimeSpan.FromMilliseconds(delay)
            };
            tt.BeginAnimation(TranslateTransform.YProperty, rise);

            var twinkle = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever, BeginTime = TimeSpan.FromMilliseconds(delay) };
            twinkle.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            twinkle.KeyFrames.Add(new EasingDoubleKeyFrame(0.95, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(riseDur * 0.28))));
            twinkle.KeyFrames.Add(new EasingDoubleKeyFrame(0.85, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(riseDur * 0.62))));
            twinkle.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(riseDur * 0.97))));
            spark.BeginAnimation(OpacityProperty, twinkle);
        }
    }

    private void PauseAnimations()
    {
        _sheenTxA.BeginAnimation(TranslateTransform.XProperty, null);
        _sheenTxB.BeginAnimation(TranslateTransform.XProperty, null);
        _auroraRot.BeginAnimation(RotateTransform.AngleProperty, null);
        _rimGlow.BeginAnimation(OpacityProperty, null);
        foreach (var spark in _sparks)
        {
            spark.BeginAnimation(OpacityProperty, null);
            if (spark.RenderTransform is TranslateTransform tt)
            {
                tt.BeginAnimation(TranslateTransform.YProperty, null);
            }
        }
    }
}
