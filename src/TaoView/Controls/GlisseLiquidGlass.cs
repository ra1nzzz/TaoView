using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TaoView.Controls.Motion;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace TaoView.Controls;

/// <summary>
/// Signed edge sample from the Glissé optical superellipse SDF.
/// Distance &lt; 0 inside the shape, &gt; 0 outside; (Nx, Ny) is the outward unit normal.
/// </summary>
public readonly record struct GlisseEdge(double Distance, double Nx, double Ny);

/// <summary>
/// Native WPF optical Liquid Glass engine modeled on Glissé (https://glisse.kelvinzhang.com/).
/// Implements Glissé's superellipse corner SDF (edgeOf / squarer), directional diagonal
/// rim lighting (facing = |nx + ny|), hairline edge, optical bevel glow, and chromatic
/// dispersion fringe into frozen premultiplied BGRA32 bitmaps (0% idle CPU after creation).
/// </summary>
public static class GlisseLiquidGlass
{
    private const double RimWidthDip = 1.22;
    private const double EdgeWidthDip = 0.50;
    private const int MaxCacheEntries = 64;
    private const long MaxCacheBytes = 48L * 1024 * 1024;
    private const int MaxNineSliceEntries = 64;
    private const int MaxBitmapWidthPx = 2560;
    private const int MaxBitmapHeightPx = 1600;
    private const int NineSliceEdgeStripPx = 4;

    private readonly record struct RimCacheKey(
        int WidthPx,
        int HeightPx,
        int RadiusTenth,
        int ExponentTenth,
        int ShineHundredth,
        int DispersionHundredth,
        int EdgeHundredth,
        int DpiHundredth);

    private readonly record struct RimNineSliceKey(
        int TilePx,
        int RadiusTenth,
        int ExponentTenth,
        int ShineHundredth,
        int DispersionHundredth,
        int EdgeHundredth,
        int DpiHundredth);

    private sealed class RimCacheEntry
    {
        public required BitmapSource Bitmap { get; init; }
        public required LinkedListNode<RimCacheKey> Node { get; init; }
        public required long Bytes { get; init; }
    }

    public sealed class RimNineSliceAtlas
    {
        public required int TilePx { get; init; }
        public required double TileDip { get; init; }
        public required BitmapSource TopLeft { get; init; }
        public required BitmapSource Top { get; init; }
        public required BitmapSource TopRight { get; init; }
        public required BitmapSource Left { get; init; }
        public required BitmapSource Right { get; init; }
        public required BitmapSource BottomLeft { get; init; }
        public required BitmapSource Bottom { get; init; }
        public required BitmapSource BottomRight { get; init; }
    }

    private static readonly object CacheLock = new();
    private static readonly Dictionary<RimCacheKey, RimCacheEntry> RimCache = new();
    private static readonly LinkedList<RimCacheKey> CacheLru = new();
    private static long _cachedRimBytes;

    private static readonly Dictionary<RimNineSliceKey, (RimNineSliceAtlas Atlas, LinkedListNode<RimNineSliceKey> Node)> NineSliceCache = new();
    private static readonly LinkedList<RimNineSliceKey> NineSliceLru = new();

    public static long CachedRimBytes
    {
        get
        {
            lock (CacheLock) return _cachedRimBytes;
        }
    }

