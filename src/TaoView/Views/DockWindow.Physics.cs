using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using TaoView.Controls.Motion;
using TaoView.Models;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Point = System.Windows.Point;

namespace TaoView.Views;

public partial class DockWindow
{
    private void RefreshSlotRestCenters()
    {
        if (DockItemsPanel.ActualWidth > 0)
            _basePanelWidth = DockItemsPanel.ActualWidth;
        if (DockItemsPanel.ActualHeight > 0)
            _basePanelHeight = DockItemsPanel.ActualHeight;

        foreach (var slot in _slots)
        {
            if (slot.Container.ActualWidth > 0)
            {
                Point p0 = slot.Container.TranslatePoint(new Point(0, 0), DockItemsPanel);
                double w = slot.BaseSlotWidth > 0 ? slot.BaseSlotWidth : slot.Container.ActualWidth;
                slot.RestSpanStart = p0.X;
                slot.RestSpanEnd = p0.X + w;
                slot.RestCenterX = p0.X + w * 0.5;
            }
        }

        foreach (var div in _dividers)
        {
            if (div.Element.ActualWidth > 0)
            {
                Point pd = div.Element.TranslatePoint(new Point(div.Element.ActualWidth * 0.5, 0), DockItemsPanel);
                div.RestCenterX = pd.X;
            }
        }

        if (_basePanelWidth > 0)
        {
            DockPillBorder.Width = Math.Max(120.0, _basePanelWidth + 40.0);
            DockPillBorder.Height = Math.Max(72.0, _basePanelHeight + 16.0);
            if (_fisheyeEnvelopeSpring.Pos <= 0.002)
            {
                DockPillScale.ScaleX = 1.0;
                DockPillTranslate.X = 0.0;
            }
        }
    }

    private void EnsurePreviewWindow()
    {
        if (_previewWindow != null) return;
        _previewWindow = new DockPreviewWindow();
        _previewWindow.ActivateRequested += hwnd =>
        {
            HidePreviewImmediate();
            _services.Windows.ActivateOrToggleWindow(hwnd, GetIconBoundsScreenDip(hwnd));
        };
        _previewWindow.CloseRequested += hwnd => _services.Windows.CloseWindow(hwnd);
        _previewWindow.PointerEntered += () =>
        {
            _previewHideTimer.Stop();
            _autoHideDelayTimer.Stop();
            _services.Shell.NotifyDockInteraction(true);
        };
        _previewWindow.PointerLeft += () =>
        {
            if (_isPointerOverDock) return;
            _previewHideTimer.Stop();
            _previewHideTimer.Start();
            if (_isNativeTrayVisible) return;
            _services.Shell.NotifyDockInteraction(false);
            _autoHideDelayTimer.Stop();
            _autoHideDelayTimer.Start();
        };
    }

    private void ShowWindowPreviewForSlot(DockSlot slot)
    {
        if (slot.MatchedHwnds.Count == 0 || _isNativeTrayVisible || _isSlidOut)
        {
            HidePreviewImmediate();
            return;
        }

        var running = _services.Windows.RunningWindows;
        var matchedWindows = slot.MatchedHwnds
            .Select(h => running.FirstOrDefault(w => w.Hwnd == h))
            .Where(w => w != null)
            .Cast<WindowItem>()
            .ToList();
        if (matchedWindows.Count == 0)
        {
            HidePreviewImmediate();
            return;
        }

        var iconRect = GetElementScreenDipRect(slot.IconTile);
        if (iconRect == null) return;
        var workArea = _services.Shell.PrimaryDisplay.WorkAreaDip;
        EnsurePreviewWindow();
        _previewWindow!.ShowForSlot(slot.SlotKey, matchedWindows, iconRect.Value, workArea);
    }

    private void HidePreviewImmediate()
    {
        _previewOpenTimer.Stop();
        _previewHideTimer.Stop();
        _pendingPreviewSlot = null;
        _previewWindow?.HidePreview();
    }

