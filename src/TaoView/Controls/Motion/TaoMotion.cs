using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Brush = System.Windows.Media.Brush;
using Button = System.Windows.Controls.Button;
using ButtonBase = System.Windows.Controls.Primitives.ButtonBase;
using Color = System.Windows.Media.Color;
using Control = System.Windows.Controls.Control;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using MouseEventHandler = System.Windows.Input.MouseEventHandler;
using Point = System.Windows.Point;
using SystemColors = System.Windows.SystemColors;

namespace TaoView.Controls.Motion;

public enum TaoDuration
{
    Micro,
    Snappy,
    Fluid,
    Expressive
}

/// <summary>
/// Closed-form damped harmonic oscillator specification (calibrated to WWDC25 Liquid Glass springs).
/// </summary>
public readonly record struct SpringSpec(double DurationSeconds, double Bounce)
{
    public double Omega => DurationSeconds > 1e-6 ? (2.0 * Math.PI / DurationSeconds) : 0.0;

    public double Zeta => Bounce >= 0.0
        ? Math.Max(0.05, 1.0 - Bounce)
        : 1.0 / Math.Max(0.05, 1.0 + Bounce);

    public (double NextPos, double NextVel) Sample(double pos, double vel, double target, double dt)
    {
        if (DurationSeconds <= 1e-6) return (target, 0.0);
        if (dt <= 0.0) return (pos, vel);

        double w = Omega;
        double zeta = Zeta;
        double x0 = pos - target;
        double x, v;

        if (Math.Abs(zeta - 1.0) < 1e-4)
        {
            double e = Math.Exp(-w * dt);
            double c = vel + w * x0;
            x = (x0 + c * dt) * e;
            v = (vel - w * c * dt) * e;
        }
        else if (zeta < 1.0)
        {
            double wd = w * Math.Sqrt(1.0 - zeta * zeta);
            double e = Math.Exp(-zeta * w * dt);
            double b = (vel + zeta * w * x0) / wd;
            double cos = Math.Cos(wd * dt);
            double sin = Math.Sin(wd * dt);
            x = e * (x0 * cos + b * sin);
            v = e * ((b * wd - x0 * zeta * w) * cos - (x0 * wd + b * zeta * w) * sin);
        }
        else
        {
            double s = Math.Sqrt(zeta * zeta - 1.0);
            double r1 = -w * (zeta - s);
            double r2 = -w * (zeta + s);
            double c2 = (vel - r1 * x0) / (r2 - r1);
            double c1 = x0 - c2;
            double e1 = Math.Exp(r1 * dt);
            double e2 = Math.Exp(r2 * dt);
            x = c1 * e1 + c2 * e2;
            v = c1 * r1 * e1 + c2 * r2 * e2;
        }

        return (target + x, v);
    }
}

/// <summary>
/// Interruptible 1D analytical spring state preserving velocity on mid-flight retargeting
/// and settling cleanly to exact target with zero idle CPU wakeups.
/// </summary>
public struct AnalyticSpring1D
{
    public double Pos { get; private set; }
    public double Vel { get; private set; }
    public double Target { get; private set; }
    public bool IsSettled { get; private set; }
    public double PosEps { get; }
    public double VelEps { get; }

    private AnalyticSpring1D(double value, double posEps, double velEps)
    {
        Pos = value;
        Vel = 0.0;
        Target = value;
        IsSettled = true;
        PosEps = posEps;
        VelEps = velEps;
    }

    public static AnalyticSpring1D Create(double value, double posEps = 0.05, double velEps = 0.5) =>
        new(value, posEps, velEps);

    public static AnalyticSpring1D Normalized(double value) =>
        new(value, 0.0015, 0.015);

    public void Snap(double value)
    {
        Pos = value;
        Vel = 0.0;
        Target = value;
        IsSettled = true;
    }

    public void Retarget(double target)
    {
        Target = target;
        if (Math.Abs(Pos - target) > PosEps || Math.Abs(Vel) > VelEps)
        {
            IsSettled = false;
        }
        else
        {
            Pos = target;
            Vel = 0.0;
            IsSettled = true;
        }
    }

    public bool Step(SpringSpec spring, double dt)
    {
        if (IsSettled || dt <= 0.0) return false;
        var (nextPos, nextVel) = spring.Sample(Pos, Vel, Target, dt);
        if (Math.Abs(nextPos - Target) <= PosEps && Math.Abs(nextVel) <= VelEps)
        {
            Pos = Target;
            Vel = 0.0;
            IsSettled = true;
        }
        else
        {
            Pos = nextPos;
            Vel = nextVel;
        }
        return true;
    }

    public void SetTargetWithMotion(double target, bool motionEnabled)
    {
        if (!motionEnabled) Snap(target);
        else Retarget(target);
    }

    public bool StepWithMotion(SpringSpec spring, double dt, bool motionEnabled)
    {
        if (!motionEnabled)
        {
            bool changed = !IsSettled || Math.Abs(Pos - Target) > 0.0 || Vel != 0.0;
            Snap(Target);
            return changed;
        }
        return Step(spring, dt);
    }
}

/// <summary>
/// Unified Apple-grade GPU-composited motion &amp; micro-interaction kernel for TaoView (#258 / Wave 4 Round 2 hardened):
/// - Thread-safe Reduce Motion caching (_cachedMotionEnabled) so ThreadPool callers never allocate implicit Dispatchers.
/// - Single source of truth for duration tokens (120/190/260/420ms) and frozen easing curves.
/// - Strictly animates GPU-only properties (Opacity, RenderTransform, Color) — zero layout thrash.
/// - 100% interruptible via SnapshotAndReplace + per-channel monotonic tokens + CancelSnap residual folding;
///   registers Completed BEFORE BeginAnimation and releases all HoldEnd clocks on completion (0.00% idle CPU).
/// - Provides reopen-proof Popup toggles, 1:1 drag-release SnapCanvasElement/CancelSnap, tactile PressScale,
///   EnableSwitchMotion (visible/collapsed-tab safe), SpinOnce, ShakeHorizontal, unified FlashButtonFeedback +
///   ArmOrExecute state machine (immune to key-repeat, mouse double-click &lt;350ms, &amp; timer collisions),
///   leak-free BindMenuItemConfirm, HC-Black/HC-White readable reversible High Contrast fallback, and DPI clamping.
/// </summary>
public static class TaoMotion
{
    private static readonly PowerEase FrozenEaseOut;
    private static readonly CubicEase FrozenEaseIn;
    private static readonly BackEase FrozenSpringSoft;

    private static readonly SolidColorBrush FeedbackSuccessBrush = CreateFrozenBrush(0xFF, 0x3A, 0xD2, 0x9F);
    private static readonly SolidColorBrush ConfirmDangerFgBrush = CreateFrozenBrush(0xFF, 0xFF, 0x6B, 0x6B);
    private static readonly SolidColorBrush ConfirmDangerBgBrush = CreateFrozenBrush(0x36, 0xE5, 0x48, 0x4D);
    private static readonly SolidColorBrush ConfirmDangerBorderBrush = CreateFrozenBrush(0x88, 0xFF, 0x5E, 0x5E);
    private static readonly SolidColorBrush AmberWarnBorderBrush = CreateFrozenBrush(0xD8, 0xF2, 0xBE, 0x00);
    private static readonly SolidColorBrush HighContrastDarkBgBrush = CreateFrozenBrush(0xFF, 0x0A, 0x0A, 0x0D);

    private static volatile bool _cachedMotionEnabled = SystemParameters.ClientAreaAnimation;
    private static bool? _motionOverrideForTest;
    private static bool? _highContrastOverrideForTest;
    internal static Color? HighContrastWindowColorOverrideForTests;
    internal static int MinConfirmDwellMs = 350;

    private static readonly object HighContrastLock = new();
    private static readonly List<WeakReference<Border>> HighContrastSurfaces = new();

    /// <summary>
    /// WPF 4.5+ static property change notification enabling `{Binding Path=(motion:TaoMotion.IsMotionEnabled)}`
    /// in XAML ControlTemplate MultiDataTriggers and live control listeners (MagicGifImage / FluidOrbControl).
    /// </summary>
    public static event EventHandler<PropertyChangedEventArgs>? StaticPropertyChanged;

    static TaoMotion()
    {
        FrozenEaseOut = new PowerEase { Power = 3.6, EasingMode = EasingMode.EaseOut };
        FrozenEaseOut.Freeze();

        FrozenEaseIn = new CubicEase { EasingMode = EasingMode.EaseIn };
        FrozenEaseIn.Freeze();

        FrozenSpringSoft = new BackEase { Amplitude = 0.22, EasingMode = EasingMode.EaseOut };
        FrozenSpringSoft.Freeze();

        if (Dispatcher.FromThread(Thread.CurrentThread) is not null)
        {
            _cachedMotionEnabled = SystemParameters.ClientAreaAnimation && (RenderCapability.Tier >> 16) > 0;
        }

        SystemParameters.StaticPropertyChanged += OnSystemParametersStaticPropertyChanged;
    }

