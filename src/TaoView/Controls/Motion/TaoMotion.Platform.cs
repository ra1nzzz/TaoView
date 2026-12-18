using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;
using SystemColors = System.Windows.SystemColors;

namespace TaoView.Controls.Motion;

public static partial class TaoMotion
{
    public static void ClampWindowToWorkArea(Window window, Rect? workAreaOverride = null)
    {
        Rect wa = workAreaOverride ?? ResolveMonitorWorkAreaDip(window);
        if (wa.Width < 200 || wa.Height < 200) return;

        double maxW = Math.Max(320.0, wa.Width - 24.0);
        double maxH = Math.Max(260.0, wa.Height - 24.0);
        if (double.IsFinite(window.MinWidth) && window.MinWidth > maxW)
            window.MinWidth = maxW;
        if (double.IsFinite(window.MinHeight) && window.MinHeight > maxH)
            window.MinHeight = maxH;
        if (double.IsFinite(window.Width) && window.Width > maxW)
            window.Width = maxW;
        if (double.IsFinite(window.Height) && window.Height > maxH)
            window.Height = maxH;

        window.MaxWidth = Math.Min(window.MaxWidth, maxW);
        window.MaxHeight = Math.Min(window.MaxHeight, maxH);

        double actualW = window.ActualWidth > 1 ? window.ActualWidth : (double.IsFinite(window.Width) ? window.Width : maxW);
        double actualH = window.ActualHeight > 1 ? window.ActualHeight : (double.IsFinite(window.Height) ? window.Height : maxH);
        actualW = Math.Min(actualW, maxW);
        actualH = Math.Min(actualH, maxH);

        double minLeft = wa.Left + 8.0;
        double maxLeft = Math.Max(minLeft, wa.Right - actualW - 8.0);
        double minTop = wa.Top + 8.0;
        double maxTop = Math.Max(minTop, wa.Bottom - actualH - 8.0);
        double curLeft = double.IsFinite(window.Left) ? window.Left : wa.Left + (wa.Width - actualW) * 0.5;
        double curTop = double.IsFinite(window.Top) ? window.Top : wa.Top + (wa.Height - actualH) * 0.5;
        window.Left = Math.Clamp(curLeft, minLeft, maxLeft);
        window.Top = Math.Clamp(curTop, minTop, maxTop);
    }

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(nint hMonitor, ref MotionMonitorInfo lpmi);

    [StructLayout(LayoutKind.Sequential)]
    private struct MotionRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MotionMonitorInfo
    {
        public int cbSize;
        public MotionRect rcMonitor;
        public MotionRect rcWork;
        public uint dwFlags;
    }

    private static Rect ResolveMonitorWorkAreaDip(Window window)
    {
        try
        {
            nint hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == nint.Zero) return SystemParameters.WorkArea;
            nint hMon = MonitorFromWindow(hwnd, 2);
            var mi = new MotionMonitorInfo { cbSize = Marshal.SizeOf<MotionMonitorInfo>() };
            if (hMon == 0 || !GetMonitorInfoW(hMon, ref mi)) return SystemParameters.WorkArea;
            PresentationSource? src = PresentationSource.FromVisual(window);
            if (src?.CompositionTarget is null) return SystemParameters.WorkArea;
            System.Windows.Media.Matrix m = src.CompositionTarget.TransformFromDevice;
            Point tl = m.Transform(new Point(mi.rcWork.Left, mi.rcWork.Top));
            Point br = m.Transform(new Point(mi.rcWork.Right, mi.rcWork.Bottom));
            return new Rect(tl, br);
        }
        catch
        {
            return SystemParameters.WorkArea;
        }
    }

    public static string ToWeatherCityDisplayText(string? configValue)
    {
        if (string.IsNullOrWhiteSpace(configValue)) return string.Empty;
        string trimmed = configValue.Trim();
        return trimmed.Equals("auto", StringComparison.OrdinalIgnoreCase) ? string.Empty : trimmed;
    }

    public static string NormalizeWeatherCityForConfig(string? userInput)
    {
        string trimmed = (userInput ?? string.Empty).Trim();
        return trimmed.Length == 0 || trimmed.Equals("auto", StringComparison.OrdinalIgnoreCase) ? "auto" : trimmed;
    }

    private sealed class HighContrastState
    {
        public bool Applied;
        public object OriginalBackground = DependencyProperty.UnsetValue;
        public object OriginalBorderBrush = DependencyProperty.UnsetValue;
    }

    private static readonly DependencyProperty HighContrastStateProperty =
        DependencyProperty.RegisterAttached("HighContrastState", typeof(HighContrastState), typeof(TaoMotion), new PropertyMetadata(null));

    public static void ApplyHighContrastFallback(Border surface)
    {
        if (surface.GetValue(HighContrastStateProperty) is not HighContrastState st)
        {
            st = new HighContrastState();
            surface.SetValue(HighContrastStateProperty, st);
            lock (HighContrastLock)
            {
                for (int i = HighContrastSurfaces.Count - 1; i >= 0; i--)
                {
                    if (!HighContrastSurfaces[i].TryGetTarget(out _))
                        HighContrastSurfaces.RemoveAt(i);
                }
                HighContrastSurfaces.Add(new WeakReference<Border>(surface));
            }
        }
        SyncHighContrastSurface(surface, st);
    }

    private static void SyncHighContrastSurface(Border surface, HighContrastState st)
    {
        if (IsHighContrastActive)
        {
            if (!st.Applied)
            {
                st.OriginalBackground = surface.ReadLocalValue(Border.BackgroundProperty);
                st.OriginalBorderBrush = surface.ReadLocalValue(Border.BorderBrushProperty);
                st.Applied = true;
            }

            Color winColor = HighContrastWindowColorOverrideForTests ?? SystemColors.WindowColor;
            double luminance = (0.299 * winColor.R + 0.587 * winColor.G + 0.114 * winColor.B) / 255.0;
            if (luminance < 0.5)
            {
                surface.Background = SystemColors.WindowBrush;
                surface.BorderBrush = SystemColors.WindowFrameBrush;
            }
            else
            {
                surface.Background = HighContrastDarkBgBrush;
                surface.BorderBrush = SystemColors.WindowTextBrush;
            }
            return;
        }

        if (!st.Applied) return;
        st.Applied = false;
        RestoreLocalProperty(surface, Border.BackgroundProperty, st.OriginalBackground);
        RestoreLocalProperty(surface, Border.BorderBrushProperty, st.OriginalBorderBrush);
        st.OriginalBackground = DependencyProperty.UnsetValue;
        st.OriginalBorderBrush = DependencyProperty.UnsetValue;
    }

    private static void RefreshAllHighContrastSurfaces()
    {
        List<Border> alive = new();
        lock (HighContrastLock)
        {
            for (int i = HighContrastSurfaces.Count - 1; i >= 0; i--)
            {
                if (HighContrastSurfaces[i].TryGetTarget(out Border? surface))
                    alive.Add(surface);
                else
                    HighContrastSurfaces.RemoveAt(i);
            }
        }

        foreach (Border surface in alive)
        {
            void Apply()
            {
                if (surface.GetValue(HighContrastStateProperty) is HighContrastState st)
                    SyncHighContrastSurface(surface, st);
            }

            if (surface.Dispatcher.CheckAccess())
                Apply();
            else
                surface.Dispatcher.BeginInvoke(Apply);
        }
    }
}
