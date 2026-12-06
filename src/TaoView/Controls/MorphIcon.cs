using System.Collections.Concurrent;
using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using TaoView.Controls.Motion;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;

namespace TaoView.Controls;

public enum MorphSpring
{
    /// <summary>Critically damped luxury spring (k=170, c=26, ζ=1.00).</summary>
    Smooth,
    /// <summary>Crisp responsive spring with subtle overshoot (k=380, c=34, ζ≈0.87).</summary>
    Snappy
}

/// <summary>
/// High-craft native WPF vector icon morphing engine (derived from morphicons.com math):
/// - 24x24 canonical Lucide grid, StrokeThickness 1.6 (auto-clamped >= 1.25), rounded caps/joins.
/// - N=32 equal arc-length resampling + surjective subpath cell-division + 2D Procrustes optimal alignment (θ*, σ*) + polar interpolation.
/// - Single global MorphAnimationDriver that immediately writes a Freeze()d StreamGeometry and detaches CompositionTarget.Rendering on convergence -> 0.00% idle CPU.
/// </summary>
public sealed class MorphIcon : FrameworkElement
{
    public static readonly DependencyProperty IconNameProperty =
        DependencyProperty.Register(nameof(IconName), typeof(string), typeof(MorphIcon),
            new FrameworkPropertyMetadata("Sparkles", OnIconNameChanged));

    public static readonly DependencyProperty ForegroundProperty =
        DependencyProperty.Register(nameof(Foreground), typeof(Brush), typeof(MorphIcon),
            new FrameworkPropertyMetadata(CreateDefaultBrush(), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StrokeThicknessProperty =
        DependencyProperty.Register(nameof(StrokeThickness), typeof(double), typeof(MorphIcon),
            new FrameworkPropertyMetadata(1.6, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SpringProperty =
        DependencyProperty.Register(nameof(Spring), typeof(MorphSpring), typeof(MorphIcon),
            new FrameworkPropertyMetadata(MorphSpring.Smooth));

    public static readonly DependencyProperty IconSizeProperty =
        DependencyProperty.Register(nameof(IconSize), typeof(double), typeof(MorphIcon),
            new FrameworkPropertyMetadata(16.0, OnIconSizeChanged));

    public string IconName
    {
        get => (string)GetValue(IconNameProperty);
        set => SetValue(IconNameProperty, value);
    }

    public Brush Foreground
    {
        get => (Brush)GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    public double StrokeThickness
    {
        get => (double)GetValue(StrokeThicknessProperty);
        set => SetValue(StrokeThicknessProperty, value);
    }

    public MorphSpring Spring
    {
        get => (MorphSpring)GetValue(SpringProperty);
        set => SetValue(SpringProperty, value);
    }

    public double IconSize
    {
        get => (double)GetValue(IconSizeProperty);
        set => SetValue(IconSizeProperty, value);
    }

    private StreamGeometry? _staticGeometry;
    private MorphPlan? _activePlan;
    private double _springPos = 1.0;
    private double _springVel;
    private bool _isMorphing;
    private string _currentName = "Sparkles";

    public MorphIcon()
    {
        Width = 16;
        Height = 16;
        IsHitTestVisible = false;
        _staticGeometry = MorphIconCatalog.GetFrozenGeometry(_currentName);
        Unloaded += (_, _) => MorphAnimationDriver.Unregister(this);
    }

    private static Brush CreateDefaultBrush()
    {
        var b = new SolidColorBrush(Color.FromRgb(0xFF, 0xFF, 0xFF));
        b.Freeze();
        return b;
    }

    private static void OnIconSizeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is MorphIcon icon && e.NewValue is double sz && sz > 0)
        {
            icon.Width = sz;
            icon.Height = sz;
            if (Math.Abs(icon.StrokeThickness - 1.6) < 0.01 && sz <= 16.5)
            {
                icon.StrokeThickness = 1.45;
            }
            icon.InvalidateVisual();
        }
    }

    private static void OnIconNameChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not MorphIcon icon) return;
        string next = (e.NewValue as string) ?? "Sparkles";
        if (string.Equals(next, icon._currentName, StringComparison.OrdinalIgnoreCase)) return;

        string prev = icon._currentName;
        icon._currentName = next;

        if (!icon.IsLoaded || !icon.IsVisible || !TaoMotion.IsMotionEnabled)
        {
            icon._isMorphing = false;
            icon._activePlan = null;
            icon._staticGeometry = MorphIconCatalog.GetFrozenGeometry(next);
            MorphAnimationDriver.Unregister(icon);
            icon.InvalidateVisual();
            return;
        }

        icon._activePlan = MorphIconCatalog.GetOrCreatePlan(prev, next);
        icon._springPos = 0.0;
        icon._springVel = 0.0;
        icon._isMorphing = true;
        MorphAnimationDriver.Register(icon);
        icon.InvalidateVisual();
    }

    internal bool StepSpring(double dt)
    {
        if (!_isMorphing || _activePlan == null) return false;

        double k = Spring == MorphSpring.Snappy ? 380.0 : 170.0;
        double c = Spring == MorphSpring.Snappy ? 34.0 : 26.0;

        // Semi-implicit Euler integration (stable up to dt=0.033)
        double force = k * (1.0 - _springPos) - c * _springVel;
        _springVel += force * dt;
        _springPos += _springVel * dt;

        if (Math.Abs(1.0 - _springPos) < 0.0015 && Math.Abs(_springVel) < 0.003)
        {
            _springPos = 1.0;
            _springVel = 0.0;
            _isMorphing = false;
            _activePlan = null;
            _staticGeometry = MorphIconCatalog.GetFrozenGeometry(_currentName);
            InvalidateVisual();
            return false;
        }

        InvalidateVisual();
        return true;
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        double w = ActualWidth > 0 ? ActualWidth : IconSize;
        double h = ActualHeight > 0 ? ActualHeight : IconSize;
        double scale = Math.Min(w, h) / 24.0;
        if (scale <= 0.01) return;

        // Keep effective screen stroke >= 1.25 DIP for crispness on 1080p
        double canonicalStroke = Math.Max(StrokeThickness, 1.25 / scale);
        var pen = new Pen(Foreground, canonicalStroke)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        pen.Freeze();

        dc.PushTransform(new ScaleTransform(scale, scale));

        if (_isMorphing && _activePlan != null)
        {
            var geom = _activePlan.BuildInterpolatedGeometry(_springPos);
            dc.DrawGeometry(null, pen, geom);
        }
        else if (_staticGeometry != null)
        {
            dc.DrawGeometry(null, pen, _staticGeometry);
        }

        dc.Pop();
    }
}

/// <summary>
/// Global singleton CompositionTarget.Rendering driver for all active MorphIcons.
/// Unsubscribes automatically the instant zero icons are morphing -> 0.00% idle CPU.
/// </summary>
internal static class MorphAnimationDriver
{
    private static readonly HashSet<MorphIcon> Active = new();
    private static readonly List<MorphIcon> Scratch = new();
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static bool _hooked;
    private static double _lastSec;

