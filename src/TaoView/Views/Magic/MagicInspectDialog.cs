using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using TaoView.Controls;
using TaoView.Controls.Motion;
using TaoView.Models;
using TaoView.Native;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Button = System.Windows.Controls.Button;
using Clipboard = System.Windows.Clipboard;
using Color = System.Windows.Media.Color;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Orientation = System.Windows.Controls.Orientation;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using TextBox = System.Windows.Controls.TextBox;
using VerticalAlignment = System.Windows.VerticalAlignment;

namespace TaoView.Views.Magic;

/// <summary>
/// Read-only frosted dark modal displaying a Magic Widget's permissions, approved domains, and formatted manifest JSON.
/// </summary>
public sealed class MagicInspectDialog : Window
{
    private static readonly Brush PrimaryText = TaoBrushes.TextPrimary;
    private static readonly Brush SecondaryText = TaoBrushes.TextSecondary;
    private static readonly Brush MutedText = TaoBrushes.TextMuted;
    private static readonly Brush MintText = Freeze(Color.FromRgb(0x3A, 0xD2, 0x9F));
    private static readonly Brush MintBg = Freeze(Color.FromArgb(0x24, 0x3A, 0xD2, 0x9F));
    private static readonly Brush AccentText = Freeze(Color.FromRgb(0x59, 0xA4, 0xFF));
    private static readonly Brush AccentBg = Freeze(Color.FromArgb(0x26, 0x3D, 0x7F, 0xFF));

