using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using MouseEventHandler = System.Windows.Input.MouseEventHandler;
using Point = System.Windows.Point;

namespace TaoView.Controls.Motion;

public static partial class TaoMotion
{
    private sealed class PopupBindingState
    {
        public long LastClosedTickMs;
        public long SwallowedDownTickMs;
        public bool SuppressNextUp;
        public bool IsClosingAnimated;
        public Border? Surface;
        public double OffsetY = -5.0;
        public Action<bool>? OnOpenStateChanged;
        public UIElement? BoundTrigger;
        public MouseButtonEventHandler? DownHandler;
        public RoutedEventHandler? ClickHandler;
        public MouseButtonEventHandler? UpHandler;
        public MouseEventHandler? LostCaptureHandler;
    }

    private static readonly DependencyProperty PopupStateProperty =
        DependencyProperty.RegisterAttached("PopupState", typeof(PopupBindingState), typeof(TaoMotion), new PropertyMetadata(null));

    private static PopupBindingState EnsurePopupState(Popup popup)
    {
        if (popup.GetValue(PopupStateProperty) is PopupBindingState existing)
            return existing;

        var state = new PopupBindingState();
        popup.SetValue(PopupStateProperty, state);
        popup.Opened += (_, _) =>
        {
            state.IsClosingAnimated = false;
            state.OnOpenStateChanged?.Invoke(true);
        };
        popup.Closed += (_, _) =>
        {
            state.LastClosedTickMs = Environment.TickCount64;
            state.IsClosingAnimated = false;
            state.SuppressNextUp = false;
            if (state.Surface is not null)
            {
                NextToken(state.Surface, StageTokenProperty);
                MotionTransformRig rig = EnsureTransformRig(state.Surface);
                ReleaseSpringChannels(state.Surface, "pop-scale", "pop-slide");
                ClearStageClocks(state.Surface, rig, resetToIdentity: true);
                state.Surface.Opacity = 1.0;
            }
            state.OnOpenStateChanged?.Invoke(false);
        };
        return state;
    }

    private static void DetachPreviousTrigger(PopupBindingState state)
    {
        if (state.BoundTrigger is null) return;
        if (state.DownHandler is not null)
            state.BoundTrigger.PreviewMouseLeftButtonDown -= state.DownHandler;
        if (state.LostCaptureHandler is not null)
            state.BoundTrigger.LostMouseCapture -= state.LostCaptureHandler;
        if (state.BoundTrigger is ButtonBase prevBtn && state.ClickHandler is not null)
            prevBtn.Click -= state.ClickHandler;
        if (state.UpHandler is not null)
            state.BoundTrigger.MouseLeftButtonUp -= state.UpHandler;

        state.BoundTrigger = null;
        state.DownHandler = null;
        state.ClickHandler = null;
        state.UpHandler = null;
        state.LostCaptureHandler = null;
    }

    /// <summary>
    /// True when StaysOpen=false just dismissed this popup on the same mouse-down (within 60 ms).
    /// </summary>
    public static bool ShouldSuppressPopupReopen(Popup popup)
    {
        PopupBindingState state = EnsurePopupState(popup);
        if (state.SuppressNextUp)
        {
            state.SuppressNextUp = false;
            return true;
        }
        return Environment.TickCount64 - state.LastClosedTickMs < 60;
    }

