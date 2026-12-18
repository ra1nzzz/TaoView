using System.Windows;
using System.Windows.Controls;
using TaoView.Controls;
using TaoView.Controls.Motion;
using TaoView.Models;
using TaoView.Native;
using TaoView.Services;
using Brushes = System.Windows.Media.Brushes;
using Button = System.Windows.Controls.Button;
using Orientation = System.Windows.Controls.Orientation;

namespace TaoView.Views;

/// <summary>
/// First-run explainer (F4): TaoView takes over the desktop shell by default (hides the native
/// taskbar and desktop icons, reserves the top work area), so the very first launch must say
/// what changed, how to revert it in one click, and the two or three gestures worth knowing.
/// Shown exactly once; every control inside also lives in the settings center afterwards.
/// </summary>
public sealed class FirstRunWindow : Window
{
    private readonly ITaoViewServices _services;

    public FirstRunWindow(ITaoViewServices services)
    {
        _services = services;
        Title = "欢迎使用 TaoView";
        Width = 460;
        SizeToContent = SizeToContent.Height;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        ShowInTaskbar = false;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        System.Windows.Automation.AutomationProperties.SetName(this, "欢迎使用 TaoView 首次启动说明");

        var root = new StackPanel();
        root.Children.Add(new TextBlock
        {
            Text = "TaoView 已接管你的桌面",
            FontSize = TaoTokens.TypeTitle,
            FontWeight = FontWeights.SemiBold,
            Foreground = TaoBrushes.TextPrimary,
            Margin = new Thickness(0, 0, 0, 8)
        });
        root.Children.Add(new TextBlock
        {
            Text = "默认情况下，TaoView 会隐藏 Windows 原生任务栏与桌面图标，并在顶部预留状态栏区域。这些改动都可以随时还原——设置中心左下角有一键“安全退出并恢复原生桌面”。",
            FontSize = TaoTokens.TypeBody,
            Foreground = TaoBrushes.TextStrong,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 20,
            Margin = new Thickness(0, 0, 0, 12)
        });
        root.Children.Add(new TextBlock
        {
            Text = "两个值得知道的手势：在桌面直接打字即可搜索文件；按住 Alt 滚动滚轮可以翻转桌面页面。",
            FontSize = TaoTokens.TypeBody,
            Foreground = TaoBrushes.TextStrong,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 20,
            Margin = new Thickness(0, 0, 0, 14)
        });

        var cfg = _services.Config.Current;
        var togglesStack = new StackPanel();
        togglesStack.Children.Add(MakeToggle("保留顶部状态栏与工作区预留", cfg.TopBar.Enabled && cfg.TopBar.ReserveWorkArea,
            v => _services.Config.Update(c =>
            {
                c.TopBar.Enabled = v;
                c.TopBar.ReserveWorkArea = v;
            })));
        togglesStack.Children.Add(MakeToggle("隐藏原生任务栏", cfg.General.HideNativeTaskbar,
            v => _services.Config.Update(c => c.General.HideNativeTaskbar = v)));
        togglesStack.Children.Add(MakeToggle("隐藏原生桌面图标", cfg.DesktopZones.HideNativeDesktopIcons,
            v => _services.Config.Update(c => c.DesktopZones.HideNativeDesktopIcons = v)));
        root.Children.Add(new Border
        {
            Background = TryFindResource("TaoGlassSubtleFillBrush") as System.Windows.Media.Brush,
            BorderBrush = TryFindResource("TaoGlassBorderSubtleBrush") as System.Windows.Media.Brush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(TaoTokens.RadiusMd),
            Padding = new Thickness(14, 6, 14, 6),
            Child = togglesStack
        });

        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        var settingsBtn = new Button
        {
            Content = "打开设置中心",
            Style = TryFindResource("TaoGlassButtonStyle") as Style,
            Padding = new Thickness(13, 6, 13, 6),
            Margin = new Thickness(0, 0, 10, 0)
        };
        settingsBtn.Click += (_, _) => { MarkSeen(); _services.Shell.OpenSettings(SettingsTab.General); Close(); };
        var startBtn = new Button
        {
            Content = "开始使用",
            Style = TryFindResource("TaoPrimaryButtonStyle") as Style,
            Padding = new Thickness(15, 6, 15, 6),
            MinWidth = 88,
            IsDefault = true
        };
        startBtn.Click += (_, _) => { MarkSeen(); Close(); };
        footer.Children.Add(settingsBtn);
        footer.Children.Add(startBtn);
        root.Children.Add(footer);

        bool isLiquid = ThemeManager.CurrentIsLiquidGlass;
        var shell = new Border
        {
            Margin = new Thickness(18, 14, 18, 22),
            Background = FrostedNoiseHelper.GetL3ModalSurfaceBrush(isLiquid, FrostedNoiseHelper.ActiveGlassOpacity),
            BorderBrush = isLiquid ? FrostedNoiseHelper.GetL1RimBrush(true) : TryFindResource("TaoGlassModalBorderBrush") as System.Windows.Media.Brush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(isLiquid ? 20 : TaoTokens.RadiusLg),
            Padding = new Thickness(20, 18, 20, 16),
            Effect = TryFindResource("TaoPopupShadow") as System.Windows.Media.Effects.Effect,
            Child = root
        };
        TaoMotion.ApplyHighContrastFallback(shell);
        Content = shell;
        TaoMotion.EnableWindowExit(this, shell);
        Loaded += (_, _) =>
        {
            TaoMotion.ClampWindowToWorkArea(this);
            TaoMotion.PlayEnter(shell, fromOffsetX: 0, fromOffsetY: -6, fromScale: 0.975, duration: TaoDuration.Snappy);
            startBtn.Focus();
        };
        Closed += (_, _) => MarkSeen();
    }

    private DockPanel MakeToggle(string label, bool initial, Action<bool> apply)
    {
        var row = new DockPanel
        {
            LastChildFill = true,
            Margin = new Thickness(0, 6, 0, 6)
        };
        var toggle = new CheckBox
        {
            Style = TryFindResource("TaoToggleSwitchStyle") as Style,
            IsChecked = initial,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0)
        };
        System.Windows.Automation.AutomationProperties.SetName(toggle, label);
        toggle.Click += (_, _) => apply(toggle.IsChecked == true);
        DockPanel.SetDock(toggle, System.Windows.Controls.Dock.Right);
        row.Children.Add(toggle);
        row.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = TaoTokens.TypeBody,
            Foreground = TaoBrushes.TextPrimary,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        });
        return row;
    }

    private void MarkSeen()
    {
        try
        {
            if (!_services.Config.Current.General.HasSeenWelcome)
                _services.Config.Update(c => c.General.HasSeenWelcome = true);
        }
        catch { }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        DwmGlassHelper.ApplyWin11DarkMode(DwmGlassHelper.GetHwnd(this), true);
    }
}
