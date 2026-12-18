using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using TaoView.Controls;
using TaoView.Controls.Magic;
using TaoView.Controls.Motion;
using TaoView.Models;
using TaoView.Native;
using TaoView.Services;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Cursors = System.Windows.Input.Cursors;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Image = System.Windows.Controls.Image;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Path = System.IO.Path;
using Point = System.Windows.Point;
using VerticalAlignment = System.Windows.VerticalAlignment;

namespace TaoView.Views;

public partial class DockWindow : Window
{
    private const double HoverSwitchHysteresisDip = 3.0;

    private readonly ITaoViewServices _services;
    private readonly List<DockSlot> _slots = new();
    private readonly List<DockDivider> _dividers = new();
    private readonly Stopwatch _animClock = Stopwatch.StartNew();
    private readonly DispatcherTimer _autoHideDelayTimer;
    private readonly DispatcherTimer _previewOpenTimer;
    private readonly DispatcherTimer _previewHideTimer;
    private DockPreviewWindow? _previewWindow;

    private bool _isPointerOverDock;
    private double _pointerXInPanel;
    private double _lastActivePointerXInPanel;
    private bool _hasActivePointerX;
    private bool _isPhysicsLoopRunning;
    private double _lastTickSec;
    private double _hoverOutsideSinceSec = -1.0;
    private bool _hasLastRenderTime;
    private TimeSpan _lastRenderTime;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeCursorPoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativeCursorPoint lpPoint);
    private double _basePanelWidth;
    private double _basePanelHeight;
    private AnalyticSpring1D _fisheyeEnvelopeSpring = AnalyticSpring1D.Normalized(0.0);
    private AnalyticSpring1D _autoHideYSpring = AnalyticSpring1D.Create(0.0, posEps: 0.25, velEps: 2.0);
    private AnalyticSpring1D _autoHideOpacitySpring = AnalyticSpring1D.Normalized(1.0);
    private bool _isAutoHidden;
    private bool _isSlidOut;
    private bool _isFullscreenPaused;
    private bool _isNativeTrayVisible;
    private DockSlot? _hoveredSlot;
    private DockSlot? _pendingPreviewSlot;
    private string _lastDockSignature = string.Empty;
    private readonly List<(Guid WidgetId, MagicGifImage Gif)> _magicGifImages = new();
    private readonly HashSet<Guid> _userPausedMagicDockIds = new();
    private readonly HashSet<Guid> _knownMagicDockIds = new();
    private bool _hasInitializedMagicDock;

    private Border? _startTileBorder;
    private bool _startIsFullBleedPackIcon;
    private Border? _trayTileBorder;
    private MorphIcon? _trayMorphIcon;
    private Ellipse? _trayActivityDot;

    // 1:1 Honor Magic 视界 Liquid Glass Squircle tokens for special tiles (Start / Tray) + Pure White 2-State Indicators
    private static readonly Brush SpecialLiquidGlassBg = FreezeBrush(Color.FromArgb(0x2F, 0x88, 0x88, 0x88));
    private static readonly Brush SpecialLiquidGlassRim = FreezeRimGradient();
    private static readonly Brush ObsidianSpecialBg = FreezeObsidianBg();
    private static readonly Brush ObsidianSpecialRim = FreezeObsidianRim();
    private static readonly Brush StartActiveBg = FreezeBrush(Color.FromArgb(0x5C, 0x3D, 0x7F, 0xFF));
    private static readonly Brush ActivePillBrush = FreezeBrush(Color.FromRgb(0xFF, 0xFF, 0xFF));
    private static readonly Brush RunningDotBrush = FreezeBrush(Color.FromArgb(0xB3, 0xFF, 0xFF, 0xFF));
    private static readonly Brush DividerBrush = FreezeBrush(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF));
    private static readonly Brush TrayBadgeBlue = FreezeBrush(Color.FromRgb(0x3D, 0x7F, 0xFF));
    private static readonly Brush WhiteBrush = FreezeBrush(Color.FromRgb(0xFF, 0xFF, 0xFF));
    private static readonly Brush SoftHoverAuraBrush = FreezeHoverAura();

    private sealed class DockSlot
    {
        public required string SlotKey { get; init; }
        public required Grid Container { get; init; }
        public required Border IconTile { get; init; }
        public required ScaleTransform Scale { get; init; }
        public required TranslateTransform Translate { get; init; }
        public string Label { get; set; } = string.Empty;
        public PinnedAppItem? PinnedItem { get; init; }
        public Border? IndicatorDot { get; set; }
        public WindowItem? PrimaryWindow { get; set; }
        public List<nint> MatchedHwnds { get; set; } = new();
        public double BaseSlotWidth { get; init; }
        public double RestCenterX { get; set; }
        public double RestSpanStart { get; set; }
        public double RestSpanEnd { get; set; }
        public double CurrentScale { get; set; } = 1.0;
        public double ScaleVelocity { get; set; }
        public double TargetScale { get; set; } = 1.0;
        public double CurrentOffsetX { get; set; }
        public double BounceStartSec { get; set; } = -10.0;
    }

    private sealed class DockDivider
    {
        public required Border Element { get; init; }
        public required TranslateTransform Translate { get; init; }
        public double RestCenterX { get; set; }
    }

    /// <summary>
    /// Cosine wave magnification falloff covering center + +-2 neighbor slots (radius = 2.65 * slotPitch).
    /// </summary>
    internal static double ComputeDockWaveFactor(double distanceDip, double slotPitchDip)
    {
        double pitch = Math.Max(32.0, slotPitchDip);
        double waveRadius = pitch * 2.65;
        double d = Math.Abs(distanceDip);
        if (d >= waveRadius) return 0.0;
        return 0.5 * (1.0 + Math.Cos(Math.PI * d / waveRadius));
    }

    /// <summary>
    /// Analytical integral of the cosine-bell fisheye magnification kernel (borrowed from WindowsEx / Apple Dock):
    /// D(0) == 0 (zero cursor slip), D(+-R) == +-0.5*R (zero far-end drift), dD/du == 0.5*(1 + cos(pi*du/R)).
    /// </summary>
    internal static double FisheyeDisplacementKernel(double du, double radiusDip)
    {
        if (!double.IsFinite(du) || !double.IsFinite(radiusDip) || radiusDip <= 1e-6)
            return 0.0;
        double v = Math.Clamp(du / radiusDip, -1.0, 1.0);
        return 0.5 * radiusDip * (v + Math.Sin(Math.PI * v) / Math.PI);
    }

    /// <summary>
    /// Exact subpixel coordinate map X(u) along the continuous Dock resting axis [0..L].
    /// </summary>
    internal static double FisheyeMapX(double u, double uc, double envelope, double maxExtraScale, double radiusDip)
    {
        double e = double.IsFinite(envelope) ? Math.Clamp(envelope, 0.0, 1.0) : 0.0;
        double m = double.IsFinite(maxExtraScale) ? Math.Max(0.0, maxExtraScale) : 0.0;
        if (e <= 1e-5 || m <= 1e-5 || radiusDip <= 1e-6)
            return u;
        return u + e * m * FisheyeDisplacementKernel(u - uc, radiusDip);
    }

    /// <summary>
    /// Smooth 2-hop damped gravity-sine launch bounce curve (settling cleanly at 0.58s).
    /// </summary>
    internal static double EvaluateLaunchBounceOffsetY(double ageSec)
    {
        if (ageSec < 0.0 || ageSec >= 0.58) return 0.0;
        if (ageSec < 0.34)
        {
            double t1 = ageSec / 0.34;
            return -Math.Sin(t1 * Math.PI) * 14.0;
        }
        double t2 = (ageSec - 0.34) / 0.24;
        return -Math.Sin(t2 * Math.PI) * 5.5;
    }

    public DockWindow(ITaoViewServices services)
    {
        _services = services;
        InitializeComponent();

        DockNoiseLayer.Background = FrostedNoiseHelper.NoiseBrush;
        DockItemsPanel.SizeChanged += (_, e) =>
        {
            _basePanelWidth = e.NewSize.Width;
            _basePanelHeight = e.NewSize.Height;
            DockPillBorder.Width = Math.Max(120.0, _basePanelWidth + 40.0);
            DockPillBorder.Height = Math.Max(72.0, _basePanelHeight + 16.0);
            if (_fisheyeEnvelopeSpring.Pos <= 0.002)
            {
                DockPillScale.ScaleX = 1.0;
                DockPillTranslate.X = 0.0;
            }
        };
        Loaded += (_, _) => Dispatcher.BeginInvoke(RefreshSlotRestCenters, DispatcherPriority.Loaded);

        _autoHideDelayTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
        _autoHideDelayTimer.Tick += (_, _) =>
        {
            _autoHideDelayTimer.Stop();
            UpdateAutoHideVisualState();
        };

        _previewOpenTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(140) };
        _previewOpenTimer.Tick += (_, _) =>
        {
            _previewOpenTimer.Stop();
            if (_pendingPreviewSlot != null && _isPointerOverDock && !_isNativeTrayVisible && !_isSlidOut)
            {
                ShowWindowPreviewForSlot(_pendingPreviewSlot);
            }
        };

        _previewHideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _previewHideTimer.Tick += (_, _) =>
        {
            _previewHideTimer.Stop();
            if (!_isPointerOverDock && _previewWindow?.IsPointerInside != true)
            {
                HidePreviewImmediate();
            }
        };

        _services.Genie.RegisterIconBoundsProvider(GetIconBoundsScreenDip);

        _services.Config.ConfigChanged += OnConfigChanged;
        _services.Windows.WindowsChanged += OnWindowsChanged;
        _services.MagicWidgets.InstalledChanged += OnMagicInstalledChanged;
        _services.IconPacks.ActivePackChanged += OnIconPackChanged;
        _services.Shell.PrimaryDisplayChanged += OnPrimaryDisplayChanged;
        _services.Shell.DockAutoHideChanged += OnDockAutoHideChanged;
        _services.Shell.StatusChanged += OnShellStatusChanged;
        _services.Tray.ActivityBadgeChanged += OnTrayActivityBadgeChanged;
        _services.Tray.NativeOverflowVisibleChanged += OnNativeOverflowVisibleChanged;
        _services.ExtensionBridge.DockBounceRequested += OnExtensionDockBounceRequested;

        _isAutoHidden = _services.Shell.IsDockAutoHidden;
        _isNativeTrayVisible = _services.Tray.IsNativeOverflowVisible;
        ApplyDisplayAndConfig();
        RebuildDockItems();
        UpdateAutoHideVisualState(instant: true);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = DwmGlassHelper.GetHwnd(this);
        DwmGlassHelper.SetToolWindow(hwnd, noActivate: true);
        DwmGlassHelper.ApplyWin11DarkMode(hwnd, true);
        // NOTE: Strictly NO rectangular EnableAcrylicBlur on DockWindow (transparent magnification headroom above pill!)
    }

    protected override void OnClosed(EventArgs e)
    {
        StopPhysicsLoop();
        DisposePendingLaunches();
        _autoHideDelayTimer.Stop();
        _previewOpenTimer.Stop();
        _previewHideTimer.Stop();
        if (_previewWindow != null)
        {
            _previewWindow.Close();
            _previewWindow = null;
        }
        DisposeMagicGifImages();
        _services.Config.ConfigChanged -= OnConfigChanged;
        _services.Windows.WindowsChanged -= OnWindowsChanged;
        _services.MagicWidgets.InstalledChanged -= OnMagicInstalledChanged;
        _services.IconPacks.ActivePackChanged -= OnIconPackChanged;
        _services.Shell.PrimaryDisplayChanged -= OnPrimaryDisplayChanged;
        _services.Shell.DockAutoHideChanged -= OnDockAutoHideChanged;
        _services.Shell.StatusChanged -= OnShellStatusChanged;
        _services.Tray.ActivityBadgeChanged -= OnTrayActivityBadgeChanged;
        _services.Tray.NativeOverflowVisibleChanged -= OnNativeOverflowVisibleChanged;
        _services.ExtensionBridge.DockBounceRequested -= OnExtensionDockBounceRequested;
        base.OnClosed(e);
    }

    private void OnExtensionDockBounceRequested(string extensionId) => Dispatcher.BeginInvoke(() =>
    {
        var ext = _services.Extensions.Installed.FirstOrDefault(e =>
            e.IsEnabled && e.Manifest.Id.Equals(extensionId, StringComparison.OrdinalIgnoreCase));
        if (ext is null || string.IsNullOrWhiteSpace(ext.ResolvedEntryPointPath)) return;

        string targetExe = Path.GetFileName(ext.ResolvedEntryPointPath);
        var slot = _slots.FirstOrDefault(s =>
            (s.PrimaryWindow is not null &&
             string.Equals(Path.GetFileName(s.PrimaryWindow.ExecutablePath), targetExe, StringComparison.OrdinalIgnoreCase)) ||
            (s.PinnedItem is not null &&
             string.Equals(Path.GetFileName(s.PinnedItem.ExecutablePath), targetExe, StringComparison.OrdinalIgnoreCase)));
        if (slot is not null)
            TriggerBounce(slot);
    });

    private void OnConfigChanged(TaoViewConfig _) => Dispatcher.BeginInvoke(() =>
    {
        ApplyDisplayAndConfig();
        RebuildDockItems();
        UpdateAutoHideVisualState();
    });

    private void OnWindowsChanged(IReadOnlyList<WindowItem> windows) => Dispatcher.BeginInvoke(RebuildDockItems);
    private void OnMagicInstalledChanged(ImmutableArray<MagicEntry> _) => Dispatcher.BeginInvoke(RebuildDockItems);
    private void OnIconPackChanged() => Dispatcher.BeginInvoke(() =>
    {
        _lastDockSignature = string.Empty;
        RebuildDockItems();
    });
    private void OnPrimaryDisplayChanged(DisplayInfo info) => Dispatcher.BeginInvoke(ApplyDisplayAndConfig);

    private void OnShellStatusChanged(AppRuntimeStatus status) => Dispatcher.BeginInvoke(() =>
    {
        if (_isFullscreenPaused != status.IsFullscreenDetected)
        {
            _isFullscreenPaused = status.IsFullscreenDetected;
            SyncMagicGifPauseStates();
            SyncPendingLaunchMotion();
        }
    });

    private void OnDockAutoHideChanged(bool hidden) => Dispatcher.BeginInvoke(() =>
    {
        _isAutoHidden = hidden;
        UpdateAutoHideVisualState();
    });

    private void OnTrayActivityBadgeChanged(bool hasActivity) => Dispatcher.BeginInvoke(() =>
    {
        if (_trayActivityDot != null)
        {
            _trayActivityDot.Visibility = hasActivity ? Visibility.Visible : Visibility.Collapsed;
        }
    });

    private bool IsEffectiveObsidianStyle()
        => string.Equals(_services.IconPacks.EffectiveIconStyle, IconRenderStyles.DarkObsidian, StringComparison.Ordinal);

    private void OnNativeOverflowVisibleChanged(bool visible) => Dispatcher.BeginInvoke(() =>
    {
        _isNativeTrayVisible = visible;
        if (_trayMorphIcon != null) _trayMorphIcon.IconName = visible ? "X" : "ChevronUp";
        var trayBg = IsEffectiveObsidianStyle()
            ? ObsidianSpecialBg
            : SpecialLiquidGlassBg;
        if (_trayTileBorder != null) _trayTileBorder.Background = visible ? StartActiveBg : trayBg;

        if (visible)
        {
            _autoHideDelayTimer.Stop();
            _services.Shell.NotifyDockInteraction(true);
            HidePreviewImmediate();
            UpdateAutoHideVisualState();
        }
        else if (!_isPointerOverDock)
        {
            _services.Shell.NotifyDockInteraction(false);
            _autoHideDelayTimer.Stop();
            _autoHideDelayTimer.Start();
        }
    });

    /// <summary>
    /// Returns the screen DIP bounds of the Dock icon representing the given window handle (or Dock pill center fallback).
    /// </summary>
    public Rect? GetIconBoundsScreenDip(nint hwnd)
    {
        try
        {
            if (!IsLoaded || Visibility != Visibility.Visible) return null;

            var slot = _slots.FirstOrDefault(s => s.PrimaryWindow?.Hwnd == hwnd || s.MatchedHwnds.Contains(hwnd));
            FrameworkElement target = slot?.IconTile ?? (FrameworkElement)DockPillBorder;
            var rect = GetElementScreenDipRect(target);
            if (rect == null) return null;

            if (slot == null)
            {
                double cx = rect.Value.Left + rect.Value.Width * 0.5;
                double cy = rect.Value.Top + rect.Value.Height * 0.5;
                double sz = Math.Clamp(_services.Config.Current.Dock.IconSize, 36, 64);
                return new Rect(cx - sz * 0.5, cy - sz * 0.5, sz, sz);
            }

            return rect;
        }
        catch
        {
            return null;
        }
    }

    private static Rect? GetElementScreenDipRect(FrameworkElement el)
    {
        if (el.ActualWidth <= 0 || el.ActualHeight <= 0) return null;
        var source = PresentationSource.FromVisual(el);
        if (source?.CompositionTarget == null) return null;

        Point tlPx = el.PointToScreen(new Point(0, 0));
        Point brPx = el.PointToScreen(new Point(el.ActualWidth, el.ActualHeight));
        Matrix fromDev = source.CompositionTarget.TransformFromDevice;
        return new Rect(fromDev.Transform(tlPx), fromDev.Transform(brPx));
    }

    private void ApplyDisplayAndConfig()
    {
        var cfg = _services.Config.Current;
        var dock = cfg.Dock;
        bool isLiquid = ThemeManager.IsLiquidGlass(cfg);
        Visibility = dock.Enabled ? Visibility.Visible : Visibility.Collapsed;

        double bottomMargin = Math.Max(4, dock.BottomMargin);
        DockSlideContainer.Margin = new Thickness(0, 0, 0, bottomMargin);

        DockPillBorder.Background = FrostedNoiseHelper.GetL2DockSurfaceBrush(isLiquid, cfg.General.GlassOpacity);
        DockPillBorder.BorderBrush = isLiquid
            ? FreezeBrush(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF))
            : FreezeBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF));
        DockSpecularTopRim.Visibility = isLiquid ? Visibility.Collapsed : Visibility.Visible;
        DockGlisseRim.Visibility = isLiquid ? Visibility.Visible : Visibility.Collapsed;
        DockNoiseLayer.Opacity = isLiquid ? 0.35 : 1.0;
        TaoMotion.ApplyHighContrastFallback(DockPillBorder);
    }

    private string ComputeDockSignature(DockSettings dock, IReadOnlyList<WindowItem> running, IReadOnlyList<MagicEntry> magicDockItems)
    {
        var sb = new System.Text.StringBuilder(256);
        sb.Append(_services.IconPacks.Revision).Append('|')
          .Append(_services.IconPacks.EffectiveIconStyle).Append('|')
          .Append(dock.IconSize).Append('|')
          .Append(dock.ShowRunningIndicator).Append('|')
          .Append(dock.ShowSystemShortcuts).Append('|')
          .Append(dock.ShowStartButton).Append('|')
          .Append(dock.ShowTrayButton).Append(';');
        foreach (var p in dock.PinnedApps)
            sb.Append(p.Id).Append(':').Append((int)p.Kind).Append(':').Append(p.Name).Append(':').Append(p.AppUserModelId).Append(':').Append(p.IconPath).Append(',');
        sb.Append(';');
        // Exclude volatile w.Title / w.IsActive / w.IsMinimized from Dock structural signature; UpdateRunningSlotMetadata updates active pills in-place.
        foreach (var w in running)
            sb.Append(w.Hwnd).Append(':').Append(w.IsStandaloneApp ? 1 : 0).Append(w.Icon != null ? 1 : 0).Append(':').Append(w.AppGroupKey).Append(':').Append(w.AppDisplayName).Append(',');
        sb.Append(';');
        foreach (var m in magicDockItems)
            sb.Append(m.WidgetId).Append(':').Append(m.Revision).Append(':').Append(m.Order).Append(':').Append(m.Title).Append(':').Append(m.Icon).Append(':').Append((int)(m.DockSpec?.FrameStyle ?? MagicDockFrameStyle.Squircle)).Append(':').Append(m.DockSpec?.AssetFullPath).Append(':').Append(m.DockSpec?.BadgeText).Append(',');
        return sb.ToString();
    }

    private void UpdateRunningSlotMetadata(IReadOnlyList<WindowItem> running)
    {
        foreach (var slot in _slots)
        {
            if (slot.MatchedHwnds.Count == 0) continue;
            var primary = running.FirstOrDefault(w => w.Hwnd == slot.MatchedHwnds[0]);
            if (primary != null)
            {
                slot.PrimaryWindow = primary;
                slot.Label = !string.IsNullOrWhiteSpace(primary.AppDisplayName)
                    ? (!string.IsNullOrWhiteSpace(primary.Title) ? $"{primary.AppDisplayName} · {primary.Title}" : primary.AppDisplayName)
                    : (string.IsNullOrWhiteSpace(primary.Title) ? primary.ProcessName : primary.Title);
                if (slot.IndicatorDot != null)
                {
                    slot.IndicatorDot.Width = primary.IsActive ? 12 : 4;
                    slot.IndicatorDot.Background = primary.IsActive ? ActivePillBrush : RunningDotBrush;
                }
            }
        }
        if (_hoveredSlot != null && _previewWindow?.IsVisible == true && _hoveredSlot.MatchedHwnds.Count > 0)
        {
            ShowWindowPreviewForSlot(_hoveredSlot);
        }
    }

    private void RebuildDockItems()
    {
        var cfg = _services.Config.Current;
        var dock = cfg.Dock;
        double iconSize = Math.Clamp(dock.IconSize, 36, 64);
        var running = _services.Windows.RunningWindows;
        var installed = _services.MagicWidgets.Installed;
        var magicDockItems = installed.IsDefaultOrEmpty
            ? new List<MagicEntry>()
            : installed
                .Where(e => e.Surface == MagicSurface.Dock && e.Enabled)
                .OrderBy(e => e.Order)
                .ThenBy(e => e.UpdatedUtc)
                .Take(4)
                .ToList();

        string sig = ComputeDockSignature(dock, running, magicDockItems);
        if (sig == _lastDockSignature && _slots.Count > 0)
        {
            UpdateRunningSlotMetadata(running);
            ResolvePendingLaunches(running);
            return;
        }
        _lastDockSignature = sig;

        var prevScales = _slots.ToDictionary(s => s.SlotKey, s => s.CurrentScale, StringComparer.Ordinal);
        string? prevHoveredKey = _hoveredSlot?.SlotKey;

        DisposeMagicGifImages();
        DockItemsPanel.Children.Clear();
        _slots.Clear();
        _dividers.Clear();
        _hoveredSlot = null;
        if (!_isPointerOverDock && _previewWindow?.IsPointerInside != true)
        {
            HidePreviewImmediate();
        }
        _startTileBorder = null;
        _startIsFullBleedPackIcon = false;
        _trayTileBorder = null;
        _trayMorphIcon = null;
        _trayActivityDot = null;

        // ===== 1. LEFT ANCHOR: START MENU SLOT =====
        if (dock.ShowStartButton)
        {
            var startPin = new PinnedAppItem { Id = "sys-start", Name = "开始菜单", Kind = PinnedItemKind.StartMenu };
            AddSpecialActionSlot("sys:start", "开始菜单", startPin, iconSize, prevScales);
            DockItemsPanel.Children.Add(CreateTrackedDivider(iconSize));
        }

        // ===== 2. PINNED APPS (with 1:1 IconCompositor Liquid Glass Squircle Tiles!) =====
        var appPins = dock.PinnedApps.Where(p => p.Kind is PinnedItemKind.App or PinnedItemKind.Folder or PinnedItemKind.WindowsSettings).ToList();
        var sysPins = dock.PinnedApps.Where(p => p.Kind is PinnedItemKind.ThisPC or PinnedItemKind.RecycleBin).ToList();
        var claimedHwnds = new HashSet<nint>();

        foreach (var pin in appPins)
        {
            var matched = MatchRunningWindows(pin, running, claimedHwnds);
            foreach (var w in matched) claimedHwnds.Add(w.Hwnd);

            var primary = matched.FirstOrDefault(w => w.IsActive) ?? matched.FirstOrDefault();
            string fallbackIconTarget = !string.IsNullOrWhiteSpace(pin.IconPath)
                ? pin.IconPath
                : (!string.IsNullOrWhiteSpace(pin.AppUserModelId) ? $"shell:AppsFolder\\{pin.AppUserModelId}" : pin.ExecutablePath);
            ImageSource? icon = pin.Kind == PinnedItemKind.WindowsSettings
                ? (_services.Windows.GetWindowsSettingsIcon() ?? primary?.Icon)
                : (primary?.Icon ?? _services.Windows.GetIconForPath(fallbackIconTarget, 128));

            string label = primary != null && !string.IsNullOrWhiteSpace(primary.Title)
                ? $"{pin.Name} · {primary.Title}"
                : pin.Name;

            AddAppDockSlot($"pin:{pin.Id}", label, icon, pin, primary, matched.Select(m => m.Hwnd).ToList(), iconSize, dock.ShowRunningIndicator, prevScales);
        }

        // ===== 3. UNPINNED RUNNING WINDOWS (Standalone Edge/Chromium PWAs grouped independently by AppGroupKey!) =====
        var unpinnedRunning = running.Where(w => !claimedHwnds.Contains(w.Hwnd)).ToList();
        if (unpinnedRunning.Count > 0 && appPins.Count > 0)
        {
            DockItemsPanel.Children.Add(CreateTrackedDivider(iconSize));
        }

        var emittedStandaloneGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var win in unpinnedRunning)
        {
            if (win.IsStandaloneApp && !string.IsNullOrWhiteSpace(win.AppGroupKey))
            {
                if (!emittedStandaloneGroups.Add(win.AppGroupKey)) continue;

                var group = unpinnedRunning
                    .Where(x => x.IsStandaloneApp && string.Equals(x.AppGroupKey, win.AppGroupKey, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                var primary = group.FirstOrDefault(x => x.IsActive) ?? group[0];

                string iconSourcePath = !string.IsNullOrWhiteSpace(primary.RelaunchIconResource)
                    ? primary.RelaunchIconResource
                    : (!string.IsNullOrWhiteSpace(primary.AppUserModelId) ? $"shell:AppsFolder\\{primary.AppUserModelId}" : primary.ExecutablePath);
                var icon = primary.Icon ?? _services.Windows.GetIconForPath(iconSourcePath, 128);

                string label = !string.IsNullOrWhiteSpace(primary.AppDisplayName)
                    ? (string.IsNullOrWhiteSpace(primary.Title) || string.Equals(primary.Title, primary.AppDisplayName, StringComparison.OrdinalIgnoreCase)
                        ? primary.AppDisplayName
                        : $"{primary.AppDisplayName} · {primary.Title}")
                    : (string.IsNullOrWhiteSpace(primary.Title) ? primary.ProcessName : primary.Title);

                AddAppDockSlot(
                    $"app:{win.AppGroupKey.ToLowerInvariant()}",
                    label,
                    icon,
                    null,
                    primary,
                    group.Select(x => x.Hwnd).ToList(),
                    iconSize,
                    dock.ShowRunningIndicator,
                    prevScales);
                continue;
            }

            var winIcon = win.Icon ?? _services.Windows.GetIconForPath(win.ExecutablePath, 128);
            string winLabel = string.IsNullOrWhiteSpace(win.Title) ? win.ProcessName : win.Title;
            AddAppDockSlot($"hwnd:{win.Hwnd}", winLabel, winIcon, null, win, new List<nint> { win.Hwnd }, iconSize, dock.ShowRunningIndicator, prevScales);
        }

        // ===== 3B. MAGIC PANEL DOCK ITEMS / ANIMATED GIF DECORATIONS (max 4, integrated into cosine-wave physics!) =====
        var nextMagicDockIds = new HashSet<Guid>();
        if (magicDockItems.Count > 0)
        {
            if (DockItemsPanel.Children.Count > 0)
            {
                DockItemsPanel.Children.Add(CreateTrackedDivider(iconSize));
            }
            for (int mi = 0; mi < magicDockItems.Count; mi++)
            {
                var magicItem = magicDockItems[mi];
                nextMagicDockIds.Add(magicItem.WidgetId);
                bool isNewlyAdded = _hasInitializedMagicDock && !_knownMagicDockIds.Contains(magicItem.WidgetId);
                AddMagicDockSlot(magicItem, mi, magicDockItems.Count, iconSize, prevScales, isNewlyAdded);
            }
        }
        _knownMagicDockIds.Clear();
        foreach (var id in nextMagicDockIds) _knownMagicDockIds.Add(id);
        _hasInitializedMagicDock = true;

        // ===== 4. SYSTEM SHORTCUTS (This PC + Recycle Bin) + RIGHT TAIL NATIVE TRAY VIEWER =====
        bool hasRightCluster = dock.ShowSystemShortcuts || dock.ShowTrayButton;
        if (hasRightCluster && DockItemsPanel.Children.Count > 0)
        {
            DockItemsPanel.Children.Add(CreateTrackedDivider(iconSize));
        }

        if (dock.ShowSystemShortcuts)
        {
            if (sysPins.Count == 0)
            {
                sysPins.Add(new PinnedAppItem { Id = "sys-pc", Name = "此电脑", ExecutablePath = "shell:MyComputerFolder", Kind = PinnedItemKind.ThisPC });
                sysPins.Add(new PinnedAppItem { Id = "sys-trash", Name = "回收站", ExecutablePath = "shell:RecycleBinFolder", Kind = PinnedItemKind.RecycleBin });
            }

            foreach (var sys in sysPins)
            {
                var icon = _services.Windows.GetIconForPath(sys.IconPath ?? sys.ExecutablePath, 128);
                AddAppDockSlot($"sys:{sys.Id}", sys.Name, icon, sys, null, new List<nint>(), iconSize, showIndicator: false, prevScales);
            }
        }

        if (dock.ShowTrayButton)
        {
            var trayPin = new PinnedAppItem { Id = "sys-tray", Name = "系统托盘图标", Kind = PinnedItemKind.TrayDrawer };
            AddSpecialActionSlot("sys:tray", "系统托盘图标", trayPin, iconSize, prevScales);
        }

        if (_isPointerOverDock && prevHoveredKey != null)
        {
            _hoveredSlot = _slots.FirstOrDefault(s => s.SlotKey == prevHoveredKey);
        }
        if (_previewWindow?.IsVisible == true)
        {
            var previewSlot = prevHoveredKey != null ? _slots.FirstOrDefault(s => s.SlotKey == prevHoveredKey) : null;
            if (previewSlot != null && previewSlot.MatchedHwnds.Count > 0)
            {
                ShowWindowPreviewForSlot(previewSlot);
            }
            else
            {
                HidePreviewImmediate();
            }
        }
        ReattachPendingDots();
        ResolvePendingLaunches(running);
        Dispatcher.BeginInvoke(RefreshSlotRestCenters, DispatcherPriority.Loaded);
    }

    private static List<WindowItem> MatchRunningWindows(PinnedAppItem pin, IReadOnlyList<WindowItem> running, HashSet<nint> claimed)
    {
        var list = new List<WindowItem>();
        if (pin.Kind == PinnedItemKind.WindowsSettings)
        {
            foreach (var w in running)
            {
                if (claimed.Contains(w.Hwnd)) continue;
                if (string.Equals(w.ProcessName, "SystemSettings", StringComparison.OrdinalIgnoreCase))
                    list.Add(w);
            }
            return list;
        }

        foreach (var w in running)
        {
            if (claimed.Contains(w.Hwnd)) continue;
            if (WindowIdentityHelper.IsPinnedAppMatch(pin, w))
            {
                list.Add(w);
            }
        }

        return list;
    }
}
