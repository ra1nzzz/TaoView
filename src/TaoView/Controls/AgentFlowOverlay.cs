using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using TaoView.Controls.Magic;
using TaoView.Controls.Motion;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Image = System.Windows.Controls.Image;
using Path = System.Windows.Shapes.Path;
using Point = System.Windows.Point;
using VerticalAlignment = System.Windows.VerticalAlignment;

namespace TaoView.Controls;

/// <summary>
/// Click-through top-level energy-flow overlay canvas for TaoView desktop widgets (#312 / #313 / #320 / #332):
/// - Pooled GPU energy orbs (max 12) flying along smooth quadratic Bezier arcs (EaseOutCubic + gentle spin)
///   between Quota -&gt; Agent Stage -&gt; Coding Tokens using pre-baked Pbgra32 fx_energy_orb.png strips + Linear scaling;
/// - Pooled multi-agent collaboration filaments + gliding fx_collab_spark.png sparks with &lt;0.5 DIP endpoint caching;
/// - Pooled ReceiveGlow borders (max 4) animated purely by Opacity inside the same RenderingTime loop (0 Layout Pass, 0 Children.Add/Remove);
/// - Strict RenderingEventArgs.RenderingTime deduplication + UseLayoutRounding=false + SnapsToDevicePixels=false + 0.00% idle CPU.
/// </summary>
public sealed class AgentFlowOverlay : Canvas
{
    private const int MaxPooledOrbs = 12;
    private const int MaxCollabLinks = 6;
    private const int MaxReceiveGlows = 4;

    private static readonly ConcurrentDictionary<Color, RadialGradientBrush> OrbGlowCache = new();
    private static readonly ConcurrentDictionary<Color, SolidColorBrush> SolidBrushCache = new();

    private sealed class PooledOrb
    {
        public required Grid Visual { get; init; }
        public required Ellipse GlowCircle { get; init; }
        public required Ellipse CoreFallback { get; init; }
        public required Image SpriteImage { get; init; }
        public required TranslateTransform Translate { get; init; }
        public required ScaleTransform Scale { get; init; }
        public required RotateTransform Rotate { get; init; }
        public bool Active;
        public Point P0;
        public Point P1;
        public Point P2;
        public double StartSec;
        public double DurationSec;
        public double BaseScale;
        public double SpinDir;
        public int LastFrameIdx = -1;
        public Action? OnArrive;
    }

    private sealed class PooledCollabLink
    {
        public required Path Filament { get; init; }
        public required PathFigure Figure { get; init; }
        public required QuadraticBezierSegment Segment { get; init; }
        public required Grid SparkVisual { get; init; }
        public required Image SparkImage { get; init; }
        public required Ellipse SparkFallback { get; init; }
        public required TranslateTransform SparkTranslate { get; init; }
        public bool Active;
        public bool HasGeometry;
        public Point LastFrom;
        public Point LastTo;
        public Color LastColor;
        public Point P0;
        public Point P1;
        public Point P2;
        public double PhaseOffset;
        public int LastFrameIdx = -1;
    }

    private sealed class PooledReceiveGlow
    {
        public required Border Rim { get; init; }
        public bool Active;
        public double StartSec;
        public double DurationSec;
        public double LastCornerRadius = -1.0;
    }

    private readonly List<PooledOrb> _orbPool = new(MaxPooledOrbs);
    private readonly List<PooledCollabLink> _collabPool = new(MaxCollabLinks);
    private readonly List<PooledReceiveGlow> _glowPool = new(MaxReceiveGlows);
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private ImageSource[]? _orbFrames;
    private ImageSource[]? _collabFrames;
    private bool _isRenderingHooked;
    private bool _isActivityEnabled = true;
    private bool _subscribedMotion;
    private TimeSpan _lastRenderTime = TimeSpan.MinValue;
    private bool _hasClockOffset;
    private double _clockOffset;

    private double NowSec => _hasClockOffset ? (_clock.Elapsed.TotalSeconds + _clockOffset) : _clock.Elapsed.TotalSeconds;

