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
/// Isolated per-card host for a Magic Widget (installed or preview).
/// Manages IMagicSession lifecycle, coalesces snapshots onto the UI Dispatcher,
/// catches all rendering exceptions, and renders a concise in-card recovery view when Tripped.
/// </summary>
public sealed class MagicCardHost : Grid
{
    private static readonly Brush PrimaryBrush = Freeze(Color.FromRgb(0xFF, 0xFF, 0xFF));
    private static readonly Brush MutedBrush = TaoBrushes.TextMuted;
    private static readonly Brush WarnBrush = Freeze(Color.FromRgb(0xF2, 0xBE, 0x00));
    private static readonly Brush BannerBg = Freeze(Color.FromArgb(0x28, 0xF2, 0xBE, 0x00));
    private static readonly Brush BannerBorder = Freeze(Color.FromArgb(0x66, 0xF2, 0xBE, 0x00));

    private readonly IMagicWidgetService _service;
    private readonly Guid? _widgetId;
    private readonly bool _isPreview;
    private readonly Dictionary<string, string> _inputDrafts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _listPages = new(StringComparer.Ordinal);
    private readonly List<MagicFeedControl> _activeFeeds = new();

    private IMagicSession? _session;
    private MagicSnapshot? _latestSnapshot;
    private MagicSnapshot? _pendingSnapshot;
    private DispatcherTimer? _feedRotateTimer;
    private bool _renderScheduled;
    private bool _disposed;
    private bool _isVisible = true;
    private bool _isPausedByFullscreen;
    private bool _isPointerOver;
    private bool _hasRenderedContent;
    private string? _focusedInputId;
    private int _focusedCaretIndex;
    private readonly CancellationTokenSource _cts = new();

    public IMagicSession? Session => _session;

    public MagicCardHost(IMagicWidgetService service, Guid? widgetId, bool isPreview = false)
    {
        _service = service;
        _widgetId = widgetId;
        _isPreview = isPreview;
        Background = Brushes.Transparent;
        ClipToBounds = true;

        // Pause activity & feed rotation on transient unload / hover; outer container calls DetachAsync() on permanent teardown
        Loaded += (_, _) => SetActivity(visible: true, pausedByFullscreen: _isPausedByFullscreen);
        Unloaded += (_, _) => SetActivity(visible: false, pausedByFullscreen: _isPausedByFullscreen);
        MouseEnter += (_, _) => { _isPointerOver = true; SyncFeedRotateTimer(); };
        MouseLeave += (_, _) => { _isPointerOver = false; SyncFeedRotateTimer(); };
    }