    public static void Register(MorphIcon icon)
    {
        Active.Add(icon);
        if (!_hooked)
        {
            _hooked = true;
            _lastSec = Clock.Elapsed.TotalSeconds;
            CompositionTarget.Rendering += OnRenderTick;
        }
    }

    public static void Unregister(MorphIcon icon)
    {
        Active.Remove(icon);
        if (Active.Count == 0 && _hooked)
        {
            _hooked = false;
            CompositionTarget.Rendering -= OnRenderTick;
        }
    }

    private static void OnRenderTick(object? sender, EventArgs e)
    {
        double now = Clock.Elapsed.TotalSeconds;
        double dt = Math.Clamp(now - _lastSec, 0.001, 0.033);
        _lastSec = now;

        Scratch.Clear();
        Scratch.AddRange(Active);

        foreach (var icon in Scratch)
        {
            if (!icon.StepSpring(dt))
            {
                Active.Remove(icon);
            }
        }
        Scratch.Clear();

        if (Active.Count == 0 && _hooked)
        {
            _hooked = false;
            CompositionTarget.Rendering -= OnRenderTick;
        }
    }
}

/// <summary>
/// Precomputed N=32 arc-length resampled, Procrustes-aligned polar morphing plan between two vector icons.
/// </summary>
internal sealed class MorphPlan
{
    internal const int Samples = 32;

    private readonly PairStroke[] _pairs;

    private sealed class PairStroke
    {
        public required Point SrcCenter { get; init; }
        public required Point DstCenter { get; init; }
        public required double[] SrcR { get; init; }
        public required double[] SrcTheta { get; init; }
        public required double[] DstR { get; init; }
        public required double[] DstTheta { get; init; }
        public required double OptimalDeltaTheta { get; init; }
    }

    public MorphPlan(Point[][] srcStrokes, Point[][] dstStrokes)
    {
        int count = Math.Max(srcStrokes.Length, dstStrokes.Length);
        var sList = ExpandStrokes(srcStrokes, count);
        var dList = ExpandStrokes(dstStrokes, count);

        // Greedy nearest-centroid assignment so subpaths travel minimal distance
        bool[] used = new bool[count];
        _pairs = new PairStroke[count];

        for (int i = 0; i < count; i++)
        {
            Point sc = Centroid(sList[i]);
            int bestJ = 0;
            double bestDist = double.MaxValue;
            for (int j = 0; j < count; j++)
            {
                if (used[j]) continue;
                Point dc = Centroid(dList[j]);
                double d2 = (sc.X - dc.X) * (sc.X - dc.X) + (sc.Y - dc.Y) * (sc.Y - dc.Y);
                if (d2 < bestDist)
                {
                    bestDist = d2;
                    bestJ = j;
                }
            }
            used[bestJ] = true;
            _pairs[i] = BuildPair(sList[i], dList[bestJ]);
        }
    }