    /// <summary>
    /// Reopen-proof popup toggle. Same-gesture dismiss is swallowed; a deliberate reopen after 80 ms is allowed.
    /// </summary>
    public static void BindPopupToggle(
        Popup popup,
        UIElement triggerButton,
        Border popupSurface,
        double offsetY = -5.0,
        Action? beforeOpen = null,
        Action<bool>? onOpenStateChanged = null)
    {
        PopupBindingState state = EnsurePopupState(popup);
        DetachPreviousTrigger(state);
        state.Surface = popupSurface;
        state.OffsetY = offsetY;
        state.OnOpenStateChanged = onOpenStateChanged;
        popup.PopupAnimation = PopupAnimation.None;

        bool isButtonBase = triggerButton is ButtonBase;
        MouseButtonEventHandler downHandler = (_, e) =>
        {
            long now = Environment.TickCount64;
            bool justDismissedByStaysOpen = now - state.LastClosedTickMs < 60;
            if (popup.IsOpen || state.IsClosingAnimated || justDismissedByStaysOpen)
            {
                state.SwallowedDownTickMs = now;
                e.Handled = true;
                if (!isButtonBase)
                    state.SuppressNextUp = true;
                if (popup.IsOpen && !state.IsClosingAnimated)
                    ClosePopup(popup, popupSurface, offsetY);
            }
            else
            {
                state.SuppressNextUp = false;
            }
        };

        MouseEventHandler lostCaptureHandler = (_, _) => state.SuppressNextUp = false;
        void HandleOpenTrigger()
        {
            long now = Environment.TickCount64;
            if (now - state.SwallowedDownTickMs < 60)
                return;
            if (!isButtonBase && state.SuppressNextUp)
            {
                state.SuppressNextUp = false;
                return;
            }
            if (popup.IsOpen || state.IsClosingAnimated)
            {
                if (popup.IsOpen && !state.IsClosingAnimated)
                    ClosePopup(popup, popupSurface, offsetY);
                return;
            }
            beforeOpen?.Invoke();
            OpenPopup(popup, popupSurface, offsetY);
        }

        triggerButton.PreviewMouseLeftButtonDown += downHandler;
        triggerButton.LostMouseCapture += lostCaptureHandler;
        state.BoundTrigger = triggerButton;
        state.DownHandler = downHandler;
        state.LostCaptureHandler = lostCaptureHandler;

        if (triggerButton is ButtonBase btn)
        {
            RoutedEventHandler clickHandler = (_, _) => HandleOpenTrigger();
            btn.Click += clickHandler;
            state.ClickHandler = clickHandler;
        }
        else
        {
            MouseButtonEventHandler upHandler = (_, e) =>
            {
                e.Handled = true;
                HandleOpenTrigger();
            };
            triggerButton.MouseLeftButtonUp += upHandler;
            state.UpHandler = upHandler;
        }
    }

    public static void OpenPopup(Popup popup, Border popupSurface, double offsetY = -5.0, Point? origin = null)
    {
        PopupBindingState state = EnsurePopupState(popup);
        state.Surface = popupSurface;
        state.OffsetY = offsetY;
        state.IsClosingAnimated = false;
        state.SuppressNextUp = false;
        popup.PopupAnimation = PopupAnimation.None;
        ApplyHighContrastFallback(popupSurface);

        Point anchor = origin ?? (offsetY <= 0 ? new Point(0.5, 0.0) : new Point(0.5, 1.0));
        MotionTransformRig rig = EnsureTransformRig(popupSurface, anchor);
        int token = NextToken(popupSurface, StageTokenProperty);
        ReleaseSpringChannels(popupSurface, "pop-scale", "pop-slide");

        if (UseSimplifiedChoreography)
        {
            ClearStageClocks(popupSurface, rig, resetToIdentity: true);
            popupSurface.Opacity = 0.0;
            popup.IsOpen = true;
            var reducedFade = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(ReduceMotionFadeMs));
            popupSurface.BeginAnimation(UIElement.OpacityProperty, reducedFade, HandoffBehavior.SnapshotAndReplace);
            return;
        }

        double fromScale = Math.Abs(offsetY) < 0.5 ? 0.94 : 0.96;
        ClearStageClocks(popupSurface, rig, resetToIdentity: false);
        rig.Scale.ScaleX = fromScale;
        rig.Scale.ScaleY = fromScale;
        rig.Translate.X = 0.0;
        rig.Translate.Y = offsetY;
        popupSurface.Opacity = 0.0;
        popup.IsOpen = true;

