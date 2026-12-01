using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using TaoView.Models;

namespace TaoView.Native;

/// <summary>
/// Zero-injection Windows 11 Build 26200 Start Menu &amp; System Tray Bridge.
/// - Fully supports Shell_TrayWnd SW_HIDE (native taskbar completely invisible!).
/// - Floating Start Menu: detects BOTH SearchHost.exe (Win11 25H2 Build 26200) AND StartMenuExperienceHost.exe
///   uncloaked CoreWindow, keeps Shell_TrayWnd hidden, and floats Start Menu cleanly 12 DIP above TaoView Dock.
/// - Floating System Tray: uses alpha=0 silent Shell_TrayWnd sampling (coordinated with TaskbarHelper guard!)
///   so TopLevelWindowForOverflowXamlIsland reliably spawns &amp; enumerates all ~13+ background tray icons with
///   0% taskbar flash, crops live 40x40 icons via PrintWindow, enriches missing/unnamed icons via running process
///   + NotifyIconSettings lookup, forwards left/right clicks, and anchors native overflow flyout above Dock.
/// </summary>
public sealed class TrayBridge : ITrayBridge
{
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint LWA_ALPHA = 0x00000002;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const byte VK_LWIN = 0x5B;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    private readonly IIconExtractor _iconExtractor;
    private readonly ITaskbarHelper _taskbar;
    private readonly Func<DisplayInfo> _primaryDisplayProvider;
    private readonly Func<int> _dockBottomMarginProvider;
    private readonly object _opLock = new();
    private List<CachedTrayMeta> _lastMeta = new();
    private ulong _lastVisualHash;
    private long _savedTrayExStyle;
    private bool _trayHeldInvisibleForOverflow;

