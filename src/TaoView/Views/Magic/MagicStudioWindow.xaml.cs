using System.Collections.Immutable;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using TaoView.Controls;
using TaoView.Controls.Magic;
using TaoView.Controls.Motion;
using TaoView.Models;
using TaoView.Native;
using TaoView.Services;
using Brush = System.Windows.Media.Brush;
using Button = System.Windows.Controls.Button;
using Color = System.Windows.Media.Color;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;

namespace TaoView.Views.Magic;

/// <summary>
/// Dual-column AI DIY studio for creating, refining, live-previewing, and committing native Magic Widgets.
/// </summary>
public partial class MagicStudioWindow : Window
{
    private static readonly (string Label, string Prompt, MagicSurface? Surface)[] QuickIdeas =
    {
        ("X 时间线", "复用我的本地登录态做一个X(推特)的时间线，每30分钟刷新一次，可钉住某条消息不移除，其它的自动移（留3屏共15条）", MagicSurface.Widget),
        ("FomoPlay 顶栏歌词", "帮我把 FomoPlay 的歌词和播放控件添加到顶栏", MagicSurface.TopBar),
        ("24h AI 资讯", "帮我做一个滚动的24小时AI资讯小组件，每3小时自动更新。", MagicSurface.Widget),
        ("番茄钟 25m", "做一个 25 分钟番茄钟倒计时，带圆环进度、开始/暂停与重置按钮，记录完成轮数", MagicSurface.Widget),
        ("每日喝水", "做一个每日 8 杯水打卡方卡，显示已喝杯数进度环和 +1 / 重置按钮", MagicSurface.Widget),
        ("Dock 动图装饰", "在 Dock 增加一个可爱的动图装饰图标", MagicSurface.Dock)
    };

    private static readonly Brush MintFg = Freeze(Color.FromRgb(0x3A, 0xD2, 0x9F));
    private static readonly Brush MintBg = Freeze(Color.FromArgb(0x24, 0x3A, 0xD2, 0x9F));
    private static readonly Brush AccentFg = Freeze(Color.FromRgb(0x59, 0xA4, 0xFF));
    private static readonly Brush AccentBg = Freeze(Color.FromArgb(0x24, 0x3D, 0x7F, 0xFF));
    private static readonly Brush WarnFg = Freeze(Color.FromRgb(0xF2, 0xBE, 0x00));
    private static readonly Brush WarnBg = Freeze(Color.FromArgb(0x24, 0xF2, 0xBE, 0x00));
    private static readonly Brush WarnBorder = Freeze(Color.FromArgb(0x7A, 0xF2, 0xBE, 0x00));
    private static readonly Brush InfoBg = Freeze(Color.FromArgb(0x18, 0x3D, 0x7F, 0xFF));
    private static readonly Brush InfoBorder = Freeze(Color.FromArgb(0x55, 0x3D, 0x7F, 0xFF));
    private static readonly Brush TextPrimary = Freeze(Color.FromRgb(0xFF, 0xFF, 0xFF));

    private readonly ITaoViewServices _services;
    private readonly DispatcherTimer _elapsedTimer;
    private readonly Stopwatch _genWatch = new();

    private Guid? _editWidgetId;
    private MagicDraft? _activeDraft;
    private string? _pendingWallpaperImagePath;
    private MagicCardHost? _previewHost;
    private MagicTopBarHost? _previewTopBarHost;
    private MagicGifImage? _previewDockGif;
    private string? _stagedDockAssetPath;
    private CancellationTokenSource? _genCts;
    private bool _isGenerating;
    private bool _windowClosed;
    private bool _hasReadyCli;
    private bool _isBindingProvider;

    public MagicStudioWindow(ITaoViewServices services, MagicStudioLaunchRequest? launch = null)
    {
        _services = services;
        InitializeComponent();

        ModalNoiseLayer.Background = FrostedNoiseHelper.NoiseBrush;
        ApplyThemeVisuals(_services.Config.Current);
        TaoMotion.ApplyHighContrastFallback(StudioRootBorder);

        Loaded += (_, _) =>
        {
            ClampToWorkArea();
            TaoMotion.PlayEnter(StudioRootBorder, fromOffsetX: 0, fromOffsetY: -6, fromScale: 0.975, duration: TaoDuration.Snappy);
        };
        PreviewKeyDown += MagicStudioWindow_PreviewKeyDown;

        _elapsedTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _elapsedTimer.Tick += (_, _) =>
        {
            if (_isGenerating) TxtProgressElapsed.Text = $"{_genWatch.Elapsed.TotalSeconds:0.0}s";
        };

        BuildIdeaChips();
        _services.Config.ConfigChanged += OnConfigChanged;
        _services.AgentClis.Changed += OnClisChanged;

        ApplyLaunchContext(launch);
        BindProviders(_services.AgentClis.Current);
        bool hasReadyCached = !_services.AgentClis.Current.IsDefaultOrEmpty
            && _services.AgentClis.Current.Any(c => c.Availability == MagicAvailability.Ready);
        _ = DetectClisAsync(forceRefresh: !hasReadyCached);

        _services.WallpaperCraft.JobStateChanged += OnWallpaperJobState;
        ReattachWallpaperJobIfRunning();
    }

    /// <summary>
    /// Wallpaper crafting is fire-and-forget: the job outlives this window. When the studio
    /// opens while a job is mid-flight, adopt the progress UI so the user seamlessly sees status.
    /// </summary>
    private void ReattachWallpaperJobIfRunning()
    {
        var job = _services.WallpaperCraft.GetActiveJob();
        if (job == null) return;
        _isGenerating = true;
        RadSurfaceWallpaper.IsChecked = true;
        UpdateGenerateEnabled();
        BtnCancel.Visibility = Visibility.Visible;
        BtnCommit.IsEnabled = false;
        SkeletonShape.Width = 320;
        SkeletonShape.Height = 180;
        SkeletonShape.CornerRadius = new CornerRadius(12);
        PrepareWallpaperPreviewVisual();
        SetPreviewGeneratingState(true, job.Message);
        ShowProgressBanner(job.Message + "（后台任务进行中，可随时关闭本窗口）", isWarning: false);
        ShowWallpaperGenerationProgress(job.Fraction, job.Message);
        _genWatch.Restart();
        _elapsedTimer.Start();
    }

