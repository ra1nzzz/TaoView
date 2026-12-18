using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using TaoView.Controls.Motion;
using Color = System.Windows.Media.Color;

namespace TaoView.Views;

/// <summary>
/// F25 unified drag-lift session across bare icons, FileCards, and widget cards:
/// 1->1.02 spring lift on 6 px threshold, raised z-index, temporary drop shadow &amp; BitmapCache,
/// 80 ms drop velocity seeding the snap spring, and Esc/right-click cancel with non-activating key poll.
/// </summary>
public partial class WidgetsWindow
{
    private const double DragLiftScale = 1.02;
    private const double VelocityWindowMs = 80.0;
    private const double MaxSeedVelocity = 2400.0;
    private const int VkEscape = 0x1B;
    private const int VkRButton = 0x02;

    private static readonly DropShadowEffect DragLiftShadow = CreateFrozenDragShadow();
    private static readonly BitmapCache DragLiftCache = CreateFrozenDragCache();

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private sealed class DragLiftSession
    {
        public required FrameworkElement Element { get; init; }
        public required double StartLeft { get; init; }
        public required double StartTop { get; init; }
        public required int PreviousZIndex { get; init; }
        public Effect? PreviousEffect { get; init; }
        public CacheMode? PreviousCacheMode { get; init; }
        public Border? SnapPreview { get; set; }
        public Action? OnCancel { get; init; }
        public MouseButtonEventHandler? RightDownHandler { get; set; }
        public List<(long Timestamp, double X, double Y)> Samples { get; } = new(16);
    }

    private sealed class VelocitySnap
    {
        public required FrameworkElement Element { get; init; }
        public required TaoMotion.MotionTransformRig Rig { get; init; }
        public AnalyticSpring2D Pos;
        public AnalyticSpring1D Scale;
        public bool AnimateScale;
    }

    private DragLiftSession? _activeDrag;
    private DispatcherTimer? _dragKeyPollTimer;
    private readonly List<VelocitySnap> _velocitySnaps = new();
    private bool _velocityRenderHooked;
    private bool _velocityHasFrameTime;
    private TimeSpan _velocityLastFrameTime;

    private void CancelDragSnap(FrameworkElement element)
    {
        for (int i = _velocitySnaps.Count - 1; i >= 0; i--)
        {
            if (!ReferenceEquals(_velocitySnaps[i].Element, element)) continue;
            VelocitySnap snap = _velocitySnaps[i];
            _velocitySnaps.RemoveAt(i);
            FoldSnapResidual(snap);
            if (_velocitySnaps.Count == 0) UnhookVelocityRendering();
        }
        TaoMotion.CancelSnap(element);
    }

    private void BeginDragLift(FrameworkElement element, double startLeft, double startTop, int liftZIndex, Border? snapPreview = null, Action? onCancel = null)
    {
        CancelDragLiftIfActive(element: null, animate: false);
        CancelDragSnap(element);
        var session = new DragLiftSession
        {
            Element = element, StartLeft = startLeft, StartTop = startTop,
            PreviousZIndex = System.Windows.Controls.Panel.GetZIndex(element),
            PreviousEffect = element.Effect, PreviousCacheMode = element.CacheMode,
            SnapPreview = snapPreview, OnCancel = onCancel
        };

        session.Samples.Add((Stopwatch.GetTimestamp(), startLeft, startTop));
        System.Windows.Controls.Panel.SetZIndex(element, liftZIndex);
        element.Effect ??= DragLiftShadow;
        element.CacheMode ??= DragLiftCache;

        TaoMotion.MotionTransformRig rig = TaoMotion.EnsureTransformRig(element);
        TaoMotion.SpringTo(element, "drag-lift-scale", TaoMotion.SpringLift, rig.Scale.ScaleX, DragLiftScale, s =>
        {
            rig.Scale.ScaleX = s;
            rig.Scale.ScaleY = s;
        });

        MouseButtonEventHandler rightDown = (_, e) =>
        {
            if (_activeDrag != session) return;
            e.Handled = true;
            TryCancelActiveDrag();
        };
        session.RightDownHandler = rightDown;
        element.PreviewMouseRightButtonDown += rightDown;

        _activeDrag = session;
        StartDragKeyPoll();
    }