    private sealed class CachedTrayMeta
    {
        public required string Id { get; init; }
        public required string RawName { get; init; }
        public required int OrderIndex { get; init; }
        public required bool IsPromoted { get; init; }
        public string ExecutablePath { get; init; } = string.Empty;
        public Rect BoundsPx { get; init; }
    }

    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowW(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(nint hWndParent, EnumWindowsProc lpEnumFunc, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(nint hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, uint dwAttribute, out int pvAttribute, int cbAttribute);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint GetWindowLongPtrW(nint hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetWindowLongPtrW(nint hWnd, int nIndex, nint dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetLayeredWindowAttributes(nint hwnd, uint crKey, byte bAlpha, uint dwFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PrintWindow(nint hwnd, nint hdcBlt, uint nFlags);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int X, int Y);

    [DllImport("user32.dll")]
    private static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, nuint dwExtraInfo);

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, nuint dwExtraInfo);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint hObject);

    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleDC(nint hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(nint hdc);

    [DllImport("gdi32.dll")]
    private static extern nint SelectObject(nint hdc, nint hObject);

    [DllImport("gdi32.dll")]
    private static extern nint CreateDIBSection(nint hdc, ref TRAY_BITMAPINFO pbmi, uint usage, out nint ppvBits, nint hSection, uint offset);

    [StructLayout(LayoutKind.Sequential)]
    private struct TRAY_BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TRAY_BITMAPINFO
    {
        public TRAY_BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    private sealed record CapturedDib(int Width, int Height, byte[] Pixels);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(nint hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint hObject);

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(ref Guid rfid, uint dwFlags, nint hToken, out nint ppszPath);

    [DllImport("ole32.dll")]
    private static extern void CoTaskMemFree(nint pv);

    public TrayBridge(
        IIconExtractor iconExtractor,
        ITaskbarHelper taskbar,
        Func<DisplayInfo> primaryDisplayProvider,
        Func<int> dockBottomMarginProvider)
    {
        _iconExtractor = iconExtractor;
        _taskbar = taskbar;
        _primaryDisplayProvider = primaryDisplayProvider;
        _dockBottomMarginProvider = dockBottomMarginProvider;
    }

    public bool IsStartMenuWindow(nint hwnd)
    {
        if (hwnd == 0 || !IsWindow(hwnd) || !IsWindowVisible(hwnd)) return false;

        // Ignore DWM-cloaked pre-warmed Start/Search hosts
        if (DwmGetWindowAttribute(hwnd, Win32Constants.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
            return false;

        var cls = new StringBuilder(64);
        if (GetClassNameW(hwnd, cls, cls.Capacity) <= 0) return false;
        if (!cls.ToString().Equals("Windows.UI.Core.CoreWindow", StringComparison.Ordinal)) return false;

        GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0) return false;

        string procName = string.Empty;
        try
        {
            using var p = Process.GetProcessById((int)pid);
            procName = p.ProcessName;
        }
        catch { }

        if (string.IsNullOrEmpty(procName))
        {
            string exe = GetProcessExePath(pid);
            procName = Path.GetFileNameWithoutExtension(exe);
        }

        // Win11 25H2 Build 26200 hosts Start Menu in SearchHost.exe; earlier Win11 builds use StartMenuExperienceHost.exe
        bool isHost = procName.Equals("SearchHost", StringComparison.OrdinalIgnoreCase) ||
                      procName.Equals("StartMenuExperienceHost", StringComparison.OrdinalIgnoreCase);
        if (!isHost) return false;

        return GetWindowRect(hwnd, out RECT rc) && rc.Width >= 200 && rc.Height >= 200;
    }

    public void PositionStartMenuAboveDock(nint startHwnd, DisplayInfo primaryDisplay, int dockBottomMarginDip)
    {
        _taskbar.EnsureHiddenIfEnabled();
        if (!IsStartMenuWindow(startHwnd)) return;
        if (!GetWindowRect(startHwnd, out RECT rc)) return;

        int w = rc.Width;
        int h = rc.Height;

        // Float Start Menu cleanly 12 DIP directly above the 72 DIP TaoView Dock pill (Y=1002 on 1080p -> bottom=990)
        int dockClearancePx = (int)Math.Round((72 + Math.Max(4, dockBottomMarginDip) + 12) * primaryDisplay.DpiScaleY);
        int topSafePx = (int)Math.Round(primaryDisplay.BoundsPx.Top + 36 * primaryDisplay.DpiScaleY);
        int leftMinPx = (int)Math.Round(primaryDisplay.BoundsPx.Left + 12 * primaryDisplay.DpiScaleX);
        int rightMaxPx = Math.Max(leftMinPx, (int)Math.Round(primaryDisplay.BoundsPx.Right - w - 12 * primaryDisplay.DpiScaleX));

        int targetX = Math.Clamp(
            (int)Math.Round(primaryDisplay.BoundsPx.Left + (primaryDisplay.BoundsPx.Width - w) / 2.0),
            leftMinPx,
            rightMaxPx);

        int desiredY = (int)Math.Round(primaryDisplay.BoundsPx.Bottom) - dockClearancePx - h;
        int targetY = Math.Max(topSafePx, desiredY);

        if (Math.Abs(rc.Left - targetX) > 2 || Math.Abs(rc.Top - targetY) > 2)
        {
            // CRITICAL: SearchHost CoreWindow lives in Win11's protected Immersive Shell Z-band.
            // Must pass hWndInsertAfter=0 with SWP_NOZORDER so Win32k allows moving it to Y=100 (bottom=990)!
            SetWindowPos(startHwnd, 0, targetX, targetY, 0, 0,
                SWP_NOZORDER | SWP_NOSIZE | SWP_NOACTIVATE);
        }
        _taskbar.EnsureHiddenIfEnabled();
    }

    public void ToggleStartMenu()
    {
        keybd_event(VK_LWIN, 0, 0, 0);
        keybd_event(VK_LWIN, 0, KEYEVENTF_KEYUP, 0);

        Task.Run(() =>
        {
            int[] delays = { 30, 70, 140, 240, 380 };
            foreach (int ms in delays)
            {
                Thread.Sleep(ms);
                _taskbar.EnsureHiddenIfEnabled();
                nint startHwnd = FindVisibleStartMenuWindow();
                if (startHwnd != 0)
                {
                    PositionStartMenuAboveDock(startHwnd, _primaryDisplayProvider(), _dockBottomMarginProvider());
                }
            }
        });
    }

    public IReadOnlyList<SystemTrayItem> EnumerateTrayItems(bool includeOverflow, DisplayInfo primaryDisplay)
    {
        lock (_opLock)
        {
            var items = new List<SystemTrayItem>(24);
            var metas = new List<CachedTrayMeta>(24);
            var regLookup = LoadNotifyIconRegistryLookup();
            var runningProcs = SnapshotRunningProcesses();
            var unnamedFallbacks = BuildRunningUnnamedTrayFallbackQueue(regLookup, runningProcs);
            int unnamedCursor = 0;

            nint bridge = FindTaskbarBridge();
            if (bridge == 0) return items;

            // 1. Promoted NotifyItemIcons on Shell_TrayWnd (always readable even while SW_HIDE)
            try
            {
                var root = AutomationElement.FromHandle(bridge);
                var promotedEls = FindAllDescendants(root, e =>
                    string.Equals(e.Current.AutomationId, "NotifyItemIcon", StringComparison.OrdinalIgnoreCase), 6);

                for (int i = 0; i < promotedEls.Count; i++)
                {
                    var el = promotedEls[i];
                    string rawName = SafeGet(() => el.Current.Name) ?? string.Empty;
                    var br = SafeGet(() => el.Current.BoundingRectangle);
                    var resolved = ResolveDisplayAndExe(rawName, regLookup, runningProcs, unnamedFallbacks, ref unnamedCursor);
                    ImageSource? icon = !string.IsNullOrEmpty(resolved.ExePath)
                        ? _iconExtractor.ExtractIcon(resolved.ExePath, 64)
                        : null;

                    string id = $"promoted:{i}:{rawName}";
                    metas.Add(new CachedTrayMeta
                    {
                        Id = id,
                        RawName = rawName,
                        OrderIndex = i,
                        IsPromoted = true,
                        ExecutablePath = resolved.ExePath,
                        BoundsPx = br
                    });
                    items.Add(new SystemTrayItem
                    {
                        Id = id,
                        Tooltip = string.IsNullOrWhiteSpace(rawName) ? resolved.DisplayName : rawName,
                        DisplayName = resolved.DisplayName,
                        ProcessName = resolved.ProcessName,
                        ExecutablePath = resolved.ExePath,
                        ProcessId = resolved.ProcessId,
                        IsPromoted = true,
                        Icon = icon,
                        SourceRectPx = br
                    });
                }
            }
            catch { }

            // 2. Overflow NotifyItemIcons from TopLevelWindowForOverflowXamlIsland (with alpha=0 invisible taskbar sampling!)
            int overflowFoundCount = 0;
            if (includeOverflow)
            {
                nint existingOvf = FindWindowW("TopLevelWindowForOverflowXamlIsland", null);
                bool wasVisible = existingOvf != 0 && IsWindowVisible(existingOvf);
                bool openedByUs = false;

                try
                {
                    if (!wasVisible)
                    {
                        existingOvf = OpenOverflowSilently(bridge);
                        openedByUs = existingOvf != 0 && IsWindowVisible(existingOvf);
                    }

                    if (existingOvf != 0 && IsWindowVisible(existingOvf))
                    {
                        GetWindowRect(existingOvf, out RECT ovfRect);
                        CapturedDib? ovfCapture = CaptureHwndBitmap(existingOvf, ovfRect.Width, ovfRect.Height);

                        nint ovfBridge = FindChildBridge(existingOvf);
                        var ovfRoot = AutomationElement.FromHandle(ovfBridge != 0 ? ovfBridge : existingOvf);
                        var ovfEls = FindAllDescendants(ovfRoot, e =>
                            string.Equals(e.Current.AutomationId, "NotifyItemIcon", StringComparison.OrdinalIgnoreCase), 7);

                        ulong hash = 14695981039346656037UL;
                        for (int i = 0; i < ovfEls.Count; i++)
                        {
                            var el = ovfEls[i];
                            string rawName = SafeGet(() => el.Current.Name) ?? string.Empty;
                            var br = SafeGet(() => el.Current.BoundingRectangle);

                            var resolved = ResolveDisplayAndExe(rawName, regLookup, runningProcs, unnamedFallbacks, ref unnamedCursor);
                            ImageSource? icon = null;

                            if (ovfCapture is not null && br.Width >= 16 && br.Height >= 16)
                            {
                                int relX = (int)Math.Round(br.X - ovfRect.Left);
                                int relY = (int)Math.Round(br.Y - ovfRect.Top);
                                int cw = (int)Math.Round(br.Width);
                                int ch = (int)Math.Round(br.Height);
                                icon = CropAndKeyTrayTile(ovfCapture, relX, relY, cw, ch, ref hash);
                            }

                            icon ??= !string.IsNullOrEmpty(resolved.ExePath)
                                ? _iconExtractor.ExtractIcon(resolved.ExePath, 64)
                                : null;

                            string id = $"overflow:{i}:{rawName}";
                            metas.Add(new CachedTrayMeta
                            {
                                Id = id,
                                RawName = rawName,
                                OrderIndex = i,
                                IsPromoted = false,
                                ExecutablePath = resolved.ExePath,
                                BoundsPx = br
                            });
                            items.Add(new SystemTrayItem
                            {
                                Id = id,
                                Tooltip = string.IsNullOrWhiteSpace(rawName) ? resolved.DisplayName : rawName,
                                DisplayName = resolved.DisplayName,
                                ProcessName = resolved.ProcessName,
                                ExecutablePath = resolved.ExePath,
                                ProcessId = resolved.ProcessId,
                                IsPromoted = false,
                                Icon = icon,
                                SourceRectPx = br
                            });
                            overflowFoundCount++;
                        }

                        _lastVisualHash = hash;
                    }
                }
                catch { }
                finally
                {
                    if (openedByUs)
                    {
                        CloseOverflowSilently(bridge);
                    }
                    _taskbar.EnsureHiddenIfEnabled();
                }
            }

            // 3. Safety net: if Explorer overflow still returned 0 items (e.g. Shell busy), merge running NotifyIconSettings apps
            if (includeOverflow && overflowFoundCount == 0)
            {
                var seenExe = new HashSet<string>(items.Select(x => x.ExecutablePath).Where(p => !string.IsNullOrEmpty(p)),
                    StringComparer.OrdinalIgnoreCase);

                int idx = 0;
                foreach (var entry in regLookup)
                {
                    if (string.IsNullOrWhiteSpace(entry.ExePath) || !File.Exists(entry.ExePath)) continue;
                    if (seenExe.Contains(entry.ExePath)) continue;
                    if (!runningProcs.TryGetValue(entry.ProcessName, out var procInfo)) continue;
                    if (entry.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase) ||
                        entry.ProcessName.Equals("rundll32", StringComparison.OrdinalIgnoreCase)) continue;

                    seenExe.Add(entry.ExePath);
                    string label = !string.IsNullOrWhiteSpace(entry.Tooltip) ? entry.Tooltip : entry.ProcessName;
                    string id = $"reg:{idx++}:{entry.ProcessName}";
                    metas.Add(new CachedTrayMeta
                    {
                        Id = id,
                        RawName = label,
                        OrderIndex = idx,
                        IsPromoted = false,
                        ExecutablePath = entry.ExePath
                    });
                    items.Add(new SystemTrayItem
                    {
                        Id = id,
                        Tooltip = label,
                        DisplayName = label,
                        ProcessName = entry.ProcessName,
                        ExecutablePath = entry.ExePath,
                        ProcessId = procInfo.Pid,
                        IsPromoted = false,
                        Icon = _iconExtractor.ExtractIcon(entry.ExePath, 64)
                    });
                }
            }

            _lastMeta = metas;
            return items;
        }
    }

    public bool LeftClickTrayItem(string itemId, DisplayInfo primaryDisplay)
    {
        lock (_opLock)
        {
            var meta = _lastMeta.FirstOrDefault(m => m.Id == itemId);
            if (meta is null) return false;

            // Registry-fallback items launch/focus their executable directly
            if (meta.Id.StartsWith("reg:", StringComparison.Ordinal) && !string.IsNullOrEmpty(meta.ExecutablePath))
            {
                try { Process.Start(new ProcessStartInfo(meta.ExecutablePath) { UseShellExecute = true }); return true; }
                catch { return false; }
            }

            nint bridge = FindTaskbarBridge();
            if (bridge == 0) return false;

            try
            {
                if (meta.IsPromoted)
                {
                    var el = FindMatchingNotifyItem(bridge, meta.RawName, meta.OrderIndex);
                    bool ok = TryInvokeElement(el);
                    _taskbar.EnsureHiddenIfEnabled();
                    return ok;
                }

                nint ovf = FindWindowW("TopLevelWindowForOverflowXamlIsland", null);
                if (ovf == 0 || !IsWindowVisible(ovf))
                {
                    ovf = OpenOverflowSilently(bridge);
                }

                if (ovf == 0 || !IsWindowVisible(ovf)) return false;

                nint ovfBridge = FindChildBridge(ovf);
                var targetEl = FindMatchingNotifyItem(ovfBridge != 0 ? ovfBridge : ovf, meta.RawName, meta.OrderIndex);
                bool invoked = TryInvokeElement(targetEl);
                _taskbar.EnsureHiddenIfEnabled();
                return invoked;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Finds and invokes a real Windows 11 UIA NotifyItemIcon (promoted first, then silent alpha=0 overflow)
    /// matching the target app so tray-resident apps (Weixin/WeChat/QQ/Feishu/Clash/etc.) wake cleanly via their
    /// native tray click handler instead of spawning a new login/duplicate window.
    /// Never uses synthetic reg: fallback items or Process.Start.
    /// </summary>
    public bool TryActivateTrayIconForApp(Func<SystemTrayItem, bool> matcher, DisplayInfo primaryDisplay)
    {
        if (matcher is null) return false;
        lock (_opLock)
        {
            nint bridge = FindTaskbarBridge();
            if (bridge == 0) return false;

            var regLookup = LoadNotifyIconRegistryLookup();
            var runningProcs = SnapshotRunningProcesses();
            var unnamedFallbacks = BuildRunningUnnamedTrayFallbackQueue(regLookup, runningProcs);
            int unnamedCursor = 0;

            // 1. Check promoted NotifyItemIcons first (zero overflow open needed!)
            try
            {
                var root = AutomationElement.FromHandle(bridge);
                var promotedEls = FindAllDescendants(root, e =>
                    string.Equals(e.Current.AutomationId, "NotifyItemIcon", StringComparison.OrdinalIgnoreCase), 6);

                for (int i = 0; i < promotedEls.Count; i++)
                {
                    var el = promotedEls[i];
                    string rawName = SafeGet(() => el.Current.Name) ?? string.Empty;
                    var resolved = ResolveDisplayAndExe(rawName, regLookup, runningProcs, unnamedFallbacks, ref unnamedCursor);
                    var probe = new SystemTrayItem
                    {
                        Id = $"promoted:{i}:{rawName}",
                        Tooltip = string.IsNullOrWhiteSpace(rawName) ? resolved.DisplayName : rawName,
                        DisplayName = resolved.DisplayName,
                        ProcessName = resolved.ProcessName,
                        ExecutablePath = resolved.ExePath,
                        ProcessId = resolved.ProcessId,
                        IsPromoted = true
                    };
                    if (matcher(probe))
                    {
                        bool invoked = TryInvokeElement(el);
                        _taskbar.EnsureHiddenIfEnabled();
                        if (invoked) return true;
                    }
                }
            }
            catch { }

            // 2. Check overflow NotifyItemIcons silently (alpha=0 taskbar hold -> 0% taskbar flash)
            nint existingOvf = FindWindowW("TopLevelWindowForOverflowXamlIsland", null);
            bool wasVisible = existingOvf != 0 && IsWindowVisible(existingOvf);
            bool openedByUs = false;
            try
            {
                if (!wasVisible)
                {
                    existingOvf = OpenOverflowSilently(bridge);
                    openedByUs = existingOvf != 0 && IsWindowVisible(existingOvf);
                }

                if (existingOvf != 0 && IsWindowVisible(existingOvf))
                {
                    nint ovfBridge = FindChildBridge(existingOvf);
                    var ovfRoot = AutomationElement.FromHandle(ovfBridge != 0 ? ovfBridge : existingOvf);
                    var ovfEls = FindAllDescendants(ovfRoot, e =>
                        string.Equals(e.Current.AutomationId, "NotifyItemIcon", StringComparison.OrdinalIgnoreCase), 7);

                    for (int i = 0; i < ovfEls.Count; i++)
                    {
                        var el = ovfEls[i];
                        string rawName = SafeGet(() => el.Current.Name) ?? string.Empty;
                        var resolved = ResolveDisplayAndExe(rawName, regLookup, runningProcs, unnamedFallbacks, ref unnamedCursor);
                        var probe = new SystemTrayItem
                        {
                            Id = $"overflow:{i}:{rawName}",
                            Tooltip = string.IsNullOrWhiteSpace(rawName) ? resolved.DisplayName : rawName,
                            DisplayName = resolved.DisplayName,
                            ProcessName = resolved.ProcessName,
                            ExecutablePath = resolved.ExePath,
                            ProcessId = resolved.ProcessId,
                            IsPromoted = false
                        };
                        if (matcher(probe))
                        {
                            bool invoked = TryInvokeElement(el);
                            if (invoked) return true;
                        }
                    }
                }
            }
            catch { }
            finally
            {
                if (openedByUs)
                {
                    CloseOverflowSilently(bridge);
                }
                _taskbar.EnsureHiddenIfEnabled();
            }

            return false;
        }
    }

    public bool RightClickTrayItem(string itemId, System.Windows.Point screenDip, DisplayInfo primaryDisplay)
    {
        lock (_opLock)
        {
            var meta = _lastMeta.FirstOrDefault(m => m.Id == itemId);
            if (meta is null) return false;

            nint bridge = FindTaskbarBridge();
            if (bridge == 0) return false;

            try
            {
                int desiredX = (int)Math.Round(screenDip.X * primaryDisplay.DpiScaleX);
                int desiredY = (int)Math.Round(screenDip.Y * primaryDisplay.DpiScaleY);

                if (meta.IsPromoted)
                {
                    var el = FindMatchingNotifyItem(bridge, meta.RawName, meta.OrderIndex);
                    if (el is null) return false;
                    var br = SafeGet(() => el.Current.BoundingRectangle);
                    if (br.Width <= 0 || br.Height <= 0) return false;
                    SendNativeRightClick((int)(br.X + br.Width / 2), (int)(br.Y + br.Height / 2));
                    _taskbar.EnsureHiddenIfEnabled();
                    return true;
                }

                nint ovf = FindWindowW("TopLevelWindowForOverflowXamlIsland", null);
                if (ovf == 0 || !IsWindowVisible(ovf))
                {
                    ovf = OpenOverflowSilently(bridge);
                }

                if (ovf == 0 || !IsWindowVisible(ovf)) return false;

                nint ovfBridge = FindChildBridge(ovf);
                var targetEl = FindMatchingNotifyItem(ovfBridge != 0 ? ovfBridge : ovf, meta.RawName, meta.OrderIndex);
                if (targetEl is null) return false;

                var itemRect = SafeGet(() => targetEl.Current.BoundingRectangle);
                GetWindowRect(ovf, out RECT ovfRect);

                int relCx = (int)Math.Round((itemRect.X - ovfRect.Left) + itemRect.Width / 2.0);
                int relCy = (int)Math.Round((itemRect.Y - ovfRect.Top) + itemRect.Height / 2.0);
                int newOvfX = Math.Clamp(desiredX - relCx, (int)primaryDisplay.BoundsPx.Left + 8,
                    Math.Max((int)primaryDisplay.BoundsPx.Left + 8, (int)primaryDisplay.BoundsPx.Right - ovfRect.Width - 8));
                int newOvfY = Math.Clamp(desiredY - relCy, (int)primaryDisplay.BoundsPx.Top + 40,
                    Math.Max((int)primaryDisplay.BoundsPx.Top + 40, (int)primaryDisplay.BoundsPx.Bottom - ovfRect.Height - 12));

                SetWindowPos(ovf, Win32Constants.HWND_TOPMOST, newOvfX, newOvfY, 0, 0, SWP_NOSIZE | SWP_SHOWWINDOW);
                _taskbar.EnsureHiddenIfEnabled();
                Thread.Sleep(55);

                int clickX = newOvfX + relCx;
                int clickY = newOvfY + relCy;
                SendNativeRightClick(clickX, clickY);
                _taskbar.EnsureHiddenIfEnabled();
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    public bool IsNativeOverflowVisible()
    {
        nint ovf = FindWindowW("TopLevelWindowForOverflowXamlIsland", null);
        return ovf != 0 && IsWindowVisible(ovf);
    }

    public bool ToggleNativeOverflowFlyout(Rect anchorButtonScreenDip, DisplayInfo primaryDisplay)
    {
        lock (_opLock)
        {
            nint bridge = FindTaskbarBridge();
            if (bridge == 0) return false;

            try
            {
                nint ovf = FindWindowW("TopLevelWindowForOverflowXamlIsland", null);
                if (ovf != 0 && IsWindowVisible(ovf))
                {
                    CloseOverflowAndRestoreTaskbar(bridge);
                    return true;
                }

                ovf = OpenOverflowHoldingTaskbarInvisible(bridge);
                if (ovf == 0 || !IsWindowVisible(ovf))
                {
                    ReleaseInvisibleTaskbarHold();
                    return false;
                }

                GetWindowRect(ovf, out RECT r);
                int w = Math.Max(160, r.Width);
                int h = Math.Max(80, r.Height);

                // Center horizontally above the Dock Tray button (clamped cleanly within screen margins)
                double anchorCenterXPx = (anchorButtonScreenDip.Left + anchorButtonScreenDip.Right) * 0.5 * primaryDisplay.DpiScaleX;
                int anchorTopPx = (int)Math.Round(anchorButtonScreenDip.Top * primaryDisplay.DpiScaleY);

                int minX = (int)Math.Round(primaryDisplay.BoundsPx.Left + 12 * primaryDisplay.DpiScaleX);
                int maxX = Math.Max(minX, (int)Math.Round(primaryDisplay.BoundsPx.Right - w - 12 * primaryDisplay.DpiScaleX));
                int x = Math.Clamp((int)Math.Round(anchorCenterXPx - w * 0.5), minX, maxX);

                int minY = (int)Math.Round(primaryDisplay.BoundsPx.Top + 40 * primaryDisplay.DpiScaleY);
                int maxY = Math.Max(minY, (int)Math.Round(primaryDisplay.BoundsPx.Bottom - h - 12 * primaryDisplay.DpiScaleY));
                int y = Math.Clamp(anchorTopPx - h - (int)Math.Round(10 * primaryDisplay.DpiScaleY), minY, maxY);

                // Use SWP_NOZORDER (proven on Build 26200 XAML/Shell bands) so Win32k always honors repositioning!
                SetWindowPos(ovf, 0, x, y, 0, 0, SWP_NOZORDER | SWP_NOSIZE | SWP_NOACTIVATE);

                nint capturedOvf = ovf;
                Task.Run(() =>
                {
                    int[] pulses = { 35, 80, 140 };
                    foreach (int ms in pulses)
                    {
                        Thread.Sleep(ms);
                        if (!IsWindowVisible(capturedOvf)) break;
                        SetWindowPos(capturedOvf, 0, x, y, 0, 0, SWP_NOZORDER | SWP_NOSIZE | SWP_NOACTIVATE);
                    }

                    // Keep watching until the native overflow flyout closes, then immediately restore Shell_TrayWnd to SW_HIDE
                    while (IsWindowVisible(capturedOvf))
                    {
                        Thread.Sleep(100);
                    }
                    ReleaseInvisibleTaskbarHold();
                });

                return true;
            }
            catch
            {
                ReleaseInvisibleTaskbarHold();
                return false;
            }
        }
    }

    public ulong ComputeTrayVisualHash()
    {
        try
        {
            nint bridge = FindTaskbarBridge();
            if (bridge == 0) return _lastVisualHash;
            var root = AutomationElement.FromHandle(bridge);
            var promoted = FindAllDescendants(root, e =>
                string.Equals(e.Current.AutomationId, "NotifyItemIcon", StringComparison.OrdinalIgnoreCase), 6);

            ulong hash = 14695981039346656037UL;
            foreach (var el in promoted)
            {
                string n = SafeGet(() => el.Current.Name) ?? string.Empty;
                foreach (char ch in n)
                {
                    hash ^= ch;
                    hash *= 1099511628211UL;
                }
            }
            return hash;
        }
        catch
        {
            return _lastVisualHash;
        }
    }

    // ==================== INTERNAL HELPERS ====================

    /// <summary>
    /// Opens TopLevelWindowForOverflowXamlIsland while holding Shell_TrayWnd visually 100% invisible
    /// (WS_EX_LAYERED | WS_EX_TRANSPARENT, alpha=0) so Explorer keeps the native overflow flyout alive
    /// and fully interactive (left-click, right-click, tooltips, drag) without ever showing the native taskbar.
    /// </summary>
    private nint OpenOverflowHoldingTaskbarInvisible(nint taskbarBridge)
    {
        nint tray = FindWindowW("Shell_TrayWnd", null);
        if (tray == 0) return 0;

        bool wasHidden = !IsWindowVisible(tray);
        if (wasHidden && !_trayHeldInvisibleForOverflow)
        {
            _savedTrayExStyle = GetWindowLongPtrW(tray, Win32Constants.GWL_EXSTYLE).ToInt64();
            _taskbar.SetSilentSamplingGuard(true);
            SetWindowLongPtrW(tray, Win32Constants.GWL_EXSTYLE,
                new nint(_savedTrayExStyle | Win32Constants.WS_EX_LAYERED | Win32Constants.WS_EX_TRANSPARENT));
            SetLayeredWindowAttributes(tray, 0, 0, LWA_ALPHA);
            ShowWindow(tray, Win32Constants.SW_SHOWNOACTIVATE);
            _trayHeldInvisibleForOverflow = true;
            Thread.Sleep(35);
        }

        nint freshBridge = FindChildBridge(tray);
        InvokeChevron(freshBridge != 0 ? freshBridge : taskbarBridge);
        return WaitForOverflowVisible(320);
    }

    private void CloseOverflowAndRestoreTaskbar(nint taskbarBridge)
    {
        nint ovf = FindWindowW("TopLevelWindowForOverflowXamlIsland", null);
        if (ovf != 0 && IsWindowVisible(ovf))
        {
            InvokeChevron(taskbarBridge);
            Thread.Sleep(35);
            if (IsWindowVisible(ovf))
            {
                ShowWindow(ovf, Win32Constants.SW_HIDE);
            }
        }
        ReleaseInvisibleTaskbarHold();
    }

    private void ReleaseInvisibleTaskbarHold()
    {
        lock (_opLock)
        {
            if (!_trayHeldInvisibleForOverflow)
            {
                _taskbar.EnsureHiddenIfEnabled();
                return;
            }

            _trayHeldInvisibleForOverflow = false;
            nint tray = FindWindowW("Shell_TrayWnd", null);
            if (tray != 0)
            {
                ShowWindow(tray, Win32Constants.SW_HIDE);
                SetLayeredWindowAttributes(tray, 0, 255, LWA_ALPHA);
                SetWindowLongPtrW(tray, Win32Constants.GWL_EXSTYLE, new nint(_savedTrayExStyle));
            }
            _taskbar.SetSilentSamplingGuard(false);
        }
    }

    /// <summary>
    /// Opens TopLevelWindowForOverflowXamlIsland cleanly while Shell_TrayWnd is SW_HIDE.
    /// Temporarily pauses TaskbarHelper's re-hide guard and applies WS_EX_LAYERED alpha=0 (100% invisible!)
    /// to Shell_TrayWnd so Explorer spawns the overflow XAML island with ZERO visible taskbar flash!
    /// </summary>
    private nint OpenOverflowSilently(nint taskbarBridge)
    {
        nint tray = FindWindowW("Shell_TrayWnd", null);
        if (tray == 0) return 0;

        bool wasHidden = !IsWindowVisible(tray);
        if (!wasHidden)
        {
            InvokeChevron(taskbarBridge);
            return WaitForOverflowVisible(260);
        }

        long origEx = GetWindowLongPtrW(tray, Win32Constants.GWL_EXSTYLE).ToInt64();
        bool addedLayered = (origEx & Win32Constants.WS_EX_LAYERED) == 0;
        _taskbar.SetSilentSamplingGuard(true);
        try
        {
            if (addedLayered)
            {
                SetWindowLongPtrW(tray, Win32Constants.GWL_EXSTYLE, new nint(origEx | Win32Constants.WS_EX_LAYERED));
            }
            SetLayeredWindowAttributes(tray, 0, 0, LWA_ALPHA);
            ShowWindow(tray, Win32Constants.SW_SHOWNOACTIVATE);
            Thread.Sleep(35);

            // Re-resolve bridge in case XAML source refreshed
            nint freshBridge = FindChildBridge(tray);
            InvokeChevron(freshBridge != 0 ? freshBridge : taskbarBridge);
            return WaitForOverflowVisible(320);
        }
        finally
        {
            ShowWindow(tray, Win32Constants.SW_HIDE);
            SetLayeredWindowAttributes(tray, 0, 255, LWA_ALPHA);
            if (addedLayered)
            {
                SetWindowLongPtrW(tray, Win32Constants.GWL_EXSTYLE, new nint(origEx));
            }
            _taskbar.SetSilentSamplingGuard(false);
        }
    }

    private void CloseOverflowSilently(nint taskbarBridge)
    {
        nint ovf = FindWindowW("TopLevelWindowForOverflowXamlIsland", null);
        if (ovf == 0 || !IsWindowVisible(ovf)) return;

        nint tray = FindWindowW("Shell_TrayWnd", null);
        bool wasHidden = tray != 0 && !IsWindowVisible(tray);
        if (!wasHidden)
        {
            InvokeChevron(taskbarBridge);
            return;
        }

        long origEx = GetWindowLongPtrW(tray, Win32Constants.GWL_EXSTYLE).ToInt64();
        bool addedLayered = (origEx & Win32Constants.WS_EX_LAYERED) == 0;
        _taskbar.SetSilentSamplingGuard(true);
        try
        {
            if (addedLayered)
            {
                SetWindowLongPtrW(tray, Win32Constants.GWL_EXSTYLE, new nint(origEx | Win32Constants.WS_EX_LAYERED));
            }
            SetLayeredWindowAttributes(tray, 0, 0, LWA_ALPHA);
            ShowWindow(tray, Win32Constants.SW_SHOWNOACTIVATE);
            Thread.Sleep(20);
            InvokeChevron(taskbarBridge);
            Thread.Sleep(30);
        }
        finally
        {
            ShowWindow(tray, Win32Constants.SW_HIDE);
            SetLayeredWindowAttributes(tray, 0, 255, LWA_ALPHA);
            if (addedLayered)
            {
                SetWindowLongPtrW(tray, Win32Constants.GWL_EXSTYLE, new nint(origEx));
            }
            _taskbar.SetSilentSamplingGuard(false);
        }
    }

    private nint FindVisibleStartMenuWindow()
    {
        // Check GetForegroundWindow() FIRST — EnumWindows skips Win11 protected Immersive Shell Z-band windows!
        nint fg = GetForegroundWindow();
        if (fg != 0 && IsStartMenuWindow(fg)) return fg;

        nint found = 0;
        EnumWindows((hwnd, _) =>
        {
            if (IsStartMenuWindow(hwnd))
            {
                found = hwnd;
                return false;
            }
            return true;
        }, 0);
        return found;
    }

    private static string GetProcessExePath(uint pid)
    {
        nint hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc == 0) return string.Empty;
        try
        {
            var sb = new StringBuilder(520);
            uint size = (uint)sb.Capacity;
            return QueryFullProcessImageNameW(hProc, 0, sb, ref size) ? sb.ToString() : string.Empty;
        }
        catch { return string.Empty; }
        finally { CloseHandle(hProc); }
    }

    private static Dictionary<string, (int Pid, string ExePath)> SnapshotRunningProcesses()
    {
        var map = new Dictionary<string, (int, string)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    if (!map.ContainsKey(p.ProcessName))
                    {
                        string exe = GetProcessExePath((uint)p.Id);
                        map[p.ProcessName] = (p.Id, exe);
                    }
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        catch { }
        return map;
    }

    private static nint FindTaskbarBridge()
    {
        nint tray = FindWindowW("Shell_TrayWnd", null);
        return tray == 0 ? 0 : FindChildBridge(tray);
    }

    private static nint FindChildBridge(nint parent)
    {
        nint found = 0;
        EnumChildWindows(parent, (hwnd, _) =>
        {
            var sb = new StringBuilder(128);
            GetClassNameW(hwnd, sb, sb.Capacity);
            if (sb.ToString().Equals("Windows.UI.Composition.DesktopWindowContentBridge", StringComparison.Ordinal))
            {
                found = hwnd;
                return false;
            }
            return true;
        }, 0);
        return found;
    }

    private static bool InvokeChevron(nint taskbarBridge)
    {
        try
        {
            var root = AutomationElement.FromHandle(taskbarBridge);
            var candidates = FindAllDescendants(root, e =>
                string.Equals(e.Current.ClassName, "SystemTray.NormalButton", StringComparison.Ordinal) &&
                string.Equals(e.Current.AutomationId, "SystemTrayIcon", StringComparison.Ordinal), 5);

            if (candidates.Count == 0) return false;

            // 1. Primary match by explicit localized Chevron tooltip name ("显示隐藏的图标" / "Show Hidden Icons")
            AutomationElement? chevron = candidates.FirstOrDefault(e =>
            {
                string n = SafeGet(() => e.Current.Name) ?? string.Empty;
                return n.Contains("隐藏", StringComparison.OrdinalIgnoreCase) ||
                       n.Contains("hidden", StringComparison.OrdinalIgnoreCase) ||
                       n.Contains("overflow", StringComparison.OrdinalIgnoreCase) ||
                       n.Contains("chevron", StringComparison.OrdinalIgnoreCase);
            });

            // 2. Fallback: leftmost non-IME button (Chevron is always the leftmost SystemTray.NormalButton)
            chevron ??= candidates
                .Where(e =>
                {
                    string n = SafeGet(() => e.Current.Name) ?? string.Empty;
                    return !n.Contains("输入", StringComparison.OrdinalIgnoreCase) &&
                           !n.Contains("input", StringComparison.OrdinalIgnoreCase) &&
                           !n.Contains("IME", StringComparison.OrdinalIgnoreCase);
                })
                .OrderBy(e => SafeGet(() => e.Current.BoundingRectangle.X))
                .FirstOrDefault()
                ?? candidates.OrderBy(e => SafeGet(() => e.Current.BoundingRectangle.X)).FirstOrDefault();

            return TryInvokeElement(chevron);
        }
        catch
        {
            return false;
        }
    }

    private static nint WaitForOverflowVisible(int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            nint ovf = FindWindowW("TopLevelWindowForOverflowXamlIsland", null);
            if (ovf != 0 && IsWindowVisible(ovf) && GetWindowRect(ovf, out RECT r) && r.Width > 20 && r.Height > 20)
            {
                Thread.Sleep(50);
                return ovf;
            }
            Thread.Sleep(20);
        }
        return FindWindowW("TopLevelWindowForOverflowXamlIsland", null);
    }

    private static AutomationElement? FindMatchingNotifyItem(nint bridgeOrHost, string rawName, int orderIndex)
    {
        var root = AutomationElement.FromHandle(bridgeOrHost);
        var all = FindAllDescendants(root, e =>
            string.Equals(e.Current.AutomationId, "NotifyItemIcon", StringComparison.OrdinalIgnoreCase), 7);

        if (!string.IsNullOrEmpty(rawName))
        {
            var byName = all.FirstOrDefault(e => string.Equals(SafeGet(() => e.Current.Name), rawName, StringComparison.Ordinal));
            if (byName is not null) return byName;
        }
        return orderIndex >= 0 && orderIndex < all.Count ? all[orderIndex] : null;
    }

    private static bool TryInvokeElement(AutomationElement? el)
    {
        if (el is null) return false;
        if (el.TryGetCurrentPattern(InvokePattern.Pattern, out var obj) && obj is InvokePattern ip)
        {
            ip.Invoke();
            return true;
        }
        return false;
    }

    private static void SendNativeRightClick(int xPx, int yPx)
    {
        GetCursorPos(out _);
        SetCursorPos(xPx, yPx);
        Thread.Sleep(20);
        mouse_event(MOUSEEVENTF_RIGHTDOWN, 0, 0, 0, 0);
        Thread.Sleep(25);
        mouse_event(MOUSEEVENTF_RIGHTUP, 0, 0, 0, 0);
    }

    private static CapturedDib? CaptureHwndBitmap(nint hwnd, int width, int height)
    {
        if (width < 16 || height < 16 || width > 2048 || height > 2048) return null;
        nint hdcMem = 0;
        nint hDib = 0;
        nint oldObj = 0;
        try
        {
            var bmi = new TRAY_BITMAPINFO
            {
                bmiHeader = new TRAY_BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<TRAY_BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = -height,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0
                }
            };
            hdcMem = CreateCompatibleDC(0);
            if (hdcMem == 0) return null;
            hDib = CreateDIBSection(hdcMem, ref bmi, 0, out nint bits, 0, 0);
            if (hDib == 0 || bits == 0) return null;
            oldObj = SelectObject(hdcMem, hDib);

            if (!PrintWindow(hwnd, hdcMem, Win32Constants.PW_RENDERFULLCONTENT))
            {
                PrintWindow(hwnd, hdcMem, 0);
            }

            byte[] pixels = new byte[width * height * 4];
            Marshal.Copy(bits, pixels, 0, pixels.Length);
            return new CapturedDib(width, height, pixels);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hdcMem != 0 && oldObj != 0) SelectObject(hdcMem, oldObj);
            if (hDib != 0) DeleteObject(hDib);
            if (hdcMem != 0) DeleteDC(hdcMem);
        }
    }

    private static BitmapSource? CropAndKeyTrayTile(CapturedDib source, int x, int y, int w, int h, ref ulong hash)
    {
        if (w < 12 || h < 12) return null;
        int sx = Math.Clamp(x, 0, Math.Max(0, source.Width - 1));
        int sy = Math.Clamp(y, 0, Math.Max(0, source.Height - 1));
        int sw = Math.Min(w, source.Width - sx);
        int sh = Math.Min(h, source.Height - sy);
        if (sw < 12 || sh < 12) return null;

        try
        {
            int srcStride = source.Width * 4;
            int dstStride = sw * 4;
            byte[] tile = new byte[dstStride * sh];

            // Copy cropped subrect and unpremultiply/sample BGRA bytes directly without GetPixel/SetPixel overhead
            for (int py = 0; py < sh; py++)
            {
                Buffer.BlockCopy(source.Pixels, (sy + py) * srcStride + sx * 4, tile, py * dstStride, dstStride);
            }

            int bgIdx = 2 * dstStride + 2 * 4;
            byte bgB = tile[bgIdx];
            byte bgG = tile[bgIdx + 1];
            byte bgR = tile[bgIdx + 2];
            int nonBgPixels = 0;

            for (int py = 0; py < sh; py++)
            {
                int row = py * dstStride;
                for (int px = 0; px < sw; px++)
                {
                    int idx = row + px * 4;
                    byte b = tile[idx];
                    byte g = tile[idx + 1];
                    byte r = tile[idx + 2];
                    byte a = tile[idx + 3];

                    int dist = Math.Abs(r - bgR) + Math.Abs(g - bgG) + Math.Abs(b - bgB);
                    if (dist <= 14)
                    {
                        tile[idx] = 0;
                        tile[idx + 1] = 0;
                        tile[idx + 2] = 0;
                        tile[idx + 3] = 0;
                    }
                    else if (dist <= 30)
                    {
                        byte na = (byte)Math.Clamp((int)Math.Round((dist - 14) / 16.0 * a), 0, 255);
                        tile[idx] = (byte)(b * na / 255);
                        tile[idx + 1] = (byte)(g * na / 255);
                        tile[idx + 2] = (byte)(r * na / 255);
                        tile[idx + 3] = na;
                        nonBgPixels++;
                    }
                    else
                    {
                        nonBgPixels++;
                        if (((px + py) & 7) == 0)
                        {
                            hash ^= (ulong)((r << 16) | (g << 8) | b);
                            hash *= 1099511628211UL;
                        }
                    }
                }
            }

            if (nonBgPixels < 12) return null;

            var bs = BitmapSource.Create(sw, sh, 96, 96, PixelFormats.Pbgra32, null, tile, dstStride);
            if (bs.CanFreeze) bs.Freeze();
            return bs;
        }
        catch
        {
            return null;
        }
    }

    private sealed record NotifyRegEntry(string Tooltip, string ExePath, string ProcessName);

    private static List<NotifyRegEntry> LoadNotifyIconRegistryLookup()
    {
        var list = new List<NotifyRegEntry>();
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings");
            if (root is null) return list;

            foreach (string subName in root.GetSubKeyNames())
            {
                try
                {
                    using var sub = root.OpenSubKey(subName);
                    if (sub is null) continue;
                    string? rawExe = sub.GetValue("ExecutablePath") as string;
                    string? tip = sub.GetValue("InitialTooltip") as string;
                    if (string.IsNullOrWhiteSpace(rawExe)) continue;

                    string exe = ExpandKnownFolderPath(rawExe);
                    string proc = Path.GetFileNameWithoutExtension(exe);
                    list.Add(new NotifyRegEntry(tip ?? string.Empty, exe, proc));
                }
                catch { }
            }
        }
        catch { }
        return list;
    }

    private static List<(string DisplayName, string ProcessName, string ExePath, int Pid)> BuildRunningUnnamedTrayFallbackQueue(
        List<NotifyRegEntry> regEntries,
        Dictionary<string, (int Pid, string ExePath)> runningProcs)
    {
        var result = new List<(string, string, string, int)>();
        var priorityMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["HipsTray"] = "火绒安全 (HipsTray)",
            ["tailscale-ipn"] = "Tailscale",
            ["RadeonSoftware"] = "AMD Software",
            ["AMDRSServ"] = "AMD Radeon"
        };

        foreach (var entry in regEntries)
        {
            if (!runningProcs.TryGetValue(entry.ProcessName, out var info)) continue;
            if (priorityMap.TryGetValue(entry.ProcessName, out var friendly))
            {
                if (!result.Any(r => r.Item2.Equals(entry.ProcessName, StringComparison.OrdinalIgnoreCase)))
                    result.Add((friendly, entry.ProcessName, File.Exists(entry.ExePath) ? entry.ExePath : info.ExePath, info.Pid));
            }
        }
        return result;
    }

    private static (string DisplayName, string ProcessName, string ExePath, int ProcessId) ResolveDisplayAndExe(
        string rawName,
        List<NotifyRegEntry> regEntries,
        Dictionary<string, (int Pid, string ExePath)> runningProcs,
        List<(string DisplayName, string ProcessName, string ExePath, int Pid)> unnamedFallbacks,
        ref int unnamedCursor)
    {
        if (!string.IsNullOrWhiteSpace(rawName))
        {
            string firstLine = rawName.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? rawName;

            var exact = regEntries.FirstOrDefault(e =>
                !string.IsNullOrWhiteSpace(e.Tooltip) &&
                (rawName.Contains(e.Tooltip, StringComparison.OrdinalIgnoreCase) ||
                 e.Tooltip.Contains(firstLine, StringComparison.OrdinalIgnoreCase)));

            if (exact is null)
            {
                exact = regEntries.FirstOrDefault(e =>
                    !string.IsNullOrWhiteSpace(e.ProcessName) &&
                    rawName.Contains(e.ProcessName, StringComparison.OrdinalIgnoreCase));
            }

            if (exact is not null)
            {
                string exe = File.Exists(exact.ExePath) ? exact.ExePath
                    : (runningProcs.TryGetValue(exact.ProcessName, out var p) ? p.ExePath : string.Empty);
                return (firstLine, exact.ProcessName, exe, 0);
            }

            // Fallback: match against live running process names (e.g. "agent-bridge ..." -> agent-bridge.exe)
            string token = firstLine.Split(new[] { ' ', '—', '-', '·', ':' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? firstLine;
            foreach (var kv in runningProcs)
            {
                if (kv.Key.Equals(token, StringComparison.OrdinalIgnoreCase) ||
                    (token.Length >= 4 && kv.Key.Contains(token, StringComparison.OrdinalIgnoreCase)) ||
                    (kv.Key.Length >= 4 && firstLine.Contains(kv.Key, StringComparison.OrdinalIgnoreCase)))
                {
                    return (firstLine, kv.Key, kv.Value.ExePath, kv.Value.Pid);
                }
            }

            return (firstLine, string.Empty, string.Empty, 0);
        }

        if (unnamedCursor < unnamedFallbacks.Count)
        {
            return unnamedFallbacks[unnamedCursor++];
        }

        return ("后台系统图标", string.Empty, string.Empty, 0);
    }

    private static string ExpandKnownFolderPath(string rawPath)
    {
        if (!rawPath.StartsWith('{')) return rawPath;
        int end = rawPath.IndexOf('}');
        if (end <= 1) return rawPath;
        if (!Guid.TryParse(rawPath[1..end], out Guid folderGuid)) return rawPath;

        nint pszPath = 0;
        try
        {
            if (SHGetKnownFolderPath(ref folderGuid, 0, 0, out pszPath) == 0 && pszPath != 0)
            {
                string? prefix = Marshal.PtrToStringUni(pszPath);
                if (!string.IsNullOrEmpty(prefix))
                {
                    return prefix + rawPath[(end + 1)..];
                }
            }
        }
        catch { }
        finally
        {
            if (pszPath != 0) CoTaskMemFree(pszPath);
        }
        return rawPath;
    }

    private static AutomationElement? FindFirstDescendant(AutomationElement root, Func<AutomationElement, bool> predicate, int maxDepth)
    {
        var queue = new Queue<(AutomationElement El, int Depth)>();
        queue.Enqueue((root, 0));
        while (queue.Count > 0)
        {
            var (cur, depth) = queue.Dequeue();
            try
            {
                if (depth > 0 && predicate(cur)) return cur;
                if (depth >= maxDepth) continue;

                var child = TreeWalker.RawViewWalker.GetFirstChild(cur);
                int guard = 0;
                while (child is not null && guard++ < 150)
                {
                    queue.Enqueue((child, depth + 1));
                    child = TreeWalker.RawViewWalker.GetNextSibling(child);
                }
            }
            catch { }
        }
        return null;
    }

    private static List<AutomationElement> FindAllDescendants(AutomationElement root, Func<AutomationElement, bool> predicate, int maxDepth)
    {
        var results = new List<AutomationElement>();
        void Walk(AutomationElement el, int depth)
        {
            if (depth > maxDepth) return;
            try
            {
                if (depth > 0 && predicate(el)) results.Add(el);
                var child = TreeWalker.RawViewWalker.GetFirstChild(el);
                int guard = 0;
                while (child is not null && guard++ < 150)
                {
                    Walk(child, depth + 1);
                    child = TreeWalker.RawViewWalker.GetNextSibling(child);
                }
            }
            catch { }
        }
        Walk(root, 0);
        return results;
    }

    private static T? SafeGet<T>(Func<T> getter)
    {
        try { return getter(); }
        catch { return default; }
    }
}
