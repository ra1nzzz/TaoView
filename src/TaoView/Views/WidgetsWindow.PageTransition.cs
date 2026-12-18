using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using TaoView.Controls;
using TaoView.Controls.Motion;
using TaoView.Models;
using Brushes = System.Windows.Media.Brushes;
using Cursors = System.Windows.Input.Cursors;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Image = System.Windows.Controls.Image;
using Point = System.Windows.Point;
using VerticalAlignment = System.Windows.VerticalAlignment;

namespace TaoView.Views;

/// <summary>
/// F17 desktop page cross-slide with half-res snapshot ghost, budget guard, mid-flip retargeting,
/// and F19/F24 spring-driven 24 DIP page-indicator pill.
/// </summary>
public partial class WidgetsWindow
{
    private const double PageDotSlotPitch = 24.0;
    private const double PagePillCenterOffset = 3.0; // (24 - 18) / 2
    private const double PageSlideDistance = 48.0;
    private const double GhostBudgetMs = 12.0;
    private const double GhostExitMs = 120.0;
    private const double IncomingFadeMs = 150.0;

    private Image? _pageGhostImage;
    private int _pageTransitionToken;
    private int _pageGhostSlowCount;
    private bool _pageGhostDisabled;
    private double _pageSlideVirtualTarget;
    private double _lastPageSlidePos;
    private bool _pageSlideActive;
    private ScaleTransform? _pagePillScale;

