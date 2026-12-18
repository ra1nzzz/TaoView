using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using TaoView.Controls.Motion;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace TaoView.Controls;

/// <summary>
/// Click-through, theme-aware backdrop refraction layer.
///
/// L1/L2 surfaces crop the low-resolution wallpaper frame from
/// <see cref="LiquidGlassBackdropHub"/> (zero per-layer screen capture). An L3 layer inside
/// a <see cref="Popup"/> (or a modal window) takes one screen snapshot while its owner is
/// temporarily invisible, then restores opacity. If GPU effects are unavailable, High Contrast
/// is active, or no backdrop exists, the layer stays hidden (layout-visible) and the legacy
/// <see cref="GlisseRimOverlay"/> / gradient surface remains visible.
/// </summary>
public sealed class LiquidGlassRefractionLayer : FrameworkElement
{
    public static readonly DependencyProperty LayerProperty =
        DependencyProperty.Register(nameof(Layer), typeof(GlassDepthLayer), typeof(LiquidGlassRefractionLayer),
            new FrameworkPropertyMetadata(GlassDepthLayer.L2, FrameworkPropertyMetadataOptions.AffectsRender, OnVisualPropertyChanged));

    public static readonly DependencyProperty CornerRadiusProperty =
        DependencyProperty.Register(nameof(CornerRadius), typeof(double), typeof(LiquidGlassRefractionLayer),
            new FrameworkPropertyMetadata(24.0, FrameworkPropertyMetadataOptions.AffectsRender, OnVisualPropertyChanged));

    public static readonly DependencyProperty CaptureWindowBackdropProperty =
        DependencyProperty.Register(nameof(CaptureWindowBackdrop), typeof(bool), typeof(LiquidGlassRefractionLayer),
            new FrameworkPropertyMetadata(false));

    public static readonly DependencyProperty ExponentProperty =
        DependencyProperty.Register(nameof(Exponent), typeof(double), typeof(LiquidGlassRefractionLayer),
            new FrameworkPropertyMetadata(2.8, FrameworkPropertyMetadataOptions.AffectsRender, OnVisualPropertyChanged));

    public static readonly DependencyProperty ShineProperty =
        DependencyProperty.Register(nameof(Shine), typeof(double), typeof(LiquidGlassRefractionLayer),
            new FrameworkPropertyMetadata(0.46, FrameworkPropertyMetadataOptions.AffectsRender, OnVisualPropertyChanged));

    public static readonly DependencyProperty DispersionProperty =
        DependencyProperty.Register(nameof(Dispersion), typeof(double), typeof(LiquidGlassRefractionLayer),
            new FrameworkPropertyMetadata(0.60, FrameworkPropertyMetadataOptions.AffectsRender, OnVisualPropertyChanged));

    public static readonly DependencyProperty EdgeAlphaProperty =
        DependencyProperty.Register(nameof(EdgeAlpha), typeof(double), typeof(LiquidGlassRefractionLayer),
            new FrameworkPropertyMetadata(0.22, FrameworkPropertyMetadataOptions.AffectsRender, OnVisualPropertyChanged));

    public static readonly DependencyProperty BevelWidthProperty =
        DependencyProperty.Register(nameof(BevelWidth), typeof(double), typeof(LiquidGlassRefractionLayer),
            new FrameworkPropertyMetadata(14.0, FrameworkPropertyMetadataOptions.AffectsRender, OnVisualPropertyChanged));

    public static readonly DependencyProperty RefractStrengthProperty =
        DependencyProperty.Register(nameof(RefractStrength), typeof(double), typeof(LiquidGlassRefractionLayer),
            new FrameworkPropertyMetadata(16.0, FrameworkPropertyMetadataOptions.AffectsRender, OnVisualPropertyChanged));