    /// <summary>
    /// Computes signed distance and outward unit normal to a centered rounded / squircle rectangle.
    /// Faithfully ported from Glissé (0kzh/glisse/src/internal/lens.ts edgeOf + squarer).
    /// </summary>
    public static GlisseEdge EdgeOf(
        double x,
        double y,
        double halfWidth,
        double halfHeight,
        double radius,
        double exponent = 2.8)
    {
        double hw = Math.Max(0.5, halfWidth);
        double hh = Math.Max(0.5, halfHeight);
        double r = Math.Clamp(radius, 0.0, Math.Min(hw, hh));
        double exp = Math.Clamp(exponent, 2.0, 6.0);

        double qx = Math.Abs(x) - hw + r;
        double qy = Math.Abs(y) - hh + r;

        double dist;
        double nx;
        double ny;

        if (qx > 0.0 && qy > 0.0)
        {
            if (Math.Abs(exp - 2.0) < 1e-6 || r <= 1e-6)
            {
                double len = Math.Sqrt(qx * qx + qy * qy);
                dist = len - r;
                if (len > 1e-9)
                {
                    nx = qx / len;
                    ny = qy / len;
                }
                else
                {
                    nx = 0.7071067811865475;
                    ny = 0.7071067811865475;
                }
            }
            else
            {
                double most = Math.Max(qx, qy);
                double across = qx / most;
                double down = qy / most;
                double aPowE = Math.Pow(across, exp);
                double dPowE = Math.Pow(down, exp);
                double ratio = Math.Pow(aPowE + dPowE, 1.0 / exp);
                double level = most * ratio;

                double gnx = Math.Pow(across, exp - 1.0);
                double gny = Math.Pow(down, exp - 1.0);
                double len = Math.Sqrt(gnx * gnx + gny * gny);
                double slope = len / Math.Max(1e-9, Math.Pow(ratio, exp - 1.0));
                double depth = r - level;
                double eased = depth > 0.0 ? slope + ((1.0 - slope) * depth) / r : slope;
                dist = -Math.Min(r, depth / Math.Max(1e-9, eased));
                nx = gnx / Math.Max(1e-9, len);
                ny = gny / Math.Max(1e-9, len);
            }
        }
        else if (qx > qy)
        {
            dist = qx - r;
            nx = 1.0;
            ny = 0.0;
        }
        else
        {
            dist = qy - r;
            nx = 0.0;
            ny = 1.0;
        }

        double sx = x < 0.0 ? -nx : nx;
        double sy = y < 0.0 ? -ny : ny;
        return new GlisseEdge(dist, sx, sy);
    }

