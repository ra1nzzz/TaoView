using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace TaoView.Controls.Motion;

public static partial class TaoMotion
{
    public static void CrossFadeSlide(
        UIElement element,
        double fromOffsetX = 0,
        double fromOffsetY = 6,
        TaoDuration duration = TaoDuration.Snappy)
        => PlayEnter(element, fromOffsetX, fromOffsetY, 1.0, duration);

    public static void PlayEnter(
        UIElement element,
        double fromOffsetX = 0,
        double fromOffsetY = 6,
        double fromScale = 1.0,
        TaoDuration duration = TaoDuration.Snappy)
    {
        MotionTransformRig rig = EnsureTransformRig(element);
        int token = NextToken(element, StageTokenProperty);
        ReleaseStageSprings(element);

        if (UseSimplifiedChoreography)
        {
            ClearStageClocks(element, rig, resetToIdentity: true);
            var reducedFade = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(ReduceMotionFadeMs));
            element.BeginAnimation(UIElement.OpacityProperty, reducedFade, HandoffBehavior.SnapshotAndReplace);
            return;
        }

        TimeSpan dur = Duration(duration);
        TimeSpan fadeDur = TimeSpan.FromMilliseconds(Math.Min(180, dur.TotalMilliseconds));
        bool hasX = Math.Abs(fromOffsetX) > 0.1;
        bool hasY = Math.Abs(fromOffsetY) > 0.1;
        bool hasScale = Math.Abs(fromScale - 1.0) > 0.001;

        ClearStageClocks(element, rig, resetToIdentity: false);
        rig.Translate.X = hasX ? fromOffsetX : 0.0;
        rig.Translate.Y = hasY ? fromOffsetY : 0.0;
        rig.Scale.ScaleX = hasScale ? fromScale : 1.0;
        rig.Scale.ScaleY = hasScale ? fromScale : 1.0;
        element.Opacity = 0.0;

        var fade = new DoubleAnimation(0.0, 1.0, fadeDur) { EasingFunction = EaseOut };
        fade.Completed += (_, _) =>
        {
            if (!IsTokenCurrent(element, StageTokenProperty, token)) return;
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = 1.0;
        };
        element.BeginAnimation(UIElement.OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);