    public StreamGeometry BuildInterpolatedGeometry(double rawT)
    {
        // Allow gentle overshoot from Snappy spring while keeping radii non-negative
        double t = Math.Clamp(rawT, -0.08, 1.08);
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            foreach (var p in _pairs)
            {
                double cx = p.SrcCenter.X + (p.DstCenter.X - p.SrcCenter.X) * t;
                double cy = p.SrcCenter.Y + (p.DstCenter.Y - p.SrcCenter.Y) * t;
                double rot = p.OptimalDeltaTheta * t;

                for (int i = 0; i < Samples; i++)
                {
                    double r = Math.Max(0.0, p.SrcR[i] + (p.DstR[i] - p.SrcR[i]) * t);
                    double dTheta = WrapPi(p.DstTheta[i] - (p.SrcTheta[i] + p.OptimalDeltaTheta));
                    double theta = p.SrcTheta[i] + rot + dTheta * t;

                    var pt = new Point(cx + r * Math.Cos(theta), cy + r * Math.Sin(theta));
                    if (i == 0) ctx.BeginFigure(pt, isFilled: false, isClosed: false);
                    else ctx.LineTo(pt, isStroked: true, isSmoothJoin: true);
                }
            }
        }
        return g;
    }

    private static Point[][] ExpandStrokes(Point[][] strokes, int targetCount)
    {
        if (strokes.Length == 0)
        {
            var pt = new Point(12, 12);
            var dot = Enumerable.Repeat(pt, Samples).ToArray();
            return Enumerable.Range(0, targetCount).Select(_ => dot).ToArray();
        }
        if (strokes.Length == targetCount) return strokes;

        // Cell-division surjective duplication of strokes
        var result = new List<Point[]>(targetCount);
        for (int i = 0; i < targetCount; i++)
        {
            result.Add(strokes[i % strokes.Length]);
        }
        return result.ToArray();
    }

    private static PairStroke BuildPair(Point[] src, Point[] dst)
    {
        Point sc = Centroid(src);
        Point dc = Centroid(dst);

        // Check whether reversing dst gives better 2D Procrustes correlation
        double fwdDot = ProcrustesScore(src, sc, dst, dc, reverseDst: false);
        double revDot = ProcrustesScore(src, sc, dst, dc, reverseDst: true);
        Point[] alignedDst = revDot > fwdDot ? dst.Reverse().ToArray() : dst;

        // Closed-form 2D Procrustes optimal rotation θ* = atan2(Σ(x_s y_d - y_s x_d), Σ(x_s x_d + y_s y_d))
        double num = 0, den = 0;
        for (int i = 0; i < Samples; i++)
        {
            double xs = src[i].X - sc.X, ys = src[i].Y - sc.Y;
            double xd = alignedDst[i].X - dc.X, yd = alignedDst[i].Y - dc.Y;
            num += xs * yd - ys * xd;
            den += xs * xd + ys * yd;
        }
        double optTheta = (Math.Abs(num) < 1e-6 && Math.Abs(den) < 1e-6) ? 0.0 : Math.Atan2(num, den);

        var sr = new double[Samples];
        var st = new double[Samples];
        var dr = new double[Samples];
        var dt = new double[Samples];
        for (int i = 0; i < Samples; i++)
        {
            double xs = src[i].X - sc.X, ys = src[i].Y - sc.Y;
            sr[i] = double.Hypot(xs, ys);
            st[i] = Math.Atan2(ys, xs);

            double xd = alignedDst[i].X - dc.X, yd = alignedDst[i].Y - dc.Y;
            dr[i] = double.Hypot(xd, yd);
            dt[i] = Math.Atan2(yd, xd);
        }

        return new PairStroke
        {
            SrcCenter = sc,
            DstCenter = dc,
            SrcR = sr,
            SrcTheta = st,
            DstR = dr,
            DstTheta = dt,
            OptimalDeltaTheta = optTheta
        };
    }

    private static double ProcrustesScore(Point[] src, Point sc, Point[] dst, Point dc, bool reverseDst)
    {
        double num = 0, den = 0;
        for (int i = 0; i < Samples; i++)
        {
            int j = reverseDst ? (Samples - 1 - i) : i;
            double xs = src[i].X - sc.X, ys = src[i].Y - sc.Y;
            double xd = dst[j].X - dc.X, yd = dst[j].Y - dc.Y;
            num += xs * yd - ys * xd;
            den += xs * xd + ys * yd;
        }
        return double.Hypot(num, den);
    }

    private static Point Centroid(Point[] pts)
    {
        double sx = 0, sy = 0;
        for (int i = 0; i < pts.Length; i++) { sx += pts[i].X; sy += pts[i].Y; }
        return new Point(sx / pts.Length, sy / pts.Length);
    }

    private static double WrapPi(double a)
    {
        while (a > Math.PI) a -= 2.0 * Math.PI;
        while (a < -Math.PI) a += 2.0 * Math.PI;
        return a;
    }
}

/// <summary>
/// Complete Lucide-grade 24x24 canonical stroke catalog (zero emojis across TaoView!) with cached frozen geometries and MorphPlans.
/// </summary>
public static class MorphIconCatalog
{
    private static readonly ConcurrentDictionary<string, Point[][]> ResampledCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, StreamGeometry> FrozenGeomCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, MorphPlan> PlanCache = new(StringComparer.OrdinalIgnoreCase);

    public static StreamGeometry GetFrozenGeometry(string iconName)
    {
        return FrozenGeomCache.GetOrAdd(iconName, name =>
        {
            var strokes = GetResampledStrokes(name);
            var g = new StreamGeometry();
            using (var ctx = g.Open())
            {
                foreach (var pts in strokes)
                {
                    if (pts.Length == 0) continue;
                    ctx.BeginFigure(pts[0], isFilled: false, isClosed: false);
                    for (int i = 1; i < pts.Length; i++)
                    {
                        ctx.LineTo(pts[i], isStroked: true, isSmoothJoin: true);
                    }
                }
            }
            g.Freeze();
            return g;
        });
    }

