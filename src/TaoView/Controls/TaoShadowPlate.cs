using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TaoView.Controls;

public enum TaoShadowElevation { Float, Popup, Card, Dock }

/// <summary>
/// Pre-blurred, frozen nine-slice shadow plate baking tight key + wide ambient shadow
/// layers with an excluded interior so it sits safely inside a Border without per-frame blurs.
/// </summary>
public sealed class TaoShadowPlate : FrameworkElement
{
    public static readonly DependencyProperty ElevationProperty =
        DependencyProperty.Register(nameof(Elevation), typeof(TaoShadowElevation), typeof(TaoShadowPlate),
            new FrameworkPropertyMetadata(TaoShadowElevation.Popup, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CornerRadiusProperty =
        DependencyProperty.Register(nameof(CornerRadius), typeof(double), typeof(TaoShadowPlate),
            new FrameworkPropertyMetadata(16.0, FrameworkPropertyMetadataOptions.AffectsRender));

    private const int MaxCacheEntries = 48;
    private const int CenterStripPx = 4;

    private readonly record struct ShadowSpec(
        double OutsetX, double OutsetTop, double OutsetBottom,
        double KeySigma, double KeyOffsetY, double KeyOpacity,
        double AmbSigma, double AmbOffsetY, double AmbOpacity);

    private readonly record struct ShadowCacheKey(
        TaoShadowElevation Elevation, int RadiusHalfDip, int DpiHundredth, bool IsLiquidGlass);

    private sealed record ShadowAtlas(
        ShadowSpec Spec, double CornerRadiusDip,
        BitmapSource TopLeft, BitmapSource Top, BitmapSource TopRight,
        BitmapSource Left, BitmapSource Right,
        BitmapSource BottomLeft, BitmapSource Bottom, BitmapSource BottomRight);

    private static readonly object CacheLock = new();
    private static readonly Dictionary<ShadowCacheKey, (ShadowAtlas Atlas, LinkedListNode<ShadowCacheKey> Node)> Cache = new();
    private static readonly LinkedList<ShadowCacheKey> CacheLru = new();

    private bool _isSubscribed;

    public TaoShadowElevation Elevation
    {
        get => (TaoShadowElevation)GetValue(ElevationProperty);
        set => SetValue(ElevationProperty, value);
    }

    public double CornerRadius
    {
        get => (double)GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    public TaoShadowPlate()
    {
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.Linear);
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
        if (Dispatcher.CheckAccess()) InvalidateVisual();
        else Dispatcher.BeginInvoke(InvalidateVisual);
    }

    private void OnSystemParametersChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.Equals(e.PropertyName, nameof(SystemParameters.HighContrast), StringComparison.Ordinal))
            OnThemeChanged(sender, EventArgs.Empty);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        if (SystemParameters.HighContrast) return;

        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 4.0 || h < 4.0) return;

        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        double dpiScale = dpi.DpiScaleX > 0.5 ? dpi.DpiScaleX : 1.0;
        double effR = Math.Clamp(CornerRadius, 0.0, Math.Min(w, h) * 0.5);

        ShadowAtlas atlas = GetOrCreateAtlas(Elevation, effR, dpiScale, FrostedNoiseHelper.IsLiquidGlassActive);
        ShadowSpec spec = atlas.Spec;

        double corner = Math.Min(atlas.CornerRadiusDip, Math.Min(w, h) * 0.5);
        double leftW = spec.OutsetX + corner;
        double rightW = spec.OutsetX + corner;
        double topH = spec.OutsetTop + corner;
        double botH = spec.OutsetBottom + corner;
        double midW = Math.Max(0.0, w - corner * 2.0);
        double midH = Math.Max(0.0, h - corner * 2.0);
        double x0 = -spec.OutsetX;
        double x2 = w - corner;
        double y0 = -spec.OutsetTop;
        double y2 = h - corner;

        drawingContext.DrawImage(atlas.TopLeft, new Rect(x0, y0, leftW, topH));
        if (midW > 0.0) drawingContext.DrawImage(atlas.Top, new Rect(corner, y0, midW, topH));
        drawingContext.DrawImage(atlas.TopRight, new Rect(x2, y0, rightW, topH));