    public static readonly DependencyProperty DomeSheenProperty =
        DependencyProperty.Register(nameof(DomeSheen), typeof(double), typeof(LiquidGlassRefractionLayer),
            new FrameworkPropertyMetadata(0.085, FrameworkPropertyMetadataOptions.AffectsRender, OnVisualPropertyChanged));

    public static readonly DependencyProperty TintColorProperty =
        DependencyProperty.Register(nameof(TintColor), typeof(Color), typeof(LiquidGlassRefractionLayer),
            new FrameworkPropertyMetadata(Color.FromArgb(0x86, 0x24, 0x29, 0x34),
                FrameworkPropertyMetadataOptions.AffectsRender, OnVisualPropertyChanged));

    private LiquidGlassRefractionEffect? _effect;
    private ImageBrush? _brush;
    private LiquidGlassBackdropHub.Snapshot? _screenSource;
    private Popup? _popup;
    private Window? _captureWindow;
    private FrameworkElement? _pointerRoot;
    private bool _loaded;
    private bool _allowed;
    private bool _screenCapturePending;
    private bool _usingScreenSource;
    private Rect _lastWallpaperRect = Rect.Empty;

    private double _targetU = 0.18;
    private double _targetV = 0.08;
    private double _targetWeight;
    private double _currentU = 0.18;
    private double _currentV = 0.08;
    private double _currentWeight;

    public bool IsActive { get; private set; }

    public event EventHandler? IsActiveChanged;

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

