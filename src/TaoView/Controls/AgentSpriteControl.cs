using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using TaoView.Controls.Magic;
using TaoView.Controls.Motion;
using TaoView.Models;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Image = System.Windows.Controls.Image;
using Path = System.IO.Path;
using Point = System.Windows.Point;
using VerticalAlignment = System.Windows.VerticalAlignment;

namespace TaoView.Controls;

/// <summary>
/// Shared pre-baked Pbgra32 sprite-sheet &amp; FX slicer cache for TaoView's 5 anime chibi agents (#312 / #313 / #315 / #332).
/// Decodes and bakes every horizontal frame into an independent frozen Pbgra32 BitmapSource via CopyPixels
/// so runtime playback has zero CroppedBitmap chain overhead, zero format conversions, and zero per-frame allocations.
/// </summary>
internal static class AgentSpriteAssetCache
{
    private static readonly ConcurrentDictionary<string, ImageSource[]> StripCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, ImageSource> SingleCache = new(StringComparer.OrdinalIgnoreCase);

    private static string SpritesRoot => Path.Combine(AppContext.BaseDirectory, "Assets", "agent-sprites");

    public static ImageSource[]? GetCharacterFrames(string assetKey, AgentActivityState state)
    {
        string suffix = state switch
        {
            AgentActivityState.NeedsHelp => "help",
            AgentActivityState.Working => "working",
            AgentActivityState.Done => "done",
            _ => "idle"
        };
        string path = Path.Combine(SpritesRoot, $"{assetKey}_{suffix}.png");
        return LoadHorizontalStrip(path, frameCount: 4);
    }

    public static ImageSource[]? GetFxFrames(string fxFileName, int frameCount = 4)
    {
        string path = Path.Combine(SpritesRoot, "fx", fxFileName);
        return LoadHorizontalStrip(path, frameCount);
    }

    public static ImageSource? GetFxStatic(string fxFileName)
    {
        string path = Path.Combine(SpritesRoot, "fx", fxFileName);
        if (SingleCache.TryGetValue(path, out var cached)) return cached;
        if (!File.Exists(path)) return null;

        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();

            var baked = BakePbgra32(bmp, new Int32Rect(0, 0, bmp.PixelWidth, bmp.PixelHeight));
            SingleCache[path] = baked;
            return baked;
        }
        catch
        {
            return null;
        }
    }

    private static ImageSource[]? LoadHorizontalStrip(string path, int frameCount)
    {
        if (StripCache.TryGetValue(path, out var cached)) return cached;
        if (!File.Exists(path)) return null;

        try
        {
            var sheet = new BitmapImage();
            sheet.BeginInit();
            sheet.CacheOption = BitmapCacheOption.OnLoad;
            sheet.UriSource = new Uri(path, UriKind.Absolute);
            sheet.EndInit();
            sheet.Freeze();

            int pw = sheet.PixelWidth;
            int ph = sheet.PixelHeight;
            if (pw < frameCount || ph <= 0) return null;

            int fw = pw / frameCount;
            if (fw <= 0) return null;

            BitmapSource pbgraSheet = sheet.Format == PixelFormats.Pbgra32
                ? sheet
                : new FormatConvertedBitmap(sheet, PixelFormats.Pbgra32, null, 0);

            var frames = new ImageSource[frameCount];
            for (int i = 0; i < frameCount; i++)
            {
                frames[i] = BakePbgra32(pbgraSheet, new Int32Rect(i * fw, 0, fw, ph));
            }

            StripCache[path] = frames;
            return frames;
        }
        catch
        {
            return null;
        }
    }

    private static BitmapSource BakePbgra32(BitmapSource source, Int32Rect rect)
    {
        BitmapSource pbgra = source.Format == PixelFormats.Pbgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Pbgra32, null, 0);

        int w = Math.Max(1, rect.Width);
        int h = Math.Max(1, rect.Height);
        int stride = w * 4;
        var pixels = new byte[stride * h];
        pbgra.CopyPixels(rect, pixels, stride, 0);

        var baked = BitmapSource.Create(w, h, 96.0, 96.0, PixelFormats.Pbgra32, null, pixels, stride);
        baked.Freeze();
        return baked;
    }
}

/// <summary>
/// Single shared DWM VSync-locked CompositionTarget.Rendering driver (60/120Hz) for all visible AgentSpriteControl instances (#320 / #332).
/// Deduplicates duplicate RenderingEventArgs.RenderingTime ticks so dt never jitters, and automatically unhooks
/// CompositionTarget.Rendering (0.00% CPU) the instant all sprites settle into deep idle, hidden, fullscreen, or Reduce Motion.
/// </summary>
internal static class AgentStageFrameDriver
{
    private static readonly HashSet<AgentSpriteControl> ActiveControls = new();
    private static readonly List<AgentSpriteControl> Scratch = new();
    private static readonly Stopwatch Clock = Stopwatch.StartNew();

    private static bool _isHooked;
    private static TimeSpan _lastRenderTime = TimeSpan.MinValue;
    private static bool _hasLastRenderTime;
    private static double _lastRenderSec;
    private static bool _hasClockOffset;
    private static double _clockOffset;

    public static double NowSec => _hasClockOffset ? (Clock.Elapsed.TotalSeconds + _clockOffset) : Clock.Elapsed.TotalSeconds;

    public static void Register(AgentSpriteControl ctrl)
    {
        if (!ActiveControls.Add(ctrl)) return;
        if (!_isHooked)
        {
            _isHooked = true;
            _hasLastRenderTime = false;
            _lastRenderTime = TimeSpan.MinValue;
            CompositionTarget.Rendering += OnRendering;
        }
    }

    public static void Unregister(AgentSpriteControl ctrl)
    {
        ActiveControls.Remove(ctrl);
        if (ActiveControls.Count == 0 && _isHooked)
        {
            Unhook();
        }
    }