    private void TrackDragLift(double left, double top)
    {
        DragLiftSession? session = _activeDrag;
        if (session == null) return;
        long now = Stopwatch.GetTimestamp();
        session.Samples.Add((now, left, top));
        PruneVelocitySamples(session.Samples, now);
    }

    private void EndDragLiftSnap(FrameworkElement element, double fromX, double fromY, double targetX, double targetY)
    {
        (double vx, double vy) = (0.0, 0.0);
        if (_activeDrag != null && ReferenceEquals(_activeDrag.Element, element))
        {
            (vx, vy) = ComputeDropVelocity(_activeDrag.Samples);
            RestoreDragSession(_activeDrag);
            _activeDrag = null;
        }
        else
        {
            System.Windows.Controls.Panel.SetZIndex(element, 0);
        }
        SnapElementWithVelocity(element, fromX, fromY, targetX, targetY, vx, vy);
    }

    private void EndDragLiftImmediate(FrameworkElement element)
    {
        if (_activeDrag == null || !ReferenceEquals(_activeDrag.Element, element)) return;
        RestoreDragSession(_activeDrag);
        _activeDrag = null;
        ResetLiftScaleImmediate(element);
    }

    private bool TryCancelActiveDrag()
    {
        DragLiftSession? session = _activeDrag;
        if (session == null) return false;
        _activeDrag = null;

        FrameworkElement element = session.Element;
        double curX = Canvas.GetLeft(element);
        double curY = Canvas.GetTop(element);
        if (!double.IsFinite(curX)) curX = session.StartLeft;
        if (!double.IsFinite(curY)) curY = session.StartTop;

        RestoreDragSession(session);
        session.OnCancel?.Invoke();
        if (element.IsMouseCaptured) element.ReleaseMouseCapture();

        SnapElementWithVelocity(element, curX, curY, session.StartLeft, session.StartTop, 0.0, 0.0);
        return true;
    }

    private void CancelDragLiftIfActive(FrameworkElement? element, bool animate)
    {
        DragLiftSession? session = _activeDrag;
        if (session == null) return;
        if (element != null && !ReferenceEquals(session.Element, element)) return;
        _activeDrag = null;

        RestoreDragSession(session);
        if (animate)
        {
            double curX = Canvas.GetLeft(session.Element), curY = Canvas.GetTop(session.Element);
            SnapElementWithVelocity(session.Element, double.IsFinite(curX) ? curX : session.StartLeft, double.IsFinite(curY) ? curY : session.StartTop, session.StartLeft, session.StartTop, 0.0, 0.0);
        }
        else ResetLiftScaleImmediate(session.Element);
    }

    private void RestoreDragSession(DragLiftSession session)
    {
        StopDragKeyPoll();
        if (session.RightDownHandler != null)
            session.Element.PreviewMouseRightButtonDown -= session.RightDownHandler;
        if (session.SnapPreview != null)
        {
            DesktopCanvas.Children.Remove(session.SnapPreview);
            session.SnapPreview = null;
        }
        session.Element.Effect = session.PreviousEffect;
        session.Element.CacheMode = session.PreviousCacheMode;
        System.Windows.Controls.Panel.SetZIndex(session.Element, session.PreviousZIndex);
    }

    private static void ResetLiftScaleImmediate(FrameworkElement element)
    {
        TaoMotion.MotionTransformRig rig = TaoMotion.EnsureTransformRig(element);
        TaoMotion.SpringTo(element, "drag-lift-scale", new SpringSpec(0, 0), 1.0, 1.0, s =>
        {
            rig.Scale.ScaleX = s;
            rig.Scale.ScaleY = s;
        });
    }

