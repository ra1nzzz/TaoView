using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using TaoView.Controls;
using TaoView.Controls.Motion;
using TaoView.Models;
using TaoView.Native;
using Brushes = System.Windows.Media.Brushes;
using Button = System.Windows.Controls.Button;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Orientation = System.Windows.Controls.Orientation;

namespace TaoView.Views;

/// <summary>
/// Themed replacement for the native MessageBox: a small L3 glass modal that follows the active
/// MagicTheme / LiquidGlass material, honors High Contrast and Reduce Motion, and maps Enter / Esc
/// to the confirm / cancel buttons.
/// </summary>
public sealed class TaoMessageDialog : Window
{
    private bool _confirmed;

    private TaoMessageDialog(string title, string message, string confirmText, string? cancelText, bool danger)
    {
        Title = title;
        Width = 420;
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
        FontFamily = TryFindResource("TaoFontFamily") as System.Windows.Media.FontFamily;
        System.Windows.Automation.AutomationProperties.SetName(this, title);

        var root = new StackPanel();
        root.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = TaoTokens.TypeTitle,
            FontWeight = FontWeights.SemiBold,
            Foreground = TaoBrushes.TextPrimary,
            Margin = new Thickness(0, 0, 0, 8)
        });
        root.Children.Add(new TextBlock
        {
            Text = message,
            FontSize = TaoTokens.TypeBody,
            Foreground = TaoBrushes.TextStrong,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 20,
            Margin = new Thickness(0, 0, 0, 18)
        });

        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        if (cancelText is not null)
        {
            var cancelBtn = new Button
            {
                Content = cancelText,
                Style = TryFindResource("TaoGlassButtonStyle") as Style,
                Padding = new Thickness(14, 6, 14, 6),
                MinWidth = 72,
                Margin = new Thickness(0, 0, 10, 0),
                IsCancel = true
            };
            cancelBtn.Click += (_, _) => Close();
            footer.Children.Add(cancelBtn);
        }

        var confirmBtn = new Button
        {
            Content = confirmText,
            Style = TryFindResource(danger ? "TaoDangerButtonStyle" : "TaoPrimaryButtonStyle") as Style,
            Padding = new Thickness(15, 6, 15, 6),
            MinWidth = 88,
            IsDefault = !danger,
            IsCancel = cancelText is null
        };
        confirmBtn.Click += (_, _) => { _confirmed = true; Close(); };
        footer.Children.Add(confirmBtn);
        root.Children.Add(footer);

        bool isLiquid = TaoView.Services.ThemeManager.CurrentIsLiquidGlass;
        double corner = isLiquid ? 20 : TaoTokens.RadiusLg;
        UIElement body = root;
        if (isLiquid)
        {
            var host = new Grid();
            host.Children.Add(root);
            host.Children.Add(new GlisseRimOverlay
            {
                Margin = new Thickness(-18, -16, -18, -16),
                CornerRadius = corner,
                Exponent = 2.8,
                Shine = 0.46,
                Dispersion = 0.62,
                EdgeAlpha = 0.22,
                DrawTopDomeSheen = true
            });
            body = host;
        }

        var shell = new Border
        {
            Margin = new Thickness(18, 14, 18, 22),
            Background = FrostedNoiseHelper.GetL3ModalSurfaceBrush(isLiquid, FrostedNoiseHelper.ActiveGlassOpacity),
            BorderBrush = isLiquid ? FrostedNoiseHelper.GetL1RimBrush(true) : TryFindResource("TaoGlassModalBorderBrush") as System.Windows.Media.Brush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(corner),
            Padding = new Thickness(18, 16, 18, 16),
            Effect = TryFindResource("TaoPopupShadow") as System.Windows.Media.Effects.Effect,
            Child = body
        };
        TaoMotion.ApplyHighContrastFallback(shell);
        Content = shell;
        TaoMotion.EnableWindowExit(this, shell);
        Loaded += (_, _) =>
        {
            TaoMotion.ClampWindowToWorkArea(this);
            TaoMotion.PlayEnter(shell, fromOffsetX: 0, fromOffsetY: -6, fromScale: 0.975, duration: TaoDuration.Snappy);
            // Destructive prompts start on Cancel so a stray Enter never confirms them.
            (danger && footer.Children.Count > 1 ? footer.Children[0] : confirmBtn).Focus();
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        DwmGlassHelper.ApplyWin11DarkMode(DwmGlassHelper.GetHwnd(this), true);
    }

    /// <summary>Asks a yes/no question. Returns true only when the user picks the confirm button.</summary>
    public static bool Confirm(Window? owner, string title, string message, string confirmText = "确定", string cancelText = "取消", bool danger = false)
        => ShowCore(owner, new TaoMessageDialog(title, message, confirmText, cancelText, danger));

    /// <summary>Shows a single-button notice.</summary>
    public static void Inform(Window? owner, string title, string message, string closeText = "知道了")
        => ShowCore(owner, new TaoMessageDialog(title, message, closeText, null, danger: false));

    private static bool ShowCore(Window? owner, TaoMessageDialog dlg)
    {
        // Shell surfaces (TopBar / Dock / desktop canvas) never own modals: they are non-activating and may sit below other windows.
        if (owner is { IsLoaded: true, ShowInTaskbar: true })
        {
            dlg.Owner = owner;
            dlg.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        dlg.ShowDialog();
        return dlg._confirmed;
    }
}
