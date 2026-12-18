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
using Color = System.Windows.Media.Color;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Orientation = System.Windows.Controls.Orientation;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using VerticalAlignment = System.Windows.VerticalAlignment;

namespace TaoView.Views.Magic;

public enum ReaConsentChoice
{
    Cancel,
    ProceedWithRea,
    SmtcOnly
}

/// <summary>
/// Explicit user consent modal shown when local app discovery finds no ready-made API
/// and asks whether to install/invoke `npx rea-agents@latest setup` for deep analysis.
/// Never runs silently; clearly states longer wait time and user-assumed risk.
/// </summary>
public sealed class MagicReaConsentDialog : Window
{
    private static readonly Brush PrimaryText = TaoBrushes.TextPrimary;
    private static readonly Brush SecondaryText = TaoBrushes.TextStrong;
    private static readonly Brush MutedText = TaoBrushes.TextMuted;
    private static readonly Brush WarnText = Freeze(Color.FromRgb(0xF2, 0xBE, 0x00));
    private static readonly Brush WarnBg = Freeze(Color.FromArgb(0x22, 0xF2, 0xBE, 0x00));
    private static readonly Brush WarnBorder = Freeze(Color.FromArgb(0x66, 0xF2, 0xBE, 0x00));
    private static readonly Brush CodeBg = Freeze(Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF));
    private static readonly Brush CodeBorder = Freeze(Color.FromArgb(0x2A, 0xFF, 0xFF, 0xFF));

    public ReaConsentChoice Choice { get; private set; } = ReaConsentChoice.Cancel;

    public MagicReaConsentDialog(MagicReaConsentRequest request)
    {
        Title = "深度分析授权确认";
        Width = 468;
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
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        FontFamily = TryFindResource("TaoFontFamily") as System.Windows.Media.FontFamily;
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Choice = ReaConsentChoice.Cancel; Close(); } };

        var root = new StackPanel();

        // Header
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 12), Background = Brushes.Transparent };
        header.MouseLeftButtonDown += (_, e) => { if (e.LeftButton == MouseButtonState.Pressed) DragMove(); };

        var closeBtn = new Button
        {
            Style = TryFindResource("TaoCloseButtonStyle") as Style,
            Width = 26,
            Height = 26,
            Padding = new Thickness(0),
            Content = new MorphIcon { IconName = "X", IconSize = 12.5, Foreground = PrimaryText }
        };
        closeBtn.Click += (_, _) => { Choice = ReaConsentChoice.Cancel; Close(); };
        DockPanel.SetDock(closeBtn, Dock.Right);
        header.Children.Add(closeBtn);

        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        titleRow.Children.Add(new MorphIcon { IconName = "Sparkles", IconSize = 15.5, Foreground = WarnText, Margin = new Thickness(0, 0, 8, 0) });
        titleRow.Children.Add(new TextBlock
        {
            Text = "未发现现成接口",
            FontSize = TaoTokens.TypeTitle,
            FontWeight = FontWeights.SemiBold,
            Foreground = PrimaryText,
            VerticalAlignment = VerticalAlignment.Center
        });
        header.Children.Add(titleRow);
        root.Children.Add(header);

        // Concise context
        string appLabel = string.IsNullOrWhiteSpace(request.AppQuery) ? "目标应用" : request.AppQuery;
        string actionHint = request.NeedsSetup
            ? $"未在「{appLabel}」中发现可用接口，是否安装并调用以下工具进行深度分析？"
            : $"未在「{appLabel}」中发现可用接口，是否调用已安装的深度分析工具继续分析？";
        root.Children.Add(new TextBlock
        {
            Text = actionHint,
            FontSize = TaoTokens.TypeBody,
            Foreground = SecondaryText,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10)
        });

        // Exact command preview box
        string cmdText = string.IsNullOrWhiteSpace(request.SetupCommandPreview)
            ? "npx rea-agents@latest setup"
            : request.SetupCommandPreview;
        root.Children.Add(new Border
        {
            Background = CodeBg,
            BorderBrush = CodeBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(TaoTokens.RadiusMd),
            Padding = new Thickness(11, 8, 11, 8),
            Margin = new Thickness(0, 0, 0, 10),
            ToolTip = string.IsNullOrWhiteSpace(request.TargetPath) ? null : request.TargetPath,
            Child = new TextBlock
            {
                Text = cmdText,
                FontFamily = TryFindResource("TaoMonoFontFamily") as System.Windows.Media.FontFamily,
                FontSize = TaoTokens.TypeCaption,
                Foreground = PrimaryText,
                TextWrapping = TextWrapping.Wrap
            }
        });

        // Explicit risk & wait-time disclosure (always guarantees duration & user-risk warning)
        string riskText = string.IsNullOrWhiteSpace(request.RiskSummary)
            ? "分析过程耗时可能较长，且相关风险由您自行承担。"
            : request.RiskSummary;
        if (!riskText.Contains("风险", StringComparison.Ordinal) || (!riskText.Contains("耗时", StringComparison.Ordinal) && !riskText.Contains("用时", StringComparison.Ordinal)))
        {
            riskText = $"{riskText.TrimEnd('。')}。可能用时较长，且相关风险由您自行承担。";
        }
        root.Children.Add(new Border
        {
            Background = WarnBg,
            BorderBrush = WarnBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(TaoTokens.RadiusMd),
            Padding = new Thickness(11, 8, 11, 8),
            Margin = new Thickness(0, 0, 0, 16),
            Child = new TextBlock
            {
                Text = riskText,
                FontSize = TaoTokens.TypeCaption,
                Foreground = WarnText,
                TextWrapping = TextWrapping.Wrap
            }
        });

        // Footer buttons (clear 10px spacing, rounded rectangles)
        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };

        var cancelBtn = new Button
        {
            Content = "取消",
            Style = TryFindResource("TaoGlassButtonStyle") as Style,
            Padding = new Thickness(14, 6, 14, 6),
            MinWidth = 72,
            Margin = new Thickness(0, 0, 10, 0),
            IsCancel = true
        };
        cancelBtn.Click += (_, _) => { Choice = ReaConsentChoice.Cancel; Close(); };
        footer.Children.Add(cancelBtn);

        if (request.CanFallbackToSmtc)
        {
            var smtcBtn = new Button
            {
                Content = "仅用系统播控",
                Style = TryFindResource("TaoGlassButtonStyle") as Style,
                Padding = new Thickness(13, 6, 13, 6),
                Margin = new Thickness(0, 0, 10, 0)
            };
            smtcBtn.Click += (_, _) => { Choice = ReaConsentChoice.SmtcOnly; Close(); };
            footer.Children.Add(smtcBtn);
        }

        var proceedBtn = new Button
        {
            Content = "知晓风险，继续",
            Style = TryFindResource("TaoPrimaryButtonStyle") as Style,
            Padding = new Thickness(15, 6, 15, 6),
            MinWidth = 116
        };
        proceedBtn.Click += (_, _) => { Choice = ReaConsentChoice.ProceedWithRea; Close(); };
        footer.Children.Add(proceedBtn);

        root.Children.Add(footer);

        bool isLiquid = TaoView.Services.ThemeManager.CurrentIsLiquidGlass;
        double corner = isLiquid ? 20 : 12;
        UIElement bodyContent = root;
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

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        DwmGlassHelper.ApplyWin11DarkMode(DwmGlassHelper.GetHwnd(this), true);
    }

    public static ReaConsentChoice ShowPrompt(Window? owner, MagicReaConsentRequest request)
    {
        var dlg = new MagicReaConsentDialog(request);
        if (owner != null && owner.IsLoaded)
        {
            dlg.Owner = owner;
            dlg.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        dlg.ShowDialog();
        return dlg.Choice;
    }

    private static SolidColorBrush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