    internal static MorphPlan GetOrCreatePlan(string from, string to)
    {
        string key = $"{from}->{to}";
        return PlanCache.GetOrAdd(key, _ => new MorphPlan(GetResampledStrokes(from), GetResampledStrokes(to)));
    }

    private static Point[][] GetResampledStrokes(string iconName)
    {
        return ResampledCache.GetOrAdd(iconName, name =>
        {
            var raw = BuildRawStrokes(name);
            var resampled = new Point[raw.Count][];
            for (int i = 0; i < raw.Count; i++)
            {
                resampled[i] = ResamplePolyline(raw[i], MorphPlan.Samples);
            }
            return resampled;
        });
    }

    private static Point[] ResamplePolyline(IReadOnlyList<Point> pts, int count)
    {
        if (pts.Count == 0) return Enumerable.Repeat(new Point(12, 12), count).ToArray();
        if (pts.Count == 1) return Enumerable.Repeat(pts[0], count).ToArray();

        var cumLen = new double[pts.Count];
        double total = 0;
        for (int i = 1; i < pts.Count; i++)
        {
            total += double.Hypot(pts[i].X - pts[i - 1].X, pts[i].Y - pts[i - 1].Y);
            cumLen[i] = total;
        }

        if (total < 1e-6) return Enumerable.Repeat(pts[0], count).ToArray();

        var output = new Point[count];
        int seg = 0;
        for (int i = 0; i < count; i++)
        {
            double target = total * i / (count - 1);
            while (seg < pts.Count - 2 && cumLen[seg + 1] < target) seg++;
            double segLen = cumLen[seg + 1] - cumLen[seg];
            double frac = segLen > 1e-6 ? (target - cumLen[seg]) / segLen : 0.0;
            output[i] = new Point(
                pts[seg].X + (pts[seg + 1].X - pts[seg].X) * frac,
                pts[seg].Y + (pts[seg + 1].Y - pts[seg].Y) * frac);
        }
        return output;
    }

    private static List<Point> Circle(double cx, double cy, double r, int steps = 28, double startDeg = 0, double sweepDeg = 360)
    {
        var pts = new List<Point>(steps + 1);
        for (int i = 0; i <= steps; i++)
        {
            double rad = (startDeg + sweepDeg * i / steps) * Math.PI / 180.0;
            pts.Add(new Point(cx + r * Math.Cos(rad), cy + r * Math.Sin(rad)));
        }
        return pts;
    }

    private static List<Point> RoundedRect(double x, double y, double w, double h, double r)
    {
        r = Math.Min(r, Math.Min(w, h) * 0.5);
        var pts = new List<Point>();
        pts.AddRange(Circle(x + w - r, y + r, r, 5, -90, 90));
        pts.AddRange(Circle(x + w - r, y + h - r, r, 5, 0, 90));
        pts.AddRange(Circle(x + r, y + h - r, r, 5, 90, 90));
        pts.AddRange(Circle(x + r, y + r, r, 5, 180, 90));
        pts.Add(pts[0]);
        return pts;
    }

    private static List<Point> Line(double x1, double y1, double x2, double y2) => new() { new(x1, y1), new(x2, y2) };
    private static List<Point> Poly(params (double x, double y)[] p) => p.Select(t => new Point(t.x, t.y)).ToList();