    public AgentFlowOverlay()
    {
        IsHitTestVisible = false;
        Background = Brushes.Transparent;
        ClipToBounds = true;
        UseLayoutRounding = false;
        SnapsToDevicePixels = false;

        InitializePools();
        RefreshCachedFxFrames();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void RefreshCachedFxFrames()
    {
        _orbFrames ??= AgentSpriteAssetCache.GetFxFrames("fx_energy_orb.png", frameCount: 4);
        _collabFrames ??= AgentSpriteAssetCache.GetFxFrames("fx_collab_spark.png", frameCount: 4);
    }

    private void InitializePools()
    {
        // 1. Pre-pooled ReceiveGlow borders (0 Layout Pass, 0 DesktopCanvas Children.Add/Remove on orb arrival)
        for (int i = 0; i < MaxReceiveGlows; i++)
        {
            var rim = new Border
            {
                CornerRadius = new CornerRadius(21),
                BorderThickness = new Thickness(1.6),
                Background = Brushes.Transparent,
                Opacity = 0.0,
                Visibility = Visibility.Collapsed,
                UseLayoutRounding = false,
                SnapsToDevicePixels = false,
                IsHitTestVisible = false
            };
            SetLeft(rim, 0);
            SetTop(rim, 0);
            Children.Add(rim);

            _glowPool.Add(new PooledReceiveGlow
            {
                Rim = rim,
                LastCornerRadius = 21.0
            });
        }

        // 2. Collaboration filaments sit underneath energy orbs
        for (int i = 0; i < MaxCollabLinks; i++)
        {
            var seg = new QuadraticBezierSegment(new Point(0, 0), new Point(0, 0), true);
            var fig = new PathFigure { StartPoint = new Point(0, 0), IsClosed = false };
            fig.Segments.Add(seg);
            var geom = new PathGeometry();
            geom.Figures.Add(fig);

            var path = new Path
            {
                Data = geom,
                Stroke = FreezeSolid(Color.FromArgb(0x55, 0x8C, 0xC2, 0xFF)),
                StrokeThickness = 1.15,
                StrokeDashArray = new DoubleCollection { 3, 3 },
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                Opacity = 0.0,
                Visibility = Visibility.Collapsed,
                UseLayoutRounding = false,
                SnapsToDevicePixels = false,
                IsHitTestVisible = false
            };

            var sparkTx = new TranslateTransform(0, 0);
            var sparkImg = new Image
            {
                Width = 18,
                Height = 18,
                Stretch = Stretch.Uniform,
                Visibility = Visibility.Collapsed,
                UseLayoutRounding = false,
                SnapsToDevicePixels = false,
                IsHitTestVisible = false
            };
            RenderOptions.SetBitmapScalingMode(sparkImg, BitmapScalingMode.Linear);

            var sparkFallback = new Ellipse
            {
                Width = 6,
                Height = 6,
                Fill = FreezeSolid(Color.FromRgb(0xB8, 0xE1, 0xFF)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                UseLayoutRounding = false,
                SnapsToDevicePixels = false,
                IsHitTestVisible = false
            };

            var sparkHost = new Grid
            {
                Width = 18,
                Height = 18,
                RenderTransform = sparkTx,
                Visibility = Visibility.Collapsed,
                UseLayoutRounding = false,
                SnapsToDevicePixels = false,
                IsHitTestVisible = false
            };
            sparkHost.Children.Add(sparkFallback);
            sparkHost.Children.Add(sparkImg);

            SetLeft(path, 0);
            SetTop(path, 0);
            SetLeft(sparkHost, -9);
            SetTop(sparkHost, -9);
            Children.Add(path);
            Children.Add(sparkHost);

            _collabPool.Add(new PooledCollabLink
            {
                Filament = path,
                Figure = fig,
                Segment = seg,
                SparkVisual = sparkHost,
                SparkImage = sparkImg,
                SparkFallback = sparkFallback,
                SparkTranslate = sparkTx,
                PhaseOffset = i * 0.37
            });
        }

        // 3. Pooled quadratic-Bezier energy orbs (max 12)
        for (int i = 0; i < MaxPooledOrbs; i++)
        {
            var tx = new TranslateTransform(0, 0);
            var sc = new ScaleTransform(1.0, 1.0);
            var rot = new RotateTransform(0.0);
            var tg = new TransformGroup();
            tg.Children.Add(sc);
            tg.Children.Add(rot);
            tg.Children.Add(tx);

            var glow = new Ellipse
            {
                Width = 24,
                Height = 24,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                UseLayoutRounding = false,
                SnapsToDevicePixels = false,
                IsHitTestVisible = false
            };

            var core = new Ellipse
            {
                Width = 7,
                Height = 7,
                Fill = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                UseLayoutRounding = false,
                SnapsToDevicePixels = false,
                IsHitTestVisible = false
            };

            var img = new Image
            {
                Width = 20,
                Height = 20,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Collapsed,
                UseLayoutRounding = false,
                SnapsToDevicePixels = false,
                IsHitTestVisible = false
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.Linear);

            var host = new Grid
            {
                Width = 24,
                Height = 24,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = tg,
                Visibility = Visibility.Collapsed,
                UseLayoutRounding = false,
                SnapsToDevicePixels = false,
                IsHitTestVisible = false
            };
            host.Children.Add(glow);
            host.Children.Add(core);
            host.Children.Add(img);

            SetLeft(host, -12);
            SetTop(host, -12);
            Children.Add(host);

            _orbPool.Add(new PooledOrb
            {
                Visual = host,
                GlowCircle = glow,
                CoreFallback = core,
                SpriteImage = img,
                Translate = tx,
                Scale = sc,
                Rotate = rot
            });
        }
    }

    public void SetActivity(bool active)
    {
        if (_isActivityEnabled == active) return;
        _isActivityEnabled = active;
        if (!active)
        {
            ClearAllEffects();
        }
    }

    /// <summary>
    /// Emits a zero-layout-pass pooled arrival rim glow inside AgentFlowOverlay (#332).
    /// </summary>
    public void EmitReceiveGlow(Rect bounds, string accentHex, double cornerRadius = 21.0)
    {
        if (!_isActivityEnabled || !IsLoaded || !TaoMotion.IsAmbientMotionEnabled) return;
        if (!double.IsFinite(bounds.X) || !double.IsFinite(bounds.Y) ||
            !double.IsFinite(bounds.Width) || !double.IsFinite(bounds.Height) ||
            bounds.Width <= 0 || bounds.Height <= 0)
            return;

        PooledReceiveGlow? slot = null;
        double oldestStart = double.MaxValue;
        for (int i = 0; i < _glowPool.Count; i++)
        {
            var g = _glowPool[i];
            if (!g.Active)
            {
                slot = g;
                break;
            }
            if (g.StartSec < oldestStart)
            {
                oldestStart = g.StartSec;
                slot = g;
            }
        }
        if (slot == null) return;

        Color accent = MagicWidgetRenderer.ParseHexColor(accentHex, Color.FromRgb(0x3D, 0x7F, 0xFF));
        var rim = slot.Rim;
        SetLeft(rim, bounds.X);
        SetTop(rim, bounds.Y);
        if (Math.Abs(rim.Width - bounds.Width) > 0.25) rim.Width = bounds.Width;
        if (Math.Abs(rim.Height - bounds.Height) > 0.25) rim.Height = bounds.Height;
        if (Math.Abs(slot.LastCornerRadius - cornerRadius) > 0.1)
        {
            rim.CornerRadius = new CornerRadius(cornerRadius);
            slot.LastCornerRadius = cornerRadius;
        }
        rim.BorderBrush = FreezeSolid(Color.FromArgb(0xB8, accent.R, accent.G, accent.B));
        rim.Opacity = 0.0;
        if (rim.Visibility != Visibility.Visible) rim.Visibility = Visibility.Visible;

        slot.Active = true;
        slot.StartSec = NowSec;
        slot.DurationSec = 0.22;

        EnsureRenderingHooked();
    }

    public void EmitEnergyPulse(
        Point startPt,
        Point endPt,
        string accentHex,
        int particleCount = 1,
        double intensity = 0.85,
        Action? onArrive = null)
    {
        if (!_isActivityEnabled || !IsLoaded || !TaoMotion.IsAmbientMotionEnabled) return;
        if (!double.IsFinite(startPt.X) || !double.IsFinite(startPt.Y) ||
            !double.IsFinite(endPt.X) || !double.IsFinite(endPt.Y))
            return;

        RefreshCachedFxFrames();

        Color color = MagicWidgetRenderer.ParseHexColor(accentHex, Color.FromRgb(0x3D, 0x7F, 0xFF));
        var glowBrush = GetOrbGlowBrush(color);
        var coreBrush = FreezeSolid(Color.FromRgb(
            (byte)Math.Min(255, color.R + 75),
            (byte)Math.Min(255, color.G + 75),
            (byte)Math.Min(255, color.B + 75)));

        double dx = endPt.X - startPt.X;
        double dy = endPt.Y - startPt.Y;
        double dist = Math.Sqrt(dx * dx + dy * dy);
        if (dist < 10.0) return;

        double nx = -dy / dist;
        double ny = dx / dist;
        double bow = Math.Clamp(dist * 0.22, 22.0, 74.0);
        if (nx > 0.25) { nx = -nx; ny = -ny; }

        int count = Math.Clamp(particleCount, 1, 2);
        double now = NowSec;
        double baseDur = Math.Clamp(0.54 + dist / 1450.0, 0.52, 0.86);

        for (int i = 0; i < count; i++)
        {
            var orb = AcquireOrbSlot();
            if (orb == null) break;

            double arcSign = i == 0 ? 1.0 : 0.72;
            Point ctrl = new(
                (startPt.X + endPt.X) * 0.5 + nx * bow * arcSign,
                (startPt.Y + endPt.Y) * 0.5 + ny * bow * arcSign);

            orb.Active = true;
            orb.P0 = startPt;
            orb.P1 = ctrl;
            orb.P2 = endPt;
            orb.StartSec = now + i * 0.12;
            orb.DurationSec = baseDur + i * 0.06;
            orb.BaseScale = Math.Clamp(0.78 + intensity * 0.30, 0.80, 1.10);
            orb.SpinDir = i == 0 ? 1.0 : -1.0;
            orb.LastFrameIdx = -1;
            orb.OnArrive = i == 0 ? onArrive : null;

            orb.GlowCircle.Fill = glowBrush;
            orb.CoreFallback.Fill = coreBrush;
            orb.Translate.X = startPt.X;
            orb.Translate.Y = startPt.Y;
            orb.Rotate.Angle = 0.0;
            orb.Visual.Opacity = 0.0;
            orb.Visual.Visibility = Visibility.Visible;
        }

        EnsureRenderingHooked();
    }

    public void UpdateCollabFilaments(IReadOnlyList<(Point From, Point To, string AccentHex)> links)
    {
        if (!_isActivityEnabled || !IsLoaded || !TaoMotion.IsMotionEnabled || links.Count == 0)
        {
            for (int i = 0; i < _collabPool.Count; i++)
            {
                var c = _collabPool[i];
                c.Active = false;
                c.HasGeometry = false;
                if (c.Filament.Visibility != Visibility.Collapsed) c.Filament.Visibility = Visibility.Collapsed;
                if (c.SparkVisual.Visibility != Visibility.Collapsed) c.SparkVisual.Visibility = Visibility.Collapsed;
            }
            MaybeUnhookRendering();
            return;
        }

        RefreshCachedFxFrames();
        int n = Math.Min(links.Count, _collabPool.Count);
        for (int i = 0; i < _collabPool.Count; i++)
        {
            var slot = _collabPool[i];
            if (i < n)
            {
                var (from, to, hex) = links[i];
                Color col = MagicWidgetRenderer.ParseHexColor(hex, Color.FromRgb(0x6B, 0x8C, 0xFF));

                // Endpoint & color cache: skip PathGeometry re-triangulation when movement < 0.5 DIP and color unchanged (#332)
                bool unchanged = slot.Active
                    && slot.HasGeometry
                    && slot.LastColor == col
                    && Math.Abs(slot.LastFrom.X - from.X) < 0.5
                    && Math.Abs(slot.LastFrom.Y - from.Y) < 0.5
                    && Math.Abs(slot.LastTo.X - to.X) < 0.5
                    && Math.Abs(slot.LastTo.Y - to.Y) < 0.5;
                if (unchanged)
                {
                    continue;
                }

                double span = Math.Abs(to.X - from.X);
                Point ctrl = new((from.X + to.X) * 0.5, Math.Min(from.Y, to.Y) - Math.Clamp(14.0 + span * 0.14, 14.0, 34.0));

                slot.Active = true;
                slot.HasGeometry = true;
                slot.LastFrom = from;
                slot.LastTo = to;
                slot.LastColor = col;
                slot.P0 = from;
                slot.P1 = ctrl;
                slot.P2 = to;
                slot.Figure.StartPoint = from;
                slot.Segment.Point1 = ctrl;
                slot.Segment.Point2 = to;
                slot.Filament.Stroke = FreezeSolid(Color.FromArgb(0x66, col.R, col.G, col.B));
                if (slot.Filament.Visibility != Visibility.Visible)
                {
                    slot.Filament.Opacity = 0.85;
                    slot.Filament.Visibility = Visibility.Visible;
                }
                slot.SparkFallback.Fill = FreezeSolid(col);
                if (slot.SparkVisual.Visibility != Visibility.Visible)
                {
                    slot.SparkVisual.Visibility = Visibility.Visible;
                }
            }
            else
            {
                slot.Active = false;
                slot.HasGeometry = false;
                if (slot.Filament.Visibility != Visibility.Collapsed) slot.Filament.Visibility = Visibility.Collapsed;
                if (slot.SparkVisual.Visibility != Visibility.Collapsed) slot.SparkVisual.Visibility = Visibility.Collapsed;
            }
        }

        EnsureRenderingHooked();
    }

    public void ClearAllEffects()
    {
        foreach (var orb in _orbPool)
        {
            orb.Active = false;
            orb.OnArrive = null;
            if (orb.Visual.Visibility != Visibility.Collapsed) orb.Visual.Visibility = Visibility.Collapsed;
        }
        foreach (var c in _collabPool)
        {
            c.Active = false;
            c.HasGeometry = false;
            if (c.Filament.Visibility != Visibility.Collapsed) c.Filament.Visibility = Visibility.Collapsed;
            if (c.SparkVisual.Visibility != Visibility.Collapsed) c.SparkVisual.Visibility = Visibility.Collapsed;
        }
        foreach (var g in _glowPool)
        {
            g.Active = false;
            if (g.Rim.Visibility != Visibility.Collapsed) g.Rim.Visibility = Visibility.Collapsed;
        }
        UnhookRendering();
    }

    private PooledOrb? AcquireOrbSlot()
    {
        for (int i = 0; i < _orbPool.Count; i++)
        {
            if (!_orbPool[i].Active) return _orbPool[i];
        }
        return null;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_subscribedMotion)
        {
            TaoMotion.StaticPropertyChanged += OnMotionPreferenceChanged;
            _subscribedMotion = true;
        }
        RefreshCachedFxFrames();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        ClearAllEffects();
        if (_subscribedMotion)
        {
            TaoMotion.StaticPropertyChanged -= OnMotionPreferenceChanged;
            _subscribedMotion = false;
        }
    }

    private void OnMotionPreferenceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!string.IsNullOrEmpty(e.PropertyName) && e.PropertyName != nameof(TaoMotion.IsMotionEnabled)) return;
        if (!TaoMotion.IsAmbientMotionEnabled)
        {
            Dispatcher.BeginInvoke(ClearAllEffects);
        }
    }

    private void EnsureRenderingHooked()
    {
        if (_isRenderingHooked) return;
        _isRenderingHooked = true;
        _lastRenderTime = TimeSpan.MinValue;
        CompositionTarget.Rendering += OnRendering;
    }

    private void UnhookRendering()
    {
        if (!_isRenderingHooked) return;
        _isRenderingHooked = false;
        _lastRenderTime = TimeSpan.MinValue;
        CompositionTarget.Rendering -= OnRendering;
    }

    private void MaybeUnhookRendering()
    {
        foreach (var o in _orbPool) if (o.Active) return;
        foreach (var c in _collabPool) if (c.Active) return;
        foreach (var g in _glowPool) if (g.Active) return;
        UnhookRendering();
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        if (!_isActivityEnabled || !TaoMotion.IsAmbientMotionEnabled)
        {
            ClearAllEffects();
            return;
        }

        double now;
        if (e is RenderingEventArgs rea)
        {
            if (rea.RenderingTime == _lastRenderTime) return;
            _lastRenderTime = rea.RenderingTime;
            now = rea.RenderingTime.TotalSeconds;
            _clockOffset = now - _clock.Elapsed.TotalSeconds;
            _hasClockOffset = true;
        }
        else
        {
            now = NowSec;
        }

        int fxFrame = ((int)(now * 8.0)) & 3;
        bool anyActive = false;

        // 1. Advance quadratic Bezier energy orbs (EaseOutCubic launch + gentle crystal spin)
        for (int i = 0; i < _orbPool.Count; i++)
        {
            var orb = _orbPool[i];
            if (!orb.Active) continue;

            double elapsed = now - orb.StartSec;
            if (elapsed < 0)
            {
                orb.Visual.Opacity = 0.0;
                anyActive = true;
                continue;
            }

            double u = elapsed / orb.DurationSec;
            if (u >= 1.0)
            {
                var arrive = orb.OnArrive;
                orb.Active = false;
                orb.OnArrive = null;
                orb.Visual.Visibility = Visibility.Collapsed;
                try { arrive?.Invoke(); } catch { }
                continue;
            }

            anyActive = true;
            double easeOut = 1.0 - Math.Pow(1.0 - u, 3.0);
            double easeInOut = u < 0.5 ? 2.0 * u * u : 1.0 - Math.Pow(-2.0 * u + 2.0, 2.0) * 0.5;
            double t = easeOut * 0.55 + easeInOut * 0.45;
            double omt = 1.0 - t;

            orb.Translate.X = omt * omt * orb.P0.X + 2.0 * omt * t * orb.P1.X + t * t * orb.P2.X;
            orb.Translate.Y = omt * omt * orb.P0.Y + 2.0 * omt * t * orb.P1.Y + t * t * orb.P2.Y;
            orb.Rotate.Angle = elapsed * 145.0 * orb.SpinDir;

            double fadeIn = Math.Min(1.0, u / 0.12);
            double fadeOut = Math.Min(1.0, (1.0 - u) / 0.24);
            orb.Visual.Opacity = Math.Min(fadeIn, fadeOut) * 0.96;

            double s = orb.BaseScale * (0.86 + 0.26 * Math.Sin(u * Math.PI));
            orb.Scale.ScaleX = s;
            orb.Scale.ScaleY = s;

            int frameIdx = (fxFrame + i) & 3;
            if (frameIdx != orb.LastFrameIdx)
            {
                orb.LastFrameIdx = frameIdx;
                if (_orbFrames != null && _orbFrames.Length > 0)
                {
                    orb.SpriteImage.Source = _orbFrames[frameIdx % _orbFrames.Length];
                    if (orb.SpriteImage.Visibility != Visibility.Visible) orb.SpriteImage.Visibility = Visibility.Visible;
                    if (orb.CoreFallback.Visibility != Visibility.Collapsed) orb.CoreFallback.Visibility = Visibility.Collapsed;
                }
                else
                {
                    if (orb.SpriteImage.Visibility != Visibility.Collapsed) orb.SpriteImage.Visibility = Visibility.Collapsed;
                    if (orb.CoreFallback.Visibility != Visibility.Visible) orb.CoreFallback.Visibility = Visibility.Visible;
                }
            }
        }

        // 2. Advance collaboration sparks along subtle filaments
        for (int i = 0; i < _collabPool.Count; i++)
        {
            var c = _collabPool[i];
            if (!c.Active) continue;
            anyActive = true;

            double t = (now * 0.55 + c.PhaseOffset) % 1.0;
            double omt = 1.0 - t;

            c.SparkTranslate.X = omt * omt * c.P0.X + 2.0 * omt * t * c.P1.X + t * t * c.P2.X;
            c.SparkTranslate.Y = omt * omt * c.P0.Y + 2.0 * omt * t * c.P1.Y + t * t * c.P2.Y;

            double edgeFade = Math.Sin(t * Math.PI);
            c.SparkVisual.Opacity = 0.30 + 0.70 * edgeFade;
            c.Filament.Opacity = 0.42 + 0.28 * Math.Sin(now * 2.4 + c.PhaseOffset * 4.0);

            int frameIdx = (fxFrame + i) & 3;
            if (frameIdx != c.LastFrameIdx)
            {
                c.LastFrameIdx = frameIdx;
                if (_collabFrames != null && _collabFrames.Length > 0)
                {
                    c.SparkImage.Source = _collabFrames[frameIdx % _collabFrames.Length];
                    if (c.SparkImage.Visibility != Visibility.Visible) c.SparkImage.Visibility = Visibility.Visible;
                    if (c.SparkFallback.Visibility != Visibility.Collapsed) c.SparkFallback.Visibility = Visibility.Collapsed;
                }
                else
                {
                    if (c.SparkImage.Visibility != Visibility.Collapsed) c.SparkImage.Visibility = Visibility.Collapsed;
                    if (c.SparkFallback.Visibility != Visibility.Visible) c.SparkFallback.Visibility = Visibility.Visible;
                }
            }
        }

        // 3. Advance pooled ReceiveGlow rims purely via Opacity (0 Layout Pass)
        for (int i = 0; i < _glowPool.Count; i++)
        {
            var g = _glowPool[i];
            if (!g.Active) continue;

            double elapsed = now - g.StartSec;
            if (elapsed >= g.DurationSec)
            {
                g.Active = false;
                g.Rim.Opacity = 0.0;
                g.Rim.Visibility = Visibility.Collapsed;
                continue;
            }

            anyActive = true;
            if (elapsed <= 0.0)
            {
                g.Rim.Opacity = 0.0;
            }
            else if (elapsed < 0.06)
            {
                double u = elapsed / 0.06;
                double easeOut = 1.0 - (1.0 - u) * (1.0 - u);
                g.Rim.Opacity = 0.85 * easeOut;
            }
            else
            {
                double u = (elapsed - 0.06) / Math.Max(0.01, g.DurationSec - 0.06);
                double easeIn = u * u;
                g.Rim.Opacity = 0.85 * (1.0 - easeIn);
            }
        }

        if (!anyActive)
        {
            UnhookRendering();
        }
    }

    private static RadialGradientBrush GetOrbGlowBrush(Color c) => OrbGlowCache.GetOrAdd(c, static col =>
    {
        var b = new RadialGradientBrush
        {
            Center = new Point(0.5, 0.5),
            GradientOrigin = new Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5
        };
        b.GradientStops.Add(new GradientStop(Color.FromArgb(0xE0, col.R, col.G, col.B), 0.0));
        b.GradientStops.Add(new GradientStop(Color.FromArgb(0x66, col.R, col.G, col.B), 0.45));
        b.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, col.R, col.G, col.B), 1.0));
        b.Freeze();
        return b;
    });

    private static SolidColorBrush FreezeSolid(Color c) => SolidBrushCache.GetOrAdd(c, static col =>
    {
        var b = new SolidColorBrush(col);
        b.Freeze();
        return b;
    });
}