    /// <summary>
    /// Generates a frozen Pbgra32 rim-light + optical chromatic-dispersion bevel bitmap.
    /// Skips interior pixels completely (matching Glissé refraction.ts perimeter optimization).
    /// </summary>
    public static BitmapSource GenerateRimMap(
        int widthPx,
        int heightPx,
        double radiusPx,
        double exponent = 2.8,
        double shine = 0.44,
        double dispersion = 0.60,
        double edgeAlpha = 0.22,
        double dpiScale = 1.0)
    {
        double safeDpi = double.IsFinite(dpiScale) ? Math.Clamp(dpiScale, 0.75, 4.0) : 1.0;
        int w = Math.Max(4, widthPx);
        int h = Math.Max(4, heightPx);

        double downScale = 1.0;
        if (w > MaxBitmapWidthPx || h > MaxBitmapHeightPx)
        {
            downScale = Math.Min((double)MaxBitmapWidthPx / w, (double)MaxBitmapHeightPx / h);
            w = Math.Max(4, (int)Math.Round(w * downScale));
            h = Math.Max(4, (int)Math.Round(h * downScale));
        }

        double effScale = safeDpi * downScale;
        double r = Math.Clamp(radiusPx * downScale, 0.0, Math.Min(w, h) * 0.5);
        double rimWidth = Math.Max(0.75, RimWidthDip * effScale);
        double edgeWidth = Math.Max(0.45, EdgeWidthDip * effScale);
        double bevelWidth = Math.Clamp(Math.Min(w, h) * 0.085, 4.5 * effScale, 15.0 * effScale);
        double margin = Math.Ceiling(Math.Max(rimWidth * 1.5, bevelWidth) + 2.0);

        double halfW = w * 0.5;
        double halfH = h * 0.5;
        double innerX = Math.Max(0.0, halfW - Math.Max(r, margin) - 1.0);
        double innerY = Math.Max(0.0, halfH - Math.Max(r, margin) - 1.0);

        double clampedShine = Math.Clamp(shine, 0.0, 1.0);
        double clampedDisp = Math.Clamp(dispersion, 0.0, 1.5);
        double clampedEdge = Math.Clamp(edgeAlpha, 0.0, 1.0);

        byte[] pixels = new byte[w * h * 4];
        int stride = w * 4;

        for (int py = 0; py < h; py++)
        {
            double cy = (py + 0.5) - halfH;
            double absY = Math.Abs(cy);
            int rowOffset = py * stride;

            for (int px = 0; px < w; px++)
            {
                double cx = (px + 0.5) - halfW;
                if (Math.Abs(cx) < innerX && absY < innerY)
                {
                    continue;
                }

                GlisseEdge edge = EdgeOf(cx, cy, halfW, halfH, r, exponent);
                double depth = -edge.Distance;
                double cover = Math.Clamp(0.5 + depth, 0.0, 1.0);
                if (cover <= 0.001 || depth > margin)
                {
                    continue;
                }

                // Glissé directional facing: diagonal illumination at top-left & reflected bottom-right corners
                double facing = Math.Abs(edge.Nx + edge.Ny);
                double facingUnit = Math.Min(1.0, facing);
                double facingPow = Math.Pow(facingUnit, 1.5);

                double along = Math.Max(0.0, depth) / (rimWidth * Math.Sqrt(Math.Max(1.0, facing)));
                double light = along < 1.0
                    ? clampedShine * facingPow * (1.0 - Math.Pow(along, 1.5)) * cover
                    : 0.0;

                double lined = Math.Clamp(1.0 - Math.Abs(depth - edgeWidth * 0.5) / Math.Max(0.5, edgeWidth), 0.0, 1.0) * cover;
                double line = clampedEdge * lined * (1.0 - light);

                double bevelT = Math.Clamp(depth / bevelWidth, 0.0, 1.0);
                double bevelGlow = depth <= bevelWidth
                    ? Math.Pow(1.0 - bevelT, 2.8) * Math.Pow(facingUnit, 1.25) * clampedShine * 0.34 * cover
                    : 0.0;

                double alpha = Math.Clamp(light + line + bevelGlow, 0.0, 1.0);
                if (alpha <= 0.002)
                {
                    continue;
                }

                // Signed diagonal polarity: >0 on top-left lit bevel, <0 on bottom-right reflected bevel
                double diag = -(edge.Nx + edge.Ny) * 0.7071067811865475;
                double dispAmt = clampedDisp * (light * 0.55 + bevelGlow * 1.15);

                double rf = 1.0;
                double gf = 1.0;
                double bf = 1.0;

                if (dispAmt > 0.001)
                {
                    if (diag >= 0.0)
                    {
                        double strength = Math.Min(0.45, dispAmt * diag * 0.85);
                        rf = 1.0 - strength * 0.42;
                        gf = 1.0 - strength * 0.06;
                        bf = Math.Min(1.0, 1.0 + strength * 0.12);
                    }
                    else
                    {
                        double strength = Math.Min(0.45, dispAmt * (-diag) * 0.85);
                        rf = Math.Min(1.0, 1.0 + strength * 0.08);
                        gf = 1.0 - strength * 0.28;
                        bf = Math.Min(1.0, 1.0 + strength * 0.14);
                    }
                }

                int idx = rowOffset + px * 4;
                byte aByte = (byte)Math.Clamp((int)Math.Round(alpha * 255.0), 0, 255);
                // Premultiplied BGRA32: channel <= alpha
                byte bByte = (byte)Math.Clamp((int)Math.Round(alpha * bf * 255.0), 0, aByte);
                byte gByte = (byte)Math.Clamp((int)Math.Round(alpha * gf * 255.0), 0, aByte);
                byte rByte = (byte)Math.Clamp((int)Math.Round(alpha * rf * 255.0), 0, aByte);

                pixels[idx + 0] = bByte;
                pixels[idx + 1] = gByte;
                pixels[idx + 2] = rByte;
                pixels[idx + 3] = aByte;
            }
        }

        double bmpDpi = 96.0 * effScale;
        var bmp = BitmapSource.Create(w, h, bmpDpi, bmpDpi, PixelFormats.Pbgra32, null, pixels, stride);
        bmp.Freeze();
        return bmp;
    }