    private static List<List<Point>> BuildRawStrokes(string name) => name.ToLowerInvariant() switch
    {
        // ===== 1. Volume2 / Volume1 / VolumeX =====
        "volume2" => new()
        {
            Poly((3, 9.5), (7, 9.5), (11, 5.5), (11, 18.5), (7, 14.5), (3, 14.5), (3, 9.5)),
            Circle(13.2, 12, 3.2, 12, -52, 104),
            Circle(14.0, 12, 6.2, 14, -55, 110)
        },
        "volume1" => new()
        {
            Poly((3, 9.5), (7, 9.5), (11, 5.5), (11, 18.5), (7, 14.5), (3, 14.5), (3, 9.5)),
            Circle(13.2, 12, 3.4, 12, -52, 104)
        },
        "volumex" => new()
        {
            Poly((3, 9.5), (7, 9.5), (11, 5.5), (11, 18.5), (7, 14.5), (3, 14.5), (3, 9.5)),
            Line(15, 9.2, 20.6, 14.8),
            Line(20.6, 9.2, 15, 14.8)
        },

        // ===== 2. Eye / EyeOff =====
        "eye" => new()
        {
            Poly((2, 12), (5, 7.8), (9, 6), (12, 5.6), (15, 6), (19, 7.8), (22, 12), (19, 16.2), (15, 18), (12, 18.4), (9, 18), (5, 16.2), (2, 12)),
            Circle(12, 12, 2.8)
        },
        "eyeoff" => new()
        {
            Poly((2.5, 12), (6, 8.2), (12, 6.4), (18, 8.2), (21.5, 12), (18, 15.8), (12, 17.6), (6, 15.8), (2.5, 12)),
            Line(3.2, 3.2, 20.8, 20.8)
        },

        // ===== 3. ChevronUp / X (Dock Tray viewer) =====
        "chevronup" => new() { Poly((5.5, 15), (12, 8.5), (18.5, 15)) },
        "chevrondown" => new() { Poly((5.5, 9), (12, 15.5), (18.5, 9)) },
        "chevronleft" => new() { Poly((15, 5.5), (8.5, 12), (15, 18.5)) },
        "chevronright" => new() { Poly((9, 5.5), (15.5, 12), (9, 18.5)) },
        "x" => new() { Line(6, 6, 18, 18), Line(18, 6, 6, 18) },

        // ===== 4. Weather Morphs: Sun / CloudSun / Cloud / CloudRain / Snowflake =====
        "sun" => new()
        {
            Circle(12, 12, 4.2),
            Line(12, 2.5, 12, 4.8),
            Line(12, 19.2, 12, 21.5),
            Line(2.5, 12, 4.8, 12),
            Line(19.2, 12, 21.5, 12),
            Line(5.3, 5.3, 7.0, 7.0),
            Line(17.0, 17.0, 18.7, 18.7),
            Line(18.7, 5.3, 17.0, 7.0),
            Line(7.0, 17.0, 5.3, 18.7)
        },
        "cloudsun" => new()
        {
            Circle(15.5, 8.5, 3.0, 16, -150, 220),
            Poly((6, 19), (17.5, 19), (19.6, 18.1), (20.4, 16), (19.4, 13.8), (17.2, 13), (16.4, 10.6), (13.6, 9.4), (10.6, 10.2), (9.2, 12.6), (6.4, 13), (4.6, 14.8), (4.6, 17.4), (6, 19))
        },
        "cloud" => new()
        {
            Poly((6.5, 18.5), (17.5, 18.5), (20, 17.3), (20.8, 14.8), (19.6, 12.4), (17.2, 11.4), (16, 8.2), (12.6, 6.8), (9.2, 7.8), (7.6, 10.6), (4.8, 11.6), (3.6, 14.2), (4.5, 17.2), (6.5, 18.5))
        },
        "cloudrain" => new()
        {
            Poly((6.2, 15.5), (17.5, 15.5), (19.8, 14.4), (20.5, 12.2), (19.3, 10), (17, 9.2), (15.8, 6.4), (12.5, 5.2), (9.2, 6.2), (7.8, 8.8), (5.0, 9.6), (3.8, 11.8), (4.5, 14.4), (6.2, 15.5)),
            Line(8.5, 18.2, 7.5, 21.2),
            Line(12.5, 18.2, 11.5, 21.2),
            Line(16.5, 18.2, 15.5, 21.2)
        },
        "snowflake" => new()
        {
            Line(12, 3, 12, 21),
            Line(4.2, 7.5, 19.8, 16.5),
            Line(19.8, 7.5, 4.2, 16.5),
            Circle(12, 12, 2.5)
        },

        // ===== 5. PenLine / Check (Notes save) =====
        "penline" => new()
        {
            Poly((12, 20), (21, 20)),
            Poly((16.5, 3.8), (20.2, 7.5), (8.2, 19.5), (3.8, 20.2), (4.5, 15.8), (16.5, 3.8))
        },
        "check" => new()
        {
            Poly((4.5, 12.8), (9.8, 18.0), (19.8, 6.5))
        },

        // ===== 6. Play / Pause (Wallpaper) =====
        "play" => new()
        {
            Poly((6.5, 4.8), (19.5, 12), (6.5, 19.2), (6.5, 4.8))
        },
        "pause" => new()
        {
            RoundedRect(6, 5, 4, 14, 1.2),
            RoundedRect(14, 5, 4, 14, 1.2)
        },

        // ===== Core UI Lucide Icons =====
        "windowsstart" => new()
        {
            RoundedRect(3.2, 3.2, 7.6, 7.6, 1.8),
            RoundedRect(13.2, 3.2, 7.6, 7.6, 1.8),
            RoundedRect(3.2, 13.2, 7.6, 7.6, 1.8),
            RoundedRect(13.2, 13.2, 7.6, 7.6, 1.8)
        },
        "slidershorizontal" => new()
        {
            Line(3.5, 6, 10, 6), Line(14, 6, 20.5, 6), Line(12, 3.8, 12, 8.2),
            Line(3.5, 12, 7, 12), Line(11, 12, 20.5, 12), Line(9, 9.8, 9, 14.2),
            Line(3.5, 18, 14, 18), Line(18, 18, 20.5, 18), Line(16, 15.8, 16, 20.2)
        },
        "layoutgrid" => new()
        {
            RoundedRect(3.5, 3.5, 7, 7, 1.6),
            RoundedRect(13.5, 3.5, 7, 7, 1.6),
            RoundedRect(3.5, 13.5, 7, 7, 1.6),
            RoundedRect(13.5, 13.5, 7, 7, 1.6)
        },
        "sparkles" => new()
        {
            Poly((12, 3), (14, 9.8), (21, 12), (14, 14.2), (12, 21), (10, 14.2), (3, 12), (10, 9.8), (12, 3)),
            Line(18.5, 3.5, 18.5, 6.5),
            Line(17, 5, 20, 5)
        },
        "mappin" => new()
        {
            Poly((12, 21), (6.4, 14.2), (5.5, 10.2), (7.4, 6.2), (12, 4.5), (16.6, 6.2), (18.5, 10.2), (17.6, 14.2), (12, 21)),
            Circle(12, 10.2, 2.3)
        },
        "gauge" => new()
        {
            Circle(12, 13.5, 8.5, 18, 195, 150),
            Line(12, 13.5, 16.5, 8.8),
            Circle(12, 13.5, 1.5)
        },
        "cpu" => new()
        {
            RoundedRect(6, 6, 12, 12, 2),
            RoundedRect(9.5, 9.5, 5, 5, 0.8),
            Line(9, 2.5, 9, 6), Line(15, 2.5, 15, 6),
            Line(9, 18, 9, 21.5), Line(15, 18, 15, 21.5),
            Line(2.5, 9, 6, 9), Line(2.5, 15, 6, 15),
            Line(18, 9, 21.5, 9), Line(18, 15, 21.5, 15)
        },
        "search" => new()
        {
            Circle(10.8, 10.8, 6.8),
            Line(15.8, 15.8, 20.8, 20.8)
        },
        "refreshcw" => new()
        {
            Circle(12, 12, 7.5, 18, -30, 290),
            Poly((19.5, 5.2), (19.5, 9.8), (15.0, 9.8))
        },
        "folder" => new()
        {
            Poly((3, 7), (3, 18.5), (4.5, 20), (19.5, 20), (21, 18.5), (21, 9.5), (19.5, 8), (11.5, 8), (9.5, 5.5), (4.5, 5.5), (3, 7))
        },
        "image" => new()
        {
            RoundedRect(3.2, 4.2, 17.6, 15.6, 2.5),
            Circle(8.5, 9.2, 1.6),
            Poly((4.5, 18), (9.8, 12.6), (13.5, 16.2), (16.2, 13.4), (20, 17.5))
        },
        "externallink" => new()
        {
            Poly((15, 4), (20, 4), (20, 9)),
            Line(11, 13, 20, 4),
            Poly((18, 13.5), (18, 19.5), (4.5, 19.5), (4.5, 6), (10.5, 6))
        },
        "power" => new()
        {
            Line(12, 3, 12, 11.5),
            Circle(12, 12.8, 7.5, 20, -52, 284)
        },
        "monitor" => new()
        {
            RoundedRect(2.8, 4, 18.4, 12.5, 2),
            Line(8.2, 20, 15.8, 20),
            Line(12, 16.5, 12, 20)
        },
        "trash2" => new()
        {
            Line(3.5, 6, 20.5, 6),
            Poly((8.5, 6), (9.2, 3.5), (14.8, 3.5), (15.5, 6)),
            Poly((5.5, 6), (6.5, 19.8), (17.5, 19.8), (18.5, 6)),
            Line(10, 10, 10, 16),
            Line(14, 10, 14, 16)
        },
        "layers" => new()
        {
            Poly((12, 3.5), (21, 8.2), (12, 13), (3, 8.2), (12, 3.5)),
            Poly((3, 12.5), (12, 17.2), (21, 12.5)),
            Poly((3, 16.5), (12, 21.2), (21, 16.5))
        },
        "plus" => new()
        {
            Line(12, 5, 12, 19),
            Line(5, 12, 19, 12)
        },
        "calendar" => new()
        {
            RoundedRect(3.5, 5, 17, 15.5, 2.2),
            Line(8, 3, 8, 6.8),
            Line(16, 3, 16, 6.8),
            Line(3.5, 10, 20.5, 10)
        },
        "arrowupright" => new()
        {
            Line(7, 17, 17, 7),
            Poly((9, 7), (17, 7), (17, 15))
        },
        "keyboard" => new()
        {
            RoundedRect(2.5, 5.5, 19, 13, 2.2),
            Line(6.2, 9.5, 7.6, 9.5),
            Line(10.2, 9.5, 11.6, 9.5),
            Line(14.2, 9.5, 15.6, 9.5),
            Line(17.6, 9.5, 18.2, 9.5),
            Line(6.2, 12.8, 7.6, 12.8),
            Line(10.2, 12.8, 11.6, 12.8),
            Line(14.2, 12.8, 17.8, 12.8),
            Line(7.5, 15.8, 16.5, 15.8)
        },
        "menu" => new()
        {
            Line(4, 6.5, 20, 6.5),
            Line(4, 12, 20, 12),
            Line(4, 17.5, 20, 17.5)
        },
        "key" => new()
        {
            Circle(8, 15.5, 4.2),
            Line(11.1, 12.4, 20, 4.5),
            Line(17.2, 7.0, 19.6, 9.4),
            Line(14.6, 9.3, 16.8, 11.5)
        },
        // ===== v2.3 Everyday DIY Magic Widget Lucide Icons (13 icons) =====
        "clock" => new()
        {
            Circle(12, 12, 8.8),
            Poly((12, 7), (12, 12), (15.8, 14))
        },
        "timer" => new()
        {
            Line(10, 2.8, 14, 2.8),
            Line(12, 13.5, 15.2, 10.3),
            Circle(12, 13.5, 7.6)
        },
        "flame" => new()
        {
            Poly((12, 2.6), (14.6, 6.2), (16.5, 8.8), (18.4, 11.8), (18.6, 15.2), (16.8, 18.8), (13.6, 20.8), (10.4, 20.8), (7.2, 18.8), (5.4, 15.2), (5.8, 11.6), (8.0, 9.2), (9.4, 11.0), (9.8, 7.2), (12, 2.6))
        },
        "droplet" => new()
        {
            Poly((12, 3.0), (16.6, 9.2), (18.4, 13.2), (18.2, 16.4), (16.4, 19.2), (13.6, 20.6), (10.4, 20.6), (7.6, 19.2), (5.8, 16.4), (5.6, 13.2), (7.4, 9.2), (12, 3.0))
        },
        "heart" => new()
        {
            Poly((12, 20.4), (5.2, 14.2), (3.4, 10.8), (3.6, 7.4), (5.8, 4.8), (8.8, 4.5), (12, 7.0), (15.2, 4.5), (18.2, 4.8), (20.4, 7.4), (20.6, 10.8), (18.8, 14.2), (12, 20.4))
        },
        "star" => new()
        {
            Poly((12, 3.0), (14.7, 8.6), (20.9, 9.5), (16.4, 13.8), (17.5, 20.0), (12, 17.0), (6.5, 20.0), (7.6, 13.8), (3.1, 9.5), (9.3, 8.6), (12, 3.0))
        },
        "bell" => new()
        {
            Poly((6.0, 16.8), (6.0, 10.2), (7.6, 6.2), (12, 4.2), (16.4, 6.2), (18.0, 10.2), (18.0, 16.8), (20.0, 18.2), (4.0, 18.2), (6.0, 16.8)),
            Poly((10.0, 20.2), (12, 21.4), (14.0, 20.2))
        },
        "trendingup" => new()
        {
            Poly((3.2, 16.8), (9.2, 10.8), (13.4, 15.0), (20.8, 7.6)),
            Poly((15.4, 7.6), (20.8, 7.6), (20.8, 13.0))
        },
        "trendingdown" => new()
        {
            Poly((3.2, 7.6), (9.2, 13.6), (13.4, 9.4), (20.8, 16.8)),
            Poly((15.4, 16.8), (20.8, 16.8), (20.8, 11.4))
        },
        "coins" => new()
        {
            Circle(9.0, 9.5, 5.5),
            Circle(15.2, 14.5, 5.5, 20, -65, 250)
        },
        "copy" => new()
        {
            RoundedRect(9, 9, 11.5, 11.5, 2),
            Poly((6, 15), (4.5, 15), (3.5, 14), (3.5, 4.5), (4.5, 3.5), (14, 3.5), (15, 4.5), (15, 6))
        },
        "rotateccw" => new()
        {
            Circle(12, 12.2, 7.5, 20, -155, 295),
            Poly((4.5, 5.2), (4.5, 9.8), (9.1, 9.8))
        },
        "listtodo" => new()
        {
            RoundedRect(3.2, 4.5, 5.2, 5.2, 1.2),
            Line(11.2, 7.1, 20.8, 7.1),
            Line(3.5, 15.0, 5.2, 16.8),
            Line(5.2, 16.8, 8.6, 13.4),
            Line(11.2, 15.2, 20.8, 15.2)
        },
        "rss" => new()
        {
            Circle(6.2, 17.8, 1.4),
            Circle(5.0, 19.0, 7.8, 14, -90, 90),
            Circle(5.0, 19.0, 14.2, 18, -90, 90)
        },
        "globe" => new()
        {
            Circle(12, 12, 9.0),
            Line(3.0, 12, 21.0, 12),
            Poly((12, 3.0), (14.8, 6.4), (15.6, 12), (14.8, 17.6), (12, 21.0), (9.2, 17.6), (8.4, 12), (9.2, 6.4), (12, 3.0))
        },
        "newspaper" => new()
        {
            RoundedRect(3.5, 4.5, 13.5, 15.5, 1.8),
            Poly((17.0, 8.5), (20.2, 8.5), (20.2, 18.2), (19.0, 20.0), (17.0, 20.0)),
            Line(6.8, 8.8, 13.8, 8.8),
            Line(6.8, 12.5, 13.8, 12.5),
            Line(6.8, 16.2, 11.4, 16.2)
        },
        // ===== v2.4 TopBar Network / Bluetooth / Quick Panel / Notifications Icons =====
        "wifi" => new()
        {
            Circle(12, 18.6, 12.6, 16, -135, 90),
            Circle(12, 18.6, 8.4, 14, -135, 90),
            Circle(12, 18.6, 4.4, 12, -135, 90),
            Circle(12, 18.8, 1.0, 10, 0, 360)
        },
        "wifioff" => new()
        {
            Circle(12, 18.6, 12.6, 14, -135, 90),
            Circle(12, 18.6, 8.4, 12, -135, 90),
            Circle(12, 18.8, 1.0, 10, 0, 360),
            Line(3.2, 3.2, 20.8, 20.8)
        },
        "ethernet" => new()
        {
            // Upper centered Globe (地球)
            Circle(12.0, 9.0, 6.2),
            Line(5.8, 9.0, 18.2, 9.0),
            Poly((12.0, 2.8), (14.1, 5.6), (14.6, 9.0), (14.1, 12.4), (12.0, 15.2), (9.9, 12.4), (9.4, 9.0), (9.9, 5.6), (12.0, 2.8)),
            // Bottom wired LAN drop stem + RJ45 connector node + horizontal cable (网线)
            Line(12.0, 15.2, 12.0, 17.6),
            RoundedRect(9.8, 17.6, 4.4, 3.6, 1.0),
            Line(3.2, 19.4, 9.8, 19.4),
            Line(14.2, 19.4, 20.8, 19.4)
        },
        "bluetooth" => new()
        {
            Poly((6.5, 7.2), (17.5, 16.8), (12.0, 21.4), (12.0, 2.6), (17.5, 7.2), (6.5, 16.8))
        },
        "controlcenter" => new()
        {
            RoundedRect(3.0, 4.2, 18.0, 6.2, 3.1),
            Circle(6.4, 7.3, 1.4),
            RoundedRect(3.0, 13.6, 18.0, 6.2, 3.1),
            Circle(17.6, 16.7, 1.4)
        },
        "scissors" => new()
        {
            Circle(6.5, 6.8, 2.6),
            Circle(6.5, 17.2, 2.6),
            Line(8.6, 8.5, 20.2, 18.2),
            Line(8.6, 15.5, 20.2, 5.8)
        },
        "lock" => new()
        {
            RoundedRect(4.5, 10.6, 15.0, 9.8, 2.2),
            Circle(12.0, 10.6, 4.2, 14, 180, 180)
        },
        "headphones" => new()
        {
            Circle(12.0, 13.4, 8.2, 18, 180, 180),
            RoundedRect(3.2, 13.0, 3.6, 6.6, 1.5),
            RoundedRect(17.2, 13.0, 3.6, 6.6, 1.5)
        },
        "mouse" => new()
        {
            RoundedRect(6.5, 3.2, 11.0, 17.6, 5.2),
            Line(12.0, 6.8, 12.0, 10.2)
        },
        "smartphone" => new()
        {
            RoundedRect(6.2, 2.8, 11.6, 18.4, 2.2),
            Line(10.5, 18.0, 13.5, 18.0)
        },
        "gamepad" => new()
        {
            RoundedRect(2.8, 6.8, 18.4, 10.6, 4.2),
            Line(7.5, 10.2, 7.5, 14.0),
            Line(5.6, 12.1, 9.4, 12.1),
            Circle(15.2, 10.8, 0.9),
            Circle(17.4, 13.2, 0.9)
        },
        "moon" => new()
        {
            Poly((18.5, 14.2), (16.2, 15.0), (13.6, 14.6), (11.2, 13.0), (9.8, 10.6), (9.4, 7.8), (10.2, 5.2), (7.6, 6.2), (5.5, 8.4), (4.6, 11.4), (5.0, 14.6), (6.8, 17.4), (9.6, 19.2), (12.8, 19.6), (16.0, 18.6), (18.5, 16.4), (18.5, 14.2))
        },
        // ===== v2.5 Magic Panel TopBar Media & Dock Icons =====
        "music" => new()
        {
            Poly((9.5, 17.5), (9.5, 5.2), (20.0, 3.6), (20.0, 15.5)),
            Circle(6.8, 17.5, 2.7),
            Circle(17.3, 15.5, 2.7)
        },
        "skipback" => new()
        {
            Line(5.5, 5.5, 5.5, 18.5),
            Poly((18.5, 5.8), (9.5, 12.0), (18.5, 18.2), (18.5, 5.8))
        },
        "skipforward" => new()
        {
            Poly((5.5, 5.8), (14.5, 12.0), (5.5, 18.2), (5.5, 5.8)),
            Line(18.5, 5.5, 18.5, 18.5)
        },
        "disc" => new()
        {
            Circle(12.0, 12.0, 8.8),
            Circle(12.0, 12.0, 2.6)
        },
        // ===== v2.6 QuickNotes Expanded Preview Icons =====
        "maximize2" => new()
        {
            Poly((15, 3), (21, 3), (21, 9)),
            Line(14, 10, 21, 3),
            Poly((9, 21), (3, 21), (3, 15)),
            Line(10, 14, 3, 21)
        },
        "minimize2" => new()
        {
            Poly((4, 14), (10, 14), (10, 20)),
            Line(3, 21, 10, 14),
            Poly((20, 10), (14, 10), (14, 4)),
            Line(21, 3, 14, 10)
        },
        "package" => new()
        {
            Poly((12, 3), (20.5, 7.5), (20.5, 16.5), (12, 21), (3.5, 16.5), (3.5, 7.5), (12, 3)),
            Poly((3.5, 7.5), (12, 12), (20.5, 7.5)),
            Line(12, 12, 12, 21),
            Line(7.7, 5.2, 16.2, 9.8)
        },
        "pin" => new()
        {
            Line(12, 16.5, 12, 21.5),
            Poly((5.2, 16.5), (18.8, 16.5), (16.6, 11.2), (16.6, 5.2), (18.4, 3.4), (5.6, 3.4), (7.4, 5.2), (7.4, 11.2), (5.2, 16.5))
        },
        "panelleft" => new()
        {
            RoundedRect(3.2, 4.0, 17.6, 16.0, 2.2),
            Line(9.2, 4.0, 9.2, 20.0)
        },
        _ => new()
        {
            Circle(12, 12, 7.5)
        }
    };
}
