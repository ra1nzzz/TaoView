using System.Collections.Concurrent;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TaoView.Models;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;
using VerticalAlignment = System.Windows.VerticalAlignment;

namespace TaoView.Controls.Magic;

/// <summary>
/// Authentic brand icon renderer for AI Agent CLIs (agy / codex / claude / gemini / kimi / auto).
/// Loads official high-res transparent brand PNGs from Assets/agents/*.png (and Assets/branding/taoview-logo.png for Auto)
/// with HighQuality scaling and frozen static caching; falls back cleanly to frozen vector geometry only if missing.
/// </summary>
public sealed class AgentBrandIcon : FrameworkElement
{
    public static readonly DependencyProperty ProviderProperty =
        DependencyProperty.Register(nameof(Provider), typeof(MagicProvider), typeof(AgentBrandIcon),
            new FrameworkPropertyMetadata(MagicProvider.Auto, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IconSizeProperty =
        DependencyProperty.Register(nameof(IconSize), typeof(double), typeof(AgentBrandIcon),
            new FrameworkPropertyMetadata(15.0, OnIconSizeChanged));

    public MagicProvider Provider
    {
        get => (MagicProvider)GetValue(ProviderProperty);
        set => SetValue(ProviderProperty, value);
    }

    public double IconSize
    {
        get => (double)GetValue(IconSizeProperty);
        set => SetValue(IconSizeProperty, value);
    }

    // Frozen static brand PNG cache + vector fallback artwork (0 allocations during render)
    private static readonly ConcurrentDictionary<MagicProvider, BitmapImage?> BrandBitmaps = new();
    private static readonly DrawingGroup AgyDrawing = BuildAgyDrawing();
    private static readonly DrawingGroup CodexDrawing = BuildCodexDrawing();
    private static readonly DrawingGroup StepCodeDrawing = BuildStepCodeDrawing();
    private static readonly DrawingGroup ClaudeDrawing = BuildClaudeDrawing();
    private static readonly DrawingGroup GeminiDrawing = BuildGeminiDrawing();
    private static readonly DrawingGroup KimiDrawing = BuildKimiDrawing();
    private static readonly DrawingGroup AutoFallbackDrawing = BuildAutoFallbackDrawing();

    public AgentBrandIcon()
    {
        Width = 15;
        Height = 15;
        IsHitTestVisible = false;
        VerticalAlignment = VerticalAlignment.Center;
        base.HorizontalAlignment = HorizontalAlignment.Center;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
    }

    private static void OnIconSizeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is AgentBrandIcon icon && e.NewValue is double sz && sz > 0)
        {
            icon.Width = sz;
            icon.Height = sz;
            icon.InvalidateVisual();
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double w = ActualWidth > 0 ? ActualWidth : IconSize;
        double h = ActualHeight > 0 ? ActualHeight : IconSize;
        double sz = Math.Min(w, h);
        if (sz <= 1) return;

        var bmp = GetBrandBitmap(Provider);
        if (bmp != null)
        {
            dc.DrawImage(bmp, new Rect((w - sz) * 0.5, (h - sz) * 0.5, sz, sz));
            return;
        }

        double scale = sz / 24.0;
        dc.PushTransform(new TranslateTransform((w - sz) * 0.5, (h - sz) * 0.5));
        dc.PushTransform(new ScaleTransform(scale, scale));

        var drawing = Provider switch
        {
            MagicProvider.Agy => AgyDrawing,
            MagicProvider.Codex => CodexDrawing,
            MagicProvider.StepCode => StepCodeDrawing,
            MagicProvider.Claude => ClaudeDrawing,
            MagicProvider.Gemini => GeminiDrawing,
            MagicProvider.Kimi => KimiDrawing,
            _ => AutoFallbackDrawing
        };
        dc.DrawDrawing(drawing);

        dc.Pop();
        dc.Pop();
    }

    private static BitmapImage? GetBrandBitmap(MagicProvider provider) => BrandBitmaps.GetOrAdd(provider, static p =>
    {
        string? relSubdir = p == MagicProvider.Auto ? "branding" : "agents";
        string? fileName = p switch
        {
            MagicProvider.Auto => "taoview-logo.png",
            MagicProvider.Agy => "agy.png",
            MagicProvider.Codex => "codex.png",
            MagicProvider.Claude => "claude.png",
            MagicProvider.Gemini => "gemini.png",
            MagicProvider.Kimi => "kimi.png",
            _ => null
        };
        if (fileName == null) return null;

        try
        {
            string diskPath = Path.Combine(AppContext.BaseDirectory, "Assets", relSubdir, fileName);
            Uri? src = File.Exists(diskPath)
                ? new Uri(diskPath, UriKind.Absolute)
                : (p == MagicProvider.Auto ? new Uri("pack://application:,,,/Assets/branding/taoview-logo.png", UriKind.Absolute) : null);
            if (src == null) return null;

            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 64;
            bmp.UriSource = src;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    });

    // 1. Google Antigravity (agy): Iconic 4-color soaring A-arch ribbon
    private static DrawingGroup BuildAgyDrawing()
    {
        var g = new DrawingGroup();
        var arch = Geometry.Parse("M 4.1 19.8 C 6.2 13.6 9.1 3.4 12.0 3.4 C 14.9 3.4 17.8 13.6 19.9 19.8 C 20.2 20.6 19.4 21.1 18.6 20.6 C 16.5 19.2 14.6 15.6 12.0 15.6 C 9.4 15.6 7.5 19.2 5.4 20.6 C 4.6 21.1 3.8 20.6 4.1 19.8 Z");
        arch.Freeze();

        g.ClipGeometry = arch;

        // Base Google Blue-to-Green diagonal foundation
        var baseGrad = new LinearGradientBrush
        {
            StartPoint = new Point(0.1, 0.1),
            EndPoint = new Point(0.9, 0.9)
        };
        baseGrad.GradientStops.Add(new GradientStop(Color.FromRgb(0x42, 0x85, 0xF4), 0.0));  // Google Blue
        baseGrad.GradientStops.Add(new GradientStop(Color.FromRgb(0x34, 0xA8, 0x53), 0.45)); // Google Green
        baseGrad.GradientStops.Add(new GradientStop(Color.FromRgb(0xFB, 0xBC, 0x05), 0.78)); // Google Yellow
        baseGrad.GradientStops.Add(new GradientStop(Color.FromRgb(0xEA, 0x43, 0x35), 1.0));  // Google Red
        baseGrad.Freeze();
        g.Children.Add(new GeometryDrawing(baseGrad, null, arch));

        // Upper-left luminous Google Blue sweep
        var blueBlob = new RadialGradientBrush(
            Color.FromArgb(0xFF, 0x42, 0x85, 0xF4),
            Color.FromArgb(0x00, 0x42, 0x85, 0xF4))
        {
            Center = new Point(0.28, 0.28),
            GradientOrigin = new Point(0.28, 0.28),
            RadiusX = 0.55,
            RadiusY = 0.55
        };
        blueBlob.Freeze();
        g.Children.Add(new GeometryDrawing(blueBlob, null, new RectangleGeometry(new Rect(0, 0, 24, 24))));

        // Peak-to-right Google Red/Coral glow
        var redBlob = new RadialGradientBrush(
            Color.FromArgb(0xF5, 0xEA, 0x43, 0x35),
            Color.FromArgb(0x00, 0xEA, 0x43, 0x35))
        {
            Center = new Point(0.68, 0.34),
            GradientOrigin = new Point(0.68, 0.34),
            RadiusX = 0.46,
            RadiusY = 0.46
        };
        redBlob.Freeze();
        g.Children.Add(new GeometryDrawing(redBlob, null, new RectangleGeometry(new Rect(0, 0, 24, 24))));

        // Lower-right Google Yellow highlight
        var yellowBlob = new RadialGradientBrush(
            Color.FromArgb(0xF5, 0xFB, 0xBC, 0x05),
            Color.FromArgb(0x00, 0xFB, 0xBC, 0x05))
        {
            Center = new Point(0.80, 0.80),
            GradientOrigin = new Point(0.80, 0.80),
            RadiusX = 0.42,
            RadiusY = 0.42
        };
        yellowBlob.Freeze();
        g.Children.Add(new GeometryDrawing(yellowBlob, null, new RectangleGeometry(new Rect(0, 0, 24, 24))));

        // Lower-left Google Green highlight
        var greenBlob = new RadialGradientBrush(
            Color.FromArgb(0xF0, 0x34, 0xA8, 0x53),
            Color.FromArgb(0x00, 0x34, 0xA8, 0x53))
        {
            Center = new Point(0.22, 0.82),
            GradientOrigin = new Point(0.22, 0.82),
            RadiusX = 0.40,
            RadiusY = 0.40
        };
        greenBlob.Freeze();
        g.Children.Add(new GeometryDrawing(greenBlob, null, new RectangleGeometry(new Rect(0, 0, 24, 24))));

        g.Freeze();
        return g;
    }

    // 2. OpenAI Codex: Official 6-petal interwoven hexagonal blossom
    private static DrawingGroup BuildCodexDrawing()
    {
        var g = new DrawingGroup();
        var strokePen = new Pen(FreezeBrush(Color.FromRgb(0xFF, 0xFF, 0xFF)), 1.75)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        strokePen.Freeze();

        // Construct 6 symmetrical interlocking loops forming the iconic OpenAI hex-knot
        const double cx = 12.0, cy = 12.0;
        const double innerR = 3.1;
        const double outerR = 7.1;

        var geom = new StreamGeometry();
        using (var ctx = geom.Open())
        {
            for (int i = 0; i < 6; i++)
            {
                double a0 = (i * 60.0 - 90.0) * Math.PI / 180.0;
                double a1 = ((i + 1) * 60.0 - 90.0) * Math.PI / 180.0;
                double aMid = ((i + 0.5) * 60.0 - 90.0) * Math.PI / 180.0;

                // Inner hex vertex -> tangent rib out to outer petal arch -> next vertex
                Point vIn = new(cx + innerR * Math.Cos(a0), cy + innerR * Math.Sin(a0));
                Point vOutStart = new(cx + outerR * Math.Cos(a0 - 0.18), cy + outerR * Math.Sin(a0 - 0.18));
                Point vPeak = new(cx + (outerR + 2.3) * Math.Cos(aMid), cy + (outerR + 2.3) * Math.Sin(aMid));
                Point vOutEnd = new(cx + outerR * Math.Cos(a1 + 0.18), cy + outerR * Math.Sin(a1 + 0.18));

                ctx.BeginFigure(vIn, isFilled: false, isClosed: false);
                ctx.LineTo(vOutStart, isStroked: true, isSmoothJoin: true);
                ctx.QuadraticBezierTo(vPeak, vOutEnd, isStroked: true, isSmoothJoin: true);
            }
        }
        geom.Freeze();
        g.Children.Add(new GeometryDrawing(null, strokePen, geom));
        g.Freeze();
        return g;
    }

    // 3. Anthropic Claude: Official warm coral (#D97757) 12-ray organic starburst
    private static DrawingGroup BuildClaudeDrawing()
    {
        var g = new DrawingGroup();
        var coral = FreezeBrush(Color.FromRgb(0xD9, 0x77, 0x57));
        const double cx = 12.0, cy = 12.0;

        // 12 crisp tapered rays (slightly varied lengths matching Claude's authentic mark)
        double[] rayLengths = { 9.4, 7.6, 9.2, 8.0, 9.4, 7.5, 9.3, 7.8, 9.2, 7.6, 9.5, 7.9 };
        double[] rayAnglesDeg = { -90, -58, -28, 3, 33, 62, 92, 122, 152, 182, 212, 242 };

        var burst = new StreamGeometry();
        using (var ctx = burst.Open())
        {
            for (int i = 0; i < 12; i++)
            {
                double rad = rayAnglesDeg[i] * Math.PI / 180.0;
                double perp = rad + Math.PI * 0.5;
                double len = rayLengths[i];

                Point baseL = new(cx + 1.15 * Math.Cos(perp), cy + 1.15 * Math.Sin(perp));
                Point baseR = new(cx - 1.15 * Math.Cos(perp), cy - 1.15 * Math.Sin(perp));
                Point tipL = new(cx + len * Math.Cos(rad) + 0.65 * Math.Cos(perp), cy + len * Math.Sin(rad) + 0.65 * Math.Sin(perp));
                Point tipR = new(cx + len * Math.Cos(rad) - 0.65 * Math.Cos(perp), cy + len * Math.Sin(rad) - 0.65 * Math.Sin(perp));

                ctx.BeginFigure(baseL, isFilled: true, isClosed: true);
                ctx.LineTo(tipL, false, false);
                ctx.LineTo(tipR, false, false);
                ctx.LineTo(baseR, false, false);
            }
        }
        burst.Freeze();

        g.Children.Add(new GeometryDrawing(coral, null, burst));
        g.Children.Add(new GeometryDrawing(coral, null, new EllipseGeometry(new Point(cx, cy), 2.8, 2.8)));
        g.Freeze();
        return g;
    }

    // 4. Google Gemini: Official 4-point concave sparkle with blue-violet-coral gradient
    private static DrawingGroup BuildGeminiDrawing()
    {
        var g = new DrawingGroup();
        var star = Geometry.Parse("M 12 2.2 C 12.6 8.2 15.8 11.4 21.8 12 C 15.8 12.6 12.6 15.8 12 21.8 C 11.4 15.8 8.2 12.6 2.2 12 C 8.2 11.4 11.4 8.2 12 2.2 Z");
        star.Freeze();

        var grad = new LinearGradientBrush
        {
            StartPoint = new Point(0.15, 0.1),
            EndPoint = new Point(0.88, 0.92),
            GradientStops = new GradientStopCollection
            {
                new(Color.FromRgb(0x42, 0x85, 0xF4), 0.0),
                new(Color.FromRgb(0x9B, 0x72, 0xCB), 0.52),
                new(Color.FromRgb(0xD9, 0x65, 0x70), 1.0)
            }
        };
        grad.Freeze();

        g.Children.Add(new GeometryDrawing(grad, null, star));
        g.Freeze();
        return g;
    }

    // 5. Moonshot Kimi: Rounded dark badge + crisp white "K" + cyan Moonshot accent dot
    private static DrawingGroup BuildKimiDrawing()
    {
        var g = new DrawingGroup();
        var bg = new RectangleGeometry(new Rect(2.2, 2.2, 19.6, 19.6), 5.2, 5.2);
        bg.Freeze();
        var bgBrush = new LinearGradientBrush(Color.FromRgb(0x16, 0x20, 0x33), Color.FromRgb(0x0D, 0x13, 0x20), new Point(0, 0), new Point(1, 1));
        bgBrush.Freeze();
        var bgPen = new Pen(FreezeBrush(Color.FromArgb(0x45, 0x38, 0xBD, 0xF8)), 1.0);
        bgPen.Freeze();
        g.Children.Add(new GeometryDrawing(bgBrush, bgPen, bg));

        var whitePen = new Pen(FreezeBrush(Color.FromRgb(0xFF, 0xFF, 0xFF)), 2.25)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        whitePen.Freeze();

        var kGeom = Geometry.Parse("M 7.8 6.8 L 7.8 17.2 M 15.8 7.0 L 9.2 12.2 L 16.0 17.2");
        kGeom.Freeze();
        g.Children.Add(new GeometryDrawing(null, whitePen, kGeom));

        var cyanDot = new EllipseGeometry(new Point(17.2, 6.8), 1.65, 1.65);
        cyanDot.Freeze();
        g.Children.Add(new GeometryDrawing(FreezeBrush(Color.FromRgb(0x38, 0xBD, 0xF8)), null, cyanDot));

        g.Freeze();
        return g;
    }

    private static DrawingGroup BuildStepCodeDrawing()
    {
        var g = new DrawingGroup();
        var bg = new RectangleGeometry(new Rect(2.2, 2.2, 19.6, 19.6), 5.2, 5.2);
        bg.Freeze();
        var bgBrush = new LinearGradientBrush(Color.FromRgb(0x0E, 0x2B, 0x2A), Color.FromRgb(0x09, 0x1A, 0x22), new Point(0, 0), new Point(1, 1));
        bgBrush.Freeze();
        var bgPen = new Pen(FreezeBrush(Color.FromArgb(0x66, 0x2D, 0xD4, 0xBF)), 1.0);
        bgPen.Freeze();
        g.Children.Add(new GeometryDrawing(bgBrush, bgPen, bg));

        var stepPen = new Pen(FreezeBrush(Color.FromRgb(0x3A, 0xE8, 0xC6)), 2.2)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        stepPen.Freeze();

        var stair = Geometry.Parse("M 6.2 16.5 L 10.2 16.5 L 10.2 12.2 L 14.2 12.2 L 14.2 7.8 L 18.0 7.8");
        stair.Freeze();
        g.Children.Add(new GeometryDrawing(null, stepPen, stair));

        g.Freeze();
        return g;
    }

    private static DrawingGroup BuildAutoFallbackDrawing()
    {
        var g = new DrawingGroup();
        var star = Geometry.Parse("M 12 3 L 14.3 9.7 L 21 12 L 14.3 14.3 L 12 21 L 9.7 14.3 L 3 12 L 9.7 9.7 Z");
        star.Freeze();
        g.Children.Add(new GeometryDrawing(FreezeBrush(Color.FromRgb(0x3D, 0x7F, 0xFF)), null, star));
        g.Freeze();
        return g;
    }

    private static SolidColorBrush FreezeBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