    private void NavigateToDesktopPageCore(int targetPage, int directionHint = 0)
    {
        if (_totalPages <= 1) return;
        int clamped = ((targetPage % _totalPages) + _totalPages) % _totalPages;
        if (clamped == _currentPage) return;

        int dir = directionHint != 0 ? Math.Sign(directionHint) : (clamped > _currentPage ? 1 : -1);
        TaoMotion.ClosePopup(FileCardPopup, FileCardPopupSurface, offsetY: 0.0);
        CancelDragLiftIfActive(element: null, animate: false);
        DropPageGhost();

        int token = ++_pageTransitionToken;
        (Image? ghost, TranslateTransform? ghostTx) = CapturePageGhost();

        _currentPage = clamped;
        RebuildCanvas();

        TaoMotion.MotionTransformRig rig = TaoMotion.EnsureTransformRig(DesktopCanvas);
        if (TaoMotion.EffectiveMotionTier <= 1)
        {
            _pageSlideActive = false;
            _pageSlideVirtualTarget = 0.0;
            _lastPageSlidePos = 0.0;
            TaoMotion.SpringTo(DesktopCanvas, "page-slide-x", new SpringSpec(0, 0), 0.0, 0.0, _ => rig.Translate.X = 0.0);

            var reducedDur = TimeSpan.FromMilliseconds(TaoMotion.ReduceMotionFadeMs);
            if (ghost != null)
            {
                var ghostFade = new DoubleAnimation(1.0, 0.0, reducedDur);
                ghostFade.Completed += (_, _) => ReleasePageGhost(ghost);
                ghost.BeginAnimation(OpacityProperty, ghostFade, HandoffBehavior.SnapshotAndReplace);
            }

            DesktopCanvas.BeginAnimation(OpacityProperty, null);
            DesktopCanvas.Opacity = 0.0;
            var inFade = new DoubleAnimation(0.0, 1.0, reducedDur);
            inFade.Completed += (_, _) =>
            {
                if (_pageTransitionToken != token) return;
                DesktopCanvas.BeginAnimation(OpacityProperty, null);
                DesktopCanvas.Opacity = 1.0;
            };
            DesktopCanvas.BeginAnimation(OpacityProperty, inFade, HandoffBehavior.SnapshotAndReplace);
            return;
        }

        if (ghost != null && ghostTx != null)
        {
            var exitDur = TimeSpan.FromMilliseconds(GhostExitMs);
            var outSlide = new DoubleAnimation(0.0, -dir * PageSlideDistance, exitDur) { EasingFunction = TaoMotion.EaseIn };
            var outFade = new DoubleAnimation(1.0, 0.0, exitDur) { EasingFunction = TaoMotion.EaseIn };
            outFade.Completed += (_, _) => ReleasePageGhost(ghost);
            ghostTx.BeginAnimation(TranslateTransform.XProperty, outSlide, HandoffBehavior.SnapshotAndReplace);
            ghost.BeginAnimation(OpacityProperty, outFade, HandoffBehavior.SnapshotAndReplace);
        }

        rig.Translate.BeginAnimation(TranslateTransform.XProperty, null);
        bool wasActive = _pageSlideActive;
        if (!wasActive)
            _lastPageSlidePos = 0.0;

        _pageSlideVirtualTarget = _lastPageSlidePos + dir * PageSlideDistance;
        _pageSlideActive = true;
        double targetVirtual = _pageSlideVirtualTarget;
        rig.Translate.X = _pageSlideVirtualTarget - _lastPageSlidePos;

        TaoMotion.SpringTo(
            DesktopCanvas,
            "page-slide-x",
            TaoMotion.SpringPageSlide,
            _lastPageSlidePos,
            targetVirtual,
            v =>
            {
                _lastPageSlidePos = v;
                rig.Translate.X = _pageSlideVirtualTarget - v;
            },
            () =>
            {
                if (_pageTransitionToken != token) return;
                _pageSlideActive = false;
                _pageSlideVirtualTarget = 0.0;
                _lastPageSlidePos = 0.0;
                rig.Translate.X = 0.0;
            });

        DesktopCanvas.BeginAnimation(OpacityProperty, null);
        DesktopCanvas.Opacity = 0.0;
        var enterFade = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(IncomingFadeMs)) { EasingFunction = TaoMotion.EaseOut };
        enterFade.Completed += (_, _) =>
        {
            if (_pageTransitionToken != token) return;
            DesktopCanvas.BeginAnimation(OpacityProperty, null);
            DesktopCanvas.Opacity = 1.0;
        };
        DesktopCanvas.BeginAnimation(OpacityProperty, enterFade, HandoffBehavior.SnapshotAndReplace);
    }

    private (Image? Ghost, TranslateTransform? Tx) CapturePageGhost()
    {
        if (_pageGhostDisabled) return (null, null);
        double w = DesktopCanvas.ActualWidth;
        double h = DesktopCanvas.ActualHeight;
        if (w < 2.0 || h < 2.0) return (null, null);

        var sw = Stopwatch.StartNew();
        RenderTargetBitmap rtb;
        try
        {
            int pxW = Math.Max(1, (int)Math.Ceiling(w * 0.5));
            int pxH = Math.Max(1, (int)Math.Ceiling(h * 0.5));
            rtb = new RenderTargetBitmap(pxW, pxH, 48.0, 48.0, PixelFormats.Pbgra32);
            rtb.Render(DesktopCanvas);
            rtb.Freeze();
        }
        catch
        {
            return (null, null);
        }

        sw.Stop();
        if (sw.Elapsed.TotalMilliseconds > GhostBudgetMs)
        {
            _pageGhostSlowCount++;
            if (_pageGhostSlowCount >= 2)
                _pageGhostDisabled = true;
        }

        var ghostTx = new TranslateTransform(0.0, 0.0);
        var ghost = new Image
        {
            Source = rtb,
            Width = w,
            Height = h,
            Stretch = Stretch.Fill,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            RenderTransform = ghostTx
        };
        RenderOptions.SetBitmapScalingMode(ghost, BitmapScalingMode.LowQuality);

        int canvasIdx = RootLayer.Children.IndexOf(DesktopCanvas);
        if (canvasIdx >= 0)
            RootLayer.Children.Insert(canvasIdx + 1, ghost);
        else
            RootLayer.Children.Add(ghost);

        _pageGhostImage = ghost;
        return (ghost, ghostTx);
    }

    private void DropPageGhost()
    {
        if (_pageGhostImage != null)
            ReleasePageGhost(_pageGhostImage);
    }

    private void ReleasePageGhost(Image ghost)
    {
        ghost.BeginAnimation(OpacityProperty, null);
        if (ghost.RenderTransform is TranslateTransform tx)
            tx.BeginAnimation(TranslateTransform.XProperty, null);
        ghost.Source = null;
        RootLayer.Children.Remove(ghost);
        if (ReferenceEquals(_pageGhostImage, ghost))
            _pageGhostImage = null;
    }

    private void DisposePageTransition()
    {
        _pageTransitionToken++;
        _pageSlideActive = false;
        DropPageGhost();
    }

    private ScaleTransform EnsurePagePillScale()
    {
        if (_pagePillScale != null) return _pagePillScale;
        _pagePillScale = new ScaleTransform(1.0, 1.0);
        var group = new TransformGroup();
        group.Children.Add(_pagePillScale);
        group.Children.Add(PageIndicatorPillTx);
        PageIndicatorActivePill.RenderTransformOrigin = new Point(0.5, 0.5);
        PageIndicatorActivePill.RenderTransform = group;
        return _pagePillScale;
    }

    private void RenderPageIndicator()
    {
        if (_totalPages <= 1)
        {
            PageIndicatorHost.Visibility = Visibility.Collapsed;
            PageIndicatorPanel.Children.Clear();
            _lastRenderedPageCount = 0;
            _hasPageIndicatorPillPos = false;
            return;
        }

        bool liquidPill = FrostedNoiseHelper.IsLiquidGlassActive && !TaoMotion.IsHighContrastActive;
        PageIndicatorLiquidPill.Visibility = liquidPill ? Visibility.Visible : Visibility.Collapsed;
        PageIndicatorActivePill.Visibility = liquidPill ? Visibility.Collapsed : Visibility.Visible;

        PageIndicatorHost.Visibility = Visibility.Visible;
        if (_lastRenderedPageCount != _totalPages || PageIndicatorPanel.Children.Count != _totalPages)
        {
            PageIndicatorPanel.Children.Clear();
            for (int p = 0; p < _totalPages; p++)
            {
                int pageIndex = p;
                var slot = new Border
                {
                    Width = PageDotSlotPitch,
                    Height = PageDotSlotPitch,
                    Background = Brushes.Transparent,
                    Margin = new Thickness(0),
                    Cursor = Cursors.Hand,
                    ToolTip = $"第 {pageIndex + 1} 页",
                    Child = new Border
                    {
                        Width = 6,
                        Height = 6,
                        CornerRadius = new CornerRadius(TaoTokens.RadiusSm),
                        Background = PageInactiveDot,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                };
                slot.MouseLeftButtonUp += (_, e) =>
                {
                    e.Handled = true;
                    if (_currentPage != pageIndex)
                        NavigateToDesktopPage(pageIndex);
                };
                PageIndicatorPanel.Children.Add(slot);
            }
            _lastRenderedPageCount = _totalPages;
            _hasPageIndicatorPillPos = false;
        }

        ScaleTransform pillScale = EnsurePagePillScale();
        double targetX = PagePillCenterOffset + _currentPage * PageDotSlotPitch;
        int pillToken = ++_pagePillToken;
        bool instantPill = !_hasPageIndicatorPillPos || !TaoMotion.IsMotionEnabled;
        if (liquidPill)
            PageIndicatorLiquidPill.MoveTo(targetX + 9.0, instantPill);
        if (!_hasPageIndicatorPillPos || !TaoMotion.IsMotionEnabled)
        {
            TaoMotion.SpringTo(PageIndicatorActivePill, "page-pill-x", new SpringSpec(0, 0), targetX, targetX, x =>
            {
                PageIndicatorPillTx.X = x;
                pillScale.ScaleX = 1.0;
            });
            _hasPageIndicatorPillPos = true;
            return;
        }

        double prevX = PageIndicatorPillTx.X;
        TaoMotion.SpringTo(PageIndicatorActivePill, "page-pill-x", TaoMotion.SpringPillSlide, prevX, targetX, x =>
        {
            if (_pagePillToken != pillToken) return;
            double stretch = Math.Min(1.25, 1.0 + Math.Abs(x - prevX) * 0.04);
            prevX = x;
            PageIndicatorPillTx.X = x;
            pillScale.ScaleX = stretch;
        }, () =>
        {
            if (_pagePillToken != pillToken) return;
            PageIndicatorPillTx.X = targetX;
            pillScale.ScaleX = 1.0;
        });
    }
}