    public async Task AttachInstalledAsync(Guid widgetId)
    {
        if (_disposed) return;
        ShowLoadingState();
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
                RenderRecoveryView("魔法面板", res.ErrorMessage ?? "加载失败");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            TaoLog.Error("MagicCardHost", "AttachInstalledAsync failed", ex);
            if (!_disposed) RenderRecoveryView("魔法面板", "加载组件时发生异常，请点击重试");
        }
    }

    public async Task AttachPreviewAsync(Guid ticket)
    {
        if (_disposed) return;
        ShowLoadingState();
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
                RenderRecoveryView("预览失败", res.ErrorMessage ?? "无法创建预览");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            TaoLog.Error("MagicCardHost", "AttachPreviewAsync failed", ex);
            if (!_disposed) RenderRecoveryView("预览失败", "创建预览时发生异常");
        }
    }

    public void SetActivity(bool visible, bool pausedByFullscreen)
    {
        _isVisible = visible;
        _isPausedByFullscreen = pausedByFullscreen;
        SyncFeedRotateTimer();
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
        _feedRotateTimer?.Stop();
        _feedRotateTimer = null;
        _activeFeeds.Clear();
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
        session.SetActivity(new MagicActivity(Visible: true, PausedByFullscreen: false));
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

        if (snap.Health == MagicHealth.Tripped)
        {
            string reason = snap.BannerNotice
                ?? (snap.Issues.IsDefaultOrEmpty ? "运行异常次数过多" : snap.Issues[0].Message);
            RenderRecoveryView(snap.Title, reason);
            return;
        }

        if (snap.Root == null)
        {
            RenderRecoveryView(snap.Title, snap.BannerNotice ?? "内容为空");
            return;
        }

        try
        {
            var renderer = new MagicWidgetRenderer(
                resourceHost: this,
                inputDrafts: _inputDrafts,
                listPages: _listPages,
                onAction: HandleAction,
                requestRerender: () =>
                {
                    if (_latestSnapshot != null) RenderSnapshotSafe(_latestSnapshot);
                },
                onFocusChanged: (id, caret) =>
                {
                    _focusedInputId = id;
                    _focusedCaretIndex = caret;
                },
                onOpenFeedItem: HandleOpenFeedItem,
                cardSize: snap.Size,
                isSourceLoading: snap.IsSourceLoading,
                onToggleFeedPin: HandleToggleFeedPin)
            {
                ActiveFocusedInputId = _focusedInputId,
                ActiveFocusedCaretIndex = _focusedCaretIndex
            };

            var visual = renderer.Render(snap.Root, snap.AccentColor);
            _activeFeeds.Clear();
            _activeFeeds.AddRange(renderer.RenderedFeeds);
            SyncFeedRotateTimer();
            Children.Clear();

            bool showNotice = !string.IsNullOrWhiteSpace(snap.BannerNotice) || snap.IsSourceStale;
            if (!showNotice)
            {
                Children.Add(visual);
            }
            else
            {
                var wrapper = new Grid();
                wrapper.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                wrapper.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                Grid.SetRow(visual, 0);
                wrapper.Children.Add(visual);

                string notice = !string.IsNullOrWhiteSpace(snap.BannerNotice)
                    ? snap.BannerNotice
                    : "数据已缓存（等待刷新）";
                var pill = new Border
                {
                    Background = BannerBg,
                    BorderBrush = BannerBorder,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(TaoTokens.RadiusChip),
                    Padding = new Thickness(6, 2, 6, 2),
                    Margin = new Thickness(0, 4, 0, 0),
                    Child = new TextBlock
                    {
                        Text = notice,
                        FontSize = TaoTokens.TypeMicro,
                        Foreground = WarnBrush,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    }
                };
                Grid.SetRow(pill, 1);
                wrapper.Children.Add(pill);
                Children.Add(wrapper);
            }

            if (!_hasRenderedContent)
            {
                _hasRenderedContent = true;
                TaoMotion.PlayEnter(visual, fromOffsetX: 0, fromOffsetY: 4, fromScale: 0.99, duration: TaoDuration.Micro);
            }

            if (renderer.RestoredFocusTextBox != null)
            {
                var restoreTb = renderer.RestoredFocusTextBox;
                int caret = Math.Clamp(_focusedCaretIndex, 0, restoreTb.Text.Length);
                Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
                {
                    if (_disposed) return;
                    restoreTb.Focus();
                    restoreTb.CaretIndex = Math.Clamp(caret, 0, restoreTb.Text.Length);
                });
            }
        }
        catch (Exception ex)
        {
            try { _session?.ReportRenderFault(snap.Sequence, ex.Message); } catch { }
            RenderRecoveryView(snap.Title, "渲染异常");
        }
    }

    private void HandleAction(string nodeId, MagicTrigger trigger, string? text, bool? isChecked, Guid? rowId)
    {
        var session = _session;
        var snap = _latestSnapshot;
        if (_disposed || session == null || snap == null) return;

        var input = new MagicInput(
            Revision: snap.Revision,
            SnapshotSequence: snap.Sequence,
            NodeId: nodeId,
            Trigger: trigger,
            Text: text,
            Checked: isChecked,
            RowId: rowId);

        _ = DispatchSafeAsync(session, input);
    }

    private void HandleOpenFeedItem(string nodeId, string sourceId, string itemKey)
    {
        var session = _session;
        var snap = _latestSnapshot;
        if (_disposed || session == null || snap == null) return;

        var input = new MagicInput(
            Revision: snap.Revision,
            SnapshotSequence: snap.Sequence,
            NodeId: nodeId,
            Trigger: MagicTrigger.OpenFeedItem,
            SourceId: sourceId,
            ItemKey: itemKey);

        _ = DispatchSafeAsync(session, input);
    }

    private void HandleToggleFeedPin(string nodeId, string sourceId, string itemKey)
    {
        var session = _session;
        var snap = _latestSnapshot;
        if (_disposed || session == null || snap == null) return;

        var input = new MagicInput(
            Revision: snap.Revision,
            SnapshotSequence: snap.Sequence,
            NodeId: nodeId,
            Trigger: MagicTrigger.ToggleFeedPin,
            SourceId: sourceId,
            ItemKey: itemKey);

        _ = DispatchSafeAsync(session, input);
    }

    private void SyncFeedRotateTimer()
    {
        if (_disposed || !_isVisible || _isPausedByFullscreen || _isPointerOver)
        {
            _feedRotateTimer?.Stop();
            return;
        }

        int minSec = int.MaxValue;
        foreach (var feed in _activeFeeds)
        {
            if (feed.RotateSeconds > 0 && feed.TotalPages > 1 && feed.RotateSeconds < minSec)
            {
                minSec = feed.RotateSeconds;
            }
        }

        if (minSec == int.MaxValue)
        {
            _feedRotateTimer?.Stop();
            return;
        }

        var interval = TimeSpan.FromSeconds(Math.Clamp(minSec, 4, 30));
        if (_feedRotateTimer == null)
        {
            _feedRotateTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = interval };
            _feedRotateTimer.Tick += OnFeedRotateTick;
        }
        else if (_feedRotateTimer.Interval != interval)
        {
            _feedRotateTimer.Interval = interval;
        }

        if (!_feedRotateTimer.IsEnabled)
        {
            _feedRotateTimer.Start();
        }
    }

    private void OnFeedRotateTick(object? sender, EventArgs e)
    {
        if (_disposed || !_isVisible || _isPausedByFullscreen || _isPointerOver)
        {
            _feedRotateTimer?.Stop();
            return;
        }

        foreach (var feed in _activeFeeds)
        {
            if (feed.RotateSeconds > 0 && feed.TotalPages > 1)
            {
                feed.StepPage(1);
            }
        }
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

    private void ShowLoadingState()
    {
        Children.Clear();
        Children.Add(new TextBlock
        {
            Text = "加载中…",
            FontSize = TaoTokens.TypeCaption,
            Foreground = MutedBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        });
    }

    private void RenderRecoveryView(string title, string reason)
    {
        _activeFeeds.Clear();
        SyncFeedRotateTimer();
        Children.Clear();

        var sp = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };

        var header = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 4)
        };
        header.Children.Add(new MorphIcon
        {
            IconName = "Sparkles",
            IconSize = 13,
            Foreground = WarnBrush,
            Margin = new Thickness(0, 0, 5, 0)
        });
        header.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(title) ? "魔法面板" : title,
            FontSize = TaoTokens.TypeBody,
            FontWeight = FontWeights.SemiBold,
            Foreground = PrimaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 180
        });
        sp.Children.Add(header);

        sp.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(reason) ? "已安全隔离" : $"已安全隔离 · {reason}",
            FontSize = TaoTokens.TypeMicro,
            Foreground = WarnBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxHeight = 32,
            Margin = new Thickness(4, 0, 4, 8)
        });

        if (!_isPreview && _widgetId.HasValue)
        {
            Guid wid = _widgetId.Value;
            var btnRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center
            };

            btnRow.Children.Add(CreateRecoveryBtn("重试", () => _ = _service.ChangeAsync(new MagicChangeRequest(wid, MagicEdit.Retry))));
            var resetBtn = CreateRecoveryBtn("重置", null);
            resetBtn.Click += (_, e) =>
            {
                e.Handled = true;
                TaoMotion.ArmOrExecute(resetBtn, "再点重置", () => _ = ResetRecoveryWidgetAsync(wid, resetBtn));
            };
            btnRow.Children.Add(resetBtn);
            btnRow.Children.Add(CreateRecoveryBtn("隐藏", () => _ = _service.ChangeAsync(new MagicChangeRequest(wid, MagicEdit.Hide))));
            sp.Children.Add(btnRow);
        }

        Children.Add(sp);
    }

    private async Task ResetRecoveryWidgetAsync(Guid wid, Button resetBtn)
    {
        try
        {
            var res = await _service.ChangeAsync(new MagicChangeRequest(wid, MagicEdit.ResetState));
            if (_disposed) return;
            if (res.Outcome == MagicOutcome.Ok)
                TaoMotion.FlashButtonFeedback(resetBtn, "已重置 ✓");
            else
                TaoMotion.ShakeHorizontal(resetBtn);
        }
        catch (Exception ex)
        {
            TaoLog.Error("MagicCardHost", "ResetRecoveryWidgetAsync failed", ex);
            if (!_disposed) TaoMotion.ShakeHorizontal(resetBtn);
        }
    }

    private Button CreateRecoveryBtn(string label, Action? onClick)
    {
        var btn = new Button
        {
            Content = label,
            Style = TryFindResource("MagicSubtleButtonStyle") as Style,
            Padding = new Thickness(8, 3, 8, 3),
            Margin = new Thickness(2.5, 0, 2.5, 0),
            FontSize = TaoTokens.TypeCaption
        };
        if (onClick != null)
        {
            btn.Click += (_, e) =>
            {
                e.Handled = true;
                onClick();
            };
        }
        return btn;
    }

    private static SolidColorBrush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
