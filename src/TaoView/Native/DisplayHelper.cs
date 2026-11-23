using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Forms;
using TaoView.Models;

namespace TaoView.Native;

/// <summary>
/// Queries all active displays and their exact Per-Monitor DPI scaling (supports seamless 1080p <-> GameViewer 4K switching).
/// </summary>
public static class DisplayHelper
{
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int MDT_EFFECTIVE_DPI = 0;

    [DllImport("user32.dll")]
    private static extern nint MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(nint hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    public static IReadOnlyList<DisplayInfo> GetAllDisplays()
    {
        var list = new List<DisplayInfo>();
        foreach (var screen in Screen.AllScreens)
        {
            var center = new POINT
            {
                X = screen.Bounds.Left + screen.Bounds.Width / 2,
                Y = screen.Bounds.Top + screen.Bounds.Height / 2
            };

            double scaleX = 1.0;
            double scaleY = 1.0;
            try
            {
                nint hmon = MonitorFromPoint(center, MONITOR_DEFAULTTONEAREST);
                if (hmon != 0 && GetDpiForMonitor(hmon, MDT_EFFECTIVE_DPI, out uint dx, out uint dy) == 0 && dx > 0 && dy > 0)
                {
                    scaleX = dx / 96.0;
                    scaleY = dy / 96.0;
                }
            }
            catch
            {
                // Default 96 DPI
            }

            list.Add(new DisplayInfo
            {
                DeviceName = screen.DeviceName,
                IsPrimary = screen.Primary,
                BoundsPx = new Rect(screen.Bounds.X, screen.Bounds.Y, screen.Bounds.Width, screen.Bounds.Height),
                WorkAreaPx = new Rect(screen.WorkingArea.X, screen.WorkingArea.Y, screen.WorkingArea.Width, screen.WorkingArea.Height),
                DpiScaleX = scaleX,
                DpiScaleY = scaleY
            });
        }

        if (list.Count == 0)
        {
            list.Add(new DisplayInfo
            {
                DeviceName = "PRIMARY",
                IsPrimary = true,
                BoundsPx = new Rect(0, 0, 1920, 1080),
                WorkAreaPx = new Rect(0, 0, 1920, 1040),
                DpiScaleX = 1.0,
                DpiScaleY = 1.0
            });
        }

        return list;
    }

    public static DisplayInfo GetPrimaryDisplay()
    {
        var all = GetAllDisplays();
        return all.FirstOrDefault(d => d.IsPrimary) ?? all[0];
    }
}
