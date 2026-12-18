using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;

namespace TaoView.Controls.Motion;

public enum TaoDuration
{
    Micro,
    Snappy,
    Fluid,
    Expressive
}

/// <summary>
/// Unified Apple-grade GPU-composited motion kernel.
/// Duration tokens, frozen easings, and the transform rig live here; behaviors live in partials.
/// </summary>
public static partial class TaoMotion
{
    private static readonly PowerEase FrozenEaseOut;
    private static readonly CubicEase FrozenEaseIn;
    private static readonly BackEase FrozenSpringSoft;

    internal static readonly SolidColorBrush FeedbackSuccessBrush = CreateFrozenBrush(0xFF, 0x3A, 0xD2, 0x9F);
    internal static readonly SolidColorBrush ConfirmDangerFgBrush = CreateFrozenBrush(0xFF, 0xFF, 0x6B, 0x6B);
    internal static readonly SolidColorBrush ConfirmDangerBgBrush = CreateFrozenBrush(0x36, 0xE5, 0x48, 0x4D);
    internal static readonly SolidColorBrush ConfirmDangerBorderBrush = CreateFrozenBrush(0x88, 0xFF, 0x5E, 0x5E);
    internal static readonly SolidColorBrush AmberWarnBorderBrush = CreateFrozenBrush(0xD8, 0xF2, 0xBE, 0x00);
    internal static readonly SolidColorBrush HighContrastDarkBgBrush = CreateFrozenBrush(0xFF, 0x0A, 0x0A, 0x0D);

    private static volatile bool _cachedMotionEnabled = SystemParameters.ClientAreaAnimation;
    private static bool? _motionOverrideForTest;
    internal static bool? HighContrastOverrideForTest;
    internal static Color? HighContrastWindowColorOverrideForTests;
    internal static int MinConfirmDwellMs = 350;

    internal static readonly object HighContrastLock = new();
    internal static readonly List<WeakReference<Border>> HighContrastSurfaces = new();

    /// <summary>
    /// WPF static property change notification enabling
    /// <c>{Binding Path=(motion:TaoMotion.IsMotionEnabled)}</c>.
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

        if (System.Windows.Threading.Dispatcher.FromThread(Thread.CurrentThread) is not null)
            _cachedMotionEnabled = SystemParameters.ClientAreaAnimation && (RenderCapability.Tier >> 16) > 0;