        if (midH > 0.0)
        {
            drawingContext.DrawImage(atlas.Left, new Rect(x0, corner, leftW, midH));
            drawingContext.DrawImage(atlas.Right, new Rect(x2, corner, rightW, midH));
        }

        drawingContext.DrawImage(atlas.BottomLeft, new Rect(x0, y2, leftW, botH));
        if (midW > 0.0) drawingContext.DrawImage(atlas.Bottom, new Rect(corner, y2, midW, botH));
        drawingContext.DrawImage(atlas.BottomRight, new Rect(x2, y2, rightW, botH));
    }

    private static ShadowSpec ResolveSpec(TaoShadowElevation elevation) => elevation switch
    {
        TaoShadowElevation.Card => new ShadowSpec(24.0, 18.0, 32.0, 3.2, 3.0, 0.34, 9.5, 7.0, 0.26),
        TaoShadowElevation.Dock => new ShadowSpec(20.0, 14.0, 22.0, 3.0, 2.5, 0.34, 8.0, 5.5, 0.24),
        TaoShadowElevation.Float => new ShadowSpec(18.0, 14.0, 22.0, 2.8, 2.0, 0.34, 7.2, 4.5, 0.24),
        _ => new ShadowSpec(15.0, 6.0, 20.0, 2.5, 2.0, 0.32, 6.4, 4.0, 0.22)
    };

    private static ShadowAtlas GetOrCreateAtlas(TaoShadowElevation elevation, double cornerRadiusDip, double dpiScale, bool isLiquid)
    {
        double safeDpi = double.IsFinite(dpiScale) ? Math.Clamp(dpiScale, 0.75, 4.0) : 1.0;
        double roundedRadius = Math.Round(Math.Clamp(cornerRadiusDip, 0.0, 32.0) * 2.0) * 0.5;
        var key = new ShadowCacheKey(elevation, (int)Math.Round(roundedRadius * 2.0), (int)Math.Round(safeDpi * 100.0), isLiquid);

        lock (CacheLock)
        {
            if (Cache.TryGetValue(key, out var existing))
            {
                CacheLru.Remove(existing.Node);
                CacheLru.AddFirst(existing.Node);
                return existing.Atlas;
            }
        }

        ShadowAtlas created = BuildAtlas(ResolveSpec(elevation), roundedRadius, safeDpi, isLiquid);

        lock (CacheLock)
        {
            if (Cache.TryGetValue(key, out var winner))
            {
                CacheLru.Remove(winner.Node);
                CacheLru.AddFirst(winner.Node);
                return winner.Atlas;
            }
            while (Cache.Count >= MaxCacheEntries && CacheLru.Last is not null)
            {
                Cache.Remove(CacheLru.Last.Value);
                CacheLru.RemoveLast();
            }
            Cache[key] = (created, CacheLru.AddFirst(key));
            return created;
        }
    }

    private static ShadowAtlas BuildAtlas(ShadowSpec spec, double cornerDip, double dpiScale, bool isLiquid)
    {
        int outX = Math.Max(2, (int)Math.Round(spec.OutsetX * dpiScale));
        int outT = Math.Max(2, (int)Math.Round(spec.OutsetTop * dpiScale));
        int outB = Math.Max(2, (int)Math.Round(spec.OutsetBottom * dpiScale));
        int radPx = Math.Max(0, (int)Math.Round(cornerDip * dpiScale));

        int sliceX = outX + radPx;
        int sliceT = outT + radPx;
        int sliceB = outB + radPx;
        int totalW = sliceX * 2 + CenterStripPx;
        int totalH = sliceT + CenterStripPx + sliceB;

        double halfW = radPx + CenterStripPx * 0.5;
        double halfH = radPx + CenterStripPx * 0.5;
        double boxCx = outX + halfW;
        double boxCy = outT + halfH;
        double keySigma = Math.Max(0.75, spec.KeySigma * dpiScale);
        double keyDy = spec.KeyOffsetY * dpiScale;
        double ambSigma = Math.Max(1.0, spec.AmbSigma * dpiScale);
        double ambDy = spec.AmbOffsetY * dpiScale;
        double themeGain = isLiquid ? 0.88 : 1.0;

        byte[] pixels = new byte[totalW * totalH * 4];
        int stride = totalW * 4;

        for (int py = 0; py < totalH; py++)
        {
            double dySurf = (py + 0.5) - boxCy;
            double fadeY = EdgeFadeStart(py + 0.5, outT) * EdgeFadeStart(totalH - (py + 0.5), outB);
            int rowOff = py * stride;
            for (int px = 0; px < totalW; px++)
            {
                double dxSurf = (px + 0.5) - boxCx;
                double outsideMask = Math.Clamp(SdRoundedBox(dxSurf, dySurf, halfW, halfH, radPx) + 0.5, 0.0, 1.0);
                if (outsideMask <= 0.001) continue;

                double kA = spec.KeyOpacity * themeGain * GaussianFalloff(SdRoundedBox(dxSurf, dySurf - keyDy, halfW, halfH, radPx), keySigma);
                double aA = spec.AmbOpacity * themeGain * GaussianFalloff(SdRoundedBox(dxSurf, dySurf - ambDy, halfW, halfH, radPx), ambSigma);
                double fadeX = EdgeFadeStart(px + 0.5, outX) * EdgeFadeStart(totalW - (px + 0.5), outX);
                double alpha = Math.Clamp((1.0 - (1.0 - kA) * (1.0 - aA)) * outsideMask * fadeX * fadeY, 0.0, 1.0);
                if (alpha > 0.002)
                    pixels[rowOff + px * 4 + 3] = (byte)Math.Clamp((int)Math.Round(alpha * 255.0), 0, 255);
            }
        }

        double bmpDpi = 96.0 * dpiScale;
        var atlas = BitmapSource.Create(totalW, totalH, bmpDpi, bmpDpi, PixelFormats.Pbgra32, null, pixels, stride);
        atlas.Freeze();

        int rx = sliceX + CenterStripPx;
        int by = sliceT + CenterStripPx;
        return new ShadowAtlas(
            spec, cornerDip,
            CropFrozen(atlas, 0, 0, sliceX, sliceT),
            CropFrozen(atlas, sliceX, 0, CenterStripPx, sliceT),
            CropFrozen(atlas, rx, 0, sliceX, sliceT),
            CropFrozen(atlas, 0, sliceT, sliceX, CenterStripPx),
            CropFrozen(atlas, rx, sliceT, sliceX, CenterStripPx),
            CropFrozen(atlas, 0, by, sliceX, sliceB),
            CropFrozen(atlas, sliceX, by, CenterStripPx, sliceB),
            CropFrozen(atlas, rx, by, sliceX, sliceB));
    }

    private static double SdRoundedBox(double x, double y, double halfW, double halfH, double r)
    {
        double qx = Math.Abs(x) - halfW + r;
        double qy = Math.Abs(y) - halfH + r;
        return Math.Sqrt(Math.Max(qx, 0.0) * Math.Max(qx, 0.0) + Math.Max(qy, 0.0) * Math.Max(qy, 0.0)) + Math.Min(Math.Max(qx, qy), 0.0) - r;
    }

    private static double GaussianFalloff(double dist, double sigma)
    {
        double z = dist / (sigma * 1.4142135623730951);
        if (z <= -3.0) return 1.0;
        if (z >= 3.5) return 0.0;
        double ax = Math.Abs(z);
        double t = 1.0 / (1.0 + 0.5 * ax);
        double poly = -ax * ax - 1.26551223 + t * (1.00002368 + t * (0.37409196 + t * (0.09678418
            + t * (-0.18628806 + t * (0.27886807 + t * (-1.13520398 + t * (1.48851587
            + t * (-0.82215223 + t * 0.17087277))))))));
        double erfc = z >= 0.0 ? t * Math.Exp(poly) : 2.0 - t * Math.Exp(poly);
        return 0.5 * erfc;
    }

    private static double EdgeFadeStart(double distFromEdge, int outset)
    {
        double ramp = Math.Min(3.0, outset * 0.35);
        return ramp > 0.0 ? Math.Clamp(distFromEdge / ramp, 0.0, 1.0) : 1.0;
    }

    private static BitmapSource CropFrozen(BitmapSource src, int x, int y, int w, int h)
    {
        var bmp = new CroppedBitmap(src, new Int32Rect(x, y, w, h));
        bmp.Freeze();
        return bmp;
    }
}