    private static void Unhook()
    {
        _isHooked = false;
        _hasLastRenderTime = false;
        _lastRenderTime = TimeSpan.MinValue;
        CompositionTarget.Rendering -= OnRendering;
    }

    private static void OnRendering(object? sender, EventArgs e)
    {
        if (ActiveControls.Count == 0)
        {
            if (_isHooked) Unhook();
            return;
        }

        double now;
        double dt;
        if (e is RenderingEventArgs rea)
        {
            if (rea.RenderingTime == _lastRenderTime) return;
            double nextSec = rea.RenderingTime.TotalSeconds;
            dt = _hasLastRenderTime ? Math.Clamp(nextSec - _lastRenderSec, 0.001, 0.05) : (1.0 / 60.0);
            _lastRenderTime = rea.RenderingTime;
            _lastRenderSec = nextSec;
            _hasLastRenderTime = true;
            _clockOffset = nextSec - Clock.Elapsed.TotalSeconds;
            _hasClockOffset = true;
            now = nextSec;
        }
        else
        {
            now = NowSec;
            dt = _hasLastRenderTime ? Math.Clamp(now - _lastRenderSec, 0.001, 0.05) : (1.0 / 60.0);
            _lastRenderSec = now;
            _hasLastRenderTime = true;
        }

        Scratch.Clear();
        Scratch.AddRange(ActiveControls);
        for (int i = 0; i < Scratch.Count; i++)
        {
            Scratch[i].StepVSync(now, dt);
        }
        Scratch.Clear();

        if (ActiveControls.Count == 0 && _isHooked)
        {
            Unhook();
        }
    }
}

/// <summary>
/// Silk-smooth 60/120Hz VSync chibi anime Agent character control (#312 / #313 / #315 / #320 / #332):
/// - Sub-pixel smooth GPU breathing/squish/sway/levitation/hover-lerp + spring click-hop with UseLayoutRounding=false &amp; SnapsToDevicePixels=false;
/// - Pre-baked Pbgra32 textures + BitmapScalingMode.Linear for zero CPU Fant resampling stutter on layered AllowsTransparency windows;
/// - Restrained 4-frame Ping-Pong cadence with No-Hollow Alpha-Over Crossfade (zero translucent silhouette flicker);
/// - Conservative hero scaling inside a generous 1.36x headroom box so mascots &amp; FX never clip;
/// - Strict 0.00% CPU when deep-idle (10s), hidden, fullscreen, or Reduce Motion.
/// </summary>
public sealed class AgentSpriteControl : Grid
{
    private static readonly int[] PingPongSequence = { 0, 1, 2, 3, 2, 1 };
    private static readonly int[] LinearSequence = { 0, 1, 2, 3 };

    private static readonly ConcurrentDictionary<Color, RadialGradientBrush> HaloBrushCache = new();
    private static readonly SolidColorBrush LowQuotaAmberBrush = FreezeSolid(Color.FromRgb(0xF2, 0xBE, 0x00));
    private static readonly SolidColorBrush LowQuotaDangerBrush = FreezeSolid(Color.FromRgb(0xFF, 0x6B, 0x6B));
    private static readonly Color HelpHaloColor = Color.FromRgb(0xFB, 0x71, 0x85);
    private static readonly SolidColorBrush HelpBadgeBgBrush = FreezeSolid(Color.FromArgb(0xE0, 0x3B, 0x16, 0x1E));
    private static readonly SolidColorBrush HelpBadgeBorderBrush = FreezeSolid(Color.FromRgb(0xF5, 0x9E, 0x0B));
    private static readonly SolidColorBrush HelpBadgeTextBrush = FreezeSolid(Color.FromRgb(0xFD, 0xE6, 0x8A));
    private static readonly SolidColorBrush SweatDropBrush = FreezeSolid(Color.FromRgb(0x7D, 0xD3, 0xFC));
    private static readonly SolidColorBrush SparkleGoldBrush = FreezeSolid(Color.FromRgb(0xFF, 0xDF, 0x6B));
    private static readonly SolidColorBrush ZzzTextBrush = FreezeSolid(Color.FromArgb(0xB8, 0xC4, 0xD7, 0xFF));

    private readonly AgentRoleProfile _profile;
    private readonly Color _accentColor;
    private readonly double _baseLevitationY;
    private readonly double _phaseOffset;

    private readonly Ellipse _haloBackdrop;
    private readonly Image _haloImage;
    private readonly Grid _actorContainer;
    private readonly ScaleTransform _actorScale;
    private readonly RotateTransform _actorRotate;
    private readonly TranslateTransform _actorTranslate;
    private readonly Image _spritePrevImage;
    private readonly Image _spriteImage;
    private readonly Border _fallbackBadge;

    // Anime FX overlay layers (all IsHitTestVisible = false, sub-pixel smooth GPU transforms)
    private readonly Image _helpFxImage;
    private readonly Border _helpFallback;
    private readonly ScaleTransform _helpFxScale;
    private readonly Image _lowBatteryFxImage;
    private readonly Border _lowBatteryFallback;
    private readonly Image _sweatFxImage;
    private readonly Ellipse _sweatFallback;
    private readonly TranslateTransform _sweatFxTranslate;
    private readonly Image _sparkleFxImage;
    private readonly MorphIcon _sparkleFallback;
    private readonly ScaleTransform _sparkleFxScale;
    private readonly Image _zzzFxImage;
    private readonly TextBlock _zzzFallback;
    private readonly TranslateTransform _zzzFxTranslate;

    // Cached pre-baked Pbgra32 asset arrays (zero per-frame dictionary lookups)
    private ImageSource[]? _charFrames;
    private ImageSource[]? _helpFxFrames;
    private ImageSource[]? _lowBatteryFxFrames;
    private ImageSource[]? _sweatFxFrames;
    private ImageSource[]? _sparkleFxFrames;
    private ImageSource[]? _zzzFxFrames;

