using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Button = System.Windows.Controls.Button;
using Control = System.Windows.Controls.Control;

namespace TaoView.Controls.Motion;

public static partial class TaoMotion
{
    public static void SpinOnce(UIElement iconElement)
    {
        if (!IsMotionEnabled) return;
        MotionTransformRig rig = EnsureTransformRig(iconElement, new System.Windows.Point(0.5, 0.5));
        int token = NextToken(iconElement, SpinTokenProperty);
        rig.Rotate.BeginAnimation(RotateTransform.AngleProperty, null);
        rig.Rotate.Angle = 0.0;

        var spin = new DoubleAnimation(0.0, 360.0, TimeSpan.FromMilliseconds(280)) { EasingFunction = EaseOut };
        spin.Completed += (_, _) =>
        {
            if (!IsTokenCurrent(iconElement, SpinTokenProperty, token)) return;
            rig.Rotate.BeginAnimation(RotateTransform.AngleProperty, null);
            rig.Rotate.Angle = 0.0;
        };
        rig.Rotate.BeginAnimation(RotateTransform.AngleProperty, spin, HandoffBehavior.SnapshotAndReplace);
    }

    private sealed class ShakeHighlightState
    {
        public bool Active;
        public object OriginalBorderBrush = DependencyProperty.UnsetValue;
        public DispatcherTimer? Timer;
    }

    private static readonly DependencyProperty ShakeHighlightProperty =
        DependencyProperty.RegisterAttached("ShakeHighlight", typeof(ShakeHighlightState), typeof(TaoMotion), new PropertyMetadata(null));

    private static DependencyProperty? ResolveBorderBrushProperty(UIElement element) => element switch
    {
        Border => Border.BorderBrushProperty,
        Control => Control.BorderBrushProperty,
        _ => null
    };

    private static void RestoreBorderBrushLocal(FrameworkElement el, DependencyProperty dp, ShakeHighlightState st)
    {
        st.Timer?.Stop();
        if (!st.Active) return;
        st.Active = false;
        RestoreLocalProperty(el, dp, st.OriginalBorderBrush);
        st.OriginalBorderBrush = DependencyProperty.UnsetValue;
    }