    private void OnWallpaperJobState(object? sender, TaoView.Services.Wallpaper.WallpaperCraftJobState state)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_windowClosed) return;
            switch (state.Status)
            {
                case TaoView.Services.Wallpaper.WallpaperCraftJobStatus.Running:
                    if (!_isGenerating) return;
                    ShowProgressBanner(state.Message, isWarning: false);
                    SkeletonPhaseText.Text = state.Message;
                    ShowWallpaperGenerationProgress(state.Fraction, state.Message);
                    break;
                case TaoView.Services.Wallpaper.WallpaperCraftJobStatus.Completed:
                    if (!_isGenerating) return;
                    FinishWallpaperUi();
                    Close();
                    break;
                case TaoView.Services.Wallpaper.WallpaperCraftJobStatus.Failed:
                    if (!_isGenerating) return;
                    FinishWallpaperUi();
                    ShowProgressBanner(state.Message, isWarning: true);
                    break;
                case TaoView.Services.Wallpaper.WallpaperCraftJobStatus.Cancelled:
                    if (!_isGenerating) return;
                    FinishWallpaperUi();
                    ShowProgressBanner("已取消生成", isWarning: false);
                    break;
            }
        });
    }

    private void FinishWallpaperUi()
    {
        _isGenerating = false;
        _elapsedTimer.Stop();
        _genWatch.Stop();
        SetPreviewGeneratingState(false);
        ResetWallpaperGenerationProgressVisual();
        BtnCancel.Visibility = Visibility.Collapsed;
        UpdateGenerateEnabled();
    }

    public void ApplyLaunchContext(MagicStudioLaunchRequest? launch)
    {
        _editWidgetId = launch?.EditWidgetId;
        if (_editWidgetId.HasValue)
        {
            var entry = _services.MagicWidgets.Installed.FirstOrDefault(x => x.WidgetId == _editWidgetId.Value);
            StudioHeaderTitle.Text = entry != null ? $"微调 · {entry.Title}" : "微调魔法组件";
            LblRequirement.Text = "输入微调需求";
            TxtGenerateBtn.Text = "重新生成";
            BtnCommit.Content = "应用更新";
            if (entry != null)
            {
                SelectSurfaceRadio(entry.Surface);
                SelectSizeRadio(entry.Size);
                if (entry.DockSpec != null)
                {
                    RadDockRaw.IsChecked = entry.DockSpec.FrameStyle == MagicDockFrameStyle.Raw;
                    RadDockSquircle.IsChecked = entry.DockSpec.FrameStyle != MagicDockFrameStyle.Raw;
                    if (!string.IsNullOrWhiteSpace(entry.DockSpec.AssetFullPath))
                    {
                        _stagedDockAssetPath = entry.DockSpec.AssetFullPath;
                        TxtDockAssetName.Text = System.IO.Path.GetFileName(entry.DockSpec.AssetFullPath);
                        BtnClearDockAsset.Visibility = Visibility.Visible;
                    }
                }
            }
            _ = PrefillEditRequirementAsync(_editWidgetId.Value);
        }
        else
        {
            StudioHeaderTitle.Text = "魔法面板";
            LblRequirement.Text = "描述想要的效果";
            TxtGenerateBtn.Text = "开始生成";
            SelectSurfaceRadio(launch?.InitialSurface);
            UpdateCommitButtonLabel();
        }

        if (!string.IsNullOrWhiteSpace(launch?.InitialPrompt))
        {
            TxtRequirement.Text = launch.InitialPrompt;
        }
    }

    private async Task PrefillEditRequirementAsync(Guid widgetId)
    {
        try
        {
            var res = await _services.MagicWidgets.InspectAsync(widgetId);
            if (res.Outcome == MagicOutcome.Ok && res.Value != null && string.IsNullOrWhiteSpace(TxtRequirement.Text) && !string.IsNullOrWhiteSpace(res.Value.LastRequirement))
            {
                TxtRequirement.Text = res.Value.LastRequirement;
            }
        }
        catch { }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        DwmGlassHelper.ApplyWin11DarkMode(DwmGlassHelper.GetHwnd(this), true);
    }

    protected override void OnClosed(EventArgs e)
    {
        _windowClosed = true;
        _elapsedTimer.Stop();
        // Wallpaper crafting is fire-and-forget — closing this window must NOT cancel it.
        // _genCts only governs widget generation, which remains tied to the window.
        try { if (!_services.WallpaperCraft.IsCrafting) _genCts?.Cancel(); } catch { }
        _genCts?.Dispose();
        _services.Config.ConfigChanged -= OnConfigChanged;
        _services.AgentClis.Changed -= OnClisChanged;
        _services.WallpaperCraft.JobStateChanged -= OnWallpaperJobState;
        ClearPreview(discardDraft: true);
        base.OnClosed(e);
    }

    private void OnConfigChanged(TaoViewConfig _) =>
        Dispatcher.BeginInvoke(() => ApplyThemeVisuals(_services.Config.Current));

    private void ApplyThemeVisuals(TaoViewConfig cfg)
    {
        bool isLiquid = ThemeManager.IsLiquidGlass(cfg);
        CornerRadius rootRadius = isLiquid ? new CornerRadius(24) : new CornerRadius(12);

        StudioRootBorder.CornerRadius = rootRadius;
        ModalNoiseLayer.CornerRadius = rootRadius;
        StudioRootBorder.Background = FrostedNoiseHelper.GetL3ModalSurfaceBrush(isLiquid, cfg.General.GlassOpacity);
        StudioRootBorder.BorderBrush = isLiquid
            ? FrostedNoiseHelper.GetL1RimBrush(true)
            : Freeze(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF));
        StudioGlisseRim.Visibility = isLiquid ? Visibility.Visible : Visibility.Collapsed;
        ModalNoiseLayer.Opacity = isLiquid ? 0.18 : 1.0;

        StudioPreviewPaneBorder.CornerRadius = isLiquid ? new CornerRadius(16) : new CornerRadius(12);
        StudioPreviewPaneBorder.Background = isLiquid
            ? Freeze(Color.FromArgb(0x22, 0x12, 0x16, 0x20))
            : Freeze(Color.FromArgb(0x0C, 0xFF, 0xFF, 0xFF));
        StudioPreviewPaneBorder.BorderBrush = isLiquid
            ? Freeze(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF))
            : Freeze(Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF));

        PreviewGlassFrame.CornerRadius = isLiquid ? new CornerRadius(24) : new CornerRadius(20);
        PreviewGlassFrame.Background = FrostedNoiseHelper.GetL1CardSurfaceBrush(isLiquid, cfg.General.GlassOpacity);
        PreviewGlassFrame.BorderBrush = FrostedNoiseHelper.GetL1RimBrush(isLiquid);

        PreviewTopBarFrame.Background = FrostedNoiseHelper.GetL2TopBarSurfaceBrush(isLiquid, cfg.General.GlassOpacity);
        PreviewDockFrame.CornerRadius = isLiquid ? new CornerRadius(24) : new CornerRadius(18);
        PreviewDockFrame.Background = FrostedNoiseHelper.GetL2DockSurfaceBrush(isLiquid, cfg.General.GlassOpacity);
    }

    private void BuildIdeaChips()
    {
        IdeaChipsPanel.Children.Clear();
        foreach (var (label, prompt, surface) in QuickIdeas)
        {
            var p = prompt;
            var s = surface;
            var chip = new Button
            {
                Content = label,
                Style = TryFindResource("MagicSubtleButtonStyle") as Style,
                FontSize = 11.5,
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(0, 0, 7, 7)
            };
            chip.Click += (_, _) =>
            {
                SelectSurfaceRadio(s);
                TxtRequirement.Text = p;
                TxtRequirement.Focus();
                TxtRequirement.CaretIndex = TxtRequirement.Text.Length;
            };
            IdeaChipsPanel.Children.Add(chip);
        }
    }

    // Null-conditional: surface radios fire Checked DURING XAML parsing, before later siblings exist.
    private bool IsWallpaperMode => RadSurfaceWallpaper?.IsChecked == true;

    private MagicSurface? GetSelectedSurface()
    {
        if (RadSurfaceWidget.IsChecked == true) return MagicSurface.Widget;
        if (RadSurfaceTopBar.IsChecked == true) return MagicSurface.TopBar;
        if (RadSurfaceDock.IsChecked == true) return MagicSurface.Dock;
        return null;
    }

    private void SelectSurfaceRadio(MagicSurface? surface)
    {
        RadSurfaceAuto.IsChecked = surface == null;
        RadSurfaceWidget.IsChecked = surface == MagicSurface.Widget;
        RadSurfaceTopBar.IsChecked = surface == MagicSurface.TopBar;
        RadSurfaceDock.IsChecked = surface == MagicSurface.Dock;
        UpdateSurfaceOptionPanels();
    }

    private void ClampToWorkArea()
    {
        TaoMotion.ClampWindowToWorkArea(this);
    }

    private void MagicStudioWindow_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        if (CmbProvider.IsDropDownOpen) return;
        e.Handled = true;
        if (_isGenerating)
        {
            try { _genCts?.Cancel(); } catch { }
        }
        else
        {
            Close();
        }
    }

    private void UpdateSurfaceOptionPanels()
    {
        if (WallpaperOptionsPanel != null)
        {
            WallpaperOptionsPanel.Visibility = IsWallpaperMode ? Visibility.Visible : Visibility.Collapsed;
        }
        if (IsWallpaperMode)
        {
            if (WidgetSizeOptionsPanel != null) WidgetSizeOptionsPanel.Visibility = Visibility.Collapsed;
            if (DockOptionsPanel != null) DockOptionsPanel.Visibility = Visibility.Collapsed;
            SyncWallpaperDropZoneUi();
            return;
        }

        if (WidgetSizeOptionsPanel == null || DockOptionsPanel == null) return;
        var s = GetSelectedSurface();
        WidgetSizeOptionsPanel.Visibility = s == MagicSurface.Widget ? Visibility.Visible : Visibility.Collapsed;
        DockOptionsPanel.Visibility = s == MagicSurface.Dock ? Visibility.Visible : Visibility.Collapsed;
        UpdateCommitButtonLabel();
    }

    private void SurfaceRadio_Checked(object sender, RoutedEventArgs e) => UpdateSurfaceOptionPanels();

    private void DockStyleRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_activeDraft?.Surface == MagicSurface.Dock)
        {
            RenderDockPreview(_activeDraft);
        }
    }

    private async void PickDockAsset_Click(object sender, RoutedEventArgs e)
    {
        string? picked = _services.Shell.PickDockAssetFile();
        if (string.IsNullOrWhiteSpace(picked)) return;

        BtnPickDockAsset.IsEnabled = false;
        try
        {
            var res = await _services.MagicWidgets.ValidateAndStageDockAssetAsync(picked);
            if (res.IsValid && !string.IsNullOrWhiteSpace(res.StagedPath))
            {
                _stagedDockAssetPath = res.StagedPath;
                TxtDockAssetName.Text = System.IO.Path.GetFileName(picked) + (res.IsAnimatedGif ? " (GIF)" : "");
                TxtDockAssetName.ToolTip = picked;
                BtnClearDockAsset.Visibility = Visibility.Visible;
                ShowProgressBanner("已加载本地动图/图标资源", isWarning: false);
            }
            else
            {
                ShowProgressBanner(res.ErrorMessage ?? "图片格式不支持或超出 4MB 限制", isWarning: true);
            }
        }
        finally
        {
            BtnPickDockAsset.IsEnabled = true;
        }
    }

    private void ClearDockAsset_Click(object sender, RoutedEventArgs e)
    {
        _stagedDockAssetPath = null;
        TxtDockAssetName.Text = "可选：附加本地 GIF/PNG";
        TxtDockAssetName.ToolTip = null;
        BtnClearDockAsset.Visibility = Visibility.Collapsed;
    }

    private void OnClisChanged(ImmutableArray<AgentCliInfo> clis) => Dispatcher.BeginInvoke(() => BindProviders(clis));

    private async Task DetectClisAsync(bool forceRefresh)
    {
        bool alreadyHasReady = !_services.AgentClis.Current.IsDefaultOrEmpty
            && _services.AgentClis.Current.Any(c => c.Availability == MagicAvailability.Ready);
        if (!alreadyHasReady || forceRefresh)
        {
            CliStatusShortText.Text = "正在检测…";
        }
        BtnRefreshClis.IsEnabled = false;
        try
        {
            var clis = await _services.AgentClis.DetectAsync(forceRefresh);
            BindProviders(clis);
        }
        catch { }
        finally
        {
            BtnRefreshClis.IsEnabled = true;
        }
    }

    private void BindProviders(ImmutableArray<AgentCliInfo> clis)
    {
        _isBindingProvider = true;
        try
        {
            string preferred = _services.Config.Current.MagicWidgets?.PreferredProvider ?? "auto";
            MagicProvider currentSelected = GetSelectedProviderOrDefault(preferred);

            CmbProvider.Items.Clear();

            int readyCount = clis.IsDefault ? 0 : clis.Count(c => c.Availability == MagicAvailability.Ready);
            _hasReadyCli = readyCount > 0;
            var firstReady = clis.IsDefault ? null : clis.FirstOrDefault(c => c.Availability == MagicAvailability.Ready);

            string autoLabel = firstReady != null
                ? $"自动（优先 {firstReady.Provider.ToString().ToLowerInvariant()}）"
                : "自动（默认 agy）";

            CmbProvider.Items.Add(BuildProviderComboItem(
                iconProvider: firstReady?.Provider ?? MagicProvider.Auto,
                tagProvider: MagicProvider.Auto,
                label: autoLabel,
                enabled: true));

            if (!clis.IsDefault)
            {
                foreach (var c in clis)
                {
                    if (c.Provider == MagicProvider.OpenCode) continue;
                    string ver = string.IsNullOrWhiteSpace(c.Version) ? "" : $" {c.Version}";
                    string suffix = c.Availability == MagicAvailability.Ready ? "就绪" : c.StatusText;
                    CmbProvider.Items.Add(BuildProviderComboItem(
                        iconProvider: c.Provider,
                        tagProvider: c.Provider,
                        label: $"{c.DisplayName}{ver} · {suffix}",
                        enabled: c.Availability == MagicAvailability.Ready));
                }
            }

            SelectProviderCombo(currentSelected);

            bool anyProbing = clis.IsDefaultOrEmpty || clis.Any(c => c.Availability == MagicAvailability.Probing);
            ZeroCliBanner.Visibility = (_hasReadyCli || anyProbing) ? Visibility.Collapsed : Visibility.Visible;
            CliStatusShortText.Text = _hasReadyCli
                ? $"{readyCount} 个可用"
                : (anyProbing ? "正在检测…" : "未安装引擎");
            CliStatusShortText.Foreground = _hasReadyCli ? MintFg : WarnFg;
            UpdateGenerateEnabled();
        }
        finally
        {
            _isBindingProvider = false;
        }
    }

    private MagicProvider GetSelectedProviderOrDefault(string preferredConfig)
    {
        if (CmbProvider.SelectedItem is ComboBoxItem sel && sel.IsEnabled && sel.Tag is MagicProvider p) return p;
        return Enum.TryParse<MagicProvider>(preferredConfig, ignoreCase: true, out var parsed) ? parsed : MagicProvider.Auto;
    }

    private void SelectProviderCombo(MagicProvider provider)
    {
        foreach (var obj in CmbProvider.Items)
        {
            if (obj is ComboBoxItem ci && ci.IsEnabled && ci.Tag is MagicProvider p && p == provider)
            {
                CmbProvider.SelectedItem = ci;
                return;
            }
        }
        if (CmbProvider.Items.Count > 0) CmbProvider.SelectedIndex = 0;
    }

    private MagicSize? GetSelectedSize()
    {
        if (RadSize8x8.IsChecked == true) return MagicSize.Square8;
        if (RadSize17x8.IsChecked == true) return MagicSize.Wide17x8;
        if (RadSize17x17.IsChecked == true) return MagicSize.Square17;
        return null;
    }

    private void SelectSizeRadio(MagicSize size)
    {
        RadSize8x8.IsChecked = size == MagicSize.Square8;
        RadSize17x8.IsChecked = size == MagicSize.Wide17x8;
        RadSize17x17.IsChecked = size == MagicSize.Square17;
        if (size == MagicSize.Tall8x17) RadSizeAuto.IsChecked = true;
    }

    private void UpdateGenerateEnabled()
    {
        BtnGenerate.IsEnabled = !_isGenerating && _hasReadyCli;
    }

    private void UpdateCommitButtonLabel()
    {
        if (_pendingHostEnableSurface.HasValue)
        {
            BtnCommit.Content = _pendingHostEnableSurface.Value switch
            {
                MagicSurface.TopBar => "重试启用顶栏",
                MagicSurface.Dock => "重试启用 Dock",
                _ => "重试启用面板"
            };
            return;
        }

        if (_editWidgetId.HasValue)
        {
            var editSurface = _activeDraft?.Surface ?? GetSelectedSurface() ?? MagicSurface.Widget;
            var editCfg = _services.Config.Current;
            BtnCommit.Content = editSurface switch
            {
                MagicSurface.TopBar when !editCfg.TopBar.Enabled => "启用顶栏并更新",
                MagicSurface.Dock when !editCfg.Dock.Enabled => "启用 Dock 并更新",
                _ => "应用更新"
            };
            return;
        }

        var surface = _activeDraft?.Surface ?? GetSelectedSurface() ?? MagicSurface.Widget;
        var cfg = _services.Config.Current;
        BtnCommit.Content = surface switch
        {
            MagicSurface.TopBar => cfg.TopBar.Enabled ? "添加到顶栏" : "启用顶栏并添加",
            MagicSurface.Dock => cfg.Dock.Enabled ? "添加到 Dock" : "启用 Dock 并添加",
            _ => cfg.Widgets.Enabled ? "添加到桌面" : "启用小组件并添加到桌面"
        };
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
            if (TaoMotion.IsMotionEnabled)
            {
                var breathe = new DoubleAnimation(0.985, 1.0, TimeSpan.FromMilliseconds(1500))
                {
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                };
                var scale = new System.Windows.Media.ScaleTransform(1.0, 1.0);
                SkeletonShape.RenderTransformOrigin = new System.Windows.Point(0.5, 0.5);
                SkeletonShape.RenderTransform = scale;
                scale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, breathe, HandoffBehavior.SnapshotAndReplace);
                scale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, breathe, HandoffBehavior.SnapshotAndReplace);
            }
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
    /// WHERE and HOW BIG the result will be before any content exists (Task: pre-rendered placement).
    /// </summary>
    private void ShapeSkeletonForTarget()
    {
        if (IsWallpaperMode || _pendingWallpaperImagePath != null)
        {
            SkeletonShape.Width = 320;
            SkeletonShape.Height = 180;
            SkeletonShape.CornerRadius = new CornerRadius(12);
            return;
        }
        var surface = GetSelectedSurface() ?? MagicSurface.Widget;
        double u = Math.Clamp(_services.Config.Current.DesktopZones.MicroGridUnitDip, 14.0, 22.0);
        switch (surface)
        {
            case MagicSurface.TopBar:
                SkeletonShape.Width = 300;
                SkeletonShape.Height = 32;
                SkeletonShape.CornerRadius = new CornerRadius(8);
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

    private async void GenerateBtn_Click(object sender, RoutedEventArgs e)
    {
        await RunGenerationFlowAsync(allowReaDeepAnalysis: false, allowSmtcOnlyFallback: false);
    }

    private void StudioDrop_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        e.Effects = ExtractStudioImageDrop(e.Data) != null ? System.Windows.DragDropEffects.Copy : System.Windows.DragDropEffects.None;
        e.Handled = true;
    }

    private void StudioDrop_Drop(object sender, System.Windows.DragEventArgs e)
    {
        e.Handled = true;
        string? img = ExtractStudioImageDrop(e.Data);
        if (img == null) return;
        _pendingWallpaperImagePath = img;
        string auto = "生成3D视差壁纸";
        TxtRequirement.Text = auto;
        TxtRequirement.Focus();
        TxtRequirement.CaretIndex = auto.Length;
        RadSurfaceWallpaper.IsChecked = true;
        SyncWallpaperDropZoneUi();
        ShowProgressBanner("已接收图片，点击生成开始制作视差壁纸", isWarning: false);
    }

    private void WallpaperDropZone_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "图片文件|*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.gif;*.tif;*.tiff",
            Title = "选择壁纸来源图片"
        };
        if (dlg.ShowDialog(this) == true && TaoView.Models.Wallpaper.ParallaxImageInput.IsSupportedImagePath(dlg.FileName))
        {
            _pendingWallpaperImagePath = dlg.FileName;
            RadSurfaceWallpaper.IsChecked = true;
            string auto = "生成3D视差壁纸";
            if (string.IsNullOrWhiteSpace(TxtRequirement.Text)) TxtRequirement.Text = auto;
            SyncWallpaperDropZoneUi();
        }
    }

    private void WallpaperStagedClear_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        e.Handled = true;
        _pendingWallpaperImagePath = null;
        SyncWallpaperDropZoneUi();
    }

    private void SyncWallpaperDropZoneUi()
    {
        if (WallpaperDropIdle == null || WallpaperDropStaged == null) return;
        bool staged = _pendingWallpaperImagePath != null;
        WallpaperDropIdle.Visibility = staged ? Visibility.Collapsed : Visibility.Visible;
        WallpaperDropStaged.Visibility = staged ? Visibility.Visible : Visibility.Collapsed;
        if (staged)
        {
            WallpaperStagedName.Text = System.IO.Path.GetFileName(_pendingWallpaperImagePath);
            WallpaperStagedName.ToolTip = _pendingWallpaperImagePath;
        }
    }

    private static string? ExtractStudioImageDrop(System.Windows.IDataObject data)
    {
        if (!data.GetDataPresent(System.Windows.DataFormats.FileDrop)) return null;
        if (data.GetData(System.Windows.DataFormats.FileDrop) is not string[] files || files.Length == 0) return null;
        return System.Linq.Enumerable.FirstOrDefault(files,
            f => System.IO.File.Exists(f) && TaoView.Models.Wallpaper.ParallaxImageInput.IsSupportedImagePath(f));
    }

    private static bool IsWallpaperCraftPrompt(string prompt) =>
        prompt.Contains("视差壁纸", StringComparison.OrdinalIgnoreCase)
        || prompt.Contains("3d壁纸", StringComparison.OrdinalIgnoreCase)
        || prompt.Contains("parallax", StringComparison.OrdinalIgnoreCase);

    private async Task RunWallpaperCraftFlowAsync(string reqText)
    {
        _isGenerating = true;
        UpdateGenerateEnabled();
        BtnCancel.Visibility = Visibility.Visible;
        BtnCommit.IsEnabled = false;
        ClearPreview(discardDraft: true);
        SetPreviewGeneratingState(true, "正在准备壁纸管线…");

        // Wallpaper skeleton: 16:9 frame instead of the widget shape.
        SkeletonShape.Width = 320;
        SkeletonShape.Height = 180;
        SkeletonShape.CornerRadius = new CornerRadius(12);
        PrepareWallpaperPreviewVisual();

        // Fire-and-forget: no window-owned CTS — the service owns the job lifecycle.
        // Progress/terminal UI is driven by the service-wide JobStateChanged broadcast,
        // so closing this window never interrupts or orphans the generation.
        _genWatch.Restart();
        _elapsedTimer.Start();
        TxtProgressElapsed.Text = "0.0s";
        ShowProgressBanner("正在启动壁纸管线…（生成期间可关闭窗口，完成后自动应用并通知）", isWarning: false);
        ShowWallpaperGenerationProgress(0.0, null);

        try
        {
            var result = await _services.WallpaperCraft.CraftAsync(
                new TaoView.Models.Wallpaper.WallpaperCraftRequest(
                    SourceImagePath: _pendingWallpaperImagePath,
                    TextPrompt: reqText,
                    Intensity: "medium",
                    EnableUpscale: ChkWallpaperUpscale?.IsChecked == true,
                    RequestedBy: "magic-studio"),
                progress: null,
                CancellationToken.None);

            if (result.Ok)
            {
                _pendingWallpaperImagePath = null;
            }
            // Terminal UI states are handled by OnWallpaperJobState — nothing more here.
        }
        catch (Exception ex)
        {
            if (!_windowClosed)
            {
                FinishWallpaperUi();
                ShowProgressBanner("壁纸生成出现异常", isWarning: true);
                ProgressBanner.ToolTip = ex.Message;
            }
        }
    }

    /// <summary>
    /// Morphs the generate button into a determinate live progress bar driven by the craft
    /// pipeline's real stage fractions. Text carries percent + current stage for at-a-glance truth.
    /// </summary>
    private void ShowWallpaperGenerationProgress(double fraction, string? stageMessage)
    {
        if (GenProgressBar == null) return;
        GenProgressBar.Visibility = Visibility.Visible;
        // The overlay is translucent by design, so the commit button beneath must be
        // fully hidden rather than merely disabled — otherwise it bleeds through.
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

    /// <summary>
    /// Loads the dropped source image into the wallpaper skeleton so the user watches THEIR image
    /// slowly materialize (subtle scale-breathe) beneath the shimmer — or pure shimmer when
    /// generating from text only.
    /// </summary>
    private void PrepareWallpaperPreviewVisual()
    {
        if (SkeletonWallpaperImage == null) return;
        try
        {
            if (!string.IsNullOrWhiteSpace(_pendingWallpaperImagePath) && System.IO.File.Exists(_pendingWallpaperImagePath))
            {
                var bmp = new System.Windows.Media.Imaging.BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                bmp.DecodePixelWidth = 640;
                bmp.UriSource = new Uri(_pendingWallpaperImagePath, UriKind.Absolute);
                bmp.EndInit();
                bmp.Freeze();
                SkeletonWallpaperImage.Source = bmp;
                SkeletonWallpaperImage.Opacity = 0.55;
                SkeletonIcon.Visibility = Visibility.Collapsed;

                // Slow breathing zoom — the "materializing" feel while layers are dreamt up.
                if (SkeletonWallpaperImage.RenderTransform is ScaleTransform st)
                {
                    var anim = new System.Windows.Media.Animation.DoubleAnimation(1.0, 1.09, new Duration(TimeSpan.FromSeconds(3.2)))
                    {
                        AutoReverse = true,
                        RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever,
                        EasingFunction = new System.Windows.Media.Animation.SineEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseInOut }
                    };
                    st.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
                    st.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
                }
            }
            else
            {
                SkeletonWallpaperImage.Source = null;
                SkeletonWallpaperImage.Opacity = 0;
            }
        }
        catch { }
    }

    private async Task RunGenerationFlowAsync(bool allowReaDeepAnalysis, bool allowSmtcOnlyFallback)
    {
        string reqEarly = (TxtRequirement.Text ?? string.Empty).Trim();
        if (_pendingWallpaperImagePath != null || IsWallpaperMode || IsWallpaperCraftPrompt(reqEarly))
        {
            if (IsWallpaperMode && string.IsNullOrWhiteSpace(reqEarly))
            {
                reqEarly = "生成3D视差壁纸";
            }
            await RunWallpaperCraftFlowAsync(reqEarly);
            return;
        }

        if (_isGenerating) return;
        string reqText = TxtRequirement.Text.Trim();
        if (string.IsNullOrEmpty(reqText))
        {
            ShowProgressBanner("请先描述想要的效果", isWarning: true);
            TaoMotion.ShakeHorizontal(TxtRequirement);
            TxtRequirement.Focus();
            return;
        }

        _isGenerating = true;
        _pendingHostEnableSurface = null;
        UpdateGenerateEnabled();
        UpdateCommitButtonLabel();
        BtnCancel.Visibility = Visibility.Visible;
        BtnCommit.IsEnabled = false;
        ClearPreview(discardDraft: true);
        SetPreviewGeneratingState(true, allowReaDeepAnalysis ? "正在准备深度分析…" : "正在生成…");

        _genCts?.Dispose();
        _genCts = new CancellationTokenSource();
        _genWatch.Restart();
        _elapsedTimer.Start();
        TxtProgressElapsed.Text = "0.0s";
        ShowProgressBanner(allowReaDeepAnalysis ? "正在准备深度分析…" : "正在准备引擎…", isWarning: false);

        var provider = GetSelectedProviderOrDefault("auto");
        var surface = GetSelectedSurface();
        MagicTopBarSlot? slot = surface == MagicSurface.TopBar ? MagicTopBarSlot.Center : null;
        var dockFrame = RadDockRaw.IsChecked == true ? MagicDockFrameStyle.Raw : MagicDockFrameStyle.Squircle;

        var req = new MagicGenerateRequest(
            RequestId: Guid.NewGuid(),
            Provider: provider,
            RequestedSize: surface == MagicSurface.Widget ? GetSelectedSize() : null,
            Requirement: reqText,
            ReplaceWidgetId: _editWidgetId,
            RequestedSurface: surface,
            TopBarSlot: slot,
            LocalAssetPath: _stagedDockAssetPath,
            DockFrameStyle: dockFrame,
            AllowReaDeepAnalysis: allowReaDeepAnalysis,
            AllowSmtcOnlyFallback: allowSmtcOnlyFallback);

        var progress = new Progress<MagicGenerationProgress>(p =>
        {
            if (!_isGenerating) return;
            string msg = string.IsNullOrWhiteSpace(p.StatusMessage) ? FormatPhaseMessage(p.Phase) : p.StatusMessage;
            ShowProgressBanner(msg, isWarning: false);
            PreviewEmptyText.Text = msg;
            SkeletonPhaseText.Text = msg;
        });

        MagicReaConsentRequest? pendingReaConsent = null;
        try
        {
            var result = await _services.MagicWidgets.GenerateAsync(req, progress, _genCts.Token);
            if (result.Outcome == MagicOutcome.Ok && result.Draft != null)
            {
                _activeDraft = result.Draft;
                ShowProgressBanner($"生成完成（{result.Draft.GeneratedBy.ToString().ToLowerInvariant()}）", isWarning: false);
                await MountPreviewAsync(result.Draft);

                // Auto-commit: the materialized widget emerges on the desktop directly — no manual confirmation.
                // On failure we fall back to the manual commit button so nothing is lost.
                await TryAutoCommitActiveDraftAsync();
            }
            else if (result.Outcome == MagicOutcome.NeedsReaConsent && result.ReaConsent != null && !allowReaDeepAnalysis)
            {
                pendingReaConsent = result.ReaConsent;
            }
            else if (result.Outcome == MagicOutcome.Cancelled)
            {
                ShowProgressBanner("已取消生成", isWarning: false);
            }
            else
            {
                string msg = !string.IsNullOrWhiteSpace(result.UserMessage)
                    ? result.UserMessage
                    : FormatOutcomeMessage(result.Outcome, "生成");
                ShowProgressBanner(msg, isWarning: true);
            }
        }
        catch (OperationCanceledException)
        {
            ShowProgressBanner("已取消生成", isWarning: false);
        }
        catch (Exception ex)
        {
            ShowProgressBanner("生成过程出现异常，请稍后重试", isWarning: true);
            ProgressBanner.ToolTip = ex.Message;
        }
        finally
        {
            _isGenerating = false;
            _elapsedTimer.Stop();
            _genWatch.Stop();
            SetPreviewGeneratingState(false);
            BtnCancel.Visibility = Visibility.Collapsed;
            UpdateGenerateEnabled();
        }

        if (pendingReaConsent != null)
        {
            var choice = MagicReaConsentDialog.ShowPrompt(this, pendingReaConsent);
            if (choice == ReaConsentChoice.ProceedWithRea)
            {
                await RunGenerationFlowAsync(allowReaDeepAnalysis: true, allowSmtcOnlyFallback: false);
            }
            else if (choice == ReaConsentChoice.SmtcOnly)
            {
                await RunGenerationFlowAsync(allowReaDeepAnalysis: false, allowSmtcOnlyFallback: true);
            }
            else
            {
                ShowProgressBanner("已取消深度分析", isWarning: false);
            }
        }
    }

    private void CancelBtn_Click(object sender, RoutedEventArgs e)
    {
        try { _services.WallpaperCraft.CancelActive(); } catch { }
        try { _genCts?.Cancel(); } catch { }
    }

    private async Task MountPreviewAsync(MagicDraft draft)
    {
        PreviewEmptyState.Visibility = Visibility.Collapsed;
        PreviewStageScroll.Visibility = Visibility.Collapsed;
        PreviewTopBarStage.Visibility = Visibility.Collapsed;
        PreviewDockStage.Visibility = Visibility.Collapsed;

        string surfaceLabel = draft.Surface switch
        {
            MagicSurface.TopBar => "顶栏组件",
            MagicSurface.Dock => "Dock 图标",
            _ => draft.Size.ToDisplayLabel()
        };
        PreviewMetaText.Text = $"{draft.Title} · {surfaceLabel}";
        PreviewMetaText.ToolTip = PreviewMetaText.Text;

        // Compact permission badges (HTTPS / Loopback / All declared non-clock capabilities / Pure Local)
        PermissionsBadgesPanel.Children.Clear();
        bool hasHttps = !draft.Permissions.ApprovedUrls.IsDefaultOrEmpty;
        bool hasLoopback = !draft.Permissions.LoopbackGrants.IsDefaultOrEmpty;
        var extraCaps = draft.Permissions.Capabilities.IsDefaultOrEmpty
            ? Array.Empty<string>()
            : draft.Permissions.Capabilities
                .Where(c => !string.IsNullOrWhiteSpace(c)
                            && !string.Equals(c, "clock", StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(c, "network", StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(c, "loopback", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

        var details = new List<string>();
        if (!hasHttps && !hasLoopback && extraCaps.Length == 0)
        {
            PermissionsBadgesPanel.Children.Add(MakeBadge("纯本地 · 零网络", MintFg, MintBg));
            BtnTestSources.Visibility = Visibility.Collapsed;
        }
        else
        {
            if (!hasHttps && !hasLoopback)
            {
                PermissionsBadgesPanel.Children.Add(MakeBadge("无外部联网", MintFg, MintBg));
                BtnTestSources.Visibility = Visibility.Collapsed;
            }
            else
            {
                if (hasHttps)
                {
                    PermissionsBadgesPanel.Children.Add(MakeBadge("HTTPS 只读", AccentFg, AccentBg));
                    var hosts = string.Join(" · ", draft.Permissions.ApprovedUrls.Select(x => x.Host).Distinct(StringComparer.OrdinalIgnoreCase));
                    details.Add($"域名: {hosts}");
                }
                if (hasLoopback)
                {
                    PermissionsBadgesPanel.Children.Add(MakeBadge("本机接口授权", WarnFg, WarnBg));
                    var grants = string.Join(" · ", draft.Permissions.LoopbackGrants.Select(g => $"127.0.0.1:{g.Port} {g.Method} {g.PathPrefix}"));
                    details.Add($"本机: {grants}");
                }
                BtnTestSources.Visibility = draft.Surface != MagicSurface.Dock ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        var shownCapLabels = new HashSet<string>(StringComparer.Ordinal);
        foreach (var cap in extraCaps)
        {
            string capLabel = MagicInspectDialog.FormatCapabilityLabel(cap);
            if (string.IsNullOrWhiteSpace(capLabel) || !shownCapLabels.Add(capLabel)) continue;
            bool isSensitive = cap.Equals("clipboardwrite", StringComparison.OrdinalIgnoreCase)
                || cap.Equals("mediacontrol", StringComparison.OrdinalIgnoreCase)
                || cap.Equals("openhttps", StringComparison.OrdinalIgnoreCase);
            PermissionsBadgesPanel.Children.Add(MakeBadge(capLabel, isSensitive ? WarnFg : MintFg, isSensitive ? WarnBg : MintBg));
        }

        if (!draft.ResetStateKeys.IsDefaultOrEmpty)
        {
            PermissionsBadgesPanel.Children.Add(MakeBadge("支持重置记录", WarnFg, WarnBg));
        }

        if (details.Count > 0)
        {
            PermissionsDetailText.Text = string.Join(" | ", details);
            PermissionsDetailText.ToolTip = PermissionsDetailText.Text;
            PermissionsDetailText.Visibility = Visibility.Visible;
        }
        else
        {
            PermissionsDetailText.Visibility = Visibility.Collapsed;
            PermissionsDetailText.ToolTip = null;
        }

        PermissionsStrip.Visibility = Visibility.Visible;
        BtnDiscard.Visibility = Visibility.Visible;
        UpdateCommitButtonLabel();
        BtnCommit.IsEnabled = true;

        if (draft.Surface == MagicSurface.TopBar)
        {
            var tbHost = new MagicTopBarHost(_services.MagicWidgets, draft.WidgetId, isPreview: true, slot: MagicTopBarSlot.Center);
            _previewTopBarHost = tbHost;
            PreviewTopBarHostContainer.Content = tbHost;
            PreviewTopBarStage.Visibility = Visibility.Visible;
            TaoMotion.PlayEnter(PreviewTopBarStage, fromOffsetX: 0, fromOffsetY: 6, fromScale: 0.97, duration: TaoDuration.Snappy);
            await tbHost.AttachPreviewAsync(draft.Ticket);
        }
        else if (draft.Surface == MagicSurface.Dock)
        {
            RenderDockPreview(draft);
            PreviewDockStage.Visibility = Visibility.Visible;
            TaoMotion.PlayEnter(PreviewDockStage, fromOffsetX: 0, fromOffsetY: 6, fromScale: 0.96, duration: TaoDuration.Snappy);
        }
        else
        {
            double u = Math.Clamp(_services.Config.Current.DesktopZones.MicroGridUnitDip, 14.0, 22.0);
            var (spanCols, spanRows) = draft.Size.ToGridSpan();
            PreviewGlassFrame.Width = Math.Round(spanCols * u);
            PreviewGlassFrame.Height = Math.Round(spanRows * u);

            var host = new MagicCardHost(_services.MagicWidgets, draft.WidgetId, isPreview: true);
            _previewHost = host;
            PreviewGlassFrame.Child = host;
            PreviewStageScroll.Visibility = Visibility.Visible;
            TaoMotion.PlayEnter(PreviewGlassFrame, fromOffsetX: 0, fromOffsetY: 6, fromScale: 0.97, duration: TaoDuration.Snappy);
            await host.AttachPreviewAsync(draft.Ticket);
        }
    }

    private void RenderDockPreview(MagicDraft draft)
    {
        _previewDockGif?.Dispose();
        _previewDockGif = null;

        var style = RadDockRaw.IsChecked == true
            ? MagicDockFrameStyle.Raw
            : (draft.DockSpec?.FrameStyle ?? MagicDockFrameStyle.Squircle);
        bool isRaw = style == MagicDockFrameStyle.Raw;

        PreviewDockIconFrame.CornerRadius = new CornerRadius(isRaw ? 0 : 13);
        PreviewDockIconFrame.Background = isRaw ? System.Windows.Media.Brushes.Transparent : Freeze(Color.FromArgb(0x2F, 0x88, 0x88, 0x88));
        PreviewDockIconFrame.BorderBrush = isRaw ? System.Windows.Media.Brushes.Transparent : Freeze(Color.FromArgb(0x42, 0xFF, 0xFF, 0xFF));
        PreviewDockIconFrame.BorderThickness = new Thickness(isRaw ? 0 : 1);
        PreviewDockIconFrame.ClipToBounds = !isRaw;

        string? assetPath = draft.DockSpec?.AssetFullPath ?? _stagedDockAssetPath;
        bool loaded = false;
        if (!string.IsNullOrWhiteSpace(assetPath))
        {
            var gif = new MagicGifImage { Padding = isRaw ? new Thickness(0) : new Thickness(5) };
            if (gif.LoadFromFile(assetPath))
            {
                _previewDockGif = gif;
                PreviewDockIconFrame.Child = gif;
                loaded = true;
            }
            else
            {
                gif.Dispose();
            }
        }

        if (!loaded)
        {
            PreviewDockIconFrame.Child = new MorphIcon
            {
                IconName = string.IsNullOrWhiteSpace(draft.Icon) ? "Sparkles" : draft.Icon,
                IconSize = 24,
                Foreground = Freeze(MagicWidgetRenderer.ParseHexColor(draft.AccentColor, Color.FromRgb(0x59, 0xA4, 0xFF))),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }

        PreviewDockTipText.Text = !string.IsNullOrWhiteSpace(draft.DockSpec?.Tooltip)
            ? draft.DockSpec.Tooltip
            : draft.Title;
    }

    private void ClearPreview(bool discardDraft)
    {
        if (_previewHost != null)
        {
            _ = _previewHost.DetachAsync();
            _previewHost = null;
        }
        if (_previewTopBarHost != null)
        {
            _ = _previewTopBarHost.DetachAsync();
            _previewTopBarHost = null;
        }
        if (_previewDockGif != null)
        {
            _previewDockGif.Dispose();
            _previewDockGif = null;
        }
        PreviewGlassFrame.Child = null;
        PreviewTopBarHostContainer.Content = null;
        PreviewDockIconFrame.Child = null;
        PreviewStageScroll.Visibility = Visibility.Collapsed;
        PreviewTopBarStage.Visibility = Visibility.Collapsed;
        PreviewDockStage.Visibility = Visibility.Collapsed;
        PreviewEmptyState.Visibility = Visibility.Visible;
        PermissionsStrip.Visibility = Visibility.Collapsed;
        BtnDiscard.Visibility = Visibility.Collapsed;
        BtnCommit.IsEnabled = false;
        PreviewMetaText.Text = string.Empty;

        if (discardDraft && _activeDraft != null)
        {
            _services.MagicWidgets.DiscardDraft(_activeDraft.Ticket);
            _activeDraft = null;
        }
    }

    private async void TestSourcesBtn_Click(object sender, RoutedEventArgs e)
    {
        var session = _previewHost?.Session ?? _previewTopBarHost?.Session;
        if (session == null) return;
        BtnTestSources.IsEnabled = false;
        BtnTestSources.Content = "拉取中…";
        try
        {
            var res = await session.TestSourcesNowAsync();
            ShowProgressBanner(res.Outcome == MagicOutcome.Ok ? "数据源连接正常" : (res.ErrorMessage ?? "数据源拉取失败"), isWarning: res.Outcome != MagicOutcome.Ok);
        }
        finally
        {
            BtnTestSources.Content = "测试拉取";
            BtnTestSources.IsEnabled = true;
        }
    }

    private void DiscardBtn_Click(object sender, RoutedEventArgs e)
    {
        _pendingHostEnableSurface = null;
        UpdateCommitButtonLabel();
        ClearPreview(discardDraft: true);
    }

    private MagicSurface? _pendingHostEnableSurface;

    private async void CommitBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_activeDraft == null && _pendingHostEnableSurface.HasValue)
        {
            var retrySurface = _pendingHostEnableSurface.Value;
            BtnCommit.IsEnabled = false;
            try
            {
                EnableHostSurfaceIfNeeded(retrySurface);
                _pendingHostEnableSurface = null;
                Close();
            }
            catch (Exception ex)
            {
                ShowProgressBanner("启用宿主面板失败，请检查配置权限后重试", isWarning: true);
                ProgressBanner.ToolTip = ex.Message;
                BtnCommit.IsEnabled = true;
            }
            return;
        }

        if (_activeDraft == null) return;
        _pendingHostEnableSurface = null;
        BtnCommit.IsEnabled = false;
        await CommitActiveDraftCoreAsync();
    }

    /// <summary>
    /// Auto-commit after successful generation: the widget materializes on the desktop without
    /// manual confirmation. Failures fall back to the manual commit button so no draft is lost.
    /// </summary>
    private async Task TryAutoCommitActiveDraftAsync()
    {
        if (_activeDraft == null) return;
        await CommitActiveDraftCoreAsync();
    }

    private async Task CommitActiveDraftCoreAsync()
    {
        var draft = _activeDraft;
        if (draft == null) return;
        try
        {
            MagicTopBarSlot? overrideSlot = draft.Surface == MagicSurface.TopBar ? MagicTopBarSlot.Center : null;
            MagicDockFrameStyle? overrideDockStyle = draft.Surface == MagicSurface.Dock
                ? (RadDockRaw.IsChecked == true ? MagicDockFrameStyle.Raw : MagicDockFrameStyle.Squircle)
                : null;

            // Notify BEFORE commit: InstalledChanged fires inside CommitAsync, and a queued entry
            // is consumed only when the matching card actually renders — so ordering never drops the reveal.
            try { WidgetsWindow.NotifyStudioCommitted(draft.WidgetId); } catch { }

            var res = await _services.MagicWidgets.CommitAsync(new MagicCommitRequest(
                Ticket: draft.Ticket,
                EnableWidgetsIfDisabled: true,
                ApproveLoopbackGrants: true,
                OverrideTopBarSlot: overrideSlot,
                OverrideDockFrameStyle: overrideDockStyle));
            if (res.Outcome == MagicOutcome.Ok)
            {
                // Ticket is consumed and widget is installed; clear draft before phase-2 host enable so retries never re-submit consumed ticket (R04).
                _activeDraft = null;
                ClearPreview(discardDraft: false);

                try
                {
                    EnableHostSurfaceIfNeeded(draft.Surface);
                    Close();
                }
                catch (Exception hostEx)
                {
                    _pendingHostEnableSurface = draft.Surface;
                    UpdateCommitButtonLabel();
                    BtnCommit.IsEnabled = true;
                    ShowProgressBanner("组件已安装，但启用面板失败，请点击按钮重试", isWarning: true);
                    ProgressBanner.ToolTip = hostEx.Message;
                }
            }
            else
            {
                ShowProgressBanner(res.ErrorMessage ?? FormatOutcomeMessage(res.Outcome, "保存"), isWarning: true);
                BtnCommit.IsEnabled = true;
            }
        }
        catch (Exception ex)
        {
            ShowProgressBanner("保存过程出现异常，请重试", isWarning: true);
            ProgressBanner.ToolTip = ex.Message;
            BtnCommit.IsEnabled = true;
        }
    }

    private void EnableHostSurfaceIfNeeded(MagicSurface surface)
    {
        if (surface == MagicSurface.TopBar && !_services.Config.Current.TopBar.Enabled)
            _services.Config.Update(c => c.TopBar.Enabled = true);
        else if (surface == MagicSurface.Dock && !_services.Config.Current.Dock.Enabled)
            _services.Config.Update(c => c.Dock.Enabled = true);
    }

    private void CmbProvider_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isBindingProvider || !IsLoaded) return;
        if (CmbProvider.SelectedItem is ComboBoxItem ci && ci.Tag is MagicProvider p)
        {
            string val = p.ToString().ToLowerInvariant();
            _services.Config.Update(c => c.MagicWidgets.PreferredProvider = val);
        }
    }

    private void RefreshClis_Click(object sender, RoutedEventArgs e)
    {
        TaoMotion.SpinOnce(RefreshClisIcon);
        _ = DetectClisAsync(forceRefresh: true);
    }
    private void InstallAgy_Click(object sender, RoutedEventArgs e) => OpenHttps("https://antigravity.google/docs/cli-getting-started");
    private void InstallCodex_Click(object sender, RoutedEventArgs e) => OpenHttps("https://developers.openai.com/codex/cli/");
    private void InstallClaude_Click(object sender, RoutedEventArgs e) => OpenHttps("https://code.claude.com/docs/en/setup");

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void CloseBtn_Click(object sender, RoutedEventArgs e) => Close();

    private static void OpenHttps(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    private static Border MakeBadge(string text, Brush fg, Brush bg) => new()
    {
        Background = bg,
        CornerRadius = new CornerRadius(6),
        Padding = new Thickness(7, 2, 7, 2),
        Margin = new Thickness(0, 0, 6, 0),
        Child = new TextBlock { Text = text, FontSize = 10.5, FontWeight = FontWeights.Medium, Foreground = fg }
    };

    private static ComboBoxItem BuildProviderComboItem(MagicProvider iconProvider, MagicProvider tagProvider, string label, bool enabled)
    {
        var row = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        row.Children.Add(new AgentBrandIcon
        {
            Provider = iconProvider,
            IconSize = 15,
            Opacity = enabled ? 1.0 : 0.45,
            Margin = new Thickness(0, 0, 8, 0)
        });
        row.Children.Add(new TextBlock
        {
            Text = label,
            VerticalAlignment = VerticalAlignment.Center
        });
        return new ComboBoxItem
        {
            Content = row,
            Tag = tagProvider,
            IsEnabled = enabled
        };
    }

    private static SolidColorBrush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
