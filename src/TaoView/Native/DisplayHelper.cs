using System.Runtime.InteropServices;
using System.Windows;
using TaoView.Models;

namespace TaoView.Native;

/// <summary>
/// Queries all active displays and their exact Per-Monitor DPI scaling via pure Win32 EnumDisplayMonitors + GetDpiForMonitor
/// (zero System.Windows.Forms dependency).
/// </summary>
public static class DisplayHelper
{
    private const int MDT_EFFECTIVE_DPI = 0;
    private const uint MONITORINFOF_PRIMARY = 0x00000001;

    private delegate bool MonitorEnumProc(nint hMonitor, nint hdcMonitor, ref RECT lprcMonitor, nint dwData);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(nint hdc, nint lprcClip, MonitorEnumProc lpfnEnum, nint dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(nint hMonitor, ref MONITORINFOEXW lpmi);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(nint hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEXW
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    public static IReadOnlyList<DisplayInfo> GetAllDisplays()
    {
        var list = new List<DisplayInfo>();
        try
        {
            EnumDisplayMonitors(0, 0, (nint hMonitor, nint _, ref RECT _, nint _) =>
            {
                var mi = new MONITORINFOEXW { cbSize = Marshal.SizeOf<MONITORINFOEXW>() };
                if (GetMonitorInfoW(hMonitor, ref mi))
                {
                    double scaleX = 1.0;
                    double scaleY = 1.0;
                    try
                    {
                        if (GetDpiForMonitor(hMonitor, MDT_EFFECTIVE_DPI, out uint dx, out uint dy) == 0 && dx > 0 && dy > 0)
                        {
                            scaleX = dx / 96.0;
                            scaleY = dy / 96.0;
                        }
                    }
                    catch { }

                    list.Add(new DisplayInfo
                    {
                        DeviceName = string.IsNullOrWhiteSpace(mi.szDevice) ? $"DISPLAY{list.Count + 1}" : mi.szDevice,
                        IsPrimary = (mi.dwFlags & MONITORINFOF_PRIMARY) != 0,
                        BoundsPx = new Rect(mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.Width, mi.rcMonitor.Height),
                        WorkAreaPx = new Rect(mi.rcWork.Left, mi.rcWork.Top, mi.rcWork.Width, mi.rcWork.Height),
                        DpiScaleX = scaleX,
                        DpiScaleY = scaleY
                    });
                }
                return true;
            }, 0);
        }
        catch { }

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
