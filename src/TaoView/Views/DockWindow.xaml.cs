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
        public required Border HoverGlow { get; init; }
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

    private void AddSpecialActionSlot(string slotKey, string label, PinnedAppItem item, double iconSize, Dictionary<string, double> prevScales)
    {
        double slotBaseWidth = Math.Round(iconSize) + 8;
        double initScale = prevScales.TryGetValue(slotKey, out double ps) ? ps : 1.0;
        var scale = new ScaleTransform(initScale, initScale);
        var translate = new TranslateTransform(0.0, -(initScale - 1.0) * iconSize * 0.22);
        var tg = new TransformGroup();
        tg.Children.Add(scale);
        tg.Children.Add(translate);

        var container = new Grid
        {
            Width = slotBaseWidth,
            Height = Math.Round(iconSize) + 14,
            VerticalAlignment = VerticalAlignment.Bottom,
            Cursor = Cursors.Hand,
            Background = Brushes.Transparent
        };

        var hoverGlow = new Border
        {
            Width = iconSize + 6,
            Height = iconSize + 6,
            CornerRadius = new CornerRadius(iconSize * 0.29),
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 7),
            Background = SoftHoverAuraBrush,
            Opacity = 0,
            IsHitTestVisible = false
        };

        // Match IconCompositor's 90% inner Squircle tile size & anisotropic glass rim so Start/Tray harmonize 1:1 with app icons
        bool isObsidianStyle = IsEffectiveObsidianStyle();
        Brush specialBg = isObsidianStyle ? ObsidianSpecialBg : SpecialLiquidGlassBg;
        Brush specialRim = isObsidianStyle ? ObsidianSpecialRim : SpecialLiquidGlassRim;

        var startPackResolved = item.Kind == PinnedItemKind.StartMenu
            ? _services.IconPacks.ResolveIcon(new IconPackLookupRequest(Kind: PinnedItemKind.StartMenu))
            : null;
        bool fullBleedStart = startPackResolved is { CompositeWithGlassTile: false };

        double glassTileSz = fullBleedStart ? iconSize + 4 : Math.Round((iconSize + 4) * 0.90);
        var tile = new Border
        {
            Width = glassTileSz,
            Height = glassTileSz,
            CornerRadius = new CornerRadius(Math.Round(glassTileSz * 0.27)),
            VerticalAlignment = VerticalAlignment.Bottom,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, fullBleedStart ? 8 : 11),
            Background = fullBleedStart ? Brushes.Transparent : ((item.Kind == PinnedItemKind.TrayDrawer && _isNativeTrayVisible) ? StartActiveBg : specialBg),
            BorderBrush = fullBleedStart ? Brushes.Transparent : specialRim,
            BorderThickness = new Thickness(fullBleedStart ? 0 : 1),
            RenderTransformOrigin = new Point(0.5, 1.0),
            RenderTransform = tg
        };

        if (item.Kind == PinnedItemKind.StartMenu)
        {
            _startTileBorder = tile;
            _startIsFullBleedPackIcon = fullBleedStart;
            if (startPackResolved is not null)
            {
                double imgSz = fullBleedStart ? glassTileSz : Math.Round(glassTileSz * 0.68);
                var startImg = new Image
                {
                    Source = startPackResolved.Image,
                    Width = imgSz,
                    Height = imgSz,
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                RenderOptions.SetBitmapScalingMode(startImg, BitmapScalingMode.HighQuality);
                tile.Child = startImg;
            }
            else
            {
                tile.Child = new MorphIcon
                {
                    IconName = "WindowsStart",
                    IconSize = 24,
                    StrokeThickness = 1.5,
                    Foreground = WhiteBrush,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
            }
        }
        else // TrayDrawer -> 1:1 Native Windows 11 Overflow Flyout anchored above Dock!
        {
            _trayTileBorder = tile;
            var grid = new Grid();
            _trayMorphIcon = new MorphIcon
            {
                IconName = _isNativeTrayVisible ? "X" : "ChevronUp",
                IconSize = 15,
                StrokeThickness = 1.5,
                Foreground = WhiteBrush,
                Spring = MorphSpring.Snappy,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            _trayActivityDot = new Ellipse
            {
                Width = 6,
                Height = 6,
                Fill = TrayBadgeBlue,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 5, 5, 0),
                Visibility = _services.Tray.HasActivityBadge ? Visibility.Visible : Visibility.Collapsed
            };
            grid.Children.Add(_trayMorphIcon);
            grid.Children.Add(_trayActivityDot);
            tile.Child = grid;
        }

        container.Children.Add(hoverGlow);
        container.Children.Add(tile);

        var slot = new DockSlot
        {
            SlotKey = slotKey,
            Container = container,
            IconTile = tile,
            HoverGlow = hoverGlow,
            Scale = scale,
            Translate = translate,
            Label = label,
            PinnedItem = item,
            BaseSlotWidth = slotBaseWidth,
            CurrentScale = initScale
        };

        container.MouseLeftButtonUp += async (_, e) =>
        {
            e.Handled = true;
            TriggerBounce(slot);
            if (item.Kind == PinnedItemKind.StartMenu)
            {
                PulseStartBackplate();
                _services.Tray.ToggleStartMenu();
            }
            else if (item.Kind == PinnedItemKind.TrayDrawer)
            {
                await ToggleNativeSystemTrayAsync();
            }
        };

        _slots.Add(slot);
        DockItemsPanel.Children.Add(container);
    }

    private async Task ToggleNativeSystemTrayAsync()
    {
        _services.Tray.ClearActivityBadge();
        var btnRect = _trayTileBorder != null ? GetElementScreenDipRect(_trayTileBorder) : null;
        var pillRect = GetElementScreenDipRect(DockPillBorder);

        // Anchor horizontally to the Tray button center, and vertically to DockPillBorder's top edge!
        Rect anchor;
        if (btnRect.HasValue && pillRect.HasValue)
        {
            anchor = new Rect(btnRect.Value.Left, pillRect.Value.Top, btnRect.Value.Width, pillRect.Value.Height);
        }
        else if (btnRect.HasValue)
        {
            anchor = btnRect.Value;
        }
        else
        {
            anchor = new Rect(Left + Width - 80, Top + ActualHeight - 78, 48, 72);
        }

        await _services.Tray.ToggleNativeOverflowFlyoutAsync(anchor);
    }

    private void PulseStartBackplate()
    {
        if (_startTileBorder == null || _startIsFullBleedPackIcon) return;
        Brush restBg = IsEffectiveObsidianStyle()
            ? ObsidianSpecialBg
            : SpecialLiquidGlassBg;
        _startTileBorder.Background = StartActiveBg;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(360) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (_startTileBorder != null) _startTileBorder.Background = restBg;
        };
        timer.Start();
    }

    private void AddAppDockSlot(
        string slotKey,
        string label,
        ImageSource? icon,
        PinnedAppItem? pinned,
        WindowItem? runningWin,
        List<nint> matchedHwnds,
        double iconSize,
        bool showIndicator,
        Dictionary<string, double> prevScales)
    {
        double slotBaseWidth = Math.Round(iconSize) + 8;
        double initScale = prevScales.TryGetValue(slotKey, out double ps) ? ps : 1.0;
        var scale = new ScaleTransform(initScale, initScale);
        var translate = new TranslateTransform(0.0, -(initScale - 1.0) * iconSize * 0.22);
        var tg = new TransformGroup();
        tg.Children.Add(scale);
        tg.Children.Add(translate);

        var container = new Grid
        {
            Width = slotBaseWidth,
            Height = Math.Round(iconSize) + 14,
            VerticalAlignment = VerticalAlignment.Bottom,
            Cursor = Cursors.Hand,
            Background = Brushes.Transparent
        };

        var hoverGlow = new Border
        {
            Width = iconSize + 6,
            Height = iconSize + 6,
            CornerRadius = new CornerRadius(iconSize * 0.29),
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 7),
            Background = SoftHoverAuraBrush,
            Opacity = 0,
            IsHitTestVisible = false
        };

        // 1:1 Honor Magic 视界: IconCompositor already bakes the unified Liquid Glass Squircle tile + anisotropic specular rim + bottom shadow!
        // Render cleanly with ZERO clunky flat gray box around icons!
        bool isObsidianFallback = IsEffectiveObsidianStyle();
        double drawSize = icon != null ? iconSize + 4 : Math.Round((iconSize + 4) * 0.90);

        var tile = new Border
        {
            Width = drawSize,
            Height = drawSize,
            CornerRadius = new CornerRadius(Math.Round(drawSize * 0.27)),
            VerticalAlignment = VerticalAlignment.Bottom,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, icon != null ? 8 : 11),
            Background = icon == null ? (isObsidianFallback ? ObsidianSpecialBg : SpecialLiquidGlassBg) : Brushes.Transparent,
            BorderBrush = icon == null ? (isObsidianFallback ? ObsidianSpecialRim : SpecialLiquidGlassRim) : Brushes.Transparent,
            BorderThickness = icon == null ? new Thickness(1) : new Thickness(0),
            RenderTransformOrigin = new Point(0.5, 1.0),
            RenderTransform = tg
        };

        if (icon != null)
        {
            var img = new Image
            {
                Source = icon,
                Width = drawSize,
                Height = drawSize,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            tile.Child = img;
        }
        else
        {
            tile.Child = CreateFallbackVectorIcon(pinned?.Kind ?? PinnedItemKind.App, iconSize);
        }

        container.Children.Add(hoverGlow);
        container.Children.Add(tile);

        // Restrained pure-white 2-state running indicator (4x4 dot / 12x4 active white pill)
        Border? indicatorDot = null;
        if (showIndicator && runningWin != null)
        {
            bool isActive = runningWin.IsActive;
            indicatorDot = new Border
            {
                Width = isActive ? 12 : 4,
                Height = 4,
                CornerRadius = new CornerRadius(2),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 0, 2),
                Background = isActive ? ActivePillBrush : RunningDotBrush
            };
            container.Children.Add(indicatorDot);
        }

        var slot = new DockSlot
        {
            SlotKey = slotKey,
            Container = container,
            IconTile = tile,
            HoverGlow = hoverGlow,
            Scale = scale,
            Translate = translate,
            Label = label,
            PinnedItem = pinned,
            IndicatorDot = indicatorDot,
            PrimaryWindow = runningWin,
            MatchedHwnds = matchedHwnds,
            BaseSlotWidth = slotBaseWidth,
            CurrentScale = initScale
        };

        container.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            HidePreviewImmediate();
            TriggerBounce(slot);
            ExecuteSlotClick(slot);
        };

        container.ContextMenu = new ContextMenu { Style = (Style)FindResource("TaoContextMenuStyle") };
        container.ContextMenuOpening += (_, _) => PopulateSlotContextMenu(container.ContextMenu!, slot);

        _slots.Add(slot);
        DockItemsPanel.Children.Add(container);
    }

    private string _lastClickedSlotKey = string.Empty;
    private long _lastSlotClickTickMs;

    private void ExecuteSlotClick(DockSlot slot)
    {
        // Guard against accidental double-clicks firing duplicate launches or bouncing a just-restored window
        long nowMs = Environment.TickCount64;
        if (string.Equals(_lastClickedSlotKey, slot.SlotKey, StringComparison.Ordinal) &&
            nowMs - _lastSlotClickTickMs < 320)
        {
            return;
        }
        _lastClickedSlotKey = slot.SlotKey;
        _lastSlotClickTickMs = nowMs;

        if (slot.PinnedItem != null && slot.PinnedItem.Kind is PinnedItemKind.ThisPC or PinnedItemKind.RecycleBin or PinnedItemKind.WindowsSettings)
        {
            if (slot.PinnedItem.Kind == PinnedItemKind.WindowsSettings &&
                slot.PrimaryWindow != null &&
                _services.Windows.IsWindowAliveAndVisible(slot.PrimaryWindow.Hwnd))
            {
                _services.Windows.ActivateOrToggleWindow(slot.PrimaryWindow.Hwnd, GetIconBoundsScreenDip(slot.PrimaryWindow.Hwnd));
            }
            else
            {
                _services.Windows.OpenSystemShortcut(slot.PinnedItem.Kind);
            }
            return;
        }

        if (slot.PrimaryWindow != null)
        {
            var aliveHwnds = slot.MatchedHwnds.Count > 0
                ? slot.MatchedHwnds.Where(h => _services.Windows.IsWindowAliveAndVisible(h)).ToList()
                : (_services.Windows.IsWindowAliveAndVisible(slot.PrimaryWindow.Hwnd)
                    ? new List<nint> { slot.PrimaryWindow.Hwnd }
                    : new List<nint>());

            if (aliveHwnds.Count > 0)
            {
                var iconRect = GetIconBoundsScreenDip(aliveHwnds[0]) ?? GetElementScreenDipRect(slot.IconTile);
                _services.Windows.ActivateOrToggleWindowGroup(aliveHwnds, iconRect);
                return;
            }
        }

        if (slot.PinnedItem != null && !string.IsNullOrWhiteSpace(slot.PinnedItem.ExecutablePath))
        {
            var iconRect = GetElementScreenDipRect(slot.IconTile);
            _services.Windows.ActivateOrLaunchPinnedApp(slot.PinnedItem, iconRect);
        }
    }

    private static MorphIcon CreateDockMenuIcon(string iconName, Brush? brush = null) => new()
    {
        IconName = iconName,
        IconSize = 14.5,
        StrokeThickness = 1.5,
        Foreground = brush ?? FreezeBrush(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF))
    };

    private void PopulateSlotContextMenu(ContextMenu menu, DockSlot slot)
    {
        menu.Items.Clear();
        var itemStyle = (Style)FindResource("TaoMenuItemStyle");
        var sepStyle = (Style)FindResource("TaoMenuSeparatorStyle");
        var dangerStyle = (Style)FindResource("TaoDangerMenuItemStyle");
        var accentBrush = FreezeBrush(Color.FromRgb(0x59, 0xA4, 0xFF));
        var dangerBrush = FreezeBrush(Color.FromRgb(0xFF, 0x85, 0x89));

        if (slot.PrimaryWindow != null)
        {
            var hwnd = slot.PrimaryWindow.Hwnd;

            var focusItem = new MenuItem
            {
                Header = slot.PrimaryWindow.IsMinimized ? "还原窗口" : "切换到窗口",
                Icon = CreateDockMenuIcon("ExternalLink", accentBrush),
                Style = itemStyle
            };
            focusItem.Click += (_, _) => _services.Windows.ActivateOrToggleWindow(hwnd, GetIconBoundsScreenDip(hwnd));
            menu.Items.Add(focusItem);

            if (!slot.PrimaryWindow.IsMinimized)
            {
                var minItem = new MenuItem
                {
                    Header = "最小化到 Dock",
                    Icon = CreateDockMenuIcon("ChevronDown"),
                    Style = itemStyle
                };
                minItem.Click += (_, _) => _services.Windows.MinimizeWindow(hwnd, GetIconBoundsScreenDip(hwnd));
                menu.Items.Add(minItem);
            }

            if (slot.PinnedItem == null &&
                (!string.IsNullOrWhiteSpace(slot.PrimaryWindow.ExecutablePath) || !string.IsNullOrWhiteSpace(slot.PrimaryWindow.AppUserModelId)))
            {
                var pinItem = new MenuItem
                {
                    Header = "固定到 Dock",
                    Icon = CreateDockMenuIcon("Star"),
                    Style = itemStyle
                };
                pinItem.Click += (_, _) =>
                {
                    var candidate = BuildPinnedItemFromWindow(slot.PrimaryWindow);
                    _services.Config.Update(cfg =>
                    {
                        if (!cfg.Dock.PinnedApps.Any(p => IsSamePinnedIdentity(p, candidate)))
                        {
                            cfg.Dock.PinnedApps.Add(candidate);
                        }
                    });
                };
                menu.Items.Add(pinItem);
            }

            var closeItem = new MenuItem
            {
                Header = "关闭窗口",
                Icon = CreateDockMenuIcon("X"),
                Style = itemStyle
            };
            closeItem.Click += (_, _) => _services.Windows.CloseWindow(hwnd);
            menu.Items.Add(closeItem);
        }

        if (slot.MatchedHwnds.Count > 0)
        {
            var hwndsSnapshot = slot.MatchedHwnds.ToArray();
            bool isStandalone = slot.PrimaryWindow?.IsStandaloneApp == true;

            menu.Items.Add(new Separator { Style = sepStyle });
            var quitItem = new MenuItem
            {
                Header = "完全退出",
                Icon = CreateDockMenuIcon("Power", dangerBrush),
                Style = dangerStyle
            };
            quitItem.Click += (_, _) => _services.Windows.QuitRunningWindows(hwndsSnapshot, isStandalone);
            menu.Items.Add(quitItem);
            menu.Items.Add(new Separator { Style = sepStyle });
        }

        if (slot.PinnedItem != null && slot.PinnedItem.Kind is PinnedItemKind.App or PinnedItemKind.Folder)
        {
            var pin = slot.PinnedItem;

            if (slot.PrimaryWindow == null && _services.Windows.HasRunningBackgroundProcess(pin))
            {
                var wakeItem = new MenuItem
                {
                    Header = "唤醒窗口（托盘运行中）",
                    Icon = CreateDockMenuIcon("ExternalLink", accentBrush),
                    Style = itemStyle
                };
                wakeItem.Click += (_, _) => _services.Windows.ActivateOrLaunchPinnedApp(pin, GetElementScreenDipRect(slot.IconTile));
                menu.Items.Add(wakeItem);
            }

            var launchNew = new MenuItem
            {
                Header = "启动新实例",
                Icon = CreateDockMenuIcon("Plus"),
                Style = itemStyle
            };
            launchNew.Click += (_, _) => _services.Windows.LaunchApp(pin.ExecutablePath, pin.Arguments);
            menu.Items.Add(launchNew);

            var unpin = new MenuItem
            {
                Header = "从 Dock 移除",
                Icon = CreateDockMenuIcon("Trash2"),
                Style = itemStyle
            };
            unpin.Click += (_, _) => _services.Config.Update(cfg => cfg.Dock.PinnedApps.RemoveAll(p => p.Id == pin.Id));
            menu.Items.Add(unpin);
        }

        if (slot.PinnedItem?.Kind == PinnedItemKind.RecycleBin)
        {
            var openBin = new MenuItem
            {
                Header = "打开回收站",
                Icon = CreateDockMenuIcon("ExternalLink", accentBrush),
                Style = itemStyle
            };
            openBin.Click += (_, _) => _services.Windows.OpenSystemShortcut(PinnedItemKind.RecycleBin);
            menu.Items.Add(openBin);

            var rbInfo = DiskCleaner.QueryRecycleBin();
            string emptyHeader = rbInfo.Available
                ? (rbInfo.ItemCount > 0 ? $"清空回收站（{rbInfo.ItemCount} 项）..." : "清空回收站（已空）")
                : "清空回收站...";
            var emptyBin = new MenuItem
            {
                Header = emptyHeader,
                Icon = CreateDockMenuIcon("Trash2", dangerBrush),
                Style = dangerStyle,
                IsEnabled = !rbInfo.Available || rbInfo.ItemCount > 0
            };
            emptyBin.Click += async (_, _) =>
            {
                var fresh = DiskCleaner.QueryRecycleBin();
                if (fresh.Available && fresh.ItemCount == 0)
                {
                    _services.Windows.InvalidateShellIcon(PinnedItemKind.RecycleBin);
                    _lastDockSignature = string.Empty;
                    RebuildDockItems();
                    return;
                }

                var confirm = System.Windows.MessageBox.Show(
                    DiskCleaner.BuildEmptyRecycleBinConfirmMessage(fresh),
                    "清空回收站",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning,
                    MessageBoxResult.No);
                if (confirm != MessageBoxResult.Yes) return;

                await Task.Run(() => DiskCleaner.EmptyRecycleBin(showProgressUi: false, playSound: true));
                _services.Windows.InvalidateShellIcon(PinnedItemKind.RecycleBin);
                _lastDockSignature = string.Empty;
                RebuildDockItems();
            };
            menu.Items.Add(emptyBin);
            menu.Items.Add(new Separator { Style = sepStyle });
        }

        var addApp = new MenuItem
        {
            Header = "添加应用到 Dock...",
            Icon = CreateDockMenuIcon("LayoutGrid"),
            Style = itemStyle
        };
        addApp.Click += (_, _) =>
        {
            var picked = _services.Windows.PickApplicationExecutable();
            if (picked != null) _services.Config.Update(cfg => cfg.Dock.PinnedApps.Add(picked));
        };
        menu.Items.Add(addApp);

        var dockSettings = new MenuItem
        {
            Header = "Dock 设置...",
            Icon = CreateDockMenuIcon("ControlCenter"),
            Style = itemStyle
        };
        dockSettings.Click += (_, _) => _services.Shell.OpenSettings(SettingsTab.Dock);
        menu.Items.Add(dockSettings);
    }

    private static PinnedAppItem BuildPinnedItemFromWindow(WindowItem win)
    {
        string displayName = !string.IsNullOrWhiteSpace(win.AppDisplayName)
            ? win.AppDisplayName
            : (!string.IsNullOrWhiteSpace(win.Title) ? win.Title : win.ProcessName);

        if (win.IsStandaloneApp)
        {
            // Win11 MSIX Edge/Chromium PWA (e.g. muse.ai-B8452CE7_...!App)
            if (!string.IsNullOrWhiteSpace(win.AppUserModelId) && win.AppUserModelId.Contains('!'))
            {
                string appsFolderPath = $"shell:AppsFolder\\{win.AppUserModelId}";
                return new PinnedAppItem
                {
                    Name = displayName,
                    ExecutablePath = appsFolderPath,
                    AppUserModelId = win.AppUserModelId,
                    IconPath = !string.IsNullOrWhiteSpace(win.RelaunchIconResource) ? win.RelaunchIconResource : appsFolderPath,
                    Kind = PinnedItemKind.App
                };
            }

            // Classic Chromium/Edge --app-id= / RelaunchCommand PWA
            if (WindowIdentityHelper.TrySplitCommandLine(win.RelaunchCommand, out string rExe, out string? rArgs))
            {
                return new PinnedAppItem
                {
                    Name = displayName,
                    ExecutablePath = rExe,
                    Arguments = rArgs,
                    AppUserModelId = win.AppUserModelId,
                    IconPath = !string.IsNullOrWhiteSpace(win.RelaunchIconResource)
                        ? win.RelaunchIconResource
                        : (!string.IsNullOrWhiteSpace(win.AppUserModelId) ? $"shell:AppsFolder\\{win.AppUserModelId}" : null),
                    Kind = PinnedItemKind.App
                };
            }

            if (!string.IsNullOrWhiteSpace(win.AppUserModelId))
            {
                string appsFolderPath = $"shell:AppsFolder\\{win.AppUserModelId}";
                return new PinnedAppItem
                {
                    Name = displayName,
                    ExecutablePath = appsFolderPath,
                    AppUserModelId = win.AppUserModelId,
                    IconPath = !string.IsNullOrWhiteSpace(win.RelaunchIconResource) ? win.RelaunchIconResource : appsFolderPath,
                    Kind = PinnedItemKind.App
                };
            }
        }

        return new PinnedAppItem
        {
            Name = string.IsNullOrWhiteSpace(win.AppDisplayName)
                ? (string.IsNullOrWhiteSpace(win.ProcessName) ? win.Title : win.ProcessName)
                : win.AppDisplayName,
            ExecutablePath = win.ExecutablePath,
            Kind = PinnedItemKind.App
        };
    }

    private static bool IsSamePinnedIdentity(PinnedAppItem existing, PinnedAppItem candidate)
    {
        string? existingAumid = WindowIdentityHelper.GetEffectivePinAumid(existing);
        string? candidateAumid = WindowIdentityHelper.GetEffectivePinAumid(candidate);
        if (!string.IsNullOrWhiteSpace(existingAumid) || !string.IsNullOrWhiteSpace(candidateAumid))
        {
            return string.Equals(existingAumid, candidateAumid, StringComparison.OrdinalIgnoreCase);
        }

        string? existingAppId = WindowIdentityHelper.ExtractChromiumAppId(existing.Arguments);
        string? candidateAppId = WindowIdentityHelper.ExtractChromiumAppId(candidate.Arguments);
        if (!string.IsNullOrWhiteSpace(existingAppId) || !string.IsNullOrWhiteSpace(candidateAppId))
        {
            return string.Equals(existingAppId, candidateAppId, StringComparison.OrdinalIgnoreCase);
        }

        return string.Equals(existing.ExecutablePath, candidate.ExecutablePath, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(existing.Arguments ?? string.Empty, candidate.Arguments ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    // ==================== Wave Magnification, Preview & Bounce Physics (0.00% CPU when idle!) ====================

    private void RefreshSlotRestCenters()
    {
        if (DockItemsPanel.ActualWidth > 0)
            _basePanelWidth = DockItemsPanel.ActualWidth;
        if (DockItemsPanel.ActualHeight > 0)
            _basePanelHeight = DockItemsPanel.ActualHeight;

        foreach (var slot in _slots)
        {
            if (slot.Container.ActualWidth > 0)
            {
                Point p0 = slot.Container.TranslatePoint(new Point(0, 0), DockItemsPanel);
                double w = slot.BaseSlotWidth > 0 ? slot.BaseSlotWidth : slot.Container.ActualWidth;
                slot.RestSpanStart = p0.X;
                slot.RestSpanEnd = p0.X + w;
                slot.RestCenterX = p0.X + w * 0.5;
            }
        }

        foreach (var div in _dividers)
        {
            if (div.Element.ActualWidth > 0)
            {
                Point pd = div.Element.TranslatePoint(new Point(div.Element.ActualWidth * 0.5, 0), DockItemsPanel);
                div.RestCenterX = pd.X;
            }
        }

        if (_basePanelWidth > 0)
        {
            DockPillBorder.Width = Math.Max(120.0, _basePanelWidth + 40.0);
            DockPillBorder.Height = Math.Max(72.0, _basePanelHeight + 16.0);
            if (_fisheyeEnvelopeSpring.Pos <= 0.002)
            {
                DockPillScale.ScaleX = 1.0;
                DockPillTranslate.X = 0.0;
            }
        }
    }

    private void EnsurePreviewWindow()
    {
        if (_previewWindow != null) return;
        _previewWindow = new DockPreviewWindow();
        _previewWindow.ActivateRequested += hwnd =>
        {
            HidePreviewImmediate();
            _services.Windows.ActivateOrToggleWindow(hwnd, GetIconBoundsScreenDip(hwnd));
        };
        _previewWindow.CloseRequested += hwnd =>
        {
            _services.Windows.CloseWindow(hwnd);
        };
        _previewWindow.PointerEntered += () =>
        {
            _previewHideTimer.Stop();
            _autoHideDelayTimer.Stop();
            _services.Shell.NotifyDockInteraction(true);
        };
        _previewWindow.PointerLeft += () =>
        {
            if (!_isPointerOverDock)
            {
                _previewHideTimer.Stop();
                _previewHideTimer.Start();
                if (!_isNativeTrayVisible)
                {
                    _services.Shell.NotifyDockInteraction(false);
                    _autoHideDelayTimer.Stop();
                    _autoHideDelayTimer.Start();
                }
            }
        };
    }

    private void ShowWindowPreviewForSlot(DockSlot slot)
    {
        if (slot.MatchedHwnds.Count == 0 || _isNativeTrayVisible || _isSlidOut)
        {
            HidePreviewImmediate();
            return;
        }

        var running = _services.Windows.RunningWindows;
        var matchedWindows = slot.MatchedHwnds
            .Select(h => running.FirstOrDefault(w => w.Hwnd == h))
            .Where(w => w != null)
            .Cast<WindowItem>()
            .ToList();

        if (matchedWindows.Count == 0)
        {
            HidePreviewImmediate();
            return;
        }

        var iconRect = GetElementScreenDipRect(slot.IconTile);
        if (iconRect == null) return;

        var workArea = _services.Shell.PrimaryDisplay.WorkAreaDip;
        EnsurePreviewWindow();
        _previewWindow!.ShowForSlot(slot.SlotKey, matchedWindows, iconRect.Value, workArea);
    }

    private void HidePreviewImmediate()
    {
        _previewOpenTimer.Stop();
        _previewHideTimer.Stop();
        _pendingPreviewSlot = null;
        _previewWindow?.HidePreview();
    }

    private void UpdateHoveredSlotPreview(DockSlot? closestSlot, double closestDist, double slotPitch)
    {
        if (!_isPointerOverDock || closestSlot == null || closestDist >= slotPitch * 0.55 || _isNativeTrayVisible || _isSlidOut)
        {
            if (_hoveredSlot != null)
            {
                _hoveredSlot = null;
                _previewOpenTimer.Stop();
                _pendingPreviewSlot = null;
                if (_isPointerOverDock)
                {
                    // Pointer drifted onto divider or outside running slots -> hide immediately
                    HidePreviewImmediate();
                }
            }
            return;
        }

        if (_hoveredSlot == closestSlot) return;

        // 3.0 DIP hover-switch hysteresis (borrowed from WindowsEx): avoids flicker on slot boundary
        if (_hoveredSlot != null && _hoveredSlot.RestCenterX > 0 && closestSlot.RestCenterX > 0)
        {
            double currentDist = Math.Abs(_pointerXInPanel - _hoveredSlot.RestCenterX);
            if (closestDist + HoverSwitchHysteresisDip >= currentDist)
                return;
        }

        _hoveredSlot = closestSlot;
        _previewOpenTimer.Stop();

        // User rule: unlaunched pinned icons / utility buttons show NOTHING on hover ("1 不弹")
        if (closestSlot.MatchedHwnds.Count == 0)
        {
            _pendingPreviewSlot = null;
            _previewWindow?.HidePreview();
            return;
        }

        _pendingPreviewSlot = closestSlot;
        if (_previewWindow?.IsVisible == true)
        {
            ShowWindowPreviewForSlot(closestSlot);
        }
        else
        {
            _previewOpenTimer.Start();
        }
    }

    private void TriggerBounce(DockSlot slot)
    {
        if (!TaoMotion.IsClientAreaAnimationEnabled) return;
        slot.BounceStartSec = _animClock.Elapsed.TotalSeconds;
        StartPhysicsLoop();
    }

    private void DockPill_MouseEnter(object sender, MouseEventArgs e)
    {
        _autoHideDelayTimer.Stop();
        _previewHideTimer.Stop();
        _isPointerOverDock = true;
        _pointerXInPanel = e.GetPosition(DockItemsPanel).X;
        _lastActivePointerXInPanel = _pointerXInPanel;
        _hasActivePointerX = true;
        RefreshSlotRestCenters();
        _services.Shell.NotifyDockInteraction(true);
        UpdateAutoHideVisualState();
        StartPhysicsLoop();
    }

    private void DockPill_MouseMove(object sender, MouseEventArgs e)
    {
        _previewHideTimer.Stop();
        _isPointerOverDock = true;
        _pointerXInPanel = e.GetPosition(DockItemsPanel).X;
        _lastActivePointerXInPanel = _pointerXInPanel;
        _hasActivePointerX = true;
        StartPhysicsLoop();
    }

    private void DockPill_MouseLeave(object sender, MouseEventArgs e)
    {
        _isPointerOverDock = false;
        _hoveredSlot = null;
        _previewOpenTimer.Stop();
        _pendingPreviewSlot = null;
        _previewHideTimer.Stop();
        _previewHideTimer.Start();

        if (!_isNativeTrayVisible && _previewWindow?.IsPointerInside != true)
        {
            _services.Shell.NotifyDockInteraction(false);
            _autoHideDelayTimer.Stop();
            _autoHideDelayTimer.Start();
        }
        StartPhysicsLoop();
    }

    private void PeekTriggerStrip_MouseEnter(object sender, MouseEventArgs e)
    {
        _autoHideDelayTimer.Stop();
        _isPointerOverDock = true;
        _services.Shell.NotifyDockInteraction(true);
        UpdateAutoHideVisualState();
    }

    private void StartPhysicsLoop()
    {
        if (_isPhysicsLoopRunning) return;
        _isPhysicsLoopRunning = true;
        _lastTickSec = _animClock.Elapsed.TotalSeconds;
        _hasLastRenderTime = false;
        CompositionTarget.Rendering += OnPhysicsRendering;
    }

    private void StopPhysicsLoop()
    {
        if (!_isPhysicsLoopRunning) return;
        _isPhysicsLoopRunning = false;
        _hasLastRenderTime = false;
        CompositionTarget.Rendering -= OnPhysicsRendering;
    }

    private void OnPhysicsRendering(object? sender, EventArgs e)
    {
        double now = _animClock.Elapsed.TotalSeconds;
        double dt;
        if (e is RenderingEventArgs re)
        {
            if (_hasLastRenderTime)
            {
                dt = (re.RenderingTime - _lastRenderTime).TotalSeconds;
                if (dt <= 0.0 || dt > 0.1) dt = now - _lastTickSec;
            }
            else
            {
                dt = now - _lastTickSec;
            }
            _lastRenderTime = re.RenderingTime;
            _hasLastRenderTime = true;
        }
        else
        {
            dt = now - _lastTickSec;
        }
        dt = Math.Clamp(dt, 0.001, 0.05);
        _lastTickSec = now;

        var dockCfg = _services.Config.Current.Dock;
        double iconSize = Math.Clamp(dockCfg.IconSize, 36, 64);
        double slotPitch = Math.Round(iconSize) + 8.0;
        bool motionEnabled = TaoMotion.IsClientAreaAnimationEnabled;
        bool magEnabled = dockCfg.EnableMagnification && motionEnabled;
        double maxScale = magEnabled ? Math.Clamp(dockCfg.MagnificationScale, 1.0, 1.35) : 1.0;

        // Stuck-hover watchdog: if MouseLeave was dropped (e.g. RDP/Alt+Tab), release cleanly after 250ms outside Dock
        if (_isPointerOverDock)
        {
            bool insideDock = DockHitSurface.IsMouseOver;
            if (!insideDock && GetCursorPos(out var pt))
            {
                var dpi = VisualTreeHelper.GetDpi(this);
                double dipX = pt.X / Math.Max(1.0, dpi.DpiScaleX);
                double dipY = pt.Y / Math.Max(1.0, dpi.DpiScaleY);
                var pillRect = GetElementScreenDipRect(DockPillBorder);
                if (pillRect.HasValue)
                {
                    var r = pillRect.Value;
                    insideDock = dipX >= r.Left - 18 && dipX <= r.Right + 18 &&
                                 dipY >= r.Top - 32 && dipY <= r.Bottom + 16;
                }
            }
            if (!insideDock)
            {
                if (_hoverOutsideSinceSec < 0) _hoverOutsideSinceSec = now;
                else if (now - _hoverOutsideSinceSec > 0.25)
                {
                    _hoverOutsideSinceSec = -1.0;
                    _isPointerOverDock = false;
                    _hoveredSlot = null;
                    _previewOpenTimer.Stop();
                    _pendingPreviewSlot = null;
                    if (!_isNativeTrayVisible && _previewWindow?.IsPointerInside != true)
                    {
                        _services.Shell.NotifyDockInteraction(false);
                        _autoHideDelayTimer.Start();
                    }
                }
            }
            else
            {
                _hoverOutsideSinceSec = -1.0;
            }
        }
        else
        {
            _hoverOutsideSinceSec = -1.0;
        }

        // 1. Step closed-form analytic fisheye envelope spring & interruptible Auto-Hide springs
        double targetEnvelope = (_isPointerOverDock && magEnabled && maxScale > 1.001) ? 1.0 : 0.0;
        _fisheyeEnvelopeSpring.SetTargetWithMotion(targetEnvelope, motionEnabled);
        _fisheyeEnvelopeSpring.StepWithMotion(TaoMotion.SpringDockEnvelope, dt, motionEnabled);

        bool hideYMoving = _autoHideYSpring.StepWithMotion(TaoMotion.SpringDockAutoHide, dt, motionEnabled);
        bool hideOpMoving = _autoHideOpacitySpring.StepWithMotion(new SpringSpec(0.18, 0.0), dt, motionEnabled);
        if (hideYMoving || !_autoHideYSpring.IsSettled)
            DockSlideTranslate.Y = _autoHideYSpring.Pos;
        if (hideOpMoving || !_autoHideOpacitySpring.IsSettled)
            DockSlideContainer.Opacity = Math.Clamp(_autoHideOpacitySpring.Pos, 0.0, 1.0);

        double totalPanelW = _basePanelWidth > 0 ? _basePanelWidth : DockItemsPanel.ActualWidth;
        if (totalPanelW <= 0 && _slots.Count > 0)
            totalPanelW = _slots[^1].RestSpanEnd;

        double uc = _isPointerOverDock
            ? Math.Clamp(_pointerXInPanel, 0.0, Math.Max(1.0, totalPanelW))
            : (_hasActivePointerX ? Math.Clamp(_lastActivePointerXInPanel, 0.0, Math.Max(1.0, totalPanelW)) : totalPanelW * 0.5);
        double env = _fisheyeEnvelopeSpring.Pos;
        double radiusDip = slotPitch * 2.65;
        double maxExtraScale = Math.Max(0.0, maxScale - 1.0);

        DockSlot? closestSlot = null;
        double closestDist = double.MaxValue;
        bool anyBounce = false;

        foreach (var slot in _slots)
        {
            if (slot.RestCenterX <= 0 && slot.Container.ActualWidth > 0)
            {
                Point p0 = slot.Container.TranslatePoint(new Point(0, 0), DockItemsPanel);
                double w = slot.BaseSlotWidth > 0 ? slot.BaseSlotWidth : slot.Container.ActualWidth;
                slot.RestSpanStart = p0.X;
                slot.RestSpanEnd = p0.X + w;
                slot.RestCenterX = p0.X + w * 0.5;
            }

            if (_isPointerOverDock && slot.RestCenterX > 0)
            {
                double dist = Math.Abs(_pointerXInPanel - slot.RestCenterX);
                if (dist < closestDist)
                {
                    closestDist = dist;
                    closestSlot = slot;
                }
            }

            double s = 1.0;
            double offsetX = 0.0;
            if (env > 1e-4 && slot.RestCenterX > 0 && slot.RestSpanEnd > slot.RestSpanStart)
            {
                double span = slot.RestSpanEnd - slot.RestSpanStart;
                double x0 = FisheyeMapX(slot.RestSpanStart, uc, env, maxExtraScale, radiusDip);
                double x1 = FisheyeMapX(slot.RestSpanEnd, uc, env, maxExtraScale, radiusDip);
                s = Math.Clamp((x1 - x0) / span, 1.0, maxScale);
                offsetX = 0.5 * (x0 + x1) - slot.RestCenterX;
            }

            double age = now - slot.BounceStartSec;
            double bounceY = EvaluateLaunchBounceOffsetY(age);
            if (age >= 0.0 && age < 0.58)
                anyBounce = true;

            slot.CurrentScale = s;
            slot.TargetScale = s;
            slot.CurrentOffsetX = offsetX;
            slot.Scale.ScaleX = s;
            slot.Scale.ScaleY = s;
            slot.Translate.X = offsetX;
            slot.Translate.Y = -((s - 1.0) * iconSize * 0.22) + bounceY;
            slot.HoverGlow.Opacity = 0.0;
        }

        // Displace dividers continuously along the exact same analytical fisheye curve
        foreach (var div in _dividers)
        {
            if (div.RestCenterX <= 0 && div.Element.ActualWidth > 0)
            {
                div.RestCenterX = div.Element.TranslatePoint(new Point(div.Element.ActualWidth * 0.5, 0), DockItemsPanel).X;
            }
            if (div.RestCenterX > 0)
            {
                div.Translate.X = env > 1e-4
                    ? FisheyeMapX(div.RestCenterX, uc, env, maxExtraScale, radiusDip) - div.RestCenterX
                    : 0.0;
            }
        }

        // Breathe sibling glass pill container via pure GPU RenderTransform ONLY (0 layout passes, 0 GlisseRimOverlay rebuilds!)
        if (totalPanelW > 0)
        {
            if (env > 1e-4)
            {
                double xStart = FisheyeMapX(0.0, uc, env, maxExtraScale, radiusDip);
                double xEnd = FisheyeMapX(totalPanelW, uc, env, maxExtraScale, radiusDip);
                double basePillW = Math.Max(120.0, totalPanelW + 40.0);
                double desiredPillW = Math.Max(basePillW, (xEnd - xStart) + 40.0);
                DockPillScale.ScaleX = Math.Clamp(desiredPillW / basePillW, 1.0, 1.18);
                DockPillTranslate.X = 0.5 * (xStart + xEnd - totalPanelW);
            }
            else
            {
                DockPillScale.ScaleX = 1.0;
                DockPillTranslate.X = 0.0;
            }
        }

        UpdateHoveredSlotPreview(closestSlot, closestDist, slotPitch);

        bool settled = _fisheyeEnvelopeSpring.IsSettled
                    && _autoHideYSpring.IsSettled
                    && _autoHideOpacitySpring.IsSettled
                    && !anyBounce
                    && !_isPointerOverDock;
        if (settled)
        {
            DockSlideTranslate.Y = _autoHideYSpring.Pos;
            DockSlideContainer.Opacity = Math.Clamp(_autoHideOpacitySpring.Pos, 0.0, 1.0);
            StopPhysicsLoop();
        }
    }

    // ==================== Smart Auto-Hide & Peek ====================

    private void UpdateAutoHideVisualState(bool instant = false)
    {
        var mode = _services.Config.Current.Dock.AutoHideMode;
        bool shouldHide = mode switch
        {
            DockAutoHideMode.Never => false,
            DockAutoHideMode.Always => !_isPointerOverDock && !_isNativeTrayVisible && _previewWindow?.IsPointerInside != true,
            DockAutoHideMode.OnOverlap => _isAutoHidden && !_isPointerOverDock && !_isNativeTrayVisible && _previewWindow?.IsPointerInside != true,
            _ => false
        };

        if (shouldHide == _isSlidOut && !instant) return;
        _isSlidOut = shouldHide;
        if (shouldHide) HidePreviewImmediate();
        SyncMagicGifPauseStates();

        double targetY = shouldHide ? (Math.Clamp(_services.Config.Current.Dock.IconSize, 36, 64) + 46) : 0;
        double targetOpacity = shouldHide ? 0.0 : 1.0;
        PeekTriggerStrip.Visibility = shouldHide ? Visibility.Visible : Visibility.Collapsed;

        // Clear any legacy WPF clocks before driving via AnalyticSpring1D
        DockSlideTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        DockSlideContainer.BeginAnimation(OpacityProperty, null);

        if (instant || !TaoMotion.IsClientAreaAnimationEnabled)
        {
            _autoHideYSpring.Snap(targetY);
            _autoHideOpacitySpring.Snap(targetOpacity);
            DockSlideTranslate.Y = targetY;
            DockSlideContainer.Opacity = targetOpacity;
            return;
        }

        _autoHideYSpring.Retarget(targetY);
        _autoHideOpacitySpring.Retarget(targetOpacity);
        StartPhysicsLoop();
    }

    // ==================== Magic Panel Dock Item & GIF Slot ====================

    private void AddMagicDockSlot(MagicEntry entry, int index, int totalCount, double iconSize, Dictionary<string, double> prevScales, bool playIntroBounce)
    {
        string slotKey = $"magic:{entry.WidgetId:N}";
        double slotBaseWidth = Math.Round(iconSize) + 8;
        double initScale = prevScales.TryGetValue(slotKey, out double ps) ? ps : 1.0;
        var scale = new ScaleTransform(initScale, initScale);
        var translate = new TranslateTransform(0.0, -(initScale - 1.0) * iconSize * 0.22);
        var tg = new TransformGroup();
        tg.Children.Add(scale);
        tg.Children.Add(translate);

        var container = new Grid
        {
            Width = slotBaseWidth,
            Height = iconSize + 14,
            VerticalAlignment = VerticalAlignment.Bottom,
            Cursor = Cursors.Hand,
            Background = Brushes.Transparent
        };

        var hoverGlow = new Border
        {
            Width = iconSize + 16,
            Height = iconSize + 16,
            CornerRadius = new CornerRadius(Math.Round((iconSize + 16) * 0.32)),
            Background = SoftHoverAuraBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 5),
            Opacity = 0,
            IsHitTestVisible = false
        };

        var frameStyle = entry.DockSpec?.FrameStyle ?? MagicDockFrameStyle.Squircle;
        bool isRaw = frameStyle == MagicDockFrameStyle.Raw;
        bool isObsidianMagic = IsEffectiveObsidianStyle();
        double cornerR = Math.Round(iconSize * 0.25);

        var tile = new Border
        {
            Width = iconSize,
            Height = iconSize,
            CornerRadius = new CornerRadius(isRaw ? 0 : cornerR),
            Background = isRaw ? Brushes.Transparent : (isObsidianMagic ? ObsidianSpecialBg : SpecialLiquidGlassBg),
            BorderBrush = isRaw ? Brushes.Transparent : (isObsidianMagic ? ObsidianSpecialRim : SpecialLiquidGlassRim),
            BorderThickness = new Thickness(isRaw ? 0 : 1),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 12),
            RenderTransformOrigin = new Point(0.5, 1.0),
            RenderTransform = tg,
            ClipToBounds = !isRaw
        };

        var visualHost = new Grid();
        MagicGifImage? gifControl = null;
        string? assetPath = entry.DockSpec?.AssetFullPath;
        bool loadedAsset = false;

        if (!string.IsNullOrWhiteSpace(assetPath))
        {
            var gif = new MagicGifImage
            {
                Padding = isRaw ? new Thickness(0) : new Thickness(Math.Round(iconSize * 0.18))
            };
            if (gif.LoadFromFile(assetPath))
            {
                loadedAsset = true;
                gifControl = gif;
                bool pauseNow = _isSlidOut || _isFullscreenPaused || _userPausedMagicDockIds.Contains(entry.WidgetId);
                gif.SetPaused(pauseNow);
                _magicGifImages.Add((entry.WidgetId, gif));
                visualHost.Children.Add(gif);
            }
            else
            {
                gif.Dispose();
            }
        }

        if (!loadedAsset)
        {
            Color accent = MagicWidgetRenderer.ParseHexColor(entry.AccentColor, Color.FromRgb(0x59, 0xA4, 0xFF));
            visualHost.Children.Add(new MorphIcon
            {
                IconName = string.IsNullOrWhiteSpace(entry.Icon) ? "Sparkles" : entry.Icon,
                IconSize = Math.Round(iconSize * 0.48),
                Foreground = FreezeBrush(accent),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        if (!string.IsNullOrWhiteSpace(entry.DockSpec?.BadgeText))
        {
            visualHost.Children.Add(new Border
            {
                Background = TrayBadgeBlue,
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(4, 1, 4, 1),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 2, 2, 0),
                Child = new TextBlock
                {
                    Text = entry.DockSpec.BadgeText,
                    FontSize = 9.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = WhiteBrush
                }
            });
        }

        tile.Child = visualHost;
        container.Children.Add(hoverGlow);
        container.Children.Add(tile);

        string tipLabel = !string.IsNullOrWhiteSpace(entry.DockSpec?.Tooltip) ? entry.DockSpec.Tooltip! : entry.Title;
        var slot = new DockSlot
        {
            SlotKey = slotKey,
            Container = container,
            IconTile = tile,
            HoverGlow = hoverGlow,
            Scale = scale,
            Translate = translate,
            Label = tipLabel,
            BaseSlotWidth = slotBaseWidth,
            CurrentScale = initScale
        };

        Guid wid = entry.WidgetId;
        container.MouseLeftButtonUp += async (_, e) =>
        {
            e.Handled = true;
            TriggerBounce(slot);
            try
            {
                var openRes = await _services.MagicWidgets.OpenInstalledAsync(wid);
                if (openRes.Outcome == MagicOutcome.Ok && openRes.Value != null)
                {
                    await using var session = openRes.Value;
                    var snap = session.Current;
                    string clickNodeId = snap.Root?.Id ?? "dock_root";
                    await session.DispatchAsync(new MagicInput(snap.Revision, snap.Sequence, clickNodeId, MagicTrigger.Click));
                }
            }
            catch (Exception ex)
            {
                TaoLog.Warn("Dock", $"Magic Dock click failed ({wid:N}): {ex.Message}");
            }
        };

        var menu = new ContextMenu { Style = (Style)FindResource("TaoContextMenuStyle") };
        var itemStyle = (Style)FindResource("TaoMenuItemStyle");
        var dangerStyle = (Style)FindResource("TaoDangerMenuItemStyle");
        var sepStyle = (Style)FindResource("TaoMenuSeparatorStyle");

        var nextStyle = isRaw ? MagicDockFrameStyle.Squircle : MagicDockFrameStyle.Raw;
        var toggleFrameMi = new MenuItem
        {
            Header = isRaw ? "切换为方砖底板" : "切换为透明贴纸",
            Style = itemStyle
        };
        toggleFrameMi.Click += async (_, _) => await _services.MagicWidgets.ChangeAsync(
            new MagicChangeRequest(wid, MagicEdit.ToggleDockFrame, DockFrameStyle: nextStyle));
        menu.Items.Add(toggleFrameMi);

        if (totalCount > 1 && index > 0)
        {
            var moveLeftMi = new MenuItem { Header = "向左移动", Style = itemStyle };
            moveLeftMi.Click += async (_, _) => await _services.MagicWidgets.ChangeAsync(
                new MagicChangeRequest(wid, MagicEdit.MoveOrder, OrderDelta: -1));
            menu.Items.Add(moveLeftMi);
        }

        if (totalCount > 1 && index < totalCount - 1)
        {
            var moveRightMi = new MenuItem { Header = "向右移动", Style = itemStyle };
            moveRightMi.Click += async (_, _) => await _services.MagicWidgets.ChangeAsync(
                new MagicChangeRequest(wid, MagicEdit.MoveOrder, OrderDelta: 1));
            menu.Items.Add(moveRightMi);
        }

        if (gifControl != null && gifControl.IsAnimated)
        {
            bool userPaused = _userPausedMagicDockIds.Contains(wid);
            var pauseGifMi = new MenuItem { Header = userPaused ? "继续播放动图" : "暂停动图", Style = itemStyle };
            pauseGifMi.Click += (_, _) =>
            {
                if (_userPausedMagicDockIds.Contains(wid)) _userPausedMagicDockIds.Remove(wid);
                else _userPausedMagicDockIds.Add(wid);
                SyncMagicGifPauseStates();
                pauseGifMi.Header = _userPausedMagicDockIds.Contains(wid) ? "继续播放动图" : "暂停动图";
            };
            menu.Items.Add(pauseGifMi);
        }

        menu.Items.Add(new Separator { Style = sepStyle });

        var editMi = new MenuItem { Header = "微调组件", Style = itemStyle };
        editMi.Click += (_, _) => _services.Shell.OpenMagicStudio(editWidgetId: wid);
        menu.Items.Add(editMi);

        var hideMi = new MenuItem { Header = "隐藏", Style = itemStyle };
        hideMi.Click += async (_, _) => await _services.MagicWidgets.ChangeAsync(new MagicChangeRequest(wid, MagicEdit.Hide));
        menu.Items.Add(hideMi);

        var delMi = new MenuItem { Style = dangerStyle };
        TaoMotion.BindMenuItemConfirm(
            delMi,
            "移除组件",
            "再点确认移除",
            () => _services.MagicWidgets.ChangeAsync(new MagicChangeRequest(wid, MagicEdit.Delete)));
        menu.Items.Add(delMi);

        container.ContextMenu = menu;

        _slots.Add(slot);
        DockItemsPanel.Children.Add(container);
        if (playIntroBounce && TaoMotion.IsMotionEnabled)
        {
            TriggerBounce(slot);
        }
    }

    private void SyncMagicGifPauseStates()
    {
        foreach (var (wid, gif) in _magicGifImages)
        {
            bool pause = _isSlidOut || _isFullscreenPaused || _userPausedMagicDockIds.Contains(wid);
            gif.SetPaused(pause);
        }
    }

    private void DisposeMagicGifImages()
    {
        foreach (var (_, gif) in _magicGifImages)
        {
            gif.Dispose();
        }
        _magicGifImages.Clear();
    }

    // ==================== Helper Builders ====================

    private Border CreateTrackedDivider(double iconSize)
    {
        var t = new TranslateTransform(0.0, 0.0);
        var b = new Border
        {
            Width = 1,
            Height = 24,
            Background = DividerBrush,
            Margin = new Thickness(8, 0, 8, 16),
            VerticalAlignment = VerticalAlignment.Bottom,
            RenderTransform = t
        };
        _dividers.Add(new DockDivider { Element = b, Translate = t });
        return b;
    }

    private static UIElement CreateFallbackVectorIcon(PinnedItemKind kind, double iconSize)
    {
        string name = kind switch
        {
            PinnedItemKind.ThisPC => "Monitor",
            PinnedItemKind.RecycleBin => "Trash2",
            PinnedItemKind.Folder => "Folder",
            PinnedItemKind.WindowsSettings => "SlidersHorizontal",
            _ => "Sparkles"
        };
        return new MorphIcon
        {
            IconName = name,
            IconSize = Math.Round(iconSize * 0.35),
            Foreground = WhiteBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
    }

    private static SolidColorBrush FreezeBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static LinearGradientBrush FreezeRimGradient()
    {
        var g = new LinearGradientBrush(
            Color.FromArgb(0x68, 0xE2, 0xE2, 0xE2),
            Color.FromArgb(0x4A, 0xD2, 0xD2, 0xD2),
            new Point(0, 0), new Point(0, 1));
        g.Freeze();
        return g;
    }

    private static LinearGradientBrush FreezeObsidianBg()
    {
        var g = new LinearGradientBrush(
            Color.FromArgb(0xF0, 0x27, 0x2C, 0x3D),
            Color.FromArgb(0xF8, 0x12, 0x15, 0x1F),
            new Point(0, 0), new Point(0, 1));
        g.Freeze();
        return g;
    }

    private static LinearGradientBrush FreezeObsidianRim()
    {
        var g = new LinearGradientBrush(
            Color.FromArgb(0x48, 0xFF, 0xFF, 0xFF),
            Color.FromArgb(0x12, 0xFF, 0xFF, 0xFF),
            new Point(0, 0), new Point(1, 1));
        g.Freeze();
        return g;
    }

    private static RadialGradientBrush FreezeHoverAura()
    {
        var g = new RadialGradientBrush(
            Color.FromArgb(0x36, 0xFF, 0xFF, 0xFF),
            Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF));
        g.Freeze();
        return g;
    }
}