    // State & smooth physics variables
    private AgentActivityState _state = AgentActivityState.Idle;
    private bool _isLowQuota;
    private bool _isActivityEnabled = true;
    private bool _isDeepIdle;
    private bool _isHovered;
    private bool _subscribedMotionEvent;

    private double _currentScale = 0.80;
    private double _currentHoverLift;
    private double _currentActorOpacity = 0.66;
    private double _currentHaloOpacity = 0.14;

    // Seamless Ping-Pong + No-Hollow Alpha-Over crossfade state
    private double _spriteStepAccum;
    private int _spriteStepIndex;
    private int _displayedFrameIndex = -1;
    private double _crossfadeElapsed = 1.0;
    private const double CrossfadeDuration = 0.11;
    private double _fxAccum;
    private int _lastFxFrameIndex = -1;

    // Smooth VSync hop & periodic NeedsHelp wave-hop reminder
    private double _hopStartSec = -10.0;
    private double _nextHelpHopSec;
    private double _clickSparkleUntilSec;

    public AgentRoleId Role => _profile.Role;
    public AgentActivityState ActivityState => _state;

    public AgentSpriteControl(AgentRoleId role, double spriteSize = 50.0)
    {
        _profile = AgentRoleCatalog.Get(role);
        _accentColor = MagicWidgetRenderer.ParseHexColor(_profile.AccentHex, Color.FromRgb(0x3D, 0x7F, 0xFF));
        _baseLevitationY = role == AgentRoleId.Antigravity ? -2.2 : 0.0;
        _phaseOffset = (int)role * 1.15;

        Width = spriteSize + 4.0;
        Height = Math.Round(spriteSize * 1.36);
        Background = Brushes.Transparent;
        ClipToBounds = false;
        UseLayoutRounding = false;
        SnapsToDevicePixels = false;

        // 1. Soft, restrained floor halo + fx_stage_halo.png overlay (lifted slightly so it never touches card bottom)
        _haloBackdrop = new Ellipse
        {
            Width = spriteSize * 0.80,
            Height = spriteSize * 0.24,
            Fill = GetHaloBrush(_accentColor),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 0),
            Opacity = 0.14,
            UseLayoutRounding = false,
            SnapsToDevicePixels = false,
            IsHitTestVisible = false
        };