    private void UpdateHoveredSlotPreview(DockSlot? closestSlot, double closestDist, double slotPitch)
    {
        if (!_isPointerOverDock || closestSlot == null || closestDist >= slotPitch * 0.55 || _isNativeTrayVisible || _isSlidOut)
        {
            if (_hoveredSlot != null)
            {
                _hoveredSlot = null;
                _previewOpenTimer.Stop();
                _pendingPreviewSlot = null;
                if (_isPointerOverDock)
                    HidePreviewImmediate();
            }
            return;
        }

        if (_hoveredSlot == closestSlot) return;
        if (_hoveredSlot != null && _hoveredSlot.RestCenterX > 0 && closestSlot.RestCenterX > 0)
        {
            double currentDist = Math.Abs(_pointerXInPanel - _hoveredSlot.RestCenterX);
            if (closestDist + HoverSwitchHysteresisDip >= currentDist)
                return;
        }

        _hoveredSlot = closestSlot;
        _previewOpenTimer.Stop();
        if (closestSlot.MatchedHwnds.Count == 0)
        {
            _pendingPreviewSlot = null;
            _previewWindow?.HidePreview();
            return;
        }

        _pendingPreviewSlot = closestSlot;
        if (_previewWindow?.IsVisible == true)
            ShowWindowPreviewForSlot(closestSlot);
        else
            _previewOpenTimer.Start();
    }

    private void TriggerBounce(DockSlot slot)
    {
        if (!TaoMotion.IsClientAreaAnimationEnabled) return;
        slot.BounceStartSec = _animClock.Elapsed.TotalSeconds;
        StartPhysicsLoop();
    }

    private void DockPill_MouseEnter(object sender, MouseEventArgs e)
    {
        _autoHideDelayTimer.Stop();
        _previewHideTimer.Stop();
        _isPointerOverDock = true;
        _pointerXInPanel = e.GetPosition(DockItemsPanel).X;
        _lastActivePointerXInPanel = _pointerXInPanel;
        _hasActivePointerX = true;
        RefreshSlotRestCenters();
        _services.Shell.NotifyDockInteraction(true);
        UpdateAutoHideVisualState();
        StartPhysicsLoop();
    }

    private void DockPill_MouseMove(object sender, MouseEventArgs e)
    {
        _previewHideTimer.Stop();
        _isPointerOverDock = true;
        _pointerXInPanel = e.GetPosition(DockItemsPanel).X;
        _lastActivePointerXInPanel = _pointerXInPanel;
        _hasActivePointerX = true;
        StartPhysicsLoop();
    }

    private void DockPill_MouseLeave(object sender, MouseEventArgs e)
    {
        _isPointerOverDock = false;
        _hoveredSlot = null;
        _previewOpenTimer.Stop();
        _pendingPreviewSlot = null;
        _previewHideTimer.Stop();
        _previewHideTimer.Start();

        if (!_isNativeTrayVisible && _previewWindow?.IsPointerInside != true)
        {
            _services.Shell.NotifyDockInteraction(false);
            _autoHideDelayTimer.Stop();
            _autoHideDelayTimer.Start();
        }
        StartPhysicsLoop();
    }

    private void PeekTriggerStrip_MouseEnter(object sender, MouseEventArgs e)
    {
        _autoHideDelayTimer.Stop();
        _isPointerOverDock = true;
        _services.Shell.NotifyDockInteraction(true);
        UpdateAutoHideVisualState();
    }

    private void StartPhysicsLoop()
    {
        if (_isPhysicsLoopRunning) return;
        _isPhysicsLoopRunning = true;
        _lastTickSec = _animClock.Elapsed.TotalSeconds;
        _hasLastRenderTime = false;
        CompositionTarget.Rendering += OnPhysicsRendering;
    }

    private void StopPhysicsLoop()
    {
        if (!_isPhysicsLoopRunning) return;
        _isPhysicsLoopRunning = false;
        _hasLastRenderTime = false;
        CompositionTarget.Rendering -= OnPhysicsRendering;
    }

