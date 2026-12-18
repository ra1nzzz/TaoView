using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;
using TaoView.Controls;
using TaoView.Models;

/// <summary>
/// Design-system regression checks: theme dictionaries load and template cleanly at runtime,
/// every resource key referenced from XAML exists, the type scale stays tokenized,
/// ThemeManager keys stay aligned, durations are tokenized, hit targets meet 24x24,
/// LiquidGlass L3 meets the alpha legibility floor, and optical overlays render across DPIs.
/// </summary>
static class UiSystemChecks
{
    private static readonly Regex KeyDef = new("x:Key=\"([^\"]+)\"", RegexOptions.Compiled);
    private static readonly Regex KeyRef = new(@"\{(?:StaticResource|DynamicResource) ([A-Za-z0-9_.]+)\}", RegexOptions.Compiled);
    private static readonly Regex StaticKeyRef = new(@"\{StaticResource ([A-Za-z0-9_.]+)\}", RegexOptions.Compiled);
    private static readonly Regex FontLiteral = new("FontSize=\"[0-9]", RegexOptions.Compiled);
    private static readonly Regex DurationLiteral = new("Duration=\"0:0:", RegexOptions.Compiled);
    private static readonly Regex TypeToken = new("<sys:Double x:Key=\"TaoType([A-Za-z]+)\">([0-9.]+)</sys:Double>", RegexOptions.Compiled);
    private static readonly Regex ThemePairKey = new(@"SetColorAndBrush\(res,\s*""([^""]+)"",\s*""([^""]+)""", RegexOptions.Compiled);
    private static readonly Regex ThemeAssignKey = new(@"res\[""([^""]+)""\]\s*=", RegexOptions.Compiled);
    private static readonly Regex BrushFromColorDef = new(@"<SolidColorBrush\s+x:Key=""[^""]+""\s+Color=""\{StaticResource [^}]+Color\}""\s*/>", RegexOptions.Compiled);

    private static readonly HashSet<string> InteractiveTags = new(StringComparer.Ordinal)
    {
        "Button", "CheckBox", "RadioButton", "ToggleButton", "RepeatButton"
    };

    public static void Run(Action<string, bool, string?> check)
    {
        string? src = FindSourceRoot();
        if (src is null)
        {
            check("UI system: source tree located", false, "src/TaoView not found above " + AppContext.BaseDirectory);
            return;
        }

        string[] themeFiles = Directory.GetFiles(Path.Combine(src, "Themes"), "*.xaml");
        string[] viewFiles = Directory.GetFiles(Path.Combine(src, "Views"), "*.xaml", SearchOption.AllDirectories);

        var themeKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (string file in themeFiles)
            foreach (Match m in KeyDef.Matches(File.ReadAllText(file)))
                themeKeys.Add(m.Groups[1].Value);

        var missing = new List<string>();
        var fontLiterals = new List<string>();
        foreach (string file in themeFiles.Concat(viewFiles))
        {
            string text = File.ReadAllText(file);
            string name = Path.GetFileName(file);
            var localKeys = KeyDef.Matches(text).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
            foreach (Match m in KeyRef.Matches(text))
            {
                string key = m.Groups[1].Value;
                if (!themeKeys.Contains(key) && !localKeys.Contains(key))
                    missing.Add($"{name}:{key}");
            }

            int found = FontLiteral.Matches(text).Count;
            if (found > 0) fontLiterals.Add($"{name}:{found}");
        }

        check("UI system: every StaticResource/DynamicResource key used in XAML is defined",
            missing.Count == 0, string.Join(", ", missing.Distinct().Take(12)));
        check("UI system: zero numeric FontSize literals across all XAML files",
            fontLiterals.Count == 0, string.Join(", ", fontLiterals));

        // ThemeManager swapped keys subset check + static-to-swapped check
        string themeManagerCs = File.ReadAllText(Path.Combine(src, "Services", "ThemeManager.cs"));
        var swappedKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in ThemePairKey.Matches(themeManagerCs))
        {
            swappedKeys.Add(m.Groups[1].Value);
            swappedKeys.Add(m.Groups[2].Value);
        }
        foreach (Match m in ThemeAssignKey.Matches(themeManagerCs))
        {
            swappedKeys.Add(m.Groups[1].Value);
        }