        _haloImage = new Image
        {
            Width = spriteSize * 0.88,
            Height = spriteSize * 0.36,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, -1),
            Stretch = Stretch.Uniform,
            Opacity = 0.0,
            UseLayoutRounding = false,
            SnapsToDevicePixels = false,
            IsHitTestVisible = false
        };
        RenderOptions.SetBitmapScalingMode(_haloImage, BitmapScalingMode.Linear);
        var haloBmp = AgentSpriteAssetCache.GetFxStatic("fx_stage_halo.png");
        if (haloBmp != null) _haloImage.Source = haloBmp;

        // 2. Actor container with GPU Scale + Rotate + Translate (feet-anchored at Y=0.92 for balanced hero scaling)
        _actorScale = new ScaleTransform(0.80, 0.80);
        _actorRotate = new RotateTransform(0.0);
        _actorTranslate = new TranslateTransform(0.0, _baseLevitationY);
        var actorTf = new TransformGroup();
        actorTf.Children.Add(_actorScale);
        actorTf.Children.Add(_actorRotate);
        actorTf.Children.Add(_actorTranslate);

        _actorContainer = new Grid
        {
            Width = spriteSize,
            Height = spriteSize,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Opacity = 0.66,
            UseLayoutRounding = false,
            SnapsToDevicePixels = false,
            RenderTransformOrigin = new Point(0.5, 0.92),
            RenderTransform = actorTf
        };

        _spritePrevImage = new Image
        {
            Width = spriteSize,
            Height = spriteSize,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Opacity = 0.0,
            Visibility = Visibility.Collapsed,
            UseLayoutRounding = false,
            SnapsToDevicePixels = false,
            IsHitTestVisible = false
        };
        RenderOptions.SetBitmapScalingMode(_spritePrevImage, BitmapScalingMode.Linear);

        _spriteImage = new Image
        {
            Width = spriteSize,
            Height = spriteSize,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Opacity = 1.0,
            UseLayoutRounding = false,
            SnapsToDevicePixels = false
        };
        RenderOptions.SetBitmapScalingMode(_spriteImage, BitmapScalingMode.Linear);

        _fallbackBadge = BuildFallbackBadge(spriteSize);
        _actorContainer.Children.Add(_fallbackBadge);
        _actorContainer.Children.Add(_spritePrevImage);
        _actorContainer.Children.Add(_spriteImage);

        // 3. FX overlay layers inset cleanly inside the 1.36x headroom box so Zzz / ?! / Sparkles NEVER clip (#326 / #332)
        double fxSmall = Math.Round(spriteSize * 0.32);
        double fxMedium = Math.Round(spriteSize * 0.38);
        double fxTopPad = Math.Round(spriteSize * 0.12);

        _helpFxScale = new ScaleTransform(1.0, 1.0);
        _helpFxImage = new Image
        {
            Width = fxMedium,
            Height = fxMedium,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 1, 0, 0),
            Stretch = Stretch.Uniform,
            UseLayoutRounding = false,
            SnapsToDevicePixels = false,
            RenderTransformOrigin = new Point(0.5, 0.8),
            RenderTransform = _helpFxScale,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        RenderOptions.SetBitmapScalingMode(_helpFxImage, BitmapScalingMode.Linear);

        _helpFallback = new Border
        {
            Background = HelpBadgeBgBrush,
            BorderBrush = HelpBadgeBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(TaoTokens.RadiusChip),
            Padding = new Thickness(3.5, 0, 3.5, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 3, 1, 0),
            UseLayoutRounding = false,
            SnapsToDevicePixels = false,
            RenderTransformOrigin = new Point(0.5, 0.8),
            RenderTransform = _helpFxScale,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            Child = new TextBlock
            {
                Text = "?!",
                FontSize = TaoTokens.TypeNano,
                FontWeight = FontWeights.Bold,
                Foreground = HelpBadgeTextBrush
            }
        };

        _lowBatteryFxImage = new Image
        {
            Width = fxSmall,
            Height = fxSmall,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, fxTopPad, 1, 0),
            Stretch = Stretch.Uniform,
            UseLayoutRounding = false,
            SnapsToDevicePixels = false,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        RenderOptions.SetBitmapScalingMode(_lowBatteryFxImage, BitmapScalingMode.Linear);

        _lowBatteryFallback = new Border
        {
            Width = 13,
            Height = 8,
            CornerRadius = new CornerRadius(TaoTokens.RadiusXs),
            Background = FreezeSolid(Color.FromArgb(0xCC, 0x26, 0x12, 0x12)),
            BorderBrush = LowQuotaDangerBrush,
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, fxTopPad + 2, 1, 0),
            UseLayoutRounding = false,
            SnapsToDevicePixels = false,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            Child = new Border
            {
                Width = 3,
                Height = 4,
                CornerRadius = new CornerRadius(1),
                Background = LowQuotaAmberBrush,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(1, 0, 0, 0)
            }
        };

        _sweatFxTranslate = new TranslateTransform(0.0, 0.0);
        _sweatFxImage = new Image
        {
            Width = fxSmall,
            Height = fxSmall,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(1, fxTopPad + 1, 0, 0),
            Stretch = Stretch.Uniform,
            UseLayoutRounding = false,
            SnapsToDevicePixels = false,
            RenderTransform = _sweatFxTranslate,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        RenderOptions.SetBitmapScalingMode(_sweatFxImage, BitmapScalingMode.Linear);

        _sweatFallback = new Ellipse
        {
            Width = 5,
            Height = 7,
            Fill = SweatDropBrush,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(3, fxTopPad + 4, 0, 0),
            UseLayoutRounding = false,
            SnapsToDevicePixels = false,
            RenderTransform = _sweatFxTranslate,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };

        _sparkleFxScale = new ScaleTransform(1.0, 1.0);
        _sparkleFxImage = new Image
        {
            Width = spriteSize * 0.86,
            Height = spriteSize * 0.86,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 1, 0, 0),
            Stretch = Stretch.Uniform,
            UseLayoutRounding = false,
            SnapsToDevicePixels = false,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = _sparkleFxScale,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        RenderOptions.SetBitmapScalingMode(_sparkleFxImage, BitmapScalingMode.Linear);

        _sparkleFallback = new MorphIcon
        {
            IconName = "Sparkles",
            IconSize = 13,
            Foreground = SparkleGoldBrush,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 3, 1, 0),
            UseLayoutRounding = false,
            SnapsToDevicePixels = false,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = _sparkleFxScale,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };

        _zzzFxTranslate = new TranslateTransform(0.0, 0.0);
        _zzzFxImage = new Image
        {
            Width = fxMedium,
            Height = fxMedium,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, fxTopPad + 3, 1, 0),
            Stretch = Stretch.Uniform,
            Opacity = 0.85,
            UseLayoutRounding = false,
            SnapsToDevicePixels = false,
            RenderTransform = _zzzFxTranslate,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        RenderOptions.SetBitmapScalingMode(_zzzFxImage, BitmapScalingMode.Linear);

        _zzzFallback = new TextBlock
        {
            Text = "zZ",
            FontSize = TaoTokens.TypeNano,
            FontWeight = FontWeights.SemiBold,
            Foreground = ZzzTextBrush,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, fxTopPad + 5, 2, 0),
            UseLayoutRounding = false,
            SnapsToDevicePixels = false,
            RenderTransform = _zzzFxTranslate,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };

        Children.Add(_haloBackdrop);
        Children.Add(_haloImage);
        Children.Add(_actorContainer);
        Children.Add(_sparkleFxImage);
        Children.Add(_sparkleFallback);
        Children.Add(_helpFxImage);
        Children.Add(_helpFallback);
        Children.Add(_lowBatteryFxImage);
        Children.Add(_lowBatteryFallback);
        Children.Add(_sweatFxImage);
        Children.Add(_sweatFallback);
        Children.Add(_zzzFxImage);
        Children.Add(_zzzFallback);

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;

        ReloadCachedAssets();
        ApplyStaticRestPose();
    }

    public void ApplySnapshot(AgentStageActorSnapshot actor, bool isDeepIdle)
    {
        bool stateChanged = _state != actor.ActivityState;
        bool lowQuotaChanged = _isLowQuota != actor.IsLowQuota;
        bool deepIdleChanged = _isDeepIdle != isDeepIdle;

        _state = actor.ActivityState;
        _isLowQuota = actor.IsLowQuota;
        _isDeepIdle = isDeepIdle;

        if (stateChanged)
        {
            _spriteStepIndex = 0;
            _spriteStepAccum = 0.0;
            _displayedFrameIndex = -1;
            _haloBackdrop.Fill = GetHaloBrush(_state == AgentActivityState.NeedsHelp ? HelpHaloColor : _accentColor);
            ReloadCachedAssets();

            double now = AgentStageFrameDriver.NowSec;
            if (_state == AgentActivityState.Done && TaoMotion.IsMotionEnabled && _isActivityEnabled)
            {
                TriggerCuteHop(withSparkle: true);
            }
            else if (_state == AgentActivityState.NeedsHelp && TaoMotion.IsMotionEnabled && _isActivityEnabled)
            {
                _nextHelpHopSec = now + 2.55;
                TriggerCuteHop(withSparkle: false);
            }
        }

        if (stateChanged || lowQuotaChanged || deepIdleChanged)
        {
            ApplySpriteFrame(0, crossfade: false);
            UpdateFxVisibilityAndFrames(0, forceRefresh: true);
            if (!ShouldRunVSyncLoop())
            {
                ApplyStaticRestPose();
            }
        }

        SyncDriverSubscription();
    }

    public void SetDeepIdle(bool deepIdle)
    {
        if (_isDeepIdle == deepIdle) return;
        _isDeepIdle = deepIdle;
        if (_isDeepIdle && _state == AgentActivityState.Idle && !IsTransientActive(AgentStageFrameDriver.NowSec))
        {
            ApplyStaticRestPose();
        }
        UpdateFxVisibilityAndFrames(0, forceRefresh: true);
        SyncDriverSubscription();
    }

    public void SetHovered(bool hovered)
    {
        if (_isHovered == hovered) return;
        _isHovered = hovered;
        if (!TaoMotion.IsMotionEnabled || !_isActivityEnabled)
        {
            ApplyStaticRestPose();
        }
        else
        {
            SyncDriverSubscription();
        }
    }

    public void SetActivity(bool active)
    {
        if (_isActivityEnabled == active) return;
        _isActivityEnabled = active;
        if (!active)
        {
            _clickSparkleUntilSec = 0.0;
            _hopStartSec = -10.0;
            ApplyStaticRestPose();
        }
        UpdateFxVisibilityAndFrames(0, forceRefresh: true);
        SyncDriverSubscription();
    }

    /// <summary>
    /// Silky 60/120Hz spring hop + optional sparkle burst on mascot click (respects Reduce Motion).
    /// </summary>
    public void TriggerCuteHop(bool withSparkle = true)
    {
        double now = AgentStageFrameDriver.NowSec;
        if (withSparkle)
        {
            _clickSparkleUntilSec = now + 0.54;
            UpdateFxVisibilityAndFrames(Math.Max(0, _lastFxFrameIndex), forceRefresh: true);
        }

        if (TaoMotion.IsMotionEnabled && _isActivityEnabled)
        {
            _hopStartSec = now;
        }
        SyncDriverSubscription();
    }

    internal void StepVSync(double nowSec, double dt)
    {
        if (!IsLoaded || !_isActivityEnabled || !TaoMotion.IsAmbientMotionEnabled)
        {
            ApplyStaticRestPose();
            AgentStageFrameDriver.Unregister(this);
            return;
        }

        bool clickSparkleActive = nowSec < _clickSparkleUntilSec;
        double hopAge = nowSec - _hopStartSec;
        bool hopActive = hopAge >= 0.0 && hopAge < 0.30;
        bool isDeepSleeping = _state == AgentActivityState.Idle && _isDeepIdle && !clickSparkleActive && !hopActive;

        // Periodic restrained wave-hop reminder (~2.6s) when NeedsHelp is active
        if (_state == AgentActivityState.NeedsHelp && !hopActive && nowSec >= _nextHelpHopSec)
        {
            _hopStartSec = nowSec;
            hopAge = 0.0;
            hopActive = true;
            _nextHelpHopSec = nowSec + 2.55 + (_phaseOffset % 0.45);
        }

        // 1. Frame-rate independent smooth exponential lerp for hover / state transitions
        double targetScale = GetTargetScale();
        double targetHoverLift = _isHovered ? -2.2 : 0.0;
        double targetOpacity = GetTargetOpacity();
        double baseHalo = GetTargetHaloOpacity();

        double lerpAlpha = 1.0 - Math.Exp(-14.0 * dt);
        _currentScale += (targetScale - _currentScale) * lerpAlpha;
        _currentHoverLift += (targetHoverLift - _currentHoverLift) * lerpAlpha;
        _currentActorOpacity += (targetOpacity - _currentActorOpacity) * lerpAlpha;

        bool poseSettled = Math.Abs(targetScale - _currentScale) < 0.0015
            && Math.Abs(targetHoverLift - _currentHoverLift) < 0.05
            && Math.Abs(targetOpacity - _currentActorOpacity) < 0.005;

        if (isDeepSleeping && poseSettled)
        {
            ApplyStaticRestPose();
            AgentStageFrameDriver.Unregister(this);
            return;
        }

        // 2. Continuous sub-pixel 60/120Hz breathing, squash-and-stretch, sway tilt, and parabolic spring hop
        double hopOffsetY = 0.0;
        double hopStretch = 1.0;
        if (hopActive)
        {
            double t = hopAge / 0.30;
            double arc = Math.Sin(t * Math.PI);
            hopOffsetY = -arc * 6.5 * (1.0 - t * 0.25);
            hopStretch = 1.0 + 0.055 * Math.Sin(t * Math.PI * 2.0) * (1.0 - t);
        }

        double bobY = 0.0;
        double breathSquish = 1.0;
        double tiltDeg = 0.0;
        double haloOpacity = baseHalo;

        if (!isDeepSleeping)
        {
            double freq = _state switch
            {
                AgentActivityState.NeedsHelp => 5.0,
                AgentActivityState.Working => 4.0,
                AgentActivityState.Done => 5.4,
                _ => 2.1
            };
            double wave = Math.Sin(nowSec * freq + _phaseOffset);
            double ampY = _profile.Role == AgentRoleId.Antigravity
                ? 2.0
                : (_state == AgentActivityState.Working ? 1.35 : (_state == AgentActivityState.NeedsHelp ? 1.1 : 0.75));
            bobY = wave * ampY;

            // Gentle anime squash-and-stretch breathing (+/- 1.5%)
            double squishAmp = _state == AgentActivityState.Idle ? 0.011 : 0.016;
            breathSquish = 1.0 + wave * squishAmp;

            // Subtle playful tilt (+/- 1.75 deg when working/help, +/- 0.65 deg when idle)
            double tiltAmp = _state == AgentActivityState.Idle ? 0.65 : 1.75;
            tiltDeg = Math.Sin(nowSec * (freq * 0.62) + _phaseOffset * 0.7) * tiltAmp;

            if (_state == AgentActivityState.Working || _state == AgentActivityState.NeedsHelp || _state == AgentActivityState.Done)
            {
                haloOpacity = Math.Clamp(baseHalo * (0.82 + 0.22 * Math.Sin(nowSec * 3.2 + _phaseOffset)), 0.0, 1.0);
            }
        }

        _currentHaloOpacity += (haloOpacity - _currentHaloOpacity) * lerpAlpha;

        double finalScaleY = _currentScale * breathSquish * hopStretch;
        double finalScaleX = _currentScale * (2.0 - breathSquish) * (2.0 - hopStretch);
        _actorScale.ScaleX = finalScaleX;
        _actorScale.ScaleY = finalScaleY;
        _actorRotate.Angle = tiltDeg;
        _actorTranslate.Y = _baseLevitationY + _currentHoverLift + bobY + hopOffsetY;
        _actorContainer.Opacity = _currentActorOpacity;
        _haloBackdrop.Opacity = _currentHaloOpacity;
        if (_haloImage.Source != null)
        {
            _haloImage.Opacity = _state == AgentActivityState.Idle ? 0.0 : _currentHaloOpacity * 0.28;
        }

        // 3. Restrained 4-frame Ping-Pong cadence + No-Hollow Alpha-Over Crossfade (0.11s)
        if (!isDeepSleeping)
        {
            double stepInterval = _state switch
            {
                AgentActivityState.Working => 0.22,
                AgentActivityState.NeedsHelp => 0.20,
                AgentActivityState.Done => 0.18,
                _ => 0.42
            };
            _spriteStepAccum += dt;
            if (_spriteStepAccum >= stepInterval)
            {
                _spriteStepAccum -= stepInterval;
                if (_spriteStepAccum > stepInterval) _spriteStepAccum = 0.0;

                int[] seq = _state == AgentActivityState.Done ? LinearSequence : PingPongSequence;
                _spriteStepIndex = (_spriteStepIndex + 1) % seq.Length;
                ApplySpriteFrame(seq[_spriteStepIndex], crossfade: true);
            }

            // No-Hollow Alpha-Over Crossfade: new frame SmoothSteps 0->1 while previous frame holds 1.0 until t=0.6 then fades 1->0
            if (_crossfadeElapsed < CrossfadeDuration)
            {
                _crossfadeElapsed = Math.Min(CrossfadeDuration, _crossfadeElapsed + dt);
                double t = _crossfadeElapsed / CrossfadeDuration;
                double smoothIn = t * t * (3.0 - 2.0 * t);
                _spriteImage.Opacity = smoothIn;
                if (t <= 0.6)
                {
                    _spritePrevImage.Opacity = 1.0;
                }
                else
                {
                    double outT = (t - 0.6) / 0.4;
                    double smoothOut = 1.0 - outT * outT * (3.0 - 2.0 * outT);
                    _spritePrevImage.Opacity = smoothOut;
                }

                if (_crossfadeElapsed >= CrossfadeDuration)
                {
                    _spriteImage.Opacity = 1.0;
                    _spritePrevImage.Opacity = 0.0;
                    if (_spritePrevImage.Visibility != Visibility.Collapsed)
                        _spritePrevImage.Visibility = Visibility.Collapsed;
                }
            }
        }

        // 4. FX frame step + continuous 60/120Hz FX micro-motion
        _fxAccum += dt;
        int fxFrame = ((int)(_fxAccum * 6.4)) & 3;
        UpdateFxVisibilityAndFrames(fxFrame, forceRefresh: false);

        if (_state == AgentActivityState.NeedsHelp)
        {
            double s = 1.0 + 0.08 * Math.Sin(nowSec * 5.2 + _phaseOffset);
            _helpFxScale.ScaleX = s;
            _helpFxScale.ScaleY = s;
        }
        if (_isLowQuota || _state == AgentActivityState.NeedsHelp)
        {
            double dropT = (nowSec * 1.1 + _phaseOffset * 0.2) % 1.0;
            _sweatFxTranslate.Y = dropT * 3.2;
            if (_isLowQuota && _state != AgentActivityState.NeedsHelp)
            {
                double batOp = 0.72 + 0.28 * Math.Sin(nowSec * 4.5);
                _lowBatteryFxImage.Opacity = batOp;
                _lowBatteryFallback.Opacity = batOp;
            }
        }
        if (_state == AgentActivityState.Done || clickSparkleActive)
        {
            double sp = 0.95 + 0.11 * Math.Sin(nowSec * 6.8);
            _sparkleFxScale.ScaleX = sp;
            _sparkleFxScale.ScaleY = sp;
        }
        if (_state == AgentActivityState.Idle && !_isLowQuota && !_isDeepIdle)
        {
            double zT = (nowSec * 0.58 + _phaseOffset * 0.3) % 1.0;
            _zzzFxTranslate.Y = -zT * 3.8;
            double zOp = 0.35 + 0.55 * Math.Sin(zT * Math.PI);
            _zzzFxImage.Opacity = zOp;
            _zzzFallback.Opacity = zOp;
        }

        if (!ShouldRunVSyncLoop() && poseSettled)
        {
            ApplyStaticRestPose();
            AgentStageFrameDriver.Unregister(this);
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_subscribedMotionEvent)
        {
            TaoMotion.StaticPropertyChanged += OnMotionPreferenceChanged;
            _subscribedMotionEvent = true;
        }
        ReloadCachedAssets();
        ApplySpriteFrame(Math.Max(0, _displayedFrameIndex), crossfade: false);
        UpdateFxVisibilityAndFrames(0, forceRefresh: true);
        SyncDriverSubscription();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        AgentStageFrameDriver.Unregister(this);
        if (_subscribedMotionEvent)
        {
            TaoMotion.StaticPropertyChanged -= OnMotionPreferenceChanged;
            _subscribedMotionEvent = false;
        }
    }

    private void OnMotionPreferenceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!string.IsNullOrEmpty(e.PropertyName) && e.PropertyName != nameof(TaoMotion.IsMotionEnabled)) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (!TaoMotion.IsAmbientMotionEnabled)
            {
                ApplyStaticRestPose();
            }
            UpdateFxVisibilityAndFrames(0, forceRefresh: true);
            SyncDriverSubscription();
        });
    }

    private bool IsTransientActive(double nowSec)
        => nowSec < _clickSparkleUntilSec || (nowSec - _hopStartSec) is >= 0.0 and < 0.30;

    private bool NeedsPoseConvergence()
        => Math.Abs(GetTargetScale() - _currentScale) >= 0.0015
           || Math.Abs((_isHovered ? -2.2 : 0.0) - _currentHoverLift) >= 0.05
           || Math.Abs(GetTargetOpacity() - _currentActorOpacity) >= 0.005;

    private bool ShouldRunVSyncLoop()
    {
        if (!IsLoaded || !_isActivityEnabled || !TaoMotion.IsAmbientMotionEnabled) return false;
        if (IsTransientActive(AgentStageFrameDriver.NowSec)) return true;
        if (_state == AgentActivityState.NeedsHelp || _state == AgentActivityState.Working || _state == AgentActivityState.Done) return true;
        if (!_isDeepIdle) return true;
        return NeedsPoseConvergence();
    }

    private void SyncDriverSubscription()
    {
        if (ShouldRunVSyncLoop())
            AgentStageFrameDriver.Register(this);
        else
            AgentStageFrameDriver.Unregister(this);
    }

    private double GetTargetScale() => _state switch
    {
        AgentActivityState.NeedsHelp => _isHovered ? 1.20 : 1.15,
        AgentActivityState.Working => _isHovered ? 1.18 : 1.12,
        AgentActivityState.Done => _isHovered ? 1.18 : 1.14,
        _ => _isHovered ? 0.90 : 0.80
    };

    private double GetTargetOpacity() => _state switch
    {
        AgentActivityState.NeedsHelp => 1.0,
        AgentActivityState.Working => 1.0,
        AgentActivityState.Done => 1.0,
        _ => _isHovered ? 0.96 : 0.66
    };

    private double GetTargetHaloOpacity() => _state switch
    {
        AgentActivityState.NeedsHelp => 0.86,
        AgentActivityState.Working => 0.74,
        AgentActivityState.Done => 0.88,
        _ => _isHovered ? 0.34 : 0.14
    };

    private void ApplyStaticRestPose()
    {
        _currentScale = GetTargetScale();
        _currentHoverLift = _isHovered ? -2.2 : 0.0;
        _currentActorOpacity = GetTargetOpacity();
        _currentHaloOpacity = GetTargetHaloOpacity();

        _actorScale.ScaleX = _currentScale;
        _actorScale.ScaleY = _currentScale;
        _actorRotate.Angle = 0.0;
        _actorTranslate.Y = _baseLevitationY + _currentHoverLift;
        _actorContainer.Opacity = _currentActorOpacity;

        _haloBackdrop.Fill = GetHaloBrush(_state == AgentActivityState.NeedsHelp ? HelpHaloColor : _accentColor);
        _haloBackdrop.Opacity = _currentHaloOpacity;
        if (_haloImage.Source != null)
            _haloImage.Opacity = _state == AgentActivityState.Idle ? 0.0 : _currentHaloOpacity * 0.28;

        _crossfadeElapsed = CrossfadeDuration;
        _spriteImage.Opacity = 1.0;
        _spritePrevImage.Opacity = 0.0;
        if (_spritePrevImage.Visibility != Visibility.Collapsed)
            _spritePrevImage.Visibility = Visibility.Collapsed;

        _helpFxScale.ScaleX = 1.0;
        _helpFxScale.ScaleY = 1.0;
        _sweatFxTranslate.Y = 0.0;
        _sparkleFxScale.ScaleX = 1.0;
        _sparkleFxScale.ScaleY = 1.0;
        _zzzFxTranslate.Y = 0.0;

        ApplySpriteFrame(0, crossfade: false);
    }

    private void ReloadCachedAssets()
    {
        _charFrames = AgentSpriteAssetCache.GetCharacterFrames(_profile.AssetKey, _state)
            ?? AgentSpriteAssetCache.GetCharacterFrames(_profile.AssetKey, AgentActivityState.Idle);

        _helpFxFrames ??= AgentSpriteAssetCache.GetFxFrames("fx_help.png", 4);
        _lowBatteryFxFrames ??= AgentSpriteAssetCache.GetFxFrames("fx_low_battery.png", 4);
        _sweatFxFrames ??= AgentSpriteAssetCache.GetFxFrames("fx_sweat.png", 4);
        _sparkleFxFrames ??= AgentSpriteAssetCache.GetFxFrames("fx_sparkle_done.png", 4);
        _zzzFxFrames ??= AgentSpriteAssetCache.GetFxFrames("fx_zzz.png", 4);

        if (_haloImage.Source == null)
        {
            var haloBmp = AgentSpriteAssetCache.GetFxStatic("fx_stage_halo.png");
            if (haloBmp != null) _haloImage.Source = haloBmp;
        }
    }

    private void ApplySpriteFrame(int frameIdx, bool crossfade)
    {
        if (_charFrames == null || _charFrames.Length == 0)
        {
            if (_spriteImage.Visibility != Visibility.Collapsed)
            {
                _spriteImage.Source = null;
                _spriteImage.Visibility = Visibility.Collapsed;
                _spritePrevImage.Source = null;
                _spritePrevImage.Visibility = Visibility.Collapsed;
                _fallbackBadge.Visibility = Visibility.Visible;
            }
            return;
        }

        int idx = ((frameIdx % _charFrames.Length) + _charFrames.Length) % _charFrames.Length;
        var nextSrc = _charFrames[idx];
        if (ReferenceEquals(_spriteImage.Source, nextSrc) && _displayedFrameIndex == idx)
        {
            return;
        }

        if (_fallbackBadge.Visibility != Visibility.Collapsed)
            _fallbackBadge.Visibility = Visibility.Collapsed;
        if (_spriteImage.Visibility != Visibility.Visible)
            _spriteImage.Visibility = Visibility.Visible;

        if (crossfade && _spriteImage.Source != null && TaoMotion.IsAmbientMotionEnabled)
        {
            _spritePrevImage.Source = _spriteImage.Source;
            if (_spritePrevImage.Visibility != Visibility.Visible)
                _spritePrevImage.Visibility = Visibility.Visible;
            _spritePrevImage.Opacity = 1.0;
            _spriteImage.Source = nextSrc;
            _spriteImage.Opacity = 0.0;
            _crossfadeElapsed = 0.0;
        }
        else
        {
            _spritePrevImage.Opacity = 0.0;
            if (_spritePrevImage.Visibility != Visibility.Collapsed)
                _spritePrevImage.Visibility = Visibility.Collapsed;
            _spriteImage.Source = nextSrc;
            _spriteImage.Opacity = 1.0;
            _crossfadeElapsed = CrossfadeDuration;
        }

        _displayedFrameIndex = idx;
    }

    private void UpdateFxVisibilityAndFrames(int fxFrame, bool forceRefresh)
    {
        bool frameChanged = forceRefresh || fxFrame != _lastFxFrameIndex;
        if (!frameChanged) return;
        _lastFxFrameIndex = fxFrame;

        bool isNeedsHelp = _state == AgentActivityState.NeedsHelp;
        bool showSparkle = _state == AgentActivityState.Done || AgentStageFrameDriver.NowSec < _clickSparkleUntilSec;
        bool showZzz = _state == AgentActivityState.Idle && !_isLowQuota && !_isDeepIdle && _isActivityEnabled && TaoMotion.IsAmbientMotionEnabled;

        ApplyFxLayer(isNeedsHelp, _helpFxFrames, fxFrame, _helpFxImage, _helpFallback);
        ApplyFxLayer(_isLowQuota && !isNeedsHelp, _lowBatteryFxFrames, fxFrame, _lowBatteryFxImage, _lowBatteryFallback);
        ApplyFxLayer(_isLowQuota || isNeedsHelp, _sweatFxFrames, fxFrame, _sweatFxImage, _sweatFallback);
        ApplyFxLayer(showSparkle, _sparkleFxFrames, fxFrame, _sparkleFxImage, _sparkleFallback);
        ApplyFxLayer(showZzz, _zzzFxFrames, fxFrame, _zzzFxImage, _zzzFallback);
    }

    private static void ApplyFxLayer(bool visible, ImageSource[]? frames, int frameIdx, Image fxImage, UIElement fallback)
    {
        if (!visible)
        {
            if (fxImage.Visibility != Visibility.Collapsed) fxImage.Visibility = Visibility.Collapsed;
            if (fallback.Visibility != Visibility.Collapsed) fallback.Visibility = Visibility.Collapsed;
            return;
        }

        if (frames != null && frames.Length > 0)
        {
            var src = frames[frameIdx % frames.Length];
            if (!ReferenceEquals(fxImage.Source, src)) fxImage.Source = src;
            if (fxImage.Visibility != Visibility.Visible) fxImage.Visibility = Visibility.Visible;
            if (fallback.Visibility != Visibility.Collapsed) fallback.Visibility = Visibility.Collapsed;
        }
        else
        {
            if (fxImage.Visibility != Visibility.Collapsed) fxImage.Visibility = Visibility.Collapsed;
            if (fallback.Visibility != Visibility.Visible) fallback.Visibility = Visibility.Visible;
        }
    }

    private Border BuildFallbackBadge(double spriteSize)
    {
        double badgeSize = Math.Round(spriteSize * 0.68);
        var bg = FreezeSolid(Color.FromArgb(0x2A, _accentColor.R, _accentColor.G, _accentColor.B));
        var rim = FreezeSolid(Color.FromArgb(0x88, _accentColor.R, _accentColor.G, _accentColor.B));

        UIElement icon = _profile.Role switch
        {
            AgentRoleId.Claude => new AgentBrandIcon { Provider = MagicProvider.Claude, IconSize = badgeSize * 0.56 },
            AgentRoleId.Antigravity => new AgentBrandIcon { Provider = MagicProvider.Agy, IconSize = badgeSize * 0.56 },
            AgentRoleId.Codex => new AgentBrandIcon { Provider = MagicProvider.Codex, IconSize = badgeSize * 0.56 },
            _ => new MorphIcon
            {
                IconName = _profile.Role == AgentRoleId.Cursor ? "Sparkles" : "Zap",
                IconSize = badgeSize * 0.52,
                Foreground = FreezeSolid(_accentColor)
            }
        };

        return new Border
        {
            Width = badgeSize,
            Height = badgeSize,
            CornerRadius = new CornerRadius(badgeSize * 0.34),
            Background = bg,
            BorderBrush = rim,
            BorderThickness = new Thickness(1.2),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 4),
            Child = icon
        };
    }

    private static RadialGradientBrush GetHaloBrush(Color c) => HaloBrushCache.GetOrAdd(c, static col =>
    {
        var b = new RadialGradientBrush
        {
            Center = new Point(0.5, 0.5),
            GradientOrigin = new Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5
        };
        b.GradientStops.Add(new GradientStop(Color.FromArgb(0xA8, col.R, col.G, col.B), 0.0));
        b.GradientStops.Add(new GradientStop(Color.FromArgb(0x38, col.R, col.G, col.B), 0.55));
        b.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, col.R, col.G, col.B), 1.0));
        b.Freeze();
        return b;
    });

    private static SolidColorBrush FreezeSolid(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
