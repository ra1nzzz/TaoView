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
/// Ultra-lightweight in-place paginated news/RSS feed ticker for Magic Widgets.
/// Updates fixed row slots in-place without rebuilding visual trees, supports hover-pause,
/// mouse-wheel paging, 1s-throttled HTTPS link clicks, and zero animation clock leaks on Unloaded.
/// </summary>
public sealed class MagicFeedControl : Grid
{
    private static readonly Brush PrimaryText = Freeze(Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF));
    private static readonly Brush MutedText = Freeze(Color.FromArgb(0x8C, 0xFF, 0xFF, 0xFF));
    private static readonly Brush RowHoverBg = Freeze(Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF));
    private static readonly Brush DotInactive = Freeze(Color.FromArgb(0x45, 0xFF, 0xFF, 0xFF));

    private sealed class FeedRowSlot
    {
        public required Border Container { get; init; }
        public required TextBlock TitleText { get; init; }
        public required TextBlock TimeText { get; init; }
        public MagicFeedItemView? BoundItem { get; set; }
    }

    private readonly string _nodeId;
    private readonly ImmutableArray<MagicFeedItemView> _items;
    private readonly int _pageSize;
    private readonly Brush _accentBrush;
    private readonly Action<int> _onPageChanged;
    private readonly Action<string, string, string> _onOpenItem;
    private readonly StackPanel _rowsHost;
    private readonly Grid _dotsContainer;
    private readonly StackPanel _dotsHost;
    private readonly Border _activePill;
    private readonly TranslateTransform _activePillTx;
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
        Action<string, string, string> onOpenItem)
    {
        _nodeId = nodeId;
        _items = items.IsDefault ? ImmutableArray<MagicFeedItemView>.Empty : items;
        RotateSeconds = rotateSeconds <= 0 ? 0 : Math.Clamp(rotateSeconds, 4, 30);
        _pageSize = cardSize switch
        {
            MagicSize.Square8 => 2,
            MagicSize.Square17 or MagicSize.Tall8x17 => 5,
            _ => 3
        };
        _accentBrush = Freeze(accentColor);
        _onPageChanged = onPageChanged;
        _onOpenItem = onOpenItem;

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
            Text = isLoading ? "加载资讯中…" : (string.IsNullOrWhiteSpace(emptyLabel) ? "暂无资讯" : emptyLabel),
            FontSize = 11.5,
            Foreground = MutedText,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = _items.Length == 0 ? Visibility.Visible : Visibility.Collapsed
        };
        SetRow(_emptyText, 0);
        Children.Add(_emptyText);

        _dotsHost = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        _activePillTx = new TranslateTransform(0, 0);
        _activePill = new Border
        {
            Width = 10,
            Height = 4,
            CornerRadius = new CornerRadius(2),
            Background = _accentBrush,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            RenderTransform = _activePillTx
        };
        _dotsContainer = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 4, 0, 0),
            Visibility = TotalPages > 1 ? Visibility.Visible : Visibility.Collapsed
        };
        _dotsContainer.Children.Add(_dotsHost);
        _dotsContainer.Children.Add(_activePill);
        SetRow(_dotsContainer, 1);
        Children.Add(_dotsContainer);

        BuildFixedRowSlots();
        BuildPageDots();
        BindCurrentPage(animate: false);

        PreviewMouseWheel += OnPreviewMouseWheel;
        Unloaded += (_, _) =>
        {
            _rowsHost.BeginAnimation(OpacityProperty, null);
            _activePillTx.BeginAnimation(TranslateTransform.XProperty, null);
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
                FontSize = _pageSize <= 2 ? 11.5 : 12,
                Foreground = PrimaryText,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };

            var timeTb = new TextBlock
            {
                FontSize = 10.5,
                Foreground = MutedText,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0)
            };
            System.Windows.Documents.Typography.SetNumeralAlignment(timeTb, FontNumeralAlignment.Tabular);

            var dp = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(timeTb, Dock.Right);
            dp.Children.Add(timeTb);
            dp.Children.Add(titleTb);

            var rowBorder = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(6, 4, 6, 4),
                Margin = new Thickness(0, i == 0 ? 0 : 2, 0, 0),
                Background = Brushes.Transparent,
                Child = dp
            };

            var slot = new FeedRowSlot
            {
                Container = rowBorder,
                TitleText = titleTb,
                TimeText = timeTb
            };

            Point downPt = default;
            bool pointerDown = false;

            rowBorder.MouseEnter += (_, _) =>
            {
                if (slot.BoundItem != null) rowBorder.Background = RowHoverBg;
            };
            rowBorder.MouseLeave += (_, _) =>
            {
                rowBorder.Background = Brushes.Transparent;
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
                    CornerRadius = new CornerRadius(2),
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
                slot.Container.Visibility = Visibility.Visible;
            }
            else
            {
                slot.BoundItem = null;
                slot.Container.Visibility = Visibility.Collapsed;
            }
        }

        int tok = ++_animToken;

        // Slide single active capsule indicator via TranslateTransform.X (zero layout reflow!)
        if (_dotsHost.Children.Count > 0)
        {
            int activeIdx = _currentPage % _dotsHost.Children.Count;
            double targetX = activeIdx * DotSlotPitch;
            if (animate && TaoMotion.IsMotionEnabled)
            {
                var slide = new DoubleAnimation(targetX, TaoMotion.Duration(TaoDuration.Fluid))
                {
                    EasingFunction = TaoMotion.SpringSoft
                };
                slide.Completed += (_, _) =>
                {
                    if (_animToken != tok) return;
                    _activePillTx.BeginAnimation(TranslateTransform.XProperty, null);
                    _activePillTx.X = targetX;
                };
                _activePillTx.BeginAnimation(TranslateTransform.XProperty, slide, HandoffBehavior.SnapshotAndReplace);
            }
            else
            {
                _activePillTx.BeginAnimation(TranslateTransform.XProperty, null);
                _activePillTx.X = targetX;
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
        if (!string.IsNullOrWhiteSpace(item.UrlHost))
        {
            return !string.IsNullOrWhiteSpace(item.SourceName)
                ? $"{item.Title}\n{item.SourceName} · {item.UrlHost}"
                : $"{item.Title}\n{item.UrlHost}";
        }
        return !string.IsNullOrWhiteSpace(item.SourceName)
            ? $"{item.Title}\n{item.SourceName}"
            : item.Title;
    }

    private static SolidColorBrush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
