using System.Collections.Immutable;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using TaoView.Controls;
using TaoView.Controls.Magic;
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
        ("FomoPlay 顶栏歌词", "帮我把 FomoPlay 的歌词和播放控件添加到顶栏", MagicSurface.TopBar),
        ("24h AI 资讯", "帮我做一个滚动的24小时AI资讯小组件，每3小时自动更新。", MagicSurface.Widget),
        ("番茄钟 25m", "做一个 25 分钟番茄钟倒计时，带圆环进度、开始/暂停与重置按钮，记录完成轮数", MagicSurface.Widget),
        ("每日喝水", "做一个每日 8 杯水打卡方卡，显示已喝杯数进度环和 +1 / 重置按钮", MagicSurface.Widget),
        ("Dock 动图装饰", "在 Dock 增加一个可爱的动图装饰图标", MagicSurface.Dock),
        ("极简待办", "做一个桌面待办清单，支持输入框新增事项、勾选完成、清理已完成", MagicSurface.Widget)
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
    private MagicCardHost? _previewHost;
    private MagicTopBarHost? _previewTopBarHost;
    private MagicGifImage? _previewDockGif;
    private string? _stagedDockAssetPath;
    private CancellationTokenSource? _genCts;
    private bool _isGenerating;
    private bool _hasReadyCli;
    private bool _isBindingProvider;

    public MagicStudioWindow(ITaoViewServices services, MagicStudioLaunchRequest? launch = null)
    {
        _services = services;
        InitializeComponent();

        ModalNoiseLayer.Background = FrostedNoiseHelper.NoiseBrush;

        _elapsedTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _elapsedTimer.Tick += (_, _) =>
        {
            if (_isGenerating) TxtProgressElapsed.Text = $"{_genWatch.Elapsed.TotalSeconds:0.0}s";
        };

        BuildIdeaChips();
        _services.AgentClis.Changed += OnClisChanged;

        ApplyLaunchContext(launch);
        BindProviders(_services.AgentClis.Current);
        _ = DetectClisAsync(forceRefresh: false);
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
                RadSlotLeft.IsChecked = entry.TopBarSlot == MagicTopBarSlot.CenterLeft;
                RadSlotRight.IsChecked = entry.TopBarSlot != MagicTopBarSlot.CenterLeft;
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
        _elapsedTimer.Stop();
        try { _genCts?.Cancel(); } catch { }
        _genCts?.Dispose();
        _services.AgentClis.Changed -= OnClisChanged;
        ClearPreview(discardDraft: true);
        base.OnClosed(e);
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

    private void UpdateSurfaceOptionPanels()
    {
        if (WidgetSizeOptionsPanel == null || TopBarOptionsPanel == null || DockOptionsPanel == null) return;
        var s = GetSelectedSurface();
        WidgetSizeOptionsPanel.Visibility = (s == null || s == MagicSurface.Widget) ? Visibility.Visible : Visibility.Collapsed;
        TopBarOptionsPanel.Visibility = s == MagicSurface.TopBar ? Visibility.Visible : Visibility.Collapsed;
        DockOptionsPanel.Visibility = s == MagicSurface.Dock ? Visibility.Visible : Visibility.Collapsed;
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
        CliStatusShortText.Text = "检测本机 CLI…";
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
                : (anyProbing ? "检测中…" : "无可用 CLI");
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
        if (_editWidgetId.HasValue)
        {
            BtnCommit.Content = "应用更新";
            return;
        }

        var surface = _activeDraft?.Surface ?? GetSelectedSurface() ?? MagicSurface.Widget;
        BtnCommit.Content = surface switch
        {
            MagicSurface.TopBar => "添加到顶栏",
            MagicSurface.Dock => "添加到 Dock",
            _ => _services.Config.Current.Widgets.Enabled ? "添加到桌面" : "启用小组件并添加到桌面"
        };
    }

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

    private async Task RunGenerationFlowAsync(bool allowReaDeepAnalysis, bool allowSmtcOnlyFallback)
    {
        if (_isGenerating) return;
        string reqText = TxtRequirement.Text.Trim();
        if (string.IsNullOrEmpty(reqText))
        {
            ShowProgressBanner("请先描述想要的效果", isWarning: true);
            TxtRequirement.Focus();
            return;
        }

        _isGenerating = true;
        UpdateGenerateEnabled();
        BtnCancel.Visibility = Visibility.Visible;
        BtnCommit.IsEnabled = false;
        ClearPreview(discardDraft: true);

        _genCts?.Dispose();
        _genCts = new CancellationTokenSource();
        _genWatch.Restart();
        _elapsedTimer.Start();
        TxtProgressElapsed.Text = "0.0s";
        ShowProgressBanner(allowReaDeepAnalysis ? "正在准备深度分析…" : "正在准备引擎…", isWarning: false);

        var provider = GetSelectedProviderOrDefault("auto");
        var surface = GetSelectedSurface();
        MagicTopBarSlot? slot = surface == MagicSurface.TopBar
            ? (RadSlotLeft.IsChecked == true ? MagicTopBarSlot.CenterLeft : MagicTopBarSlot.CenterRight)
            : null;
        var dockFrame = RadDockRaw.IsChecked == true ? MagicDockFrameStyle.Raw : MagicDockFrameStyle.Squircle;

        var req = new MagicGenerateRequest(
            RequestId: Guid.NewGuid(),
            Provider: provider,
            RequestedSize: GetSelectedSize(),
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
            ShowProgressBanner(string.IsNullOrWhiteSpace(p.StatusMessage) ? $"阶段: {p.Phase}" : p.StatusMessage, isWarning: false);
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
                    : $"生成失败（{result.Outcome}）";
                ShowProgressBanner(msg, isWarning: true);
            }
        }
        catch (OperationCanceledException)
        {
            ShowProgressBanner("已取消生成", isWarning: false);
        }
        catch (Exception ex)
        {
            ShowProgressBanner($"生成异常：{ex.Message}", isWarning: true);
        }
        finally
        {
            _isGenerating = false;
            _elapsedTimer.Stop();
            _genWatch.Stop();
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

        // Compact permission badges (HTTPS / Loopback / SMTC / Pure Local)
        PermissionsBadgesPanel.Children.Clear();
        bool hasHttps = !draft.Permissions.ApprovedUrls.IsDefaultOrEmpty;
        bool hasLoopback = !draft.Permissions.LoopbackGrants.IsDefaultOrEmpty;
        bool hasSmtc = !draft.Permissions.Capabilities.IsDefaultOrEmpty &&
            draft.Permissions.Capabilities.Any(c => string.Equals(c, "smtc", StringComparison.OrdinalIgnoreCase) || string.Equals(c, "media", StringComparison.OrdinalIgnoreCase));

        var details = new List<string>();
        if (!hasHttps && !hasLoopback)
        {
            PermissionsBadgesPanel.Children.Add(MakeBadge("纯本地 · 零网络", MintFg, MintBg));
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

        if (hasSmtc)
        {
            PermissionsBadgesPanel.Children.Add(MakeBadge("系统媒体", MintFg, MintBg));
        }

        if (!draft.ResetStateKeys.IsDefaultOrEmpty)
        {
            PermissionsBadgesPanel.Children.Add(MakeBadge($"重置状态: {string.Join(", ", draft.ResetStateKeys)}", WarnFg, WarnBg));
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
            var tbHost = new MagicTopBarHost(_services.MagicWidgets, draft.WidgetId, isPreview: true, slot: draft.TopBarSlot);
            _previewTopBarHost = tbHost;
            PreviewTopBarHostContainer.Content = tbHost;
            PreviewTopBarStage.Visibility = Visibility.Visible;
            await tbHost.AttachPreviewAsync(draft.Ticket);
        }
        else if (draft.Surface == MagicSurface.Dock)
        {
            RenderDockPreview(draft);
            PreviewDockStage.Visibility = Visibility.Visible;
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
        ClearPreview(discardDraft: true);
    }

    private async void CommitBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_activeDraft == null) return;
        BtnCommit.IsEnabled = false;
        try
        {
            MagicTopBarSlot? overrideSlot = _activeDraft.Surface == MagicSurface.TopBar
                ? (RadSlotLeft.IsChecked == true ? MagicTopBarSlot.CenterLeft : MagicTopBarSlot.CenterRight)
                : null;
            MagicDockFrameStyle? overrideDockStyle = _activeDraft.Surface == MagicSurface.Dock
                ? (RadDockRaw.IsChecked == true ? MagicDockFrameStyle.Raw : MagicDockFrameStyle.Squircle)
                : null;

            var res = await _services.MagicWidgets.CommitAsync(new MagicCommitRequest(
                Ticket: _activeDraft.Ticket,
                EnableWidgetsIfDisabled: true,
                ApproveLoopbackGrants: true,
                OverrideTopBarSlot: overrideSlot,
                OverrideDockFrameStyle: overrideDockStyle));
            if (res.Outcome == MagicOutcome.Ok)
            {
                _activeDraft = null;
                ClearPreview(discardDraft: false);
                Close();
            }
            else
            {
                ShowProgressBanner(res.ErrorMessage ?? $"保存失败（{res.Outcome}）", isWarning: true);
                BtnCommit.IsEnabled = true;
            }
        }
        catch (Exception ex)
        {
            ShowProgressBanner($"保存异常：{ex.Message}", isWarning: true);
            BtnCommit.IsEnabled = true;
        }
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

    private void RefreshClis_Click(object sender, RoutedEventArgs e) => _ = DetectClisAsync(forceRefresh: true);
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