    public bool CaptureWindowBackdrop
    {
        get => (bool)GetValue(CaptureWindowBackdropProperty);
        set => SetValue(CaptureWindowBackdropProperty, value);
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

    public double BevelWidth
    {
        get => (double)GetValue(BevelWidthProperty);
        set => SetValue(BevelWidthProperty, value);
    }

    public double RefractStrength
    {
        get => (double)GetValue(RefractStrengthProperty);
        set => SetValue(RefractStrengthProperty, value);
    }

    public double DomeSheen
    {
        get => (double)GetValue(DomeSheenProperty);
        set => SetValue(DomeSheenProperty, value);
    }

    public Color TintColor
    {
        get => (Color)GetValue(TintColorProperty);
        set => SetValue(TintColorProperty, value);
    }

    public LiquidGlassRefractionLayer()
    {
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;
        // Hidden, not Collapsed: the layer must still receive Measure/Arrange so its screen
        // rectangle and shader ElementSize are known before the first backdrop arrives.
        Visibility = Visibility.Hidden;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += OnSizeChanged;
        LayoutUpdated += OnLayoutUpdated;
    }

    private static void OnVisualPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((LiquidGlassRefractionLayer)d).UpdateEffectParameters();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_loaded) return;
        _loaded = true;
        FrostedNoiseHelper.ThemeChanged += OnThemeChanged;
        SystemParameters.StaticPropertyChanged += OnSystemParametersChanged;
        LiquidGlassBackdropHub.Changed += OnBackdropChanged;
        HookPointerRoot();
        RefreshActivation();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (!_loaded) return;
        _loaded = false;
        FrostedNoiseHelper.ThemeChanged -= OnThemeChanged;
        SystemParameters.StaticPropertyChanged -= OnSystemParametersChanged;
        LiquidGlassBackdropHub.Changed -= OnBackdropChanged;
        UnhookPointerRoot();
        DetachPopup();
        _captureWindow = null;
        _screenCapturePending = false;
        _screenSource = null;
        _usingScreenSource = false;
        Deactivate();
    }

    private void OnThemeChanged(object? sender, EventArgs e) => RefreshActivation();

    private void OnBackdropChanged(object? sender, EventArgs e)
    {
        if (!_allowed || !_loaded || _screenCapturePending || _usingScreenSource) return;
        ActivateWallpaper();
    }

    private void OnSystemParametersChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.HighContrast))
            RefreshActivation();
    }

    private static bool IsGpuEffectAvailable => (RenderCapability.Tier >> 16) > 0;

    private bool IsEnvironmentAllowed =>
        _loaded && FrostedNoiseHelper.IsLiquidGlassActive && !TaoMotion.IsHighContrastActive && IsGpuEffectAvailable;

    private void RefreshActivation()
    {
        if (!IsEnvironmentAllowed)
        {
            _allowed = false;
            Deactivate();
            return;
        }

        _allowed = true;
        EnsureEffect();
        UpdateEffectParameters();
        UpdateTint();

        var popup = FindPopupAncestor(this);
        if (popup != null)
        {
            AttachPopup(popup);
            if (popup.IsOpen)
            {
                if (_screenSource is null)
                    ScheduleScreenCapture(popup, null);
                if (_screenSource != null)
                    ActivateScreen(_screenSource);
                else if (!_screenCapturePending)
                    ActivateWallpaper();
            }
            return;
        }

        DetachPopup();

        if (Layer == GlassDepthLayer.L3 && CaptureWindowBackdrop)
        {
            var window = Window.GetWindow(this);
            _captureWindow = window;
            if (window != null && window.IsVisible && _screenSource is null && !_screenCapturePending)
            {
                ScheduleScreenCapture(null, window);
                if (!_screenCapturePending)
                    ActivateWallpaper();
            }
            else if (_screenSource is null)
            {
                ActivateWallpaper();
            }
            else
            {
                ActivateScreen(_screenSource);
            }
            return;
        }

        _captureWindow = null;
        ActivateWallpaper();
    }

    private void AttachPopup(Popup popup)
    {
        if (ReferenceEquals(_popup, popup)) return;
        DetachPopup();
        _popup = popup;
        _captureWindow = null;
        _popup.Opened += OnPopupOpened;
        _popup.Closed += OnPopupClosed;
    }

    private void DetachPopup()
    {
        if (_popup is null) return;
        _popup.Opened -= OnPopupOpened;
        _popup.Closed -= OnPopupClosed;
        _popup = null;
    }

    private void OnPopupOpened(object? sender, EventArgs e)
    {
        if (!_allowed) return;
        // Popup content is a new visual tree for every open: capture fresh pixels, before
        // the popup paints itself, instead of reusing a stale frame from the previous open.
        _screenSource = null;
        _usingScreenSource = false;
        _lastWallpaperRect = Rect.Empty;
        if (!ScheduleScreenCapture(_popup!, null))
            ActivateWallpaper();
    }

    private void OnPopupClosed(object? sender, EventArgs e)
    {
        _screenCapturePending = false;
        _screenSource = null;
        _usingScreenSource = false;
        Deactivate();
    }

    private bool ScheduleScreenCapture(Popup? popup, Window? window)
    {
        if (_screenCapturePending) return true;
        if (popup != null && !popup.IsOpen) return false;
        if (window != null && (!window.IsVisible || window.ActualWidth < 4 || window.ActualHeight < 4)) return false;
        UIElement? hideTarget = popup as UIElement ?? (UIElement?)window;
        if (hideTarget is null) return false;

        _screenCapturePending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            if (!_loaded || !IsEnvironmentAllowed || !_screenCapturePending)
            {
                _screenCapturePending = false;
                return;
            }

            // Hide for one composition pass so BitBlt sees the windows behind the glass,
            // never the glass or its text. Opacity is restored in the inner callback.
            double oldOpacity = hideTarget.Opacity;
            try { hideTarget.Opacity = 0; }
            catch { _screenCapturePending = false; return; }

            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                LiquidGlassBackdropHub.Snapshot? source = null;
                Rect screenDip = Rect.Empty;
                try
                {
                    bool targetStillOpen = (popup == null || popup.IsOpen) &&
                                           (window == null || window.IsVisible);
                    if (_loaded && IsEnvironmentAllowed && targetStillOpen)
                    {
                        screenDip = GetLayerScreenRectDip();
                        Int32Rect? physical = GetLayerPhysicalRect();
                        if (physical.HasValue && screenDip.Width > 4 && screenDip.Height > 4)
                        {
                            BitmapSource? captured = LiquidGlassBackdropHub.CaptureScreenPixels(physical.Value, 512);
                            if (captured != null)
                                source = new LiquidGlassBackdropHub.Snapshot(captured, screenDip, DateTime.UtcNow.Ticks);
                        }
                    }
                }
                finally
                {
                    try { hideTarget.Opacity = oldOpacity; } catch { }
                    _screenCapturePending = false;
                }

                if (source != null && _loaded && IsEnvironmentAllowed)
                {
                    _screenSource = source;
                    ActivateScreen(source);
                }
                else if (_loaded && IsEnvironmentAllowed)
                {
                    // Capture can fail on some remote / protected desktops; keep the
                    // wallpaper-backed refraction or let the legacy gradient rim remain.
                    ActivateWallpaper();
                }
            }));
        }));
        return true;
    }

    private void EnsureEffect()
    {
        if (_effect != null) return;
        _effect = new LiquidGlassRefractionEffect();
        Effect = _effect;
        _brush = new ImageBrush
        {
            Stretch = Stretch.Fill,
            AlignmentX = AlignmentX.Center,
            AlignmentY = AlignmentY.Center
        };
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.Linear);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        if (_brush is null || ActualWidth < 1 || ActualHeight < 1) return;
        drawingContext.DrawRectangle(_brush, null, new Rect(0, 0, ActualWidth, ActualHeight));
    }

    private void UpdateEffectParameters()
    {
        if (_effect is null) return;
        _effect.ElementSize = new Size(Math.Max(4, ActualWidth), Math.Max(4, ActualHeight));
        _effect.ShapeParams = new Point4D(CornerRadius, Exponent, BevelWidth, RefractStrength);
        _effect.OpticalParams = new Point4D(Dispersion, Shine, EdgeAlpha, DomeSheen);
        _effect.PointerState = new Point4D(_currentU, _currentV, _currentWeight, 0);
        _effect.TintColor = TintColor;
    }

    private void UpdateTint()
    {
        double op = Math.Clamp(FrostedNoiseHelper.ActiveGlassOpacity, 0.45, 0.95);
        double scale = Math.Clamp(op / 0.72, 0.75, 1.22);
        byte alpha = Layer switch
        {
            GlassDepthLayer.L1 => (byte)Math.Clamp((int)Math.Round(0x62 * scale), 0x40, 0xB4),
            GlassDepthLayer.L2 => (byte)Math.Clamp((int)Math.Round(0x86 * scale), 0x5C, 0xC8),
            _ => (byte)Math.Clamp((int)Math.Round(0xD0 * scale), 0xB8, 0xF0)
        };
        TintColor = Color.FromArgb(alpha, 0x23, 0x28, 0x33);
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateEffectParameters();
        if (!_allowed) return;
        if (_usingScreenSource)
            ActivateScreen(_screenSource);
        else
            ActivateWallpaper();
    }

    private void OnLayoutUpdated(object? sender, EventArgs e)
    {
        if (!_allowed || !_loaded || _usingScreenSource) return;
        if (ActualWidth < 2 || ActualHeight < 2) return;
        Rect screen = GetLayerScreenRectDip();
        if (screen.IsEmpty) return;
        if (!_lastWallpaperRect.IsEmpty &&
            Math.Abs(screen.X - _lastWallpaperRect.X) < 0.35 &&
            Math.Abs(screen.Y - _lastWallpaperRect.Y) < 0.35 &&
            Math.Abs(screen.Width - _lastWallpaperRect.Width) < 0.35 &&
            Math.Abs(screen.Height - _lastWallpaperRect.Height) < 0.35)
            return;
        ActivateWallpaper();
    }

    private void ActivateWallpaper()
    {
        if (!_allowed)
        {
            Deactivate();
            return;
        }

        var snap = LiquidGlassBackdropHub.Current;
        if (snap is null)
        {
            Deactivate();
            return;
        }

        Rect screen = GetLayerScreenRectDip();
        if (screen.IsEmpty || screen.Width < 2 || screen.Height < 2)
        {
            Deactivate();
            return;
        }

        Rect intersect = Rect.Intersect(screen, snap.BoundsDip);
        // The viewbox maps one rectangle to the whole element. Require the entire surface
        // to be on the published primary display; otherwise let the CPU rim fallback run.
        if (intersect.IsEmpty ||
            intersect.Width < screen.Width - 1.0 ||
            intersect.Height < screen.Height - 1.0)
        {
            Deactivate();
            return;
        }

        double pxScaleX = snap.Pixels.PixelWidth / snap.BoundsDip.Width;
        double pxScaleY = snap.Pixels.PixelHeight / snap.BoundsDip.Height;
        var viewbox = new Rect(
            (screen.X - snap.BoundsDip.X) * pxScaleX,
            (screen.Y - snap.BoundsDip.Y) * pxScaleY,
            screen.Width * pxScaleX,
            screen.Height * pxScaleY);

        EnsureEffect();
        if (_brush is null) return;
        _brush.ImageSource = snap.Pixels;
        _brush.ViewboxUnits = BrushMappingMode.Absolute;
        _brush.Viewbox = viewbox;
        _usingScreenSource = false;
        _lastWallpaperRect = screen;
        UpdateTint();
        UpdateEffectParameters();
        ShowLayer();
    }

    private void ActivateScreen(LiquidGlassBackdropHub.Snapshot? source)
    {
        if (!_allowed || source is null)
        {
            if (_allowed) ActivateWallpaper();
            else Deactivate();
            return;
        }
        EnsureEffect();
        if (_brush is null) return;
        _brush.ImageSource = source.Pixels;
        _brush.ViewboxUnits = BrushMappingMode.RelativeToBoundingBox;
        _brush.Viewbox = new Rect(0, 0, 1, 1);
        _usingScreenSource = true;
        _lastWallpaperRect = Rect.Empty;
        UpdateTint();
        UpdateEffectParameters();
        ShowLayer();
    }

    private void ShowLayer()
    {
        if (_effect is null || _brush is null) return;
        InvalidateVisual();
        Visibility = Visibility.Visible;
        if (Effect is null) Effect = _effect;
        _effect.ElementSize = new Size(Math.Max(4, ActualWidth), Math.Max(4, ActualHeight));
        if (IsActive) return;
        IsActive = true;
        IsActiveChanged?.Invoke(this, EventArgs.Empty);
    }

    private void Deactivate()
    {
        Visibility = Visibility.Hidden;
        _usingScreenSource = false;
        _lastWallpaperRect = Rect.Empty;
        ResetPointerInstant();
        if (!IsActive) return;
        IsActive = false;
        IsActiveChanged?.Invoke(this, EventArgs.Empty);
    }

    private Rect GetLayerScreenRectDip()
    {
        if (ActualWidth < 2 || ActualHeight < 2) return Rect.Empty;
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget is null) return Rect.Empty;
        try
        {
            Point tl = PointToScreen(new Point(0, 0));
            Point br = PointToScreen(new Point(ActualWidth, ActualHeight));
            Matrix fromDevice = source.CompositionTarget.TransformFromDevice;
            Point tlDip = fromDevice.Transform(tl);
            Point brDip = fromDevice.Transform(br);
            var rect = new Rect(tlDip, brDip);
            return rect.Width > 0 && rect.Height > 0 ? rect : Rect.Empty;
        }
        catch
        {
            return Rect.Empty;
        }
    }

    private Int32Rect? GetLayerPhysicalRect()
    {
        if (ActualWidth < 2 || ActualHeight < 2) return null;
        try
        {
            Point tl = PointToScreen(new Point(0, 0));
            Point br = PointToScreen(new Point(ActualWidth, ActualHeight));
            int x = (int)Math.Floor(Math.Min(tl.X, br.X));
            int y = (int)Math.Floor(Math.Min(tl.Y, br.Y));
            int w = (int)Math.Ceiling(Math.Abs(br.X - tl.X));
            int h = (int)Math.Ceiling(Math.Abs(br.Y - tl.Y));
            return w < 4 || h < 4 ? null : new Int32Rect(x, y, w, h);
        }
        catch
        {
            return null;
        }
    }

    private void HookPointerRoot()
    {
        var root = PresentationSource.FromVisual(this)?.RootVisual as FrameworkElement;
        if (root is null || ReferenceEquals(_pointerRoot, root)) return;
        UnhookPointerRoot();
        _pointerRoot = root;
        _pointerRoot.PreviewMouseMove += OnPointerRootMouseMove;
        _pointerRoot.MouseLeave += OnPointerRootMouseLeave;
    }

    private void UnhookPointerRoot()
    {
        if (_pointerRoot is null) return;
        _pointerRoot.PreviewMouseMove -= OnPointerRootMouseMove;
        _pointerRoot.MouseLeave -= OnPointerRootMouseLeave;
        _pointerRoot = null;
    }

    private void OnPointerRootMouseMove(object sender, MouseEventArgs e)
    {
        if (!_allowed || !_loaded || !IsActive) return;
        Point p = e.GetPosition(this);
        bool inside = p.X >= 0 && p.Y >= 0 && p.X <= ActualWidth && p.Y <= ActualHeight;
        if (!inside)
        {
            if (_targetWeight > 0) SetPointerTarget(_targetU, _targetV, 0);
            return;
        }
        SetPointerTarget(
            Math.Clamp(p.X / Math.Max(1.0, ActualWidth), 0.0, 1.0),
            Math.Clamp(p.Y / Math.Max(1.0, ActualHeight), 0.0, 1.0),
            1.0);
    }

    private void OnPointerRootMouseLeave(object sender, MouseEventArgs e)
    {
        if (_allowed && _loaded && IsActive && _targetWeight > 0)
            SetPointerTarget(_targetU, _targetV, 0);
    }

    private void SetPointerTarget(double u, double v, double weight)
    {
        _targetU = u;
        _targetV = v;
        _targetWeight = weight;
        if (_effect is null) return;

        SpringSpec spec = new(0.22, 0.02);
        TaoMotion.SpringTo(this, "liquid-light-u", spec, _currentU, u, value =>
        {
            _currentU = value;
            _effect.PointerState = new Point4D(_currentU, _currentV, _currentWeight, 0);
        });
        TaoMotion.SpringTo(this, "liquid-light-v", spec, _currentV, v, value =>
        {
            _currentV = value;
            _effect.PointerState = new Point4D(_currentU, _currentV, _currentWeight, 0);
        });
        TaoMotion.SpringTo(this, "liquid-light-w", spec, _currentWeight, weight, value =>
        {
            _currentWeight = value;
            _effect.PointerState = new Point4D(_currentU, _currentV, _currentWeight, 0);
        });
    }

    private void ResetPointerInstant()
    {
        _targetWeight = 0;
        _currentWeight = 0;
        if (_effect is null) return;
        _effect.PointerState = new Point4D(_currentU, _currentV, 0, 0);
        var snap = new SpringSpec(0, 0);
        TaoMotion.SpringTo(this, "liquid-light-w", snap, _currentWeight, 0, value => _currentWeight = value);
    }

    private static Popup? FindPopupAncestor(DependencyObject start)
    {
        DependencyObject? node = start;
        while (node != null)
        {
            if (node is Popup popup) return popup;
            DependencyObject? parent = LogicalTreeHelper.GetParent(node);
            if (parent == null)
            {
                node = VisualTreeHelper.GetParent(node);
            }
            else
            {
                node = parent;
            }
        }
        return null;
    }
}