    private static void OnSystemParametersStaticPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.ClientAreaAnimation))
        {
            if (Dispatcher.FromThread(Thread.CurrentThread) is not null)
                _cachedMotionEnabled = SystemParameters.ClientAreaAnimation && (RenderCapability.Tier >> 16) > 0;
            else
                _cachedMotionEnabled = SystemParameters.ClientAreaAnimation;

            RaiseStaticPropertyChanged(nameof(IsMotionEnabled));
        }
        else if (e.PropertyName == nameof(SystemParameters.HighContrast))
        {
            RefreshAllHighContrastSurfaces();
        }
    }

    private static void RaiseStaticPropertyChanged(string propertyName)
    {
        StaticPropertyChanged?.Invoke(null, new PropertyChangedEventArgs(propertyName));
    }

    /// <summary>
    /// True when Windows client-area animations are enabled and WPF hardware rendering tier &gt; 0.
    /// Claude P1-V2: Safe to read from ThreadPool threads (e.g. GenieService._fgSnapshotTimer) without
    /// touching RenderCapability.Tier and implicitly creating a leaked Dispatcher/MediaContext!
    /// </summary>
    public static bool IsMotionEnabled
    {
        get
        {
            if (_motionOverrideForTest.HasValue)
                return _motionOverrideForTest.Value;

            if (Dispatcher.FromThread(Thread.CurrentThread) is not null)
            {
                bool live = SystemParameters.ClientAreaAnimation && (RenderCapability.Tier >> 16) > 0;
                _cachedMotionEnabled = live;
                return live;
            }

            return _cachedMotionEnabled;
        }
    }

    /// <summary>
    /// True when Windows client-area animations are enabled (without disabling lightweight 2D transforms on RDP Tier-0).
    /// </summary>
    public static bool IsClientAreaAnimationEnabled =>
        _motionOverrideForTest ?? SystemParameters.ClientAreaAnimation;

    internal static bool IsHighContrastActive =>
        _highContrastOverrideForTest ?? SystemParameters.HighContrast;

    internal static void SetMotionOverrideForTests(bool? enabled)
    {
        _motionOverrideForTest = enabled;
        RaiseStaticPropertyChanged(nameof(IsMotionEnabled));
    }

    internal static void SetHighContrastOverrideForTests(bool? enabled)
    {
        _highContrastOverrideForTest = enabled;
        RefreshAllHighContrastSurfaces();
    }

    public static TimeSpan Duration(TaoDuration token) => token switch
    {
        TaoDuration.Micro => TimeSpan.FromMilliseconds(120),
        TaoDuration.Snappy => TimeSpan.FromMilliseconds(190),
        TaoDuration.Fluid => TimeSpan.FromMilliseconds(260),
        TaoDuration.Expressive => TimeSpan.FromMilliseconds(420),
        _ => TimeSpan.FromMilliseconds(190)
    };

    public static IEasingFunction EaseOut => FrozenEaseOut;
    public static IEasingFunction EaseIn => FrozenEaseIn;
    public static IEasingFunction SpringSoft => FrozenSpringSoft;

    // WWDC25 calibrated analytic spring presets (aligned with macOS 27 / WindowsEx)
    public static readonly SpringSpec SpringDockEnvelope = new(0.16, 0.05);
    public static readonly SpringSpec SpringDockAutoHide = new(0.26, 0.0);
    public static readonly SpringSpec SpringDockTooltipGlide = new(0.14, 0.0);
    public static readonly SpringSpec SpringPanelPop = new(0.20, 0.08);
    public static readonly SpringSpec SpringPressDown = new(0.10, 0.0);
    public static readonly SpringSpec SpringPressRelease = new(0.090, 0.0);
    public const int ReduceMotionFadeMs = 75;

    private static SolidColorBrush CreateFrozenBrush(byte a, byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        br.Freeze();
        return br;
    }

    #region Internal Per-Channel Tokens & Transform Rig Helpers

    private static readonly DependencyProperty StageTokenProperty =
        DependencyProperty.RegisterAttached("StageToken", typeof(int), typeof(TaoMotion), new PropertyMetadata(0));

    private static readonly DependencyProperty OpacityTokenProperty =
        DependencyProperty.RegisterAttached("OpacityToken", typeof(int), typeof(TaoMotion), new PropertyMetadata(0));

    private static readonly DependencyProperty ScaleTokenProperty =
        DependencyProperty.RegisterAttached("ScaleToken", typeof(int), typeof(TaoMotion), new PropertyMetadata(0));

    private static readonly DependencyProperty SpinTokenProperty =
        DependencyProperty.RegisterAttached("SpinToken", typeof(int), typeof(TaoMotion), new PropertyMetadata(0));

    private static readonly DependencyProperty ShakeTokenProperty =
        DependencyProperty.RegisterAttached("ShakeToken", typeof(int), typeof(TaoMotion), new PropertyMetadata(0));

    private static int NextToken(DependencyObject obj, DependencyProperty tokenProperty)
    {
        int next = unchecked((int)obj.GetValue(tokenProperty) + 1);
        obj.SetValue(tokenProperty, next);
        return next;
    }

    private static bool IsTokenCurrent(DependencyObject obj, DependencyProperty tokenProperty, int token) =>
        (int)obj.GetValue(tokenProperty) == token;

    private sealed class MotionTransformRig
    {
        public required ScaleTransform Scale { get; init; }
        public required TranslateTransform Translate { get; init; }
        public required RotateTransform Rotate { get; init; }
    }

    private static readonly DependencyProperty TransformRigProperty =
        DependencyProperty.RegisterAttached("TransformRig", typeof(MotionTransformRig), typeof(TaoMotion), new PropertyMetadata(null));

    private static bool IsTransformAttached(Transform? root, Transform target)
    {
        if (root is null) return false;
        if (ReferenceEquals(root, target)) return true;
        if (root is TransformGroup tg)
        {
            foreach (var child in tg.Children)
            {
                if (IsTransformAttached(child, target)) return true;
            }
        }
        return false;
    }

    private static void AttachTransformsToElement(UIElement element, params Transform[] transforms)
    {
        var current = element.RenderTransform;
        if (current is TransformGroup group && !group.IsFrozen)
        {
            foreach (var t in transforms)
                group.Children.Add(t);
        }
        else
        {
            var newGroup = new TransformGroup();
            if (current is not null && current != Transform.Identity)
                newGroup.Children.Add(current);
            foreach (var t in transforms)
                newGroup.Children.Add(t);
            element.RenderTransform = newGroup;
        }
    }

    private static MotionTransformRig EnsureTransformRig(UIElement element, Point? defaultOrigin = null)
    {
        if (element.GetValue(TransformRigProperty) is MotionTransformRig existing)
        {
            // R21: verify external code hasn't replaced RenderTransform
            if (!IsTransformAttached(element.RenderTransform, existing.Translate))
            {
                AttachTransformsToElement(element, existing.Scale, existing.Rotate, existing.Translate);
            }
            if (defaultOrigin.HasValue)
                element.RenderTransformOrigin = defaultOrigin.Value;
            return existing;
        }

        var rig = new MotionTransformRig
        {
            Scale = new ScaleTransform(1.0, 1.0),
            Rotate = new RotateTransform(0.0),
            Translate = new TranslateTransform(0.0, 0.0)
        };

        AttachTransformsToElement(element, rig.Scale, rig.Rotate, rig.Translate);

        if (defaultOrigin.HasValue)
        {
            element.RenderTransformOrigin = defaultOrigin.Value;
        }
        else if (element.RenderTransformOrigin == new Point(0, 0))
        {
            element.RenderTransformOrigin = new Point(0.5, 0.5);
        }

        element.SetValue(TransformRigProperty, rig);
        return rig;
    }

    /// <summary>
    /// R21: Narrow per-channel clock clearing so stage transitions (Opacity/Scale/Translate)
    /// never wipe unrelated Rotate (SpinOnce) animations on the same element.
    /// </summary>
    private static void ClearStageClocks(
        UIElement element,
        MotionTransformRig rig,
        bool clearOpacity = true,
        bool clearScale = true,
        bool clearTranslate = true,
        bool resetToIdentity = false)
    {
        if (clearOpacity)
            element.BeginAnimation(UIElement.OpacityProperty, null);
        if (clearScale)
        {
            rig.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            rig.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            if (resetToIdentity)
            {
                rig.Scale.ScaleX = 1.0;
                rig.Scale.ScaleY = 1.0;
            }
        }
        if (clearTranslate)
        {
            rig.Translate.BeginAnimation(TranslateTransform.XProperty, null);
            rig.Translate.BeginAnimation(TranslateTransform.YProperty, null);
            if (resetToIdentity)
            {
                rig.Translate.X = 0.0;
                rig.Translate.Y = 0.0;
            }
        }
    }

    #endregion

    #region 1. Attached Tactile PressScale & ToggleSwitch Motion

    public static readonly DependencyProperty PressScaleProperty =
        DependencyProperty.RegisterAttached(
            "PressScale",
            typeof(double),
            typeof(TaoMotion),
            new PropertyMetadata(1.0, OnPressScaleChanged));

    public static double GetPressScale(DependencyObject obj) => (double)obj.GetValue(PressScaleProperty);
    public static void SetPressScale(DependencyObject obj, double value) => obj.SetValue(PressScaleProperty, value);

    private static readonly DependencyProperty PressRigProperty =
        DependencyProperty.RegisterAttached("PressRig", typeof(ScaleTransform), typeof(TaoMotion), new PropertyMetadata(null));

    private static readonly DependencyProperty IsPressDownProperty =
        DependencyProperty.RegisterAttached("IsPressDown", typeof(bool), typeof(TaoMotion), new PropertyMetadata(false));

    private static readonly DependencyProperty PressTokenProperty =
        DependencyProperty.RegisterAttached("PressToken", typeof(int), typeof(TaoMotion), new PropertyMetadata(0));

    private static void OnPressScaleChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UIElement el) return;

        el.PreviewMouseLeftButtonDown -= OnPressDown;
        el.PreviewMouseLeftButtonUp -= OnPressUp;
        el.MouseLeave -= OnPressLeave;
        el.LostMouseCapture -= OnPressLostCapture;
        if (el is FrameworkElement fe)
            fe.Unloaded -= OnPressUnloaded;

        double targetScale = e.NewValue is double v ? v : 1.0;
        if (targetScale > 0.5 && targetScale < 0.999)
        {
            el.PreviewMouseLeftButtonDown += OnPressDown;
            el.PreviewMouseLeftButtonUp += OnPressUp;
            el.MouseLeave += OnPressLeave;
            el.LostMouseCapture += OnPressLostCapture;
            if (el is FrameworkElement fe2)
                fe2.Unloaded += OnPressUnloaded;
        }
        else
        {
            // R21: Reset any active pressed scale when PressScale is disabled/returned to 1.0
            ResetPressTransformImmediate(el);
        }
    }

    private static void ResetPressTransformImmediate(UIElement el)
    {
        el.SetValue(IsPressDownProperty, false);
        NextToken(el, PressTokenProperty);
        if (el.GetValue(PressRigProperty) is ScaleTransform st)
        {
            st.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            st.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            st.ScaleX = 1.0;
            st.ScaleY = 1.0;
        }
    }

    private static ScaleTransform EnsurePressScaleTransform(UIElement el)
    {
        if (el.GetValue(PressRigProperty) is ScaleTransform existing)
        {
            if (!IsTransformAttached(el.RenderTransform, existing))
                AttachTransformsToElement(el, existing);
            return existing;
        }

        var st = new ScaleTransform(1.0, 1.0);
        AttachTransformsToElement(el, st);

        if (el.RenderTransformOrigin == new Point(0, 0))
            el.RenderTransformOrigin = new Point(0.5, 0.5);

        el.SetValue(PressRigProperty, st);
        return st;
    }

    private static void OnPressDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not UIElement el || !el.IsEnabled || !IsMotionEnabled) return;
        double target = Math.Clamp(GetPressScale(el), 0.85, 0.995);
        el.SetValue(IsPressDownProperty, true);

        NextToken(el, PressTokenProperty);

        var st = EnsurePressScaleTransform(el);
        var dur = TimeSpan.FromMilliseconds(95);
        var animX = new DoubleAnimation(target, dur) { EasingFunction = EaseOut };
        var animY = new DoubleAnimation(target, dur) { EasingFunction = EaseOut };
        st.BeginAnimation(ScaleTransform.ScaleXProperty, animX, HandoffBehavior.SnapshotAndReplace);
        st.BeginAnimation(ScaleTransform.ScaleYProperty, animY, HandoffBehavior.SnapshotAndReplace);
    }

    private static void OnPressUp(object sender, MouseButtonEventArgs e) => ReleasePress(sender as UIElement);
    private static void OnPressLeave(object sender, MouseEventArgs e) => ReleasePress(sender as UIElement);
    private static void OnPressLostCapture(object sender, MouseEventArgs e) => ReleasePress(sender as UIElement);

    private static void OnPressUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is UIElement el)
            ResetPressTransformImmediate(el);
    }

    private static void ReleasePress(UIElement? el)
    {
        if (el is null || !(bool)el.GetValue(IsPressDownProperty)) return;
        el.SetValue(IsPressDownProperty, false);

        if (el.GetValue(PressRigProperty) is not ScaleTransform st) return;

        int tok = NextToken(el, PressTokenProperty);

        if (!IsMotionEnabled)
        {
            st.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            st.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            st.ScaleX = 1.0;
            st.ScaleY = 1.0;
            return;
        }

        var dur = TimeSpan.FromMilliseconds(145);
        var animX = new DoubleAnimation(1.0, dur) { EasingFunction = EaseOut };
        var animY = new DoubleAnimation(1.0, dur) { EasingFunction = EaseOut };
        animX.Completed += (_, _) =>
        {
            if (!IsTokenCurrent(el, PressTokenProperty, tok)) return;
            st.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            st.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            st.ScaleX = 1.0;
            st.ScaleY = 1.0;
        };
        st.BeginAnimation(ScaleTransform.ScaleXProperty, animX, HandoffBehavior.SnapshotAndReplace);
        st.BeginAnimation(ScaleTransform.ScaleYProperty, animY, HandoffBehavior.SnapshotAndReplace);
    }

    // --- ToggleSwitch Motion (R07 + P1-5 + Claude P1-1 collapsed-tab safe & zero HoldEnd clocks) ---

    public static readonly DependencyProperty EnableSwitchMotionProperty =
        DependencyProperty.RegisterAttached(
            "EnableSwitchMotion",
            typeof(bool),
            typeof(TaoMotion),
            new PropertyMetadata(false, OnEnableSwitchMotionChanged));

    public static bool GetEnableSwitchMotion(DependencyObject obj) => (bool)obj.GetValue(EnableSwitchMotionProperty);
    public static void SetEnableSwitchMotion(DependencyObject obj, bool value) => obj.SetValue(EnableSwitchMotionProperty, value);

    private static readonly DependencyProperty SwitchTokenProperty =
        DependencyProperty.RegisterAttached("SwitchToken", typeof(int), typeof(TaoMotion), new PropertyMetadata(0));

    private static void OnEnableSwitchMotionChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ToggleButton tb) return;

        tb.Loaded -= OnSwitchLoaded;
        tb.Unloaded -= OnSwitchUnloaded;
        tb.IsVisibleChanged -= OnSwitchIsVisibleChanged;
        tb.Checked -= OnSwitchToggled;
        tb.Unchecked -= OnSwitchToggled;

        if (e.NewValue is true)
        {
            tb.Loaded += OnSwitchLoaded;
            tb.Unloaded += OnSwitchUnloaded;
            tb.IsVisibleChanged += OnSwitchIsVisibleChanged;
            tb.Checked += OnSwitchToggled;
            tb.Unchecked += OnSwitchToggled;

            if (tb.IsLoaded)
            {
                tb.ApplyTemplate();
                SyncSwitchThumb(tb, animate: false);
            }
        }
    }

    private static void OnSwitchLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton tb)
        {
            tb.ApplyTemplate();
            SyncSwitchThumb(tb, animate: false);
        }
    }

    private static void OnSwitchIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        // Claude P1-1: Collapsed tabs/panels defer ControlTemplate application until first becoming visible!
        if (sender is ToggleButton tb && e.NewValue is true)
        {
            tb.ApplyTemplate();
            SyncSwitchThumb(tb, animate: false);
        }
    }

    private static void OnSwitchUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton tb)
            SyncSwitchThumb(tb, animate: false);
    }

    private static void OnSwitchToggled(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton tb)
        {
            if (tb.IsVisible)
                tb.ApplyTemplate();
            SyncSwitchThumb(tb, animate: tb.IsLoaded && tb.IsVisible);
        }
    }

    private static void SyncSwitchThumb(ToggleButton tb, bool animate)
    {
        if (tb.Template?.FindName("ThumbOffset", tb) is not TranslateTransform tx)
            return;

        double targetX = tb.IsChecked == true ? 20.0 : 0.0;
        int tok = NextToken(tb, SwitchTokenProperty);

        if (!animate || !IsMotionEnabled)
        {
            tx.BeginAnimation(TranslateTransform.XProperty, null);
            tx.X = targetX;
            return;
        }

        var anim = new DoubleAnimation(targetX, Duration(TaoDuration.Snappy))
        {
            EasingFunction = SpringSoft
        };
        anim.Completed += (_, _) =>
        {
            if (!IsTokenCurrent(tb, SwitchTokenProperty, tok)) return;
            tx.BeginAnimation(TranslateTransform.XProperty, null);
            tx.X = targetX;
        };
        tx.BeginAnimation(TranslateTransform.XProperty, anim, HandoffBehavior.SnapshotAndReplace);
    }

    #endregion

    #region 2. Reopen-Proof Popup Toggle + Directional Open / Close

    private sealed class PopupBindingState
    {
        public long LastClosedTickMs;
        public long SwallowedDownTickMs;
        public bool SuppressNextUp;
        public bool IsClosingAnimated;
        public Border? Surface;
        public double OffsetY = -5.0;
        public Action<bool>? OnOpenStateChanged;

        // Track previous trigger handlers so repeated BindPopupToggle calls are idempotent (R21)
        public UIElement? BoundTrigger;
        public MouseButtonEventHandler? DownHandler;
        public RoutedEventHandler? ClickHandler;
        public MouseButtonEventHandler? UpHandler;
        public MouseEventHandler? LostCaptureHandler;
    }

    private static readonly DependencyProperty PopupStateProperty =
        DependencyProperty.RegisterAttached("PopupState", typeof(PopupBindingState), typeof(TaoMotion), new PropertyMetadata(null));

    private static PopupBindingState EnsurePopupState(Popup popup)
    {
        if (popup.GetValue(PopupStateProperty) is PopupBindingState existing)
            return existing;

        var state = new PopupBindingState();
        popup.SetValue(PopupStateProperty, state);

        // R16: unify open/close active-state notifications on Popup.Opened / Popup.Closed
        // so both BindPopupToggle and direct OpenPopup (e.g. QuickPanel -> NetworkPopup) sync trigger highlight.
        popup.Opened += (_, _) =>
        {
            state.IsClosingAnimated = false;
            state.OnOpenStateChanged?.Invoke(true);
        };

        popup.Closed += (_, _) =>
        {
            state.LastClosedTickMs = Environment.TickCount64;
            state.IsClosingAnimated = false;
            state.SuppressNextUp = false;
            if (state.Surface is not null)
            {
                NextToken(state.Surface, StageTokenProperty);
                var rig = EnsureTransformRig(state.Surface);
                ClearStageClocks(state.Surface, rig, resetToIdentity: true);
                state.Surface.Opacity = 1.0;
            }
            state.OnOpenStateChanged?.Invoke(false);
        };
        return state;
    }

    private static void DetachPreviousTrigger(PopupBindingState state)
    {
        if (state.BoundTrigger is null) return;

        if (state.DownHandler is not null)
            state.BoundTrigger.PreviewMouseLeftButtonDown -= state.DownHandler;
        if (state.LostCaptureHandler is not null)
            state.BoundTrigger.LostMouseCapture -= state.LostCaptureHandler;
        if (state.BoundTrigger is ButtonBase prevBtn && state.ClickHandler is not null)
            prevBtn.Click -= state.ClickHandler;
        if (state.UpHandler is not null)
            state.BoundTrigger.MouseLeftButtonUp -= state.UpHandler;

        state.BoundTrigger = null;
        state.DownHandler = null;
        state.ClickHandler = null;
        state.UpHandler = null;
        state.LostCaptureHandler = null;
    }

    /// <summary>
    /// Returns true if the popup was just dismissed on the same MouseDown gesture by StaysOpen="False" (within 60ms),
    /// allowing custom MouseDown handlers (e.g. FileCardPopup) to avoid immediately reopening it
    /// without blocking deliberate fast reopens.
    /// </summary>
    public static bool ShouldSuppressPopupReopen(Popup popup)
    {
        var state = EnsurePopupState(popup);
        if (state.SuppressNextUp)
        {
            state.SuppressNextUp = false;
            return true;
        }
        return Environment.TickCount64 - state.LastClosedTickMs < 60;
    }

    /// <summary>
    /// Binds a trigger button/element to a Popup with 100% reopen-proof click toggling
    /// and smooth directional entrance/exit animations (R09 / P1-1 / R16 / R21 / Carbon P2-R2-1).
    /// - Never leaves stale SuppressNextUp flags when e.Handled=true prevents Click.
    /// - Immune to slow-press (&gt;=240ms) release reopen because MouseDown handles the same-gesture dismiss.
    /// - Allows deliberate fast reopen (&gt;=80ms) after closing.
    /// - Idempotent when called repeatedly on the same Popup/trigger.
    /// </summary>
    public static void BindPopupToggle(
        Popup popup,
        UIElement triggerButton,
        Border popupSurface,
        double offsetY = -5.0,
        Action? beforeOpen = null,
        Action<bool>? onOpenStateChanged = null)
    {
        var state = EnsurePopupState(popup);
        DetachPreviousTrigger(state);

        state.Surface = popupSurface;
        state.OffsetY = offsetY;
        state.OnOpenStateChanged = onOpenStateChanged;
        popup.PopupAnimation = PopupAnimation.None;

        bool isButtonBase = triggerButton is ButtonBase;

        MouseButtonEventHandler downHandler = (_, e) =>
        {
            long now = Environment.TickCount64;
            // Same WM_LBUTTONDOWN StaysOpen="False" dismissal completes within a few ms (<60ms);
            // deliberate fast reopen click arrives >=80ms later and is NOT suppressed (GPT R09).
            bool justDismissedByStaysOpen = now - state.LastClosedTickMs < 60;

            if (popup.IsOpen || state.IsClosingAnimated || justDismissedByStaysOpen)
            {
                state.SwallowedDownTickMs = now;
                e.Handled = true;

                // Only non-ButtonBase triggers rely on MouseLeftButtonUp (which still fires after PreviewMouseDown e.Handled=true).
                // For ButtonBase, e.Handled=true prevents Click from firing at all, so we MUST NOT set a sticky suppress flag!
                if (!isButtonBase)
                    state.SuppressNextUp = true;

                if (popup.IsOpen && !state.IsClosingAnimated)
                {
                    ClosePopup(popup, popupSurface, offsetY);
                }
            }
            else
            {
                // Carbon P2-R2-1: Clear any stale non-ButtonBase drag-out state on fresh press
                state.SuppressNextUp = false;
            }
        };

        MouseEventHandler lostCaptureHandler = (_, _) =>
        {
            state.SuppressNextUp = false;
        };

        void HandleOpenTrigger()
        {
            long now = Environment.TickCount64;

            // Block synthetic/programmatic Click paired immediately with an already-handled dismiss MouseDown,
            // without ever keeping a sticky flag or blocking intentional fast reopens.
            if (now - state.SwallowedDownTickMs < 60)
                return;

            if (!isButtonBase && state.SuppressNextUp)
            {
                state.SuppressNextUp = false;
                return;
            }

            if (popup.IsOpen || state.IsClosingAnimated)
            {
                if (popup.IsOpen && !state.IsClosingAnimated)
                    ClosePopup(popup, popupSurface, offsetY);
                return;
            }

            beforeOpen?.Invoke();
            OpenPopup(popup, popupSurface, offsetY);
        }

        triggerButton.PreviewMouseLeftButtonDown += downHandler;
        triggerButton.LostMouseCapture += lostCaptureHandler;

        state.BoundTrigger = triggerButton;
        state.DownHandler = downHandler;
        state.LostCaptureHandler = lostCaptureHandler;

        if (triggerButton is ButtonBase btn)
        {
            RoutedEventHandler clickHandler = (_, _) => HandleOpenTrigger();
            btn.Click += clickHandler;
            state.ClickHandler = clickHandler;
        }
        else
        {
            MouseButtonEventHandler upHandler = (_, e) =>
            {
                e.Handled = true;
                HandleOpenTrigger();
            };
            triggerButton.MouseLeftButtonUp += upHandler;
            state.UpHandler = upHandler;
        }
    }

    public static void OpenPopup(Popup popup, Border popupSurface, double offsetY = -5.0, Point? origin = null)
    {
        var state = EnsurePopupState(popup);
        state.Surface = popupSurface;
        state.OffsetY = offsetY;
        state.IsClosingAnimated = false;
        state.SuppressNextUp = false;
        popup.PopupAnimation = PopupAnimation.None;

        ApplyHighContrastFallback(popupSurface);

        Point anchor = origin ?? (offsetY <= 0 ? new Point(0.5, 0.0) : new Point(0.5, 1.0));
        var rig = EnsureTransformRig(popupSurface, anchor);
        int token = NextToken(popupSurface, StageTokenProperty);

        if (!IsMotionEnabled)
        {
            ClearStageClocks(popupSurface, rig, resetToIdentity: true);
            popupSurface.Opacity = 1.0;
            popup.IsOpen = true;
            return;
        }

        double fromScale = Math.Abs(offsetY) < 0.5 ? 0.94 : 0.96;
        IEasingFunction scaleEase = Math.Abs(offsetY) < 0.5 ? SpringSoft : EaseOut;
        var dur = Duration(TaoDuration.Snappy);

        ClearStageClocks(popupSurface, rig, resetToIdentity: false);
        rig.Scale.ScaleX = fromScale;
        rig.Scale.ScaleY = fromScale;
        rig.Translate.X = 0.0;
        rig.Translate.Y = offsetY;
        popupSurface.Opacity = 0.0;

        popup.IsOpen = true;

        var fadeIn = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(150)) { EasingFunction = EaseOut };
        var scaleX = new DoubleAnimation(fromScale, 1.0, dur) { EasingFunction = scaleEase };
        var scaleY = new DoubleAnimation(fromScale, 1.0, dur) { EasingFunction = scaleEase };
        var slideY = new DoubleAnimation(offsetY, 0.0, dur) { EasingFunction = EaseOut };

        scaleX.Completed += (_, _) =>
        {
            if (!IsTokenCurrent(popupSurface, StageTokenProperty, token)) return;
            ClearStageClocks(popupSurface, rig, resetToIdentity: true);
            popupSurface.Opacity = 1.0;
        };

        popupSurface.BeginAnimation(UIElement.OpacityProperty, fadeIn, HandoffBehavior.SnapshotAndReplace);
        rig.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleX, HandoffBehavior.SnapshotAndReplace);
        rig.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleY, HandoffBehavior.SnapshotAndReplace);
        rig.Translate.BeginAnimation(TranslateTransform.YProperty, slideY, HandoffBehavior.SnapshotAndReplace);
    }

    public static void ClosePopup(Popup popup, Border? popupSurface = null, double offsetY = -4.0)
    {
        if (!popup.IsOpen) return;

        var state = EnsurePopupState(popup);
        Border? surface = popupSurface ?? state.Surface ?? popup.Child as Border;

        if (surface is null || !IsMotionEnabled)
        {
            if (surface is not null)
            {
                NextToken(surface, StageTokenProperty);
                var r = EnsureTransformRig(surface);
                ClearStageClocks(surface, r, resetToIdentity: true);
                surface.Opacity = 1.0;
            }
            state.IsClosingAnimated = false;
            popup.IsOpen = false;
            return;
        }

        if (state.IsClosingAnimated) return;

        state.IsClosingAnimated = true;
        var rig = EnsureTransformRig(surface);
        int token = NextToken(surface, StageTokenProperty);
        var dur = Duration(TaoDuration.Micro);

        var fadeOut = new DoubleAnimation(0.0, dur) { EasingFunction = EaseIn };
        var scaleX = new DoubleAnimation(0.97, dur) { EasingFunction = EaseIn };
        var scaleY = new DoubleAnimation(0.97, dur) { EasingFunction = EaseIn };
        var slideY = new DoubleAnimation(offsetY, dur) { EasingFunction = EaseIn };

        fadeOut.Completed += (_, _) =>
        {
            if (!IsTokenCurrent(surface, StageTokenProperty, token)) return;
            state.IsClosingAnimated = false;
            ClearStageClocks(surface, rig, resetToIdentity: true);
            surface.Opacity = 1.0;
            popup.IsOpen = false;
        };

        surface.BeginAnimation(UIElement.OpacityProperty, fadeOut, HandoffBehavior.SnapshotAndReplace);
        rig.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleX, HandoffBehavior.SnapshotAndReplace);
        rig.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleY, HandoffBehavior.SnapshotAndReplace);
        rig.Translate.BeginAnimation(TranslateTransform.YProperty, slideY, HandoffBehavior.SnapshotAndReplace);
    }

    #endregion

    #region 3. Page / Stage / Overlay Transitions & Simple Clock-Clean Helpers

    public static void CrossFadeSlide(
        UIElement element,
        double fromOffsetX = 0,
        double fromOffsetY = 6,
        TaoDuration duration = TaoDuration.Snappy)
        => PlayEnter(element, fromOffsetX, fromOffsetY, 1.0, duration);

    public static void PlayEnter(
        UIElement element,
        double fromOffsetX = 0,
        double fromOffsetY = 6,
        double fromScale = 1.0,
        TaoDuration duration = TaoDuration.Snappy)
    {
        var rig = EnsureTransformRig(element);
        int token = NextToken(element, StageTokenProperty);

        if (!IsMotionEnabled)
        {
            ClearStageClocks(element, rig, resetToIdentity: true);
            element.Opacity = 1.0;
            return;
        }

        var dur = Duration(duration);
        var fadeDur = TimeSpan.FromMilliseconds(Math.Min(180, dur.TotalMilliseconds));

        bool hasX = Math.Abs(fromOffsetX) > 0.1;
        bool hasY = Math.Abs(fromOffsetY) > 0.1;
        bool hasScale = Math.Abs(fromScale - 1.0) > 0.001;

        ClearStageClocks(element, rig, resetToIdentity: false);
        rig.Translate.X = hasX ? fromOffsetX : 0.0;
        rig.Translate.Y = hasY ? fromOffsetY : 0.0;
        rig.Scale.ScaleX = hasScale ? fromScale : 1.0;
        rig.Scale.ScaleY = hasScale ? fromScale : 1.0;
        element.Opacity = 0.0;

        var fade = new DoubleAnimation(0.0, 1.0, fadeDur) { EasingFunction = EaseOut };
        DoubleAnimation? animX = hasX ? new DoubleAnimation(fromOffsetX, 0.0, dur) { EasingFunction = EaseOut } : null;
        DoubleAnimation? animY = hasY ? new DoubleAnimation(fromOffsetY, 0.0, dur) { EasingFunction = EaseOut } : null;
        DoubleAnimation? sx = hasScale ? new DoubleAnimation(fromScale, 1.0, dur) { EasingFunction = EaseOut } : null;
        DoubleAnimation? sy = hasScale ? new DoubleAnimation(fromScale, 1.0, dur) { EasingFunction = EaseOut } : null;

        // R06: MUST register Completed BEFORE calling BeginAnimation so WPF CreateClock captures it!
        DoubleAnimation completionCarrier = animX ?? animY ?? sx ?? fade;
        completionCarrier.Completed += (_, _) =>
        {
            if (!IsTokenCurrent(element, StageTokenProperty, token)) return;
            ClearStageClocks(element, rig, resetToIdentity: true);
            element.Opacity = 1.0;
        };

        element.BeginAnimation(UIElement.OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
        if (animX is not null)
            rig.Translate.BeginAnimation(TranslateTransform.XProperty, animX, HandoffBehavior.SnapshotAndReplace);
        if (animY is not null)
            rig.Translate.BeginAnimation(TranslateTransform.YProperty, animY, HandoffBehavior.SnapshotAndReplace);
        if (sx is not null && sy is not null)
        {
            rig.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, sx, HandoffBehavior.SnapshotAndReplace);
            rig.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, sy, HandoffBehavior.SnapshotAndReplace);
        }
    }

    public static void PlayExit(
        UIElement element,
        Action onCompleted,
        double toOffsetY = -4,
        double toScale = 0.98)
    {
        var rig = EnsureTransformRig(element);
        int token = NextToken(element, StageTokenProperty);

        if (!IsMotionEnabled)
        {
            ClearStageClocks(element, rig, resetToIdentity: true);
            element.Opacity = 1.0;
            onCompleted();
            return;
        }

        var dur = Duration(TaoDuration.Micro);
        var fade = new DoubleAnimation(0.0, dur) { EasingFunction = EaseIn };
        var slideY = new DoubleAnimation(toOffsetY, dur) { EasingFunction = EaseIn };
        var sx = new DoubleAnimation(toScale, dur) { EasingFunction = EaseIn };
        var sy = new DoubleAnimation(toScale, dur) { EasingFunction = EaseIn };

        fade.Completed += (_, _) =>
        {
            if (!IsTokenCurrent(element, StageTokenProperty, token)) return;
            ClearStageClocks(element, rig, resetToIdentity: true);
            element.Opacity = 1.0;
            onCompleted();
        };

        element.BeginAnimation(UIElement.OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
        rig.Translate.BeginAnimation(TranslateTransform.YProperty, slideY, HandoffBehavior.SnapshotAndReplace);
        rig.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, sx, HandoffBehavior.SnapshotAndReplace);
        rig.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, sy, HandoffBehavior.SnapshotAndReplace);
    }

    /// <summary>
    /// R22 helper: Smoothly fades Opacity with Reduce-Motion gating and automatic HoldEnd clock release.
    /// </summary>
    public static void FadeTo(UIElement element, double targetOpacity, TaoDuration duration = TaoDuration.Micro)
    {
        double clamped = Math.Clamp(targetOpacity, 0.0, 1.0);
        int token = NextToken(element, OpacityTokenProperty);

        if (!IsMotionEnabled)
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = clamped;
            return;
        }

        var anim = new DoubleAnimation(clamped, Duration(duration)) { EasingFunction = EaseOut };
        anim.Completed += (_, _) =>
        {
            if (!IsTokenCurrent(element, OpacityTokenProperty, token)) return;
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = clamped;
        };
        element.BeginAnimation(UIElement.OpacityProperty, anim, HandoffBehavior.SnapshotAndReplace);
    }

    /// <summary>
    /// P1-5 / R22 helper: Smoothly scales an element via its managed TransformRig, respecting Reduce Motion
    /// and releasing HoldEnd clocks immediately upon completion.
    /// </summary>
    public static void ScaleTo(UIElement element, double targetScale, TaoDuration duration = TaoDuration.Micro, bool useSpring = false)
    {
        var rig = EnsureTransformRig(element);
        int token = NextToken(element, ScaleTokenProperty);

        if (!IsMotionEnabled)
        {
            rig.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            rig.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            rig.Scale.ScaleX = targetScale;
            rig.Scale.ScaleY = targetScale;
            return;
        }

        var dur = Duration(duration);
        var ease = useSpring ? SpringSoft : EaseOut;
        var sx = new DoubleAnimation(targetScale, dur) { EasingFunction = ease };
        var sy = new DoubleAnimation(targetScale, dur) { EasingFunction = ease };
        sx.Completed += (_, _) =>
        {
            if (!IsTokenCurrent(element, ScaleTokenProperty, token)) return;
            rig.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            rig.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            rig.Scale.ScaleX = targetScale;
            rig.Scale.ScaleY = targetScale;
        };
        rig.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, sx, HandoffBehavior.SnapshotAndReplace);
        rig.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, sy, HandoffBehavior.SnapshotAndReplace);
    }

    #endregion

    #region 4. 1:1 Drag Release Smooth Grid Landing (Zero Canvas Reflow)

    /// <summary>
    /// Immediately commits Canvas.Left/Top to (targetLeft, targetTop) and smoothly eases the pixel residual
    /// back to (0, 0) using TranslateTransform — 0 Canvas layout passes during motion and never locks Canvas.Left/Top.
    /// </summary>
    public static void SnapCanvasElement(
        UIElement element,
        double fromLeft,
        double fromTop,
        double targetLeft,
        double targetTop,
        double fromScale = 1.0)
    {
        Canvas.SetLeft(element, targetLeft);
        Canvas.SetTop(element, targetTop);

        double dx = fromLeft - targetLeft;
        double dy = fromTop - targetTop;

        var rig = EnsureTransformRig(element);
        int token = NextToken(element, StageTokenProperty);
        bool animateScale = Math.Abs(fromScale - 1.0) > 0.002;

        if (!IsMotionEnabled || (Math.Abs(dx) < 0.5 && Math.Abs(dy) < 0.5 && !animateScale))
        {
            ClearStageClocks(element, rig, clearOpacity: false, clearScale: true, clearTranslate: true, resetToIdentity: true);
            return;
        }

        var dur = TimeSpan.FromMilliseconds(240);
        rig.Translate.BeginAnimation(TranslateTransform.XProperty, null);
        rig.Translate.BeginAnimation(TranslateTransform.YProperty, null);
        rig.Translate.X = dx;
        rig.Translate.Y = dy;

        var animX = new DoubleAnimation(dx, 0.0, dur) { EasingFunction = EaseOut };
        var animY = new DoubleAnimation(dy, 0.0, dur) { EasingFunction = EaseOut };
        animX.Completed += (_, _) =>
        {
            if (!IsTokenCurrent(element, StageTokenProperty, token)) return;
            ClearStageClocks(element, rig, clearOpacity: false, clearScale: animateScale, clearTranslate: true, resetToIdentity: true);
        };

        rig.Translate.BeginAnimation(TranslateTransform.XProperty, animX, HandoffBehavior.SnapshotAndReplace);
        rig.Translate.BeginAnimation(TranslateTransform.YProperty, animY, HandoffBehavior.SnapshotAndReplace);

        if (animateScale)
        {
            rig.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            rig.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            rig.Scale.ScaleX = fromScale;
            rig.Scale.ScaleY = fromScale;
            var sx = new DoubleAnimation(fromScale, 1.0, dur) { EasingFunction = SpringSoft };
            var sy = new DoubleAnimation(fromScale, 1.0, dur) { EasingFunction = SpringSoft };
            rig.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, sx, HandoffBehavior.SnapshotAndReplace);
            rig.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, sy, HandoffBehavior.SnapshotAndReplace);
        }
    }

    /// <summary>
    /// Claude F9: Interrupts any in-flight SnapCanvasElement animation cleanly when the user grabs
    /// the element again mid-flight, folding the current live TranslateTransform residual into Canvas.Left/Top
    /// and resetting Translate/Scale to identity with zero coordinate jump.
    /// </summary>
    public static void CancelSnap(UIElement element)
    {
        NextToken(element, StageTokenProperty);
        if (element.GetValue(TransformRigProperty) is not MotionTransformRig rig)
            return;

        // Read live animated residual BEFORE clearing clocks!
        double tx = double.IsFinite(rig.Translate.X) ? rig.Translate.X : 0.0;
        double ty = double.IsFinite(rig.Translate.Y) ? rig.Translate.Y : 0.0;

        ClearStageClocks(element, rig, clearOpacity: false, clearScale: true, clearTranslate: true, resetToIdentity: true);

        double curLeft = Canvas.GetLeft(element);
        double curTop = Canvas.GetTop(element);
        if (double.IsFinite(curLeft) && Math.Abs(tx) > 0.01)
            Canvas.SetLeft(element, curLeft + tx);
        if (double.IsFinite(curTop) && Math.Abs(ty) > 0.01)
            Canvas.SetTop(element, curTop + ty);
    }

    #endregion

    #region 5. Micro-Feedback & Unified Two-Step Inline Destructive Confirmation

    public static void SpinOnce(UIElement iconElement)
    {
        if (!IsMotionEnabled) return;
        var rig = EnsureTransformRig(iconElement, new Point(0.5, 0.5));
        int token = NextToken(iconElement, SpinTokenProperty);

        rig.Rotate.BeginAnimation(RotateTransform.AngleProperty, null);
        rig.Rotate.Angle = 0.0;

        var spin = new DoubleAnimation(0.0, 360.0, TimeSpan.FromMilliseconds(280))
        {
            EasingFunction = EaseOut
        };
        spin.Completed += (_, _) =>
        {
            if (!IsTokenCurrent(iconElement, SpinTokenProperty, token)) return;
            rig.Rotate.BeginAnimation(RotateTransform.AngleProperty, null);
            rig.Rotate.Angle = 0.0;
        };
        rig.Rotate.BeginAnimation(RotateTransform.AngleProperty, spin, HandoffBehavior.SnapshotAndReplace);
    }

    private sealed class ShakeHighlightState
    {
        public bool Active;
        public object OriginalBorderBrush = DependencyProperty.UnsetValue;
        public DispatcherTimer? Timer;
    }

    private static readonly DependencyProperty ShakeHighlightProperty =
        DependencyProperty.RegisterAttached("ShakeHighlight", typeof(ShakeHighlightState), typeof(TaoMotion), new PropertyMetadata(null));

    private static DependencyProperty? ResolveBorderBrushProperty(UIElement element) => element switch
    {
        Border => Border.BorderBrushProperty,
        Control => Control.BorderBrushProperty,
        _ => null
    };

    private static void RestoreBorderBrushLocal(FrameworkElement el, DependencyProperty dp, ShakeHighlightState st)
    {
        st.Timer?.Stop();
        if (!st.Active) return;
        st.Active = false;
        RestoreLocalProperty(el, dp, st.OriginalBorderBrush);
        st.OriginalBorderBrush = DependencyProperty.UnsetValue;
    }

    /// <summary>
    /// Brief horizontal shake for invalid/empty input.
    /// - In Reduce Motion mode (R12 / R27), highlights BorderBrush on BOTH Control and Border elements
    ///   using a frozen amber brush, a single reusable managed timer, Unloaded cleanup, and ReadLocalValue/ClearValue restoration.
    /// - GPT N07: If motion is re-enabled and ShakeHorizontal fires while a 420ms amber highlight is still active,
    ///   immediately cancels the pending highlight timer and restores the original BorderBrush cleanly!
    /// </summary>
    public static void ShakeHorizontal(UIElement element)
    {
        var rig = EnsureTransformRig(element);
        int token = NextToken(element, ShakeTokenProperty);
        DependencyProperty? borderDp = ResolveBorderBrushProperty(element);

        if (!IsMotionEnabled)
        {
            rig.Translate.BeginAnimation(TranslateTransform.XProperty, null);
            rig.Translate.X = 0.0;

            if (borderDp is not null && element is FrameworkElement fe)
            {
                if (fe.GetValue(ShakeHighlightProperty) is not ShakeHighlightState st)
                {
                    st = new ShakeHighlightState();
                    fe.SetValue(ShakeHighlightProperty, st);
                    fe.Unloaded += (_, _) => RestoreBorderBrushLocal(fe, borderDp, st);
                }

                // R12: Only snapshot original brush when not already highlighted
                if (!st.Active)
                {
                    st.OriginalBorderBrush = fe.ReadLocalValue(borderDp);
                    st.Active = true;
                }

                fe.SetValue(borderDp, AmberWarnBorderBrush);

                st.Timer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(420) };
                st.Timer.Stop();
                st.Timer.Tick -= OnShakeHighlightTick;
                st.Timer.Tick += OnShakeHighlightTick;
                st.Timer.Tag = (fe, borderDp, st, token);
                st.Timer.Start();
            }
            return;
        }

        // GPT N07: Cancel any active Reduce-Motion amber highlight before starting horizontal shake
        if (borderDp is not null && element is FrameworkElement feActive
            && feActive.GetValue(ShakeHighlightProperty) is ShakeHighlightState activeSt
            && activeSt.Active)
        {
            RestoreBorderBrushLocal(feActive, borderDp, activeSt);
        }

        var kf = new DoubleAnimationUsingKeyFrames();
        kf.KeyFrames.Add(new EasingDoubleKeyFrame(-5.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(45)), EaseOut));
        kf.KeyFrames.Add(new EasingDoubleKeyFrame(5.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(105)), EaseOut));
        kf.KeyFrames.Add(new EasingDoubleKeyFrame(-3.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(165)), EaseOut));
        kf.KeyFrames.Add(new EasingDoubleKeyFrame(2.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(210)), EaseOut));
        kf.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(245)), EaseOut));

        kf.Completed += (_, _) =>
        {
            if (!IsTokenCurrent(element, ShakeTokenProperty, token)) return;
            rig.Translate.BeginAnimation(TranslateTransform.XProperty, null);
            rig.Translate.X = 0.0;
        };

        rig.Translate.BeginAnimation(TranslateTransform.XProperty, kf, HandoffBehavior.SnapshotAndReplace);
    }

    private static void OnShakeHighlightTick(object? sender, EventArgs e)
    {
        if (sender is not DispatcherTimer timer) return;
        timer.Stop();
        if (timer.Tag is ValueTuple<FrameworkElement, DependencyProperty, ShakeHighlightState, int> tuple)
        {
            var (fe, dp, st, tok) = tuple;
            if (IsTokenCurrent(fe, ShakeTokenProperty, tok))
                RestoreBorderBrushLocal(fe, dp, st);
        }
    }

    // --- Unified Button Visual State Machine (R01 + P1-3 + R12 + Claude F4) ---

    private enum ButtonVisualMode
    {
        Idle,
        Flashing,
        Armed
    }

    private sealed class ButtonVisualState
    {
        public ButtonVisualMode Mode = ButtonVisualMode.Idle;
        public long ArmedAtTickMs;
        public object OriginalContent = DependencyProperty.UnsetValue;
        public object OriginalForeground = DependencyProperty.UnsetValue;
        public object OriginalBackground = DependencyProperty.UnsetValue;
        public object OriginalBorderBrush = DependencyProperty.UnsetValue;
        public bool LastInputWasKeyRepeat;
        public DispatcherTimer? Timer;
    }

    private static readonly DependencyProperty ButtonVisualStateProperty =
        DependencyProperty.RegisterAttached("ButtonVisualState", typeof(ButtonVisualState), typeof(TaoMotion), new PropertyMetadata(null));

    private static ButtonVisualState EnsureButtonVisualState(FrameworkElement control)
    {
        if (control.GetValue(ButtonVisualStateProperty) is ButtonVisualState existing)
            return existing;

        var st = new ButtonVisualState();
        control.SetValue(ButtonVisualStateProperty, st);

        // R01: Block held-down Enter / Space auto-repeat from punching through two-step confirmation
        control.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter || e.Key == Key.Space)
                st.LastInputWasKeyRepeat = e.IsRepeat;
        };
        control.PreviewKeyUp += (_, e) =>
        {
            if (e.Key == Key.Enter || e.Key == Key.Space)
                st.LastInputWasKeyRepeat = false;
        };
        control.PreviewMouseLeftButtonDown += (_, _) => st.LastInputWasKeyRepeat = false;

        control.Unloaded += (_, _) => ResetButtonVisualState(control, st);
        control.IsVisibleChanged += (_, args) =>
        {
            if (args.NewValue is false)
                ResetButtonVisualState(control, st);
        };

        return st;
    }

    private static void CaptureOriginalVisualsIfIdle(FrameworkElement control, ButtonVisualState st)
    {
        if (st.Mode != ButtonVisualMode.Idle) return;

        if (control is ContentControl cc)
        {
            st.OriginalContent = cc.ReadLocalValue(ContentControl.ContentProperty);
            st.OriginalForeground = cc.ReadLocalValue(Control.ForegroundProperty);
            st.OriginalBackground = cc.ReadLocalValue(Control.BackgroundProperty);
            st.OriginalBorderBrush = cc.ReadLocalValue(Control.BorderBrushProperty);
        }
    }

    private static void RestoreLocalProperty(DependencyObject obj, DependencyProperty dp, object savedLocalValue)
    {
        if (ReferenceEquals(savedLocalValue, DependencyProperty.UnsetValue))
            obj.ClearValue(dp);
        else
            obj.SetValue(dp, savedLocalValue);
    }

    private static void ResetButtonVisualState(FrameworkElement control, ButtonVisualState st)
    {
        st.Timer?.Stop();
        if (st.Mode == ButtonVisualMode.Idle) return;
        st.Mode = ButtonVisualMode.Idle;
        st.ArmedAtTickMs = 0;

        if (control is ContentControl cc)
        {
            RestoreLocalProperty(cc, ContentControl.ContentProperty, st.OriginalContent);
            RestoreLocalProperty(cc, Control.ForegroundProperty, st.OriginalForeground);
            RestoreLocalProperty(cc, Control.BackgroundProperty, st.OriginalBackground);
            RestoreLocalProperty(cc, Control.BorderBrushProperty, st.OriginalBorderBrush);
        }
    }

    private static void RestartVisualTimer(FrameworkElement control, ButtonVisualState st, int durationMs)
    {
        st.Timer ??= new DispatcherTimer();
        st.Timer.Stop();
        st.Timer.Interval = TimeSpan.FromMilliseconds(durationMs);
        st.Timer.Tag = (control, st);
        st.Timer.Tick -= OnButtonVisualTimeout;
        st.Timer.Tick += OnButtonVisualTimeout;
        st.Timer.Start();
    }

    private static void OnButtonVisualTimeout(object? sender, EventArgs e)
    {
        if (sender is not DispatcherTimer t) return;
        t.Stop();
        if (t.Tag is ValueTuple<FrameworkElement, ButtonVisualState> pair)
        {
            ResetButtonVisualState(pair.Item1, pair.Item2);
        }
    }

    /// <summary>
    /// Shows idempotent transient emerald feedback (e.g. "已复制 ✓" / "已保存 ✓") on a button.
    /// Shares a unified state machine with ArmOrExecute so timers never collide, never snapshot
    /// temporary text as original content, and restore Style/DynamicResource origins via ClearValue (R01/P1-3/R12).
    /// </summary>
    public static void FlashButtonFeedback(Button button, string feedbackText, int holdMs = 1400)
    {
        var st = EnsureButtonVisualState(button);

        if (st.Mode == ButtonVisualMode.Armed)
            ResetButtonVisualState(button, st);

        CaptureOriginalVisualsIfIdle(button, st);
        st.Mode = ButtonVisualMode.Flashing;

        button.Content = feedbackText;
        button.Foreground = FeedbackSuccessBrush;

        RestartVisualTimer(button, st, Math.Clamp(holdMs, 400, 6000));
    }

    /// <summary>
    /// Returns true if the control is currently armed awaiting its second confirmation click.
    /// </summary>
    public static bool IsArmed(FrameworkElement control) =>
        control.GetValue(ButtonVisualStateProperty) is ButtonVisualState st && st.Mode == ButtonVisualMode.Armed;

    /// <summary>
    /// Explicitly disarms a two-step confirmation control and restores its original appearance.
    /// </summary>
    public static void Disarm(FrameworkElement control)
    {
        if (control.GetValue(ButtonVisualStateProperty) is ButtonVisualState st && st.Mode == ButtonVisualMode.Armed)
            ResetButtonVisualState(control, st);
    }

    /// <summary>
    /// Lightweight in-place two-step confirmation for destructive buttons (zero MessageBox!).
    /// - Blocks held-down Enter/Space keyboard auto-repeat (R01).
    /// - Enforces >= 350ms minimum armed dwell time so habitual mouse double-clicks cannot punch through (Claude F4).
    /// - Mutually exclusive with FlashButtonFeedback so green feedback never contaminates OriginalContent (P1-3).
    /// - Restores Style/DynamicResource property origins via ReadLocalValue/ClearValue (R12).
    /// </summary>
    public static bool ArmOrExecute(FrameworkElement control, string confirmLabel, Action execute, int timeoutMs = 2800)
    {
        var st = EnsureButtonVisualState(control);

        // R01: Ignore keyboard auto-repeat (holding down Enter/Space must never trigger 2nd confirmation)
        if (st.LastInputWasKeyRepeat)
            return false;

        if (st.Mode == ButtonVisualMode.Armed)
        {
            // Claude F4: Ignore accidental double-click within 350ms of arming
            if (Environment.TickCount64 - st.ArmedAtTickMs < MinConfirmDwellMs)
                return false;

            ResetButtonVisualState(control, st);
            execute();
            return true;
        }

        // P1-3 / R01: If currently showing transient green feedback, cancel & restore original first
        if (st.Mode == ButtonVisualMode.Flashing)
            ResetButtonVisualState(control, st);

        CaptureOriginalVisualsIfIdle(control, st);
        st.Mode = ButtonVisualMode.Armed;
        st.ArmedAtTickMs = Environment.TickCount64;

        if (control is ContentControl cc)
        {
            cc.Content = confirmLabel;
            cc.Foreground = ConfirmDangerFgBrush;
            cc.Background = ConfirmDangerBgBrush;
            cc.BorderBrush = ConfirmDangerBorderBrush;
        }

        RestartVisualTimer(control, st, Math.Clamp(timeoutMs, 800, 8000));
        return false;
    }

    /// <summary>
    /// Binds two-step inline confirmation directly to a MenuItem (StaysOpenOnClick on 1st click,
    /// executes &amp; closes ContextMenu on 2nd click, auto-resets on timeout, unload, or menu close).
    /// - Enforces >= 350ms dwell time against mouse double-click (Claude F4).
    /// - Unsubscribes boundMenu.Closed in item.Unloaded to prevent persistent ContextMenu leaks (Claude 盲区⑤-7).
    /// - Wraps async execution in try/catch so unhandled async void exceptions can never escape (R14).
    /// </summary>
    public static void BindMenuItemConfirm(
        MenuItem item,
        string normalHeader,
        string confirmHeader,
        Func<Task> executeAsync,
        int timeoutMs = 2800)
    {
        item.Header = normalHeader;
        item.StaysOpenOnClick = true;
        bool armed = false;
        long armedAtTickMs = 0;
        bool lastKeyRepeat = false;
        DispatcherTimer? resetTimer = null;
        ContextMenu? boundMenu = null;

        void ResetMenuState()
        {
            resetTimer?.Stop();
            armed = false;
            armedAtTickMs = 0;
            lastKeyRepeat = false;
            item.Header = normalHeader;
            item.StaysOpenOnClick = true;
        }

        void OnMenuClosed(object? s, RoutedEventArgs e) => ResetMenuState();
        void OnTimerTick(object? s, EventArgs e) => ResetMenuState();

        item.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter || e.Key == Key.Space)
                lastKeyRepeat = e.IsRepeat;
        };
        item.PreviewKeyUp += (_, e) =>
        {
            if (e.Key == Key.Enter || e.Key == Key.Space)
                lastKeyRepeat = false;
        };
        item.PreviewMouseLeftButtonDown += (_, _) => lastKeyRepeat = false;

        item.Loaded += (_, _) =>
        {
            var cm = FindParentContextMenu(item);
            if (!ReferenceEquals(boundMenu, cm))
            {
                if (boundMenu is not null)
                    boundMenu.Closed -= OnMenuClosed;
                boundMenu = cm;
                if (boundMenu is not null)
                    boundMenu.Closed += OnMenuClosed;
            }
        };
        item.Unloaded += (_, _) =>
        {
            ResetMenuState();
            if (boundMenu is not null)
            {
                boundMenu.Closed -= OnMenuClosed;
                boundMenu = null;
            }
        };

        item.Click += async (_, _) =>
        {
            if (lastKeyRepeat)
                return;

            if (!armed)
            {
                armed = true;
                armedAtTickMs = Environment.TickCount64;
                item.Header = confirmHeader;
                item.StaysOpenOnClick = true;

                resetTimer ??= new DispatcherTimer();
                resetTimer.Stop();
                resetTimer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(timeoutMs, 800, 8000));
                resetTimer.Tick -= OnTimerTick;
                resetTimer.Tick += OnTimerTick;
                resetTimer.Start();
                return;
            }

            // Claude F4: Ignore accidental double-click within 350ms of arming
            if (Environment.TickCount64 - armedAtTickMs < MinConfirmDwellMs)
                return;

            ResetMenuState();
            var cm = boundMenu ?? FindParentContextMenu(item);
            if (cm is not null)
                cm.IsOpen = false;

            try
            {
                await executeAsync();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[TaoMotion] BindMenuItemConfirm failed for '{normalHeader}': {ex}");
            }
        };
    }

    public static void BindMenuItemConfirm(
        MenuItem item,
        string normalHeader,
        string confirmHeader,
        Action execute,
        int timeoutMs = 2800)
        => BindMenuItemConfirm(item, normalHeader, confirmHeader, () => { execute(); return Task.CompletedTask; }, timeoutMs);

    private static ContextMenu? FindParentContextMenu(DependencyObject? d)
    {
        while (d is not null)
        {
            if (d is ContextMenu cm) return cm;
            d = LogicalTreeHelper.GetParent(d) ?? VisualTreeHelper.GetParent(d);
        }
        return null;
    }

    #endregion

    #region 6. Shared DPI Clamping, Normalization & Reversible High-Contrast Helpers

    /// <summary>
    /// P1-4 / R17: Clamps MinWidth/MinHeight, Width/Height, AND Left/Top of a dialog/window to the
    /// work area of its current monitor so 175% DPI (1097x617 DIP) never clips or traps the title bar behind TopBar.
    /// </summary>
    public static void ClampWindowToWorkArea(Window window, Rect? workAreaOverride = null)
    {
        Rect wa = workAreaOverride ?? ResolveMonitorWorkAreaDip(window);
        if (wa.Width < 200 || wa.Height < 200) return;

        double maxW = Math.Max(320.0, wa.Width - 24.0);
        double maxH = Math.Max(260.0, wa.Height - 24.0);

        if (double.IsFinite(window.MinWidth) && window.MinWidth > maxW)
            window.MinWidth = maxW;
        if (double.IsFinite(window.MinHeight) && window.MinHeight > maxH)
            window.MinHeight = maxH;

        if (double.IsFinite(window.Width) && window.Width > maxW)
            window.Width = maxW;
        if (double.IsFinite(window.Height) && window.Height > maxH)
            window.Height = maxH;

        window.MaxWidth = Math.Min(window.MaxWidth, maxW);
        window.MaxHeight = Math.Min(window.MaxHeight, maxH);

        double actualW = window.ActualWidth > 1 ? window.ActualWidth : (double.IsFinite(window.Width) ? window.Width : maxW);
        double actualH = window.ActualHeight > 1 ? window.ActualHeight : (double.IsFinite(window.Height) ? window.Height : maxH);
        actualW = Math.Min(actualW, maxW);
        actualH = Math.Min(actualH, maxH);

        double minLeft = wa.Left + 8.0;
        double maxLeft = Math.Max(minLeft, wa.Right - actualW - 8.0);
        double minTop = wa.Top + 8.0;
        double maxTop = Math.Max(minTop, wa.Bottom - actualH - 8.0);

        double curLeft = double.IsFinite(window.Left) ? window.Left : wa.Left + (wa.Width - actualW) * 0.5;
        double curTop = double.IsFinite(window.Top) ? window.Top : wa.Top + (wa.Height - actualH) * 0.5;

        window.Left = Math.Clamp(curLeft, minLeft, maxLeft);
        window.Top = Math.Clamp(curTop, minTop, maxTop);
    }

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(nint hMonitor, ref MOTION_MONITORINFO lpmi);

    [StructLayout(LayoutKind.Sequential)]
    private struct MOTION_RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOTION_MONITORINFO
    {
        public int cbSize;
        public MOTION_RECT rcMonitor;
        public MOTION_RECT rcWork;
        public uint dwFlags;
    }

    private static Rect ResolveMonitorWorkAreaDip(Window window)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd != nint.Zero)
            {
                nint hMon = MonitorFromWindow(hwnd, 2 /* MONITOR_DEFAULTTONEAREST */);
                var mi = new MOTION_MONITORINFO { cbSize = Marshal.SizeOf<MOTION_MONITORINFO>() };
                if (hMon != 0 && GetMonitorInfoW(hMon, ref mi))
                {
                    var src = PresentationSource.FromVisual(window);
                    if (src?.CompositionTarget is not null)
                    {
                        var m = src.CompositionTarget.TransformFromDevice;
                        var tl = m.Transform(new Point(mi.rcWork.Left, mi.rcWork.Top));
                        var br = m.Transform(new Point(mi.rcWork.Right, mi.rcWork.Bottom));
                        return new Rect(tl, br);
                    }
                }
            }
        }
        catch
        {
            // Fallback to primary work area
        }
        return SystemParameters.WorkArea;
    }

    /// <summary>
    /// Normalizes weather city display vs config persistence (#258 原则 1.1):
    /// empty / "auto" -> displayed as empty string (watermark shows hint); persisted blank -> "auto".
    /// </summary>
    public static string ToWeatherCityDisplayText(string? configValue)
    {
        if (string.IsNullOrWhiteSpace(configValue)) return string.Empty;
        string trimmed = configValue.Trim();
        return trimmed.Equals("auto", StringComparison.OrdinalIgnoreCase) ? string.Empty : trimmed;
    }

    public static string NormalizeWeatherCityForConfig(string? userInput)
    {
        string trimmed = (userInput ?? string.Empty).Trim();
        return trimmed.Length == 0 || trimmed.Equals("auto", StringComparison.OrdinalIgnoreCase) ? "auto" : trimmed;
    }

    private sealed class HighContrastState
    {
        public bool Applied;
        public object OriginalBackground = DependencyProperty.UnsetValue;
        public object OriginalBorderBrush = DependencyProperty.UnsetValue;
    }

    private static readonly DependencyProperty HighContrastStateProperty =
        DependencyProperty.RegisterAttached("HighContrastState", typeof(HighContrastState), typeof(TaoMotion), new PropertyMetadata(null));

    /// <summary>
    /// R08 + Claude P1-2: Reversible, contrast-safe High Contrast fallback.
    /// - In dark High Contrast themes (luminance &lt; 0.5), applies SystemColors.WindowBrush + WindowFrameBrush.
    /// - In light High Contrast themes (HC White, luminance &gt;= 0.5), preserves a solid dark background
    ///   so TaoView's white foreground typography stays >=18:1 readable (zero white-on-white!) with crisp high-contrast border.
    /// - Automatically restores original local/style brushes via ReadLocalValue/ClearValue when High Contrast turns off.
    /// - Re-calling after updating Background in normal mode refreshes the baseline cleanly.
    /// </summary>
    public static void ApplyHighContrastFallback(Border surface)
    {
        if (surface.GetValue(HighContrastStateProperty) is not HighContrastState st)
        {
            st = new HighContrastState();
            surface.SetValue(HighContrastStateProperty, st);
            lock (HighContrastLock)
            {
                HighContrastSurfaces.Add(new WeakReference<Border>(surface));
            }
        }

        SyncHighContrastSurface(surface, st);
    }

    private static void SyncHighContrastSurface(Border surface, HighContrastState st)
    {
        bool hc = IsHighContrastActive;
        if (hc)
        {
            if (!st.Applied)
            {
                st.OriginalBackground = surface.ReadLocalValue(Border.BackgroundProperty);
                st.OriginalBorderBrush = surface.ReadLocalValue(Border.BorderBrushProperty);
                st.Applied = true;
            }

            Color winColor = HighContrastWindowColorOverrideForTests ?? SystemColors.WindowColor;
            double luminance = (0.299 * winColor.R + 0.587 * winColor.G + 0.114 * winColor.B) / 255.0;
            if (luminance < 0.5)
            {
                surface.Background = SystemColors.WindowBrush;
                surface.BorderBrush = SystemColors.WindowFrameBrush;
            }
            else
            {
                // Light HC theme (e.g. HC White): avoid white-on-white text invisibility!
                surface.Background = HighContrastDarkBgBrush;
                surface.BorderBrush = SystemColors.WindowTextBrush;
            }
        }
        else if (st.Applied)
        {
            st.Applied = false;
            RestoreLocalProperty(surface, Border.BackgroundProperty, st.OriginalBackground);
            RestoreLocalProperty(surface, Border.BorderBrushProperty, st.OriginalBorderBrush);
            st.OriginalBackground = DependencyProperty.UnsetValue;
            st.OriginalBorderBrush = DependencyProperty.UnsetValue;
        }
    }

    private static void RefreshAllHighContrastSurfaces()
    {
        List<Border> alive = new();
        lock (HighContrastLock)
        {
            for (int i = HighContrastSurfaces.Count - 1; i >= 0; i--)
            {
                if (HighContrastSurfaces[i].TryGetTarget(out var surface))
                    alive.Add(surface);
                else
                    HighContrastSurfaces.RemoveAt(i);
            }
        }

        foreach (var surface in alive)
        {
            void Apply()
            {
                if (surface.GetValue(HighContrastStateProperty) is HighContrastState st)
                    SyncHighContrastSurface(surface, st);
            }

            if (surface.Dispatcher.CheckAccess())
                Apply();
            else
                surface.Dispatcher.BeginInvoke(Apply);
        }
    }

    /// <summary>
    /// Container-Leads-Content subtle fade-in (18ms compact menu / 32ms panel lead delay, 110ms critically damped settle).
    /// Instantly settles under Reduce Motion.
    /// </summary>
    public static void AnimateContainerContentFadeIn(UIElement content, bool compactMenu = false)
    {
        if (!IsMotionEnabled)
        {
            content.BeginAnimation(UIElement.OpacityProperty, null);
            content.Opacity = 1.0;
            return;
        }

        int tok = NextToken(content, OpacityTokenProperty);
        content.BeginAnimation(UIElement.OpacityProperty, null);
        content.Opacity = 0.0;

        var fade = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(110))
        {
            BeginTime = TimeSpan.FromMilliseconds(compactMenu ? 18 : 32),
            EasingFunction = EaseOut
        };
        fade.Completed += (_, _) =>
        {
            if (!IsTokenCurrent(content, OpacityTokenProperty, tok)) return;
            content.BeginAnimation(UIElement.OpacityProperty, null);
            content.Opacity = 1.0;
        };
        content.BeginAnimation(UIElement.OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
    }

    #endregion
}
