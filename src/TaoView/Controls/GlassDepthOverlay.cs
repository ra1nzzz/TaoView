using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using Color = System.Windows.Media.Color;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;

namespace TaoView.Controls;

public enum GlassDepthLayer
{
    L1,
    L2,
    L3
}

/// <summary>
/// Click-through self-theming optical depth overlay that paints the unified light-model
/// top inner highlight (left-biased peak at 0.38), inner bottom shade, and outer hairline
/// per L1/L2/L3 material tier. Automatically hides under High Contrast.
/// </summary>
public sealed class GlassDepthOverlay : FrameworkElement
{
    public static readonly DependencyProperty LayerProperty =
        DependencyProperty.Register(nameof(Layer), typeof(GlassDepthLayer), typeof(GlassDepthOverlay),
            new FrameworkPropertyMetadata(GlassDepthLayer.L3, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CornerRadiusProperty =
        DependencyProperty.Register(nameof(CornerRadius), typeof(double), typeof(GlassDepthOverlay),
            new FrameworkPropertyMetadata(16.0, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly LinearGradientBrush L1TopHighlightMagic = BuildTopHighlight(0x33);
    private static readonly LinearGradientBrush L2TopHighlightMagic = BuildTopHighlight(0x47);
    private static readonly LinearGradientBrush L3TopHighlightMagic = BuildTopHighlight(0x52);

    private static readonly LinearGradientBrush L1TopHighlightLiquid = BuildTopHighlight(0x1E);
    private static readonly LinearGradientBrush L2TopHighlightLiquid = BuildTopHighlight(0x2A);
    private static readonly LinearGradientBrush L3TopHighlightLiquid = BuildTopHighlight(0x32);

    private static readonly LinearGradientBrush L1BottomShade = BuildBottomShade(0x1F);
    private static readonly LinearGradientBrush L2BottomShade = BuildBottomShade(0x26);
    private static readonly LinearGradientBrush L3BottomShade = BuildBottomShade(0x33);

    private static readonly SolidColorBrush L2OuterHairlineBrush = FreezeSolid(Color.FromArgb(0x40, 0x00, 0x00, 0x00));
    private static readonly SolidColorBrush L3OuterHairlineBrush = FreezeSolid(Color.FromArgb(0x59, 0x00, 0x00, 0x00));

    private bool _isSubscribed;

    public GlassDepthLayer Layer
    {
        get => (GlassDepthLayer)GetValue(LayerProperty);
        set => SetValue(LayerProperty, value);
    }

    public double CornerRadius
    {
        get => (double)GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    public GlassDepthOverlay()
    {
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_isSubscribed) return;
        _isSubscribed = true;
        FrostedNoiseHelper.ThemeChanged += OnThemeChanged;
        SystemParameters.StaticPropertyChanged += OnSystemParametersChanged;
        InvalidateVisual();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (!_isSubscribed) return;
        _isSubscribed = false;
        FrostedNoiseHelper.ThemeChanged -= OnThemeChanged;
        SystemParameters.StaticPropertyChanged -= OnSystemParametersChanged;
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        if (Dispatcher.CheckAccess())
        {
            InvalidateVisual();
        }
        else
        {
            Dispatcher.BeginInvoke(InvalidateVisual);
        }
    }

    private void OnSystemParametersChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.Equals(e.PropertyName, nameof(SystemParameters.HighContrast), StringComparison.Ordinal))
        {
            OnThemeChanged(sender, EventArgs.Empty);
        }
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        if (SystemParameters.HighContrast) return;

        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 6.0 || h < 6.0) return;

        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        double dpiScale = dpi.DpiScaleX > 0.5 ? dpi.DpiScaleX : 1.0;
        double px = 1.0 / dpiScale;
        double halfPx = 0.5 * px;

        double radius = Math.Clamp(CornerRadius, 0.0, Math.Min(w, h) * 0.5);
        bool isLiquid = FrostedNoiseHelper.IsLiquidGlassActive;
        GlassDepthLayer layer = Layer;

        var innerClip = new RectangleGeometry(new Rect(px, px, Math.Max(1.0, w - 2.0 * px), Math.Max(1.0, h - 2.0 * px)),
            Math.Max(0.0, radius - px), Math.Max(0.0, radius - px));
        innerClip.Freeze();

        drawingContext.PushClip(innerClip);

        LinearGradientBrush topHighlight = layer switch
        {
            GlassDepthLayer.L1 => isLiquid ? L1TopHighlightLiquid : L1TopHighlightMagic,
            GlassDepthLayer.L2 => isLiquid ? L2TopHighlightLiquid : L2TopHighlightMagic,
            _ => isLiquid ? L3TopHighlightLiquid : L3TopHighlightMagic
        };
        double insetX = Math.Min(w * 0.25, Math.Max(4.0, radius * 0.5));
        drawingContext.DrawRectangle(topHighlight, null, new Rect(insetX, px, Math.Max(0.0, w - insetX * 2.0), px));

        LinearGradientBrush bottomShade = layer switch
        {
            GlassDepthLayer.L1 => L1BottomShade,
            GlassDepthLayer.L2 => L2BottomShade,
            _ => L3BottomShade
        };
        double shadeHeight = Math.Min(6.0, Math.Max(2.0, h * 0.06));
        drawingContext.DrawRectangle(bottomShade, null, new Rect(0.0, h - px - shadeHeight, w, shadeHeight));

        drawingContext.Pop();

        if (layer is GlassDepthLayer.L2 or GlassDepthLayer.L3)
        {
            SolidColorBrush hairlineBrush = layer == GlassDepthLayer.L3 ? L3OuterHairlineBrush : L2OuterHairlineBrush;
            var hairlinePen = new Pen(hairlineBrush, px);
            hairlinePen.Freeze();
            var outerRect = new Rect(-halfPx, -halfPx, w + px, h + px);
            drawingContext.DrawRoundedRectangle(null, hairlinePen, outerRect, radius + halfPx, radius + halfPx);
        }
    }

    private static LinearGradientBrush BuildTopHighlight(byte peakAlpha)
    {
        var g = new LinearGradientBrush
        {
            StartPoint = new Point(0.0, 0.0),
            EndPoint = new Point(1.0, 0.0)
        };
        g.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0.0));
        g.GradientStops.Add(new GradientStop(Color.FromArgb(peakAlpha, 0xFF, 0xFF, 0xFF), 0.38));
        g.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 1.0));
        g.Freeze();
        return g;
    }

    private static LinearGradientBrush BuildBottomShade(byte bottomAlpha)
    {
        var g = new LinearGradientBrush
        {
            StartPoint = new Point(0.0, 0.0),
            EndPoint = new Point(0.0, 1.0)
        };
        g.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0x00, 0x00, 0x00), 0.0));
        g.GradientStops.Add(new GradientStop(Color.FromArgb(bottomAlpha, 0x00, 0x00, 0x00), 1.0));
        g.Freeze();
        return g;
    }

    private static SolidColorBrush FreezeSolid(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