    private void OnPhysicsRendering(object? sender, EventArgs e)
    {
        double now = _animClock.Elapsed.TotalSeconds;
        double dt;
        if (e is RenderingEventArgs re)
        {
            if (_hasLastRenderTime)
            {
                dt = (re.RenderingTime - _lastRenderTime).TotalSeconds;
                if (dt <= 0.0 || dt > 0.1) dt = now - _lastTickSec;
            }
            else
            {
                dt = now - _lastTickSec;
            }
            _lastRenderTime = re.RenderingTime;
            _hasLastRenderTime = true;
        }
        else
        {
            dt = now - _lastTickSec;
        }
        dt = Math.Clamp(dt, 0.001, 0.05);
        _lastTickSec = now;

        var dockCfg = _services.Config.Current.Dock;
        double iconSize = Math.Clamp(dockCfg.IconSize, 36, 64);
        double slotPitch = Math.Round(iconSize) + 8.0;
        bool motionEnabled = TaoMotion.IsClientAreaAnimationEnabled;
        bool magEnabled = dockCfg.EnableMagnification && motionEnabled;
        double maxScale = magEnabled ? Math.Clamp(dockCfg.MagnificationScale, 1.0, 1.35) : 1.0;

        if (_isPointerOverDock)
        {
            bool insideDock = DockHitSurface.IsMouseOver;
            if (!insideDock && GetCursorPos(out var pt))
            {
                var dpi = VisualTreeHelper.GetDpi(this);
                double dipX = pt.X / Math.Max(1.0, dpi.DpiScaleX);
                double dipY = pt.Y / Math.Max(1.0, dpi.DpiScaleY);
                var pillRect = GetElementScreenDipRect(DockPillBorder);
                if (pillRect.HasValue)
                {
                    var r = pillRect.Value;
                    insideDock = dipX >= r.Left - 18 && dipX <= r.Right + 18 &&
                                 dipY >= r.Top - 32 && dipY <= r.Bottom + 16;
                }
            }
            if (!insideDock)
            {
                if (_hoverOutsideSinceSec < 0) _hoverOutsideSinceSec = now;
                else if (now - _hoverOutsideSinceSec > 0.25)
                {
                    _hoverOutsideSinceSec = -1.0;
                    _isPointerOverDock = false;
                    _hoveredSlot = null;
                    _previewOpenTimer.Stop();
                    _pendingPreviewSlot = null;
                    if (!_isNativeTrayVisible && _previewWindow?.IsPointerInside != true)
                    {
                        _services.Shell.NotifyDockInteraction(false);
                        _autoHideDelayTimer.Start();
                    }
                }
            }
            else
            {
                _hoverOutsideSinceSec = -1.0;
            }
        }
        else
        {
            _hoverOutsideSinceSec = -1.0;
        }

        double targetEnvelope = (_isPointerOverDock && magEnabled && maxScale > 1.001) ? 1.0 : 0.0;
        _fisheyeEnvelopeSpring.SetTargetWithMotion(targetEnvelope, motionEnabled);
        _fisheyeEnvelopeSpring.StepWithMotion(TaoMotion.SpringDockEnvelope, dt, motionEnabled);

        bool hideYMoving = _autoHideYSpring.StepWithMotion(TaoMotion.SpringDockAutoHide, dt, motionEnabled);
        bool hideOpMoving = _autoHideOpacitySpring.StepWithMotion(TaoMotion.SpringDockAutoHideFade, dt, motionEnabled);
        if (hideYMoving || !_autoHideYSpring.IsSettled)
            DockSlideTranslate.Y = _autoHideYSpring.Pos;
        if (hideOpMoving || !_autoHideOpacitySpring.IsSettled)
            DockSlideContainer.Opacity = Math.Clamp(_autoHideOpacitySpring.Pos, 0.0, 1.0);

        double totalPanelW = _basePanelWidth > 0 ? _basePanelWidth : DockItemsPanel.ActualWidth;
        if (totalPanelW <= 0 && _slots.Count > 0)
            totalPanelW = _slots[^1].RestSpanEnd;

        double uc = _isPointerOverDock
            ? Math.Clamp(_pointerXInPanel, 0.0, Math.Max(1.0, totalPanelW))
            : (_hasActivePointerX ? Math.Clamp(_lastActivePointerXInPanel, 0.0, Math.Max(1.0, totalPanelW)) : totalPanelW * 0.5);
        double env = _fisheyeEnvelopeSpring.Pos;
        double radiusDip = slotPitch * 2.65;
        double maxExtraScale = Math.Max(0.0, maxScale - 1.0);

        DockSlot? closestSlot = null;
        double closestDist = double.MaxValue;
        bool anyBounce = false;

        foreach (var slot in _slots)
        {
            if (slot.RestCenterX <= 0 && slot.Container.ActualWidth > 0)
            {
                Point p0 = slot.Container.TranslatePoint(new Point(0, 0), DockItemsPanel);
                double w = slot.BaseSlotWidth > 0 ? slot.BaseSlotWidth : slot.Container.ActualWidth;
                slot.RestSpanStart = p0.X;
                slot.RestSpanEnd = p0.X + w;
                slot.RestCenterX = p0.X + w * 0.5;
            }

            if (_isPointerOverDock && slot.RestCenterX > 0)
            {
                double dist = Math.Abs(_pointerXInPanel - slot.RestCenterX);
                if (dist < closestDist)
                {
                    closestDist = dist;
                    closestSlot = slot;
                }
            }

            double s = 1.0;
            double offsetX = 0.0;
            if (env > 1e-4 && slot.RestCenterX > 0 && slot.RestSpanEnd > slot.RestSpanStart)
            {
                double span = slot.RestSpanEnd - slot.RestSpanStart;
                double x0 = FisheyeMapX(slot.RestSpanStart, uc, env, maxExtraScale, radiusDip);
                double x1 = FisheyeMapX(slot.RestSpanEnd, uc, env, maxExtraScale, radiusDip);
                s = Math.Clamp((x1 - x0) / span, 1.0, maxScale);
                offsetX = 0.5 * (x0 + x1) - slot.RestCenterX;
            }

            double age = now - slot.BounceStartSec;
            double bounceY = EvaluateLaunchBounceOffsetY(age);
            if (age >= 0.0 && age < 0.58)
                anyBounce = true;

            slot.CurrentScale = s;
            slot.TargetScale = s;
            slot.CurrentOffsetX = offsetX;
            slot.Scale.ScaleX = s;
            slot.Scale.ScaleY = s;
            slot.Translate.X = offsetX;
            slot.Translate.Y = -((s - 1.0) * iconSize * 0.22) + bounceY;
        }

        foreach (var div in _dividers)
        {
            if (div.RestCenterX <= 0 && div.Element.ActualWidth > 0)
                div.RestCenterX = div.Element.TranslatePoint(new Point(div.Element.ActualWidth * 0.5, 0), DockItemsPanel).X;
            if (div.RestCenterX > 0)
            {
                div.Translate.X = env > 1e-4
                    ? FisheyeMapX(div.RestCenterX, uc, env, maxExtraScale, radiusDip) - div.RestCenterX
                    : 0.0;
            }
        }

        if (totalPanelW > 0)
        {
            if (env > 1e-4)
            {
                double xStart = FisheyeMapX(0.0, uc, env, maxExtraScale, radiusDip);
                double xEnd = FisheyeMapX(totalPanelW, uc, env, maxExtraScale, radiusDip);
                double basePillW = Math.Max(120.0, totalPanelW + 40.0);
                double desiredPillW = Math.Max(basePillW, (xEnd - xStart) + 40.0);
                DockPillScale.ScaleX = Math.Clamp(desiredPillW / basePillW, 1.0, 1.18);
                DockPillTranslate.X = 0.5 * (xStart + xEnd - totalPanelW);
            }
            else
            {
                DockPillScale.ScaleX = 1.0;
                DockPillTranslate.X = 0.0;
            }
        }

        UpdateHoveredSlotPreview(closestSlot, closestDist, slotPitch);

        bool settled = _fisheyeEnvelopeSpring.IsSettled
                    && _autoHideYSpring.IsSettled
                    && _autoHideOpacitySpring.IsSettled
                    && !anyBounce
                    && !_isPointerOverDock
                    && _pendingLaunches.Count == 0;
        if (settled)
        {
            DockSlideTranslate.Y = _autoHideYSpring.Pos;
            DockSlideContainer.Opacity = Math.Clamp(_autoHideOpacitySpring.Pos, 0.0, 1.0);
            StopPhysicsLoop();
        }
    }

