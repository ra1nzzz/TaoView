using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using TaoView.Controls.Motion;
using TaoView.Models;
using TaoView.Services;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Button = System.Windows.Controls.Button;
using Color = System.Windows.Media.Color;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Orientation = System.Windows.Controls.Orientation;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using VerticalAlignment = System.Windows.VerticalAlignment;

namespace TaoView.Controls.Magic;

/// <summary>
/// Compact 24px-high horizontal TopBar host for MagicSurface.TopBar items (installed or 1:1 Studio preview).
/// Uses single-line CharacterEllipsis text (in-place updates, zero per-frame scroll -> 0.00% idle GPU)
/// and isolates all render exceptions cleanly without disturbing the core TopBar.
/// </summary>
public sealed class MagicTopBarHost : Border
{
    private static readonly ConcurrentDictionary<Color, SolidColorBrush> BrushCache = new();
    private static readonly Brush ShellBg = Freeze(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF));
    private static readonly Brush ShellBorder = Freeze(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF));
    private static readonly Brush PrimaryBrush = Freeze(Color.FromRgb(0xFF, 0xFF, 0xFF));
    private static readonly Brush SecondaryBrush = TaoBrushes.TextStrong;
    private static readonly Brush MutedBrush = TaoBrushes.TextMuted;
    private static readonly Brush SuccessBrush = Freeze(Color.FromRgb(0x3A, 0xD2, 0x9F));
    private static readonly Brush WarnBrush = Freeze(Color.FromRgb(0xF2, 0xBE, 0x00));
    private static readonly Brush DangerBrush = Freeze(Color.FromRgb(0xE5, 0x48, 0x4D));
    private static readonly Brush TrackBrush = Freeze(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));
    private static readonly Brush BadgeBg = Freeze(Color.FromArgb(0x20, 0xFF, 0xFF, 0xFF));

    private readonly IMagicWidgetService _service;
    private readonly IShellCoordinator? _shell;
    private readonly Guid? _widgetId;
    private readonly bool _isPreview;
    private readonly CancellationTokenSource _cts = new();

    private IMagicSession? _session;
    private MagicSnapshot? _latestSnapshot;
    private MagicSnapshot? _pendingSnapshot;
    private bool _renderScheduled;
    private bool _disposed;
    private bool _isVisible = true;
    private bool _isPausedByFullscreen;
    private bool _playedMountEntrance;
    private bool _hasRenderedFirstSnapshot;
    private bool _isWideTextTopBar;
    private double _topBarWidth = 1920.0;
    private double _availableCenterWidth = 360.0;

    public Guid? WidgetId => _widgetId;
    public IMagicSession? Session => _session;
    public bool IsWideTextTopBar => _isWideTextTopBar;
    public bool IsIdleHidden { get; private set; }
    public event Action<MagicTopBarHost>? PresentationStateChanged;

    public void InitializeIdleHidden()
    {
        if (_isPreview) return;
        IsIdleHidden = true;
        Visibility = Visibility.Collapsed;
    }

    public void PlayMountEntrance()
    {
        if (_playedMountEntrance || IsIdleHidden) return;
        _playedMountEntrance = true;
        TaoMotion.PlayEnter(this, fromOffsetX: 0, fromOffsetY: -4, fromScale: 0.92, duration: TaoDuration.Snappy);
    }

    public void UpdateLayoutBudget(double topBarWidth, double availableCenterWidth)
    {
        if (double.IsFinite(topBarWidth) && topBarWidth > 0) _topBarWidth = topBarWidth;
        if (double.IsFinite(availableCenterWidth) && availableCenterWidth > 0) _availableCenterWidth = availableCenterWidth;
        ApplyWidthBudget();
    }

    private void ApplyWidthBudget()
    {
        if (_isPreview)
        {
            MaxWidth = _isWideTextTopBar ? 420.0 : 340.0;
            return;
        }

        if (_isWideTextTopBar)
        {
            double eightyPct = Math.Floor(Math.Max(280.0, _topBarWidth * 0.80));
            double cap = Math.Min(eightyPct, Math.Max(220.0, _availableCenterWidth));
            MaxWidth = Math.Max(220.0, cap);
        }
        else
        {
            MaxWidth = Math.Min(Math.Max(480.0, _availableCenterWidth), Math.Max(220.0, _availableCenterWidth));
        }
    }

    public MagicTopBarHost(
        IMagicWidgetService service,
        Guid? widgetId,
        bool isPreview = false,
        MagicTopBarSlot slot = MagicTopBarSlot.Center,
        IShellCoordinator? shell = null)
    {
        _ = slot;
        _service = service;
        _widgetId = widgetId;
        _isPreview = isPreview;
        _shell = shell;

        Height = 24;
        MaxWidth = isPreview ? 420 : 720;
        CornerRadius = new CornerRadius(TaoTokens.RadiusMd);
        Background = Brushes.Transparent;
        BorderBrush = Brushes.Transparent;
        BorderThickness = new Thickness(0);
        Padding = new Thickness(6, 0, 6, 0);
        VerticalAlignment = VerticalAlignment.Center;
        HorizontalAlignment = HorizontalAlignment.Center;
        SnapsToDevicePixels = true;
        ClipToBounds = true;

        Loaded += (_, _) => SetActivity(visible: true, pausedByFullscreen: _isPausedByFullscreen);
        Unloaded += (_, _) => SetActivity(visible: false, pausedByFullscreen: _isPausedByFullscreen);

        if (!isPreview && widgetId.HasValue)
        {
            BuildContextMenu(widgetId.Value);
        }
    }

    public async Task AttachInstalledAsync(Guid widgetId)
    {
        if (_disposed) return;
        ShowFallbackText("加载中…");
        try
        {
            var res = await _service.OpenInstalledAsync(widgetId, _cts.Token);
            if (_disposed)
            {
                if (res.Value != null) await res.Value.DisposeAsync();
                return;
            }

            if (res.Outcome == MagicOutcome.Ok && res.Value != null)
            {
                AttachSession(res.Value);
            }
            else
            {
                ShowFallbackText(res.ErrorMessage ?? "加载失败", isWarn: true);
            }
        }
        catch (OperationCanceledException) { }
        catch
        {
            if (!_disposed) ShowFallbackText("加载异常", isWarn: true);
        }
    }

    public async Task AttachPreviewAsync(Guid ticket)
    {
        if (_disposed) return;
        ShowFallbackText("加载中…");
        try
        {
            var res = await _service.OpenPreviewAsync(ticket, _cts.Token);
            if (_disposed)
            {
                if (res.Value != null) await res.Value.DisposeAsync();
                return;
            }

            if (res.Outcome == MagicOutcome.Ok && res.Value != null)
            {
                AttachSession(res.Value);
            }
            else
            {
                ShowFallbackText(res.ErrorMessage ?? "预览失败", isWarn: true);
            }
        }
        catch (OperationCanceledException) { }
        catch
        {
            if (!_disposed) ShowFallbackText("预览异常", isWarn: true);
        }
    }

    public void SetActivity(bool visible, bool pausedByFullscreen)
    {
        _isVisible = visible;
        _isPausedByFullscreen = pausedByFullscreen;
        try
        {
            _session?.SetActivity(new MagicActivity(visible, pausedByFullscreen));
        }
        catch { }
    }

    public async Task DetachAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts.Cancel(); } catch { }

        var session = Interlocked.Exchange(ref _session, null);
        if (session != null)
        {
            session.Changed -= OnSessionSnapshotChanged;
            try { await session.DisposeAsync(); } catch { }
        }
        _cts.Dispose();
    }

    private void AttachSession(IMagicSession session)
    {
        _session = session;
        session.Changed += OnSessionSnapshotChanged;
        session.SetActivity(new MagicActivity(_isVisible, _isPausedByFullscreen));
        EnqueueSnapshot(session.Current);
    }

    private void OnSessionSnapshotChanged(MagicSnapshot snapshot)
    {
        if (_disposed) return;
        EnqueueSnapshot(snapshot);
    }

    private void EnqueueSnapshot(MagicSnapshot snapshot)
    {
        Volatile.Write(ref _pendingSnapshot, snapshot);
        if (_renderScheduled) return;
        _renderScheduled = true;

        Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            _renderScheduled = false;
            if (_disposed) return;
            var next = Interlocked.Exchange(ref _pendingSnapshot, null);
            if (next != null)
            {
                _latestSnapshot = next;
                RenderSnapshotSafe(next);
            }
        });
    }

    private void RenderSnapshotSafe(MagicSnapshot snap)
    {
        if (_disposed) return;

        bool wideChanged = _isWideTextTopBar != snap.IsWideTextTopBar;
        _isWideTextTopBar = snap.IsWideTextTopBar;
        bool shouldHide = !_isPreview && snap.HideWhenIdle && !snap.IsActiveWorking;

        if (shouldHide)
        {
            ToolTip = string.IsNullOrWhiteSpace(snap.BannerNotice) ? snap.Title : $"{snap.Title} · {snap.BannerNotice}";
            bool wasHidden = IsIdleHidden;
            IsIdleHidden = true;

            if (!_hasRenderedFirstSnapshot)
            {
                _hasRenderedFirstSnapshot = true;
                Visibility = Visibility.Collapsed;
                PresentationStateChanged?.Invoke(this);
            }
            else if (!wasHidden)
            {
                PresentationStateChanged?.Invoke(this);
                TaoMotion.PlayExit(this, () =>
                {
                    if (IsIdleHidden && !_disposed)
                        Visibility = Visibility.Collapsed;
                }, toOffsetY: -4.0, toScale: 0.96);
            }
            else if (wideChanged)
            {
                PresentationStateChanged?.Invoke(this);
            }
            return;
        }

        bool frameless = _isWideTextTopBar || IsPureTextTree(snap.Root);
        if (frameless)
        {
            Background = Brushes.Transparent;
            BorderBrush = Brushes.Transparent;
            BorderThickness = new Thickness(0);
            Padding = new Thickness(6, 0, 6, 0);
        }
        else
        {
            Background = ShellBg;
            BorderBrush = ShellBorder;
            BorderThickness = new Thickness(1);
            Padding = new Thickness(9, 0, 9, 0);
        }

        ApplyWidthBudget();

        if (snap.Health == MagicHealth.Tripped)
        {
            ShowFallbackText($"{snap.Title} · 已隔离", isWarn: true);
        }
        else if (snap.Root == null)
        {
            ShowFallbackText(snap.Title);
        }
        else
        {
            try
            {
                Color accentColor = MagicWidgetRenderer.ParseHexColor(snap.AccentColor, Color.FromRgb(0x3D, 0x7F, 0xFF));
                Brush accentBrush = Freeze(accentColor);

                var row = RenderCompactNode(snap.Root, accentBrush, depth: 0);
                Child = row;
                ToolTip = string.IsNullOrWhiteSpace(snap.BannerNotice) ? snap.Title : $"{snap.Title} · {snap.BannerNotice}";
            }
            catch (Exception ex)
            {
                try { _session?.ReportRenderFault(snap.Sequence, ex.Message); } catch { }
                ShowFallbackText("渲染异常", isWarn: true);
            }
        }

        bool wasIdleHidden = IsIdleHidden;
        IsIdleHidden = false;
        _hasRenderedFirstSnapshot = true;

        if (wasIdleHidden || Visibility != Visibility.Visible)
        {
            Visibility = Visibility.Visible;
            TaoMotion.PlayEnter(this, fromOffsetX: 0, fromOffsetY: -4, fromScale: 0.95, duration: TaoDuration.Snappy);
            PresentationStateChanged?.Invoke(this);
        }
        else if (wideChanged)
        {
            PresentationStateChanged?.Invoke(this);
        }
    }

    private UIElement RenderCompactNode(MagicViewNode node, Brush accentBrush, int depth)
    {
        if (depth > 4) return new Border();

        switch (node.Kind)
        {
            case MagicNodeKind.HStack:
            case MagicNodeKind.VStack:
            case MagicNodeKind.Grid:
            case MagicNodeKind.Card:
                return RenderHorizontalGroup(node, accentBrush, depth);

            case MagicNodeKind.Icon:
                return new MorphIcon
                {
                    IconName = string.IsNullOrWhiteSpace(node.Icon) ? "Music" : node.Icon,
                    IconSize = node.Size > 0 ? Math.Clamp(node.Size, 11, 14) : 12.5,
                    Foreground = ResolveTone(node.Tone, accentBrush),
                    VerticalAlignment = VerticalAlignment.Center
                };

            case MagicNodeKind.Text:
            case MagicNodeKind.Metric:
                {
                    string display = node.Kind == MagicNodeKind.Metric && !string.IsNullOrWhiteSpace(node.Unit)
                        ? $"{node.Text}{node.Unit}"
                        : node.Text;
                    double textMaxWidth = _isWideTextTopBar
                        ? double.PositiveInfinity
                        : Math.Max(360.0, _availableCenterWidth - 24.0);
                    var tb = new TextBlock
                    {
                        Text = display,
                        ToolTip = string.IsNullOrWhiteSpace(display) ? null : display,
                        FontSize = node.Role == MagicTextRole.Caption ? 11.0 : 12.0,
                        FontWeight = node.Role is MagicTextRole.Heading or MagicTextRole.Title
                            ? FontWeights.SemiBold
                            : FontWeights.Normal,
                        Foreground = ResolveTone(node.Tone, accentBrush),
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        TextWrapping = TextWrapping.NoWrap,
                        MaxWidth = textMaxWidth,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    if (node.CanClick)
                    {
                        tb.Cursor = System.Windows.Input.Cursors.Hand;
                        tb.MouseLeftButtonUp += (_, e) =>
                        {
                            e.Handled = true;
                            DispatchClick(node.Id);
                        };
                    }
                    return tb;
                }

            case MagicNodeKind.Badge:
                return new Border
                {
                    Background = BadgeBg,
                    CornerRadius = new CornerRadius(TaoTokens.RadiusChip),
                    Padding = new Thickness(5, 1, 5, 1),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = node.Text,
                        FontSize = TaoTokens.TypeMicro,
                        FontWeight = FontWeights.Medium,
                        Foreground = ResolveTone(node.Tone, accentBrush),
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        MaxWidth = 80
                    }
                };

            case MagicNodeKind.ProgressBar:
                {
                    double frac = node.Max > 0 ? Math.Clamp(node.Value / node.Max, 0.0, 1.0) : 0.0;
                    var outer = new Border
                    {
                        Width = 46,
                        Height = 3.5,
                        CornerRadius = new CornerRadius(TaoTokens.RadiusXs),
                        Background = TrackBrush,
                        VerticalAlignment = VerticalAlignment.Center,
                        ClipToBounds = true
                    };
                    outer.Child = new Border
                    {
                        Width = Math.Round(46 * frac),
                        HorizontalAlignment = HorizontalAlignment.Left,
                        CornerRadius = new CornerRadius(TaoTokens.RadiusXs),
                        Background = ResolveTone(node.Tone == MagicTone.Primary ? MagicTone.Accent : node.Tone, accentBrush)
                    };
                    return outer;
                }

            case MagicNodeKind.IconButton:
                {
                    string iconName = string.IsNullOrWhiteSpace(node.Icon) ? "Play" : node.Icon;
                    var iconCtrl = new MorphIcon
                    {
                        IconName = iconName,
                        IconSize = 12,
                        Foreground = ResolveTone(node.Tone, accentBrush),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    var btn = new Button
                    {
                        Style = TryFindResource("TaoTopBarButtonStyle") as Style,
                        Width = 22,
                        Height = 20,
                        Padding = new Thickness(0),
                        VerticalAlignment = VerticalAlignment.Center,
                        ToolTip = string.IsNullOrWhiteSpace(node.Text) ? null : node.Text,
                        Content = iconCtrl
                    };
                    if (node.CanClick)
                    {
                        btn.Click += (_, e) =>
                        {
                            e.Handled = true;
                            if (iconName.Equals("refreshcw", StringComparison.OrdinalIgnoreCase))
                                TaoMotion.SpinOnce(iconCtrl);
                            DispatchClick(node.Id);
                        };
                    }
                    return btn;
                }

            case MagicNodeKind.Button:
                {
                    var btn = new Button
                    {
                        Style = TryFindResource("TaoTopBarButtonStyle") as Style,
                        Height = 20,
                        Padding = new Thickness(6, 0, 6, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                        FontSize = TaoTokens.TypeCaption,
                        Foreground = ResolveTone(node.Tone, accentBrush),
                        Content = string.IsNullOrWhiteSpace(node.Text) ? "操作" : node.Text
                    };
                    if (node.CanClick)
                    {
                        btn.Click += (_, e) =>
                        {
                            e.Handled = true;
                            DispatchClick(node.Id);
                        };
                    }
                    return btn;
                }

            case MagicNodeKind.Divider:
                return new Border
                {
                    Width = 1,
                    Height = 11,
                    Background = TrackBrush,
                    VerticalAlignment = VerticalAlignment.Center
                };

            case MagicNodeKind.Spacer:
                return new Border { Width = 4, Height = 1, Background = Brushes.Transparent };

            default:
                return new Border();
        }
    }

    private UIElement RenderHorizontalGroup(MagicViewNode node, Brush accentBrush, int depth)
    {
        if (node.Children.IsDefaultOrEmpty)
        {
            return new Border();
        }

        double gap = Math.Clamp(node.Gap, 2, 8);
        bool hasGrowChild = node.Children.Any(c => c.Grow > 0 || c.Kind == MagicNodeKind.Text);

        if (hasGrowChild && depth == 0)
        {
            var grid = new Grid { VerticalAlignment = VerticalAlignment.Center };
            int idx = 0;
            bool assignedStar = false;
            foreach (var child in node.Children)
            {
                bool makeStar = !assignedStar && (child.Grow > 0 || child.Kind == MagicNodeKind.Text);
                if (makeStar) assignedStar = true;

                grid.ColumnDefinitions.Add(new ColumnDefinition
                {
                    Width = makeStar ? new GridLength(1, GridUnitType.Star) : GridLength.Auto
                });

                var el = RenderCompactNode(child, accentBrush, depth + 1);
                if (el is FrameworkElement fe && idx > 0)
                {
                    fe.Margin = new Thickness(gap, 0, 0, 0);
                }
                Grid.SetColumn(el, idx);
                grid.Children.Add(el);
                idx++;
            }
            return grid;
        }

        var sp = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        for (int i = 0; i < node.Children.Length; i++)
        {
            var el = RenderCompactNode(node.Children[i], accentBrush, depth + 1);
            if (el is FrameworkElement fe && i > 0)
            {
                fe.Margin = new Thickness(gap, 0, 0, 0);
            }
            sp.Children.Add(el);
        }
        return sp;
    }

    private void DispatchClick(string nodeId)
    {
        var session = _session;
        var snap = _latestSnapshot;
        if (_disposed || session == null || snap == null) return;

        var input = new MagicInput(
            Revision: snap.Revision,
            SnapshotSequence: snap.Sequence,
            NodeId: nodeId,
            Trigger: MagicTrigger.Click);

        _ = DispatchSafeAsync(session, input);
    }

    private async Task DispatchSafeAsync(IMagicSession session, MagicInput input)
    {
        try
        {
            var res = await session.DispatchAsync(input, _cts.Token);
            if (!_disposed && res.Outcome == MagicOutcome.Ok && res.Value != null)
            {
                EnqueueSnapshot(res.Value);
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private void ShowFallbackText(string text, bool isWarn = false)
    {
        Child = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new MorphIcon
                {
                    IconName = "Sparkles",
                    IconSize = 11.5,
                    Foreground = isWarn ? WarnBrush : MutedBrush,
                    Margin = new Thickness(0, 0, 5, 0),
                    VerticalAlignment = VerticalAlignment.Center
                },
                new TextBlock
                {
                    Text = text,
                    FontSize = TaoTokens.TypeCaption,
                    Foreground = isWarn ? WarnBrush : SecondaryBrush,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxWidth = 180,
                    VerticalAlignment = VerticalAlignment.Center
                }
            }
        };
    }

    private void BuildContextMenu(Guid wid)
    {
        var menu = new ContextMenu
        {
            Style = TryFindResource("TaoContextMenuStyle") as Style
        };
        var itemStyle = TryFindResource("TaoMenuItemStyle") as Style;
        var dangerStyle = TryFindResource("TaoDangerMenuItemStyle") as Style;
        var sepStyle = TryFindResource("TaoMenuSeparatorStyle") as Style;

        if (_shell != null)
        {
            var editMi = new MenuItem { Header = "微调组件", Style = itemStyle };
            editMi.Click += (_, _) => _shell.OpenMagicStudio(editWidgetId: wid);
            menu.Items.Add(editMi);
        }

        var refreshMi = new MenuItem { Header = "刷新数据", Style = itemStyle };
        refreshMi.Click += async (_, _) => await _service.ChangeAsync(new MagicChangeRequest(wid, MagicEdit.RefreshSources));
        menu.Items.Add(refreshMi);

        menu.Items.Add(new Separator { Style = sepStyle });

        var hideMi = new MenuItem { Header = "隐藏", Style = itemStyle };
        hideMi.Click += async (_, _) => await _service.ChangeAsync(new MagicChangeRequest(wid, MagicEdit.Hide));
        menu.Items.Add(hideMi);

        var delMi = new MenuItem { Style = dangerStyle };
        TaoMotion.BindMenuItemConfirm(delMi, "移除组件", "再点确认移除",
            () => _service.ChangeAsync(new MagicChangeRequest(wid, MagicEdit.Delete)));
        menu.Items.Add(delMi);

        ContextMenu = menu;
    }

    private static bool IsPureTextTree(MagicViewNode? node)
    {
        if (node == null) return true;
        if (node.Kind is MagicNodeKind.Button or MagicNodeKind.IconButton or MagicNodeKind.ProgressBar or MagicNodeKind.Badge or MagicNodeKind.Toggle)
            return false;
        if (!node.Children.IsDefaultOrEmpty)
        {
            foreach (var ch in node.Children)
            {
                if (!IsPureTextTree(ch)) return false;
            }
        }
        return true;
    }

    private static Brush ResolveTone(MagicTone tone, Brush accentBrush) => tone switch
    {
        MagicTone.Muted => MutedBrush,
        MagicTone.Accent => accentBrush,
        MagicTone.Success => SuccessBrush,
        MagicTone.Warning => WarnBrush,
        MagicTone.Danger => DangerBrush,
        _ => PrimaryBrush
    };

    private static SolidColorBrush Freeze(Color c) => BrushCache.GetOrAdd(c, static col =>
    {
        var b = new SolidColorBrush(col);
        b.Freeze();
        return b;
    });
}
