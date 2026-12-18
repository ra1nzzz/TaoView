using System.Collections.Immutable;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using TaoView.Controls.Motion;
using TaoView.Models;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Cursors = System.Windows.Input.Cursors;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Orientation = System.Windows.Controls.Orientation;
using Point = System.Windows.Point;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using VerticalAlignment = System.Windows.VerticalAlignment;

namespace TaoView.Controls.Magic;

/// <summary>
/// Ultra-lightweight in-place paginated news/RSS/X-timeline feed ticker for Magic Widgets.
/// Updates fixed row slots in-place without rebuilding visual trees, supports hover-pause,
/// mouse-wheel paging, optional row pinning (pinned items never evicted on refresh),
/// 1s-throttled HTTPS link clicks, and zero animation clock leaks on Unloaded.
/// </summary>
public sealed class MagicFeedControl : Grid
{
    private static readonly Brush PrimaryText = TaoBrushes.TextPrimary;
    private static readonly Brush MutedText = TaoBrushes.TextMuted;
    private static readonly Brush RowHoverBg = Freeze(Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF));
    private static readonly Brush PinnedRowBg = Freeze(Color.FromArgb(0x18, 0x3D, 0x7F, 0xFF));
    private static readonly Brush PinActiveBrush = Freeze(Color.FromRgb(0xF6, 0xC4, 0x45));
    private static readonly Brush PinIdleBrush = TaoBrushes.TextFaint;
    private static readonly Brush DotInactive = Freeze(Color.FromArgb(0x45, 0xFF, 0xFF, 0xFF));

    private sealed class FeedRowSlot
    {
        public required Border Container { get; init; }
        public required TextBlock TitleText { get; init; }
        public required TextBlock TimeText { get; init; }
        public Border? PinButton { get; init; }
        public MorphIcon? PinIcon { get; init; }
        public MagicFeedItemView? BoundItem { get; set; }
    }

    private readonly string _nodeId;
    private readonly ImmutableArray<MagicFeedItemView> _items;
    private readonly int _pageSize;
    private readonly bool _pinnable;
    private readonly Brush _accentBrush;
    private readonly Action<int> _onPageChanged;
    private readonly Action<string, string, string> _onOpenItem;
    private readonly Action<string, string, string> _onTogglePin;
    private readonly StackPanel _rowsHost;
    private readonly StackPanel _pagerRow;
    private readonly Grid _dotsContainer;
    private readonly StackPanel _dotsHost;
    private readonly Border _activePill;
    private readonly ScaleTransform _activePillScale;
    private readonly TranslateTransform _activePillTx;
    private readonly TextBlock _pageNumText;
    private readonly TextBlock _emptyText;
    private readonly List<FeedRowSlot> _rowSlots = new();
    private const double DotSlotPitch = 10.0;

    private int _currentPage;
    private int _animToken;
    private long _lastOpenTickMs;

    public int RotateSeconds { get; }
    public int TotalPages { get; }
    public int CurrentPage => _currentPage;

    public MagicFeedControl(
        string nodeId,
        ImmutableArray<MagicFeedItemView> items,
        int rotateSeconds,
        MagicSize cardSize,
        string emptyLabel,
        bool isLoading,
        Color accentColor,
        int initialPage,
        Action<int> onPageChanged,
        Action<string, string, string> onOpenItem,
        bool pinnable = false,
        int itemsPerPageOverride = 0,
        Action<string, string, string>? onTogglePin = null)
    {
        _nodeId = nodeId;
        _items = items.IsDefault ? ImmutableArray<MagicFeedItemView>.Empty : items;
        _pinnable = pinnable;
        RotateSeconds = rotateSeconds <= 0 ? 0 : Math.Clamp(rotateSeconds, 4, 30);
        _pageSize = itemsPerPageOverride > 0
            ? Math.Clamp(itemsPerPageOverride, 1, 8)
            : cardSize switch
            {
                MagicSize.Square8 => 2,
                MagicSize.Square17 or MagicSize.Tall8x17 => 5,
                _ => 3
            };
        _accentBrush = Freeze(accentColor);
        _onPageChanged = onPageChanged;
        _onOpenItem = onOpenItem;
        _onTogglePin = onTogglePin ?? ((_, _, _) => { });

        TotalPages = _items.Length == 0 ? 0 : (_items.Length + _pageSize - 1) / _pageSize;
        _currentPage = TotalPages > 0 ? Math.Clamp(initialPage, 0, TotalPages - 1) : 0;

        Background = Brushes.Transparent;
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        _rowsHost = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        SetRow(_rowsHost, 0);
        Children.Add(_rowsHost);

        _emptyText = new TextBlock
        {
            Text = isLoading ? "加载动态中…" : (string.IsNullOrWhiteSpace(emptyLabel) ? "暂无资讯" : emptyLabel),
            FontSize = TaoTokens.TypeCaption,
            Foreground = MutedText,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            Margin = new Thickness(8, 0, 8, 0),
            Visibility = _items.Length == 0 ? Visibility.Visible : Visibility.Collapsed
        };
        SetRow(_emptyText, 0);
        Children.Add(_emptyText);

        _dotsHost = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        _activePillScale = new ScaleTransform(1.0, 1.0);
        _activePillTx = new TranslateTransform(0, 0);
        var pillGroup = new TransformGroup();
        pillGroup.Children.Add(_activePillScale);
        pillGroup.Children.Add(_activePillTx);
        _activePill = new Border
        {
            Width = 10,
            Height = 4,
            CornerRadius = new CornerRadius(TaoTokens.RadiusXs),
            Background = _accentBrush,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = pillGroup
        };
        _dotsContainer = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        _dotsContainer.Children.Add(_dotsHost);
        _dotsContainer.Children.Add(_activePill);

        _pageNumText = new TextBlock
        {
            FontSize = TaoTokens.TypeMicro,
            Foreground = MutedText,
            Margin = new Thickness(7, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        System.Windows.Documents.Typography.SetNumeralAlignment(_pageNumText, FontNumeralAlignment.Tabular);

        _pagerRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 4, 0, 0),
            Visibility = TotalPages > 1 ? Visibility.Visible : Visibility.Collapsed
        };
        _pagerRow.Children.Add(_dotsContainer);
        if (_pinnable)
        {
            _pagerRow.Children.Add(_pageNumText);
        }
        SetRow(_pagerRow, 1);
        Children.Add(_pagerRow);

        BuildFixedRowSlots();
        BuildPageDots();
        BindCurrentPage(animate: false);

        PreviewMouseWheel += OnPreviewMouseWheel;
        Unloaded += (_, _) =>
        {
            _rowsHost.BeginAnimation(OpacityProperty, null);
            _activePillTx.BeginAnimation(TranslateTransform.XProperty, null);
            _activePillScale.ScaleX = 1.0;
        };
    }

    public void StepPage(int delta = 1)
    {
        if (TotalPages <= 1 || delta == 0) return;
        int next = ((_currentPage + delta) % TotalPages + TotalPages) % TotalPages;
        if (next == _currentPage) return;

        _currentPage = next;
        _onPageChanged(_currentPage);
        BindCurrentPage(animate: true);
    }

    private void GoToPage(int pageIndex)
    {
        if (TotalPages <= 1) return;
        int clamped = Math.Clamp(pageIndex, 0, TotalPages - 1);
        if (clamped == _currentPage) return;

        _currentPage = clamped;
        _onPageChanged(_currentPage);
        BindCurrentPage(animate: true);
    }

    private void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (TotalPages <= 1) return;
        e.Handled = true;
        StepPage(e.Delta < 0 ? 1 : -1);
    }

    private void BuildFixedRowSlots()
    {
        for (int i = 0; i < _pageSize; i++)
        {
            var titleTb = new TextBlock
            {
                FontSize = TaoTokens.TypeCaption,
                Foreground = PrimaryText,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = _pageSize >= 5 ? TextWrapping.Wrap : TextWrapping.NoWrap,
                MaxHeight = _pageSize >= 5 ? 32 : 20,
                VerticalAlignment = VerticalAlignment.Center
            };

            var timeTb = new TextBlock
            {
                FontSize = TaoTokens.TypeMicro,
                Foreground = MutedText,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 0, 0)
            };
            System.Windows.Documents.Typography.SetNumeralAlignment(timeTb, FontNumeralAlignment.Tabular);

            var dp = new DockPanel { VerticalAlignment = VerticalAlignment.Center };

            Border? pinBtn = null;
            MorphIcon? pinIcon = null;
            if (_pinnable)
            {
                pinIcon = new MorphIcon
                {
                    IconName = "Star",
                    IconSize = 12,
                    StrokeThickness = 1.5,
                    Foreground = PinIdleBrush,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                pinBtn = new Border
                {
                    Width = 20,
                    Height = 20,
                    CornerRadius = new CornerRadius(TaoTokens.RadiusChip),
                    Background = Brushes.Transparent,
                    Margin = new Thickness(4, 0, 0, 0),
                    Cursor = Cursors.Hand,
                    VerticalAlignment = VerticalAlignment.Center,
                    ToolTip = "钉住此条（刷新不移除）",
                    Child = pinIcon
                };
                DockPanel.SetDock(pinBtn, Dock.Right);
                dp.Children.Add(pinBtn);
            }

            DockPanel.SetDock(timeTb, Dock.Right);
            dp.Children.Add(timeTb);
            dp.Children.Add(titleTb);

            var rowBorder = new Border
            {
                CornerRadius = new CornerRadius(TaoTokens.RadiusChip),
                Padding = new Thickness(6, _pageSize >= 5 ? 3.5 : 4, 6, _pageSize >= 5 ? 3.5 : 4),
                Margin = new Thickness(0, i == 0 ? 0 : 2, 0, 0),
                Background = Brushes.Transparent,
                Child = dp
            };

            var slot = new FeedRowSlot
            {
                Container = rowBorder,
                TitleText = titleTb,
                TimeText = timeTb,
                PinButton = pinBtn,
                PinIcon = pinIcon
            };

            if (pinBtn != null)
            {
                pinBtn.MouseLeftButtonDown += (_, e) => e.Handled = true;
                pinBtn.MouseLeftButtonUp += (_, e) =>
                {
                    e.Handled = true;
                    if (slot.BoundItem is { } pinTarget)
                    {
                        _onTogglePin(_nodeId, pinTarget.SourceId, pinTarget.ItemKey);
                    }
                };
            }

            Point downPt = default;
            bool pointerDown = false;

            rowBorder.MouseEnter += (_, _) =>
            {
                if (slot.BoundItem != null)
                {
                    rowBorder.Background = RowHoverBg;
                    if (slot.PinButton != null) slot.PinButton.Opacity = 1.0;
                }
            };
            rowBorder.MouseLeave += (_, _) =>
            {
                rowBorder.Background = slot.BoundItem?.IsPinned == true ? PinnedRowBg : Brushes.Transparent;
                if (slot.PinButton != null && slot.BoundItem?.IsPinned != true)
                    slot.PinButton.Opacity = 0.45;
                pointerDown = false;
            };
            rowBorder.MouseLeftButtonDown += (_, e) =>
            {
                if (slot.BoundItem is { CanOpen: true })
                {
                    pointerDown = true;
                    downPt = e.GetPosition(rowBorder);
                }
            };
            rowBorder.MouseLeftButtonUp += (_, e) =>
            {
                if (!pointerDown) return;
                pointerDown = false;
                var upPt = e.GetPosition(rowBorder);
                if (Math.Abs(upPt.X - downPt.X) > 6 || Math.Abs(upPt.Y - downPt.Y) > 6) return;

                if (slot.BoundItem is { CanOpen: true } item)
                {
                    long now = Environment.TickCount64;
                    if (now - _lastOpenTickMs < 1000) return;
                    _lastOpenTickMs = now;
                    e.Handled = true;
                    _onOpenItem(_nodeId, item.SourceId, item.ItemKey);
                }
            };

            _rowSlots.Add(slot);
            _rowsHost.Children.Add(rowBorder);
        }
    }

    private void BuildPageDots()
    {
        _dotsHost.Children.Clear();
        if (TotalPages <= 1) return;

        int dotCount = Math.Min(TotalPages, 8);
        for (int p = 0; p < dotCount; p++)
        {
            int idx = p;
            var hitSlot = new Border
            {
                Width = DotSlotPitch,
                Height = 8,
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                Focusable = true,
                ToolTip = $"第 {idx + 1} 页",
                Child = new Border
                {
                    Width = 4,
                    Height = 4,
                    CornerRadius = new CornerRadius(TaoTokens.RadiusXs),
                    Background = DotInactive,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            hitSlot.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                GoToPage(idx);
            };
            hitSlot.PreviewKeyDown += (_, e) =>
            {
                if (e.Key == System.Windows.Input.Key.Enter || e.Key == System.Windows.Input.Key.Space)
                {
                    e.Handled = true;
                    GoToPage(idx);
                }
            };
            _dotsHost.Children.Add(hitSlot);
        }
    }

    private void BindCurrentPage(bool animate)
    {
        if (_items.Length == 0)
        {
            foreach (var s in _rowSlots)
            {
                s.BoundItem = null;
                s.Container.Visibility = Visibility.Collapsed;
            }
            return;
        }

        int start = _currentPage * _pageSize;
        for (int i = 0; i < _rowSlots.Count; i++)
        {
            var slot = _rowSlots[i];
            int idx = start + i;
            if (idx < _items.Length)
            {
                var item = _items[idx];
                slot.BoundItem = item;
                slot.TitleText.Text = item.Title;
                slot.TimeText.Text = item.TimeText ?? string.Empty;
                slot.TimeText.Visibility = string.IsNullOrWhiteSpace(item.TimeText) ? Visibility.Collapsed : Visibility.Visible;
                slot.Container.Cursor = item.CanOpen ? Cursors.Hand : Cursors.Arrow;
                slot.Container.ToolTip = BuildItemTooltip(item);
                slot.Container.Background = item.IsPinned ? PinnedRowBg : Brushes.Transparent;
                if (slot.PinButton != null && slot.PinIcon != null)
                {
                    slot.PinIcon.Foreground = item.IsPinned ? PinActiveBrush : PinIdleBrush;
                    slot.PinButton.Opacity = item.IsPinned ? 1.0 : 0.45;
                    slot.PinButton.ToolTip = item.IsPinned ? "已钉住（点击取消钉住）" : "钉住此条（刷新不移除）";
                }
                slot.Container.Visibility = Visibility.Visible;
            }
            else
            {
                slot.BoundItem = null;
                slot.Container.Visibility = Visibility.Collapsed;
            }
        }

        _pageNumText.Text = $"{_currentPage + 1}/{TotalPages}";

        int tok = ++_animToken;

        if (_dotsHost.Children.Count > 0)
        {
            int activeIdx = _currentPage % _dotsHost.Children.Count;
            double targetX = activeIdx * DotSlotPitch;
            if (animate && TaoMotion.IsMotionEnabled)
            {
                double prevX = _activePillTx.X;
                TaoMotion.SpringTo(_activePill, "feed-pill-x", TaoMotion.SpringPillSlide, prevX, targetX, x =>
                {
                    if (_animToken != tok) return;
                    double stretch = Math.Min(1.25, 1.0 + Math.Abs(x - prevX) * 0.04);
                    prevX = x;
                    _activePillTx.X = x;
                    _activePillScale.ScaleX = stretch;
                }, () =>
                {
                    if (_animToken != tok) return;
                    _activePillTx.X = targetX;
                    _activePillScale.ScaleX = 1.0;
                });
            }
            else
            {
                TaoMotion.SpringTo(_activePill, "feed-pill-x", new SpringSpec(0, 0), targetX, targetX, x =>
                {
                    _activePillTx.X = x;
                    _activePillScale.ScaleX = 1.0;
                });
            }
        }

        if (animate && TaoMotion.IsMotionEnabled)
        {
            var fade = new DoubleAnimation(0.45, 1.0, TaoMotion.Duration(TaoDuration.Micro))
            {
                EasingFunction = TaoMotion.EaseOut
            };
            fade.Completed += (_, _) =>
            {
                if (_animToken != tok) return;
                _rowsHost.BeginAnimation(OpacityProperty, null);
                _rowsHost.Opacity = 1.0;
            };
            _rowsHost.BeginAnimation(OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
        }
        else
        {
            _rowsHost.BeginAnimation(OpacityProperty, null);
            _rowsHost.Opacity = 1.0;
        }
    }

    private static string? BuildItemTooltip(MagicFeedItemView item)
    {
        string pinTag = item.IsPinned ? " [已钉住]" : string.Empty;
        if (!string.IsNullOrWhiteSpace(item.UrlHost))
        {
            return !string.IsNullOrWhiteSpace(item.SourceName)
                ? $"{item.Title}{pinTag}\n{item.SourceName} · {item.UrlHost}"
                : $"{item.Title}{pinTag}\n{item.UrlHost}";
        }
        return !string.IsNullOrWhiteSpace(item.SourceName)
            ? $"{item.Title}{pinTag}\n{item.SourceName}"
            : item.Title + pinTag;
    }

    private static SolidColorBrush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