    private void UpdateAutoHideVisualState(bool instant = false)
    {
        var mode = _services.Config.Current.Dock.AutoHideMode;
        bool shouldHide = mode switch
        {
            DockAutoHideMode.Never => false,
            DockAutoHideMode.Always => !_isPointerOverDock && !_isNativeTrayVisible && _previewWindow?.IsPointerInside != true,
            DockAutoHideMode.OnOverlap => _isAutoHidden && !_isPointerOverDock && !_isNativeTrayVisible && _previewWindow?.IsPointerInside != true,
            _ => false
        };

        if (shouldHide == _isSlidOut && !instant) return;
        _isSlidOut = shouldHide;
        if (shouldHide) HidePreviewImmediate();
        SyncMagicGifPauseStates();
        SyncPendingLaunchMotion();

        double targetY = shouldHide ? (Math.Clamp(_services.Config.Current.Dock.IconSize, 36, 64) + 46) : 0;
        double targetOpacity = shouldHide ? 0.0 : 1.0;
        PeekTriggerStrip.Visibility = shouldHide ? Visibility.Visible : Visibility.Collapsed;

        DockSlideTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        DockSlideContainer.BeginAnimation(OpacityProperty, null);

        if (instant || !TaoMotion.IsClientAreaAnimationEnabled)
        {
            _autoHideYSpring.Snap(targetY);
            _autoHideOpacitySpring.Snap(targetOpacity);
            DockSlideTranslate.Y = targetY;
            DockSlideContainer.Opacity = targetOpacity;
            return;
        }

        _autoHideYSpring.Retarget(targetY);
        _autoHideOpacitySpring.Retarget(targetOpacity);
        StartPhysicsLoop();
    }
}
