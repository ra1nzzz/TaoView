using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using TaoView.Controls;
using TaoView.Models;
using TaoView.Native;
using TaoView.Services;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using HorizontalAlignment = System.Windows.HorizontalAlignment;

namespace TaoView.Views;

public partial class TopBarWindow : Window
{
    private readonly ITaoViewServices _services;
    private readonly DispatcherTimer _clockTimer;
    private DateTime _calendarMonth = new(DateTime.Today.Year, DateTime.Today.Month, 1);
    private string _lastTimeText = string.Empty;
    private string _lastDateText = string.Empty;
    private bool _isSyncingVolumeSlider;
    private int _currentVolume = 50;

    private static readonly Brush TodayCellBg = FreezeBrush(Color.FromArgb(0x61, 0xFF, 0xFF, 0xFF));
    private static readonly Brush TodayCellBorder = FreezeBrush(Color.FromArgb(0x88, 0x3D, 0x7F, 0xFF));
    private static readonly Brush OtherMonthFg = FreezeBrush(Color.FromArgb(0x45, 0xFF, 0xFF, 0xFF));
    private static readonly Brush PrimaryFg = FreezeBrush(Color.FromRgb(0xFF, 0xFF, 0xFF));
    private static readonly Brush SecondaryFg = FreezeBrush(Color.FromArgb(0xB3, 0xFF, 0xFF, 0xFF));
    private static readonly Brush MutedFg = FreezeBrush(Color.FromArgb(0x73, 0xFF, 0xFF, 0xFF));
    private static readonly Brush AccentFg = FreezeBrush(Color.FromRgb(0x3D, 0x7F, 0xFF));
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
        ApplyActiveWindowIcon(_services.Windows.RunningWindows);
        UpdateClock();

        _services.Config.ConfigChanged += OnConfigChanged;
        _services.SystemMonitor.MetricsUpdated += OnMetricsUpdated;
        _services.Windows.WindowsChanged += OnWindowsChanged;
        _services.Shell.PrimaryDisplayChanged += OnPrimaryDisplayChanged;
        _services.Shell.StatusChanged += OnStatusChanged;