    /// <summary>
    /// Returns a cached frozen rim map bitmap for the quantized geometry &amp; optical parameters.
    /// </summary>
    public static BitmapSource GetOrCreateRimMap(
        int widthPx,
        int heightPx,
        double radiusPx,
        double exponent = 2.8,
        double shine = 0.44,
        double dispersion = 0.60,
        double edgeAlpha = 0.22,
        double dpiScale = 1.0)
    {
        var key = new RimCacheKey(
            Math.Max(4, widthPx),
            Math.Max(4, heightPx),
            (int)Math.Round(radiusPx * 10.0),
            (int)Math.Round(exponent * 10.0),
            (int)Math.Round(shine * 100.0),
            (int)Math.Round(dispersion * 100.0),
            (int)Math.Round(edgeAlpha * 100.0),
            (int)Math.Round(dpiScale * 100.0));

        lock (CacheLock)
        {
            if (RimCache.TryGetValue(key, out var existing))
            {
                CacheLru.Remove(existing.Node);
                CacheLru.AddFirst(existing.Node);
                return existing.Bitmap;
            }
        }

        BitmapSource created = GenerateRimMap(widthPx, heightPx, radiusPx, exponent, shine, dispersion, edgeAlpha, dpiScale);
        long entryBytes = (long)created.PixelWidth * created.PixelHeight * 4L;

        lock (CacheLock)
        {
            if (RimCache.TryGetValue(key, out var raceWinner))
            {
                CacheLru.Remove(raceWinner.Node);
                CacheLru.AddFirst(raceWinner.Node);
                return raceWinner.Bitmap;
            }

            if (entryBytes > MaxCacheBytes)
            {
                return created;
            }

            while ((RimCache.Count >= MaxCacheEntries || _cachedRimBytes + entryBytes > MaxCacheBytes) && CacheLru.Last is not null)
            {
                RimCacheKey oldestKey = CacheLru.Last.Value;
                CacheLru.RemoveLast();
                if (RimCache.Remove(oldestKey, out var evicted))
                {
                    _cachedRimBytes = Math.Max(0L, _cachedRimBytes - evicted.Bytes);
                }
            }

            var node = CacheLru.AddFirst(key);
            RimCache[key] = new RimCacheEntry
            {
                Bitmap = created,
                Node = node,
                Bytes = entryBytes
            };
            _cachedRimBytes += entryBytes;
            return created;
        }
    }