    public MagicInspectDialog(MagicInspection info)
    {
        Title = $"组件详情与权限 · {info.Entry.Title}";
        Width = 612;
        Height = 516;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Topmost = true;
        ShowInTaskbar = false;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        FontFamily = TryFindResource("TaoFontFamily") as System.Windows.Media.FontFamily;
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Close(); } };

        var rootGrid = new Grid();
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Header
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 12), Background = Brushes.Transparent };
        header.MouseLeftButtonDown += (_, e) => { if (e.LeftButton == System.Windows.Input.MouseButtonState.Pressed) DragMove(); };

        var closeBtn = new Button
        {
            Style = TryFindResource("TaoCloseButtonStyle") as Style,
            Width = 26,
            Height = 26,
            Padding = new Thickness(0),
            Content = new MorphIcon { IconName = "X", IconSize = 12.5, Foreground = PrimaryText }
        };
        closeBtn.Click += (_, _) => Close();
        DockPanel.SetDock(closeBtn, Dock.Right);
        header.Children.Add(closeBtn);

        var titleStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(new MorphIcon { IconName = info.Entry.Icon, IconSize = 15, Foreground = AccentText, Margin = new Thickness(0, 0, 8, 0) });
        titleStack.Children.Add(new TextBlock
        {
            Text = $"{info.Entry.Title} · 组件详情与权限",
            FontSize = TaoTokens.TypeTitle,
            FontWeight = FontWeights.SemiBold,
            Foreground = PrimaryText,
            VerticalAlignment = VerticalAlignment.Center
        });
        header.Children.Add(titleStack);
        Grid.SetRow(header, 0);
        rootGrid.Children.Add(header);

        // Compact metadata & permissions badges (no raw hash clutter; full digest kept in ToolTip)
        var metaPanel = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        string surfaceText = info.Entry.Surface switch
        {
            MagicSurface.TopBar => "顶栏组件",
            MagicSurface.Dock => "Dock 图标",
            _ => info.Entry.Size.ToDisplayLabel()
        };
        metaPanel.Children.Add(new TextBlock
        {
            Text = $"生成引擎: {FormatProviderLabel(info.Entry.Provider)} · 位置: {surfaceText}",
            ToolTip = string.IsNullOrWhiteSpace(info.Digest) ? null : $"配置校验: {info.Digest}",
            FontSize = TaoTokens.TypeCaption,
            Foreground = MutedText,
            Margin = new Thickness(0, 0, 0, 8)
        });

        var capsWrap = new WrapPanel();
        var caps = info.Permissions.Capabilities;
        bool hasLoopback = !info.Permissions.LoopbackGrants.IsDefaultOrEmpty;
        if ((caps.IsDefaultOrEmpty || (caps.Length == 1 && string.Equals(caps[0], "clock", StringComparison.OrdinalIgnoreCase))) && !hasLoopback)
        {
            capsWrap.Children.Add(MakePill("纯本地 · 零网络", MintText, MintBg));
        }
        else
        {
            var seenLabels = new HashSet<string>(StringComparer.Ordinal);
            if (!caps.IsDefaultOrEmpty)
            {
                foreach (var c in caps)
                {
                    string zhLabel = FormatCapabilityLabel(c);
                    if (seenLabels.Add(zhLabel))
                        capsWrap.Children.Add(MakePill(zhLabel, AccentText, AccentBg));
                }
            }
            if (hasLoopback && seenLabels.Add("本机接口白名单"))
            {
                capsWrap.Children.Add(MakePill("本机接口白名单", AccentText, AccentBg));
            }
        }
        metaPanel.Children.Add(capsWrap);

        if (!info.Permissions.ApprovedUrls.IsDefaultOrEmpty)
        {
            var urls = string.Join(" · ", info.Permissions.ApprovedUrls.Select(u => u.Host).Distinct(StringComparer.OrdinalIgnoreCase));
            metaPanel.Children.Add(new TextBlock
            {
                Text = $"允许域名: {urls}",
                FontSize = TaoTokens.TypeCaption,
                Foreground = SecondaryText,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 0)
            });
        }

        if (hasLoopback)
        {
            var grants = string.Join(" · ", info.Permissions.LoopbackGrants.Select(g => $"127.0.0.1:{g.Port} {g.Method} {g.PathPrefix}"));
            metaPanel.Children.Add(new TextBlock
            {
                Text = $"本机白名单: {grants}",
                FontSize = TaoTokens.TypeCaption,
                Foreground = SecondaryText,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 5, 0, 0)
            });
        }
        Grid.SetRow(metaPanel, 1);
        rootGrid.Children.Add(metaPanel);

        // Read-only formatted JSON
        var jsonBox = new TextBox
        {
            Text = info.FormattedManifestJson,
            IsReadOnly = true,
            FontFamily = TryFindResource("TaoMonoFontFamily") as System.Windows.Media.FontFamily,
            FontSize = TaoTokens.TypeCaption,
            Foreground = SecondaryText,
            Background = Freeze(Color.FromArgb(0x12, 0xFF, 0xFF, 0xFF)),
            BorderBrush = Freeze(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 8, 10, 8),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            TextWrapping = TextWrapping.NoWrap
        };
        Grid.SetRow(jsonBox, 2);
        rootGrid.Children.Add(jsonBox);

        // Footer buttons
        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0)
        };
        var copyBtn = new Button
        {
            Content = "复制配置",
            Style = TryFindResource("TaoGlassButtonStyle") as Style,
            Padding = new Thickness(12, 5, 12, 5),
            Margin = new Thickness(0, 0, 8, 0)
        };
        copyBtn.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(info.FormattedManifestJson);
                TaoMotion.FlashButtonFeedback(copyBtn, "已复制 ✓");
            }
            catch { }
        };
        var okBtn = new Button
        {
            Content = "关闭",
            Style = TryFindResource("TaoPrimaryButtonStyle") as Style,
            Padding = new Thickness(14, 5, 14, 5)
        };
        okBtn.Click += (_, _) => Close();
        footer.Children.Add(copyBtn);
        footer.Children.Add(okBtn);
        Grid.SetRow(footer, 3);
        rootGrid.Children.Add(footer);

        bool isLiquid = TaoView.Services.ThemeManager.CurrentIsLiquidGlass;
        double corner = isLiquid ? 20 : 12;
        UIElement bodyContent = rootGrid;
        if (isLiquid)
        {
            var host = new Grid();
            host.Children.Add(rootGrid);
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
            bodyContent = host;
        }

        var shellBorder = new Border
        {
            Margin = new Thickness(18, 14, 18, 22),
            Background = FrostedNoiseHelper.GetL3ModalSurfaceBrush(isLiquid, FrostedNoiseHelper.ActiveGlassOpacity),
            BorderBrush = isLiquid
                ? FrostedNoiseHelper.GetL1RimBrush(true)
                : Freeze(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(corner),
            Padding = new Thickness(18, 16, 18, 16),
            Effect = TryFindResource("TaoPopupShadow") as System.Windows.Media.Effects.Effect,
            Child = bodyContent
        };
        TaoMotion.ApplyHighContrastFallback(shellBorder);
        Content = shellBorder;
        Loaded += (_, _) =>
        {
            TaoMotion.ClampWindowToWorkArea(this);
            TaoMotion.PlayEnter(shellBorder, fromOffsetX: 0, fromOffsetY: -6, fromScale: 0.975, duration: TaoDuration.Snappy);
        };
    }

    internal static string FormatProviderLabel(MagicProvider provider) => provider switch
    {
        MagicProvider.Agy => "Antigravity",
        MagicProvider.Codex => "Codex",
        MagicProvider.StepCode => "Step Code",
        MagicProvider.Claude => "Claude",
        MagicProvider.Kimi => "Kimi",
        MagicProvider.OpenCode => "OpenCode",
        _ => provider.ToString()
    };

    internal static string FormatCapabilityLabel(string? raw) => (raw ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "clock" => "本地时钟",
        "network" => "公网只读",
        "loopback" => "本机接口白名单",
        "media" or "smtc" => "系统媒体",
        "mediacontrol" => "媒体播控",
        "clipboardwrite" => "写入剪贴板",
        "openhttps" => "打开安全链接",
        _ => raw ?? string.Empty
    };

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        DwmGlassHelper.ApplyWin11DarkMode(DwmGlassHelper.GetHwnd(this), true);
    }

    private static Border MakePill(string text, Brush fg, Brush bg) => new()
    {
        Background = bg,
        CornerRadius = new CornerRadius(TaoTokens.RadiusChip),
        Padding = new Thickness(8, 2.5, 8, 2.5),
        Margin = new Thickness(0, 0, 6, 4),
        Child = new TextBlock { Text = text, FontSize = TaoTokens.TypeMicro, FontWeight = FontWeights.Medium, Foreground = fg }
    };

    private static SolidColorBrush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
