using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using TaoView.Controls;
using TaoView.Controls.Magic;
using TaoView.Controls.Motion;
using TaoView.Models;
using TaoView.Native;
using TaoView.Services;
using TaoView.Views.Magic;
using Brush = System.Windows.Media.Brush;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using Color = System.Windows.Media.Color;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Key = System.Windows.Input.Key;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Orientation = System.Windows.Controls.Orientation;
using Path = System.IO.Path;
using RadioButton = System.Windows.Controls.RadioButton;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using VerticalAlignment = System.Windows.VerticalAlignment;

namespace TaoView.Views;

public partial class SettingsWindow : Window
{
    private readonly ITaoViewServices _services;
    private bool _isBinding;
    private SettingsTab _currentTab = SettingsTab.General;
    private string? _recordingHotkeyActionId;
    private bool _isDiagnosticsExpanded;

    private static readonly Brush RowBg = FreezeBrush(Color.FromArgb(0x0E, 0xFF, 0xFF, 0xFF));
    private static readonly Brush RowBorder = FreezeBrush(Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF));
    private static readonly Brush TextPrimary = FreezeBrush(Color.FromRgb(0xFF, 0xFF, 0xFF));
    private static readonly Brush TextMuted = FreezeBrush(Color.FromArgb(0x73, 0xFF, 0xFF, 0xFF));
    private static readonly Brush AccentBlueBrush = FreezeBrush(Color.FromRgb(0x3D, 0x7F, 0xFF));
    private static readonly Brush RecordingPillBg = FreezeBrush(Color.FromArgb(0x33, 0x3D, 0x7F, 0xFF));
    private static readonly Brush KeycapPillBg = FreezeBrush(Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF));
    private static readonly Brush KeycapPillBorder = FreezeBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF));
    private static readonly Brush MintTextBrush = FreezeBrush(Color.FromRgb(0x3A, 0xD2, 0x9F));
    private static readonly Brush MintBadgeBg = FreezeBrush(Color.FromArgb(0x22, 0x3A, 0xD2, 0x9F));
    private static readonly Brush AmberTextBrush = FreezeBrush(Color.FromRgb(0xF2, 0xBE, 0x00));
    private static readonly Brush AmberBadgeBg = FreezeBrush(Color.FromArgb(0x28, 0xF2, 0xBE, 0x00));
    private static readonly Brush AmberBannerBorder = FreezeBrush(Color.FromArgb(0x7A, 0xF2, 0xBE, 0x00));
    private static readonly Brush InfoBannerBg = FreezeBrush(Color.FromArgb(0x20, 0x3D, 0x7F, 0xFF));
    private static readonly Brush InfoBannerBorder = FreezeBrush(Color.FromArgb(0x66, 0x3D, 0x7F, 0xFF));
    private static readonly Brush MutedBadgeBg = FreezeBrush(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF));

    public SettingsWindow(ITaoViewServices services, SettingsTab initialTab = SettingsTab.General)
    {
        _services = services;
        InitializeComponent();

        ModalNoiseLayer.Background = FrostedNoiseHelper.NoiseBrush;
        TaoMotion.ApplyHighContrastFallback(SettingsRootBorder);
        LoadBrandLogos();

        Loaded += (_, _) =>
        {
            ClampToWorkArea();
            TaoMotion.PlayEnter(SettingsRootBorder, fromOffsetX: 0, fromOffsetY: -6, fromScale: 0.975, duration: TaoDuration.Snappy);
        };

        _services.Config.ConfigChanged += OnConfigChanged;
        _services.Shell.StatusChanged += OnStatusChanged;
        _services.Hotkeys.BindingsChanged += OnHotkeysBindingsChanged;
        _services.Notes.SyncStateChanged += OnNotesSyncStateChanged;
        _services.AgentClis.Changed += OnMagicClisChanged;
        _services.MagicWidgets.InstalledChanged += OnMagicInstalledChanged;
        _services.LocalApi.StatusChanged += OnLocalApiStatusChanged;
        _services.SilentConsoles.SilencedWindowsChanged += OnSilencedConsolesChanged;
        _services.Updates.StatusChanged += OnUpdateStatusChanged;
        _services.Extensions.StatusChanged += OnExtensionStatusChanged;
        _services.Extensions.ExtensionsChanged += OnExtensionsChanged;
        _services.Extensions.CatalogChanged += OnExtensionsCatalogChanged;
        _services.IconPacks.ActivePackChanged += OnIconPackChanged;

        PreviewKeyDown += SettingsWindow_PreviewKeyDown;
        Activated += (_, _) => UpdateAboutOrbPlayback();
        Deactivated += (_, _) =>
        {
            AboutFluidOrb.IsAnimating = false;
            CancelHotkeyRecording();
        };

        BuildMagicSettingsIdeas();
        BindConfigToUi(_services.Config.Current);
        RebuildHotkeysList(_services.Hotkeys.GetAllBindings());
        RenderNotesSyncState(_services.Notes.SyncState);
        RenderMagicClis(_services.AgentClis.Current);
        RebuildMagicInstalledList(_services.MagicWidgets.Installed);
        RenderLocalApiStatus(_services.LocalApi.Status);
        RenderSilencedConsoles(_services.SilentConsoles.SilencedWindows);
        RenderUpdateStatus(_services.Updates.Latest);
        RenderExtensionStatus(_services.Extensions.Status);
        RebuildExtensionsLists();
        RefreshDiagnostics();
        SelectTab(initialTab);
    }

    private void LoadBrandLogos()
    {
        try
        {
            string logoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "branding", "taoview-logo.png");
            Uri src = File.Exists(logoPath)
                ? new Uri(logoPath)
                : new Uri("pack://application:,,,/Assets/branding/taoview-logo.png", UriKind.Absolute);

            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 176;
            bmp.UriSource = src;
            bmp.EndInit();
            bmp.Freeze();

            SidebarLogoImage.Source = bmp;
            AboutLogoImage.Source = bmp;
        }
        catch { }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = DwmGlassHelper.GetHwnd(this);
        DwmGlassHelper.ApplyWin11DarkMode(hwnd, true);
    }

    protected override void OnClosed(EventArgs e)
    {
        if (TxtBrandText.IsKeyboardFocused) CommitBrandText(flashButton: false);
        if (TxtWeatherCity.IsKeyboardFocused) CommitWeatherCity(flashButton: false);
        CancelHotkeyRecording();
        AboutFluidOrb.IsAnimating = false;
        _services.Config.ConfigChanged -= OnConfigChanged;
        _services.Shell.StatusChanged -= OnStatusChanged;
        _services.Hotkeys.BindingsChanged -= OnHotkeysBindingsChanged;
        _services.Notes.SyncStateChanged -= OnNotesSyncStateChanged;
        _services.AgentClis.Changed -= OnMagicClisChanged;
        _services.MagicWidgets.InstalledChanged -= OnMagicInstalledChanged;
        _services.LocalApi.StatusChanged -= OnLocalApiStatusChanged;
        _services.SilentConsoles.SilencedWindowsChanged -= OnSilencedConsolesChanged;
        _services.Updates.StatusChanged -= OnUpdateStatusChanged;
        _services.Extensions.StatusChanged -= OnExtensionStatusChanged;
        _services.Extensions.ExtensionsChanged -= OnExtensionsChanged;
        _services.Extensions.CatalogChanged -= OnExtensionsCatalogChanged;
        _services.IconPacks.ActivePackChanged -= OnIconPackChanged;
        base.OnClosed(e);
        _ = Task.Run(MemoryCleaner.TrimCurrentProcessWorkingSetSafe);
    }

    public void SelectTab(SettingsTab tab)
    {
        if (tab != SettingsTab.Hotkeys) CancelHotkeyRecording();
        _currentTab = tab;
        TabGeneral.Visibility = tab == SettingsTab.General ? Visibility.Visible : Visibility.Collapsed;
        TabTopBar.Visibility = tab == SettingsTab.TopBar ? Visibility.Visible : Visibility.Collapsed;
        TabDock.Visibility = tab == SettingsTab.Dock ? Visibility.Visible : Visibility.Collapsed;
        TabWidgets.Visibility = tab == SettingsTab.Widgets ? Visibility.Visible : Visibility.Collapsed;
        TabMagicWidgets.Visibility = tab == SettingsTab.MagicWidgets ? Visibility.Visible : Visibility.Collapsed;
        TabDesktopZones.Visibility = tab == SettingsTab.DesktopZones ? Visibility.Visible : Visibility.Collapsed;
        TabGenie.Visibility = tab == SettingsTab.Genie ? Visibility.Visible : Visibility.Collapsed;
        TabWallpaper.Visibility = tab == SettingsTab.Wallpaper ? Visibility.Visible : Visibility.Collapsed;
        TabHotkeys.Visibility = tab == SettingsTab.Hotkeys ? Visibility.Visible : Visibility.Collapsed;
        TabExtensions.Visibility = tab == SettingsTab.Extensions ? Visibility.Visible : Visibility.Collapsed;
        TabAbout.Visibility = tab == SettingsTab.About ? Visibility.Visible : Visibility.Collapsed;

        (RadioButton nav, string title, StackPanel activePanel) = tab switch
        {
            SettingsTab.TopBar => (NavTopBar, "顶部状态栏", TabTopBar),
            SettingsTab.Dock => (NavDock, "底部 Dock 与托盘", TabDock),
            SettingsTab.Widgets => (NavWidgets, "桌面与小组件", TabWidgets),
            SettingsTab.MagicWidgets => (NavMagicWidgets, "魔法面板", TabMagicWidgets),
            SettingsTab.DesktopZones => (NavZones, "图标网格与收纳", TabDesktopZones),
            SettingsTab.Genie => (NavGenie, "窗口收放动画", TabGenie),
            SettingsTab.Wallpaper => (NavWallpaper, "动态壁纸", TabWallpaper),
            SettingsTab.Hotkeys => (NavHotkeys, "快捷键管理", TabHotkeys),
            SettingsTab.Extensions => (NavExtensions, "扩展与图标包", TabExtensions),
            SettingsTab.About => (NavAbout, "运行状态与关于", TabAbout),
            _ => (NavGeneral, "常规与启动", TabGeneral)
        };

        nav.IsChecked = true;
        PageHeaderTitle.Text = title;
        SettingsScrollViewer.ScrollToTop();
        if (IsLoaded)
        {
            TaoMotion.CrossFadeSlide(activePanel, fromOffsetX: 0, fromOffsetY: 6, duration: TaoDuration.Snappy);
        }

        UpdateAboutOrbPlayback();
        if (tab == SettingsTab.MagicWidgets)
        {
            _ = RefreshMagicClisAsync(forceRefresh: false);
            RebuildMagicInstalledList(_services.MagicWidgets.Installed);
        }
        if (tab == SettingsTab.Hotkeys) RebuildHotkeysList(_services.Hotkeys.GetAllBindings());
        if (tab == SettingsTab.Extensions)
        {
            RebuildExtensionsLists();
            if (_services.Extensions.Catalog.IsDefaultOrEmpty)
            {
                _ = _services.Extensions.RefreshCatalogAsync();
            }
        }
        if (tab == SettingsTab.About) RefreshDiagnostics();
    }

    private void ClampToWorkArea()
    {
        TaoMotion.ClampWindowToWorkArea(this);
    }

    private void SyncConditionalPanels(TaoViewConfig cfg)
    {
        PanelTopBarOptions.Visibility = cfg.TopBar.Enabled ? Visibility.Visible : Visibility.Collapsed;
        PanelTopBarComponentsCard.Visibility = cfg.TopBar.Enabled ? Visibility.Visible : Visibility.Collapsed;
        PanelTopBarClockSub.Visibility = cfg.TopBar.ShowClock ? Visibility.Visible : Visibility.Collapsed;

        PanelDockOptions.Visibility = cfg.Dock.Enabled ? Visibility.Visible : Visibility.Collapsed;
        PanelDockPinnedCard.Visibility = cfg.Dock.Enabled ? Visibility.Visible : Visibility.Collapsed;
        PanelDockMagScale.Visibility = cfg.Dock.EnableMagnification ? Visibility.Visible : Visibility.Collapsed;

        PanelWidgetsOptions.Visibility = cfg.Widgets.Enabled ? Visibility.Visible : Visibility.Collapsed;
        PanelWidgetsCardsCard.Visibility = cfg.Widgets.Enabled ? Visibility.Visible : Visibility.Collapsed;
        PanelNotesSyncBody.Visibility = cfg.NotesSync.Enabled ? Visibility.Visible : Visibility.Collapsed;

        PanelZonesOptions.Visibility = cfg.DesktopZones.EnableDesktopZones ? Visibility.Visible : Visibility.Collapsed;
        PanelZonesCardsCard.Visibility = cfg.DesktopZones.EnableDesktopZones ? Visibility.Visible : Visibility.Collapsed;

        PanelGenieOptions.Visibility = cfg.Genie.EnableGenieAnimation ? Visibility.Visible : Visibility.Collapsed;

        PanelWallpaperOptions.Visibility = cfg.Wallpaper.Enabled ? Visibility.Visible : Visibility.Collapsed;
        PanelWallpaperMediaCard.Visibility = cfg.Wallpaper.Enabled ? Visibility.Visible : Visibility.Collapsed;
        bool isCustomMedia = cfg.Wallpaper.PresetId == "custom" && !string.IsNullOrEmpty(cfg.Wallpaper.CustomMediaPath);
        PanelWallpaperFluidOnly.Visibility = isCustomMedia ? Visibility.Collapsed : Visibility.Visible;
        BtnUseWebGlFluid.Visibility = isCustomMedia ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateAboutOrbPlayback()
    {
        AboutFluidOrb.IsAnimating = _currentTab == SettingsTab.About && IsVisible && TaoMotion.IsMotionEnabled;
    }

    private void OnConfigChanged(TaoViewConfig _) => Dispatcher.BeginInvoke(() => BindConfigToUi(_services.Config.Current));
    private void OnStatusChanged(AppRuntimeStatus status) => Dispatcher.BeginInvoke(() => RenderDiagnostics(status));
    private void OnHotkeysBindingsChanged(IReadOnlyList<HotkeyBindingInfo> bindings) => Dispatcher.BeginInvoke(() => RebuildHotkeysList(bindings));
    private void OnNotesSyncStateChanged(NotesSyncState state) => Dispatcher.BeginInvoke(() => RenderNotesSyncState(state));
    private void OnMagicClisChanged(ImmutableArray<AgentCliInfo> clis) => Dispatcher.BeginInvoke(() => RenderMagicClis(clis));
    private void OnMagicInstalledChanged(ImmutableArray<MagicEntry> entries) => Dispatcher.BeginInvoke(() => RebuildMagicInstalledList(entries));

    private void BindConfigToUi(TaoViewConfig cfg)
    {
        _isBinding = true;
        try
        {
            // General
            string themeKey = ThemeManager.NormalizeThemeKey(cfg.General.Theme);
            SelectComboByTag(CmbAppTheme, themeKey);
            ApplyThemeVisuals(cfg);
            string iconStyle = IconRenderStyles.Normalize(cfg.General.IconStyle);
            SelectComboByTag(CmbIconStyle, iconStyle);
            UpdateIconStyleHint(iconStyle);
            ChkAutoStart.IsChecked = cfg.General.AutoStart;
            ChkPauseFullscreen.IsChecked = cfg.General.PauseOnFullscreen;
            ChkHideNativeTaskbar.IsChecked = cfg.General.HideNativeTaskbar;
            ChkCleanRecycleBin.IsChecked = cfg.General.CleanRecycleBinOnDiskClean;
            ChkAutoCheckUpdates.IsChecked = cfg.General.AutoCheckUpdates;
            ChkSilentConsoles.IsChecked = cfg.SilentConsole?.Enabled ?? true;
            SldGlassOpacity.Value = Math.Clamp(cfg.General.GlassOpacity, 0.45, 0.95);
            LblGlassOpacity.Text = $"{cfg.General.GlassOpacity * 100:0}%";
            SelectComboByTag(CmbOrbPalette, cfg.General.FluidOrbPalette);
            AboutFluidOrb.CustomPaletteSpec = cfg.General.CustomPaletteSpec;
            AboutFluidOrb.Palette = cfg.General.FluidOrbPalette;
            SyncIconPackSummaryUi(cfg);

            // TopBar
            ChkTopBarEnabled.IsChecked = cfg.TopBar.Enabled;
            if (!TxtBrandText.IsKeyboardFocused) TxtBrandText.Text = cfg.TopBar.BrandText;
            SldTopBarHeight.Value = Math.Clamp(cfg.TopBar.Height, 28, 44);
            LblTopBarHeight.Text = $"{cfg.TopBar.Height} px";
            ChkTopBarReserve.IsChecked = cfg.TopBar.ReserveWorkArea;
            ChkTbActiveWin.IsChecked = cfg.TopBar.ShowActiveWindow;
            ChkTbClock.IsChecked = cfg.TopBar.ShowClock;
            ChkTb24Hour.IsChecked = cfg.TopBar.Clock24Hour;
            ChkTbSeconds.IsChecked = cfg.TopBar.ClockShowSeconds;
            ChkTbStats.IsChecked = cfg.TopBar.ShowSystemStats;
            ChkTbAiQuota.IsChecked = cfg.TopBar.ShowAiQuota;
            ChkTbNetwork.IsChecked = cfg.TopBar.ShowNetwork;
            ChkTbBluetooth.IsChecked = cfg.TopBar.ShowBluetooth;
            ChkTbVolume.IsChecked = cfg.TopBar.ShowVolume;
            ChkTbIme.IsChecked = cfg.TopBar.ShowImeIndicator;
            ChkTbQuickPanel.IsChecked = cfg.TopBar.ShowQuickPanel;
            ChkTbNotifications.IsChecked = cfg.TopBar.ShowNotifications;

            // Dock
            ChkDockEnabled.IsChecked = cfg.Dock.Enabled;
            ChkDockStartBtn.IsChecked = cfg.Dock.ShowStartButton;
            ChkDockTrayBtn.IsChecked = cfg.Dock.ShowTrayButton;
            SldDockIconSize.Value = Math.Clamp(cfg.Dock.IconSize, 36, 64);
            LblDockIconSize.Text = $"{cfg.Dock.IconSize} px";
            ChkDockMag.IsChecked = cfg.Dock.EnableMagnification;
            double clampedMag = Math.Clamp(cfg.Dock.MagnificationScale, 1.10, 1.35);
            SldDockMagScale.Value = clampedMag;
            LblDockMagScale.Text = $"{clampedMag:0.00}x";
            SelectComboByTag(CmbDockAutoHide, cfg.Dock.AutoHideMode.ToString());
            SldDockBottomMargin.Value = Math.Clamp(cfg.Dock.BottomMargin, 4, 24);
            LblDockBottomMargin.Text = $"{cfg.Dock.BottomMargin} px";
            ChkDockRunningDot.IsChecked = cfg.Dock.ShowRunningIndicator;
            ChkDockSysShortcuts.IsChecked = cfg.Dock.ShowSystemShortcuts;
            RebuildPinnedAppsList(cfg);

            // Widgets
            ChkWidgetsEnabled.IsChecked = cfg.Widgets.Enabled;
            ChkWidgetsLocked.IsChecked = cfg.Widgets.Locked;
            if (!TxtWeatherCity.IsKeyboardFocused)
            {
                TxtWeatherCity.Text = TaoMotion.ToWeatherCityDisplayText(cfg.Widgets.WeatherCity);
            }
            UpdateWeatherCityWatermark();
            RebuildWidgetCardsList(cfg);
            BindAiQuotaSection(cfg);
            SelectComboByTag(CmbMagicProvider, string.IsNullOrWhiteSpace(cfg.MagicWidgets?.PreferredProvider) ? "auto" : cfg.MagicWidgets.PreferredProvider);

            // QuickNotes GitHub Sync
            ChkNotesSyncEnabled.IsChecked = cfg.NotesSync.Enabled;
            ChkNotesAutoSync.IsChecked = cfg.NotesSync.AutoSyncOnEdit;
            if (!TxtNotesRepo.IsKeyboardFocused) TxtNotesRepo.Text = cfg.NotesSync.Repository;
            if (!TxtNotesBranch.IsKeyboardFocused) TxtNotesBranch.Text = string.IsNullOrWhiteSpace(cfg.NotesSync.Branch) ? "main" : cfg.NotesSync.Branch;
            if (!TxtNotesFilePath.IsKeyboardFocused) TxtNotesFilePath.Text = string.IsNullOrWhiteSpace(cfg.NotesSync.FilePath) ? "taoview-notes.json" : cfg.NotesSync.FilePath;
            if (!TxtNotesCustomProxy.IsKeyboardFocused) TxtNotesCustomProxy.Text = cfg.NotesSync.CustomProxyBaseUrl;
            SelectComboByTag(CmbNotesSyncRoute, string.IsNullOrWhiteSpace(cfg.NotesSync.PreferredRoute) ? GitHubRouteIds.Auto : cfg.NotesSync.PreferredRoute);
            UpdateNotesCustomProxyVisibility();
            UpdateNotesTokenStatusLabel();

            // Desktop Grid & FileCards
            ChkZonesEnabled.IsChecked = cfg.DesktopZones.EnableDesktopZones;
            ChkHideNativeIcons.IsChecked = cfg.DesktopZones.HideNativeDesktopIcons;
            ChkZonesLocked.IsChecked = cfg.DesktopZones.Locked;
            SldZoneIconSize.Value = Math.Clamp(cfg.DesktopZones.IconSize, 36, 56);
            LblZoneIconSize.Text = $"{cfg.DesktopZones.IconSize} px";
            RebuildFileCardsList(cfg);

            // Genie
            ChkGenieEnabled.IsChecked = cfg.Genie.EnableGenieAnimation;
            SldGenieMinMs.Value = Math.Clamp(cfg.Genie.MinimizeDurationMs, 240, 720);
            LblGenieMinMs.Text = $"{cfg.Genie.MinimizeDurationMs} ms";
            SldGenieRestoreMs.Value = Math.Clamp(cfg.Genie.RestoreDurationMs, 240, 720);
            LblGenieRestoreMs.Text = $"{cfg.Genie.RestoreDurationMs} ms";
            SldGenieRows.Value = Math.Clamp(cfg.Genie.MeshRows, 12, 36);
            LblGenieMesh.Text = $"{cfg.Genie.MeshColumns} × {cfg.Genie.MeshRows}";

            // Wallpaper
            ChkWallpaperEnabled.IsChecked = cfg.Wallpaper.Enabled;
            RefreshParallaxGallery(cfg);
            string activePreset = WallpaperPresets.Normalize(cfg.Wallpaper.PresetId);
            SelectComboByTag(CmbWallpaperPreset, activePreset == WallpaperPresets.Custom ? WallpaperPresets.OrbitWave : activePreset);
            SelectComboByTag(CmbWallpaperPalette, TaoThemeTokens.NormalizePaletteKey(cfg.General.FluidOrbPalette));
            ChkWpMouse.IsChecked = cfg.Wallpaper.InteractiveMouse;
            SldWpSpeed.Value = Math.Clamp(cfg.Wallpaper.Speed, 0.10, 2.50);
            LblWpSpeed.Text = $"{cfg.Wallpaper.Speed:0.0}x";
            SldWpRenderScale.Value = Math.Clamp(cfg.Wallpaper.RenderScale, 0.50, 1.00);
            LblWpRenderScale.Text = $"{cfg.Wallpaper.RenderScale:0.00}x";
            SldWpBrightness.Value = Math.Clamp(cfg.Wallpaper.Brightness, 0.30, 1.30);
            LblWpBrightness.Text = $"{cfg.Wallpaper.Brightness * 100:0}%";
            SldWpFps.Value = Math.Clamp(cfg.Wallpaper.FpsLimit, 24, 120);
            LblWpFps.Text = $"{cfg.Wallpaper.FpsLimit} FPS";
            LblCustomMediaPath.Text = activePreset == WallpaperPresets.Custom && !string.IsNullOrEmpty(cfg.Wallpaper.CustomMediaPath)
                ? $"本地壁纸: {cfg.Wallpaper.CustomMediaPath}"
                : activePreset == WallpaperPresets.WebGlFluid
                    ? "内置壁纸: 流体极光 (WebGL)"
                    : "内置壁纸: Orbit Wave (OLED 动态丝带)";

            SyncConditionalPanels(cfg);
        }
        finally
        {
            _isBinding = false;
        }
    }

    private void RebuildPinnedAppsList(TaoViewConfig cfg)
    {
        PinnedAppsListPanel.Children.Clear();
        var apps = cfg.Dock.PinnedApps.Where(p => p.Kind is PinnedItemKind.App or PinnedItemKind.Folder or PinnedItemKind.WindowsSettings).ToList();
        if (apps.Count == 0)
        {
            PinnedAppsListPanel.Children.Add(new TextBlock { Text = "暂无固定应用", Foreground = TextMuted, Margin = new Thickness(4) });
            return;
        }

        foreach (var app in apps)
        {
            var item = app;
            var row = new Border
            {
                Background = RowBg,
                BorderBrush = RowBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 8, 10, 8),
                Margin = new Thickness(0, 0, 0, 6)
            };

            var dock = new DockPanel();
            var removeBtn = new Button
            {
                Content = "移除",
                Style = (Style)FindResource("TaoGlassButtonStyle"),
                Padding = new Thickness(10, 3, 10, 3),
                FontSize = 11.5
            };
            removeBtn.Click += (_, _) => _services.Config.Update(c => c.Dock.PinnedApps.RemoveAll(p => p.Id == item.Id));
            DockPanel.SetDock(removeBtn, Dock.Right);
            dock.Children.Add(removeBtn);

            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(new TextBlock { Text = item.Name, FontSize = 13, Foreground = TextPrimary });
            info.Children.Add(new TextBlock { Text = item.ExecutablePath, FontSize = 11, Foreground = TextMuted, TextTrimming = TextTrimming.CharacterEllipsis });
            dock.Children.Add(info);

            row.Child = dock;
            PinnedAppsListPanel.Children.Add(row);
        }
    }

    private void RebuildWidgetCardsList(TaoViewConfig cfg)
    {
        WidgetCardsListPanel.Children.Clear();
        foreach (var card in cfg.Widgets.Cards)
        {
            if (card.Type == WidgetCardType.MagicWidget) continue;
            var cItem = card;
            string name = cItem.Type switch
            {
                WidgetCardType.WeatherClock or WidgetCardType.ClockCalendar or WidgetCardType.Weather => "天气时钟",
                WidgetCardType.CpuGpu or WidgetCardType.SystemMonitor => "CPU / GPU",
                WidgetCardType.RamSsd => "RAM / SSD",
                WidgetCardType.MonthCalendar => "极简月历",
                WidgetCardType.FluidOrb => "流光球",
                WidgetCardType.PhotoAlbum => "桌面相册",
                WidgetCardType.QuickNotes or WidgetCardType.QuickLaunch => "随手便签",
                WidgetCardType.HerdrQuota => "AI 订阅额度",
                WidgetCardType.HerdrAgents => "Herdr Agent 协作",
                WidgetCardType.CodingTokens => "Token 消耗",
                WidgetCardType.NativeAiQuota => "原生 AI 订阅额度（不依赖 Herdr）",
                WidgetCardType.MagicCreator => "魔法面板造物卡",
                _ => cItem.Id
            };
            string tip = cItem.Type switch
            {
                WidgetCardType.HerdrQuota or WidgetCardType.HerdrAgents => $"{cItem.SpanCols}×{cItem.SpanRows} · 需本机安装 Herdr",
                WidgetCardType.NativeAiQuota => $"{cItem.SpanCols}×{cItem.SpanRows} · 自动读取本机 CLI 或加密密钥",
                WidgetCardType.MagicCreator => $"{cItem.SpanCols}×{cItem.SpanRows} · 桌面输入指令生成桌面/顶栏/Dock 组件",
                _ => $"{cItem.SpanCols}×{cItem.SpanRows}"
            };

            var dp = new DockPanel { Margin = new Thickness(0, 7, 0, 7), ToolTip = tip };
            var chk = new CheckBox
            {
                IsChecked = cItem.Enabled,
                Style = (Style)FindResource("TaoToggleSwitchStyle")
            };
            chk.Click += (_, _) =>
            {
                bool on = chk.IsChecked == true;
                if (on && cItem.Type is WidgetCardType.HerdrQuota or WidgetCardType.HerdrAgents)
                {
                    if (!_services.Herdr.IsHerdrInstalled())
                    {
                        chk.IsChecked = false;
                        ShowHerdrNotInstalledDialog();
                        return;
                    }
                    _services.Herdr.RefreshNow();
                }
                else if (on && cItem.Type == WidgetCardType.CodingTokens)
                {
                    _services.CodingTokens.RefreshNow();
                }
                else if (on && cItem.Type == WidgetCardType.NativeAiQuota)
                {
                    _services.AiQuota.RefreshNow(force: true);
                }

                _services.Config.Update(c =>
                {
                    var t = c.Widgets.Cards.FirstOrDefault(x => x.Id == cItem.Id);
                    if (t != null) t.Enabled = on;
                });
            };
            DockPanel.SetDock(chk, Dock.Right);
            dp.Children.Add(chk);
            dp.Children.Add(new TextBlock { Text = name, FontSize = 13, Foreground = TextPrimary, VerticalAlignment = VerticalAlignment.Center });
            WidgetCardsListPanel.Children.Add(dp);
        }
    }

    private void ShowHerdrNotInstalledDialog()
    {
        var dlg = new Window
        {
            Title = "未检测到 Herdr",
            Width = 386,
            Height = 186,
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = System.Windows.Media.Brushes.Transparent,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ShowInTaskbar = false,
            UseLayoutRounding = true,
            SnapsToDevicePixels = true
        };
        System.Windows.Media.TextOptions.SetTextFormattingMode(dlg, System.Windows.Media.TextFormattingMode.Ideal);
        System.Windows.Media.TextOptions.SetTextRenderingMode(dlg, System.Windows.Media.TextRenderingMode.ClearType);
        dlg.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                dlg.Close();
            }
        };

        var goBtn = new Button
        {
            Content = "前往 Herdr 官网 (herdr.dev)",
            Style = (Style)FindResource("TaoPrimaryButtonStyle"),
            Padding = new Thickness(14, 7, 14, 7),
            Margin = new Thickness(8, 0, 0, 0)
        };
        var cancelBtn = new Button
        {
            Content = "稍后再说",
            Style = (Style)FindResource("TaoGlassButtonStyle"),
            Padding = new Thickness(14, 7, 14, 7)
        };

        goBtn.Click += (_, _) =>
        {
            _services.Herdr.OpenHerdrWebsite();
            dlg.Close();
        };
        cancelBtn.Click += (_, _) => dlg.Close();

        var btns = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0)
        };
        btns.Children.Add(cancelBtn);
        btns.Children.Add(goBtn);

        var body = new StackPanel();
        body.Children.Add(new TextBlock
        {
            Text = "未检测到 Herdr 客户端",
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = TextPrimary
        });
        body.Children.Add(new TextBlock
        {
            Text = "此小组件需本机安装 Herdr 客户端。",
            FontSize = 12.5,
            Foreground = FreezeBrush(Color.FromArgb(0xB3, 0xFF, 0xFF, 0xFF)),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 10, 0, 0),
            LineHeight = 19
        });
        body.Children.Add(btns);

        var rootBorder = new Border
        {
            Background = FreezeBrush(Color.FromArgb(0xF2, 0x16, 0x16, 0x18)),
            BorderBrush = FreezeBrush(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(20),
            Child = body
        };
        TaoMotion.ApplyHighContrastFallback(rootBorder);
        dlg.Content = rootBorder;
        dlg.Loaded += (_, _) => TaoMotion.PlayEnter(rootBorder, fromOffsetY: 6.0, fromScale: 0.96, duration: TaoDuration.Snappy);

        dlg.ShowDialog();
    }

    private void RebuildFileCardsList(TaoViewConfig cfg)
    {
        ZonesListPanel.Children.Clear();
        var cards = cfg.DesktopZones.FileCards.Where(c => !c.IsOverflowAutoCard).ToList();
        if (cards.Count == 0)
        {
            ZonesListPanel.Children.Add(new TextBlock
            {
                Text = "暂无自定义收纳卡",
                FontSize = 12,
                Foreground = TextMuted,
                Margin = new Thickness(2, 4, 2, 4)
            });
            return;
        }

        foreach (var fc in cards)
        {
            var item = fc;
            var row = new Border
            {
                Background = RowBg,
                BorderBrush = RowBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 8, 10, 8),
                Margin = new Thickness(0, 0, 0, 6)
            };

            var dock = new DockPanel();
            var delBtn = new Button
            {
                Content = "解散",
                Style = (Style)FindResource("TaoDangerButtonStyle"),
                Padding = new Thickness(10, 3, 10, 3),
                FontSize = 11.5
            };
            delBtn.Click += (_, _) =>
            {
                if (item.FilePaths.Count == 0)
                {
                    _services.DesktopItems.RemoveFileCard(item.Id);
                }
                else
                {
                    TaoMotion.ArmOrExecute(delBtn, "再点解散（文件回桌面）", () => _services.DesktopItems.RemoveFileCard(item.Id));
                }
            };
            DockPanel.SetDock(delBtn, Dock.Right);
            dock.Children.Add(delBtn);

            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(new TextBlock { Text = item.Title, FontSize = 13, Foreground = TextPrimary });
            info.Children.Add(new TextBlock { Text = $"共 {item.FilePaths.Count} 个项目", FontSize = 11, Foreground = TextMuted });
            dock.Children.Add(info);

            row.Child = dock;
            ZonesListPanel.Children.Add(row);
        }
    }

    private void RefreshDiagnostics() => RenderDiagnostics(_services.Shell.GetStatus());

    private void RenderDiagnostics(AppRuntimeStatus st)
    {
        AboutVersionText.Text = $"版本 {st.Version}";
        DiagnosticsMemorySummaryText.Text = $"内存 {st.WorkingSetMb:F1} MB";
        var sb = new StringBuilder();
        sb.AppendLine($"内存占用      : {st.WorkingSetMb:F1} MB");
        sb.AppendLine($"顶部工作区    : {(st.IsAppBarRegistered ? "已预留" : "未预留")}");
        sb.AppendLine($"原生任务栏    : {(st.IsNativeTaskbarHidden ? "已隐藏" : "显示中")}");
        sb.AppendLine($"原生桌面图标  : {(st.IsNativeDesktopIconsHidden ? "已隐藏" : "显示中")}");
        sb.AppendLine($"桌面附着状态  : {(st.IsWorkerWAttached ? "正常" : st.WorkerWMode)}");
        sb.AppendLine($"动态壁纸      : {(st.IsWallpaperRunning ? "运行中" : "已关闭")}");
        sb.AppendLine($"显示器 ({st.Displays.Count} 台):");
        foreach (var d in st.Displays)
        {
            sb.AppendLine($"  • {d.DeviceName} {(d.IsPrimary ? "[主屏]" : "")} — {d.BoundsPx.Width:0}×{d.BoundsPx.Height:0} px @ {d.DpiScaleX * 100:0}% DPI");
        }
        DiagnosticsTextBlock.Text = sb.ToString().TrimEnd();
    }

    private void ToggleDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        _isDiagnosticsExpanded = !_isDiagnosticsExpanded;
        DiagnosticsDetailsHost.Visibility = _isDiagnosticsExpanded ? Visibility.Visible : Visibility.Collapsed;
        DiagnosticsToggleText.Text = _isDiagnosticsExpanded ? "收起详情" : "展开详情";
        DiagnosticsToggleIcon.IconName = _isDiagnosticsExpanded ? "ChevronUp" : "ChevronDown";
    }

    private void AuthorGitHub_Click(object sender, RoutedEventArgs e) => OpenExternalHttpsUrl(AppVersionInfo.AuthorGitHubUrl);
    private void AuthorX_Click(object sender, RoutedEventArgs e) => OpenExternalHttpsUrl(AppVersionInfo.AuthorXUrl);
    private void AuthorWebsite_Click(object sender, RoutedEventArgs e) => OpenExternalHttpsUrl(AppVersionInfo.AuthorWebsiteUrl);

    private static void OpenExternalHttpsUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch { }
    }

    // ==================== EVENT HANDLERS ====================

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void MinimizeBtn_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void CloseBtn_Click(object sender, RoutedEventArgs e) => Close();

    private void NavRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton rb && rb.Tag is string tag && Enum.TryParse<SettingsTab>(tag, out var tab))
        {
            SelectTab(tab);
        }
    }

    private void ChkAutoStart_Click(object sender, RoutedEventArgs e)
    {
        if (_isBinding) return;
        bool enable = ChkAutoStart.IsChecked == true;
        if (!_services.Shell.SetAutoStart(enable))
        {
            bool prev = _isBinding;
            _isBinding = true;
            ChkAutoStart.IsChecked = !enable;
            _isBinding = prev;
            TaoMotion.ShakeHorizontal(ChkAutoStart);
            ChkAutoStart.ToolTip = "写入系统开机启动项失败，请检查系统安全软件或权限设置";
        }
        else
        {
            ChkAutoStart.ToolTip = null;
        }
    }

    private void ChkHideNativeTaskbar_Click(object sender, RoutedEventArgs e)
    {
        if (_isBinding) return;
        _services.Shell.ToggleModule("taskbar");
    }

    private void SaveGeneral_Click(object sender, RoutedEventArgs e)
    {
        if (_isBinding) return;
        _services.Config.Update(c =>
        {
            c.General.PauseOnFullscreen = ChkPauseFullscreen.IsChecked == true;
            c.General.CleanRecycleBinOnDiskClean = ChkCleanRecycleBin.IsChecked == true;
        });
    }

    private void SldGeneral_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isBinding || !IsLoaded) return;
        double op = Math.Round(SldGlassOpacity.Value, 2);
        LblGlassOpacity.Text = $"{op * 100:0}%";
        _services.Config.Update(c => c.General.GlassOpacity = op);
    }

    private void CmbAppTheme_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isBinding || !IsLoaded) return;
        if (CmbAppTheme.SelectedItem is ComboBoxItem item && item.Tag is string rawTheme)
        {
            string themeKey = ThemeManager.NormalizeThemeKey(rawTheme);
            _services.Config.Update(c => c.General.Theme = themeKey);
        }
    }

    private void CmbIconStyle_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isBinding || !IsLoaded) return;
        if (CmbIconStyle.SelectedItem is ComboBoxItem item && item.Tag is string rawStyle)
        {
            string styleKey = IconRenderStyles.Normalize(rawStyle);
            UpdateIconStyleHint(styleKey);
            _services.Config.Update(c => c.General.IconStyle = styleKey);
        }
    }

    private void UpdateIconStyleHint(string iconStyle)
    {
        if (_services.IconPacks.ActivePack is { } activePack && _services.IconPacks.HasPackFallbackFrameOverride)
        {
            if (IconCompositor.HasCustomFallbackFrame)
            {
                LblIconStyleHint.Text = $"当前已启用「{activePack.Manifest.Name}」，未覆盖图标自动套用图标包专属底框以保持视觉统一";
                return;
            }
            if (string.Equals(_services.IconPacks.EffectiveIconStyle, IconRenderStyles.DarkObsidian, StringComparison.Ordinal))
            {
                LblIconStyleHint.Text = $"当前已启用「{activePack.Manifest.Name}」，未覆盖图标自动套用同款黑曜石圆角底座以保持视觉统一";
                return;
            }
            LblIconStyleHint.Text = $"当前已启用「{activePack.Manifest.Name}」，未覆盖图标自动套用统一玻璃底座以保持视觉统一";
            return;
        }

        LblIconStyleHint.Text = IconRenderStyles.Normalize(iconStyle) switch
        {
            IconRenderStyles.DarkObsidian => "深色黑曜石：为所有原生与第三方应用统一黑曜石圆角底座与品牌微光，免重启实时生效",
            IconRenderStyles.NativeBare => "极简无底板：移除方框底座，保留大尺寸清晰剪影与柔和投影",
            _ => "液态玻璃：经典中性磨砂折光底座，统一所有桌面与 Dock 图标"
        };
    }

    private void ApplyThemeVisuals(TaoViewConfig cfg)
    {
        string themeKey = ThemeManager.NormalizeThemeKey(cfg.General.Theme);
        bool isLiquid = string.Equals(themeKey, ThemeManager.LiquidGlassId, StringComparison.Ordinal);

        CornerRadius rootRadius = isLiquid ? new CornerRadius(24) : new CornerRadius(12);
        SettingsRootBorder.CornerRadius = rootRadius;
        ModalNoiseLayer.CornerRadius = rootRadius;
        SettingsSidebarBorder.CornerRadius = isLiquid ? new CornerRadius(24, 0, 0, 24) : new CornerRadius(12, 0, 0, 12);

        SettingsRootBorder.Background = FrostedNoiseHelper.GetL3ModalSurfaceBrush(isLiquid, cfg.General.GlassOpacity);
        SettingsRootBorder.BorderBrush = isLiquid
            ? FrostedNoiseHelper.GetL1RimBrush(true)
            : FreezeBrush(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF));
        SettingsSidebarBorder.Background = FrostedNoiseHelper.GetL3SidebarSurfaceBrush(isLiquid);
        SettingsSidebarBorder.BorderBrush = isLiquid
            ? FreezeBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF))
            : FreezeBrush(Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF));
        SettingsGlisseRim.Visibility = isLiquid ? Visibility.Visible : Visibility.Collapsed;
        ModalNoiseLayer.Opacity = isLiquid ? 0.18 : 1.0;
        LblAppThemeHint.Text = isLiquid
            ? "Glissé 液态玻璃：通透折光材质、对角方向高光与微距色散边缘"
            : "MagicTheme：经典中性深炭磨砂玻璃与单点流光高亮";
    }

    private void CmbOrbPalette_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isBinding || !IsLoaded) return;
        if (CmbOrbPalette.SelectedItem is ComboBoxItem item && item.Tag is string palette)
        {
            ApplyPaletteSelection(palette);
        }
    }

    private void AboutFluidOrb_Click(object sender, MouseButtonEventArgs e)
    {
        var cur = _services.Config.Current.Wallpaper;
        var action = WidgetsWindow.ResolveFluidOrbWallpaperAction(cur.Enabled, cur.CustomMediaPath);
        if (action != WidgetsWindow.FluidOrbClickAction.ApplyDirectly)
        {
            string msg = action == WidgetsWindow.FluidOrbClickAction.PromptEnableWallpaper
                ? "当前动态壁纸尚未启用，是否启用 Orbit Wave 动态壁纸？"
                : "当前正在使用自定义静态/视频壁纸，是否切换回 Orbit Wave 动态壁纸？";
            if (MessageBox.Show(msg, "启用动态壁纸", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;
        }

        var (palKey, spec, _) = AboutFluidOrb.RandomizePalette();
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

    private void ApplyPaletteSelection(string palette)
    {
        if (string.Equals(palette, "random", StringComparison.OrdinalIgnoreCase))
        {
            var (palKey, spec, _) = AboutFluidOrb.RandomizePalette();
            _services.Config.Update(c =>
            {
                c.General.FluidOrbPalette = palKey;
                c.General.CustomPaletteSpec = spec;
                c.Wallpaper.Palette = palKey;
            });
            return;
        }

        AboutFluidOrb.CustomPaletteSpec = null;
        AboutFluidOrb.Palette = palette;
        _services.Config.Update(c =>
        {
            c.General.FluidOrbPalette = palette;
            c.General.CustomPaletteSpec = null;
            c.Wallpaper.Palette = palette;
        });
    }

    private void ReattachLayers_Click(object sender, RoutedEventArgs e)
    {
        _services.Shell.ReattachDesktopLayers();
        if (sender is Button btn) TaoMotion.FlashButtonFeedback(btn, "已刷新 ✓");
    }

    private void ResetLayout_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn)
        {
            TaoMotion.ArmOrExecute(btn, "再点重置布局", () =>
            {
                _services.Shell.ResetDesktopLayoutToDefault();
                TaoMotion.FlashButtonFeedback(btn, "已重置 ✓");
            });
        }
        else
        {
            _services.Shell.ResetDesktopLayoutToDefault();
        }
    }

    private void ResetDefaults_Click(object sender, RoutedEventArgs e)
    {
        TaoMotion.ArmOrExecute(BtnResetDefaults, "再点恢复默认", () =>
        {
            _services.Config.ResetToDefaults();
            _services.Hotkeys.ResetDefaults();
            TaoMotion.FlashButtonFeedback(BtnResetDefaults, "已恢复 ✓");
        });
    }

    private void SafeExitButton_Click(object sender, RoutedEventArgs e)
    {
        TaoMotion.ArmOrExecute(SidebarSafeExitBtn, "再点确认退出", () => _services.Shell.SafeExitAndRestore());
    }

    // TopBar
    private void SaveTopBar_Click(object sender, RoutedEventArgs e)
    {
        if (_isBinding) return;
        _services.Config.Update(c =>
        {
            c.TopBar.Enabled = ChkTopBarEnabled.IsChecked == true;
            c.TopBar.ReserveWorkArea = ChkTopBarReserve.IsChecked == true;
            c.TopBar.ShowActiveWindow = ChkTbActiveWin.IsChecked == true;
            c.TopBar.ShowClock = ChkTbClock.IsChecked == true;
            c.TopBar.Clock24Hour = ChkTb24Hour.IsChecked == true;
            c.TopBar.ClockShowSeconds = ChkTbSeconds.IsChecked == true;
            c.TopBar.ShowSystemStats = ChkTbStats.IsChecked == true;
            c.TopBar.ShowAiQuota = ChkTbAiQuota.IsChecked == true;
            c.TopBar.ShowNetwork = ChkTbNetwork.IsChecked == true;
            c.TopBar.ShowBluetooth = ChkTbBluetooth.IsChecked == true;
            c.TopBar.ShowVolume = ChkTbVolume.IsChecked == true;
            c.TopBar.ShowImeIndicator = ChkTbIme.IsChecked == true;
            c.TopBar.ShowQuickPanel = ChkTbQuickPanel.IsChecked == true;
            c.TopBar.ShowNotifications = ChkTbNotifications.IsChecked == true;
        });
    }

    private void ApplyBrandText_Click(object sender, RoutedEventArgs e)
    {
        CommitBrandText(flashButton: true);
    }

    private void TxtBrandText_AutoSave(object sender, KeyboardFocusChangedEventArgs e) => CommitBrandText(flashButton: false);

    private void TxtBrandText_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            CommitBrandText(flashButton: true);
            Keyboard.ClearFocus();
        }
    }

    private void CommitBrandText(bool flashButton)
    {
        if (_isBinding) return;
        string text = string.IsNullOrWhiteSpace(TxtBrandText.Text) ? "TAOVIEW" : TxtBrandText.Text.Trim().ToUpperInvariant();
        TxtBrandText.Text = text;
        if (!string.Equals(_services.Config.Current.TopBar.BrandText, text, StringComparison.Ordinal))
        {
            try
            {
                _services.Config.Update(c => c.TopBar.BrandText = text);
            }
            catch
            {
                TaoMotion.ShakeHorizontal(TxtBrandText);
                TaoMotion.FlashButtonFeedback(BtnApplyBrandText, "保存失败");
                return;
            }
        }
        if (flashButton) TaoMotion.FlashButtonFeedback(BtnApplyBrandText, "已保存 ✓");
    }

    private void SldTopBar_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isBinding || !IsLoaded) return;
        int h = (int)Math.Round(SldTopBarHeight.Value);
        LblTopBarHeight.Text = $"{h} px";
        _services.Config.Update(c => c.TopBar.Height = h);
    }

    // Dock
    private void SaveDock_Click(object sender, RoutedEventArgs e)
    {
        if (_isBinding) return;
        _services.Config.Update(c =>
        {
            c.Dock.Enabled = ChkDockEnabled.IsChecked == true;
            c.Dock.ShowStartButton = ChkDockStartBtn.IsChecked == true;
            c.Dock.ShowTrayButton = ChkDockTrayBtn.IsChecked == true;
            c.Dock.EnableMagnification = ChkDockMag.IsChecked == true;
            c.Dock.ShowRunningIndicator = ChkDockRunningDot.IsChecked == true;
            c.Dock.ShowSystemShortcuts = ChkDockSysShortcuts.IsChecked == true;
        });
    }

    private void SldDock_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isBinding || !IsLoaded) return;
        int sz = (int)Math.Round(SldDockIconSize.Value);
        double mag = Math.Round(SldDockMagScale.Value, 2);
        int bm = (int)Math.Round(SldDockBottomMargin.Value);
        LblDockIconSize.Text = $"{sz} px";
        LblDockMagScale.Text = $"{mag:0.00}x";
        LblDockBottomMargin.Text = $"{bm} px";
        _services.Config.Update(c =>
        {
            c.Dock.IconSize = sz;
            c.Dock.MagnificationScale = mag;
            c.Dock.BottomMargin = bm;
        });
    }

    private void CmbDockAutoHide_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isBinding || !IsLoaded) return;
        if (CmbDockAutoHide.SelectedItem is ComboBoxItem item && item.Tag is string tag &&
            Enum.TryParse<DockAutoHideMode>(tag, out var mode))
        {
            _services.Config.Update(c => c.Dock.AutoHideMode = mode);
        }
    }

    private void AddPinnedApp_Click(object sender, RoutedEventArgs e)
    {
        var picked = _services.Windows.PickApplicationExecutable();
        if (picked != null) _services.Config.Update(c => c.Dock.PinnedApps.Add(picked));
    }

    // Widgets
    private void SaveWidgets_Click(object sender, RoutedEventArgs e)
    {
        if (_isBinding) return;
        _services.Config.Update(c =>
        {
            c.Widgets.Enabled = ChkWidgetsEnabled.IsChecked == true;
            c.Widgets.Locked = ChkWidgetsLocked.IsChecked == true;
        });
    }

    private void ApplyWeatherCity_Click(object sender, RoutedEventArgs e) => CommitWeatherCity(flashButton: true);

    private void TxtWeatherCity_TextChanged(object sender, TextChangedEventArgs e) => UpdateWeatherCityWatermark();

    private void UpdateWeatherCityWatermark()
    {
        if (TxtWeatherCityWatermark != null)
        {
            TxtWeatherCityWatermark.Visibility = string.IsNullOrWhiteSpace(TxtWeatherCity.Text) ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void TxtWeatherCity_AutoSave(object sender, KeyboardFocusChangedEventArgs e) => CommitWeatherCity(flashButton: false);

    private void TxtWeatherCity_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            CommitWeatherCity(flashButton: true);
            Keyboard.ClearFocus();
        }
    }

    private void CommitWeatherCity(bool flashButton)
    {
        if (_isBinding) return;
        string normalized = TaoMotion.NormalizeWeatherCityForConfig(TxtWeatherCity.Text);
        string display = TaoMotion.ToWeatherCityDisplayText(normalized);
        if (!string.Equals(TxtWeatherCity.Text, display, StringComparison.Ordinal))
            TxtWeatherCity.Text = display;
        UpdateWeatherCityWatermark();
        if (!string.Equals(_services.Config.Current.Widgets.WeatherCity, normalized, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                _services.Config.Update(c => c.Widgets.WeatherCity = normalized);
            }
            catch
            {
                TaoMotion.ShakeHorizontal(TxtWeatherCity);
                TaoMotion.FlashButtonFeedback(BtnSaveWeatherCity, "保存失败");
                return;
            }
        }
        if (flashButton) TaoMotion.FlashButtonFeedback(BtnSaveWeatherCity, "已保存 ✓");
    }

    // ==================== QUICKNOTES GITHUB SYNC ====================

    private void UpdateNotesTokenStatusLabel()
    {
        if (_services.Notes.HasTokenConfigured)
        {
            string preview = _services.Notes.GetMaskedTokenPreview();
            LblNotesTokenStatus.Text = string.IsNullOrWhiteSpace(preview)
                ? "已加密保存"
                : $"已加密保存（{preview}）";
            LblNotesTokenStatus.Foreground = MintTextBrush;
        }
        else
        {
            LblNotesTokenStatus.Text = "未配置密钥";
            LblNotesTokenStatus.Foreground = TextMuted;
        }
    }

    private void UpdateNotesCustomProxyVisibility()
    {
        string selectedTag = (CmbNotesSyncRoute.SelectedItem as ComboBoxItem)?.Tag as string ?? GitHubRouteIds.Auto;
        bool show = string.Equals(selectedTag, GitHubRouteIds.CustomProxy, StringComparison.OrdinalIgnoreCase)
                    || !string.IsNullOrWhiteSpace(_services.Config.Current.NotesSync.CustomProxyBaseUrl);
        PanelNotesCustomProxy.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SaveNotesSyncToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_isBinding) return;
        bool enabled = ChkNotesSyncEnabled.IsChecked == true;
        bool autoSync = ChkNotesAutoSync.IsChecked == true;
        try
        {
            _services.Config.Update(c =>
            {
                c.NotesSync.Enabled = enabled;
                c.NotesSync.AutoSyncOnEdit = autoSync;
            });
            SyncConditionalPanels(_services.Config.Current);
        }
        catch
        {
            bool prev = _isBinding;
            _isBinding = true;
            ChkNotesSyncEnabled.IsChecked = _services.Config.Current.NotesSync.Enabled;
            ChkNotesAutoSync.IsChecked = _services.Config.Current.NotesSync.AutoSyncOnEdit;
            _isBinding = prev;
            ShowNotesSyncMessage("保存同步开关失败，请检查配置文件写入权限", isSuccess: false, isWarning: true);
        }
    }

    private void SaveNotesSyncConfig_Click(object sender, RoutedEventArgs e)
    {
        bool isExplicitProxyConfirm = ReferenceEquals(sender, BtnSaveNotesProxy);
        TryCommitNotesSyncConfig(sender as Button, showSuccessBanner: true, allowActivateCustomProxy: isExplicitProxyConfirm);
    }

    private bool TryCommitNotesSyncConfig(Button? feedbackButton, bool showSuccessBanner, bool allowActivateCustomProxy)
    {
        string repo = TxtNotesRepo.Text.Trim();
        string branch = string.IsNullOrWhiteSpace(TxtNotesBranch.Text) ? "main" : TxtNotesBranch.Text.Trim();
        string filePath = string.IsNullOrWhiteSpace(TxtNotesFilePath.Text) ? "taoview-notes.json" : TxtNotesFilePath.Text.Trim();
        string route = (CmbNotesSyncRoute.SelectedItem as ComboBoxItem)?.Tag as string ?? GitHubRouteIds.Auto;
        string rawProxy = TxtNotesCustomProxy.Text.Trim();

        // Single-source-of-truth repo validation (GPT N02: supports owner/repo, full GitHub URL, and .git suffix)
        if (!string.IsNullOrEmpty(repo) && !GitHubNotesSyncService.TryParseRepo(repo, out _, out _))
        {
            TaoMotion.ShakeHorizontal(TxtNotesRepo);
            ShowNotesSyncMessage("仓库格式无效，请输入 owner/repo 或 GitHub 仓库地址", isSuccess: false, isWarning: true);
            return false;
        }

        // Single-source-of-truth custom proxy validation (GPT N05: blocks private IPv4/loopback/non-HTTPS uniformly)
        var cur = _services.Config.Current.NotesSync;
        bool isCustomRoute = string.Equals(route, GitHubRouteIds.CustomProxy, StringComparison.OrdinalIgnoreCase);
        string customProxy = string.Empty;
        string? proxyHostForNotice = null;
        if (!string.IsNullOrEmpty(rawProxy))
        {
            if (!GitHubNotesSyncService.TryNormalizeCustomBaseUrl(rawProxy, out customProxy))
            {
                TaoMotion.ShakeHorizontal(TxtNotesCustomProxy);
                ShowNotesSyncMessage("镜像地址必须为公网可信 HTTPS 地址，禁止本机或内网地址", isSuccess: false, isWarning: true);
                return false;
            }
            if (Uri.TryCreate(customProxy, UriKind.Absolute, out var normUri))
                proxyHostForNotice = normUri.Host;
        }
        else if (isCustomRoute)
        {
            TaoMotion.ShakeHorizontal(TxtNotesCustomProxy);
            ShowNotesSyncMessage("选择自定义镜像地址时，请填写有效的 HTTPS 镜像地址", isSuccess: false, isWarning: true);
            return false;
        }

        // Security gate (R02): activating custom-proxy route or changing custom proxy host requires explicit "确认镜像" button click
        bool customProxyChanged = !string.Equals(cur.CustomProxyBaseUrl ?? string.Empty, customProxy, StringComparison.Ordinal);
        bool activatingCustomRoute = isCustomRoute && !string.Equals(cur.PreferredRoute, GitHubRouteIds.CustomProxy, StringComparison.OrdinalIgnoreCase);
        if ((customProxyChanged || activatingCustomRoute) && !allowActivateCustomProxy)
        {
            TaoMotion.ShakeHorizontal(TxtNotesCustomProxy);
            ShowNotesSyncMessage("涉及自定义镜像变更或启用，请核对地址后点击“确认镜像”", isSuccess: false, isWarning: true);
            return false;
        }

        if (string.IsNullOrWhiteSpace(TxtNotesBranch.Text)) TxtNotesBranch.Text = branch;
        if (string.IsNullOrWhiteSpace(TxtNotesFilePath.Text)) TxtNotesFilePath.Text = filePath;
        if (!string.Equals(TxtNotesCustomProxy.Text, customProxy, StringComparison.Ordinal))
            TxtNotesCustomProxy.Text = customProxy;

        bool changed = cur.Enabled != (ChkNotesSyncEnabled.IsChecked == true)
            || cur.AutoSyncOnEdit != (ChkNotesAutoSync.IsChecked == true)
            || !string.Equals(cur.Repository, repo, StringComparison.Ordinal)
            || !string.Equals(cur.Branch, branch, StringComparison.Ordinal)
            || !string.Equals(cur.FilePath, filePath, StringComparison.Ordinal)
            || !string.Equals(cur.PreferredRoute, route, StringComparison.OrdinalIgnoreCase)
            || customProxyChanged;

        if (!changed)
        {
            if (feedbackButton != null) TaoMotion.FlashButtonFeedback(feedbackButton, "已是最新 ✓");
            return true;
        }

        try
        {
            _services.Config.Update(c =>
            {
                c.NotesSync.Enabled = ChkNotesSyncEnabled.IsChecked == true;
                c.NotesSync.AutoSyncOnEdit = ChkNotesAutoSync.IsChecked == true;
                c.NotesSync.Repository = repo;
                c.NotesSync.Branch = branch;
                c.NotesSync.FilePath = filePath;
                c.NotesSync.PreferredRoute = route;
                c.NotesSync.CustomProxyBaseUrl = customProxy;
            });
            if (feedbackButton != null) TaoMotion.FlashButtonFeedback(feedbackButton, "已保存 ✓");
            if (showSuccessBanner)
            {
                string confirmMsg = proxyHostForNotice != null && isCustomRoute
                    ? $"已确认并启用自定义镜像（主机：{proxyHostForNotice}）"
                    : "已保存 GitHub 仓库与同步通道配置";
                ShowNotesSyncMessage(confirmMsg, isSuccess: true, isWarning: false);
            }
            return true;
        }
        catch
        {
            ShowNotesSyncMessage("写入配置文件失败，原有配置未变更", isSuccess: false, isWarning: true);
            return false;
        }
    }

    private void CmbNotesSyncRoute_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isBinding || !IsLoaded) return;
        UpdateNotesCustomProxyVisibility();
        string route = (CmbNotesSyncRoute.SelectedItem as ComboBoxItem)?.Tag as string ?? GitHubRouteIds.Auto;
        if (string.Equals(route, GitHubRouteIds.CustomProxy, StringComparison.OrdinalIgnoreCase))
        {
            // Security (R02): never auto-activate custom proxy host without explicit user save confirmation
            ShowNotesSyncMessage("请核对下方可信 HTTPS 镜像地址后，点击“确认镜像”使其生效", isSuccess: false, isWarning: false);
            return;
        }
        if (!string.Equals(_services.Config.Current.NotesSync.PreferredRoute, route, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                _services.Config.Update(c => c.NotesSync.PreferredRoute = route);
            }
            catch
            {
                ShowNotesSyncMessage("保存同步通道失败，请稍后重试", isSuccess: false, isWarning: true);
            }
        }
    }

    private void SaveNotesToken_Click(object sender, RoutedEventArgs e)
    {
        string raw = PwdNotesToken.Password.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            TaoMotion.ShakeHorizontal(PwdNotesToken);
            ShowNotesSyncMessage("请先输入访问密钥", isSuccess: false, isWarning: true);
            return;
        }

        try
        {
            // Single-pass DPAPI encrypt inside NotesService.SaveToken (R05: throws InvalidOperationException on failure without touching existing ciphertext)
            _services.Notes.SaveToken(raw);
            PwdNotesToken.Clear();
            UpdateNotesTokenStatusLabel();
            TaoMotion.FlashButtonFeedback(BtnSaveNotesToken, "已保存 ✓");
            ShowNotesSyncMessage("密钥已加密保存", isSuccess: true, isWarning: false);
        }
        catch (InvalidOperationException)
        {
            TaoMotion.ShakeHorizontal(PwdNotesToken);
            ShowNotesSyncMessage("系统凭据加密失败，原有密钥已保留，请稍后重试", isSuccess: false, isWarning: true);
        }
        catch
        {
            ShowNotesSyncMessage("保存密钥失败，原有密钥已保留，请检查配置文件权限后重试", isSuccess: false, isWarning: true);
        }
    }

    private void ClearNotesToken_Click(object sender, RoutedEventArgs e)
    {
        if (!_services.Notes.HasTokenConfigured)
        {
            PwdNotesToken.Clear();
            return;
        }
        TaoMotion.ArmOrExecute(BtnClearNotesToken, "再点清除", () =>
        {
            PwdNotesToken.Clear();
            _services.Notes.ClearToken();
            UpdateNotesTokenStatusLabel();
            ShowNotesSyncMessage("密钥已清除", isSuccess: false, isWarning: false);
        });
    }

    private void NotesOpenCreateRepo_Click(object sender, RoutedEventArgs e) => _services.Notes.OpenCreateRepoPage();
    private void NotesOpenCreateToken_Click(object sender, RoutedEventArgs e) => _services.Notes.OpenCreateTokenPage();

    private bool EnsureNoUnconfirmedProxyDraft()
    {
        string draftProxy = TxtNotesCustomProxy.Text.Trim();
        string activeProxy = _services.Config.Current.NotesSync.CustomProxyBaseUrl ?? string.Empty;
        string selectedRoute = (CmbNotesSyncRoute.SelectedItem as ComboBoxItem)?.Tag as string ?? GitHubRouteIds.Auto;
        bool unconfirmedCustomRoute = string.Equals(selectedRoute, GitHubRouteIds.CustomProxy, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(_services.Config.Current.NotesSync.PreferredRoute, GitHubRouteIds.CustomProxy, StringComparison.OrdinalIgnoreCase);

        if (unconfirmedCustomRoute || !string.Equals(draftProxy, activeProxy, StringComparison.Ordinal))
        {
            TaoMotion.ShakeHorizontal(TxtNotesCustomProxy);
            ShowNotesSyncMessage("自定义镜像通道尚未确认，请先点击“确认镜像”保存后再连接", isSuccess: false, isWarning: true);
            return false;
        }
        return TryCommitNotesSyncConfig(feedbackButton: null, showSuccessBanner: false, allowActivateCustomProxy: false);
    }

    private async void NotesTestAndProbe_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureNoUnconfirmedProxyDraft()) return;
        BtnNotesTestProbe.IsEnabled = false;
        BtnNotesSyncNow.IsEnabled = false;
        ShowNotesSyncMessage("正在测速连接…", isSuccess: false, isWarning: false);
        try
        {
            var res = await _services.Notes.TestConnectionAndProbeAsync();
            string routeInfo = !string.IsNullOrWhiteSpace(res.RouteDisplayName)
                ? $" · {res.RouteDisplayName}{(res.LatencyMs > 0 ? $" {res.LatencyMs}ms" : "")}"
                : string.Empty;
            ShowNotesSyncMessage($"{res.Message}{routeInfo}", isSuccess: res.Succeeded, isWarning: !res.Succeeded);
            RenderNotesSyncState(_services.Notes.SyncState);
        }
        finally
        {
            BtnNotesTestProbe.IsEnabled = true;
            BtnNotesSyncNow.IsEnabled = true;
        }
    }

    private async void NotesSyncNow_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureNoUnconfirmedProxyDraft()) return;
        TaoMotion.SpinOnce(NotesSyncSpinIcon);
        BtnNotesTestProbe.IsEnabled = false;
        BtnNotesSyncNow.IsEnabled = false;
        ShowNotesSyncMessage("正在同步…", isSuccess: false, isWarning: false);
        try
        {
            var res = await _services.Notes.SyncNowAsync();
            string routeInfo = !string.IsNullOrWhiteSpace(res.RouteDisplayName)
                ? $" · 通道：{res.RouteDisplayName}{(res.LatencyMs > 0 ? $" ({res.LatencyMs}ms)" : "")}"
                : string.Empty;
            ShowNotesSyncMessage($"{res.Message}{routeInfo}", isSuccess: res.Succeeded, isWarning: !res.Succeeded);
            RenderNotesSyncState(_services.Notes.SyncState);
        }
        finally
        {
            BtnNotesTestProbe.IsEnabled = true;
            BtnNotesSyncNow.IsEnabled = true;
        }
    }

    private void ShowNotesSyncMessage(string message, bool isSuccess, bool isWarning)
    {
        NotesSyncStatusBanner.Visibility = Visibility.Visible;
        TxtNotesSyncStatus.Text = message;
        if (isWarning)
        {
            NotesSyncStatusBanner.Background = AmberBadgeBg;
            NotesSyncStatusBanner.BorderBrush = AmberBannerBorder;
            TxtNotesSyncStatus.Foreground = AmberTextBrush;
        }
        else if (isSuccess)
        {
            NotesSyncStatusBanner.Background = MintBadgeBg;
            NotesSyncStatusBanner.BorderBrush = FreezeBrush(Color.FromArgb(0x66, 0x3A, 0xD2, 0x9F));
            TxtNotesSyncStatus.Foreground = MintTextBrush;
        }
        else
        {
            NotesSyncStatusBanner.Background = InfoBannerBg;
            NotesSyncStatusBanner.BorderBrush = InfoBannerBorder;
            TxtNotesSyncStatus.Foreground = TextPrimary;
        }
    }

    private void RenderNotesSyncState(NotesSyncState state)
    {
        UpdateNotesTokenStatusLabel();

        if (state.IsSyncing)
        {
            ShowNotesSyncMessage("正在同步 GitHub 私有仓库…", isSuccess: false, isWarning: false);
        }
        else if (!string.IsNullOrWhiteSpace(state.StatusMessage))
        {
            string timePart = state.LastSyncUtc.HasValue ? $" · {state.LastSyncUtc.Value.ToLocalTime():HH:mm:ss}" : "";
            string routePart = !string.IsNullOrWhiteSpace(state.ActiveRouteName)
                ? $" · {state.ActiveRouteName}{(state.LastLatencyMs > 0 ? $" ({state.LastLatencyMs}ms)" : "")}"
                : "";
            ShowNotesSyncMessage($"{state.StatusMessage}{routePart}{timePart}", isSuccess: state.LastSucceeded, isWarning: !state.LastSucceeded);
        }

        NotesRouteProbesPanel.Children.Clear();
        if (state.LastProbes == null || state.LastProbes.Count == 0) return;

        NotesRouteProbesPanel.Children.Add(new TextBlock
        {
            Text = "各通道实时测速结果（按延迟自动择优）",
            FontSize = 11,
            Foreground = TextMuted,
            Margin = new Thickness(2, 4, 0, 6)
        });

        foreach (var probe in state.LastProbes)
        {
            var row = new Border
            {
                Background = probe.IsSelected ? FreezeBrush(Color.FromArgb(0x1C, 0x3D, 0x7F, 0xFF)) : RowBg,
                BorderBrush = probe.IsSelected ? InfoBannerBorder : RowBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(0, 0, 0, 5)
            };

            var dock = new DockPanel();

            var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            if (probe.IsSelected)
            {
                right.Children.Add(new Border
                {
                    Background = InfoBannerBg,
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(7, 1.5, 7, 1.5),
                    Margin = new Thickness(0, 0, 8, 0),
                    Child = new TextBlock { Text = "已选用", FontSize = 10, FontWeight = FontWeights.Medium, Foreground = AccentBlueBrush }
                });
            }
            right.Children.Add(new TextBlock
            {
                Text = probe.Available ? $"{probe.LatencyMs} ms" : "不可用",
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = probe.Available ? MintTextBrush : TextMuted,
                VerticalAlignment = VerticalAlignment.Center
            });
            DockPanel.SetDock(right, Dock.Right);
            dock.Children.Add(right);

            var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            left.Children.Add(new TextBlock { Text = probe.DisplayName, FontSize = 12, Foreground = TextPrimary });
            if (!string.IsNullOrWhiteSpace(probe.Detail))
            {
                left.Children.Add(new TextBlock { Text = probe.Detail, FontSize = 10.5, Foreground = TextMuted, TextTrimming = TextTrimming.CharacterEllipsis });
            }
            dock.Children.Add(left);

            row.Child = dock;
            NotesRouteProbesPanel.Children.Add(row);
        }
    }

    // Desktop Grid & FileCards
    private void SaveZones_Click(object sender, RoutedEventArgs e)
    {
        if (_isBinding) return;
        _services.Config.Update(c =>
        {
            c.DesktopZones.EnableDesktopZones = ChkZonesEnabled.IsChecked == true;
            c.DesktopZones.Locked = ChkZonesLocked.IsChecked == true;
        });
    }

    private void ChkHideNativeIcons_Click(object sender, RoutedEventArgs e)
    {
        if (_isBinding) return;
        _services.Shell.ToggleModule("nativeicons");
    }

    private void SldZoneIconSize_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isBinding || !IsLoaded) return;
        int sz = (int)Math.Round(SldZoneIconSize.Value);
        LblZoneIconSize.Text = $"{sz} px";
        _services.Config.Update(c => c.DesktopZones.IconSize = sz);
    }

    private void AddFileCard_Click(object sender, RoutedEventArgs e)
    {
        int n = _services.Config.Current.DesktopZones.FileCards.Count + 1;
        _services.DesktopItems.CreateFileCard($"收纳卡 {n}", 0, 20, Math.Min(30, (n - 1) * 9));
    }

    // Genie
    private void SaveGenie_Click(object sender, RoutedEventArgs e)
    {
        if (_isBinding) return;
        _services.Config.Update(c => c.Genie.EnableGenieAnimation = ChkGenieEnabled.IsChecked == true);
    }

    private void SldGenie_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isBinding || !IsLoaded) return;
        int minMs = (int)Math.Round(SldGenieMinMs.Value);
        int resMs = (int)Math.Round(SldGenieRestoreMs.Value);
        int rows = (int)Math.Round(SldGenieRows.Value);
        int cols = Math.Max(8, (int)Math.Round(rows * 0.67));
        LblGenieMinMs.Text = $"{minMs} ms";
        LblGenieRestoreMs.Text = $"{resMs} ms";
        LblGenieMesh.Text = $"{cols} × {rows}";
        _services.Config.Update(c =>
        {
            c.Genie.MinimizeDurationMs = minMs;
            c.Genie.RestoreDurationMs = resMs;
            c.Genie.MeshRows = rows;
            c.Genie.MeshColumns = cols;
        });
    }

    // Wallpaper
    private void ChkWallpaperEnabled_Click(object sender, RoutedEventArgs e)
    {
        if (_isBinding) return;
        _services.Shell.ToggleModule("wallpaper");
    }

    private void SaveWallpaper_Click(object sender, RoutedEventArgs e)
    {
        if (_isBinding) return;
        _services.Config.Update(c => c.Wallpaper.InteractiveMouse = ChkWpMouse.IsChecked == true);
    }

    private void CmbWallpaperPreset_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isBinding || !IsLoaded) return;
        if (CmbWallpaperPreset.SelectedItem is ComboBoxItem item && item.Tag is string preset)
        {
            string normalized = WallpaperPresets.Normalize(preset);
            _services.Config.Update(c =>
            {
                c.Wallpaper.PresetId = normalized;
                if (normalized != WallpaperPresets.Custom)
                {
                    c.Wallpaper.CustomMediaPath = null;
                }
            });
        }
    }

    private void CmbWallpaperPalette_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isBinding || !IsLoaded) return;
        if (CmbWallpaperPalette.SelectedItem is ComboBoxItem item && item.Tag is string palette)
        {
            if (string.Equals(palette, "random", StringComparison.OrdinalIgnoreCase))
            {
                var (palKey, spec, _) = AboutFluidOrb.RandomizePalette();
                _services.Config.Update(c =>
                {
                    if (c.Wallpaper.PresetId == WallpaperPresets.Custom)
                        c.Wallpaper.PresetId = WallpaperPresets.OrbitWave;
                    c.Wallpaper.Palette = palKey;
                    c.General.FluidOrbPalette = palKey;
                    c.General.CustomPaletteSpec = spec;
                });
                return;
            }

            AboutFluidOrb.CustomPaletteSpec = null;
            AboutFluidOrb.Palette = palette;
            _services.Config.Update(c =>
            {
                if (c.Wallpaper.PresetId == WallpaperPresets.Custom)
                    c.Wallpaper.PresetId = WallpaperPresets.OrbitWave;
                c.Wallpaper.Palette = palette;
                c.General.FluidOrbPalette = palette;
                c.General.CustomPaletteSpec = null;
            });
        }
    }

    private void SldWallpaper_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isBinding || !IsLoaded) return;
        double br = Math.Round(SldWpBrightness.Value, 2);
        double speed = Math.Round(SldWpSpeed.Value, 2);
        double scale = Math.Round(SldWpRenderScale.Value, 2);
        int fps = (int)Math.Round(SldWpFps.Value);
        LblWpBrightness.Text = $"{br * 100:0}%";
        LblWpSpeed.Text = $"{speed:0.0}x";
        LblWpRenderScale.Text = $"{scale:0.00}x";
        LblWpFps.Text = $"{fps} FPS";
        _services.Config.Update(c =>
        {
            c.Wallpaper.Brightness = br;
            c.Wallpaper.Speed = speed;
            c.Wallpaper.RenderScale = scale;
            c.Wallpaper.FpsLimit = fps;
        });
    }

    private void BuildParallaxAdjustmentPanel(TaoViewConfig cfg)
    {
        if (ParallaxAdjustHost == null) return;
        ParallaxAdjustHost.Children.Clear();
        if (cfg.Wallpaper.PresetId != WallpaperPresets.Parallax) return;
        string? id = cfg.Wallpaper.ParallaxWallpaperId;
        if (string.IsNullOrWhiteSpace(id)) return;
        var scene = _services.ParallaxWallpapers.LoadScene(id);
        if (scene == null || scene.Layers.Count == 0) return;

        var header = new TextBlock
        {
            Text = "图层调节（主体通常为中间层；缩放/位置即时生效）",
            FontSize = 11.5,
            Foreground = new SolidColorBrush(Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF)),
            Margin = new Thickness(0, 10, 0, 6)
        };
        ParallaxAdjustHost.Children.Add(header);

        // Column captions aligned exactly with the slider columns below.
        var captionRow = new Grid { Margin = new Thickness(0, 0, 0, 2) };
        captionRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) });
        captionRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        captionRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        captionRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        string[] captions = { "", "缩放比例", "水平位置", "垂直位置" };
        for (int c = 1; c <= 3; c++)
        {
            var cap = new TextBlock
            {
                Text = captions[c],
                FontSize = 10,
                Foreground = new SolidColorBrush(Color.FromArgb(0x73, 0xFF, 0xFF, 0xFF)),
                HorizontalAlignment = HorizontalAlignment.Center
            };
            Grid.SetColumn(cap, c);
            captionRow.Children.Add(cap);
        }
        ParallaxAdjustHost.Children.Add(captionRow);

        // Debounced persistence: slider drags stream many ticks; flush once the gesture settles.
        var flushTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(280) };
        var dirty = new HashSet<int>();
        flushTimer.Tick += (_, _) =>
        {
            flushTimer.Stop();
            foreach (int di in dirty)
            {
                var cur = scene.Layers[di];
                _services.ParallaxWallpapers.UpdateLayerAdjustment(id, di, cur.UserScale, cur.UserOffsetX, cur.UserOffsetY);
            }
            dirty.Clear();
        };
        void QueuePersist(int layerIndex)
        {
            dirty.Add(layerIndex);
            flushTimer.Stop();
            flushTimer.Start();
        }

        string wpId = id;
        for (int i = scene.Layers.Count - 1; i >= 0; i--)
        {
            var spec = scene.Layers[i];
            int li = i;
            string label = i == 0 ? "背景" : (i == scene.Layers.Count - 1 ? "前景" : (i == scene.Layers.Count - 2 ? "主体" : $"L{i + 1}"));
            var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var tag = new TextBlock
            {
                Text = label,
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF)),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(tag, 0);
            row.Children.Add(tag);

            Slider MakeSlider(double min, double max, double val, string tip, Action<double> apply)
            {
                var sl = new Slider
                {
                    Minimum = min, Maximum = max, Value = val,
                    Margin = new Thickness(6, 0, 6, 0),
                    ToolTip = tip,
                    VerticalAlignment = VerticalAlignment.Center
                };
                bool guard = false;
                sl.ValueChanged += (_, e) =>
                {
                    if (guard) return;
                    guard = true;
                    apply(sl.Value);
                    guard = false;
                };
                return sl;
            }

            var scaleSlider = MakeSlider(0.5, 2.0, spec.UserScale <= 0 ? 1.0 : spec.UserScale, "主体/图层尺寸比例（0.5x ~ 2.0x）", v => { scene.Layers[li].UserScale = v; QueuePersist(li); });
            Grid.SetColumn(scaleSlider, 1);
            row.Children.Add(scaleSlider);
            var xSlider = MakeSlider(-0.3, 0.3, spec.UserOffsetX, "水平位置（左负右正）", v => { scene.Layers[li].UserOffsetX = v; QueuePersist(li); });
            Grid.SetColumn(xSlider, 2);
            row.Children.Add(xSlider);
            var ySlider = MakeSlider(-0.3, 0.3, spec.UserOffsetY, "垂直位置（上负下正）", v => { scene.Layers[li].UserOffsetY = v; QueuePersist(li); });
            Grid.SetColumn(ySlider, 3);
            row.Children.Add(ySlider);
            ParallaxAdjustHost.Children.Add(row);
        }
    }

    private void RefreshParallaxGallery(TaoViewConfig cfg)
    {
        if (ParallaxGalleryHost == null) return;
        ParallaxGalleryHost.Children.Clear();
        var entries = _services.ParallaxWallpapers.Entries;
        bool any = !entries.IsDefaultOrEmpty;
        PanelParallaxLibrary.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        if (!any) return;

        LblParallaxCount.Text = $"{entries.Length} 张";
        BuildParallaxAdjustmentPanel(cfg);
        string activeId = cfg.Wallpaper.ParallaxWallpaperId ?? string.Empty;
        bool parallaxActive = cfg.Wallpaper.PresetId == WallpaperPresets.Parallax;

        foreach (var entry in entries)
        {
            bool isActive = parallaxActive && string.Equals(activeId, entry.Id, StringComparison.OrdinalIgnoreCase);
            var card = new Border
            {
                Width = 168,
                Margin = new Thickness(0, 0, 10, 10),
                CornerRadius = new CornerRadius(10),
                Background = new SolidColorBrush(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF)),
                BorderBrush = isActive
                    ? new SolidColorBrush(Color.FromArgb(0xCC, 0x59, 0xA4, 0xFF))
                    : new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)),
                BorderThickness = new Thickness(isActive ? 1.6 : 1),
                Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = entry.Prompt
            };
            var stack = new StackPanel();
            var thumbHost = new Border
            {
                Height = 94,
                CornerRadius = new CornerRadius(10, 10, 0, 0),
                ClipToBounds = true,
                Background = new SolidColorBrush(Color.FromArgb(0x30, 0x10, 0x10, 0x14))
            };
            if (!string.IsNullOrWhiteSpace(entry.PreviewImagePath) && System.IO.File.Exists(entry.PreviewImagePath))
            {
                try
                {
                    var bmp = new System.Windows.Media.Imaging.BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                    bmp.DecodePixelWidth = 336;
                    bmp.UriSource = new Uri(entry.PreviewImagePath, UriKind.Absolute);
                    bmp.EndInit();
                    bmp.Freeze();
                    thumbHost.Child = new System.Windows.Controls.Image
                    {
                        Source = bmp,
                        Stretch = System.Windows.Media.Stretch.UniformToFill
                    };
                }
                catch { }
            }
            stack.Children.Add(thumbHost);

            var metaRow = new DockPanel { Margin = new Thickness(10, 8, 10, 10) };
            var title = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(entry.Title) ? "视差壁纸" : entry.Title,
                FontSize = 11.5,
                Foreground = new SolidColorBrush(Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF)),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            var delBtn = new Button
            {
                Content = "删",
                FontSize = 10.5,
                Padding = new Thickness(7, 2, 7, 2),
                Margin = new Thickness(6, 0, 0, 0),
                Style = (Style)FindResource("TaoGlassButtonStyle"),
                ToolTip = "删除此壁纸"
            };
            string delId = entry.Id;
            delBtn.Click += (_, e) =>
            {
                e.Handled = true;
                _services.ParallaxWallpapers.Delete(delId);
                RefreshParallaxGallery(_services.Config.Current);
            };
            DockPanel.SetDock(delBtn, Dock.Right);
            metaRow.Children.Add(delBtn);
            metaRow.Children.Add(title);
            stack.Children.Add(metaRow);

            var sub = new TextBlock
            {
                Text = $"{entry.Width}×{entry.Height} · {entry.LayerCount} 层" + (isActive ? " · 使用中" : ""),
                FontSize = 10,
                Foreground = new SolidColorBrush(Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF)),
                Margin = new Thickness(8, 0, 8, 8)
            };
            stack.Children.Add(sub);

            card.Child = stack;
            string applyId = entry.Id;
            card.MouseLeftButtonUp += (_, e) =>
            {
                if (e.OriginalSource is System.Windows.Controls.Primitives.ButtonBase) return;
                _services.ParallaxWallpapers.Apply(applyId);
                RefreshParallaxGallery(_services.Config.Current);
            };
            ParallaxGalleryHost.Children.Add(card);
        }
    }

    private void PickWallpaperMedia_Click(object sender, RoutedEventArgs e)
    {
        string? file = _services.Shell.PickWallpaperMediaFile();
        if (!string.IsNullOrEmpty(file))
        {
            _services.Config.Update(c =>
            {
                c.Wallpaper.PresetId = WallpaperPresets.Custom;
                c.Wallpaper.CustomMediaPath = file;
            });
        }
    }

    private void UseWebGlFluid_Click(object sender, RoutedEventArgs e)
    {
        string targetPreset = (CmbWallpaperPreset.SelectedItem as ComboBoxItem)?.Tag as string ?? WallpaperPresets.OrbitWave;
        _services.Config.Update(c =>
        {
            c.Wallpaper.PresetId = WallpaperPresets.Normalize(targetPreset);
            c.Wallpaper.CustomMediaPath = null;
        });
    }

    private void RefreshStatus_Click(object sender, RoutedEventArgs e)
    {
        RefreshDiagnostics();
        if (sender is Button btn) TaoMotion.FlashButtonFeedback(btn, "已刷新 ✓");
    }

    private void OnUpdateStatusChanged(UpdateStatusSnapshot snap) => Dispatcher.BeginInvoke(() => RenderUpdateStatus(snap));

    private void RenderUpdateStatus(UpdateStatusSnapshot snap)
    {
        LblUpdateStatus.Text = string.IsNullOrWhiteSpace(snap.StatusMessage)
            ? $"当前版本 v{snap.CurrentVersion}"
            : snap.StatusMessage;

        switch (snap.State)
        {
            case UpdateCheckState.Checking:
                UpdateStatusBadge.Background = InfoBannerBg;
                UpdateStatusBadgeText.Foreground = AccentBlueBrush;
                UpdateStatusBadgeText.Text = "检查中";
                BtnCheckUpdates.IsEnabled = false;
                BtnDownloadInstallUpdate.Visibility = Visibility.Collapsed;
                UpdateProgressBar.Visibility = Visibility.Collapsed;
                break;

            case UpdateCheckState.UpdateAvailable:
                UpdateStatusBadge.Background = InfoBannerBg;
                UpdateStatusBadgeText.Foreground = AccentBlueBrush;
                UpdateStatusBadgeText.Text = snap.LatestRelease is not null ? $"v{snap.LatestRelease.LatestVersion}" : "有新版本";
                BtnCheckUpdates.IsEnabled = true;
                BtnDownloadInstallUpdate.IsEnabled = true;
                BtnDownloadInstallUpdate.Content = snap.LatestRelease?.HasInstaller == true ? "下载并安装" : "前往下载";
                BtnDownloadInstallUpdate.Visibility = Visibility.Visible;
                UpdateProgressBar.Visibility = Visibility.Collapsed;
                break;

            case UpdateCheckState.Downloading:
                UpdateStatusBadge.Background = InfoBannerBg;
                UpdateStatusBadgeText.Foreground = AccentBlueBrush;
                UpdateStatusBadgeText.Text = $"{snap.DownloadProgress * 100:0}%";
                BtnCheckUpdates.IsEnabled = false;
                BtnDownloadInstallUpdate.IsEnabled = false;
                BtnDownloadInstallUpdate.Content = "正在下载…";
                BtnDownloadInstallUpdate.Visibility = Visibility.Visible;
                UpdateProgressBar.Value = Math.Clamp(snap.DownloadProgress * 100.0, 0.0, 100.0);
                UpdateProgressBar.Visibility = Visibility.Visible;
                break;

            case UpdateCheckState.ReadyToInstall:
                UpdateStatusBadge.Background = MintBadgeBg;
                UpdateStatusBadgeText.Foreground = MintTextBrush;
                UpdateStatusBadgeText.Text = "已就绪";
                BtnCheckUpdates.IsEnabled = true;
                BtnDownloadInstallUpdate.IsEnabled = true;
                BtnDownloadInstallUpdate.Content = "立即安装";
                BtnDownloadInstallUpdate.Visibility = Visibility.Visible;
                UpdateProgressBar.Value = 100;
                UpdateProgressBar.Visibility = Visibility.Visible;
                break;

            case UpdateCheckState.UpToDate:
                UpdateStatusBadge.Background = MintBadgeBg;
                UpdateStatusBadgeText.Foreground = MintTextBrush;
                UpdateStatusBadgeText.Text = "已是最新";
                BtnCheckUpdates.IsEnabled = true;
                BtnDownloadInstallUpdate.Visibility = Visibility.Collapsed;
                UpdateProgressBar.Visibility = Visibility.Collapsed;
                break;

            case UpdateCheckState.Error:
                UpdateStatusBadge.Background = AmberBadgeBg;
                UpdateStatusBadgeText.Foreground = AmberTextBrush;
                UpdateStatusBadgeText.Text = "检查失败";
                BtnCheckUpdates.IsEnabled = true;
                BtnDownloadInstallUpdate.Visibility = snap.LatestRelease is not null ? Visibility.Visible : Visibility.Collapsed;
                BtnDownloadInstallUpdate.IsEnabled = true;
                BtnDownloadInstallUpdate.Content = "重试下载";
                UpdateProgressBar.Visibility = Visibility.Collapsed;
                break;

            default:
                UpdateStatusBadge.Background = MutedBadgeBg;
                UpdateStatusBadgeText.Foreground = TextMuted;
                UpdateStatusBadgeText.Text = $"v{snap.CurrentVersion}";
                BtnCheckUpdates.IsEnabled = true;
                BtnDownloadInstallUpdate.Visibility = Visibility.Collapsed;
                UpdateProgressBar.Visibility = Visibility.Collapsed;
                break;
        }

        string notes = snap.LatestRelease?.ReleaseNotes?.Trim() ?? string.Empty;
        if (snap.State is UpdateCheckState.UpdateAvailable or UpdateCheckState.Downloading or UpdateCheckState.ReadyToInstall
            && !string.IsNullOrWhiteSpace(notes))
        {
            TxtUpdateNotes.Text = notes;
            UpdateNotesBox.Visibility = Visibility.Visible;
        }
        else
        {
            UpdateNotesBox.Visibility = Visibility.Collapsed;
        }
    }

    private void ChkAutoCheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        if (_isBinding) return;
        bool on = ChkAutoCheckUpdates.IsChecked == true;
        _services.Config.Update(c => c.General.AutoCheckUpdates = on);
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        await _services.Updates.CheckForUpdatesAsync(manual: true);
    }

    private async void DownloadInstallUpdate_Click(object sender, RoutedEventArgs e)
    {
        var cur = _services.Updates.Latest;
        if (cur.State == UpdateCheckState.ReadyToInstall)
        {
            if (!_services.Updates.LaunchDownloadedInstaller())
            {
                _services.Updates.OpenReleasesPage();
            }
            return;
        }

        if (cur.LatestRelease is not null && !cur.LatestRelease.HasInstaller)
        {
            _services.Updates.OpenReleasesPage();
            return;
        }

        var res = await _services.Updates.DownloadLatestInstallerAsync();
        if (res.State == UpdateCheckState.ReadyToInstall)
        {
            _services.Updates.LaunchDownloadedInstaller();
        }
    }

    private void OpenReleasePage_Click(object sender, RoutedEventArgs e)
    {
        _services.Updates.OpenReleasesPage();
    }

    // ==================== HOTKEYS MANAGEMENT ====================

    private void RebuildHotkeysList(IReadOnlyList<HotkeyBindingInfo> bindings)
    {
        HotkeysListPanel.Children.Clear();
        if (bindings.Count == 0)
        {
            HotkeysListPanel.Children.Add(new TextBlock
            {
                Text = "暂无可配置的全局快捷键",
                FontSize = 12,
                Foreground = TextMuted,
                Margin = new Thickness(4)
            });
            return;
        }

        string? lastCategory = null;
        foreach (var binding in bindings)
        {
            var b = binding;
            if (!string.IsNullOrWhiteSpace(b.Category) && !string.Equals(b.Category, lastCategory, StringComparison.Ordinal))
            {
                lastCategory = b.Category;
                HotkeysListPanel.Children.Add(new TextBlock
                {
                    Text = b.Category,
                    FontSize = 11.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = TextMuted,
                    Margin = new Thickness(2, HotkeysListPanel.Children.Count == 0 ? 0 : 12, 0, 6)
                });
            }

            bool isRecording = string.Equals(_recordingHotkeyActionId, b.ActionId, StringComparison.Ordinal);

            var row = new Border
            {
                Background = RowBg,
                BorderBrush = isRecording ? AccentBlueBrush : RowBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(14, 11, 12, 11),
                Margin = new Thickness(0, 0, 0, 8)
            };

            var dock = new DockPanel();

            var rightActions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };

            string pillLabel = isRecording
                ? "按下组合键…"
                : (b.IsEnabled ? (string.IsNullOrWhiteSpace(b.DisplayShortcut) ? b.Shortcut : b.DisplayShortcut) : "点击设置");

            var keyBtn = new Button
            {
                Content = pillLabel,
                Style = (Style)FindResource("TaoGlassButtonStyle"),
                MinWidth = 136,
                Padding = new Thickness(12, 5, 12, 5),
                FontSize = 12,
                FontWeight = b.IsEnabled || isRecording ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = isRecording ? AccentBlueBrush : (b.IsEnabled ? TextPrimary : TextMuted),
                Background = isRecording ? RecordingPillBg : KeycapPillBg,
                BorderBrush = isRecording ? AccentBlueBrush : (b.Status == HotkeyRegistrationStatus.Conflict ? AmberBannerBorder : KeycapPillBorder),
                ToolTip = isRecording ? "按下新组合键完成录制，按 Esc 取消" : "点击录制全局快捷键"
            };
            keyBtn.Click += (_, _) =>
            {
                if (isRecording)
                {
                    CancelHotkeyRecording();
                    RebuildHotkeysList(_services.Hotkeys.GetAllBindings());
                }
                else
                {
                    BeginHotkeyRecording(b.ActionId, b.DisplayName);
                }
            };
            rightActions.Children.Add(keyBtn);

            if (b.IsEnabled)
            {
                var clearBtn = new Button
                {
                    Content = "清除",
                    Style = (Style)FindResource("TaoGlassButtonStyle"),
                    Padding = new Thickness(9, 5, 9, 5),
                    Margin = new Thickness(6, 0, 0, 0),
                    FontSize = 11.5,
                    Foreground = TextMuted,
                    ToolTip = "取消此全局快捷键绑定"
                };
                clearBtn.Click += (_, _) =>
                {
                    CancelHotkeyRecording();
                    var res = _services.Hotkeys.UpdateBinding(b.ActionId, string.Empty);
                    ShowHotkeyFeedback(string.IsNullOrWhiteSpace(res.Message) ? $"已清除「{b.DisplayName}」的快捷键" : res.Message, isWarning: false);
                };
                rightActions.Children.Add(clearBtn);
            }

            DockPanel.SetDock(rightActions, Dock.Right);
            dock.Children.Add(rightActions);

            var leftInfo = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };

            var titleRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            titleRow.Children.Add(new TextBlock
            {
                Text = b.DisplayName,
                FontSize = 13,
                FontWeight = FontWeights.Medium,
                Foreground = TextPrimary,
                VerticalAlignment = VerticalAlignment.Center
            });

            var (badgeText, badgeFg, badgeBg) = b.Status switch
            {
                HotkeyRegistrationStatus.Registered => ("已生效", MintTextBrush, MintBadgeBg),
                HotkeyRegistrationStatus.Conflict => ("已被占用", AmberTextBrush, AmberBadgeBg),
                HotkeyRegistrationStatus.Invalid => ("无效按键", AmberTextBrush, AmberBadgeBg),
                _ => ("未设置", TextMuted, MutedBadgeBg)
            };

            var statusPill = new Border
            {
                Background = badgeBg,
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(7, 2, 7, 2),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = string.IsNullOrWhiteSpace(b.StatusMessage) ? badgeText : b.StatusMessage,
                Child = new TextBlock
                {
                    Text = badgeText,
                    FontSize = 10.5,
                    FontWeight = FontWeights.Medium,
                    Foreground = badgeFg
                }
            };
            titleRow.Children.Add(statusPill);
            leftInfo.Children.Add(titleRow);

            string subText = b.Status == HotkeyRegistrationStatus.Conflict && !string.IsNullOrWhiteSpace(b.StatusMessage)
                ? b.StatusMessage
                : b.Description;
            if (!string.IsNullOrWhiteSpace(subText))
            {
                leftInfo.Children.Add(new TextBlock
                {
                    Text = subText,
                    FontSize = 11.5,
                    Foreground = b.Status == HotkeyRegistrationStatus.Conflict ? AmberTextBrush : TextMuted,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 3, 0, 0)
                });
            }

            dock.Children.Add(leftInfo);
            row.Child = dock;
            HotkeysListPanel.Children.Add(row);
        }
    }

    private void BeginHotkeyRecording(string actionId, string displayName)
    {
        _recordingHotkeyActionId = actionId;
        _services.Hotkeys.SetRecordingPaused(true);
        ShowHotkeyFeedback($"正在录制「{displayName}」，请按下组合键（Esc 取消）", isWarning: false);
        RebuildHotkeysList(_services.Hotkeys.GetAllBindings());
        Focus();
    }

    private void CancelHotkeyRecording()
    {
        if (_recordingHotkeyActionId == null) return;
        _recordingHotkeyActionId = null;
        _services.Hotkeys.SetRecordingPaused(false);
        HotkeyFeedbackBanner.Visibility = Visibility.Collapsed;
    }

    private void ShowHotkeyFeedback(string message, bool isWarning)
    {
        HotkeyFeedbackText.Text = message;
        HotkeyFeedbackBanner.Background = isWarning ? AmberBadgeBg : InfoBannerBg;
        HotkeyFeedbackBanner.BorderBrush = isWarning ? AmberBannerBorder : InfoBannerBorder;
        HotkeyFeedbackText.Foreground = isWarning ? AmberTextBrush : TextPrimary;
        HotkeyFeedbackBanner.Visibility = Visibility.Visible;
    }

    private bool HasAnyOpenComboBox()
    {
        if (CmbDockAutoHide.IsDropDownOpen || CmbNotesSyncRoute.IsDropDownOpen || CmbMagicProvider.IsDropDownOpen)
            return true;
        if (Mouse.Captured is System.Windows.Controls.ComboBox capturedCb && capturedCb.IsDropDownOpen)
            return true;
        DependencyObject? cur = Keyboard.FocusedElement as DependencyObject;
        while (cur != null)
        {
            if (cur is System.Windows.Controls.ComboBox cb && cb.IsDropDownOpen) return true;
            if (cur is System.Windows.Controls.ComboBoxItem) return true;
            cur = System.Windows.Media.VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    private void SettingsWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_recordingHotkeyActionId == null || _currentTab != SettingsTab.Hotkeys)
        {
            if (e.Key == Key.Escape && !HasAnyOpenComboBox())
            {
                e.Handled = true;
                Close();
            }
            return;
        }

        Key key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key == Key.Escape)
        {
            e.Handled = true;
            CancelHotkeyRecording();
            RebuildHotkeysList(_services.Hotkeys.GetAllBindings());
            return;
        }

        // Ignore bare modifier presses until an actual main key is pressed
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin
            or Key.DeadCharProcessed or Key.ImeProcessed or Key.None)
        {
            e.Handled = true;
            return;
        }

        e.Handled = true;
        var mods = Keyboard.Modifiers;
        bool isFunctionKey = key >= Key.F1 && key <= Key.F12;
        if (mods == ModifierKeys.None && !isFunctionKey)
        {
            ShowHotkeyFeedback("全局快捷键请包含 Ctrl / Alt / Shift 组合键，或使用 F1–F12 功能键。", isWarning: true);
            TaoMotion.ShakeHorizontal(HotkeyFeedbackBanner);
            return;
        }

        string? keyToken = FormatCanonicalKeyToken(key);
        if (string.IsNullOrEmpty(keyToken))
        {
            ShowHotkeyFeedback("暂不支持该按键，请改用方向键、字母数字键或 F1–F12。", isWarning: true);
            TaoMotion.ShakeHorizontal(HotkeyFeedbackBanner);
            return;
        }

        var parts = new List<string>(4);
        if ((mods & ModifierKeys.Control) != 0) parts.Add("Ctrl");
        if ((mods & ModifierKeys.Alt) != 0) parts.Add("Alt");
        if ((mods & ModifierKeys.Shift) != 0) parts.Add("Shift");
        if ((mods & ModifierKeys.Windows) != 0) parts.Add("Win");
        parts.Add(keyToken);

        string canonical = string.Join("+", parts);
        string targetActionId = _recordingHotkeyActionId;
        _recordingHotkeyActionId = null;
        _services.Hotkeys.SetRecordingPaused(false);

        var result = _services.Hotkeys.UpdateBinding(targetActionId, canonical);
        string display = _services.Hotkeys.FormatDisplayShortcut(canonical);
        if (result.Succeeded)
        {
            ShowHotkeyFeedback($"已绑定全局快捷键：{display}", isWarning: false);
        }
        else
        {
            string msg = string.IsNullOrWhiteSpace(result.Message)
                ? $"快捷键 {display} 注册失败（可能已被其他程序占用），请更换其他组合键。"
                : result.Message;
            ShowHotkeyFeedback(msg, isWarning: true);
        }

        RebuildHotkeysList(_services.Hotkeys.GetAllBindings());
    }

    private static string? FormatCanonicalKeyToken(Key key)
    {
        if (key >= Key.A && key <= Key.Z) return key.ToString();
        if (key >= Key.D0 && key <= Key.D9) return ((char)('0' + (key - Key.D0))).ToString();
        if (key >= Key.F1 && key <= Key.F12) return key.ToString();

        return key switch
        {
            Key.Left => "Left",
            Key.Right => "Right",
            Key.Up => "Up",
            Key.Down => "Down",
            Key.Space => "Space",
            Key.Tab => "Tab",
            Key.Enter => "Enter",
            Key.Back => "Back",
            Key.Delete => "Delete",
            Key.Insert => "Insert",
            Key.Home => "Home",
            Key.End => "End",
            Key.PageUp => "PageUp",
            Key.PageDown => "PageDown",
            Key.Oem3 => "Oem3",
            Key.OemMinus => "OemMinus",
            Key.OemPlus => "OemPlus",
            Key.OemOpenBrackets => "OemOpenBrackets",
            Key.OemCloseBrackets => "OemCloseBrackets",
            _ => null
        };
    }

    private void ResetHotkeys_Click(object sender, RoutedEventArgs e)
    {
        TaoMotion.ArmOrExecute(BtnResetHotkeys, "再点恢复默认", () =>
        {
            CancelHotkeyRecording();
            var bindings = _services.Hotkeys.ResetDefaults();
            RebuildHotkeysList(bindings);
            ShowHotkeyFeedback("已恢复默认快捷键", isWarning: false);
            TaoMotion.FlashButtonFeedback(BtnResetHotkeys, "已恢复 ✓");
        });
    }

    // ==================== MAGIC WIDGETS MANAGEMENT ====================

    private static readonly (string Label, string Prompt)[] MagicSettingsIdeas =
    {
        ("番茄钟 25m", "做一个 25 分钟番茄钟倒计时，带圆环进度、开始/暂停与重置按钮，记录完成轮数"),
        ("每日喝水", "做一个每日 8 杯水打卡方卡，显示已喝杯数进度环和 +1 / 重置按钮"),
        ("BTC / ETH 行情", "做一个 BTC 与 ETH 实时价格看板（CoinGecko），显示美元价格与 24h 涨跌幅"),
        ("极简待办", "做一个桌面待办清单，支持输入框新增事项、勾选完成、清理已完成"),
        ("倒数日", "做一个元旦倒数日卡片，显示距离 2027-01-01 剩余天数与今日日期"),
        ("世界时钟", "做一个多时区世界时钟，同屏显示北京、东京、伦敦、纽约当前时间")
    };

    private void BuildMagicSettingsIdeas()
    {
        MagicSettingsIdeasPanel.Children.Clear();
        foreach (var (label, prompt) in MagicSettingsIdeas)
        {
            var p = prompt;
            var btn = new Button
            {
                Content = label,
                Style = TryFindResource("MagicSubtleButtonStyle") as Style,
                FontSize = 11.5,
                Padding = new Thickness(11, 5, 11, 5),
                Margin = new Thickness(0, 0, 8, 8)
            };
            btn.Click += (_, _) => _services.Shell.OpenMagicStudio(initialPrompt: p);
            MagicSettingsIdeasPanel.Children.Add(btn);
        }
    }

    private async Task RefreshMagicClisAsync(bool forceRefresh)
    {
        BtnMagicRefreshClis.IsEnabled = false;
        try
        {
            var clis = await _services.AgentClis.DetectAsync(forceRefresh);
            RenderMagicClis(clis);
        }
        catch { }
        finally
        {
            BtnMagicRefreshClis.IsEnabled = true;
        }
    }

    private void RenderMagicClis(ImmutableArray<AgentCliInfo> clis)
    {
        MagicClisBadgesPanel.Children.Clear();
        if (clis.IsDefaultOrEmpty)
        {
            MagicZeroCliBanner.Visibility = Visibility.Collapsed;
            return;
        }

        int ready = clis.Count(c => c.Availability == MagicAvailability.Ready);
        bool anyProbing = clis.Any(c => c.Availability == MagicAvailability.Probing);
        MagicZeroCliBanner.Visibility = (ready > 0 || anyProbing) ? Visibility.Collapsed : Visibility.Visible;

        var firstReady = clis.FirstOrDefault(c => c.Availability == MagicAvailability.Ready && c.Provider != MagicProvider.OpenCode);
        if (LblMagicAutoProvider != null)
        {
            LblMagicAutoProvider.Text = firstReady != null
                ? $"自动（优先 {firstReady.DisplayName}）"
                : "自动（智能选择）";
        }

        foreach (var cli in clis)
        {
            if (cli.Provider == MagicProvider.OpenCode) continue;
            bool isReady = cli.Availability == MagicAvailability.Ready;
            string ver = string.IsNullOrWhiteSpace(cli.Version) ? "" : $" {cli.Version}";
            string label = $"{cli.Provider.ToString().ToLowerInvariant()}{ver} · {(isReady ? "就绪" : cli.StatusText)}";

            var badgeContent = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            badgeContent.Children.Add(new AgentBrandIcon
            {
                Provider = cli.Provider,
                IconSize = 14,
                Opacity = isReady ? 1.0 : 0.45,
                Margin = new Thickness(0, 0, 6, 0)
            });
            badgeContent.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = 11.5,
                FontWeight = isReady ? FontWeights.Medium : FontWeights.Normal,
                Foreground = isReady ? MintTextBrush : TextMuted,
                VerticalAlignment = VerticalAlignment.Center
            });

            var pill = new Border
            {
                Background = isReady ? MintBadgeBg : MutedBadgeBg,
                BorderBrush = isReady ? FreezeBrush(Color.FromArgb(0x55, 0x3A, 0xD2, 0x9F)) : RowBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(9, 4.5, 10, 4.5),
                Margin = new Thickness(0, 0, 8, 8),
                ToolTip = string.IsNullOrWhiteSpace(cli.DisplayPath) ? cli.StatusText : cli.DisplayPath,
                Child = badgeContent
            };
            MagicClisBadgesPanel.Children.Add(pill);
        }
    }

    private void RebuildMagicInstalledList(ImmutableArray<MagicEntry> entries)
    {
        MagicInstalledListPanel.Children.Clear();
        int count = entries.IsDefault ? 0 : entries.Length;
        LblMagicInstalledCount.Text = $"{count} 个";

        if (count == 0)
        {
            MagicInstalledListPanel.Children.Add(new TextBlock
            {
                Text = "暂无魔法组件",
                FontSize = 12,
                Foreground = TextMuted,
                Margin = new Thickness(2, 4, 2, 4)
            });
            return;
        }

        foreach (var item in entries)
        {
            var entry = item;
            var row = new Border
            {
                Background = RowBg,
                BorderBrush = RowBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(14, 11, 14, 11),
                Margin = new Thickness(0, 0, 0, 8)
            };

            var rowGrid = new Grid();
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            // Left: Icon + Title/Badges (ellipsis-safe for long titles) + Subtitle
            var leftGrid = new Grid { Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Center };
            leftGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            leftGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var icon = new MorphIcon
            {
                IconName = string.IsNullOrWhiteSpace(entry.Icon) ? "Sparkles" : entry.Icon,
                IconSize = 16,
                Foreground = AccentBlueBrush,
                Margin = new Thickness(0, 0, 11, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(icon, 0);
            leftGrid.Children.Add(icon);

            var meta = new StackPanel { VerticalAlignment = VerticalAlignment.Center };

            // HorizontalAlignment=Left + Col0=* + Col1=Auto lets badges sit right next to short titles
            // while cleanly ellipsizing long titles without ever squeezing right-side action buttons.
            var titleLine = new Grid { HorizontalAlignment = HorizontalAlignment.Left };
            titleLine.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            titleLine.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var titleTb = new TextBlock
            {
                Text = entry.Title,
                ToolTip = entry.Title,
                FontSize = 13,
                FontWeight = FontWeights.Medium,
                Foreground = TextPrimary,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(titleTb, 0);
            titleLine.Children.Add(titleTb);

            var badges = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0)
            };
            string surfaceBadgeText = entry.Surface switch
            {
                MagicSurface.TopBar => entry.TopBarSlot == MagicTopBarSlot.CenterLeft ? "顶栏 · 左侧" : "顶栏 · 右侧",
                MagicSurface.Dock => entry.DockSpec?.IsAnimatedGif == true ? "Dock · GIF" : "Dock 图标",
                _ => entry.Size.ToDisplayLabel()
            };
            badges.Children.Add(new Border
            {
                Background = entry.Surface == MagicSurface.Widget ? MutedBadgeBg : FreezeBrush(Color.FromArgb(0x22, 0x3D, 0x7F, 0xFF)),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(7, 2, 7, 2),
                Child = new TextBlock
                {
                    Text = surfaceBadgeText,
                    FontSize = 10,
                    Foreground = entry.Surface == MagicSurface.Widget ? TextMuted : FreezeBrush(Color.FromRgb(0x78, 0xB4, 0xFF))
                }
            });
            if (entry.Health == MagicHealth.Tripped)
            {
                badges.Children.Add(new Border
                {
                    Background = AmberBadgeBg,
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(7, 2, 7, 2),
                    Margin = new Thickness(6, 0, 0, 0),
                    Child = new TextBlock { Text = "已隔离", FontSize = 10, Foreground = AmberTextBrush }
                });
            }
            Grid.SetColumn(badges, 1);
            titleLine.Children.Add(badges);

            meta.Children.Add(titleLine);
            meta.Children.Add(new TextBlock
            {
                Text = $"{entry.Provider.ToString().ToLowerInvariant()} · {entry.UpdatedUtc.ToLocalTime():MM-dd HH:mm}",
                FontSize = 11,
                Foreground = TextMuted,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 3, 0, 0)
            });

            Grid.SetColumn(meta, 1);
            leftGrid.Children.Add(meta);
            Grid.SetColumn(leftGrid, 0);
            rowGrid.Children.Add(leftGrid);

            // Right: Action buttons with generous breathing spacing + Toggle switch
            var right = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };

            var editBtn = new Button
            {
                Content = "微调",
                Style = (Style)FindResource("TaoGlassButtonStyle"),
                Padding = new Thickness(12, 5, 12, 5),
                MinHeight = 28,
                Margin = new Thickness(0, 0, 8, 0),
                FontSize = 12
            };
            editBtn.Click += (_, _) => _services.Shell.OpenMagicStudio(editWidgetId: entry.WidgetId);

            var resetBtn = new Button
            {
                Content = "重置",
                Style = (Style)FindResource("TaoGlassButtonStyle"),
                Padding = new Thickness(12, 5, 12, 5),
                MinHeight = 28,
                Margin = new Thickness(0, 0, 8, 0),
                FontSize = 12
            };
            resetBtn.Click += (_, _) =>
            {
                TaoMotion.ArmOrExecute(resetBtn, "再点重置", async () =>
                {
                    resetBtn.IsEnabled = false;
                    try
                    {
                        var res = await _services.MagicWidgets.ChangeAsync(new MagicChangeRequest(entry.WidgetId, MagicEdit.ResetState));
                        if (res.Outcome == MagicOutcome.Ok)
                        {
                            TaoMotion.FlashButtonFeedback(resetBtn, "已重置 ✓");
                        }
                        else
                        {
                            TaoMotion.ShakeHorizontal(resetBtn);
                            TaoMotion.FlashButtonFeedback(resetBtn, "重置失败");
                        }
                    }
                    catch
                    {
                        TaoMotion.ShakeHorizontal(resetBtn);
                        TaoMotion.FlashButtonFeedback(resetBtn, "重置失败");
                    }
                    finally
                    {
                        resetBtn.IsEnabled = true;
                    }
                });
            };

            var delBtn = new Button
            {
                Content = "删除",
                Style = (Style)FindResource("TaoDangerButtonStyle"),
                Padding = new Thickness(12, 5, 12, 5),
                MinHeight = 28,
                Margin = new Thickness(0, 0, 14, 0),
                FontSize = 12
            };
            delBtn.Click += (_, _) =>
            {
                TaoMotion.ArmOrExecute(delBtn, "再点删除", async () =>
                {
                    delBtn.IsEnabled = false;
                    try
                    {
                        var res = await _services.MagicWidgets.ChangeAsync(new MagicChangeRequest(entry.WidgetId, MagicEdit.Delete));
                        if (res.Outcome != MagicOutcome.Ok)
                        {
                            TaoMotion.ShakeHorizontal(delBtn);
                            TaoMotion.FlashButtonFeedback(delBtn, "删除失败");
                        }
                    }
                    catch
                    {
                        TaoMotion.ShakeHorizontal(delBtn);
                        TaoMotion.FlashButtonFeedback(delBtn, "删除失败");
                    }
                    finally
                    {
                        delBtn.IsEnabled = true;
                    }
                });
            };

            var toggle = new CheckBox
            {
                IsChecked = entry.Enabled,
                Style = (Style)FindResource("TaoToggleSwitchStyle"),
                VerticalAlignment = VerticalAlignment.Center
            };
            toggle.Click += async (_, _) =>
            {
                var edit = toggle.IsChecked == true ? MagicEdit.Show : MagicEdit.Hide;
                var res = await _services.MagicWidgets.ChangeAsync(new MagicChangeRequest(entry.WidgetId, edit));
                if (res.Outcome != MagicOutcome.Ok)
                {
                    toggle.IsChecked = entry.Enabled;
                    TaoMotion.ShakeHorizontal(toggle);
                    if (!string.IsNullOrWhiteSpace(res.ErrorMessage))
                        MessageBox.Show(res.ErrorMessage, "魔法面板", MessageBoxButton.OK, MessageBoxImage.Information);
                }
            };

            right.Children.Add(editBtn);
            right.Children.Add(resetBtn);
            right.Children.Add(delBtn);
            right.Children.Add(toggle);
            Grid.SetColumn(right, 1);
            rowGrid.Children.Add(right);

            row.Child = rowGrid;
            MagicInstalledListPanel.Children.Add(row);
        }
    }

    private void OpenMagicStudio_Click(object sender, RoutedEventArgs e) => _services.Shell.OpenMagicStudio();
    private void MagicRefreshClis_Click(object sender, RoutedEventArgs e) => _ = RefreshMagicClisAsync(forceRefresh: true);

    private void OnLocalApiStatusChanged(LocalApiStatus status) => Dispatcher.BeginInvoke(() => RenderLocalApiStatus(status));

    private void RenderLocalApiStatus(LocalApiStatus status)
    {
        bool prev = _isBinding;
        _isBinding = true;
        try
        {
            ChkLocalApiEnabled.IsChecked = status.Enabled;
        }
        finally
        {
            _isBinding = prev;
        }

        PanelLocalApiBody.Visibility = status.Enabled ? Visibility.Visible : Visibility.Collapsed;

        if (status.Enabled && status.IsRunning)
        {
            LocalApiStatusBadge.Background = MintBadgeBg;
            LocalApiStatusBadgeText.Text = $"运行中 · :{status.Port}";
            LocalApiStatusBadgeText.Foreground = MintTextBrush;
            TxtLocalApiAddress.Text = $"{status.BaseUrl}/api/v1";
        }
        else if (!status.Enabled)
        {
            LocalApiStatusBadge.Background = MutedBadgeBg;
            LocalApiStatusBadgeText.Text = "已关闭";
            LocalApiStatusBadgeText.Foreground = TextMuted;
            TxtLocalApiAddress.Text = $"http://127.0.0.1:{status.Port}/api/v1";
        }
        else
        {
            LocalApiStatusBadge.Background = AmberBadgeBg;
            LocalApiStatusBadgeText.Text = "未监听";
            LocalApiStatusBadgeText.Foreground = AmberTextBrush;
            TxtLocalApiAddress.Text = string.IsNullOrWhiteSpace(status.LastError) ? $"http://127.0.0.1:{status.Port}/api/v1" : status.LastError;
        }
    }

    private void ChkLocalApiEnabled_Click(object sender, RoutedEventArgs e)
    {
        if (_isBinding) return;
        bool enabled = ChkLocalApiEnabled.IsChecked == true;
        _services.Config.Update(c => c.LocalApi.Enabled = enabled);
        _services.LocalApi.ApplyConfigNow();
        RenderLocalApiStatus(_services.LocalApi.Status);
    }

    private void CopyLocalApiAddr_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Windows.Clipboard.SetText($"{_services.LocalApi.Status.BaseUrl}/api/v1");
            TaoMotion.FlashButtonFeedback(BtnCopyApiAddr, "已复制 ✓");
        }
        catch { }
    }

    private void CopyLocalApiToken_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string token = _services.LocalApi.GetTokenForCopy();
            if (!string.IsNullOrEmpty(token))
            {
                System.Windows.Clipboard.SetText(token);
                TaoMotion.FlashButtonFeedback(BtnCopyApiToken, "已复制 ✓");
            }
        }
        catch { }
    }

    private void RotateLocalApiToken_Click(object sender, RoutedEventArgs e)
    {
        TaoMotion.ArmOrExecute(BtnRotateApiToken, "再点重置", () =>
        {
            string next;
            try
            {
                next = _services.LocalApi.RotateToken();
            }
            catch
            {
                TaoMotion.ShakeHorizontal(BtnRotateApiToken);
                TaoMotion.FlashButtonFeedback(BtnRotateApiToken, "重置失败");
                return;
            }

            if (string.IsNullOrEmpty(next))
            {
                TaoMotion.FlashButtonFeedback(BtnRotateApiToken, "重置失败");
                return;
            }

            bool copied = false;
            try
            {
                System.Windows.Clipboard.SetText(next);
                copied = true;
            }
            catch { }

            TaoMotion.FlashButtonFeedback(BtnRotateApiToken, copied ? "已重置并复制 ✓" : "已重置（请点复制）");
        });
    }

    private void CmbMagicProvider_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isBinding || !IsLoaded) return;
        if (CmbMagicProvider.SelectedItem is ComboBoxItem ci && ci.Tag is string tag)
        {
            _services.Config.Update(c => c.MagicWidgets.PreferredProvider = tag);
        }
    }

    private void MagicInstallAgy_Click(object sender, RoutedEventArgs e) => OpenExternalHttps("https://antigravity.google/docs/cli-getting-started");
    private void MagicInstallCodex_Click(object sender, RoutedEventArgs e) => OpenExternalHttps("https://developers.openai.com/codex/cli/");
    private void MagicInstallClaude_Click(object sender, RoutedEventArgs e) => OpenExternalHttps("https://code.claude.com/docs/en/setup");

    private void OnSilencedConsolesChanged(IReadOnlyList<SilencedConsoleInfo> items) =>
        Dispatcher.BeginInvoke(() => RenderSilencedConsoles(items));

    private void ChkSilentConsoles_Click(object sender, RoutedEventArgs e)
    {
        if (_isBinding) return;
        bool on = ChkSilentConsoles.IsChecked == true;
        _services.Config.Update(c =>
        {
            c.SilentConsole ??= new SilentConsoleSettings();
            c.SilentConsole.Enabled = on;
        });
    }

    private async void ScanFlashTasks_Click(object sender, RoutedEventArgs e) => await RefreshSilentTasksAsync();

    private async void SilenceAllTasks_Click(object sender, RoutedEventArgs e)
    {
        BtnSilenceAllTasks.IsEnabled = false;
        LblSilentTasksStatus.Text = "正在接管会闪黑框的计划任务…";
        try
        {
            var (_, msg) = await _services.SilentConsoles.SilenceAllFlashingTasksAsync();
            LblSilentTasksStatus.Text = msg;
            await RefreshSilentTasksAsync(preserveStatus: true);
        }
        finally
        {
            BtnSilenceAllTasks.IsEnabled = true;
        }
    }

    private async void RestoreAllTasks_Click(object sender, RoutedEventArgs e)
    {
        BtnRestoreAllTasks.IsEnabled = false;
        LblSilentTasksStatus.Text = "正在还原计划任务…";
        try
        {
            var (_, msg) = await _services.SilentConsoles.RestoreAllScheduledTasksAsync();
            LblSilentTasksStatus.Text = msg;
            await RefreshSilentTasksAsync(preserveStatus: true);
        }
        finally
        {
            BtnRestoreAllTasks.IsEnabled = true;
        }
    }

    private void RestoreAllSilencedConsoles_Click(object sender, RoutedEventArgs e)
    {
        _services.SilentConsoles.RestoreAllSilencedWindows();
    }

    private async Task RefreshSilentTasksAsync(bool preserveStatus = false)
    {
        BtnScanFlashTasks.IsEnabled = false;
        if (!preserveStatus) LblSilentTasksStatus.Text = "正在扫描本机计划任务…";
        try
        {
            var tasks = await _services.SilentConsoles.ScanFlashingScheduledTasksAsync();
            RenderSilentTasksList(tasks);
            if (!preserveStatus)
            {
                int flashing = tasks.Count(t => !t.IsSilencedByTaoView);
                int silenced = tasks.Count(t => t.IsSilencedByTaoView);
                LblSilentTasksStatus.Text = tasks.Count == 0
                    ? "未检测到会闪黑框的交互式计划任务"
                    : $"发现 {flashing} 个待静音、{silenced} 个已 0 闪屏静音";
            }
        }
        finally
        {
            BtnScanFlashTasks.IsEnabled = true;
        }
    }

    private void RenderSilentTasksList(IReadOnlyList<ScheduledTaskSilenceItem> tasks)
    {
        SilentTasksListPanel.Children.Clear();
        foreach (var task in tasks.Take(24))
        {
            var item = task;
            var row = new Border
            {
                Background = RowBg,
                BorderBrush = RowBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 7, 10, 7),
                Margin = new Thickness(0, 0, 0, 5)
            };

            var dp = new DockPanel();
            var actionBtn = new Button
            {
                Content = item.IsSilencedByTaoView ? "还原" : "0 闪屏静音",
                Style = (Style)FindResource(item.IsSilencedByTaoView ? "TaoGlassButtonStyle" : "TaoPrimaryButtonStyle"),
                Padding = new Thickness(10, 3, 10, 3),
                FontSize = 11
            };
            actionBtn.Click += async (_, _) =>
            {
                actionBtn.IsEnabled = false;
                var (_, msg) = item.IsSilencedByTaoView
                    ? await _services.SilentConsoles.RestoreScheduledTaskAsync(item.TaskPath, item.TaskName)
                    : await _services.SilentConsoles.SilenceScheduledTaskAsync(item.TaskPath, item.TaskName);
                LblSilentTasksStatus.Text = msg;
                await RefreshSilentTasksAsync(preserveStatus: true);
            };
            DockPanel.SetDock(actionBtn, Dock.Right);
            dp.Children.Add(actionBtn);

            var badge = new Border
            {
                Background = item.IsSilencedByTaoView ? MintBadgeBg : AmberBadgeBg,
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(6, 2, 6, 2),
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = item.IsSilencedByTaoView ? "0 闪屏" : "会闪黑框",
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = item.IsSilencedByTaoView ? MintTextBrush : AmberTextBrush
                }
            };
            DockPanel.SetDock(badge, Dock.Right);
            dp.Children.Add(badge);

            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            info.Children.Add(new TextBlock { Text = item.TaskName, FontSize = 12, FontWeight = FontWeights.Medium, Foreground = TextPrimary });
            string detail = item.IsSilencedByTaoView
                ? $"{item.OriginalExecute ?? item.Execute} {item.OriginalArguments ?? string.Empty}".Trim()
                : $"{item.Execute} {item.Arguments}".Trim();
            info.Children.Add(new TextBlock { Text = detail, FontSize = 10.5, Foreground = TextMuted, TextTrimming = TextTrimming.CharacterEllipsis });
            dp.Children.Add(info);

            row.Child = dp;
            SilentTasksListPanel.Children.Add(row);
        }
    }

    private void RenderSilencedConsoles(IReadOnlyList<SilencedConsoleInfo> items)
    {
        LblSilencedConsolesCount.Text = $"运行期已静默收纳的后台终端 ({items.Count})";
        SilencedConsolesListPanel.Children.Clear();

        if (items.Count == 0)
        {
            SilencedConsolesListPanel.Children.Add(new TextBlock
            {
                Text = "当前没有被静默隐藏的后台终端（手动打开的终端均已放行）",
                FontSize = 11,
                Foreground = TextMuted,
                Margin = new Thickness(2, 2, 0, 2)
            });
            return;
        }

        foreach (var win in items.Take(12))
        {
            var item = win;
            var row = new Border
            {
                Background = RowBg,
                BorderBrush = RowBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(0, 0, 0, 5)
            };

            var dp = new DockPanel();
            var btns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var showBtn = new Button
            {
                Content = "显示",
                Style = (Style)FindResource("TaoGlassButtonStyle"),
                Padding = new Thickness(8, 2, 8, 2),
                FontSize = 11,
                Margin = new Thickness(0, 0, 5, 0)
            };
            showBtn.Click += (_, _) => _services.SilentConsoles.RestoreSilencedWindow(item.Hwnd);

            var wlBtn = new Button
            {
                Content = "加白名单",
                Style = (Style)FindResource("TaoGlassButtonStyle"),
                Padding = new Thickness(8, 2, 8, 2),
                FontSize = 11
            };
            wlBtn.Click += (_, _) => _services.SilentConsoles.WhitelistAndRestoreWindow(item.Hwnd);

            btns.Children.Add(showBtn);
            btns.Children.Add(wlBtn);
            DockPanel.SetDock(btns, Dock.Right);
            dp.Children.Add(btns);

            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            info.Children.Add(new TextBlock { Text = $"{item.ProcessName} (父进程: {item.ParentProcessName})", FontSize = 11.5, Foreground = TextPrimary });
            if (!string.IsNullOrWhiteSpace(item.CommandLine))
            {
                info.Children.Add(new TextBlock { Text = item.CommandLine, FontSize = 10, Foreground = TextMuted, TextTrimming = TextTrimming.CharacterEllipsis });
            }
            dp.Children.Add(info);

            row.Child = dp;
            SilencedConsolesListPanel.Children.Add(row);
        }
    }

    private static void OpenExternalHttps(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    private static void SelectComboByTag(System.Windows.Controls.ComboBox cmb, string tag)
    {
        string normalized = string.Equals(tag, "sunset", StringComparison.OrdinalIgnoreCase) ? "rareflare" : tag;
        foreach (var obj in cmb.Items)
        {
            if (obj is ComboBoxItem item && string.Equals(item.Tag as string, normalized, StringComparison.OrdinalIgnoreCase))
            {
                cmb.SelectedItem = item;
                return;
            }
        }
        if (cmb.Items.Count > 0) cmb.SelectedIndex = 0;
    }

    private static SolidColorBrush FreezeBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    // ==================== EXTENSIONS & ICON PACKS ====================

    private void OnExtensionStatusChanged(ExtensionStatusSnapshot snap) =>
        Dispatcher.BeginInvoke(() => RenderExtensionStatus(snap));

    private void OnExtensionsChanged(ImmutableArray<InstalledExtensionInfo> _) =>
        Dispatcher.BeginInvoke(() =>
        {
            SyncIconPackSummaryUi(_services.Config.Current);
            RebuildExtensionsLists();
        });

    private void OnExtensionsCatalogChanged(ImmutableArray<ExtensionCatalogItem> _) =>
        Dispatcher.BeginInvoke(RebuildExtensionsLists);

    private void OnIconPackChanged() =>
        Dispatcher.BeginInvoke(() =>
        {
            SyncIconPackSummaryUi(_services.Config.Current);
            RebuildExtensionsLists();
        });

    private void SyncIconPackSummaryUi(TaoViewConfig cfg)
    {
        var active = _services.IconPacks.ActivePack;
        bool enabled = cfg.Extensions?.IconPackEnabled == true && active is not null;
        bool prevBinding = _isBinding;
        _isBinding = true;
        try
        {
            ChkGeneralIconPack.IsChecked = enabled;
            ChkExtensionsIconPackEnabled.IsChecked = enabled;
        }
        finally
        {
            _isBinding = prevBinding;
        }

        LblGeneralIconPackStatus.Text = enabled && active is not null
            ? $"已启用：{active.Manifest.Name} v{active.Manifest.Version}（{active.IconCount} 枚图标）"
            : (_services.Extensions.Installed.Any(e => string.Equals(e.Manifest.Kind, ExtensionKinds.IconPack, StringComparison.OrdinalIgnoreCase))
                ? "未启用 · 已安装本地图标包，点击即可切换"
                : "未启用 · 默认按需从发布仓库下载");
        UpdateIconStyleHint(cfg.General.IconStyle);

        string routeName = GitHubNotesSyncService.GetRouteDisplayName(cfg.NotesSync?.PreferredRoute);
        string customNote = string.Equals(cfg.NotesSync?.PreferredRoute, GitHubRouteIds.CustomProxy, StringComparison.OrdinalIgnoreCase) &&
                            !string.IsNullOrWhiteSpace(cfg.NotesSync?.CustomProxyBaseUrl)
            ? $" ({cfg.NotesSync.CustomProxyBaseUrl})"
            : string.Empty;
        LblExtensionsRouteInfo.Text = $"当前 GitHub 加速通道：{routeName}{customNote}";
    }

    private void OpenExtensionsTab_Click(object sender, RoutedEventArgs e) => SelectTab(SettingsTab.Extensions);

    private void OpenNotesRouteSettings_Click(object sender, RoutedEventArgs e) => SelectTab(SettingsTab.Widgets);

    private async void GeneralIconPackToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_isBinding) return;
        await HandleIconPackToggleAsync(ChkGeneralIconPack);
    }

    private async void ExtensionsIconPackToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_isBinding) return;
        await HandleIconPackToggleAsync(ChkExtensionsIconPackEnabled);
    }

    private async Task HandleIconPackToggleAsync(CheckBox toggle)
    {
        bool wantsOn = toggle.IsChecked == true;
        if (!wantsOn)
        {
            _services.IconPacks.DisableIconPack();
            return;
        }

        toggle.IsEnabled = false;
        try
        {
            var res = await _services.IconPacks.EnableOrDownloadDefaultPackAsync();
            if (!res.Succeeded)
            {
                bool prev = _isBinding;
                _isBinding = true;
                toggle.IsChecked = false;
                _isBinding = prev;
                TaoMotion.ShakeHorizontal(toggle);
                RenderExtensionStatus(new ExtensionStatusSnapshot(ExtensionOperationState.Error, res.Message, 0.0));
            }
        }
        finally
        {
            toggle.IsEnabled = true;
        }
    }

    private async void RefreshExtensionsCatalog_Click(object sender, RoutedEventArgs e)
    {
        await _services.Extensions.RefreshCatalogAsync();
    }

    private async void InstallLocalExtension_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择本地 TaoView 扩展包或图标包",
            Filter = "TaoView 扩展 / 图标包 (*.zip;extension.json;manifest.json)|*.zip;extension.json;manifest.json|所有文件 (*.*)|*.*",
            CheckFileExists = true
        };
        if (dlg.ShowDialog() != true) return;

        var res = await _services.Extensions.InstallFromLocalPathAsync(dlg.FileName, enableAfterInstall: true);
        if (!res.Succeeded)
        {
            RenderExtensionStatus(new ExtensionStatusSnapshot(ExtensionOperationState.Error, res.Message, 0.0));
        }
    }

    private void OpenExtensionsFolder_Click(object sender, RoutedEventArgs e)
    {
        _services.Extensions.OpenExtensionsFolder();
    }

    private void RenderExtensionStatus(ExtensionStatusSnapshot snap)
    {
        bool busy = snap.State is ExtensionOperationState.RefreshingCatalog
            or ExtensionOperationState.Downloading
            or ExtensionOperationState.Verifying
            or ExtensionOperationState.Installing;

        BtnRefreshExtensionsCatalog.IsEnabled = !busy;
        BtnInstallLocalExtension.IsEnabled = !busy;

        if (snap.State is ExtensionOperationState.Downloading or ExtensionOperationState.Verifying or ExtensionOperationState.Installing)
        {
            ExtensionsProgressBar.Value = Math.Clamp(snap.Progress * 100.0, 0.0, 100.0);
            ExtensionsProgressBar.Visibility = Visibility.Visible;
        }
        else
        {
            ExtensionsProgressBar.Visibility = Visibility.Collapsed;
        }

        if (!string.IsNullOrWhiteSpace(snap.StatusMessage) && snap.State != ExtensionOperationState.Idle)
        {
            ExtensionsStatusBanner.Visibility = Visibility.Visible;
            TxtExtensionsStatus.Text = snap.StatusMessage;
            if (snap.State == ExtensionOperationState.Error)
            {
                ExtensionsStatusBanner.Background = AmberBadgeBg;
                ExtensionsStatusBanner.BorderBrush = AmberBannerBorder;
                TxtExtensionsStatus.Foreground = AmberTextBrush;
            }
            else if (snap.State == ExtensionOperationState.Ready)
            {
                ExtensionsStatusBanner.Background = MintBadgeBg;
                ExtensionsStatusBanner.BorderBrush = RowBorder;
                TxtExtensionsStatus.Foreground = MintTextBrush;
            }
            else
            {
                ExtensionsStatusBanner.Background = InfoBannerBg;
                ExtensionsStatusBanner.BorderBrush = InfoBannerBorder;
                TxtExtensionsStatus.Foreground = TextPrimary;
            }
        }
        else
        {
            ExtensionsStatusBanner.Visibility = Visibility.Collapsed;
        }
    }

    private void RebuildExtensionsLists()
    {
        IconPacksListPanel.Children.Clear();
        NativeToolsListPanel.Children.Clear();

        var installedAll = _services.Extensions.Installed;
        var catalogAll = _services.Extensions.Catalog;

        BuildKindSection(IconPacksListPanel, ExtensionKinds.IconPack, installedAll, catalogAll);
        BuildKindSection(NativeToolsListPanel, ExtensionKinds.NativeTool, installedAll, catalogAll);
    }

    private void BuildKindSection(
        StackPanel host,
        string kind,
        ImmutableArray<InstalledExtensionInfo> installedAll,
        ImmutableArray<ExtensionCatalogItem> catalogAll)
    {
        var installed = installedAll.Where(e => string.Equals(e.Manifest.Kind, kind, StringComparison.OrdinalIgnoreCase)).ToList();
        var catalog = catalogAll.Where(c => string.Equals(c.Kind, kind, StringComparison.OrdinalIgnoreCase)).ToList();

        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in installed) if (seen.Add(e.Manifest.Id)) ids.Add(e.Manifest.Id);
        foreach (var c in catalog) if (seen.Add(c.Id)) ids.Add(c.Id);

        if (ids.Count == 0)
        {
            string emptyMsg = kind == ExtensionKinds.IconPack
                ? "暂未安装图标包，点击上方“刷新目录”在线下载，或使用“本地安装扩展…”导入图标包。"
                : "当前暂无已安装或已发布的原生扩展工具。未来可通过此扩展槽按需安装 Rust 文件管理器（file-manager）或任务管理器（task-manager）等原生模块。";
            host.Children.Add(new TextBlock
            {
                Text = emptyMsg,
                FontSize = 11.5,
                Foreground = TextMuted,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(2, 4, 2, 2)
            });
            return;
        }

        foreach (string id in ids)
        {
            var inst = installed.FirstOrDefault(e => e.Manifest.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            var cat = catalog.FirstOrDefault(c => c.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            host.Children.Add(CreateExtensionRowCard(kind, id, inst, cat));
        }
    }

    private Border CreateExtensionRowCard(
        string kind,
        string id,
        InstalledExtensionInfo? inst,
        ExtensionCatalogItem? cat)
    {
        string name = inst?.Manifest.Name ?? cat?.Name ?? id;
        string version = inst?.Manifest.Version ?? cat?.Version ?? "1.0.0";
        string author = !string.IsNullOrWhiteSpace(inst?.Manifest.Author) ? inst!.Manifest.Author : (cat?.Author ?? string.Empty);
        string repositoryUrl = !string.IsNullOrWhiteSpace(inst?.Manifest.RepositoryUrl) ? inst!.Manifest.RepositoryUrl : (cat?.RepositoryUrl ?? string.Empty);
        string license = !string.IsNullOrWhiteSpace(inst?.Manifest.License) ? inst!.Manifest.License : (cat?.License ?? string.Empty);
        string desc = !string.IsNullOrWhiteSpace(inst?.Manifest.Description) ? inst!.Manifest.Description : (cat?.Description ?? string.Empty);
        bool isInstalled = inst is not null;
        bool isEnabled = inst?.IsEnabled == true;
        bool hasUpdate = inst is not null && cat is not null &&
            UpdateService.CompareSemVer(cat.Version, inst.Manifest.Version) > 0;
        bool hasValidRepo = Uri.TryCreate(repositoryUrl, UriKind.Absolute, out var repoUri) &&
            string.Equals(repoUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);

        var row = new Border
        {
            Background = RowBg,
            BorderBrush = isEnabled ? InfoBannerBorder : RowBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 12, 14, 12),
            Margin = new Thickness(0, 0, 0, 10)
        };

        var dp = new DockPanel();
        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        if (hasValidRepo)
        {
            var repoBtn = new Button
            {
                Content = "仓库主页 ↗",
                Style = (Style)FindResource("TaoGlassButtonStyle"),
                Padding = new Thickness(10, 5, 10, 5),
                FontSize = 11.5,
                Margin = new Thickness(0, 0, 6, 0),
                ToolTip = repositoryUrl
            };
            repoBtn.Click += (_, _) =>
            {
                try { Process.Start(new ProcessStartInfo(repositoryUrl) { UseShellExecute = true }); }
                catch { }
            };
            actions.Children.Add(repoBtn);
        }

        if (!isInstalled && cat is not null)
        {
            var dlBtn = new Button
            {
                Content = "下载并启用",
                Style = (Style)FindResource("TaoPrimaryButtonStyle"),
                Padding = new Thickness(12, 5, 12, 5),
                FontSize = 11.5
            };
            dlBtn.Click += async (_, _) => await _services.Extensions.DownloadAndInstallAsync(id, enableAfterInstall: true);
            actions.Children.Add(dlBtn);
        }
        else if (isInstalled)
        {
            if (hasUpdate && cat is not null)
            {
                var updBtn = new Button
                {
                    Content = $"更新 v{cat.Version}",
                    Style = (Style)FindResource("TaoPrimaryButtonStyle"),
                    Padding = new Thickness(10, 5, 10, 5),
                    FontSize = 11.5,
                    Margin = new Thickness(0, 0, 6, 0)
                };
                updBtn.Click += async (_, _) => await _services.Extensions.DownloadAndInstallAsync(id, enableAfterInstall: isEnabled);
                actions.Children.Add(updBtn);
            }

            if (string.Equals(kind, ExtensionKinds.NativeTool, StringComparison.OrdinalIgnoreCase) && isEnabled)
            {
                var runBtn = new Button
                {
                    Content = "启动",
                    Style = (Style)FindResource("TaoGlassButtonStyle"),
                    Padding = new Thickness(10, 5, 10, 5),
                    FontSize = 11.5,
                    Margin = new Thickness(0, 0, 6, 0)
                };
                runBtn.Click += (_, _) => _services.Extensions.LaunchToolExtension(id);
                actions.Children.Add(runBtn);
            }

            var toggleBtn = new Button
            {
                Content = isEnabled ? "停用" : "启用",
                Style = (Style)FindResource(isEnabled ? "TaoGlassButtonStyle" : "TaoPrimaryButtonStyle"),
                Padding = new Thickness(11, 5, 11, 5),
                FontSize = 11.5,
                Margin = new Thickness(0, 0, 6, 0)
            };
            toggleBtn.Click += (_, _) => _services.Extensions.SetExtensionEnabled(id, !isEnabled);
            actions.Children.Add(toggleBtn);

            var removeBtn = new Button
            {
                Content = "移除",
                Style = (Style)FindResource("TaoGlassButtonStyle"),
                Padding = new Thickness(10, 5, 10, 5),
                FontSize = 11.5,
                Foreground = TextMuted
            };
            removeBtn.Click += (_, _) => TaoMotion.ArmOrExecute(removeBtn, "确认移除", () => _services.Extensions.UninstallExtension(id));
            actions.Children.Add(removeBtn);
        }

        DockPanel.SetDock(actions, Dock.Right);
        dp.Children.Add(actions);

        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        titleRow.Children.Add(new TextBlock
        {
            Text = name,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = TextPrimary,
            VerticalAlignment = VerticalAlignment.Center
        });
        titleRow.Children.Add(new Border
        {
            Background = isEnabled ? MintBadgeBg : MutedBadgeBg,
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(6, 1.5, 6, 1.5),
            Margin = new Thickness(8, 0, 0, 0),
            Child = new TextBlock
            {
                Text = isEnabled ? "已启用" : (isInstalled ? "已安装" : "可下载"),
                FontSize = 10,
                Foreground = isEnabled ? MintTextBrush : TextMuted
            }
        });
        if (!string.IsNullOrWhiteSpace(license))
        {
            titleRow.Children.Add(new Border
            {
                Background = MutedBadgeBg,
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(6, 1.5, 6, 1.5),
                Margin = new Thickness(6, 0, 0, 0),
                Child = new TextBlock
                {
                    Text = license,
                    FontSize = 10,
                    Foreground = TextMuted
                }
            });
        }
        info.Children.Add(titleRow);

        var metaParts = new List<string> { $"v{version}" };
        if (!string.IsNullOrWhiteSpace(author)) metaParts.Add($"原作者 {author}");
        if (string.Equals(kind, ExtensionKinds.NativeTool, StringComparison.OrdinalIgnoreCase))
        {
            string actMode = ExtensionActivationModes.Normalize(inst?.Manifest.ActivationMode ?? cat?.ActivationMode);
            string actLabel = actMode switch
            {
                ExtensionActivationModes.Toggle => "单实例切换",
                ExtensionActivationModes.IpcCommand => "管道联动",
                ExtensionActivationModes.Launch => "独立多开",
                _ => "单实例前置"
            };
            metaParts.Add(actLabel);
        }
        var perms = inst?.Manifest.Permissions ?? cat?.Permissions;
        if (perms is { Count: > 0 })
            metaParts.Add($"权限: {string.Join(", ", perms)}");
        int iconCount = inst?.IconCount ?? cat?.IconCount ?? 0;
        if (iconCount > 0) metaParts.Add($"{iconCount} 枚图标");
        long sizeBytes = inst?.DiskSizeBytes ?? cat?.SizeBytes ?? 0;
        if (sizeBytes > 0) metaParts.Add($"{sizeBytes / (1024.0 * 1024.0):F1} MB");

        info.Children.Add(new TextBlock
        {
            Text = string.Join(" · ", metaParts),
            FontSize = 11,
            Foreground = TextMuted,
            Margin = new Thickness(0, 3, 0, 0)
        });

        if (!string.IsNullOrWhiteSpace(desc))
        {
            info.Children.Add(new TextBlock
            {
                Text = desc,
                FontSize = 11,
                Foreground = TextMuted,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 3, 0, 0)
            });
        }

        if (hasValidRepo)
        {
            var repoLink = new TextBlock
            {
                Text = $"开源仓库：{repositoryUrl}",
                FontSize = 10.5,
                Foreground = TextMuted,
                Cursor = Cursors.Hand,
                Margin = new Thickness(0, 3, 0, 0),
                ToolTip = $"在浏览器打开 {repositoryUrl}"
            };
            repoLink.MouseLeftButtonUp += (_, _) =>
            {
                try { Process.Start(new ProcessStartInfo(repositoryUrl) { UseShellExecute = true }); }
                catch { }
            };
            info.Children.Add(repoLink);
        }

        if (isInstalled && string.Equals(kind, ExtensionKinds.IconPack, StringComparison.OrdinalIgnoreCase))
        {
            var previews = _services.IconPacks.GetPreviewIcons(id, 6);
            if (previews.Count > 0)
            {
                var strip = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
                foreach (var src in previews)
                {
                    var img = new System.Windows.Controls.Image
                    {
                        Source = src,
                        Width = 26,
                        Height = 26,
                        Margin = new Thickness(0, 0, 6, 0),
                        Stretch = System.Windows.Media.Stretch.Uniform
                    };
                    System.Windows.Media.RenderOptions.SetBitmapScalingMode(img, System.Windows.Media.BitmapScalingMode.HighQuality);
                    strip.Children.Add(img);
                }
                info.Children.Add(strip);
            }
        }

        dp.Children.Add(info);
        row.Child = dp;
        return row;
    }

    // ==================== Native Local AI Quota Settings ====================

    private void BindAiQuotaSection(TaoViewConfig cfg)
    {
        ChkAiQuotaEnabled.IsChecked = cfg.AiQuota.Enabled;
        ChkAiQuotaTopBar.IsChecked = cfg.TopBar.ShowAiQuota;
        SelectComboByTag(CmbAiQuotaDisplayMode, cfg.AiQuota.DisplayMode);
        SelectComboByTag(CmbAiQuotaPollInterval, cfg.AiQuota.PollIntervalSeconds.ToString());
        RebuildAiQuotaProvidersList(cfg);
    }

    private void RebuildAiQuotaProvidersList(TaoViewConfig cfg)
    {
        AiQuotaProvidersPanel.Children.Clear();
        var enabledSet = new HashSet<string>(cfg.AiQuota.EnabledProviders ?? new List<string>(), StringComparer.OrdinalIgnoreCase);

        foreach (var desc in _services.AiQuota.SupportedProviders)
        {
            var probe = _services.AiQuota.ProbeProviderAuth(desc.Id);
            bool isOn = enabledSet.Contains(desc.Id);
            bool hasDpapi = _services.AiQuota.HasProviderApiKey(desc.Id);

            var card = new Border
            {
                Background = RowBg,
                BorderBrush = isOn ? InfoBannerBorder : RowBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(0, 0, 0, 8)
            };

            var stack = new StackPanel();
            var top = new DockPanel();

            var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var testBtn = new Button
            {
                Content = "测试",
                Style = (Style)FindResource("TaoGlassButtonStyle"),
                Padding = new Thickness(9, 4, 9, 4),
                FontSize = 11,
                Margin = new Thickness(0, 0, 6, 0)
            };
            var dashBtn = new Button
            {
                Content = "官网 ↗",
                Style = (Style)FindResource("TaoGlassButtonStyle"),
                Padding = new Thickness(9, 4, 9, 4),
                FontSize = 11,
                Margin = new Thickness(0, 0, 8, 0),
                ToolTip = desc.DashboardUrl
            };
            string pid = desc.Id;
            dashBtn.Click += (_, _) => _services.AiQuota.OpenProviderDashboard(pid);

            var toggle = new CheckBox
            {
                IsChecked = isOn,
                Style = (Style)FindResource("TaoToggleSwitchStyle")
            };
            toggle.Click += (_, _) =>
            {
                bool check = toggle.IsChecked == true;
                _services.Config.Update(c =>
                {
                    c.AiQuota ??= new AiQuotaSettings();
                    c.AiQuota.EnabledProviders.RemoveAll(x => x.Equals(pid, StringComparison.OrdinalIgnoreCase));
                    if (check) c.AiQuota.EnabledProviders.Add(pid);
                });
                if (check && _services.AiQuota.IsActive) _services.AiQuota.RefreshNow(force: true);
            };

            right.Children.Add(testBtn);
            right.Children.Add(dashBtn);
            right.Children.Add(toggle);
            DockPanel.SetDock(right, Dock.Right);
            top.Children.Add(right);

            var titleStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            titleStack.Children.Add(new TextBlock { Text = desc.Name, FontSize = 12.5, FontWeight = FontWeights.SemiBold, Foreground = TextPrimary, VerticalAlignment = VerticalAlignment.Center });

            string srcLabel = probe.Source switch
            {
                NativeAiAuthSource.CliFile => "本机 CLI",
                NativeAiAuthSource.Env => $"环境变量 ({probe.EnvVarHint})",
                NativeAiAuthSource.Dpapi => "加密密钥",
                _ => probe.CliInstalled ? "已装 CLI 未登录" : "未配置"
            };
            titleStack.Children.Add(new Border
            {
                Background = probe.HasCredential ? MintBadgeBg : MutedBadgeBg,
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(6, 1.5, 6, 1.5),
                Margin = new Thickness(8, 0, 0, 0),
                Child = new TextBlock { Text = srcLabel, FontSize = 10, Foreground = probe.HasCredential ? MintTextBrush : TextMuted }
            });
            if (!string.IsNullOrWhiteSpace(probe.MaskedAccount))
            {
                titleStack.Children.Add(new TextBlock { Text = probe.MaskedAccount, FontSize = 10.5, Foreground = TextMuted, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
            }
            top.Children.Add(titleStack);
            stack.Children.Add(top);

            var statusTb = new TextBlock { Text = string.Empty, FontSize = 10.5, Foreground = TextMuted, Margin = new Thickness(0, 4, 0, 0), Visibility = Visibility.Collapsed };
            testBtn.Click += async (_, _) =>
            {
                testBtn.IsEnabled = false;
                statusTb.Visibility = Visibility.Visible;
                statusTb.Foreground = TextMuted;
                statusTb.Text = "正在测试连接…";
                try
                {
                    var (ok, summary) = await _services.AiQuota.TestProviderConnectionAsync(pid);
                    statusTb.Foreground = ok ? MintTextBrush : AmberTextBrush;
                    statusTb.Text = summary;
                }
                finally
                {
                    testBtn.IsEnabled = true;
                }
            };

            var keyRow = new DockPanel { Margin = new Thickness(0, 7, 0, 0) };
            var keyActions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6, 0, 0, 0) };
            var pwd = new PasswordBox
            {
                Style = (Style)FindResource("TaoGlassPasswordBoxStyle"),
                ToolTip = hasDpapi ? "已保存本机 DPAPI 加密密钥，输入新密钥可覆盖" : $"可选：输入 {desc.EnvVarHint}（本机 DPAPI 加密保存）"
            };
            var saveKeyBtn = new Button { Content = "保存", Style = (Style)FindResource("TaoGlassButtonStyle"), Padding = new Thickness(9, 4, 9, 4), FontSize = 11 };
            var clearKeyBtn = new Button { Content = "清除", Style = (Style)FindResource("TaoGlassButtonStyle"), Padding = new Thickness(8, 4, 8, 4), FontSize = 11, Margin = new Thickness(4, 0, 0, 0), IsEnabled = hasDpapi };
            saveKeyBtn.Click += (_, _) =>
            {
                if (_services.AiQuota.SaveProviderApiKey(pid, pwd.Password))
                {
                    pwd.Password = string.Empty;
                    statusTb.Visibility = Visibility.Visible;
                    statusTb.Foreground = MintTextBrush;
                    statusTb.Text = "密钥已在本机 DPAPI 加密保存";
                }
            };
            clearKeyBtn.Click += (_, _) =>
            {
                _services.AiQuota.ClearProviderApiKey(pid);
                pwd.Password = string.Empty;
                statusTb.Visibility = Visibility.Visible;
                statusTb.Foreground = TextMuted;
                statusTb.Text = "已清除本机保存的密钥";
            };
            keyActions.Children.Add(saveKeyBtn);
            keyActions.Children.Add(clearKeyBtn);
            DockPanel.SetDock(keyActions, Dock.Right);
            keyRow.Children.Add(keyActions);
            keyRow.Children.Add(pwd);
            stack.Children.Add(keyRow);
            stack.Children.Add(statusTb);

            card.Child = stack;
            AiQuotaProvidersPanel.Children.Add(card);
        }
    }

    private void SaveAiQuotaToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_isBinding) return;
        bool on = ChkAiQuotaEnabled.IsChecked == true;
        _services.Config.Update(c =>
        {
            c.AiQuota ??= new AiQuotaSettings();
            c.AiQuota.Enabled = on;
        });
        if (on) _services.AiQuota.RefreshNow(force: true);
    }

    private void SaveAiQuotaTopBarMirror_Click(object sender, RoutedEventArgs e)
    {
        if (_isBinding) return;
        bool on = ChkAiQuotaTopBar.IsChecked == true;
        _services.Config.Update(c =>
        {
            c.TopBar.ShowAiQuota = on;
            if (on)
            {
                c.AiQuota ??= new AiQuotaSettings();
                c.AiQuota.Enabled = true;
            }
        });
        if (on) _services.AiQuota.RefreshNow(force: true);
    }

    private void CmbAiQuotaOptions_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isBinding || !IsLoaded) return;
        string mode = (CmbAiQuotaDisplayMode.SelectedItem as ComboBoxItem)?.Tag as string ?? "Remaining";
        int interval = int.TryParse((CmbAiQuotaPollInterval.SelectedItem as ComboBoxItem)?.Tag as string, out int s) ? s : 300;
        _services.Config.Update(c =>
        {
            c.AiQuota ??= new AiQuotaSettings();
            c.AiQuota.DisplayMode = mode;
            c.AiQuota.PollIntervalSeconds = Math.Clamp(interval, 60, 1800);
        });
    }

    private void AiQuotaRefreshNow_Click(object sender, RoutedEventArgs e)
    {
        _services.AiQuota.RefreshNow(force: true);
        TaoMotion.FlashButtonFeedback(BtnAiQuotaRefreshNow, "已刷新");
    }
}