        var missingThemeKeys = swappedKeys.Where(k => !themeKeys.Contains(k)).OrderBy(k => k).ToList();
        check("UI system: every ThemeManager swapped key is defined in Themes/*.xaml",
            swappedKeys.Count >= 40 && missingThemeKeys.Count == 0,
            string.Join(", ", missingThemeKeys.Take(12)));

        var staticToSwapped = new List<string>();
        foreach (string file in themeFiles.Concat(viewFiles))
        {
            string name = Path.GetFileName(file);
            string[] lines = File.ReadAllLines(file);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                if (name == "GlassTheme.xaml" && BrushFromColorDef.IsMatch(line))
                    continue;
                foreach (Match m in StaticKeyRef.Matches(line))
                {
                    string key = m.Groups[1].Value;
                    if (swappedKeys.Contains(key))
                        staticToSwapped.Add($"{name}:{i + 1}:{key}");
                }
            }
        }
        check("UI system: no StaticResource binding references a ThemeManager-swapped key",
            staticToSwapped.Count == 0, string.Join(", ", staticToSwapped.Take(12)));

        var literalDurations = new List<string>();
        foreach (string file in themeFiles)
        {
            string name = Path.GetFileName(file);
            int count = DurationLiteral.Matches(File.ReadAllText(file)).Count;
            if (count > 0) literalDurations.Add($"{name}:{count}");
        }
        check("UI system: Themes/*.xaml contain zero literal Duration=\"0:0:\" values",
            literalDurations.Count == 0, string.Join(", ", literalDurations));

        var sub24Targets = ScanSub24ClickTargets(viewFiles);
        string glassThemeText = File.ReadAllText(Path.Combine(src, "Themes", "GlassTheme.xaml"));
        bool toggleHitWrapperOk = glassThemeText.Contains("Width=\"44\" Height=\"24\" Background=\"Transparent\"", StringComparison.Ordinal) &&
                                  glassThemeText.Contains("x:Name=\"ThumbOffset\"", StringComparison.Ordinal);
        check("UI system: all XAML click targets meet >= 24x24 DIP and toggle uses 44x24 hit wrapper",
            sub24Targets.Count == 0 && toggleHitWrapperOk,
            sub24Targets.Count > 0 ? string.Join(", ", sub24Targets.Take(12)) : (toggleHitWrapperOk ? null : "toggle hit wrapper missing"));

        string tokensXaml = File.ReadAllText(Path.Combine(src, "Themes", "Tokens.xaml"));
        var drift = new List<string>();
        var typeTokens = TypeToken.Matches(tokensXaml);
        foreach (Match m in typeTokens)
        {
            FieldInfo? field = typeof(TaoTokens).GetField("Type" + m.Groups[1].Value, BindingFlags.Public | BindingFlags.Static);
            double xamlValue = double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            if (field?.GetValue(null) is not double csValue || Math.Abs(csValue - xamlValue) > 1e-9)
                drift.Add(m.Groups[1].Value);
        }
        check("UI system: TaoTokens C# type scale mirrors Themes/Tokens.xaml",
            typeTokens.Count >= 9 && drift.Count == 0, string.Join(", ", drift));

        check("UI system: TaoBrushes muted text tier stays at or above 60% white",
            TaoBrushes.TextMuted.Color.A >= 0x99 && TaoBrushes.TextMuted.IsFrozen &&
            tokensXaml.Contains("x:Key=\"TaoTextMutedBrush\" Color=\"#99FFFFFF\"", StringComparison.Ordinal), null);

        bool l3AlphaFloorOk = VerifyLiquidGlassL3AlphaFloor(out string? alphaDetail);
        check("UI system: LiquidGlass L3 popup and modal stops meet the >= 0xA8 legibility alpha floor",
            l3AlphaFloorOk, alphaDetail);

        Exception? staError = null;
        int templatedStyles = 0;
        bool overlaysRenderedOk = false;
        string? overlayDetail = null;
        bool shadersRenderedOk = false;
        string? shaderDetail = null;
        bool refractionLifecycleOk = false;
        string? refractionLifecycleDetail = null;
        bool popupLayerOk = false;
        string? popupLayerDetail = null;
        var sta = new Thread(() =>
        {
            try
            {
                templatedStyles = LoadAndTemplateTheme();
                overlaysRenderedOk = VerifyOpticalOverlaysMultiDpi(out overlayDetail);
                shadersRenderedOk = VerifyLiquidGlassShaders(out shaderDetail);
                refractionLifecycleOk = VerifyLiquidRefractionLayerLifecycle(out refractionLifecycleDetail);
                popupLayerOk = VerifyPopupRefractionLayer(out popupLayerDetail);
            }
            catch (Exception ex) { staError = ex; }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        sta.Join();

        check("UI system: GlassTheme + Tokens + Typography + Materials load at runtime and every keyed control style templates",
            staError is null && templatedStyles >= 12, staError?.ToString() ?? $"templated {templatedStyles} styles");
        check("UI system: GlassDepthOverlay and TaoShadowPlate render cleanly at 100/150/200% DPI",
            staError is null && overlaysRenderedOk, staError?.ToString() ?? overlayDetail);
        check("UI system: LiquidGlass refraction + gooey smin ps_3_0 shaders load and render non-empty pixels",
            staError is null && shadersRenderedOk, staError?.ToString() ?? shaderDetail);
        check("UI system: Glisse rim auto-injects refraction layer; wallpaper snapshot activates and clears cleanly",
            staError is null && refractionLifecycleOk, staError?.ToString() ?? refractionLifecycleDetail);
        check("UI system: Glisse rim inside Popup selects L3 + on-demand screen capture",
            staError is null && popupLayerOk, staError?.ToString() ?? popupLayerDetail);

        string firstRunPath = Path.Combine(src, "Views", "FirstRunWindow.cs");
        string firstRunSrc = File.Exists(firstRunPath) ? File.ReadAllText(firstRunPath) : string.Empty;
        bool firstRunToggleLabelsOk =
            firstRunSrc.Contains("TaoToggleSwitchStyle", StringComparison.Ordinal) &&
            firstRunSrc.Contains("DockPanel", StringComparison.Ordinal) &&
            firstRunSrc.Contains("new TextBlock", StringComparison.Ordinal) &&
            !firstRunSrc.Contains("Content = new TextBlock", StringComparison.Ordinal);
        check("UI system: FirstRunWindow pairs TaoToggleSwitchStyle switches with separate TextBlock labels",
            firstRunToggleLabelsOk, firstRunPath);
    }

    private static List<string> ScanSub24ClickTargets(string[] viewFiles)
    {
        var violations = new List<string>();
        foreach (string file in viewFiles)
        {
            string name = Path.GetFileName(file);
            var doc = XDocument.Load(file);
            foreach (XElement el in doc.Descendants())
            {
                string tag = el.Name.LocalName;
                bool isClickable = InteractiveTags.Contains(tag) || el.Attribute("Click") is not null;
                if (!isClickable) continue;

                string? widthAttr = el.Attribute("Width")?.Value;
                string? heightAttr = el.Attribute("Height")?.Value;
                bool smallW = double.TryParse(widthAttr, NumberStyles.Float, CultureInfo.InvariantCulture, out double w) && w < 24.0;
                bool smallH = double.TryParse(heightAttr, NumberStyles.Float, CultureInfo.InvariantCulture, out double h) && h < 24.0;
                if (smallW || smallH)
                {
                    string id = el.Attribute(XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml"))?.Value ?? tag;
                    violations.Add($"{name}:{id}({widthAttr ?? "*"}x{heightAttr ?? "*"})");
                }
            }
        }
        return violations;
    }

    private static bool VerifyLiquidGlassL3AlphaFloor(out string? detail)
    {
        double[] opacities = { 0.45, 0.72, 0.95 };
        foreach (double op in opacities)
        {
            if (FrostedNoiseHelper.GetL3PopupSurfaceBrush(true, op) is not LinearGradientBrush popup || !popup.IsFrozen)
            {
                detail = $"L3 popup brush invalid at opacity {op}";
                return false;
            }
            if (FrostedNoiseHelper.GetL3ModalSurfaceBrush(true, op) is not LinearGradientBrush modal || !modal.IsFrozen)
            {
                detail = $"L3 modal brush invalid at opacity {op}";
                return false;
            }
            foreach (GradientStop stop in popup.GradientStops)
            {
                if (stop.Color.A < FrostedNoiseHelper.LiquidGlassL3MinAlpha)
                {
                    detail = $"L3 popup stop alpha 0x{stop.Color.A:X2} < 0x{FrostedNoiseHelper.LiquidGlassL3MinAlpha:X2} at opacity {op}";
                    return false;
                }
            }
            foreach (GradientStop stop in modal.GradientStops)
            {
                if (stop.Color.A < FrostedNoiseHelper.LiquidGlassL3MinAlpha)
                {
                    detail = $"L3 modal stop alpha 0x{stop.Color.A:X2} < 0x{FrostedNoiseHelper.LiquidGlassL3MinAlpha:X2} at opacity {op}";
                    return false;
                }
            }
        }
        detail = null;
        return true;
    }

    private static bool VerifyOpticalOverlaysMultiDpi(out string? detail)
    {
        int themeEvents = 0;
        EventHandler onTheme = (_, _) => themeEvents++;
        FrostedNoiseHelper.ThemeChanged += onTheme;
        try
        {
            double[] dpis = { 96.0, 144.0, 192.0 };
            bool[] themes = { false, true };
            foreach (bool isLiquid in themes)
            {
                FrostedNoiseHelper.SetTheme(isLiquid, 0.72);
                foreach (double dpi in dpis)
                {
                    foreach (GlassDepthLayer layer in Enum.GetValues<GlassDepthLayer>())
                    {
                        var overlay = new GlassDepthOverlay { Layer = layer, CornerRadius = 16.0, Width = 180, Height = 120 };
                        RenderElementToBitmap(overlay, 180, 120, dpi);
                    }
                    foreach (TaoShadowElevation elev in Enum.GetValues<TaoShadowElevation>())
                    {
                        var plate = new TaoShadowPlate { Elevation = elev, CornerRadius = 16.0, Width = 180, Height = 120 };
                        RenderElementToBitmap(plate, 240, 180, dpi);
                    }
                }
            }

            if (themeEvents < 1)
            {
                detail = "FrostedNoiseHelper.ThemeChanged did not fire on theme switch";
                return false;
            }
            detail = null;
            return true;
        }
        finally
        {
            FrostedNoiseHelper.ThemeChanged -= onTheme;
            FrostedNoiseHelper.SetTheme(false, 0.72);
        }
    }

    private static void RenderElementToBitmap(FrameworkElement element, double width, double height, double dpi)
    {
        var host = new Grid { Width = width, Height = height };
        host.Children.Add(element);
        host.Measure(new Size(width, height));
        host.Arrange(new Rect(0, 0, width, height));
        host.UpdateLayout();

        int pxW = Math.Max(1, (int)Math.Round(width * (dpi / 96.0)));
        int pxH = Math.Max(1, (int)Math.Round(height * (dpi / 96.0)));
        var rtb = new RenderTargetBitmap(pxW, pxH, dpi, dpi, PixelFormats.Pbgra32);
        rtb.Render(host);
        rtb.Freeze();
    }

    private static bool VerifyLiquidGlassShaders(out string? detail)
    {
        try
        {
            var refraction = new LiquidGlassRefractionEffect
            {
                ElementSize = new Size(160, 90),
                ShapeParams = new System.Windows.Media.Media3D.Point4D(24, 2.8, 14, 16),
                OpticalParams = new System.Windows.Media.Media3D.Point4D(0.6, 0.46, 0.22, 0.085)
            };
            var source = new LinearGradientBrush(
                Color.FromRgb(0x1C, 0x6A, 0xD8),
                Color.FromRgb(0xE8, 0x8A, 0x42),
                35);
            var refractionHost = new System.Windows.Shapes.Rectangle
            {
                Width = 160,
                Height = 90,
                Fill = source,
                Effect = refraction
            };
            BitmapSource rendered = RenderElementToBitmapResult(refractionHost, 160, 90);
            SaveOptionalPreview(rendered, "liquid-refraction.png");
            if (!HasVisiblePixels(rendered, 500)) 
            {
                detail = "refraction shader produced no visible pixels";
                return false;
            }

            var smin = new LiquidPillSminEffect
            {
                ElementSize = new Size(160, 24),
                CapsuleA = new System.Windows.Media.Media3D.Point4D(30, 12, 14, 8),
                CapsuleB = new System.Windows.Media.Media3D.Point4D(110, 12, 14, 8),
                BlendParams = new Point(14, 0.28)
            };
            var pill = new System.Windows.Shapes.Rectangle
            {
                Width = 160,
                Height = 24,
                Fill = Brushes.White,
                Effect = smin
            };
            BitmapSource pillRendered = RenderElementToBitmapResult(pill, 160, 24);
            SaveOptionalPreview(pillRendered, "liquid-pill-smin.png");
            if (!HasVisiblePixels(pillRendered, 200))
            {
                detail = "smooth-min pill shader produced no visible pixels";
                return false;
            }

            // Hub frame contract: opaque source is downscaled, frozen, and freely shareable.
            var pixels = new uint[64 * 36];
            for (int i = 0; i < pixels.Length; i++) pixels[i] = 0xFF3366CCu;
            bool published = LiquidGlassBackdropHub.PublishFromBgra32(
                pixels, 64, 36, new Rect(0, 0, 128, 72), maxWidth: 480);
            var snap = LiquidGlassBackdropHub.Current;
            LiquidGlassBackdropHub.Clear();
            if (!published || snap is null || snap.Pixels.PixelWidth != 64 || !snap.Pixels.IsFrozen)
            {
                detail = "backdrop hub did not publish a frozen downscaled frame";
                return false;
            }

            detail = null;
            return true;
        }
        catch (Exception ex)
        {
            detail = ex.GetType().Name + ": " + ex.Message;
            return false;
        }
    }

    private static BitmapSource RenderElementToBitmapResult(FrameworkElement element, double width, double height, double dpi = 96.0)
    {
        var host = new Grid { Width = width, Height = height };
        host.Children.Add(element);
        host.Measure(new Size(width, height));
        host.Arrange(new Rect(0, 0, width, height));
        host.UpdateLayout();

        int pxW = Math.Max(1, (int)Math.Round(width * (dpi / 96.0)));
        int pxH = Math.Max(1, (int)Math.Round(height * (dpi / 96.0)));
        var rtb = new RenderTargetBitmap(pxW, pxH, dpi, dpi, PixelFormats.Pbgra32);
        rtb.Render(host);
        rtb.Freeze();
        return rtb;
    }

    private static bool HasVisiblePixels(BitmapSource bitmap, int minNonZero)
    {
        int stride = bitmap.PixelWidth * 4;
        var bytes = new byte[stride * bitmap.PixelHeight];
        bitmap.CopyPixels(bytes, stride, 0);
        int count = 0;
        for (int i = 3; i < bytes.Length; i += 4)
            if (bytes[i] > 8) count++;
        return count >= minNonZero;
    }

    private static BitmapSource RenderVisualToBitmap(Visual visual, double width, double height, double dpi = 96.0)
    {
        int pxW = Math.Max(1, (int)Math.Round(width * (dpi / 96.0)));
        int pxH = Math.Max(1, (int)Math.Round(height * (dpi / 96.0)));
        var rtb = new RenderTargetBitmap(pxW, pxH, dpi, dpi, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();
        return rtb;
    }

    private static void SaveOptionalPreview(BitmapSource bitmap, string fileName)
    {
        string? dir = Environment.GetEnvironmentVariable("TAOVIEW_GLASS_PREVIEW_DIR");
        if (string.IsNullOrWhiteSpace(dir)) return;
        Directory.CreateDirectory(dir);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(dir, fileName));
        encoder.Save(stream);
    }

    private static bool VerifyLiquidRefractionLayerLifecycle(out string? detail)
    {
        FrostedNoiseHelper.SetTheme(true, 0.72);
        var grid = new Grid { Width = 160, Height = 80 };
        var rim = new GlisseRimOverlay
        {
            GlassLayer = GlassDepthLayer.L1,
            CornerRadius = 24,
            Exponent = 2.8,
            Width = 160,
            Height = 80
        };
        grid.Children.Add(rim);
        var window = new Window
        {
            Width = 200, Height = 140, Left = -12000, Top = -12000,
            WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false,
            AllowsTransparency = true, Background = Brushes.Transparent, Content = grid
        };
        try
        {
            window.Show();
            PumpDispatcher(100);
            window.UpdateLayout();
            LiquidGlassRefractionLayer? layer = grid.Children.OfType<LiquidGlassRefractionLayer>().FirstOrDefault();
            if (layer is null)
            {
                detail = "GlisseRimOverlay did not inject a sibling refraction layer";
                return false;
            }
            if (layer.Layer != GlassDepthLayer.L1 || layer.IsHitTestVisible || layer.Visibility != Visibility.Hidden)
            {
                detail = $"injected layer contract mismatch: layer={layer.Layer}, hit={layer.IsHitTestVisible}, vis={layer.Visibility}";
                return false;
            }

            if ((RenderCapability.Tier >> 16) == 0)
            {
                detail = null; // Hardware effect legitimately falls back on a Tier-0 renderer.
                return true;
            }

            var source = PresentationSource.FromVisual(layer);
            if (source?.CompositionTarget is null)
            {
                detail = "no PresentationSource for injected layer";
                return false;
            }
            Matrix fromDevice = source.CompositionTarget.TransformFromDevice;
            Point tl = fromDevice.Transform(layer.PointToScreen(new Point(0, 0)));
            Point br = fromDevice.Transform(layer.PointToScreen(new Point(layer.ActualWidth, layer.ActualHeight)));
            var bounds = new Rect(tl, br);
            var pixels = new uint[64 * 32];
            for (int i = 0; i < pixels.Length; i++) pixels[i] = 0xFF2C6CD8u;
            bool pub = LiquidGlassBackdropHub.PublishFromBgra32(pixels, 64, 32, bounds, maxWidth: 64);
            PumpDispatcher(80);
            window.UpdateLayout();
            if (!pub || !layer.IsActive || layer.Effect is not LiquidGlassRefractionEffect)
            {
                detail = $"wallpaper-backed layer did not activate: pub={pub}, active={layer.IsActive}, effect={layer.Effect?.GetType().Name}, actual={layer.ActualWidth}x{layer.ActualHeight}, bounds={bounds}";
                return false;
            }
            BitmapSource layerBitmap = RenderVisualToBitmap(grid, 160, 80);
            SaveOptionalPreview(layerBitmap, "activated-layer.png");
            if (!HasVisiblePixels(layerBitmap, 400))
            {
                detail = "activated wallpaper-backed layer rendered no visible pixels";
                return false;
            }

            LiquidGlassBackdropHub.Clear();
            PumpDispatcher(80);
            if (layer.IsActive || layer.Visibility != Visibility.Hidden)
            {
                detail = "layer did not deactivate and collapse after backdrop clear";
                return false;
            }
            detail = null;
            return true;
        }
        catch (Exception ex)
        {
            detail = ex.GetType().Name + ": " + ex.Message;
            return false;
        }
        finally
        {
            try { window.Close(); } catch { }
            LiquidGlassBackdropHub.Clear();
            FrostedNoiseHelper.SetTheme(false, 0.72);
        }
    }

    private static void PumpDispatcher(int milliseconds)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(milliseconds) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static bool VerifyPopupRefractionLayer(out string? detail)
    {
        FrostedNoiseHelper.SetTheme(true, 0.72);
        var hostGrid = new Grid { Width = 120, Height = 60 };
        var popupGrid = new Grid { Width = 120, Height = 60 };
        var rim = new GlisseRimOverlay { CornerRadius = 16, Width = 120, Height = 60 };
        popupGrid.Children.Add(rim);
        var popup = new Popup
        {
            Child = popupGrid,
            PlacementTarget = hostGrid,
            StaysOpen = true,
            AllowsTransparency = true
        };
        hostGrid.Children.Add(popup);
        var window = new Window
        {
            Width = 180, Height = 120, Left = -12000, Top = -12000,
            WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false,
            AllowsTransparency = true, Background = Brushes.Transparent, Content = hostGrid
        };
        try
        {
            window.Show();
            popup.IsOpen = true;
            PumpDispatcher(160);
            popupGrid.UpdateLayout();
            var layer = popupGrid.Children.OfType<LiquidGlassRefractionLayer>().FirstOrDefault();
            if (layer is null || layer.Layer != GlassDepthLayer.L3 || !layer.CaptureWindowBackdrop)
            {
                detail = layer is null
                    ? "no injected layer in popup"
                    : $"popup layer contract mismatch: layer={layer.Layer}, capture={layer.CaptureWindowBackdrop}";
                return false;
            }
            detail = null;
            return true;
        }
        catch (Exception ex)
        {
            detail = ex.GetType().Name + ": " + ex.Message;
            return false;
        }
        finally
        {
            try { popup.IsOpen = false; } catch { }
            try { window.Close(); } catch { }
            LiquidGlassBackdropHub.Clear();
            FrostedNoiseHelper.SetTheme(false, 0.72);
        }
    }

    private static int LoadAndTemplateTheme()
    {
        _ = System.IO.Packaging.PackUriHelper.UriSchemePack;
        var theme = (ResourceDictionary)Application.LoadComponent(new Uri("/TaoView;component/Themes/GlassTheme.xaml", UriKind.Relative));

        var panel = new StackPanel();
        var host = new Window
        {
            Width = 320, Height = 240, Left = -20000, Top = -20000,
            WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false,
            Content = panel
        };
        host.Resources.MergedDictionaries.Add(theme);

        int count = 0;
        var deferredPopups = new List<Control>();
        foreach (ResourceDictionary dict in new[] { theme }.Concat(theme.MergedDictionaries))
        {
            foreach (object key in dict.Keys)
            {
                if (dict[key] is not Style style || style.TargetType is null) continue;
                if (!typeof(Control).IsAssignableFrom(style.TargetType) || style.TargetType.IsAbstract) continue;
                if (typeof(ContextMenu).IsAssignableFrom(style.TargetType)) continue;

                var control = (Control)Activator.CreateInstance(style.TargetType)!;
                control.Style = style;
                if (typeof(ToolTip).IsAssignableFrom(style.TargetType))
                {
                    deferredPopups.Add(control);
                }
                else
                {
                    panel.Children.Add(control);
                }
                count++;
            }
        }

        host.Show();
        try
        {
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
            timer.Start();
            Dispatcher.PushFrame(frame);
            foreach (Control control in panel.Children) control.ApplyTemplate();
            foreach (Control popupControl in deferredPopups) popupControl.ApplyTemplate();
        }
        finally
        {
            host.Close();
        }
        return count;
    }

    private static string? FindSourceRoot()
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, "src", "TaoView");
            if (Directory.Exists(Path.Combine(candidate, "Themes"))) return candidate;
        }
        return null;
    }
}