        if (hasX)
        {
            var slide = new DoubleAnimation(fromOffsetX, 0.0, dur) { EasingFunction = EaseOut };
            slide.Completed += (_, _) =>
            {
                if (!IsTokenCurrent(element, StageTokenProperty, token)) return;
                rig.Translate.BeginAnimation(TranslateTransform.XProperty, null);
                rig.Translate.X = 0.0;
            };
            rig.Translate.BeginAnimation(TranslateTransform.XProperty, slide, HandoffBehavior.SnapshotAndReplace);
        }
        if (hasY)
        {
            var slide = new DoubleAnimation(fromOffsetY, 0.0, dur) { EasingFunction = EaseOut };
            slide.Completed += (_, _) =>
            {
                if (!IsTokenCurrent(element, StageTokenProperty, token)) return;
                rig.Translate.BeginAnimation(TranslateTransform.YProperty, null);
                rig.Translate.Y = 0.0;
            };
            rig.Translate.BeginAnimation(TranslateTransform.YProperty, slide, HandoffBehavior.SnapshotAndReplace);
        }
        if (hasScale)
        {
            SpringTo(element, "stage-scale", SpringPanelPop, fromScale, 1.0, value =>
            {
                if (!IsTokenCurrent(element, StageTokenProperty, token)) return;
                rig.Scale.ScaleX = value;
                rig.Scale.ScaleY = value;
            }, () =>
            {
                if (!IsTokenCurrent(element, StageTokenProperty, token)) return;
                rig.Scale.ScaleX = 1.0;
                rig.Scale.ScaleY = 1.0;
            });
        }
    }

    public static void PlayExit(
        UIElement element,
        Action onCompleted,
        double toOffsetY = -4,
        double toScale = 0.98)
    {
        MotionTransformRig rig = EnsureTransformRig(element);
        int token = NextToken(element, StageTokenProperty);
        ReleaseStageSprings(element);

        if (UseSimplifiedChoreography)
        {
            ClearStageClocks(element, rig, resetToIdentity: true);
            var reducedFade = new DoubleAnimation(1.0, 0.0, TimeSpan.FromMilliseconds(ReduceMotionFadeMs));
            reducedFade.Completed += (_, _) =>
            {
                if (!IsTokenCurrent(element, StageTokenProperty, token)) return;
                onCompleted();
            };
            element.BeginAnimation(UIElement.OpacityProperty, reducedFade, HandoffBehavior.SnapshotAndReplace);
            return;
        }

        TimeSpan dur = Duration(TaoDuration.Micro);
        var fade = new DoubleAnimation(0.0, dur) { EasingFunction = EaseIn };
        var slideY = new DoubleAnimation(toOffsetY, dur) { EasingFunction = EaseIn };
        var sx = new DoubleAnimation(toScale, dur) { EasingFunction = EaseIn };
        var sy = new DoubleAnimation(toScale, dur) { EasingFunction = EaseIn };
        fade.Completed += (_, _) =>
        {
            if (!IsTokenCurrent(element, StageTokenProperty, token)) return;
            ClearStageClocks(element, rig, resetToIdentity: true);
            element.Opacity = 1.0;
            onCompleted();
        };
        element.BeginAnimation(UIElement.OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
        rig.Translate.BeginAnimation(TranslateTransform.YProperty, slideY, HandoffBehavior.SnapshotAndReplace);
        rig.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, sx, HandoffBehavior.SnapshotAndReplace);
        rig.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, sy, HandoffBehavior.SnapshotAndReplace);
    }

    public static void FadeTo(UIElement element, double targetOpacity, TaoDuration duration = TaoDuration.Micro)
    {
        double clamped = Math.Clamp(targetOpacity, 0.0, 1.0);
        int token = NextToken(element, OpacityTokenProperty);
        if (!IsMotionEnabled)
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = clamped;
            return;
        }

        var anim = new DoubleAnimation(clamped, Duration(duration)) { EasingFunction = EaseOut };
        anim.Completed += (_, _) =>
        {
            if (!IsTokenCurrent(element, OpacityTokenProperty, token)) return;
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = clamped;
        };
        element.BeginAnimation(UIElement.OpacityProperty, anim, HandoffBehavior.SnapshotAndReplace);
    }

    public static void ScaleTo(UIElement element, double targetScale, TaoDuration duration = TaoDuration.Micro, bool useSpring = false)
    {
        MotionTransformRig rig = EnsureTransformRig(element);
        int token = NextToken(element, ScaleTokenProperty);
        if (!IsMotionEnabled)
        {
            TaoSpringDriver.SnapTarget(ChannelKey(element, "scale"));
            rig.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            rig.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            rig.Scale.ScaleX = targetScale;
            rig.Scale.ScaleY = targetScale;
            return;
        }

        if (useSpring)
        {
            rig.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            rig.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            SpringTo(element, "scale", SpringPanelPop, rig.Scale.ScaleX, targetScale, value =>
            {
                if (!IsTokenCurrent(element, ScaleTokenProperty, token)) return;
                rig.Scale.ScaleX = value;
                rig.Scale.ScaleY = value;
            }, () =>
            {
                if (!IsTokenCurrent(element, ScaleTokenProperty, token)) return;
                rig.Scale.ScaleX = targetScale;
                rig.Scale.ScaleY = targetScale;
            });
            return;
        }

        TaoSpringDriver.SnapTarget(ChannelKey(element, "scale"));
        TimeSpan dur = Duration(duration);
        var sx = new DoubleAnimation(targetScale, dur) { EasingFunction = EaseOut };
        var sy = new DoubleAnimation(targetScale, dur) { EasingFunction = EaseOut };
        sx.Completed += (_, _) =>
        {
            if (!IsTokenCurrent(element, ScaleTokenProperty, token)) return;
            rig.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            rig.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            rig.Scale.ScaleX = targetScale;
            rig.Scale.ScaleY = targetScale;
        };
        rig.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, sx, HandoffBehavior.SnapshotAndReplace);
        rig.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, sy, HandoffBehavior.SnapshotAndReplace);
    }

    /// <summary>
    /// Commits Canvas.Left/Top immediately and eases the pixel residual on the render transform.
    /// Scale travel uses the analytic spring so a mid-flight grab keeps velocity.
    /// </summary>
    public static void SnapCanvasElement(
        UIElement element,
        double fromLeft,
        double fromTop,
        double targetLeft,
        double targetTop,
        double fromScale = 1.0)
    {
        Canvas.SetLeft(element, targetLeft);
        Canvas.SetTop(element, targetTop);

        double dx = fromLeft - targetLeft;
        double dy = fromTop - targetTop;
        MotionTransformRig rig = EnsureTransformRig(element);
        int token = NextToken(element, StageTokenProperty);
        bool animateScale = Math.Abs(fromScale - 1.0) > 0.002;

        if (!IsMotionEnabled || (Math.Abs(dx) < 0.5 && Math.Abs(dy) < 0.5 && !animateScale))
        {
            ReleaseStageSprings(element);
            ClearStageClocks(element, rig, clearOpacity: false, clearScale: true, clearTranslate: true, resetToIdentity: true);
            return;
        }

        rig.Translate.BeginAnimation(TranslateTransform.XProperty, null);
        rig.Translate.BeginAnimation(TranslateTransform.YProperty, null);
        rig.Translate.X = dx;
        rig.Translate.Y = dy;
        SpringTo(element, "snap-x", SpringLift, dx, 0.0, value =>
        {
            if (!IsTokenCurrent(element, StageTokenProperty, token)) return;
            rig.Translate.X = value;
        });
        SpringTo(element, "snap-y", SpringLift, dy, 0.0, value =>
        {
            if (!IsTokenCurrent(element, StageTokenProperty, token)) return;
            rig.Translate.Y = value;
        }, () =>
        {
            if (!IsTokenCurrent(element, StageTokenProperty, token)) return;
            ClearStageClocks(element, rig, clearOpacity: false, clearScale: false, clearTranslate: true, resetToIdentity: true);
        });

        if (!animateScale) return;
        rig.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        rig.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        rig.Scale.ScaleX = fromScale;
        rig.Scale.ScaleY = fromScale;
        SpringTo(element, "snap-scale", SpringLift, fromScale, 1.0, value =>
        {
            if (!IsTokenCurrent(element, StageTokenProperty, token)) return;
            rig.Scale.ScaleX = value;
            rig.Scale.ScaleY = value;
        }, () =>
        {
            if (!IsTokenCurrent(element, StageTokenProperty, token)) return;
            rig.Scale.ScaleX = 1.0;
            rig.Scale.ScaleY = 1.0;
        });
    }

    /// <summary>
    /// Folds a live snap residual back into Canvas.Left/Top so a mid-flight grab does not jump.
    /// </summary>
    public static void CancelSnap(UIElement element)
    {
        NextToken(element, StageTokenProperty);
        ReleaseStageSprings(element);
        if (element.GetValue(TransformRigProperty) is not MotionTransformRig rig)
            return;

        double tx = double.IsFinite(rig.Translate.X) ? rig.Translate.X : 0.0;
        double ty = double.IsFinite(rig.Translate.Y) ? rig.Translate.Y : 0.0;
        ClearStageClocks(element, rig, clearOpacity: false, clearScale: true, clearTranslate: true, resetToIdentity: true);

        double curLeft = Canvas.GetLeft(element);
        double curTop = Canvas.GetTop(element);
        if (double.IsFinite(curLeft) && Math.Abs(tx) > 0.01)
            Canvas.SetLeft(element, curLeft + tx);
        if (double.IsFinite(curTop) && Math.Abs(ty) > 0.01)
            Canvas.SetTop(element, curTop + ty);
    }

    public static void AnimateContainerContentFadeIn(UIElement content, bool compactMenu = false)
    {
        if (!IsMotionEnabled)
        {
            content.BeginAnimation(UIElement.OpacityProperty, null);
            content.Opacity = 1.0;
            return;
        }

        int tok = NextToken(content, OpacityTokenProperty);
        content.BeginAnimation(UIElement.OpacityProperty, null);
        content.Opacity = 0.0;
        var fade = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(110))
        {
            BeginTime = TimeSpan.FromMilliseconds(compactMenu ? 18 : 32),
            EasingFunction = EaseOut
        };
        fade.Completed += (_, _) =>
        {
            if (!IsTokenCurrent(content, OpacityTokenProperty, tok)) return;
            content.BeginAnimation(UIElement.OpacityProperty, null);
            content.Opacity = 1.0;
        };
        content.BeginAnimation(UIElement.OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
    }

    private static void ReleaseStageSprings(UIElement element)
    {
        TaoSpringDriver.SnapTarget(ChannelKey(element, "stage-scale"));
        TaoSpringDriver.SnapTarget(ChannelKey(element, "snap-x"));
        TaoSpringDriver.SnapTarget(ChannelKey(element, "snap-y"));
        TaoSpringDriver.SnapTarget(ChannelKey(element, "snap-scale"));
        TaoSpringDriver.SnapTarget(ChannelKey(element, "scale"));
    }
}