        var fadeIn = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(150)) { EasingFunction = EaseOut };
        fadeIn.Completed += (_, _) =>
        {
            if (!IsTokenCurrent(popupSurface, StageTokenProperty, token) || state.IsClosingAnimated) return;
            popupSurface.BeginAnimation(UIElement.OpacityProperty, null);
            popupSurface.Opacity = 1.0;
        };
        popupSurface.BeginAnimation(UIElement.OpacityProperty, fadeIn, HandoffBehavior.SnapshotAndReplace);

        SpringTo(popupSurface, "pop-scale", SpringPanelPop, fromScale, 1.0, value =>
        {
            if (!IsTokenCurrent(popupSurface, StageTokenProperty, token)) return;
            rig.Scale.ScaleX = value;
            rig.Scale.ScaleY = value;
        }, () =>
        {
            if (!IsTokenCurrent(popupSurface, StageTokenProperty, token) || state.IsClosingAnimated) return;
            rig.Scale.ScaleX = 1.0;
            rig.Scale.ScaleY = 1.0;
        });
        SpringTo(popupSurface, "pop-slide", SpringPanelPop, offsetY, 0.0, value =>
        {
            if (!IsTokenCurrent(popupSurface, StageTokenProperty, token)) return;
            rig.Translate.Y = value;
        }, () =>
        {
            if (!IsTokenCurrent(popupSurface, StageTokenProperty, token) || state.IsClosingAnimated) return;
            rig.Translate.Y = 0.0;
        });
    }

    public static void ClosePopup(Popup popup, Border? popupSurface = null, double offsetY = -4.0)
    {
        if (!popup.IsOpen) return;
        PopupBindingState state = EnsurePopupState(popup);
        Border? surface = popupSurface ?? state.Surface ?? popup.Child as Border;
        if (surface is null)
        {
            state.IsClosingAnimated = false;
            popup.IsOpen = false;
            return;
        }

        ReleaseSpringChannels(surface, "pop-scale", "pop-slide");
        if (UseSimplifiedChoreography)
        {
            int reducedToken = NextToken(surface, StageTokenProperty);
            MotionTransformRig reducedRig = EnsureTransformRig(surface);
            ClearStageClocks(surface, reducedRig, resetToIdentity: true);
            state.IsClosingAnimated = true;
            var reducedFade = new DoubleAnimation(1.0, 0.0, TimeSpan.FromMilliseconds(ReduceMotionFadeMs));
            reducedFade.Completed += (_, _) =>
            {
                if (!IsTokenCurrent(surface, StageTokenProperty, reducedToken)) return;
                surface.Opacity = 1.0;
                state.IsClosingAnimated = false;
                popup.IsOpen = false;
            };
            surface.BeginAnimation(UIElement.OpacityProperty, reducedFade, HandoffBehavior.SnapshotAndReplace);
            return;
        }

        if (state.IsClosingAnimated) return;
        state.IsClosingAnimated = true;
        MotionTransformRig rig = EnsureTransformRig(surface);
        int token = NextToken(surface, StageTokenProperty);
        TimeSpan dur = Duration(TaoDuration.Micro);
        var fadeOut = new DoubleAnimation(0.0, dur) { EasingFunction = EaseIn };
        var scaleX = new DoubleAnimation(0.97, dur) { EasingFunction = EaseIn };
        var scaleY = new DoubleAnimation(0.97, dur) { EasingFunction = EaseIn };
        var slideY = new DoubleAnimation(offsetY, dur) { EasingFunction = EaseIn };
        fadeOut.Completed += (_, _) =>
        {
            if (!IsTokenCurrent(surface, StageTokenProperty, token)) return;
            state.IsClosingAnimated = false;
            ClearStageClocks(surface, rig, resetToIdentity: true);
            surface.Opacity = 1.0;
            popup.IsOpen = false;
        };
        surface.BeginAnimation(UIElement.OpacityProperty, fadeOut, HandoffBehavior.SnapshotAndReplace);
        rig.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleX, HandoffBehavior.SnapshotAndReplace);
        rig.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleY, HandoffBehavior.SnapshotAndReplace);
        rig.Translate.BeginAnimation(TranslateTransform.YProperty, slideY, HandoffBehavior.SnapshotAndReplace);
    }

    private static void ReleaseSpringChannels(DependencyObject host, params string[] channels)
    {
        foreach (string channel in channels)
            TaoSpringDriver.SnapTarget(ChannelKey(host, channel));
    }
}