    /// <summary>
    /// Returns a size-independent nine-slice rim atlas (4 corners + 4 stretched edges, empty interior)
    /// so resizing surfaces does not allocate per-size full-resolution rim bitmaps.
    /// </summary>
    public static RimNineSliceAtlas GetOrCreateRimNineSlice(
        double radiusPx,
        double exponent = 2.8,
        double shine = 0.44,
        double dispersion = 0.60,
        double edgeAlpha = 0.22,
        double dpiScale = 1.0)
    {
        double safeDpi = double.IsFinite(dpiScale) ? Math.Clamp(dpiScale, 0.75, 4.0) : 1.0;
        double clampedRadius = Math.Clamp(radiusPx, 0.0, 96.0 * safeDpi);
        double maxBevel = 15.0 * safeDpi;
        int tilePx = Math.Max(16, (int)Math.Ceiling(Math.Max(clampedRadius, maxBevel) + 3.0 * safeDpi));

        var key = new RimNineSliceKey(
            tilePx,
            (int)Math.Round(clampedRadius * 10.0),
            (int)Math.Round(exponent * 10.0),
            (int)Math.Round(shine * 100.0),
            (int)Math.Round(dispersion * 100.0),
            (int)Math.Round(edgeAlpha * 100.0),
            (int)Math.Round(safeDpi * 100.0));

        lock (CacheLock)
        {
            if (NineSliceCache.TryGetValue(key, out var existing))
            {
                NineSliceLru.Remove(existing.Node);
                NineSliceLru.AddFirst(existing.Node);
                return existing.Atlas;
            }
        }

        int atlasPx = tilePx * 2 + NineSliceEdgeStripPx;
        BitmapSource atlasBmp = GenerateRimMap(atlasPx, atlasPx, clampedRadius, exponent, shine, dispersion, edgeAlpha, safeDpi);
        int rightX = tilePx + NineSliceEdgeStripPx;
        int bottomY = tilePx + NineSliceEdgeStripPx;

        var atlas = new RimNineSliceAtlas
        {
            TilePx = tilePx,
            TileDip = tilePx / safeDpi,
            TopLeft = SliceFrozen(atlasBmp, 0, 0, tilePx, tilePx),
            Top = SliceFrozen(atlasBmp, tilePx, 0, NineSliceEdgeStripPx, tilePx),
            TopRight = SliceFrozen(atlasBmp, rightX, 0, tilePx, tilePx),
            Left = SliceFrozen(atlasBmp, 0, tilePx, tilePx, NineSliceEdgeStripPx),
            Right = SliceFrozen(atlasBmp, rightX, tilePx, tilePx, NineSliceEdgeStripPx),
            BottomLeft = SliceFrozen(atlasBmp, 0, bottomY, tilePx, tilePx),
            Bottom = SliceFrozen(atlasBmp, tilePx, bottomY, NineSliceEdgeStripPx, tilePx),
            BottomRight = SliceFrozen(atlasBmp, rightX, bottomY, tilePx, tilePx)
        };

        lock (CacheLock)
        {
            if (NineSliceCache.TryGetValue(key, out var raceWinner))
            {
                NineSliceLru.Remove(raceWinner.Node);
                NineSliceLru.AddFirst(raceWinner.Node);
                return raceWinner.Atlas;
            }

            while (NineSliceCache.Count >= MaxNineSliceEntries && NineSliceLru.Last is not null)
            {
                var oldestKey = NineSliceLru.Last.Value;
                NineSliceLru.RemoveLast();
                NineSliceCache.Remove(oldestKey);
            }

            var node = NineSliceLru.AddFirst(key);
            NineSliceCache[key] = (atlas, node);
            return atlas;
        }
    }

    private static BitmapSource SliceFrozen(BitmapSource source, int x, int y, int width, int height)
    {
        var cropped = new CroppedBitmap(source, new Int32Rect(x, y, width, height));
        cropped.Freeze();
        return cropped;
    }
}

/// <summary>
/// Click-through WPF overlay that paints Glissé's optical diagonal specular rim light,
/// subtle top liquid dome sheen, and chromatic bevel dispersion around any glass container.
/// </summary>
public sealed class GlisseRimOverlay : FrameworkElement
{
    public static readonly DependencyProperty GlassLayerProperty =
        DependencyProperty.Register(nameof(GlassLayer), typeof(GlassDepthLayer), typeof(GlisseRimOverlay),
            new FrameworkPropertyMetadata(GlassDepthLayer.L2));

    public static readonly DependencyProperty CaptureWindowBackdropProperty =
        DependencyProperty.Register(nameof(CaptureWindowBackdrop), typeof(bool), typeof(GlisseRimOverlay),
            new FrameworkPropertyMetadata(false));