        _clockTimer.Start();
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
        _services.Config.ConfigChanged -= OnConfigChanged;
        _services.SystemMonitor.MetricsUpdated -= OnMetricsUpdated;
        _services.Windows.WindowsChanged -= OnWindowsChanged;
        _services.Shell.PrimaryDisplayChanged -= OnPrimaryDisplayChanged;
        _services.Shell.StatusChanged -= OnStatusChanged;
        base.OnClosed(e);
    }

    private void OnConfigChanged(TaoViewConfig cfg) => Dispatcher.BeginInvoke(() => ApplyConfig(cfg));
    private void OnMetricsUpdated(SystemMetrics m) => Dispatcher.BeginInvoke(() => ApplyMetrics(m));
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
    }

    private void ApplyConfig(TaoViewConfig cfg)
    {
        var tb = cfg.TopBar;
        Height = Math.Clamp(tb.Height, 26, 48);
        Visibility = tb.Enabled ? Visibility.Visible : Visibility.Collapsed;

        string brand = string.IsNullOrWhiteSpace(tb.BrandText) ? "TAOVIEW" : tb.BrandText.Trim().ToUpperInvariant();
        BrandTextBlock.Text = brand;
        PopupBrandTitle.Text = brand;
        HubFluidOrb.Palette = cfg.General.FluidOrbPalette;

        ActiveWindowPanel.Visibility = tb.ShowActiveWindow ? Visibility.Visible : Visibility.Collapsed;
        ActiveWinDivider.Visibility = tb.ShowActiveWindow ? Visibility.Visible : Visibility.Collapsed;
        ClockButton.Visibility = tb.ShowClock ? Visibility.Visible : Visibility.Collapsed;
        SystemStatsButton.Visibility = tb.ShowSystemStats ? Visibility.Visible : Visibility.Collapsed;
        VolumeButton.Visibility = tb.ShowVolume ? Visibility.Visible : Visibility.Collapsed;
        ImeButton.Visibility = tb.ShowImeIndicator ? Visibility.Visible : Visibility.Collapsed;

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

        byte alpha = (byte)Math.Clamp((int)(cfg.General.GlassOpacity * 215), 130, 225);
        BarSurface.Background = FreezeBrush(Color.FromArgb(alpha, 0x14, 0x14, 0x16));

        UpdateClock();
    }

    private void UpdateStatusHints(AppRuntimeStatus status)
    {
        PopupStatusSub.Text = $"v{status.Version} · 内存 {status.WorkingSetMb:F0} MB";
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
        VolumePercentText.Text = m.IsMuted ? "静音" : $"{m.VolumePercent}%";

        PopupVolumeLabel.Text = $"{m.VolumePercent}%";
        if (!VolumeSlider.IsMouseCaptureWithin)
        {
            _isSyncingVolumeSlider = true;
            VolumeSlider.Value = m.VolumePercent;
            _isSyncingVolumeSlider = false;
        }

        ImeTextBlock.Text = string.IsNullOrWhiteSpace(m.Ime.ShortLabel) ? "EN" : m.Ime.ShortLabel;
    }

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
            ActiveTitleSepText.Visibility = Visibility.Visible;
            ActiveWindowTitleText.Text = MiddleTruncate(windowTitle, 24);
            ActiveWindowTitleText.Visibility = Visibility.Visible;
        }
        else
        {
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
                CornerRadius = new CornerRadius(8),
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
                FontSize = 12,
                FontWeight = isToday ? FontWeights.Bold : FontWeights.Normal,
                Foreground = isToday ? PrimaryFg : (isCurrentMonth ? PrimaryFg : OtherMonthFg),
                HorizontalAlignment = HorizontalAlignment.Center
            });
            stack.Children.Add(new TextBlock
            {
                Text = LunarCalendarHelper.GetShortLunarDay(day),
                FontSize = 9.5,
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
        if (BrandMenuPopup != keep) BrandMenuPopup.IsOpen = false;
        if (CalendarPopup != keep) CalendarPopup.IsOpen = false;
        if (VolumePopup != keep) VolumePopup.IsOpen = false;
    }

    // ==================== Event Handlers ====================

    private void BrandButton_Click(object sender, RoutedEventArgs e)
    {
        bool open = !BrandMenuPopup.IsOpen;
        CloseAllPopupsExcept(BrandMenuPopup);
        if (open)
        {
            UpdateStatusHints(_services.Shell.GetStatus());
        }
        BrandMenuPopup.IsOpen = open;
    }

    private void BrandMenuPopup_Opened(object? sender, EventArgs e)
    {
        // FluidOrb animates at 60 FPS strictly ONLY while the Space Hub popup is visible!
        HubFluidOrb.IsAnimating = true;
    }

    private void BrandMenuPopup_Closed(object? sender, EventArgs e)
    {
        HubFluidOrb.IsAnimating = false;
    }

    private void HubFluidOrb_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        string next = HubFluidOrb.CyclePalette();
        _services.Config.Update(c =>
        {
            c.General.FluidOrbPalette = next;
            c.Wallpaper.Palette = next;
        });
    }

    private void ClockButton_Click(object sender, RoutedEventArgs e)
    {
        bool open = !CalendarPopup.IsOpen;
        CloseAllPopupsExcept(CalendarPopup);
        if (open)
        {
            _calendarMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
            BuildCalendarGrid();
        }
        CalendarPopup.IsOpen = open;
    }

    private void CalPrevMonth_Click(object sender, RoutedEventArgs e)
    {
        _calendarMonth = _calendarMonth.AddMonths(-1);
        BuildCalendarGrid();
    }

    private void CalNextMonth_Click(object sender, RoutedEventArgs e)
    {
        _calendarMonth = _calendarMonth.AddMonths(1);
        BuildCalendarGrid();
    }

    private void CalToday_Click(object sender, RoutedEventArgs e)
    {
        _calendarMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        BuildCalendarGrid();
    }

    private void SystemStatsButton_Click(object sender, RoutedEventArgs e) => _services.SystemMonitor.OpenSystemControl("taskmgr");
    private void WallpaperToggleBtn_Click(object sender, RoutedEventArgs e) => _services.Shell.ToggleModule("wallpaper");
    private void WidgetsToggleBtn_Click(object sender, RoutedEventArgs e) => _services.Shell.ToggleModule("widgets");
    private void NativeIconsToggleBtn_Click(object sender, RoutedEventArgs e) => _services.Shell.ToggleModule("zones");
    private void ImeButton_Click(object sender, RoutedEventArgs e) => _services.SystemMonitor.ToggleIme();
    private void SettingsButton_Click(object sender, RoutedEventArgs e) => _services.Shell.OpenSettings(SettingsTab.General);

    private void VolumeButton_Click(object sender, RoutedEventArgs e)
    {
        bool open = !VolumePopup.IsOpen;
        CloseAllPopupsExcept(VolumePopup);
        VolumePopup.IsOpen = open;
    }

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
        _services.SystemMonitor.SetVolume(pct);
    }

    private void MenuOpenSettings_Click(object sender, RoutedEventArgs e)
    {
        BrandMenuPopup.IsOpen = false;
        _services.Shell.OpenSettings(SettingsTab.General);
    }

    private void MenuToggleWidgets_Click(object sender, RoutedEventArgs e)
    {
        BrandMenuPopup.IsOpen = false;
        _services.Shell.ToggleModule("widgets");
    }

    private void MenuToggleWallpaper_Click(object sender, RoutedEventArgs e)
    {
        BrandMenuPopup.IsOpen = false;
        _services.Shell.ToggleModule("wallpaper");
    }

    private void MenuToggleNativeIcons_Click(object sender, RoutedEventArgs e)
    {
        BrandMenuPopup.IsOpen = false;
        _services.Shell.ToggleModule("nativeicons");
    }

    private void MenuReattach_Click(object sender, RoutedEventArgs e)
    {
        BrandMenuPopup.IsOpen = false;
        _services.Shell.ReattachDesktopLayers();
    }

    private void MenuSafeExit_Click(object sender, RoutedEventArgs e)
    {
        BrandMenuPopup.IsOpen = false;
        _services.Shell.SafeExitAndRestore();
    }

    private static SolidColorBrush FreezeBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
