using System.Collections.Immutable;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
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
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Orientation = System.Windows.Controls.Orientation;

namespace TaoView.Views;

public partial class TopBarWindow : Window
{
    private readonly ITaoViewServices _services;
    private readonly DispatcherTimer _clockTimer;
    private DateTime _calendarMonth = new(DateTime.Today.Year, DateTime.Today.Month, 1);
    private string _lastTimeText = string.Empty;
    private string _lastDateText = string.Empty;
    private bool _isSyncingVolumeSlider;
    private bool _isSyncingBrightnessSlider;
    private int _currentVolume = 50;
    private int _currentBrightness = 100;
    private TopBarStatusSnapshot _latestTopBarStatus = new();
    private InputMethodSnapshot? _latestImeSnapshot;
    private readonly List<MagicTopBarHost> _magicTopBarHosts = new();
    private readonly HashSet<Guid> _knownMagicTopBarIds = new();
    private bool _hasInitializedMagicTopBar;
    private string _lastMagicTopBarSignature = string.Empty;
    private bool _isFullscreenPaused;
    private MagicTopBarHost? _centerMagicHost;
    private static readonly Brush TriggerActiveBg = FreezeBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF));

    private static readonly Brush TodayCellBg = FreezeBrush(Color.FromArgb(0x61, 0xFF, 0xFF, 0xFF));
    private static readonly Brush TodayCellBorder = FreezeBrush(Color.FromArgb(0x88, 0x3D, 0x7F, 0xFF));
    private static readonly Brush OtherMonthFg = FreezeBrush(Color.FromArgb(0x45, 0xFF, 0xFF, 0xFF));
    private static readonly Brush PrimaryFg = FreezeBrush(Color.FromRgb(0xFF, 0xFF, 0xFF));
    private static readonly Brush SoftWhiteFg = TaoBrushes.TextStrong;
    private static readonly Brush SecondaryFg = TaoBrushes.TextSecondary;
    private static readonly Brush DimIconFg = TaoBrushes.TextFaint;
    private static readonly Brush MutedFg = TaoBrushes.TextMuted;
    private static readonly Brush AccentFg = FreezeBrush(Color.FromRgb(0x3D, 0x7F, 0xFF));
    private static readonly Brush AccentLightFg = FreezeBrush(Color.FromRgb(0x59, 0xA4, 0xFF));
    private static readonly Brush AccentTintBg = FreezeBrush(Color.FromArgb(0x28, 0x3D, 0x7F, 0xFF));
    private static readonly Brush AccentTileBg = FreezeBrush(Color.FromArgb(0x24, 0x3D, 0x7F, 0xFF));
    private static readonly Brush AccentTileBorder = FreezeBrush(Color.FromArgb(0x66, 0x3D, 0x7F, 0xFF));
    private static readonly Brush MintFg = FreezeBrush(Color.FromRgb(0x3A, 0xD2, 0x9F));
    private static readonly Brush MintTintBg = FreezeBrush(Color.FromArgb(0x24, 0x3A, 0xD2, 0x9F));
    private static readonly Brush SubtleBg = FreezeBrush(Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF));
    private static readonly Brush SubtleRowBg = FreezeBrush(Color.FromArgb(0x0E, 0xFF, 0xFF, 0xFF));
    private static readonly Brush SubtleBorder = FreezeBrush(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF));
    private static readonly Brush WarnFg = FreezeBrush(Color.FromRgb(0xF2, 0xBE, 0x00));
    private static readonly Brush DangerFg = FreezeBrush(Color.FromRgb(0xE5, 0x48, 0x4D));

    public TopBarWindow(ITaoViewServices services)
    {
        _services = services;
        InitializeComponent();

        BarNoiseLayer.Fill = FrostedNoiseHelper.NoiseBrush;

        _clockTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _clockTimer.Tick += (_, _) => UpdateClock();

        ApplyDisplayBounds(_services.Shell.PrimaryDisplay);
        ApplyConfig(_services.Config.Current);
        ApplyMetrics(_services.SystemMonitor.Latest);
        ApplyTopBarStatus(_services.TopBarStatus.Latest);
        ApplyInputMethodSnapshot(_services.InputMethods.Latest);
        ApplyAiQuotaSnapshot(_services.AiQuota.Latest);
        ApplyActiveWindowIcon(_services.Windows.RunningWindows);
        RebuildTopBarMagicItems(_services.MagicWidgets.Installed);
        UpdateClock();
        BindAllTopBarPopups();

        SizeChanged += (_, _) => UpdateAdaptiveActiveWindowBounds();
        LeftClusterPanel.SizeChanged += (_, _) => UpdateCenterMagicBudget();
        RightClusterPanel.SizeChanged += (_, _) => UpdateCenterMagicBudget();
        IsVisibleChanged += (_, _) => SyncClockTimer();

        _services.Config.ConfigChanged += OnConfigChanged;
        _services.SystemMonitor.MetricsUpdated += OnMetricsUpdated;
        _services.AiQuota.QuotaUpdated += OnAiQuotaUpdated;
        _services.TopBarStatus.StatusUpdated += OnTopBarStatusUpdated;
        _services.InputMethods.Changed += OnInputMethodsChanged;
        _services.MagicWidgets.InstalledChanged += OnMagicInstalledChanged;
        _services.Windows.WindowsChanged += OnWindowsChanged;
        _services.Shell.PrimaryDisplayChanged += OnPrimaryDisplayChanged;
        _services.Shell.StatusChanged += OnStatusChanged;

        SyncClockTimer();
    }

    private void BindAllTopBarPopups()
    {
        TaoMotion.BindPopupToggle(BrandMenuPopup, BrandButton, BrandMenuSurface, offsetY: -5.0,
            beforeOpen: () =>
            {
                CloseAllPopupsExcept(BrandMenuPopup);
                UpdateStatusHints(_services.Shell.GetStatus());
            },
            onOpenStateChanged: open => BrandButton.Background = open ? TriggerActiveBg : Brushes.Transparent);

        TaoMotion.BindPopupToggle(CalendarPopup, ClockButton, CalendarSurface, offsetY: -5.0,
            beforeOpen: () =>
            {
                CloseAllPopupsExcept(CalendarPopup);
                _calendarMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
                BuildCalendarGrid();
            },
            onOpenStateChanged: open => ClockButton.Background = open ? TriggerActiveBg : Brushes.Transparent);

        TaoMotion.BindPopupToggle(VolumePopup, VolumeButton, VolumeSurface, offsetY: -5.0,
            beforeOpen: () => CloseAllPopupsExcept(VolumePopup),
            onOpenStateChanged: open => VolumeButton.Background = open ? TriggerActiveBg : Brushes.Transparent);

        TaoMotion.BindPopupToggle(NetworkPopup, NetworkButton, NetworkSurface, offsetY: -5.0,
            beforeOpen: () =>
            {
                CloseAllPopupsExcept(NetworkPopup);
                RenderNetworkPopup(_latestTopBarStatus.Network);
                _ = _services.TopBarStatus.RefreshAsync(includeBrightness: false);
            },
            onOpenStateChanged: open => NetworkButton.Background = open ? TriggerActiveBg : Brushes.Transparent);

        TaoMotion.BindPopupToggle(BluetoothPopup, BluetoothButton, BluetoothSurface, offsetY: -5.0,
            beforeOpen: () =>
            {
                CloseAllPopupsExcept(BluetoothPopup);
                RenderBluetoothPopup(_latestTopBarStatus.Bluetooth);
                _ = _services.TopBarStatus.RefreshBluetoothAsync();
            },
            onOpenStateChanged: open => BluetoothButton.Background = open ? TriggerActiveBg : Brushes.Transparent);

        TaoMotion.BindPopupToggle(QuickPanelPopup, QuickPanelButton, QuickPanelSurface, offsetY: -5.0,
            beforeOpen: () =>
            {
                CloseAllPopupsExcept(QuickPanelPopup);
                RenderQuickPanel(_latestTopBarStatus);
                _ = _services.TopBarStatus.RefreshAsync(includeBrightness: false);
                _ = _services.TopBarStatus.ProbeBrightnessAsync();
            },
            onOpenStateChanged: open => QuickPanelButton.Background = open ? TriggerActiveBg : Brushes.Transparent);

        TaoMotion.BindPopupToggle(ImePopup, ImeButton, ImeSurface, offsetY: -5.0,
            beforeOpen: () =>
            {
                CloseAllPopupsExcept(ImePopup);
                var snap = _services.InputMethods.RefreshNow();
                ApplyInputMethodSnapshot(snap);
                RenderImePopup(snap);
            },
            onOpenStateChanged: open => ImeButton.Background = open ? TriggerActiveBg : Brushes.Transparent);

        TaoMotion.BindPopupToggle(AiQuotaPopup, AiQuotaButton, AiQuotaSurface, offsetY: -5.0,
            beforeOpen: () =>
            {
                CloseAllPopupsExcept(AiQuotaPopup);
                RenderAiQuotaPopup(_services.AiQuota.Latest);
            },
            onOpenStateChanged: open => AiQuotaButton.Background = open ? TriggerActiveBg : Brushes.Transparent);
    }

    private void SyncClockTimer()
    {
        bool shouldRun = Visibility == Visibility.Visible && !_isFullscreenPaused && _services.Config.Current.TopBar.ShowClock;
        if (shouldRun)
        {
            UpdateClock();
            if (!_clockTimer.IsEnabled) _clockTimer.Start();
        }
        else if (_clockTimer.IsEnabled)
        {
            _clockTimer.Stop();
        }
    }

    private bool _isCompactTopBar;

    private void OnCenterMagicHostPresentationChanged(MagicTopBarHost _)
    {
        UpdateAdaptiveActiveWindowBounds();
    }

    private void UpdateCenterMagicBudget()
    {
        if (_centerMagicHost == null) return;
        double topBarW = ActualWidth > 0 ? ActualWidth : Width;
        if (double.IsNaN(topBarW) || topBarW <= 0) topBarW = SystemParameters.PrimaryScreenWidth;

        double leftW = LeftClusterPanel.ActualWidth > 0 ? LeftClusterPanel.ActualWidth : 200.0;
        double rightW = RightClusterPanel.ActualWidth > 0 ? RightClusterPanel.ActualWidth : 540.0;
        // 20 DIP outer grid margin + 20 DIP center slot margin
        double availCenter = Math.Max(120.0, topBarW - leftW - rightW - 40.0);
        _centerMagicHost.UpdateLayoutBudget(topBarW, availCenter);
    }

    private void UpdateAdaptiveActiveWindowBounds()
    {
        double w = ActualWidth > 0 ? ActualWidth : Width;
        if (double.IsNaN(w) || w <= 0) w = SystemParameters.PrimaryScreenWidth;

        bool hasActiveCenter = _centerMagicHost != null && !_centerMagicHost.IsIdleHidden;
        bool hasActiveWideCenter = hasActiveCenter && _centerMagicHost!.IsWideTextTopBar;

        _isCompactTopBar = w < 1200 || (hasActiveWideCenter && w < 1440);
        if (w < 1200)
        {
            ActiveWindowPanel.MaxWidth = hasActiveWideCenter ? 105 : 140;
            ActiveTitleSepText.Visibility = Visibility.Collapsed;
            ActiveWindowTitleText.Visibility = Visibility.Collapsed;
        }
        else if (w < 1440)
        {
            ActiveWindowPanel.MaxWidth = hasActiveWideCenter ? 130 : (hasActiveCenter ? 175 : 210);
            bool showTitle = !_isCompactTopBar && !string.IsNullOrWhiteSpace(ActiveWindowTitleText.Text);
            ActiveTitleSepText.Visibility = showTitle ? Visibility.Visible : Visibility.Collapsed;
            ActiveWindowTitleText.Visibility = showTitle ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            ActiveWindowPanel.MaxWidth = hasActiveWideCenter ? 170 : (hasActiveCenter ? 240 : 340);
            bool hasTitle = !string.IsNullOrWhiteSpace(ActiveWindowTitleText.Text);
            ActiveTitleSepText.Visibility = hasTitle ? Visibility.Visible : Visibility.Collapsed;
            ActiveWindowTitleText.Visibility = hasTitle ? Visibility.Visible : Visibility.Collapsed;
        }

        // Right-side responsive compaction (ClockButton is now placed right next to NotificationButton):
        // guarantee Date/Clock + NotificationButton + Centered Magic slot never clip even at 175% DPI (1097 DIP)
        bool showStatsCfg = _services.Config.Current.TopBar.ShowSystemStats;
        if (!showStatsCfg)
        {
            SystemStatsButton.Visibility = Visibility.Collapsed;
        }
        else if (w < 1280)
        {
            SystemStatsButton.Visibility = Visibility.Collapsed;
        }
        else if (w < 1520 || hasActiveWideCenter)
        {
            SystemStatsButton.Visibility = Visibility.Visible;
            SystemStatsButton.MinWidth = 0;
            SystemStatsButton.Padding = new Thickness(5, 2, 5, 2);
            SystemStatsButton.Margin = new Thickness(0, 0, 6, 0);
        }
        else
        {
            SystemStatsButton.Visibility = Visibility.Visible;
            SystemStatsButton.MinWidth = 124;
            SystemStatsButton.Padding = new Thickness(8, 2, 8, 2);
            SystemStatsButton.Margin = new Thickness(0, 0, 12, 0);
        }

        UpdateCenterMagicBudget();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = DwmGlassHelper.GetHwnd(this);
        DwmGlassHelper.SetToolWindow(hwnd, noActivate: true);
        DwmGlassHelper.ApplyWin11DarkMode(hwnd, true);
        // L2 Neutral Smoked Charcoal Acrylic (ABGR: 0x99161414)
        DwmGlassHelper.EnableAcrylicBlur(hwnd, 0x99161414);
    }

    protected override void OnClosed(EventArgs e)
    {
        _clockTimer.Stop();
        HubFluidOrb.IsAnimating = false;
        DetachAllMagicTopBarHosts();
        _services.Config.ConfigChanged -= OnConfigChanged;
        _services.SystemMonitor.MetricsUpdated -= OnMetricsUpdated;
        _services.AiQuota.QuotaUpdated -= OnAiQuotaUpdated;
        _services.TopBarStatus.StatusUpdated -= OnTopBarStatusUpdated;
        _services.InputMethods.Changed -= OnInputMethodsChanged;
        _services.MagicWidgets.InstalledChanged -= OnMagicInstalledChanged;
        _services.Windows.WindowsChanged -= OnWindowsChanged;
        _services.Shell.PrimaryDisplayChanged -= OnPrimaryDisplayChanged;
        _services.Shell.StatusChanged -= OnStatusChanged;
        base.OnClosed(e);
    }

    private void OnConfigChanged(TaoViewConfig _) => Dispatcher.BeginInvoke(() => ApplyConfig(_services.Config.Current));
    private void OnMetricsUpdated(SystemMetrics m) => Dispatcher.BeginInvoke(() => ApplyMetrics(m));
    private void OnTopBarStatusUpdated(TopBarStatusSnapshot snap) => Dispatcher.BeginInvoke(() => ApplyTopBarStatus(snap));
    private void OnInputMethodsChanged(InputMethodSnapshot snap) => Dispatcher.BeginInvoke(() => ApplyInputMethodSnapshot(snap));
    private void OnMagicInstalledChanged(ImmutableArray<MagicEntry> entries) => Dispatcher.BeginInvoke(() => RebuildTopBarMagicItems(entries));
    private void OnWindowsChanged(IReadOnlyList<WindowItem> wins) => Dispatcher.BeginInvoke(() => ApplyActiveWindowIcon(wins));
    private void OnPrimaryDisplayChanged(DisplayInfo info) => Dispatcher.BeginInvoke(() => ApplyDisplayBounds(info));
    private void OnStatusChanged(AppRuntimeStatus status) => Dispatcher.BeginInvoke(() => UpdateStatusHints(status));

    private void ApplyDisplayBounds(DisplayInfo display)
    {
        var bounds = display.BoundsDip;
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            bounds = new Rect(0, 0, SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);
        }

        Left = bounds.Left;
        Top = bounds.Top;
        Width = bounds.Width;
        Height = Math.Clamp(_services.Config.Current.TopBar.Height, 26, 48);
        UpdateAdaptiveActiveWindowBounds();
    }

    private void ApplyConfig(TaoViewConfig cfg)
    {
        var tb = cfg.TopBar;
        Height = Math.Clamp(tb.Height, 26, 48);
        Visibility = tb.Enabled ? Visibility.Visible : Visibility.Collapsed;

        string brand = string.IsNullOrWhiteSpace(tb.BrandText) ? "TAOVIEW" : tb.BrandText.Trim().ToUpperInvariant();
        BrandTextBlock.Text = brand;
        PopupBrandTitle.Text = brand;
        HubFluidOrb.CustomPaletteSpec = cfg.General.CustomPaletteSpec;
        HubFluidOrb.Palette = cfg.General.FluidOrbPalette;

        ActiveWindowPanel.Visibility = tb.ShowActiveWindow ? Visibility.Visible : Visibility.Collapsed;
        ActiveWinDivider.Visibility = tb.ShowActiveWindow ? Visibility.Visible : Visibility.Collapsed;
        ClockButton.Visibility = tb.ShowClock ? Visibility.Visible : Visibility.Collapsed;
        AiQuotaButton.Visibility = tb.ShowAiQuota ? Visibility.Visible : Visibility.Collapsed;
        SystemStatsButton.Visibility = tb.ShowSystemStats ? Visibility.Visible : Visibility.Collapsed;
        NetworkButton.Visibility = tb.ShowNetwork ? Visibility.Visible : Visibility.Collapsed;
        BluetoothButton.Visibility = tb.ShowBluetooth ? Visibility.Visible : Visibility.Collapsed;
        VolumeButton.Visibility = tb.ShowVolume ? Visibility.Visible : Visibility.Collapsed;
        ImeButton.Visibility = tb.ShowImeIndicator ? Visibility.Visible : Visibility.Collapsed;
        QuickPanelButton.Visibility = tb.ShowQuickPanel ? Visibility.Visible : Visibility.Collapsed;
        NotificationButton.Visibility = tb.ShowNotifications ? Visibility.Visible : Visibility.Collapsed;
        // Keep SettingsButton visible only as a fallback when QuickPanel is disabled so the top bar stays sleek
        SettingsButton.Visibility = tb.ShowQuickPanel ? Visibility.Collapsed : Visibility.Visible;

        // Module dock MorphIcons (zero layout jump)
        WallpaperMorphIcon.IconName = cfg.Wallpaper.Enabled ? "Pause" : "Play";
        WallpaperMorphIcon.Foreground = cfg.Wallpaper.Enabled ? AccentFg : SecondaryFg;

        WidgetsMorphIcon.Foreground = cfg.Widgets.Enabled ? PrimaryFg : MutedFg;

        bool iconsVisibleOnCanvas = cfg.DesktopZones.EnableDesktopZones || !cfg.DesktopZones.HideNativeDesktopIcons;
        DesktopIconsMorphIcon.IconName = iconsVisibleOnCanvas ? "Eye" : "EyeOff";
        DesktopIconsMorphIcon.Foreground = iconsVisibleOnCanvas ? PrimaryFg : MutedFg;

        MenuWidgetsLabel.Text = cfg.Widgets.Enabled ? "隐藏小组件" : "显示小组件";
        MenuWallpaperLabel.Text = cfg.Wallpaper.Enabled ? "关闭动态壁纸" : "开启动态壁纸";
        MenuNativeIconsLabel.Text = cfg.DesktopZones.HideNativeDesktopIcons ? "显示原生图标" : "隐藏原生图标";

        bool isLiquid = ThemeManager.IsLiquidGlass(cfg);
        BarSurface.Background = FrostedNoiseHelper.GetL2TopBarSurfaceBrush(isLiquid, cfg.General.GlassOpacity);
        BarSurface.BorderBrush = isLiquid
            ? FreezeBrush(Color.FromArgb(0x34, 0xFF, 0xFF, 0xFF))
            : FreezeBrush(Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF));
        BarLiquidOverlay.Visibility = isLiquid ? Visibility.Visible : Visibility.Collapsed;
        BarNoiseLayer.Opacity = isLiquid ? 0.35 : 1.0;
        ApplyTopBarPopupTheme(isLiquid, cfg.General.GlassOpacity);
        TaoMotion.ApplyHighContrastFallback(BarSurface);

        SyncClockTimer();
        UpdateAdaptiveActiveWindowBounds();
    }

    private void ApplyTopBarPopupTheme(bool isLiquid, double glassOpacity)
    {
        Brush surfaceBg = FrostedNoiseHelper.GetL3PopupSurfaceBrush(isLiquid, glassOpacity);
        Brush borderBrush = isLiquid
            ? FrostedNoiseHelper.GetL1RimBrush(true)
            : FreezeBrush(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF));
        Visibility rimVis = isLiquid ? Visibility.Visible : Visibility.Collapsed;

        BrandMenuSurface.Background = surfaceBg;
        BrandMenuSurface.BorderBrush = borderBrush;
        BrandMenuGlisseRim.Visibility = rimVis;

        CalendarSurface.Background = surfaceBg;
        CalendarSurface.BorderBrush = borderBrush;
        CalendarGlisseRim.Visibility = rimVis;

        VolumeSurface.Background = surfaceBg;
        VolumeSurface.BorderBrush = borderBrush;
        VolumeGlisseRim.Visibility = rimVis;

        NetworkSurface.Background = surfaceBg;
        NetworkSurface.BorderBrush = borderBrush;
        NetworkGlisseRim.Visibility = rimVis;

        BluetoothSurface.Background = surfaceBg;
        BluetoothSurface.BorderBrush = borderBrush;
        BluetoothGlisseRim.Visibility = rimVis;

        QuickPanelSurface.Background = surfaceBg;
        QuickPanelSurface.BorderBrush = borderBrush;
        QuickPanelGlisseRim.Visibility = rimVis;

        ImeSurface.Background = surfaceBg;
        ImeSurface.BorderBrush = borderBrush;
        ImeGlisseRim.Visibility = rimVis;

        AiQuotaSurface.Background = surfaceBg;
        AiQuotaSurface.BorderBrush = borderBrush;
        AiQuotaGlisseRim.Visibility = rimVis;
    }

    private void UpdateStatusHints(AppRuntimeStatus status)
    {
        var upd = _services.Updates.Latest;
        if (upd.State is UpdateCheckState.UpdateAvailable or UpdateCheckState.ReadyToInstall &&
            upd.LatestRelease is not null)
        {
            PopupStatusSub.Text = $"v{status.Version} · 发现新版本 v{upd.LatestRelease.LatestVersion}";
            PopupStatusSub.Foreground = AccentFg;
        }
        else
        {
            PopupStatusSub.Text = $"v{status.Version} · 内存 {status.WorkingSetMb:F0} MB";
            PopupStatusSub.Foreground = MutedFg;
        }
        if (_isFullscreenPaused != status.IsFullscreenDetected)
        {
            _isFullscreenPaused = status.IsFullscreenDetected;
            SyncClockTimer();
            foreach (var host in _magicTopBarHosts)
            {
                host.SetActivity(Visibility == Visibility.Visible, _isFullscreenPaused);
            }
        }
    }

    private void RebuildTopBarMagicItems(ImmutableArray<MagicEntry> entries)
    {
        var active = entries.IsDefaultOrEmpty
            ? new List<MagicEntry>()
            : entries
                .Where(e => e.Surface == MagicSurface.TopBar && e.Enabled)
                .OrderBy(e => e.Order)
                .ThenBy(e => e.UpdatedUtc)
                .Take(1)
                .ToList();

        string sig = string.Join("|", active.Select(e => $"{e.WidgetId}:{e.Revision}:{e.Order}:{e.Health}:{e.HideWhenIdle}:{e.IsWideTextTopBar}"));
        if (sig == _lastMagicTopBarSignature) return;
        _lastMagicTopBarSignature = sig;

        DetachAllMagicTopBarHosts();

        var nextIds = new HashSet<Guid>();
        foreach (var entry in active)
        {
            nextIds.Add(entry.WidgetId);
            bool isNewlyAdded = _hasInitializedMagicTopBar && !_knownMagicTopBarIds.Contains(entry.WidgetId);

            var host = new MagicTopBarHost(
                _services.MagicWidgets,
                entry.WidgetId,
                isPreview: false,
                slot: MagicTopBarSlot.Center,
                shell: _services.Shell);
            host.Margin = new Thickness(0);
            if (entry.HideWhenIdle)
            {
                host.InitializeIdleHidden();
            }
            host.SetActivity(Visibility == Visibility.Visible, _isFullscreenPaused);
            host.PresentationStateChanged += OnCenterMagicHostPresentationChanged;

            TopBarMagicCenterHost.Children.Add(host);
            _centerMagicHost = host;
            _magicTopBarHosts.Add(host);
            UpdateCenterMagicBudget();
            _ = host.AttachInstalledAsync(entry.WidgetId);

            if (isNewlyAdded)
            {
                host.PlayMountEntrance();
            }
        }

        _knownMagicTopBarIds.Clear();
        foreach (var id in nextIds) _knownMagicTopBarIds.Add(id);
        _hasInitializedMagicTopBar = true;

        UpdateAdaptiveActiveWindowBounds();
    }

    private void DetachAllMagicTopBarHosts()
    {
        foreach (var host in _magicTopBarHosts)
        {
            host.PresentationStateChanged -= OnCenterMagicHostPresentationChanged;
            _ = host.DetachAsync();
        }
        _magicTopBarHosts.Clear();
        _centerMagicHost = null;
        TopBarMagicCenterHost.Children.Clear();
    }

    private void ApplyMetrics(SystemMetrics m)
    {
        SetActiveWindowLabels(m.ActiveProcessName, m.ActiveWindowTitle);

        CpuTextBlock.Text = $"CPU {m.CpuPercent:0}%";
        CpuTextBlock.Foreground = m.CpuPercent >= 92 ? DangerFg : (m.CpuPercent >= 80 ? WarnFg : SecondaryFg);

        RamTextBlock.Text = $"RAM {m.MemoryPercent:0}%";
        RamTextBlock.Foreground = m.MemoryPercent >= 92 ? DangerFg : (m.MemoryPercent >= 80 ? WarnFg : SecondaryFg);

        _currentVolume = m.VolumePercent;
        string volIcon = (m.IsMuted || m.VolumePercent == 0) ? "VolumeX"
            : m.VolumePercent < 45 ? "Volume1"
            : "Volume2";

        VolumeMorphIcon.IconName = volIcon;
        PopupVolumeMorphIcon.IconName = volIcon;
        QpVolumeMorphIcon.IconName = volIcon;
        VolumePercentText.Text = m.IsMuted ? "静音" : $"{m.VolumePercent}%";

        PopupVolumeLabel.Text = $"{m.VolumePercent}%";
        QpVolumeLabel.Text = m.IsMuted ? "静音" : $"{m.VolumePercent}%";
        if (!VolumeSlider.IsMouseCaptureWithin && !QpVolumeSlider.IsMouseCaptureWithin)
        {
            _isSyncingVolumeSlider = true;
            VolumeSlider.Value = m.VolumePercent;
            QpVolumeSlider.Value = m.VolumePercent;
            _isSyncingVolumeSlider = false;
        }

        if (_latestImeSnapshot == null || _latestImeSnapshot.Profiles.Count == 0)
        {
            ImeTextBlock.Text = string.IsNullOrWhiteSpace(m.Ime.ShortLabel) ? "EN" : m.Ime.ShortLabel;
        }
    }

    private void ApplyInputMethodSnapshot(InputMethodSnapshot snap)
    {
        _latestImeSnapshot = snap;
        if (!string.IsNullOrWhiteSpace(snap.ActiveShortLabel))
        {
            ImeTextBlock.Text = snap.ActiveShortLabel;
        }

        string modeLabel = snap.IsChineseLanguage
            ? (snap.IsChineseNativeMode ? "中文模式" : "英文模式")
            : string.Empty;
        string display = string.IsNullOrWhiteSpace(snap.ActiveDisplayName) ? "输入法" : snap.ActiveDisplayName;
        ImeButton.ToolTip = string.IsNullOrEmpty(modeLabel) ? display : $"{display} · {modeLabel}";

        if (ImePopup.IsOpen)
        {
            RenderImePopup(snap);
        }
    }

    private void RenderImePopup(InputMethodSnapshot snap)
    {
        ImePopupModeHint.Text = snap.IsChineseLanguage
            ? (snap.IsChineseNativeMode ? "中文" : "英文")
            : (snap.ActiveProfile?.LanguageTag ?? string.Empty);

        ImeProfilesPanel.Children.Clear();
        if (snap.Profiles.Count == 0)
        {
            ImeProfilesPanel.Children.Add(new TextBlock
            {
                Text = "未检测到已安装输入法",
                FontSize = TaoTokens.TypeBody,
                Foreground = MutedFg,
                Margin = new Thickness(4, 6, 4, 6)
            });
        }
        else
        {
            var rowBtnStyle = (Style)FindResource("TaoTopBarButtonStyle");
            foreach (var profile in snap.Profiles)
            {
                var p = profile;
                var rowContent = new Grid();
                rowContent.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                rowContent.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                rowContent.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var badgeBorder = new Border
                {
                    MinWidth = 26,
                    Height = 20,
                    CornerRadius = new CornerRadius(TaoTokens.RadiusChip),
                    Background = p.IsActive ? AccentTintBg : SubtleBg,
                    BorderBrush = p.IsActive ? AccentTileBorder : SubtleBorder,
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(5, 0, 5, 0),
                    Margin = new Thickness(0, 0, 9, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = string.IsNullOrWhiteSpace(p.ShortBadge) ? "EN" : p.ShortBadge,
                        FontSize = TaoTokens.TypeMicro,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = p.IsActive ? AccentLightFg : SoftWhiteFg,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                };
                Grid.SetColumn(badgeBorder, 0);
                rowContent.Children.Add(badgeBorder);

                var nameTb = new TextBlock
                {
                    Text = p.DisplayName,
                    ToolTip = p.DisplayName,
                    FontSize = TaoTokens.TypeBody,
                    FontWeight = p.IsActive ? FontWeights.SemiBold : FontWeights.Normal,
                    Foreground = p.IsActive ? PrimaryFg : SoftWhiteFg,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 8, 0)
                };
                Grid.SetColumn(nameTb, 1);
                rowContent.Children.Add(nameTb);

                if (p.IsActive)
                {
                    var check = new MorphIcon
                    {
                        IconName = "Check",
                        IconSize = 13,
                        Foreground = AccentLightFg,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    Grid.SetColumn(check, 2);
                    rowContent.Children.Add(check);
                }

                var btn = new System.Windows.Controls.Button
                {
                    Style = rowBtnStyle,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Padding = new Thickness(8, 6, 8, 6),
                    Margin = new Thickness(0, 0, 0, 4),
                    Background = p.IsActive ? AccentTileBg : Brushes.Transparent,
                    Content = rowContent
                };
                btn.Click += (_, _) =>
                {
                    ImePopup.IsOpen = false;
                    _services.InputMethods.ActivateProfile(p.Id);
                };
                ImeProfilesPanel.Children.Add(btn);
            }
        }

        if (snap.IsChineseLanguage)
        {
            ImeChineseModePanel.Visibility = Visibility.Visible;
            BtnImeModeZh.Background = snap.IsChineseNativeMode ? AccentTileBg : SubtleBg;
            BtnImeModeZh.BorderBrush = snap.IsChineseNativeMode ? AccentTileBorder : SubtleBorder;
            BtnImeModeEn.Background = !snap.IsChineseNativeMode ? AccentTileBg : SubtleBg;
            BtnImeModeEn.BorderBrush = !snap.IsChineseNativeMode ? AccentTileBorder : SubtleBorder;
        }
        else
        {
            ImeChineseModePanel.Visibility = Visibility.Collapsed;
        }
    }

    private void ApplyTopBarStatus(TopBarStatusSnapshot snap)
    {
        _latestTopBarStatus = snap;

        // 1. Network icon & tooltip (strictly monochrome icon + brightness, zero color dots)
        var net = snap.Network;
        string netIcon = net.PrimaryKind switch
        {
            TopBarNetworkKind.Ethernet => "Ethernet",
            TopBarNetworkKind.Wifi => "Wifi",
            _ => "WifiOff"
        };
        NetworkMorphIcon.IconName = netIcon;
        NetworkMorphIcon.Foreground = net.IsConnected ? SoftWhiteFg : DimIconFg;

        string netTip = net.IsConnected
            ? (string.IsNullOrWhiteSpace(net.Ipv4Address) ? net.SummaryText : $"{net.SummaryText} · {net.Ipv4Address}")
            : "网络未连接";
        if (net.HasVpnTunnel && !string.IsNullOrWhiteSpace(net.VpnName))
            netTip += $" · {net.VpnName}";
        NetworkButton.ToolTip = netTip;

        // 2. Bluetooth icon & tooltip (strictly monochrome icon + brightness, zero color tint or dots)
        var bt = snap.Bluetooth;
        BluetoothMorphIcon.Foreground = bt.IsEnabled ? SoftWhiteFg : DimIconFg;
        BluetoothButton.ToolTip = bt.SummaryText;

        // 3. Notification bell icon & tooltip (strictly monochrome Bell / Moon, zero color dots)
        var notif = snap.Notifications;
        NotificationMorphIcon.IconName = notif.IsDoNotDisturb ? "Moon" : "Bell";
        NotificationMorphIcon.Foreground = notif.IsDoNotDisturb ? SecondaryFg : SoftWhiteFg;
        NotificationButton.ToolTip = string.IsNullOrWhiteSpace(notif.SummaryText) ? "通知中心" : notif.SummaryText;

        // 4. Refresh open popups in-place
        if (NetworkPopup.IsOpen) RenderNetworkPopup(net);
        if (BluetoothPopup.IsOpen) RenderBluetoothPopup(bt);
        if (QuickPanelPopup.IsOpen) RenderQuickPanel(snap);
    }

    private void RenderNetworkPopup(TopBarNetworkSnapshot net)
    {
        bool connected = net.IsConnected;
        NetStatusBadge.Background = connected ? MintTintBg : SubtleBg;
        NetStatusBadgeText.Text = connected ? "已连接" : "未连接";
        NetStatusBadgeText.Foreground = connected ? MintFg : SecondaryFg;

        NetPopupIcon.IconName = net.PrimaryKind switch
        {
            TopBarNetworkKind.Ethernet => "Ethernet",
            TopBarNetworkKind.Wifi => "Wifi",
            _ => "WifiOff"
        };
        NetPopupIcon.Foreground = connected ? AccentLightFg : MutedFg;
        NetPrimaryIconBg.Background = connected ? AccentTintBg : SubtleBg;
        NetLiveDot.Fill = connected ? MintFg : MutedFg;

        NetPrimaryNameText.Text = string.IsNullOrWhiteSpace(net.PrimaryName) ? (connected ? "已连接" : "未连接") : net.PrimaryName;

        var metaParts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(net.Ipv4Address)) metaParts.Add(net.Ipv4Address);
        if (net.PrimaryKind == TopBarNetworkKind.Wifi && net.WifiSignalPercent >= 0) metaParts.Add($"信号 {net.WifiSignalPercent}%");
        if (net.SpeedMbps > 0) metaParts.Add(net.SpeedMbps >= 1000 ? $"{net.SpeedMbps / 1000.0:0.#} Gbps" : $"{net.SpeedMbps} Mbps");
        NetPrimaryMetaText.Text = metaParts.Count > 0 ? string.Join(" · ", metaParts) : (net.AdapterDescription ?? string.Empty);

        if (net.HasVpnTunnel)
        {
            NetVpnText.Text = string.IsNullOrWhiteSpace(net.VpnName) ? "虚拟隧道已连接" : $"隧道 · {net.VpnName}";
            NetVpnRow.Visibility = Visibility.Visible;
        }
        else
        {
            NetVpnRow.Visibility = Visibility.Collapsed;
        }

        NetExtraAdaptersPanel.Children.Clear();
        if (net.ActiveAdapters.Count > 1)
        {
            foreach (var adapter in net.ActiveAdapters.Skip(1).Take(3))
            {
                var label = !string.IsNullOrWhiteSpace(adapter.Ssid) ? adapter.Ssid : adapter.Name;
                var info = string.IsNullOrWhiteSpace(adapter.Ipv4Address) ? "" : adapter.Ipv4Address;
                var dp = new DockPanel { Margin = new Thickness(0, 3, 0, 0) };
                if (!string.IsNullOrEmpty(info))
                {
                    var ipTb = new TextBlock
                    {
                        Text = info,
                        FontSize = TaoTokens.TypeMicro,
                        Foreground = MutedFg,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    Typography.SetNumeralAlignment(ipTb, FontNumeralAlignment.Tabular);
                    DockPanel.SetDock(ipTb, Dock.Right);
                    dp.Children.Add(ipTb);
                }
                dp.Children.Add(new TextBlock
                {
                    Text = label,
                    FontSize = TaoTokens.TypeCaption,
                    Foreground = SecondaryFg,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 8, 0)
                });
                NetExtraAdaptersPanel.Children.Add(dp);
            }
            NetExtraAdaptersPanel.Visibility = Visibility.Visible;
        }
        else
        {
            NetExtraAdaptersPanel.Visibility = Visibility.Collapsed;
        }
    }

    private void RenderBluetoothPopup(TopBarBluetoothSnapshot bt)
    {
        if (!bt.HasAdapter)
        {
            BtStatusBadge.Background = SubtleBg;
            BtStatusBadgeText.Text = "未检测到";
            BtStatusBadgeText.Foreground = MutedFg;
            BtRadioToggle.Visibility = Visibility.Collapsed;

            BtStateBannerText.Text = "未检测到蓝牙设备";
            BtBannerOpenSettingsBtn.Visibility = Visibility.Collapsed;
            BtStateBanner.Visibility = Visibility.Visible;
        }
        else if (!bt.IsEnabled)
        {
            BtStatusBadge.Background = SubtleBg;
            BtStatusBadgeText.Text = "已关闭";
            BtStatusBadgeText.Foreground = SecondaryFg;
            BtRadioToggle.Visibility = bt.CanToggleRadio ? Visibility.Visible : Visibility.Collapsed;
            BtRadioToggle.IsChecked = false;

            BtStateBannerText.Text = "蓝牙已关闭";
            BtBannerOpenSettingsBtn.Visibility = bt.CanToggleRadio ? Visibility.Collapsed : Visibility.Visible;
            BtStateBanner.Visibility = Visibility.Visible;
        }
        else
        {
            BtStatusBadge.Background = bt.ConnectedCount > 0 ? MintTintBg : AccentTintBg;
            BtStatusBadgeText.Text = bt.ConnectedCount > 0 ? $"已连接 {bt.ConnectedCount}" : "已开启";
            BtStatusBadgeText.Foreground = bt.ConnectedCount > 0 ? MintFg : AccentLightFg;
            BtRadioToggle.Visibility = bt.CanToggleRadio ? Visibility.Visible : Visibility.Collapsed;
            BtRadioToggle.IsChecked = true;
            BtStateBanner.Visibility = Visibility.Collapsed;
        }

        BtDevicesPanel.Children.Clear();
        if (bt.Devices.Count == 0)
        {
            if (bt.HasAdapter)
            {
                BtDevicesPanel.Children.Add(new TextBlock
                {
                    Text = "暂无已配对设备",
                    FontSize = TaoTokens.TypeCaption,
                    Foreground = MutedFg,
                    Margin = new Thickness(4, 6, 4, 4)
                });
            }
            return;
        }

        foreach (var dev in bt.Devices.Take(10))
        {
            var row = new Border
            {
                Background = dev.IsConnected ? AccentTileBg : SubtleRowBg,
                BorderBrush = dev.IsConnected ? AccentTileBorder : SubtleBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(TaoTokens.RadiusMd),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 0, 0, 6)
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var icon = new MorphIcon
            {
                IconName = MapBluetoothDeviceIcon(dev.Kind),
                IconSize = 14,
                Foreground = dev.IsConnected ? AccentLightFg : SecondaryFg,
                Margin = new Thickness(0, 0, 9, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(icon, 0);
            grid.Children.Add(icon);

            var nameTb = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(dev.Name) ? dev.Address : dev.Name,
                ToolTip = dev.Name,
                FontSize = TaoTokens.TypeBody,
                FontWeight = dev.IsConnected ? FontWeights.Medium : FontWeights.Normal,
                Foreground = dev.IsConnected ? PrimaryFg : SoftWhiteFg,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            };
            Grid.SetColumn(nameTb, 1);
            grid.Children.Add(nameTb);

            var statePanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            if (dev.IsConnected)
            {
                statePanel.Children.Add(new Ellipse
                {
                    Width = 6,
                    Height = 6,
                    Fill = MintFg,
                    Margin = new Thickness(0, 0, 5, 0),
                    VerticalAlignment = VerticalAlignment.Center
                });
                statePanel.Children.Add(new TextBlock
                {
                    Text = "已连接",
                    FontSize = TaoTokens.TypeMicro,
                    Foreground = MintFg,
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
            else
            {
                statePanel.Children.Add(new TextBlock
                {
                    Text = "已配对",
                    FontSize = TaoTokens.TypeMicro,
                    Foreground = MutedFg,
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
            Grid.SetColumn(statePanel, 2);
            grid.Children.Add(statePanel);

            row.Child = grid;
            BtDevicesPanel.Children.Add(row);
        }
    }

    private void RenderQuickPanel(TopBarStatusSnapshot snap)
    {
        // Network tile
        var net = snap.Network;
        QpNetIcon.IconName = net.PrimaryKind switch
        {
            TopBarNetworkKind.Ethernet => "Ethernet",
            TopBarNetworkKind.Wifi => "Wifi",
            _ => "WifiOff"
        };
        QpNetIcon.Foreground = net.IsConnected ? AccentLightFg : MutedFg;
        QpNetIconBg.Background = net.IsConnected ? AccentTintBg : SubtleBg;
        QpNetTile.Background = net.IsConnected ? AccentTileBg : SubtleBg;
        QpNetTile.BorderBrush = net.IsConnected ? AccentTileBorder : SubtleBorder;
        QpNetSubText.Text = net.IsConnected ? net.PrimaryName : "未连接";

        // Bluetooth tile
        var bt = snap.Bluetooth;
        QpBtIcon.Foreground = bt.IsEnabled ? AccentLightFg : MutedFg;
        QpBtIconBg.Background = bt.IsEnabled ? AccentTintBg : SubtleBg;
        QpBtTile.Background = bt.IsEnabled ? AccentTileBg : SubtleBg;
        QpBtTile.BorderBrush = bt.IsEnabled ? AccentTileBorder : SubtleBorder;
        QpBtSubText.Text = !bt.HasAdapter
            ? "未检测到"
            : (!bt.IsEnabled ? "已关闭" : (bt.ConnectedCount > 0 ? $"已连接 {bt.ConnectedCount} 台" : "已开启"));

        // Brightness slider (shown ONLY when real hardware brightness interface is detected)
        var br = snap.Brightness;
        if (br.IsSupported)
        {
            QpBrightnessCard.Visibility = Visibility.Visible;
            _currentBrightness = Math.Clamp(br.Percent, 0, 100);
            QpBrightnessLabel.Text = $"{_currentBrightness}%";
            if (!QpBrightnessSlider.IsMouseCaptureWithin)
            {
                _isSyncingBrightnessSlider = true;
                QpBrightnessSlider.Value = _currentBrightness;
                _isSyncingBrightnessSlider = false;
            }
        }
        else
        {
            QpBrightnessCard.Visibility = Visibility.Collapsed;
        }
    }

    private static string MapBluetoothDeviceIcon(BluetoothDeviceKind kind) => kind switch
    {
        BluetoothDeviceKind.Audio => "Headphones",
        BluetoothDeviceKind.Keyboard => "Keyboard",
        BluetoothDeviceKind.Mouse => "Mouse",
        BluetoothDeviceKind.Phone => "Smartphone",
        BluetoothDeviceKind.Computer => "Monitor",
        BluetoothDeviceKind.Gamepad => "Gamepad",
        _ => "Bluetooth"
    };

    private void ApplyActiveWindowIcon(IReadOnlyList<WindowItem> windows)
    {
        var active = windows.FirstOrDefault(w => w.IsActive);
        if (active != null)
        {
            if (active.Icon != null)
            {
                ActiveWindowIcon.Source = active.Icon;
                ActiveWindowIcon.Visibility = Visibility.Visible;
            }
            else
            {
                ActiveWindowIcon.Visibility = Visibility.Collapsed;
            }
            SetActiveWindowLabels(active.ProcessName, active.Title);
        }
        else
        {
            ActiveWindowIcon.Visibility = Visibility.Collapsed;
            SetActiveWindowLabels(string.Empty, string.Empty);
        }
    }

    private void SetActiveWindowLabels(string processName, string windowTitle)
    {
        if (string.IsNullOrWhiteSpace(processName) && string.IsNullOrWhiteSpace(windowTitle))
        {
            ActiveAppNameText.Text = "桌面";
            ActiveTitleSepText.Visibility = Visibility.Collapsed;
            ActiveWindowTitleText.Visibility = Visibility.Collapsed;
            return;
        }

        string appName = string.IsNullOrWhiteSpace(processName) ? windowTitle : processName;
        ActiveAppNameText.Text = MiddleTruncate(appName, 16);

        if (!string.IsNullOrWhiteSpace(windowTitle) && !string.Equals(appName, windowTitle, StringComparison.OrdinalIgnoreCase))
        {
            ActiveWindowTitleText.Text = MiddleTruncate(windowTitle, 24);
            var vis = _isCompactTopBar ? Visibility.Collapsed : Visibility.Visible;
            ActiveTitleSepText.Visibility = vis;
            ActiveWindowTitleText.Visibility = vis;
        }
        else
        {
            ActiveWindowTitleText.Text = string.Empty;
            ActiveTitleSepText.Visibility = Visibility.Collapsed;
            ActiveWindowTitleText.Visibility = Visibility.Collapsed;
        }
    }

    private static string MiddleTruncate(string text, int maxChars)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxChars) return text;
        int head = (maxChars - 1) / 2;
        int tail = maxChars - 1 - head;
        return string.Concat(text.AsSpan(0, head), "…", text.AsSpan(text.Length - tail));
    }

    private void UpdateClock()
    {
        var now = DateTime.Now;
        var tb = _services.Config.Current.TopBar;
        string fmt = tb.Clock24Hour
            ? (tb.ClockShowSeconds ? "HH:mm:ss" : "HH:mm")
            : (tb.ClockShowSeconds ? "hh:mm:ss tt" : "hh:mm tt");

        string timeText = now.ToString(fmt);
        if (timeText != _lastTimeText)
        {
            _lastTimeText = timeText;
            TimeTextBlock.Text = timeText;
        }

        string dateText = $"{now:M月d日} {LunarCalendarHelper.GetWeekdayChinese(now)}";
        if (dateText != _lastDateText)
        {
            _lastDateText = dateText;
            DateTextBlock.Text = dateText;
        }

        // Align next tick to minute boundary when seconds are hidden (1 wake/60s instead of 1 wake/1s)
        _clockTimer.Interval = tb.ClockShowSeconds
            ? TimeSpan.FromSeconds(1)
            : TimeSpan.FromMilliseconds(Math.Max(1000, (60 - now.Second) * 1000 - now.Millisecond + 30));
    }

    private void BuildCalendarGrid()
    {
        var today = DateTime.Today;
        CalHeaderDateText.Text = $"{today:yyyy年M月d日} {LunarCalendarHelper.GetWeekdayChinese(today)}";
        CalHeaderLunarText.Text = $"农历 {LunarCalendarHelper.GetFullLunarString(today)}";
        CalMonthTitleText.Text = $"{_calendarMonth:yyyy年M月}";

        CalDaysGrid.Children.Clear();

        var firstOfMonth = new DateTime(_calendarMonth.Year, _calendarMonth.Month, 1);
        int mondayOffset = ((int)firstOfMonth.DayOfWeek + 6) % 7;
        var startDay = firstOfMonth.AddDays(-mondayOffset);

        for (int i = 0; i < 42; i++)
        {
            var day = startDay.AddDays(i);
            bool isCurrentMonth = day.Month == _calendarMonth.Month;
            bool isToday = day == today;

            var cell = new Border
            {
                CornerRadius = new CornerRadius(TaoTokens.RadiusMd),
                Margin = new Thickness(1.5),
                Padding = new Thickness(0, 4, 0, 4),
                Background = isToday ? TodayCellBg : Brushes.Transparent,
                BorderBrush = isToday ? TodayCellBorder : Brushes.Transparent,
                BorderThickness = new Thickness(1)
            };

            var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
            stack.Children.Add(new TextBlock
            {
                Text = day.Day.ToString(),
                FontSize = TaoTokens.TypeBody,
                FontWeight = isToday ? FontWeights.Bold : FontWeights.Normal,
                Foreground = isToday ? PrimaryFg : (isCurrentMonth ? PrimaryFg : OtherMonthFg),
                HorizontalAlignment = HorizontalAlignment.Center
            });
            stack.Children.Add(new TextBlock
            {
                Text = LunarCalendarHelper.GetShortLunarDay(day),
                FontSize = TaoTokens.TypeNano,
                Foreground = isToday ? PrimaryFg : (isCurrentMonth ? SecondaryFg : OtherMonthFg),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 1, 0, 0)
            });

            cell.Child = stack;
            CalDaysGrid.Children.Add(cell);
        }
    }

    private void CloseAllPopupsExcept(System.Windows.Controls.Primitives.Popup? keep = null)
    {
        if (BrandMenuPopup != keep && BrandMenuPopup.IsOpen) BrandMenuPopup.IsOpen = false;
        if (CalendarPopup != keep && CalendarPopup.IsOpen) CalendarPopup.IsOpen = false;
        if (VolumePopup != keep && VolumePopup.IsOpen) VolumePopup.IsOpen = false;
        if (NetworkPopup != keep && NetworkPopup.IsOpen) NetworkPopup.IsOpen = false;
        if (BluetoothPopup != keep && BluetoothPopup.IsOpen) BluetoothPopup.IsOpen = false;
        if (QuickPanelPopup != keep && QuickPanelPopup.IsOpen) QuickPanelPopup.IsOpen = false;
        if (ImePopup != keep && ImePopup.IsOpen) ImePopup.IsOpen = false;
        if (AiQuotaPopup != keep && AiQuotaPopup.IsOpen) AiQuotaPopup.IsOpen = false;
    }

    private void OnAiQuotaUpdated(NativeAiQuotaSnapshot snap) => Dispatcher.BeginInvoke(() =>
    {
        ApplyAiQuotaSnapshot(snap);
        if (AiQuotaPopup.IsOpen) RenderAiQuotaPopup(snap);
    });

    private void ApplyAiQuotaSnapshot(NativeAiQuotaSnapshot snap)
    {
        if (!_services.Config.Current.TopBar.ShowAiQuota)
        {
            AiQuotaButton.Visibility = Visibility.Collapsed;
            return;
        }
        AiQuotaButton.Visibility = Visibility.Visible;

        bool usedMode = string.Equals(snap.DisplayMode, "Used", StringComparison.OrdinalIgnoreCase);
        BtnAiQuotaMode.Content = usedMode ? "已用" : "剩余";

        var activeList = snap.Providers.Where(p => p.HasReadings).ToList();
        if (activeList.Count == 0)
        {
            AiQuotaStatusDot.Fill = snap.IsRefreshing ? AccentFg : MutedFg;
            AiQuotaSummaryText.Text = snap.IsRefreshing ? "AI 同步中" : "AI 额度";
            AiQuotaButton.ToolTip = "点击查看或配置本机 AI 订阅额度";
            return;
        }

        double maxUsed = activeList.SelectMany(p => p.Windows).Select(w => w.UsedPercent).DefaultIfEmpty(0.0).Max();
        AiQuotaStatusDot.Fill = maxUsed >= 85 ? DangerFg : (maxUsed >= 65 ? WarnFg : MintFg);

        int maxChips = _isCompactTopBar ? 1 : 2;
        var chips = activeList.Take(maxChips).Select(p =>
        {
            if (p.Windows.Count > 0)
            {
                var w = p.Windows[0];
                double val = usedMode ? w.UsedPercent : w.RemainingPercent;
                return $"{p.ShortName} {val:0}%";
            }
            return $"{p.ShortName} {p.BalanceText}";
        });
        AiQuotaSummaryText.Text = string.Join(" · ", chips);
    }

    private void RenderAiQuotaPopup(NativeAiQuotaSnapshot snap)
    {
        AiQuotaPopupListPanel.Children.Clear();
        bool usedMode = string.Equals(snap.DisplayMode, "Used", StringComparison.OrdinalIgnoreCase);
        BtnAiQuotaMode.Content = usedMode ? "已用" : "剩余";

        if (snap.Providers.Count == 0)
        {
            AiQuotaPopupListPanel.Children.Add(new TextBlock
            {
                Text = "尚未启用任何 AI 提供商，点击右上角齿轮图标选择启用的 CLI / API。",
                FontSize = TaoTokens.TypeCaption,
                Foreground = MutedFg,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(4, 8, 4, 8)
            });
        }
        else
        {
            var nowUtc = DateTimeOffset.UtcNow;
            foreach (var p in snap.Providers)
            {
                var card = new Border
                {
                    Background = SubtleRowBg,
                    BorderBrush = SubtleBorder,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(10, 8, 10, 8),
                    Margin = new Thickness(0, 0, 0, 6)
                };
                var stack = new StackPanel();

                var hdr = new DockPanel();
                var linkBtn = new Border
                {
                    Background = Brushes.Transparent,
                    Cursor = System.Windows.Input.Cursors.Hand,
                    Padding = new Thickness(4, 1, 0, 1),
                    Child = new TextBlock { Text = "官网 ↗", FontSize = TaoTokens.TypeMicro, Foreground = AccentLightFg }
                };
                string pid = p.ProviderId;
                linkBtn.MouseLeftButtonUp += (_, e) => { e.Handled = true; _services.AiQuota.OpenProviderDashboard(pid); };
                DockPanel.SetDock(linkBtn, Dock.Right);
                hdr.Children.Add(linkBtn);

                var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                left.Children.Add(new TextBlock { Text = p.DisplayName, FontSize = TaoTokens.TypeBody, FontWeight = FontWeights.SemiBold, Foreground = PrimaryFg });
                if (!string.IsNullOrWhiteSpace(p.PlanLabel))
                {
                    left.Children.Add(new Border
                    {
                        Background = AccentTintBg,
                        CornerRadius = new CornerRadius(TaoTokens.RadiusSm),
                        Padding = new Thickness(5, 1, 5, 1),
                        Margin = new Thickness(6, 0, 0, 0),
                        Child = new TextBlock { Text = p.PlanLabel, FontSize = TaoTokens.TypeNano, Foreground = AccentLightFg }
                    });
                }
                string srcTag = p.AuthSource switch
                {
                    NativeAiAuthSource.CliFile => "本机 CLI",
                    NativeAiAuthSource.Env => "环境变量",
                    NativeAiAuthSource.Dpapi => "加密密钥",
                    _ => "未登录"
                };
                left.Children.Add(new TextBlock { Text = $"· {srcTag}", FontSize = TaoTokens.TypeMicro, Foreground = MutedFg, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
                hdr.Children.Add(left);
                stack.Children.Add(hdr);

                if (p.Windows.Count > 0)
                {
                    foreach (var w in p.Windows)
                    {
                        double pct = usedMode ? w.UsedPercent : w.RemainingPercent;
                        string resetText = NativeAiQuotaService.FormatResetCountdown(w.ResetsAtUtc, nowUtc);
                        var row = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
                        var rightTb = new TextBlock
                        {
                            Text = $"{pct:0}% · {resetText}",
                            FontSize = TaoTokens.TypeMicro,
                            Foreground = SecondaryFg,
                            VerticalAlignment = VerticalAlignment.Center
                        };
                        System.Windows.Documents.Typography.SetNumeralAlignment(rightTb, FontNumeralAlignment.Tabular);
                        DockPanel.SetDock(rightTb, Dock.Right);
                        row.Children.Add(rightTb);
                        row.Children.Add(new TextBlock { Text = w.Label, FontSize = TaoTokens.TypeMicro, Foreground = MutedFg, Width = 34, VerticalAlignment = VerticalAlignment.Center });

                        var barTrack = new Border
                        {
                            Height = 5,
                            CornerRadius = new CornerRadius(2.5),
                            Background = SubtleBg,
                            Margin = new Thickness(6, 0, 8, 0),
                            VerticalAlignment = VerticalAlignment.Center,
                            ClipToBounds = true
                        };
                        double ratio = Math.Clamp(pct / 100.0, 0.0, 1.0);
                        Brush barBrush = w.UsedPercent >= 85 ? DangerFg : (w.UsedPercent >= 65 ? WarnFg : MintFg);
                        barTrack.Child = new Border
                        {
                            Background = barBrush,
                            CornerRadius = new CornerRadius(2.5),
                            HorizontalAlignment = HorizontalAlignment.Left,
                            Width = Math.Max(4.0, 130.0 * ratio)
                        };
                        row.Children.Add(barTrack);
                        stack.Children.Add(row);
                    }
                }
                else if (!string.IsNullOrWhiteSpace(p.BalanceText))
                {
                    var balRow = new DockPanel { Margin = new Thickness(0, 5, 0, 0) };
                    var balVal = new TextBlock { Text = p.BalanceText, FontSize = TaoTokens.TypeBody, FontWeight = FontWeights.SemiBold, Foreground = MintFg };
                    System.Windows.Documents.Typography.SetNumeralAlignment(balVal, FontNumeralAlignment.Tabular);
                    DockPanel.SetDock(balVal, Dock.Right);
                    balRow.Children.Add(balVal);
                    balRow.Children.Add(new TextBlock { Text = "可用余额", FontSize = TaoTokens.TypeMicro, Foreground = MutedFg, VerticalAlignment = VerticalAlignment.Center });
                    stack.Children.Add(balRow);
                }
                else
                {
                    stack.Children.Add(new TextBlock
                    {
                        Text = string.IsNullOrWhiteSpace(p.ErrorMessage) ? $"请在终端登录（{p.SignInHint}）" : p.ErrorMessage,
                        FontSize = TaoTokens.TypeMicro,
                        Foreground = p.HasCredential ? WarnFg : MutedFg,
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(0, 4, 0, 0)
                    });
                }

                card.Child = stack;
                AiQuotaPopupListPanel.Children.Add(card);
            }
        }

        AiQuotaFooterTimeText.Text = $"更新于 {snap.Timestamp:HH:mm:ss}";
        var tok = _services.CodingTokens.Latest;
        AiQuotaFooterTokensText.Text = tok.TodayTokens > 0
            ? $"今日编码 {tok.TodayTokens / 1000.0:F1}K Tokens"
            : "本机独立采集";
    }

    private void AiQuotaRefresh_Click(object sender, RoutedEventArgs e) => _services.AiQuota.RefreshNow(force: true);

    private void AiQuotaToggleMode_Click(object sender, RoutedEventArgs e)
    {
        _services.Config.Update(c =>
        {
            c.AiQuota ??= new AiQuotaSettings();
            c.AiQuota.DisplayMode = string.Equals(c.AiQuota.DisplayMode, "Used", StringComparison.OrdinalIgnoreCase) ? "Remaining" : "Used";
        });
        _services.AiQuota.RefreshNow(force: false);
    }

    private void AiQuotaOpenSettings_Click(object sender, RoutedEventArgs e)
    {
        TaoMotion.ClosePopup(AiQuotaPopup, AiQuotaSurface);
        _services.Shell.OpenSettings(SettingsTab.Connections);
    }

    // ==================== Event Handlers ====================

    private void BrandMenuPopup_Opened(object? sender, EventArgs e)
    {
        // FluidOrb animates at 60 FPS strictly ONLY while the Space Hub popup is visible!
        HubFluidOrb.IsAnimating = TaoMotion.IsMotionEnabled;
    }

    private void BrandMenuPopup_Closed(object? sender, EventArgs e)
    {
        HubFluidOrb.IsAnimating = false;
    }

    private void HubFluidOrb_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        var cur = _services.Config.Current.Wallpaper;
        var action = WidgetsWindow.ResolveFluidOrbWallpaperAction(cur.Enabled, cur.CustomMediaPath);
        if (action != WidgetsWindow.FluidOrbClickAction.ApplyDirectly)
        {
            string msg = action == WidgetsWindow.FluidOrbClickAction.PromptEnableWallpaper
                ? "当前动态壁纸尚未启用，是否启用 Orbit Wave 动态壁纸？"
                : "当前正在使用自定义静态/视频壁纸，是否切换回 Orbit Wave 动态壁纸？";
            if (!TaoMessageDialog.Confirm(this, "启用动态壁纸", msg, "启用"))
                return;
        }

        var (palKey, spec, _) = HubFluidOrb.RandomizePalette();
        _services.Config.Update(c =>
        {
            c.General.FluidOrbPalette = palKey;
            c.General.CustomPaletteSpec = spec;
            c.Wallpaper.Palette = palKey;
            c.Wallpaper.Enabled = true;
            c.Wallpaper.PresetId = WallpaperPresets.OrbitWave;
            c.Wallpaper.CustomMediaPath = null;
        });
    }

    private void CalPrevMonth_Click(object sender, RoutedEventArgs e)
    {
        _calendarMonth = _calendarMonth.AddMonths(-1);
        BuildCalendarGrid();
        TaoMotion.CrossFadeSlide(CalDaysGrid, fromOffsetX: -12, fromOffsetY: 0, duration: TaoDuration.Micro);
    }

    private void CalNextMonth_Click(object sender, RoutedEventArgs e)
    {
        _calendarMonth = _calendarMonth.AddMonths(1);
        BuildCalendarGrid();
        TaoMotion.CrossFadeSlide(CalDaysGrid, fromOffsetX: 12, fromOffsetY: 0, duration: TaoDuration.Micro);
    }

    private void CalToday_Click(object sender, RoutedEventArgs e)
    {
        _calendarMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        BuildCalendarGrid();
        TaoMotion.CrossFadeSlide(CalDaysGrid, fromOffsetX: 0, fromOffsetY: 6, duration: TaoDuration.Micro);
    }

    private void SystemStatsButton_Click(object sender, RoutedEventArgs e) => _services.SystemMonitor.OpenSystemControl("taskmgr");
    private void WallpaperToggleBtn_Click(object sender, RoutedEventArgs e) => _services.Shell.ToggleModule("wallpaper");
    private void WidgetsToggleBtn_Click(object sender, RoutedEventArgs e) => _services.Shell.ToggleModule("widgets");
    private void NativeIconsToggleBtn_Click(object sender, RoutedEventArgs e) => _services.Shell.ToggleModule("zones");

    private void ImeModeZh_Click(object sender, RoutedEventArgs e)
    {
        TaoMotion.ClosePopup(ImePopup, ImeSurface);
        _services.InputMethods.SetChineseNativeMode(true);
    }

    private void ImeModeEn_Click(object sender, RoutedEventArgs e)
    {
        TaoMotion.ClosePopup(ImePopup, ImeSurface);
        _services.InputMethods.SetChineseNativeMode(false);
    }

    private void ImeOpenSettings_Click(object sender, RoutedEventArgs e)
    {
        TaoMotion.ClosePopup(ImePopup, ImeSurface);
        _services.InputMethods.OpenLanguageSettings();
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e) => _services.Shell.OpenSettings(SettingsTab.General);

    private void VolumeButton_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle)
        {
            _services.SystemMonitor.ToggleMute();
            e.Handled = true;
        }
    }

    private void VolumeButton_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        int step = e.Delta > 0 ? 4 : -4;
        int next = Math.Clamp(_currentVolume + step, 0, 100);
        _currentVolume = next;
        _services.SystemMonitor.SetVolume(next);
        e.Handled = true;
    }

    private void PopupMuteBtn_Click(object sender, RoutedEventArgs e) => _services.SystemMonitor.ToggleMute();

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isSyncingVolumeSlider) return;
        int pct = (int)Math.Round(e.NewValue);
        _currentVolume = pct;
        PopupVolumeLabel.Text = $"{pct}%";
        QpVolumeLabel.Text = $"{pct}%";
        _isSyncingVolumeSlider = true;
        QpVolumeSlider.Value = pct;
        _isSyncingVolumeSlider = false;
        _services.SystemMonitor.SetVolume(pct);
    }

    private void QpVolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isSyncingVolumeSlider) return;
        int pct = (int)Math.Round(e.NewValue);
        _currentVolume = pct;
        QpVolumeLabel.Text = $"{pct}%";
        PopupVolumeLabel.Text = $"{pct}%";
        _isSyncingVolumeSlider = true;
        VolumeSlider.Value = pct;
        _isSyncingVolumeSlider = false;
        _services.SystemMonitor.SetVolume(pct);
    }

    // ==================== Network / Bluetooth / Quick Panel / Notifications Handlers ====================

    private void NetAvailableBtn_Click(object sender, RoutedEventArgs e)
    {
        TaoMotion.ClosePopup(NetworkPopup, NetworkSurface);
        _services.TopBarStatus.OpenAvailableNetworks();
    }

    private void NetSettingsBtn_Click(object sender, RoutedEventArgs e)
    {
        TaoMotion.ClosePopup(NetworkPopup, NetworkSurface);
        _services.TopBarStatus.OpenSettingsUri("ms-settings:network");
    }

    private void NetProxyBtn_Click(object sender, RoutedEventArgs e)
    {
        TaoMotion.ClosePopup(NetworkPopup, NetworkSurface);
        _services.TopBarStatus.OpenSettingsUri("ms-settings:network-proxy");
    }

    private void BtRefreshBtn_Click(object sender, RoutedEventArgs e)
    {
        TaoMotion.SpinOnce(BtRefreshIcon);
        _ = _services.TopBarStatus.RefreshBluetoothAsync();
    }

    private void BtRadioToggle_Click(object sender, RoutedEventArgs e)
    {
        _ = _services.TopBarStatus.ToggleBluetoothRadioAsync();
    }

    private void BtDiscoverBtn_Click(object sender, RoutedEventArgs e)
    {
        TaoMotion.ClosePopup(BluetoothPopup, BluetoothSurface);
        _services.TopBarStatus.OpenSettingsUri("ms-settings-connectabledevices:devicediscovery");
    }

    private void BtSettingsBtn_Click(object sender, RoutedEventArgs e)
    {
        TaoMotion.ClosePopup(BluetoothPopup, BluetoothSurface);
        _services.TopBarStatus.OpenSettingsUri("ms-settings:bluetooth");
    }

    private void QpNetTile_Click(object sender, RoutedEventArgs e)
    {
        QuickPanelPopup.IsOpen = false;
        RenderNetworkPopup(_latestTopBarStatus.Network);
        TaoMotion.OpenPopup(NetworkPopup, NetworkSurface, offsetY: -5.0);
        _ = _services.TopBarStatus.RefreshAsync(includeBrightness: false);
    }

    private void QpNetTile_RightClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        TaoMotion.ClosePopup(QuickPanelPopup, QuickPanelSurface);
        _services.TopBarStatus.OpenAvailableNetworks();
    }

    private void QpBtTile_Click(object sender, RoutedEventArgs e)
    {
        QuickPanelPopup.IsOpen = false;
        RenderBluetoothPopup(_latestTopBarStatus.Bluetooth);
        TaoMotion.OpenPopup(BluetoothPopup, BluetoothSurface, offsetY: -5.0);
        _ = _services.TopBarStatus.RefreshBluetoothAsync();
    }

    private void QpScreenClip_Click(object sender, RoutedEventArgs e)
    {
        TaoMotion.ClosePopup(QuickPanelPopup, QuickPanelSurface);
        _services.TopBarStatus.OpenScreenClip();
    }

    private void QpSystemQuick_Click(object sender, RoutedEventArgs e)
    {
        TaoMotion.ClosePopup(QuickPanelPopup, QuickPanelSurface);
        _services.TopBarStatus.OpenQuickSettings();
    }

    private void QpBrightnessSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isSyncingBrightnessSlider) return;
        int pct = (int)Math.Round(e.NewValue);
        _currentBrightness = pct;
        QpBrightnessLabel.Text = $"{pct}%";
        _services.TopBarStatus.SetBrightness(pct);
    }

    private void QpBrightnessCard_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!_latestTopBarStatus.Brightness.IsSupported) return;
        int step = e.Delta > 0 ? 5 : -5;
        int next = Math.Clamp(_currentBrightness + step, 0, 100);
        _currentBrightness = next;
        QpBrightnessLabel.Text = $"{next}%";
        _isSyncingBrightnessSlider = true;
        QpBrightnessSlider.Value = next;
        _isSyncingBrightnessSlider = false;
        _services.TopBarStatus.SetBrightness(next);
        e.Handled = true;
    }

    private void QpLockScreen_Click(object sender, RoutedEventArgs e)
    {
        TaoMotion.ClosePopup(QuickPanelPopup, QuickPanelSurface);
        _services.TopBarStatus.LockScreen();
    }

    private void QpWinSettings_Click(object sender, RoutedEventArgs e)
    {
        TaoMotion.ClosePopup(QuickPanelPopup, QuickPanelSurface);
        _services.TopBarStatus.OpenSettingsUri("ms-settings:");
    }

    private void QpTaoSettings_Click(object sender, RoutedEventArgs e)
    {
        TaoMotion.ClosePopup(QuickPanelPopup, QuickPanelSurface);
        _services.Shell.OpenSettings(SettingsTab.General);
    }

    private void NotificationButton_Click(object sender, RoutedEventArgs e)
    {
        CloseAllPopupsExcept();
        _services.TopBarStatus.OpenNotificationCenter();
    }

    private void NotifMenuOpen_Click(object sender, RoutedEventArgs e) => _services.TopBarStatus.OpenNotificationCenter();
    private void NotifMenuSettings_Click(object sender, RoutedEventArgs e) => _services.TopBarStatus.OpenSettingsUri("ms-settings:notifications");
    private void NotifMenuQuietHours_Click(object sender, RoutedEventArgs e) => _services.TopBarStatus.OpenSettingsUri("ms-settings:quiethours");

    private void MenuOpenSettings_Click(object sender, RoutedEventArgs e)
    {
        TaoMotion.ClosePopup(BrandMenuPopup, BrandMenuSurface);
        _services.Shell.OpenSettings(SettingsTab.General);
    }

    private void MenuToggleWidgets_Click(object sender, RoutedEventArgs e)
    {
        TaoMotion.ClosePopup(BrandMenuPopup, BrandMenuSurface);
        _services.Shell.ToggleModule("widgets");
    }

    private void MenuToggleWallpaper_Click(object sender, RoutedEventArgs e)
    {
        TaoMotion.ClosePopup(BrandMenuPopup, BrandMenuSurface);
        _services.Shell.ToggleModule("wallpaper");
    }

    private void MenuToggleNativeIcons_Click(object sender, RoutedEventArgs e)
    {
        TaoMotion.ClosePopup(BrandMenuPopup, BrandMenuSurface);
        _services.Shell.ToggleModule("nativeicons");
    }

    private void MenuReattach_Click(object sender, RoutedEventArgs e)
    {
        TaoMotion.ClosePopup(BrandMenuPopup, BrandMenuSurface);
        _services.Shell.ReattachDesktopLayers();
    }

    private void MenuSafeExit_Click(object sender, RoutedEventArgs e)
    {
        TaoMotion.ArmOrExecute(MenuSafeExitBtn, "再点确认退出", () =>
        {
            BrandMenuPopup.IsOpen = false;
            _services.Shell.SafeExitAndRestore();
        });
    }

    private static SolidColorBrush FreezeBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
