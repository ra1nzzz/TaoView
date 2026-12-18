using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Point = System.Windows.Point;

namespace TaoView.Controls.Motion;

public static partial class TaoMotion
{
    public const double ToggleThumbTravelDip = 20.0;

    public static readonly DependencyProperty PressScaleProperty =
        DependencyProperty.RegisterAttached(
            "PressScale",
            typeof(double),
            typeof(TaoMotion),
            new PropertyMetadata(1.0, OnPressScaleChanged));

    public static double GetPressScale(DependencyObject obj) => (double)obj.GetValue(PressScaleProperty);
    public static void SetPressScale(DependencyObject obj, double value) => obj.SetValue(PressScaleProperty, value);

    private static readonly DependencyProperty PressRigProperty =
        DependencyProperty.RegisterAttached("PressRig", typeof(ScaleTransform), typeof(TaoMotion), new PropertyMetadata(null));

    private static readonly DependencyProperty IsPressDownProperty =
        DependencyProperty.RegisterAttached("IsPressDown", typeof(bool), typeof(TaoMotion), new PropertyMetadata(false));

    private static readonly DependencyProperty PressTokenProperty =
        DependencyProperty.RegisterAttached("PressToken", typeof(int), typeof(TaoMotion), new PropertyMetadata(0));

    private static void OnPressScaleChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UIElement el) return;

        el.PreviewMouseLeftButtonDown -= OnPressDown;
        el.PreviewMouseLeftButtonUp -= OnPressUp;
        el.MouseLeave -= OnPressLeave;
        el.LostMouseCapture -= OnPressLostCapture;
        el.PreviewStylusDown -= OnPressStylusDown;
        el.PreviewStylusUp -= OnPressStylusUp;
        el.PreviewTouchDown -= OnPressTouchDown;
        el.PreviewTouchUp -= OnPressTouchUp;
        el.PreviewKeyDown -= OnPressKeyDown;
        el.PreviewKeyUp -= OnPressKeyUp;
        if (el is FrameworkElement fe)
            fe.Unloaded -= OnPressUnloaded;

        double targetScale = e.NewValue is double v ? v : 1.0;
        if (targetScale > 0.5 && targetScale < 0.999)
        {
            el.PreviewMouseLeftButtonDown += OnPressDown;
            el.PreviewMouseLeftButtonUp += OnPressUp;
            el.MouseLeave += OnPressLeave;
            el.LostMouseCapture += OnPressLostCapture;
            el.PreviewStylusDown += OnPressStylusDown;
            el.PreviewStylusUp += OnPressStylusUp;
            el.PreviewTouchDown += OnPressTouchDown;
            el.PreviewTouchUp += OnPressTouchUp;
            el.PreviewKeyDown += OnPressKeyDown;
            el.PreviewKeyUp += OnPressKeyUp;
            if (el is FrameworkElement fe2)
                fe2.Unloaded += OnPressUnloaded;
        }
        else
        {
            ResetPressTransformImmediate(el);
        }
    }

    private static void ResetPressTransformImmediate(UIElement el)
    {
        el.SetValue(IsPressDownProperty, false);
        NextToken(el, PressTokenProperty);
        TaoSpringDriver.SnapTarget(ChannelKey(el, "press"));
        if (el.GetValue(PressRigProperty) is ScaleTransform st)
        {
            st.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            st.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            st.ScaleX = 1.0;
            st.ScaleY = 1.0;
        }
    }

    private static ScaleTransform EnsurePressScaleTransform(UIElement el)
    {
        if (el.GetValue(PressRigProperty) is ScaleTransform existing)
        {
            if (!IsTransformAttached(el.RenderTransform, existing))
                AttachTransformsToElement(el, existing);
            return existing;
        }

        var st = new ScaleTransform(1.0, 1.0);
        AttachTransformsToElement(el, st);
        if (el.RenderTransformOrigin == new Point(0, 0))
            el.RenderTransformOrigin = new Point(0.5, 0.5);
        el.SetValue(PressRigProperty, st);
        return st;
    }

    private static void OnPressDown(object sender, MouseButtonEventArgs e) => BeginPress(sender as UIElement);
    private static void OnPressStylusDown(object sender, StylusEventArgs e) => BeginPress(sender as UIElement);
    private static void OnPressTouchDown(object? sender, TouchEventArgs e) => BeginPress(sender as UIElement);

    private static void OnPressKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Space or Key.Enter) || e.IsRepeat) return;
        BeginPress(sender as UIElement);
    }

    private static void BeginPress(UIElement? el)
    {
        if (el is null || !el.IsEnabled || !IsMotionEnabled) return;
        double target = Math.Clamp(GetPressScale(el), 0.85, 0.995);
        el.SetValue(IsPressDownProperty, true);
        NextToken(el, PressTokenProperty);

        ScaleTransform st = EnsurePressScaleTransform(el);
        st.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        st.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        SpringTo(el, "press", SpringPressDown, st.ScaleX, target, value =>
        {
            st.ScaleX = value;
            st.ScaleY = value;
        });
    }

    private static void OnPressUp(object sender, MouseButtonEventArgs e) => ReleasePress(sender as UIElement);
    private static void OnPressLeave(object sender, MouseEventArgs e) => ReleasePress(sender as UIElement);
    private static void OnPressLostCapture(object sender, MouseEventArgs e) => ReleasePress(sender as UIElement);
    private static void OnPressStylusUp(object sender, StylusEventArgs e) => ReleasePress(sender as UIElement);
    private static void OnPressTouchUp(object? sender, TouchEventArgs e) => ReleasePress(sender as UIElement);

    private static void OnPressKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Space or Key.Enter)) return;
        ReleasePress(sender as UIElement);
    }

    private static void OnPressUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is UIElement el)
            ResetPressTransformImmediate(el);
    }

    private static void ReleasePress(UIElement? el)
    {
        if (el is null || !(bool)el.GetValue(IsPressDownProperty)) return;
        el.SetValue(IsPressDownProperty, false);
        if (el.GetValue(PressRigProperty) is not ScaleTransform st) return;

        int tok = NextToken(el, PressTokenProperty);
        if (!IsMotionEnabled)
        {
            TaoSpringDriver.SnapTarget(ChannelKey(el, "press"));
            st.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            st.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            st.ScaleX = 1.0;
            st.ScaleY = 1.0;
            return;
        }

        SpringTo(el, "press", SpringPressRelease, st.ScaleX, 1.0, value =>
        {
            if (!IsTokenCurrent(el, PressTokenProperty, tok)) return;
            st.ScaleX = value;
            st.ScaleY = value;
        }, () =>
        {
            if (!IsTokenCurrent(el, PressTokenProperty, tok)) return;
            st.ScaleX = 1.0;
            st.ScaleY = 1.0;
        });
    }

    public static readonly DependencyProperty EnableSwitchMotionProperty =
        DependencyProperty.RegisterAttached(
            "EnableSwitchMotion",
            typeof(bool),
            typeof(TaoMotion),
            new PropertyMetadata(false, OnEnableSwitchMotionChanged));

    public static bool GetEnableSwitchMotion(DependencyObject obj) => (bool)obj.GetValue(EnableSwitchMotionProperty);
    public static void SetEnableSwitchMotion(DependencyObject obj, bool value) => obj.SetValue(EnableSwitchMotionProperty, value);

    private static readonly DependencyProperty SwitchTokenProperty =
        DependencyProperty.RegisterAttached("SwitchToken", typeof(int), typeof(TaoMotion), new PropertyMetadata(0));

    private static void OnEnableSwitchMotionChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ToggleButton tb) return;

        tb.Loaded -= OnSwitchLoaded;
        tb.Unloaded -= OnSwitchUnloaded;
        tb.IsVisibleChanged -= OnSwitchIsVisibleChanged;
        tb.Checked -= OnSwitchToggled;
        tb.Unchecked -= OnSwitchToggled;

        if (e.NewValue is true)
        {
            tb.Loaded += OnSwitchLoaded;
            tb.Unloaded += OnSwitchUnloaded;
            tb.IsVisibleChanged += OnSwitchIsVisibleChanged;
            tb.Checked += OnSwitchToggled;
            tb.Unchecked += OnSwitchToggled;
            if (tb.IsLoaded)
            {
                tb.ApplyTemplate();
                SyncSwitchThumb(tb, animate: false);
            }
        }
    }

    private static void OnSwitchLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton tb)
        {
            tb.ApplyTemplate();
            SyncSwitchThumb(tb, animate: false);
        }
    }

    private static void OnSwitchIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is ToggleButton tb && e.NewValue is true)
        {
            tb.ApplyTemplate();
            SyncSwitchThumb(tb, animate: false);
        }
    }

    private static void OnSwitchUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton tb)
            SyncSwitchThumb(tb, animate: false);
    }

    private static void OnSwitchToggled(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton tb) return;
        if (tb.IsVisible)
            tb.ApplyTemplate();
        SyncSwitchThumb(tb, animate: tb.IsLoaded && tb.IsVisible);
    }

    private static void SyncSwitchThumb(ToggleButton tb, bool animate)
    {
        if (tb.Template?.FindName("ThumbOffset", tb) is not TranslateTransform tx)
            return;

        double targetX = tb.IsChecked == true ? ToggleThumbTravelDip : 0.0;
        int tok = NextToken(tb, SwitchTokenProperty);
        if (!animate || !IsMotionEnabled)
        {
            TaoSpringDriver.SnapTarget(ChannelKey(tb, "switch"));
            tx.BeginAnimation(TranslateTransform.XProperty, null);
            tx.X = targetX;
            return;
        }

        tx.BeginAnimation(TranslateTransform.XProperty, null);
        SpringTo(tb, "switch", SpringToggleDetent, tx.X, targetX, value =>
        {
            if (!IsTokenCurrent(tb, SwitchTokenProperty, tok)) return;
            tx.X = value;
        }, () =>
        {
            if (!IsTokenCurrent(tb, SwitchTokenProperty, tok)) return;
            tx.BeginAnimation(TranslateTransform.XProperty, null);
            tx.X = targetX;
        });
    }
}
