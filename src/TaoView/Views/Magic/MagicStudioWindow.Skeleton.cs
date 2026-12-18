using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TaoView.Controls.Motion;
using TaoView.Models;
using Color = System.Windows.Media.Color;

namespace TaoView.Views.Magic;

/// <summary>
/// Skeleton &amp; preview-state visuals, wallpaper progress bar, F21 static-host shimmer policy,
/// and F18 unified window exit hook for MagicStudioWindow.
/// </summary>
public partial class MagicStudioWindow
{
    private void InitializeStudioMotion()
    {
        TaoMotion.EnableWindowExit(this, StudioRootBorder);
    }

    private void SetPreviewGeneratingState(bool generating, string? phaseLabel = null)
    {
        if (generating)
        {
            ShapeSkeletonForTarget();
            PreviewEmptyState.Visibility = Visibility.Collapsed;
            PreviewSkeleton.Visibility = Visibility.Visible;
            SkeletonPhaseText.Text = string.IsNullOrWhiteSpace(phaseLabel) ? "正在生成…" : phaseLabel;
            SkeletonShimmer.Start();
        }
        else
        {
            SkeletonShimmer.Stop();
            PreviewSkeleton.Visibility = Visibility.Collapsed;
            if (PreviewEmptyState.Visibility == Visibility.Collapsed && !HasAnyPreviewMounted())
            {
                PreviewEmptyState.Visibility = Visibility.Visible;
            }
            PreviewEmptyIcon.BeginAnimation(OpacityProperty, null);
            PreviewEmptyIcon.Opacity = 1.0;
            PreviewEmptyIcon.IconName = "LayoutGrid";
            PreviewEmptyIcon.Foreground = Freeze(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF));
            PreviewEmptyText.Text = "实时交互预览";
        }
    }

    private bool HasAnyPreviewMounted() =>
        PreviewStageScroll.Visibility == Visibility.Visible
        || PreviewTopBarStage.Visibility == Visibility.Visible
        || PreviewDockStage.Visibility == Visibility.Visible;

    /// <summary>
    /// Pre-renders the skeleton in the exact shape of the generation target so the user sees
    /// WHERE and HOW BIG the result will be before any content exists.
    /// </summary>
    private void ShapeSkeletonForTarget()
    {
        if (IsWallpaperMode || _pendingWallpaperImagePath != null)
        {
            SkeletonShape.Width = 320;
            SkeletonShape.Height = 180;
            SkeletonShape.CornerRadius = new CornerRadius(TaoTokens.RadiusLg);
            return;
        }
        var surface = GetSelectedSurface() ?? MagicSurface.Widget;
        double u = Math.Clamp(_services.Config.Current.DesktopZones.MicroGridUnitDip, 14.0, 22.0);
        switch (surface)
        {
            case MagicSurface.TopBar:
                SkeletonShape.Width = 300;
                SkeletonShape.Height = 32;
                SkeletonShape.CornerRadius = new CornerRadius(TaoTokens.RadiusMd);
                break;
            case MagicSurface.Dock:
                SkeletonShape.Width = 56;
                SkeletonShape.Height = 56;
                SkeletonShape.CornerRadius = new CornerRadius(RadDockRaw.IsChecked == true ? 6 : 14);
                break;
            default:
                var size = GetSelectedSize() ?? MagicSize.Wide17x8;
                var (cols, rows) = size.ToGridSpan();
                SkeletonShape.Width = Math.Round(cols * u);
                SkeletonShape.Height = Math.Round(rows * u);
                SkeletonShape.CornerRadius = new CornerRadius(20);
                break;
        }
    }

    private static string FormatPhaseMessage(MagicPhase phase) => phase switch
    {
        MagicPhase.Discovering => "正在检测引擎…",
        MagicPhase.DiscoveringApp => "正在检索本机应用…",
        MagicPhase.ReaSetup => "正在配置分析工具…",
        MagicPhase.ReaAnalyzing => "正在深度分析接口…",
        MagicPhase.Starting => "正在启动生成引擎…",
        MagicPhase.Generating => "正在生成组件结构…",
        MagicPhase.Extracting => "正在解析生成结果…",
        MagicPhase.Validating => "正在校验结构与安全…",
        MagicPhase.Repairing => "正在微调结构…",
        MagicPhase.FallingBack => "正在切换备用引擎…",
        MagicPhase.PreviewReady => "预览已就绪",
        MagicPhase.Cancelled => "已取消生成",
        _ => "正在处理…"
    };

    private static string FormatOutcomeMessage(MagicOutcome outcome, string actionName) => outcome switch
    {
        MagicOutcome.Busy => "当前正在处理其他任务，请稍候重试",
        MagicOutcome.Unavailable => "未检测到可用的 AI 生成引擎",
        MagicOutcome.TimedOut => $"{actionName}超时，请稍后重试",
        MagicOutcome.LimitReached => "已达到当前区域组件数量上限",
        MagicOutcome.UnsupportedRequest => "暂不支持该指令，请尝试更具体的描述",
        MagicOutcome.Invalid => "生成结果未通过校验，请重试或换一种描述",
        MagicOutcome.StorageFailure => "写入本地存储失败，请检查磁盘权限",
        MagicOutcome.NotFound => "未找到对应组件",
        _ => $"{actionName}失败，请重试"
    };

    private void ShowProgressBanner(string message, bool isWarning)
    {
        TxtProgressStatus.Text = message;
        ProgressBanner.Background = isWarning ? WarnBg : InfoBg;
        ProgressBanner.BorderBrush = isWarning ? WarnBorder : InfoBorder;
        TxtProgressStatus.Foreground = isWarning ? WarnFg : TextPrimary;
        ProgressBanner.Visibility = Visibility.Visible;
    }

    private void ShowWallpaperGenerationProgress(double fraction, string? stageMessage)
    {
        if (GenProgressBar == null) return;
        GenProgressBar.Visibility = Visibility.Visible;
        if (BtnCommit != null) BtnCommit.Visibility = Visibility.Collapsed;
        double frac = Math.Clamp(fraction, 0.0, 1.0);
        double track = GenProgressBar.ActualWidth;
        if (track > 4)
        {
            GenProgressFill.Width = Math.Max(6, (track - 4) * frac);
        }
        int pct = (int)Math.Round(frac * 100);
        GenProgressText.Text = string.IsNullOrWhiteSpace(stageMessage)
            ? pct + "%"
            : pct + "%  ·  " + stageMessage;
    }

    private void ResetWallpaperGenerationProgressVisual()
    {
        if (GenProgressBar == null) return;
        GenProgressBar.Visibility = Visibility.Collapsed;
        if (BtnCommit != null) BtnCommit.Visibility = Visibility.Visible;
        GenProgressFill.Width = 0;
    }

    private void PrepareWallpaperPreviewVisual()
    {
        if (SkeletonWallpaperImage == null) return;
        try
        {
            if (SkeletonWallpaperImage.RenderTransform is ScaleTransform st)
            {
                st.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                st.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                st.ScaleX = 1.0;
                st.ScaleY = 1.0;
            }

            if (!string.IsNullOrWhiteSpace(_pendingWallpaperImagePath) && System.IO.File.Exists(_pendingWallpaperImagePath))
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.DecodePixelWidth = 640;
                bmp.UriSource = new Uri(_pendingWallpaperImagePath, UriKind.Absolute);
                bmp.EndInit();
                bmp.Freeze();
                SkeletonWallpaperImage.Source = bmp;
                SkeletonWallpaperImage.Opacity = 0.55;
                SkeletonIcon.Visibility = Visibility.Collapsed;
            }
            else
            {
                SkeletonWallpaperImage.Source = null;
                SkeletonWallpaperImage.Opacity = 0;
            }
        }
        catch { }
    }
}