    private void StartDragKeyPoll()
    {
        if (_dragKeyPollTimer == null)
        {
            _dragKeyPollTimer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(32) };
            _dragKeyPollTimer.Tick += OnDragKeyPollTick;
        }
        if (!_dragKeyPollTimer.IsEnabled) _dragKeyPollTimer.Start();
    }

    private void StopDragKeyPoll()
    {
        if (_dragKeyPollTimer is { IsEnabled: true }) _dragKeyPollTimer.Stop();
    }

    private void OnDragKeyPollTick(object? sender, EventArgs e)
    {
        if (_activeDrag == null) { StopDragKeyPoll(); return; }
        if ((GetAsyncKeyState(VkEscape) & 0x8000) != 0 || (GetAsyncKeyState(VkRButton) & 0x8000) != 0)
            TryCancelActiveDrag();
    }

    private void SnapElementWithVelocity(FrameworkElement element, double fromX, double fromY, double targetX, double targetY, double vx, double vy)
    {
        CancelDragSnap(element);
        Canvas.SetLeft(element, targetX);
        Canvas.SetTop(element, targetY);

        TaoMotion.MotionTransformRig rig = TaoMotion.EnsureTransformRig(element);
        double dx = fromX - targetX;
        double dy = fromY - targetY;
        double curScale = double.IsFinite(rig.Scale.ScaleX) ? rig.Scale.ScaleX : 1.0;
        bool animateScale = Math.Abs(curScale - 1.0) > 0.002;

        TaoMotion.SpringTo(element, "drag-lift-scale", new SpringSpec(0, 0), curScale, curScale, _ => { });
        TaoMotion.ClearStageClocks(element, rig, clearOpacity: false, clearScale: true, clearTranslate: true, resetToIdentity: false);

        if (!TaoMotion.IsMotionEnabled || (Math.Abs(dx) < 0.5 && Math.Abs(dy) < 0.5 && Math.Abs(vx) < 1.0 && Math.Abs(vy) < 1.0 && !animateScale))
        {
            rig.Translate.X = 0.0; rig.Translate.Y = 0.0;
            rig.Scale.ScaleX = 1.0; rig.Scale.ScaleY = 1.0;
            return;
        }

        rig.Translate.X = dx; rig.Translate.Y = dy;
        rig.Scale.ScaleX = curScale; rig.Scale.ScaleY = curScale;

        var pos = AnalyticSpring2D.Create(dx, dy, posEps: 0.05, velEps: 0.5);
        pos.Reset(dx, dy, vx, vy);
        pos.Retarget(0.0, 0.0);

        var scale = AnalyticSpring1D.Normalized(curScale);
        if (animateScale) scale.Retarget(1.0);

        _velocitySnaps.Add(new VelocitySnap { Element = element, Rig = rig, Pos = pos, Scale = scale, AnimateScale = animateScale });
        if (!_velocityRenderHooked)
        {
            CompositionTarget.Rendering += OnVelocitySnapRendering;
            TaoMotion.StaticPropertyChanged += OnDragLiftMotionChanged;
            _velocityRenderHooked = true;
            _velocityHasFrameTime = false;
        }
    }

    private void UnhookVelocityRendering()
    {
        if (!_velocityRenderHooked) return;
        CompositionTarget.Rendering -= OnVelocitySnapRendering;
        TaoMotion.StaticPropertyChanged -= OnDragLiftMotionChanged;
        _velocityRenderHooked = false;
        _velocityHasFrameTime = false;
    }

    private void OnDragLiftMotionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(TaoMotion.IsMotionEnabled) || TaoMotion.IsMotionEnabled)
            return;
        if (Dispatcher.CheckAccess()) SnapAllVelocitySnapsImmediate();
        else Dispatcher.BeginInvoke(SnapAllVelocitySnapsImmediate);
    }

    private void SnapAllVelocitySnapsImmediate()
    {
        for (int i = _velocitySnaps.Count - 1; i >= 0; i--)
            ResetRig(_velocitySnaps[i].Rig);
        _velocitySnaps.Clear();
        UnhookVelocityRendering();
    }

    private void OnVelocitySnapRendering(object? sender, EventArgs e)
    {
        if (_velocitySnaps.Count == 0) { UnhookVelocityRendering(); return; }
        if (!TaoMotion.IsMotionEnabled) { SnapAllVelocitySnapsImmediate(); return; }

        double dt = TaoSpringDriver.MinDtSeconds;
        if (e is RenderingEventArgs re)
        {
            if (_velocityHasFrameTime && re.RenderingTime == _velocityLastFrameTime) return;
            dt = _velocityHasFrameTime ? (re.RenderingTime - _velocityLastFrameTime).TotalSeconds : TaoSpringDriver.MinDtSeconds;
            _velocityLastFrameTime = re.RenderingTime;
            _velocityHasFrameTime = true;
        }
        if (dt <= 0.0) return;
        dt = Math.Clamp(dt, TaoSpringDriver.MinDtSeconds, TaoSpringDriver.MaxDtSeconds);

        for (int i = _velocitySnaps.Count - 1; i >= 0; i--)
        {
            VelocitySnap snap = _velocitySnaps[i];
            if (!snap.Element.IsLoaded)
            {
                ResetRig(snap.Rig);
                _velocitySnaps.RemoveAt(i);
                continue;
            }

            snap.Pos.Step(TaoMotion.SpringLift, dt);
            snap.Rig.Translate.X = snap.Pos.X.Pos;
            snap.Rig.Translate.Y = snap.Pos.Y.Pos;

            bool scaleDone = true;
            if (snap.AnimateScale)
            {
                snap.Scale.Step(TaoMotion.SpringLift, dt);
                snap.Rig.Scale.ScaleX = snap.Scale.Pos;
                snap.Rig.Scale.ScaleY = snap.Scale.Pos;
                scaleDone = snap.Scale.IsSettled;
            }

            if (snap.Pos.IsSettled && scaleDone)
            {
                ResetRig(snap.Rig);
                _velocitySnaps.RemoveAt(i);
            }
        }
        if (_velocitySnaps.Count == 0) UnhookVelocityRendering();
    }

    private static void ResetRig(TaoMotion.MotionTransformRig rig)
    {
        rig.Translate.X = 0.0; rig.Translate.Y = 0.0;
        rig.Scale.ScaleX = 1.0; rig.Scale.ScaleY = 1.0;
    }

    private static void FoldSnapResidual(VelocitySnap snap)
    {
        double tx = double.IsFinite(snap.Rig.Translate.X) ? snap.Rig.Translate.X : 0.0;
        double ty = double.IsFinite(snap.Rig.Translate.Y) ? snap.Rig.Translate.Y : 0.0;
        ResetRig(snap.Rig);
        double curLeft = Canvas.GetLeft(snap.Element);
        double curTop = Canvas.GetTop(snap.Element);
        if (double.IsFinite(curLeft) && Math.Abs(tx) > 0.01) Canvas.SetLeft(snap.Element, curLeft + tx);
        if (double.IsFinite(curTop) && Math.Abs(ty) > 0.01) Canvas.SetTop(snap.Element, curTop + ty);
    }

    private static void PruneVelocitySamples(List<(long Timestamp, double X, double Y)> samples, long now)
    {
        long maxAgeTicks = (long)(VelocityWindowMs * Stopwatch.Frequency / 1000.0);
        int removeCount = 0;
        while (removeCount < samples.Count - 2 && now - samples[removeCount].Timestamp > maxAgeTicks)
            removeCount++;
        if (removeCount > 0) samples.RemoveRange(0, removeCount);
    }

    private static (double Vx, double Vy) ComputeDropVelocity(List<(long Timestamp, double X, double Y)> samples)
    {
        if (samples.Count < 2) return (0.0, 0.0);
        PruneVelocitySamples(samples, Stopwatch.GetTimestamp());
        if (samples.Count < 2) return (0.0, 0.0);
        var first = samples[0];
        var last = samples[^1];
        double dtSec = (last.Timestamp - first.Timestamp) / (double)Stopwatch.Frequency;
        if (dtSec < 0.008) return (0.0, 0.0);
        return (
            Math.Clamp((last.X - first.X) / dtSec, -MaxSeedVelocity, MaxSeedVelocity),
            Math.Clamp((last.Y - first.Y) / dtSec, -MaxSeedVelocity, MaxSeedVelocity));
    }

    private void DisposeDragLift()
    {
        CancelDragLiftIfActive(element: null, animate: false);
        _velocitySnaps.Clear();
        UnhookVelocityRendering();
        StopDragKeyPoll();
    }

    private static DropShadowEffect CreateFrozenDragShadow()
    {
        var fx = new DropShadowEffect { BlurRadius = 18.0, ShadowDepth = 6.0, Direction = 270.0, Opacity = 0.36, Color = Color.FromRgb(0x00, 0x00, 0x00) };
        fx.Freeze();
        return fx;
    }

    private static BitmapCache CreateFrozenDragCache()
    {
        var cache = new BitmapCache { EnableClearType = false, RenderAtScale = DragLiftScale };
        cache.Freeze();
        return cache;
    }
}