    public static readonly DependencyProperty CornerRadiusProperty =
        DependencyProperty.Register(nameof(CornerRadius), typeof(double), typeof(GlisseRimOverlay),
            new FrameworkPropertyMetadata(24.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ExponentProperty =
        DependencyProperty.Register(nameof(Exponent), typeof(double), typeof(GlisseRimOverlay),
            new FrameworkPropertyMetadata(2.8, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ShineProperty =
        DependencyProperty.Register(nameof(Shine), typeof(double), typeof(GlisseRimOverlay),
            new FrameworkPropertyMetadata(0.46, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty DispersionProperty =
        DependencyProperty.Register(nameof(Dispersion), typeof(double), typeof(GlisseRimOverlay),
            new FrameworkPropertyMetadata(0.60, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty EdgeAlphaProperty =
        DependencyProperty.Register(nameof(EdgeAlpha), typeof(double), typeof(GlisseRimOverlay),
            new FrameworkPropertyMetadata(0.22, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty DrawTopDomeSheenProperty =
        DependencyProperty.Register(nameof(DrawTopDomeSheen), typeof(bool), typeof(GlisseRimOverlay),
            new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly LinearGradientBrush DomeSheenBrush = CreateDomeSheenBrush();

    public double CornerRadius
    {
        get => (double)GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    public double Exponent
    {
        get => (double)GetValue(ExponentProperty);
        set => SetValue(ExponentProperty, value);
    }

    public double Shine
    {
        get => (double)GetValue(ShineProperty);
        set => SetValue(ShineProperty, value);
    }

    public double Dispersion
    {
        get => (double)GetValue(DispersionProperty);
        set => SetValue(DispersionProperty, value);
    }

    public double EdgeAlpha
    {
        get => (double)GetValue(EdgeAlphaProperty);
        set => SetValue(EdgeAlphaProperty, value);
    }

    public bool DrawTopDomeSheen
    {
        get => (bool)GetValue(DrawTopDomeSheenProperty);
        set => SetValue(DrawTopDomeSheenProperty, value);
    }

    private bool _highContrastHooked;
    private LiquidGlassRefractionLayer? _refractionLayer;

    /// <summary>
    /// L1 = desktop card, L2 = Dock/TopBar, L3 = popup/modal. The auto-created refraction
    /// layer uses L3 whenever this overlay lives inside a Popup.
    /// </summary>
    public GlassDepthLayer GlassLayer
    {
        get => (GlassDepthLayer)GetValue(GlassLayerProperty);
        set => SetValue(GlassLayerProperty, value);
    }

    /// <summary>
    /// Opt in to a one-shot window-behind capture for a modal L3 window. Leave false for
    /// overlays living inside a persistent desktop window (they use the wallpaper hub).
    /// Popups always capture their own backdrop automatically.
    /// </summary>
    public bool CaptureWindowBackdrop
    {
        get => (bool)GetValue(CaptureWindowBackdropProperty);
        set => SetValue(CaptureWindowBackdropProperty, value);
    }

    public GlisseRimOverlay()
    {
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        EnsureRefractionLayer();
        if (!_highContrastHooked)
        {
            _highContrastHooked = true;
            SystemParameters.StaticPropertyChanged += OnSystemParametersStaticPropertyChanged;
            TaoMotion.StaticPropertyChanged += OnMotionStaticPropertyChanged;
        }
        InvalidateVisual();
    }

    private void EnsureRefractionLayer()
    {
        if (Parent is not Panel panel) return;
        if (_refractionLayer != null && ReferenceEquals(_refractionLayer.Parent, panel)) return;
        if (_refractionLayer?.Parent is Panel oldPanel)
            oldPanel.Children.Remove(_refractionLayer);

        Popup? popup = FindPopupAncestor(this);
        var layer = new LiquidGlassRefractionLayer
        {
            Layer = popup != null ? GlassDepthLayer.L3 : GlassLayer,
            CaptureWindowBackdrop = popup != null || CaptureWindowBackdrop,
            CornerRadius = CornerRadius,
            Exponent = Exponent,
            Shine = Shine,
            Dispersion = Dispersion,
            EdgeAlpha = EdgeAlpha,
            BevelWidth = 14.0,
            RefractStrength = 16.0,
            DomeSheen = DrawTopDomeSheen ? 0.085 : 0.0,
            Margin = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Visibility = Visibility.Hidden
        };
        Panel.SetZIndex(layer, 0);
        panel.Children.Insert(0, layer);
        _refractionLayer = layer;
    }

    private static Popup? FindPopupAncestor(DependencyObject start)
    {
        DependencyObject? node = start;
        while (node != null)
        {
            if (node is Popup popup) return popup;
            DependencyObject? parent = LogicalTreeHelper.GetParent(node) ?? VisualTreeHelper.GetParent(node);
            node = parent;
        }
        return null;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (!_highContrastHooked) return;
        _highContrastHooked = false;
        SystemParameters.StaticPropertyChanged -= OnSystemParametersStaticPropertyChanged;
        TaoMotion.StaticPropertyChanged -= OnMotionStaticPropertyChanged;
    }

    private void OnSystemParametersStaticPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.HighContrast))
            RefreshHighContrastVisual();
    }

    private void OnMotionStaticPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TaoMotion.IsHighContrastActive))
            RefreshHighContrastVisual();
    }

    private void RefreshHighContrastVisual()
    {
        if (Dispatcher.CheckAccess()) InvalidateVisual();
        else Dispatcher.BeginInvoke(InvalidateVisual);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        if (TaoMotion.IsHighContrastActive) return;
        if (_refractionLayer?.IsActive == true) return;

        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 4.0 || h < 4.0) return;

        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        double dpiScale = dpi.DpiScaleX > 0.5 ? dpi.DpiScaleX : 1.0;

        int widthPx = Math.Max(4, (int)Math.Round(w * dpiScale));
        int heightPx = Math.Max(4, (int)Math.Round(h * dpiScale));
        double radiusDip = Math.Clamp(CornerRadius, 0.0, Math.Min(w, h) * 0.5);
        double radiusPx = radiusDip * dpiScale;

        if (DrawTopDomeSheen)
        {
            var clip = new RectangleGeometry(new Rect(0, 0, w, h), radiusDip, radiusDip);
            clip.Freeze();
            drawingContext.PushClip(clip);
            drawingContext.DrawRectangle(DomeSheenBrush, null, new Rect(0, 0, w, Math.Max(12.0, h * 0.42)));
            drawingContext.Pop();
        }

        var atlas = GlisseLiquidGlass.GetOrCreateRimNineSlice(
            radiusPx,
            Exponent,
            Shine,
            Dispersion,
            EdgeAlpha,
            dpiScale);

        double tile = atlas.TileDip;
        if (w >= tile * 2.0 + 2.0 && h >= tile * 2.0 + 2.0)
        {
            double midW = w - tile * 2.0;
            double midH = h - tile * 2.0;
            double rightX = w - tile;
            double bottomY = h - tile;

            drawingContext.DrawImage(atlas.TopLeft, new Rect(0.0, 0.0, tile, tile));
            drawingContext.DrawImage(atlas.Top, new Rect(tile, 0.0, midW, tile));
            drawingContext.DrawImage(atlas.TopRight, new Rect(rightX, 0.0, tile, tile));
            drawingContext.DrawImage(atlas.Left, new Rect(0.0, tile, tile, midH));
            drawingContext.DrawImage(atlas.Right, new Rect(rightX, tile, tile, midH));
            drawingContext.DrawImage(atlas.BottomLeft, new Rect(0.0, bottomY, tile, tile));
            drawingContext.DrawImage(atlas.Bottom, new Rect(tile, bottomY, midW, tile));
            drawingContext.DrawImage(atlas.BottomRight, new Rect(rightX, bottomY, tile, tile));
            return;
        }

        BitmapSource rimBmp = GlisseLiquidGlass.GetOrCreateRimMap(
            widthPx,
            heightPx,
            radiusPx,
            Exponent,
            Shine,
            Dispersion,
            EdgeAlpha,
            dpiScale);

        drawingContext.DrawImage(rimBmp, new Rect(0, 0, w, h));
    }

    private static LinearGradientBrush CreateDomeSheenBrush()
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0.25, 0.0),
            EndPoint = new Point(0.5, 1.0)
        };
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x20, 0xFF, 0xFF, 0xFF), 0.0));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x0A, 0xE8, 0xF4, 0xFF), 0.45));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 1.0));
        brush.Freeze();
        return brush;
    }
}
