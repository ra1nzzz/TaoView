using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using TaoView.Controls;
using TaoView.Controls.Motion;
using TaoView.Models;
using TaoView.Native;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using Cursors = System.Windows.Input.Cursors;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Image = System.Windows.Controls.Image;
using Point = System.Windows.Point;
using VerticalAlignment = System.Windows.VerticalAlignment;

namespace TaoView.Views;

/// <summary>
/// Non-layered live DWM window thumbnail preview bar anchored above a hovered running Dock slot.
/// AllowsTransparency MUST remain false so DwmRegisterThumbnail composites cleanly without PrintWindow churn.
/// </summary>
public partial class DockPreviewWindow : Window
{
    private const double CardWidthDip = 216;
    private const double CardHeightDip = 148;
    private const double CardGapDip = 8;
    private const double ThumbWidthDip = 200;
    private const double ThumbHeightDip = 104;

    private static readonly Brush CardBgBrush = FreezeBrush(Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF));
    private static readonly Brush CardHoverBgBrush = FreezeBrush(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF));
    private static readonly Brush CardBorderBrush = FreezeBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF));
    private static readonly Brush ActiveBorderBrush = FreezeBrush(Color.FromArgb(0x66, 0x3D, 0x7F, 0xFF));
    private static readonly Brush TitleTextBrush = TaoBrushes.TextStrong;
    private static readonly Brush CloseHoverBrush = FreezeBrush(Color.FromArgb(0xCC, 0xE5, 0x48, 0x4D));
    private static readonly Brush SubtleBgBrush = FreezeBrush(Color.FromArgb(0x33, 0x00, 0x00, 0x00));

    private sealed class ThumbBinding
    {
        public required nint SourceHwnd { get; init; }
        public required Border PreviewSurface { get; init; }
        public required Image FallbackIcon { get; init; }
        public nint ThumbHandle { get; set; }
    }

    private readonly List<ThumbBinding> _bindings = new();
    private readonly Stopwatch _glideClock = Stopwatch.StartNew();
    private AnalyticSpring1D _glideXSpring = AnalyticSpring1D.Create(0.0, posEps: 0.25, velEps: 2.0);
    private bool _isGliding;
    private bool _hasLastRenderTime;
    private TimeSpan _lastRenderTime;
    private double _lastTickSec;
    private string _currentSlotKey = string.Empty;
    private bool _needsThumbUpdate;
    private bool _contentHiding;
    private DispatcherTimer? _hideTimer;
    private UIElement? _enterSurface;

    public bool IsPointerInside { get; private set; }

    public event Action<nint>? ActivateRequested;
    public event Action<nint>? CloseRequested;
    public event Action? PointerEntered;
    public event Action? PointerLeft;

    public DockPreviewWindow()
    {
        InitializeComponent();
        WireWindowEvents();
    }

    internal DockPreviewWindow(bool headlessForTest)
    {
        if (headlessForTest)
        {
            WindowStyle = WindowStyle.None;
            ShowInTaskbar = false;
            ShowActivated = false;
            Left = -24000;
            Top = -24000;
            CardsPanel = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
            Content = new Border { Child = CardsPanel };
        }
        else
        {
            InitializeComponent();
        }
        WireWindowEvents();
    }

    private void WireWindowEvents()
    {
        MouseEnter += (_, _) =>
        {
            IsPointerInside = true;
            PointerEntered?.Invoke();
        };
        MouseLeave += (_, _) =>
        {
            IsPointerInside = false;
            PointerLeft?.Invoke();
        };
        LayoutUpdated += OnPreviewLayoutUpdated;
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true)
            {
                _needsThumbUpdate = true;
                Dispatcher.BeginInvoke(UpdateAllThumbnailRects, DispatcherPriority.Loaded);
            }
            else
            {
                UnregisterAllThumbnails();
            }
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        nint hwnd = DwmGlassHelper.GetHwnd(this);
        DwmGlassHelper.SetToolWindow(hwnd, noActivate: true);
        DwmGlassHelper.ApplyWin11DarkMode(hwnd, true);
        DwmGlassHelper.ApplyCornerPreference(hwnd, DwmWindowCornerPreference.Round);
    }

    protected override void OnClosed(EventArgs e)
    {
        StopHideTimer();
        StopGlideLoop();
        UnregisterAllThumbnails();
        base.OnClosed(e);
    }

    public void ShowForSlot(string slotKey, IReadOnlyList<WindowItem> windows, Rect iconScreenDip, Rect workAreaDip)
    {
        if (windows.Count == 0)
        {
            HidePreview();
            return;
        }

        CancelPendingHide();

        bool wasVisible = IsVisible;
        var visibleWindows = windows.Take(5).ToList();
        bool sameSet = string.Equals(_currentSlotKey, slotKey, StringComparison.Ordinal) &&
                       _bindings.Count == visibleWindows.Count &&
                       _bindings.Zip(visibleWindows).All(pair => pair.First.SourceHwnd == pair.Second.Hwnd);

        if (!sameSet)
        {
            _currentSlotKey = slotKey;
            RebuildCards(visibleWindows);
        }

        double contentW = visibleWindows.Count * CardWidthDip + Math.Max(0, visibleWindows.Count - 1) * CardGapDip + 18;
        double contentH = CardHeightDip + 18;

        double targetLeft = iconScreenDip.Left + (iconScreenDip.Width - contentW) * 0.5;
        double minLeft = workAreaDip.Left + 8;
        double maxLeft = Math.Max(minLeft, workAreaDip.Right - contentW - 8);
        double clampedLeft = Math.Clamp(targetLeft, minLeft, maxLeft);

        double targetTop = Math.Max(workAreaDip.Top + 8, iconScreenDip.Top - contentH - 12);
        Top = targetTop;

        if (!wasVisible || !TaoMotion.IsClientAreaAnimationEnabled)
        {
            StopGlideLoop();
            _glideXSpring.Snap(clampedLeft);
            Left = clampedLeft;
        }
        else
        {
            _glideXSpring.Retarget(clampedLeft);
            if (!_glideXSpring.IsSettled)
                StartGlideLoop();
        }

        if (!wasVisible)
        {
            _contentHiding = false;
            Show();
            PlayPreviewEnter(iconScreenDip);
        }
        _needsThumbUpdate = true;
        Dispatcher.BeginInvoke(RegisterAndLayoutThumbnails, DispatcherPriority.Loaded);
    }

    public void HidePreview()
    {
        StopGlideLoop();
        IsPointerInside = false;
        _currentSlotKey = string.Empty;
        if (!IsVisible || _contentHiding)
        {
            if (!IsVisible)
                UnregisterAllThumbnails();
            return;
        }

        // DWM thumbnails are not verified under whole-window alpha. Unregister, fade content, then Hide.
        UnregisterAllThumbnails();
        _contentHiding = true;
        if (!TaoMotion.IsMotionEnabled)
        {
            FinishHide();
            return;
        }

        TaoMotion.FadeTo(CardsPanel, 0.0, TaoDuration.Micro);
        StopHideTimer();
        var hideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };
        hideTimer.Tick += (_, _) =>
        {
            if (!ReferenceEquals(_hideTimer, hideTimer)) return;
            StopHideTimer();
            FinishHide();
        };
        _hideTimer = hideTimer;
        hideTimer.Start();
    }

    private void StopHideTimer()
    {
        if (_hideTimer != null)
        {
            _hideTimer.Stop();
            _hideTimer = null;
        }
    }

    private void CancelPendingHide()
    {
        StopHideTimer();
        _contentHiding = false;
        if (_enterSurface is not null)
            TaoMotion.CancelFade(_enterSurface, 1.0);
        TaoMotion.CancelFade(CardsPanel, 1.0);
    }

    private void FinishHide()
    {
        CancelPendingHide();
        if (IsVisible)
            Hide();
    }

    private void PlayPreviewEnter(Rect iconScreenDip)
    {
        bool fromLeft = iconScreenDip.Left + iconScreenDip.Width * 0.5 < Left + Math.Max(1.0, ActualWidth) * 0.5;
        double originX = fromLeft ? 0.0 : 1.0;
        if (Content is not UIElement surface)
        {
            TaoMotion.AnimateContainerContentFadeIn(CardsPanel, compactMenu: true);
            return;
        }

        _enterSurface = surface;
        surface.RenderTransformOrigin = new Point(originX, 1.0);
        surface.Opacity = 0.0;
        TaoMotion.SpringTo(surface, "preview-enter", TaoMotion.SpringPanelPop, 0.96, 1.0, value =>
        {
            var rig = TaoMotionEnsureScale(surface);
            rig.ScaleX = value;
            rig.ScaleY = value;
        });
        TaoMotion.FadeTo(surface, 1.0, TaoDuration.Snappy);
    }

    private static ScaleTransform TaoMotionEnsureScale(UIElement surface)
    {
        if (surface.RenderTransform is ScaleTransform existing && !existing.IsFrozen)
            return existing;
        var scale = new ScaleTransform(1.0, 1.0);
        surface.RenderTransform = scale;
        return scale;
    }

    private void StartGlideLoop()
    {
        if (_isGliding) return;
        _isGliding = true;
        _hasLastRenderTime = false;
        _lastTickSec = _glideClock.Elapsed.TotalSeconds;
        CompositionTarget.Rendering += OnGlideRendering;
    }

    private void StopGlideLoop()
    {
        if (!_isGliding) return;
        _isGliding = false;
        _hasLastRenderTime = false;
        CompositionTarget.Rendering -= OnGlideRendering;
    }

    private void OnGlideRendering(object? sender, EventArgs e)
    {
        if (!_isGliding || !IsVisible)
        {
            StopGlideLoop();
            return;
        }
        if (!TaoMotion.IsClientAreaAnimationEnabled)
        {
            _glideXSpring.Snap(_glideXSpring.Target);
            Left = _glideXSpring.Pos;
            StopGlideLoop();
            return;
        }

        double now = _glideClock.Elapsed.TotalSeconds;
        double dt;
        if (e is RenderingEventArgs re)
        {
            dt = _hasLastRenderTime ? (re.RenderingTime - _lastRenderTime).TotalSeconds : (now - _lastTickSec);
            if (dt <= 0.0 || dt > 0.1) dt = now - _lastTickSec;
            _lastRenderTime = re.RenderingTime;
            _hasLastRenderTime = true;
        }
        else
        {
            dt = now - _lastTickSec;
        }
        dt = Math.Clamp(dt, 0.001, 0.05);
        _lastTickSec = now;

        if (_glideXSpring.Step(TaoMotion.SpringDockTooltipGlide, dt))
        {
            Left = _glideXSpring.Pos;
        }
        if (_glideXSpring.IsSettled)
        {
            Left = _glideXSpring.Pos;
            StopGlideLoop();
        }
    }

    private void RebuildCards(IReadOnlyList<WindowItem> windows)
    {
        UnregisterAllThumbnails();
        CardsPanel.Children.Clear();
        _bindings.Clear();

        for (int i = 0; i < windows.Count; i++)
        {
            var win = windows[i];
            var card = new Border
            {
                Width = CardWidthDip,
                Height = CardHeightDip,
                CornerRadius = new CornerRadius(TaoTokens.RadiusMd),
                Background = CardBgBrush,
                BorderBrush = win.IsActive ? ActiveBorderBrush : CardBorderBrush,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(8),
                Margin = new Thickness(0, 0, i < windows.Count - 1 ? CardGapDip : 0, 0),
                Cursor = Cursors.Hand
            };

            var stack = new StackPanel();

            // Header row: 14px app icon + title + close button
            var header = new Grid { Height = 20, Margin = new Thickness(0, 0, 0, 6) };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            if (win.Icon != null)
            {
                var hdrIcon = new Image
                {
                    Source = win.Icon,
                    Width = 14,
                    Height = 14,
                    Margin = new Thickness(0, 0, 6, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                RenderOptions.SetBitmapScalingMode(hdrIcon, BitmapScalingMode.HighQuality);
                Grid.SetColumn(hdrIcon, 0);
                header.Children.Add(hdrIcon);
            }

            string titleText = string.IsNullOrWhiteSpace(win.Title)
                ? (string.IsNullOrWhiteSpace(win.AppDisplayName) ? win.ProcessName : win.AppDisplayName)
                : win.Title;
            var titleBlock = new TextBlock
            {
                Text = titleText,
                FontSize = TaoTokens.TypeBody,
                Foreground = TitleTextBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(titleBlock, 1);
            header.Children.Add(titleBlock);

            var closeBtn = new Border
            {
                Width = 24,
                Height = 24,
                CornerRadius = new CornerRadius(TaoTokens.RadiusSm),
                Background = System.Windows.Media.Brushes.Transparent,
                Margin = new Thickness(4, 0, 0, 0),
                Opacity = 0.55,
                Cursor = Cursors.Hand,
                ToolTip = "关闭此窗口",
                Child = new MorphIcon
                {
                    IconName = "X",
                    IconSize = 12,
                    StrokeThickness = 1.5,
                    Foreground = TitleTextBrush,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            nint hwnd = win.Hwnd;
            closeBtn.MouseEnter += (_, _) => closeBtn.Background = CloseHoverBrush;
            closeBtn.MouseLeave += (_, _) => closeBtn.Background = System.Windows.Media.Brushes.Transparent;
            closeBtn.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                CloseRequested?.Invoke(hwnd);
            };
            Grid.SetColumn(closeBtn, 2);
            header.Children.Add(closeBtn);

            stack.Children.Add(header);

            // Body: DWM live thumbnail target surface + fallback centered icon when DWM source size is unavailable
            var fallbackIcon = new Image
            {
                Source = win.Icon,
                Width = 40,
                Height = 40,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Collapsed
            };
            RenderOptions.SetBitmapScalingMode(fallbackIcon, BitmapScalingMode.HighQuality);

            var surface = new Border
            {
                Width = ThumbWidthDip,
                Height = ThumbHeightDip,
                CornerRadius = new CornerRadius(TaoTokens.RadiusSm),
                Background = SubtleBgBrush,
                ClipToBounds = true,
                Child = fallbackIcon
            };
            stack.Children.Add(surface);

            card.Child = stack;

            card.MouseEnter += (_, _) =>
            {
                card.Background = CardHoverBgBrush;
                TaoMotion.FadeTo(closeBtn, 1.0, TaoDuration.Micro);
            };
            card.MouseLeave += (_, _) =>
            {
                card.Background = CardBgBrush;
                TaoMotion.FadeTo(closeBtn, 0.55, TaoDuration.Micro);
            };
            card.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                ActivateRequested?.Invoke(hwnd);
            };

            CardsPanel.Children.Add(card);
            _bindings.Add(new ThumbBinding
            {
                SourceHwnd = hwnd,
                PreviewSurface = surface,
                FallbackIcon = fallbackIcon
            });
        }
    }

    private void OnPreviewLayoutUpdated(object? sender, EventArgs e)
    {
        if (!_needsThumbUpdate || !IsVisible) return;
        _needsThumbUpdate = false;
        RegisterAndLayoutThumbnails();
    }

    private void RegisterAndLayoutThumbnails()
    {
        if (!IsVisible) return;
        nint destHwnd = DwmGlassHelper.GetHwnd(this);
        if (destHwnd == 0) return;

        foreach (var b in _bindings)
        {
            if (b.ThumbHandle == 0)
            {
                b.ThumbHandle = DwmGlassHelper.RegisterThumbnail(destHwnd, b.SourceHwnd);
            }
        }
        UpdateAllThumbnailRects();
    }

    private void UpdateAllThumbnailRects()
    {
        if (!IsVisible || _bindings.Count == 0) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        double scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        double scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

        foreach (var b in _bindings)
        {
            if (b.PreviewSurface.ActualWidth <= 0 || b.PreviewSurface.ActualHeight <= 0)
                continue;

            if (b.ThumbHandle == 0 || !DwmGlassHelper.QueryThumbnailSourceSize(b.ThumbHandle, out var srcSize))
            {
                if (b.FallbackIcon.Source != null) b.FallbackIcon.Visibility = Visibility.Visible;
                continue;
            }

            Point origin = b.PreviewSurface.TranslatePoint(new Point(0, 0), this);
            double availW = b.PreviewSurface.ActualWidth;
            double availH = b.PreviewSurface.ActualHeight;

            double aspect = (double)srcSize.Width / srcSize.Height;
            double fitW = availW;
            double fitH = fitW / aspect;
            if (fitH > availH)
            {
                fitH = availH;
                fitW = fitH * aspect;
            }

            double padX = (availW - fitW) * 0.5;
            double padY = (availH - fitH) * 0.5;

            var destRect = new DwmGlassHelper.NativeRect
            {
                Left = (int)Math.Round((origin.X + padX) * scaleX),
                Top = (int)Math.Round((origin.Y + padY) * scaleY),
                Right = (int)Math.Round((origin.X + padX + fitW) * scaleX),
                Bottom = (int)Math.Round((origin.Y + padY + fitH) * scaleY)
            };

            if (DwmGlassHelper.UpdateThumbnailDestination(b.ThumbHandle, destRect))
            {
                b.FallbackIcon.Visibility = Visibility.Collapsed;
            }
            else if (b.FallbackIcon.Source != null)
            {
                b.FallbackIcon.Visibility = Visibility.Visible;
            }
        }
    }

    private void UnregisterAllThumbnails()
    {
        foreach (var b in _bindings)
        {
            if (b.ThumbHandle != 0)
            {
                DwmGlassHelper.UnregisterThumbnail(b.ThumbHandle);
                b.ThumbHandle = 0;
            }
        }
    }

    private static SolidColorBrush FreezeBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