        SystemParameters.StaticPropertyChanged += OnSystemParametersStaticPropertyChanged;
    }

    private static void OnSystemParametersStaticPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.ClientAreaAnimation))
        {
            if (System.Windows.Threading.Dispatcher.FromThread(Thread.CurrentThread) is not null)
                _cachedMotionEnabled = SystemParameters.ClientAreaAnimation && (RenderCapability.Tier >> 16) > 0;
            else
                _cachedMotionEnabled = SystemParameters.ClientAreaAnimation;

            if (EffectiveMotionTier == 0)
                TaoSpringDriver.SnapAll();

            RaiseStaticPropertyChanged(nameof(IsMotionEnabled));
            RaiseStaticPropertyChanged(nameof(IsAmbientMotionEnabled));
            RaiseStaticPropertyChanged(nameof(IsClientAreaAnimationEnabled));
        }
        else if (e.PropertyName == nameof(SystemParameters.HighContrast))
        {
            RefreshAllHighContrastSurfaces();
            RaiseStaticPropertyChanged(nameof(IsHighContrastActive));
        }
    }

    private static void RaiseStaticPropertyChanged(string propertyName)
    {
        StaticPropertyChanged?.Invoke(null, new PropertyChangedEventArgs(propertyName));
    }

    /// <summary>
    /// True when client-area animation is preferred. ThreadPool callers read the cache and never
    /// touch <see cref="RenderCapability"/>, which would allocate a leaked dispatcher.
    /// </summary>
    private static bool SystemMotionPreferred
    {
        get
        {
            if (System.Windows.Threading.Dispatcher.FromThread(Thread.CurrentThread) is not null)
            {
                bool live = SystemParameters.ClientAreaAnimation && (RenderCapability.Tier >> 16) > 0;
                _cachedMotionEnabled = live;
                return live;
            }

            return _cachedMotionEnabled;
        }
    }

    // F16: in-app motion intensity — auto (follow system) / full / reduced / off.
    private static string _appMotionLevel = "auto";

    public static void SetAppMotionLevel(string? level)
    {
        string normalized = (level ?? "auto").Trim().ToLowerInvariant();
        if (normalized is not ("auto" or "full" or "reduced" or "off")) normalized = "auto";
        bool changed = !string.Equals(_appMotionLevel, normalized, StringComparison.Ordinal);
        _appMotionLevel = normalized;
        if (EffectiveMotionTier == 0)
            TaoSpringDriver.SnapAll();
        if (!changed) return;
        RaiseStaticPropertyChanged(nameof(IsMotionEnabled));
        RaiseStaticPropertyChanged(nameof(IsAmbientMotionEnabled));
        RaiseStaticPropertyChanged(nameof(IsClientAreaAnimationEnabled));
    }

    /// <summary>0 = off (75ms fades only), 1 = reduced (fades + interactive springs), 2 = full.</summary>
    public static int EffectiveMotionTier
    {
        get
        {
            if (_motionOverrideForTest.HasValue)
                return _motionOverrideForTest.Value ? 2 : 0;
            return _appMotionLevel switch
            {
                "off" => 0,
                "reduced" => 1,
                "full" => 2,
                _ => SystemMotionPreferred ? 2 : 0
            };
        }
    }

    /// <summary>Master gate for interactive choreography (level-aware).</summary>
    public static bool IsMotionEnabled
    {
        get
        {
            if (_motionOverrideForTest.HasValue)
                return _motionOverrideForTest.Value;
            return EffectiveMotionTier >= 1;
        }
    }

    /// <summary>True only at the full tier: continuous ambient loops may run.</summary>
    public static bool IsAmbientMotionEnabled => EffectiveMotionTier >= 2;

    /// <summary>True when enter/exit choreography should collapse to a 75 ms opacity fade.</summary>
    internal static bool UseSimplifiedChoreography => EffectiveMotionTier <= 1;

    /// <summary>
    /// True when Dock/2D client-area animations should run. Honors full/reduced/off/auto and
    /// does not disable lightweight 2D transforms on RDP tier 0.
    /// </summary>
    public static bool IsClientAreaAnimationEnabled
    {
        get
        {
            if (_motionOverrideForTest.HasValue)
                return _motionOverrideForTest.Value;
            return _appMotionLevel switch
            {
                "off" => false,
                "reduced" => true,
                "full" => true,
                _ => SystemParameters.ClientAreaAnimation
            };
        }
    }

    internal static bool IsHighContrastActive =>
        HighContrastOverrideForTest ?? SystemParameters.HighContrast;

    internal static void SetMotionOverrideForTests(bool? enabled)
    {
        _motionOverrideForTest = enabled;
        if (EffectiveMotionTier == 0)
            TaoSpringDriver.SnapAll();
        RaiseStaticPropertyChanged(nameof(IsMotionEnabled));
        RaiseStaticPropertyChanged(nameof(IsAmbientMotionEnabled));
        RaiseStaticPropertyChanged(nameof(IsClientAreaAnimationEnabled));
    }

    internal static void SetHighContrastOverrideForTests(bool? enabled)
    {
        HighContrastOverrideForTest = enabled;
        RefreshAllHighContrastSurfaces();
        RaiseStaticPropertyChanged(nameof(IsHighContrastActive));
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

    // Kept as a live token. Production paths use SpringTo; tests still lock this easing.
    public static IEasingFunction SpringSoft => FrozenSpringSoft;

    public static readonly SpringSpec SpringDockEnvelope = new(0.16, 0.05);
    public static readonly SpringSpec SpringDockAutoHide = new(0.26, 0.0);
    public static readonly SpringSpec SpringDockTooltipGlide = new(0.14, 0.0);
    public static readonly SpringSpec SpringPanelPop = new(0.20, 0.08);
    public static readonly SpringSpec SpringPressDown = new(0.10, 0.0);
    public static readonly SpringSpec SpringPressRelease = new(0.090, 0.0);
    public static readonly SpringSpec SpringPillSlide = new(0.28, 0.12);
    public static readonly SpringSpec SpringToggleDetent = new(0.22, 0.15);
    public static readonly SpringSpec SpringLift = new(0.24, 0.10);
    public static readonly SpringSpec SpringPageSlide = new(0.34, 0);
    public static readonly SpringSpec SpringDockAutoHideFade = new(0.18, 0);
    public const int ReduceMotionFadeMs = 75;

    internal static readonly DependencyProperty StageTokenProperty =
        DependencyProperty.RegisterAttached("StageToken", typeof(int), typeof(TaoMotion), new PropertyMetadata(0));

    internal static readonly DependencyProperty OpacityTokenProperty =
        DependencyProperty.RegisterAttached("OpacityToken", typeof(int), typeof(TaoMotion), new PropertyMetadata(0));

    internal static readonly DependencyProperty ScaleTokenProperty =
        DependencyProperty.RegisterAttached("ScaleToken", typeof(int), typeof(TaoMotion), new PropertyMetadata(0));

    internal static readonly DependencyProperty SpinTokenProperty =
        DependencyProperty.RegisterAttached("SpinToken", typeof(int), typeof(TaoMotion), new PropertyMetadata(0));

    internal static readonly DependencyProperty ShakeTokenProperty =
        DependencyProperty.RegisterAttached("ShakeToken", typeof(int), typeof(TaoMotion), new PropertyMetadata(0));

    internal static readonly DependencyProperty SpringChannelProperty =
        DependencyProperty.RegisterAttached("SpringChannel", typeof(object), typeof(TaoMotion), new PropertyMetadata(null));

    internal static int NextToken(DependencyObject obj, DependencyProperty tokenProperty)
    {
        int next = unchecked((int)obj.GetValue(tokenProperty) + 1);
        obj.SetValue(tokenProperty, next);
        return next;
    }

    internal static bool IsTokenCurrent(DependencyObject obj, DependencyProperty tokenProperty, int token) =>
        (int)obj.GetValue(tokenProperty) == token;

    internal sealed class MotionTransformRig
    {
        public required ScaleTransform Scale { get; init; }
        public required TranslateTransform Translate { get; init; }
        public required RotateTransform Rotate { get; init; }
    }

    internal static readonly DependencyProperty TransformRigProperty =
        DependencyProperty.RegisterAttached("TransformRig", typeof(MotionTransformRig), typeof(TaoMotion), new PropertyMetadata(null));

    internal static bool IsTransformAttached(Transform? root, Transform target)
    {
        if (root is null) return false;
        if (ReferenceEquals(root, target)) return true;
        if (root is TransformGroup tg)
        {
            foreach (Transform child in tg.Children)
            {
                if (IsTransformAttached(child, target)) return true;
            }
        }
        return false;
    }

    internal static void AttachTransformsToElement(UIElement element, params Transform[] transforms)
    {
        Transform current = element.RenderTransform;
        if (current is TransformGroup group && !group.IsFrozen)
        {
            foreach (Transform t in transforms)
                group.Children.Add(t);
            return;
        }

        var newGroup = new TransformGroup();
        if (current is not null && current != Transform.Identity)
            newGroup.Children.Add(current);
        foreach (Transform t in transforms)
            newGroup.Children.Add(t);
        element.RenderTransform = newGroup;
    }

    internal static MotionTransformRig EnsureTransformRig(UIElement element, Point? defaultOrigin = null)
    {
        if (element.GetValue(TransformRigProperty) is MotionTransformRig existing)
        {
            if (!IsTransformAttached(element.RenderTransform, existing.Translate))
                AttachTransformsToElement(element, existing.Scale, existing.Rotate, existing.Translate);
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
            element.RenderTransformOrigin = defaultOrigin.Value;
        else if (element.RenderTransformOrigin == new Point(0, 0))
            element.RenderTransformOrigin = new Point(0.5, 0.5);

        element.SetValue(TransformRigProperty, rig);
        return rig;
    }

    public static void CancelFade(UIElement element, double? opacity = null)
    {
        NextToken(element, OpacityTokenProperty);
        element.BeginAnimation(UIElement.OpacityProperty, null);
        if (opacity.HasValue)
            element.Opacity = Math.Clamp(opacity.Value, 0.0, 1.0);
    }

    internal static void ClearStageClocks(
        UIElement element,
        MotionTransformRig rig,
        bool clearOpacity = true,
        bool clearScale = true,
        bool clearTranslate = true,
        bool resetToIdentity = false)
    {
        if (clearOpacity)
            CancelFade(element);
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

    internal static object ChannelKey(DependencyObject host, string channel)
    {
        if (host.GetValue(SpringChannelProperty) is not Dictionary<string, object> map)
        {
            map = new Dictionary<string, object>(StringComparer.Ordinal);
            host.SetValue(SpringChannelProperty, map);
        }
        if (!map.TryGetValue(channel, out object? key))
        {
            key = new object();
            map[channel] = key;
        }
        return key;
    }

    /// <summary>
    /// Velocity-preserving analytic spring onto a GPU property. Tier 0 snaps. A retarget keeps the live velocity.
    /// </summary>
    public static void SpringTo(
        DependencyObject host,
        string channel,
        SpringSpec spec,
        double from,
        double to,
        Action<double> apply,
        Action? completed = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(apply);
        if (string.IsNullOrEmpty(channel)) channel = "value";

        if (!IsMotionEnabled || spec.DurationSeconds <= 1e-6)
        {
            TaoSpringDriver.SnapTarget(ChannelKey(host, channel));
            apply(to);
            completed?.Invoke();
            return;
        }

        if (host is FrameworkElement fe)
            ArmUnloadSnap(fe);

        TaoSpringDriver.Track(ChannelKey(host, channel), spec, from, to, apply, completed);
    }

    private static readonly DependencyProperty UnloadSnapArmedProperty =
        DependencyProperty.RegisterAttached("UnloadSnapArmed", typeof(bool), typeof(TaoMotion), new PropertyMetadata(false));

    private static void ArmUnloadSnap(FrameworkElement fe)
    {
        if (fe.GetValue(UnloadSnapArmedProperty) is true) return;
        fe.SetValue(UnloadSnapArmedProperty, true);
        fe.Unloaded += OnSpringHostUnloaded;
    }

    private static void OnSpringHostUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        fe.Unloaded -= OnSpringHostUnloaded;
        fe.ClearValue(UnloadSnapArmedProperty);
        if (fe.GetValue(SpringChannelProperty) is not Dictionary<string, object> map) return;
        foreach (object key in map.Values)
            TaoSpringDriver.SnapTarget(key);
    }

    internal static SolidColorBrush CreateFrozenBrush(byte a, byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        br.Freeze();
        return br;
    }
}
