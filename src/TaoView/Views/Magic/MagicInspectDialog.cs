using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using TaoView.Controls;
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
    private static readonly Brush PrimaryText = Freeze(Color.FromRgb(0xFF, 0xFF, 0xFF));
    private static readonly Brush SecondaryText = Freeze(Color.FromArgb(0xB3, 0xFF, 0xFF, 0xFF));
    private static readonly Brush MutedText = Freeze(Color.FromArgb(0x73, 0xFF, 0xFF, 0xFF));
    private static readonly Brush MintText = Freeze(Color.FromRgb(0x3A, 0xD2, 0x9F));
    private static readonly Brush MintBg = Freeze(Color.FromArgb(0x24, 0x3A, 0xD2, 0x9F));
    private static readonly Brush AccentText = Freeze(Color.FromRgb(0x59, 0xA4, 0xFF));
    private static readonly Brush AccentBg = Freeze(Color.FromArgb(0x26, 0x3D, 0x7F, 0xFF));

    public MagicInspectDialog(MagicInspection info)
    {
        Title = $"清单与权限 · {info.Entry.Title}";
        Width = 600;
        Height = 500;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Topmost = true;
        ShowInTaskbar = false;
        FontFamily = TryFindResource("TaoFontFamily") as System.Windows.Media.FontFamily;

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
            Text = $"{info.Entry.Title} · 清单与权限",
            FontSize = 14.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = PrimaryText,
            VerticalAlignment = VerticalAlignment.Center
        });
        header.Children.Add(titleStack);
        Grid.SetRow(header, 0);
        rootGrid.Children.Add(header);

        // Compact metadata & permissions badges
        var metaPanel = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        string shortDigest = info.Digest.Length > 12 ? info.Digest[..12] : info.Digest;
        string surfaceText = info.Entry.Surface switch
        {
            MagicSurface.TopBar => "顶栏组件",
            MagicSurface.Dock => "Dock 图标",
            _ => info.Entry.Size.ToDisplayLabel()
        };
        metaPanel.Children.Add(new TextBlock
        {
            Text = $"引擎: {info.Entry.Provider} · 位置: {surfaceText} · 摘要: {shortDigest}",
            FontSize = 11.5,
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
            if (!caps.IsDefaultOrEmpty)
            {
                foreach (var c in caps)
                {
                    capsWrap.Children.Add(MakePill(c, AccentText, AccentBg));
                }
            }
            if (hasLoopback)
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
                FontSize = 11.5,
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
                FontSize = 11.5,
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
            FontSize = 11.5,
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
            Content = "复制 JSON",
            Style = TryFindResource("TaoGlassButtonStyle") as Style,
            Padding = new Thickness(12, 5, 12, 5),
            Margin = new Thickness(0, 0, 8, 0)
        };
        copyBtn.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(info.FormattedManifestJson);
                copyBtn.Content = "已复制";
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

        Content = new Border
        {
            Margin = new Thickness(12),
            Background = Freeze(Color.FromArgb(0xF0, 0x16, 0x16, 0x18)),
            BorderBrush = Freeze(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(18, 16, 18, 16),
            Effect = TryFindResource("TaoPopupShadow") as System.Windows.Media.Effects.Effect,
            Child = rootGrid
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        DwmGlassHelper.ApplyWin11DarkMode(DwmGlassHelper.GetHwnd(this), true);
    }

    private static Border MakePill(string text, Brush fg, Brush bg) => new()
    {
        Background = bg,
        CornerRadius = new CornerRadius(6),
        Padding = new Thickness(8, 2.5, 8, 2.5),
        Margin = new Thickness(0, 0, 6, 4),
        Child = new TextBlock { Text = text, FontSize = 10.5, FontWeight = FontWeights.Medium, Foreground = fg }
    };

    private static SolidColorBrush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
