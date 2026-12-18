using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using TaoView.Controls.Motion;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;

namespace TaoView.Controls.Magic;

/// <summary>
/// Single-sweep AI materialization shimmer with a static accent rim.
/// Explicitly Start()/Stop()-ed by the host so idle CPU stays at zero when hidden.
/// </summary>
public sealed class MaterializeShimmerControl : Grid
{
    private static readonly SineEase FrozenSweepEase = CreateFrozenEase();

    public static readonly DependencyProperty AccentColorProperty =
        DependencyProperty.Register(
            nameof(AccentColor),
            typeof(Color),
            typeof(MaterializeShimmerControl),
            new FrameworkPropertyMetadata(
                Color.FromRgb(0x59, 0xA4, 0xFF),
                FrameworkPropertyMetadataOptions.AffectsRender,
                (d, _) => ((MaterializeShimmerControl)d).RebuildAccents()));

    public Color AccentColor
    {
        get => (Color)GetValue(AccentColorProperty);
        set => SetValue(AccentColorProperty, value);
    }

    private readonly Border _auroraWash;
    private readonly Border _sheenBand;
    private readonly TranslateTransform _sheenTx = new();
    private readonly Border _rimGlow;
    private bool _running;
    private bool _motionHooked;
    private double _lastSweepWidth;

    public MaterializeShimmerControl()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;

        var noiseBed = new Border
        {
            Background = FrostedNoiseHelper.NoiseBrush,
            Opacity = 0.9
        };

        _auroraWash = new Border { Opacity = 0.5 };

        var bandTransform = new TransformGroup();
        bandTransform.Children.Add(new RotateTransform(16.0));
        bandTransform.Children.Add(_sheenTx);

        _sheenBand = new Border
        {
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = bandTransform,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Stretch,
            Visibility = Visibility.Collapsed
        };

        _rimGlow = new Border
        {
            BorderThickness = new Thickness(1.5),
            Opacity = 0.55
        };

        Children.Add(noiseBed);
        Children.Add(_auroraWash);
        Children.Add(_sheenBand);
        Children.Add(_rimGlow);

        RebuildAccents();

        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && _running) StartAnimations();
            else PauseAnimations();
        };
        Loaded += (_, _) =>
        {
            if (!_running) return;
            HookMotionChanged();
            if (IsVisible) StartAnimations();
        };
        Unloaded += (_, _) =>
        {
            UnhookMotionChanged();
            PauseAnimations();
        };
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        Size size = sizeInfo.NewSize;
        if (size.Width <= 0.0 || size.Height <= 0.0) return;

        double bandW = Math.Max(90.0, size.Width * 0.5);
        _sheenBand.Width = bandW;
        _sheenBand.Margin = new Thickness(0, -size.Height * 0.8, 0, -size.Height * 0.8);
        _auroraWash.Margin = new Thickness(-size.Width * 0.3, -size.Height * 0.3, -size.Width * 0.3, -size.Height * 0.3);
        _rimGlow.CornerRadius = new CornerRadius(Math.Min(16, Math.Min(size.Width, size.Height) / 6));

        if (_running && IsVisible && Math.Abs(size.Width - _lastSweepWidth) > 4.0)
            StartAnimations();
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
        aurora.Freeze();
        _auroraWash.Background = aurora;

        const byte alpha = 0x38;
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
        sheen.Freeze();
        _sheenBand.Background = sheen;

        var rimBrush = new SolidColorBrush(Color.FromArgb(0xB0, accent.R, accent.G, accent.B));
        rimBrush.Freeze();
        _rimGlow.BorderBrush = rimBrush;
    }

    public void Start()
    {
        if (_running) return;
        _running = true;
        HookMotionChanged();
        if (IsVisible) StartAnimations();
    }

    public void Stop()
    {
        _running = false;
        UnhookMotionChanged();
        PauseAnimations();
    }

    private void HookMotionChanged()
    {
        if (_motionHooked) return;
        _motionHooked = true;
        TaoMotion.StaticPropertyChanged += OnMotionPropertyChanged;
    }

    private void UnhookMotionChanged()
    {
        if (!_motionHooked) return;
        _motionHooked = false;
        TaoMotion.StaticPropertyChanged -= OnMotionPropertyChanged;
    }

    private void OnMotionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(TaoMotion.IsAmbientMotionEnabled) or nameof(TaoMotion.IsMotionEnabled)))
            return;

        void Sync()
        {
            if (!_running || !IsVisible || !TaoMotion.IsAmbientMotionEnabled)
                PauseAnimations();
            else
                StartAnimations();
        }

        if (Dispatcher.CheckAccess()) Sync();
        else Dispatcher.BeginInvoke(Sync);
    }

    private void StartAnimations()
    {
        PauseAnimations();
        _rimGlow.Opacity = 0.55;
        if (!TaoMotion.IsAmbientMotionEnabled)
        {
            _sheenBand.Visibility = Visibility.Collapsed;
            return;
        }

        double w = Math.Max(120.0, ActualWidth);
        _lastSweepWidth = w;
        double travel = w + 200.0;

        _sheenBand.Visibility = Visibility.Visible;
        var sweep = new DoubleAnimation(-180.0, travel, TimeSpan.FromMilliseconds(2600))
        {
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = FrozenSweepEase
        };
        _sheenTx.BeginAnimation(TranslateTransform.XProperty, sweep);
    }

    private void PauseAnimations()
    {
        _sheenTx.BeginAnimation(TranslateTransform.XProperty, null);
        _sheenTx.X = -180.0;
        _sheenBand.Visibility = Visibility.Collapsed;
    }

    private static SineEase CreateFrozenEase()
    {
        var ease = new SineEase { EasingMode = EasingMode.EaseInOut };
        ease.Freeze();
        return ease;
    }
}