    public static void ShakeHorizontal(UIElement element)
    {
        MotionTransformRig rig = EnsureTransformRig(element);
        int token = NextToken(element, ShakeTokenProperty);
        DependencyProperty? borderDp = ResolveBorderBrushProperty(element);

        if (!IsMotionEnabled)
        {
            rig.Translate.BeginAnimation(TranslateTransform.XProperty, null);
            rig.Translate.X = 0.0;
            if (borderDp is not null && element is FrameworkElement fe)
                ArmAmberHighlight(fe, borderDp, token);
            return;
        }

        if (borderDp is not null && element is FrameworkElement feActive
            && feActive.GetValue(ShakeHighlightProperty) is ShakeHighlightState activeSt
            && activeSt.Active)
        {
            RestoreBorderBrushLocal(feActive, borderDp, activeSt);
        }

        var kf = new DoubleAnimationUsingKeyFrames();
        kf.KeyFrames.Add(new EasingDoubleKeyFrame(-5.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(45)), EaseOut));
        kf.KeyFrames.Add(new EasingDoubleKeyFrame(5.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(105)), EaseOut));
        kf.KeyFrames.Add(new EasingDoubleKeyFrame(-3.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(165)), EaseOut));
        kf.KeyFrames.Add(new EasingDoubleKeyFrame(2.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(210)), EaseOut));
        kf.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(245)), EaseOut));
        kf.Completed += (_, _) =>
        {
            if (!IsTokenCurrent(element, ShakeTokenProperty, token)) return;
            rig.Translate.BeginAnimation(TranslateTransform.XProperty, null);
            rig.Translate.X = 0.0;
        };
        rig.Translate.BeginAnimation(TranslateTransform.XProperty, kf, HandoffBehavior.SnapshotAndReplace);
    }

    private static void ArmAmberHighlight(FrameworkElement fe, DependencyProperty borderDp, int token)
    {
        if (fe.GetValue(ShakeHighlightProperty) is not ShakeHighlightState st)
        {
            st = new ShakeHighlightState();
            fe.SetValue(ShakeHighlightProperty, st);
            fe.Unloaded += (_, _) => RestoreBorderBrushLocal(fe, borderDp, st);
        }

        if (!st.Active)
        {
            st.OriginalBorderBrush = fe.ReadLocalValue(borderDp);
            st.Active = true;
        }

        fe.SetValue(borderDp, AmberWarnBorderBrush);
        st.Timer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(420) };
        st.Timer.Stop();
        st.Timer.Tick -= OnShakeHighlightTick;
        st.Timer.Tick += OnShakeHighlightTick;
        st.Timer.Tag = (fe, borderDp, st, token);
        st.Timer.Start();
    }

    private static void OnShakeHighlightTick(object? sender, EventArgs e)
    {
        if (sender is not DispatcherTimer timer) return;
        timer.Stop();
        if (timer.Tag is not ValueTuple<FrameworkElement, DependencyProperty, ShakeHighlightState, int> tuple)
            return;
        var (fe, dp, st, tok) = tuple;
        if (IsTokenCurrent(fe, ShakeTokenProperty, tok))
            RestoreBorderBrushLocal(fe, dp, st);
    }

    private enum ButtonVisualMode
    {
        Idle,
        Flashing,
        Armed
    }

    private sealed class ButtonVisualState
    {
        public ButtonVisualMode Mode = ButtonVisualMode.Idle;
        public long ArmedAtTickMs;
        public object OriginalContent = DependencyProperty.UnsetValue;
        public object OriginalForeground = DependencyProperty.UnsetValue;
        public object OriginalBackground = DependencyProperty.UnsetValue;
        public object OriginalBorderBrush = DependencyProperty.UnsetValue;
        public bool LastInputWasKeyRepeat;
        public DispatcherTimer? Timer;
    }

    private static readonly DependencyProperty ButtonVisualStateProperty =
        DependencyProperty.RegisterAttached("ButtonVisualState", typeof(ButtonVisualState), typeof(TaoMotion), new PropertyMetadata(null));

    private static ButtonVisualState EnsureButtonVisualState(FrameworkElement control)
    {
        if (control.GetValue(ButtonVisualStateProperty) is ButtonVisualState existing)
            return existing;

        var st = new ButtonVisualState();
        control.SetValue(ButtonVisualStateProperty, st);
        control.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter || e.Key == Key.Space)
                st.LastInputWasKeyRepeat = e.IsRepeat;
        };
        control.PreviewKeyUp += (_, e) =>
        {
            if (e.Key == Key.Enter || e.Key == Key.Space)
                st.LastInputWasKeyRepeat = false;
        };
        control.PreviewMouseLeftButtonDown += (_, _) => st.LastInputWasKeyRepeat = false;
        control.Unloaded += (_, _) => ResetButtonVisualState(control, st);
        control.IsVisibleChanged += (_, args) =>
        {
            if (args.NewValue is false)
                ResetButtonVisualState(control, st);
        };
        return st;
    }

    private static void CaptureOriginalVisualsIfIdle(FrameworkElement control, ButtonVisualState st)
    {
        if (st.Mode != ButtonVisualMode.Idle || control is not ContentControl cc) return;
        st.OriginalContent = cc.ReadLocalValue(ContentControl.ContentProperty);
        st.OriginalForeground = cc.ReadLocalValue(Control.ForegroundProperty);
        st.OriginalBackground = cc.ReadLocalValue(Control.BackgroundProperty);
        st.OriginalBorderBrush = cc.ReadLocalValue(Control.BorderBrushProperty);
    }

    internal static void RestoreLocalProperty(DependencyObject obj, DependencyProperty dp, object savedLocalValue)
    {
        if (ReferenceEquals(savedLocalValue, DependencyProperty.UnsetValue))
            obj.ClearValue(dp);
        else
            obj.SetValue(dp, savedLocalValue);
    }

    private static void ResetButtonVisualState(FrameworkElement control, ButtonVisualState st)
    {
        st.Timer?.Stop();
        if (st.Mode == ButtonVisualMode.Idle) return;
        st.Mode = ButtonVisualMode.Idle;
        st.ArmedAtTickMs = 0;
        if (control is not ContentControl cc) return;
        RestoreLocalProperty(cc, ContentControl.ContentProperty, st.OriginalContent);
        RestoreLocalProperty(cc, Control.ForegroundProperty, st.OriginalForeground);
        RestoreLocalProperty(cc, Control.BackgroundProperty, st.OriginalBackground);
        RestoreLocalProperty(cc, Control.BorderBrushProperty, st.OriginalBorderBrush);
    }

    private static void RestartVisualTimer(FrameworkElement control, ButtonVisualState st, int durationMs)
    {
        st.Timer ??= new DispatcherTimer();
        st.Timer.Stop();
        st.Timer.Interval = TimeSpan.FromMilliseconds(durationMs);
        st.Timer.Tag = (control, st);
        st.Timer.Tick -= OnButtonVisualTimeout;
        st.Timer.Tick += OnButtonVisualTimeout;
        st.Timer.Start();
    }

    private static void OnButtonVisualTimeout(object? sender, EventArgs e)
    {
        if (sender is not DispatcherTimer t) return;
        t.Stop();
        if (t.Tag is ValueTuple<FrameworkElement, ButtonVisualState> pair)
            ResetButtonVisualState(pair.Item1, pair.Item2);
    }

    public static void FlashButtonFeedback(Button button, string feedbackText, int holdMs = 1400)
    {
        ButtonVisualState st = EnsureButtonVisualState(button);
        if (st.Mode == ButtonVisualMode.Armed)
            ResetButtonVisualState(button, st);
        CaptureOriginalVisualsIfIdle(button, st);
        st.Mode = ButtonVisualMode.Flashing;
        button.Content = feedbackText;
        button.Foreground = FeedbackSuccessBrush;
        RestartVisualTimer(button, st, Math.Clamp(holdMs, 400, 6000));
    }

    public static bool IsArmed(FrameworkElement control) =>
        control.GetValue(ButtonVisualStateProperty) is ButtonVisualState st && st.Mode == ButtonVisualMode.Armed;

    public static void Disarm(FrameworkElement control)
    {
        if (control.GetValue(ButtonVisualStateProperty) is ButtonVisualState st && st.Mode == ButtonVisualMode.Armed)
            ResetButtonVisualState(control, st);
    }

    public static bool ArmOrExecute(FrameworkElement control, string confirmLabel, Action execute, int timeoutMs = 2800)
    {
        ButtonVisualState st = EnsureButtonVisualState(control);
        if (st.LastInputWasKeyRepeat)
            return false;

        if (st.Mode == ButtonVisualMode.Armed)
        {
            if (Environment.TickCount64 - st.ArmedAtTickMs < MinConfirmDwellMs)
                return false;
            ResetButtonVisualState(control, st);
            execute();
            return true;
        }

        if (st.Mode == ButtonVisualMode.Flashing)
            ResetButtonVisualState(control, st);

        CaptureOriginalVisualsIfIdle(control, st);
        st.Mode = ButtonVisualMode.Armed;
        st.ArmedAtTickMs = Environment.TickCount64;
        if (control is ContentControl cc)
        {
            cc.Content = confirmLabel;
            cc.Foreground = ConfirmDangerFgBrush;
            cc.Background = ConfirmDangerBgBrush;
            cc.BorderBrush = ConfirmDangerBorderBrush;
        }
        RestartVisualTimer(control, st, Math.Clamp(timeoutMs, 800, 8000));
        return false;
    }

    public static void BindMenuItemConfirm(
        MenuItem item,
        string normalHeader,
        string confirmHeader,
        Func<Task> executeAsync,
        int timeoutMs = 2800)
    {
        item.Header = normalHeader;
        item.StaysOpenOnClick = true;
        bool armed = false;
        long armedAtTickMs = 0;
        bool lastKeyRepeat = false;
        DispatcherTimer? resetTimer = null;
        ContextMenu? boundMenu = null;

        void ResetMenuState()
        {
            resetTimer?.Stop();
            armed = false;
            armedAtTickMs = 0;
            lastKeyRepeat = false;
            item.Header = normalHeader;
            item.StaysOpenOnClick = true;
        }

        void OnMenuClosed(object? s, RoutedEventArgs e) => ResetMenuState();
        void OnTimerTick(object? s, EventArgs e) => ResetMenuState();

        item.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter || e.Key == Key.Space)
                lastKeyRepeat = e.IsRepeat;
        };
        item.PreviewKeyUp += (_, e) =>
        {
            if (e.Key == Key.Enter || e.Key == Key.Space)
                lastKeyRepeat = false;
        };
        item.PreviewMouseLeftButtonDown += (_, _) => lastKeyRepeat = false;
        item.Loaded += (_, _) =>
        {
            ContextMenu? cm = FindParentContextMenu(item);
            if (ReferenceEquals(boundMenu, cm)) return;
            if (boundMenu is not null)
                boundMenu.Closed -= OnMenuClosed;
            boundMenu = cm;
            if (boundMenu is not null)
                boundMenu.Closed += OnMenuClosed;
        };
        item.Unloaded += (_, _) =>
        {
            ResetMenuState();
            if (boundMenu is null) return;
            boundMenu.Closed -= OnMenuClosed;
            boundMenu = null;
        };
        item.Click += async (_, _) =>
        {
            if (lastKeyRepeat)
                return;
            if (!armed)
            {
                armed = true;
                armedAtTickMs = Environment.TickCount64;
                item.Header = confirmHeader;
                item.StaysOpenOnClick = true;
                resetTimer ??= new DispatcherTimer();
                resetTimer.Stop();
                resetTimer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(timeoutMs, 800, 8000));
                resetTimer.Tick -= OnTimerTick;
                resetTimer.Tick += OnTimerTick;
                resetTimer.Start();
                return;
            }

            if (Environment.TickCount64 - armedAtTickMs < MinConfirmDwellMs)
                return;

            ResetMenuState();
            ContextMenu? cm = boundMenu ?? FindParentContextMenu(item);
            if (cm is not null)
                cm.IsOpen = false;
            try
            {
                await executeAsync().ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[TaoMotion] BindMenuItemConfirm failed for '{normalHeader}': {ex}");
            }
        };
    }

    public static void BindMenuItemConfirm(
        MenuItem item,
        string normalHeader,
        string confirmHeader,
        Action execute,
        int timeoutMs = 2800)
        => BindMenuItemConfirm(item, normalHeader, confirmHeader, () => { execute(); return Task.CompletedTask; }, timeoutMs);

    private static ContextMenu? FindParentContextMenu(DependencyObject? d)
    {
        while (d is not null)
        {
            if (d is ContextMenu cm) return cm;
            d = LogicalTreeHelper.GetParent(d) ?? VisualTreeHelper.GetParent(d);
        }
        return null;
    }
}
