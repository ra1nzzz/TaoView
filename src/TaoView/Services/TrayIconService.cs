using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using TaoView.Models;
using ContextMenu = System.Windows.Controls.ContextMenu;
using MenuItem = System.Windows.Controls.MenuItem;

namespace TaoView.Services;

/// <summary>
/// Pure Win32 Shell_NotifyIconW system tray icon + native WPF ContextMenu (zero System.Windows.Forms / GDI+ dependency).
/// Uses a dedicated HwndSource message sink to receive tray double-click, right-click menu & balloon click events.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private const uint WM_APP = 0x8000;
    private const uint WM_TRAYICON = WM_APP + 42;
    private const uint WM_LBUTTONDBLCLK = 0x0203;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_CONTEXTMENU = 0x007B;
    private const uint NIN_BALLOONUSERCLICK = 0x0405;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;
    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;
    private const uint NIF_INFO = 0x00000010;
    private const uint NIIF_INFO = 0x00000001;

    private readonly IConfigService _config;
    private readonly IShellCoordinator _shell;
    private readonly IUpdateService? _updates;
    private readonly nint _appIconHandle;
    private readonly HwndSource? _messageWindow;
    private ContextMenu? _contextMenu;
    private string? _lastBalloonVersion;
    private bool _iconAdded;
    private bool _disposed;

    private MenuItem? _itemTopBar;
    private MenuItem? _itemDock;
    private MenuItem? _itemWidgets;
    private MenuItem? _itemZones;
    private MenuItem? _itemGenie;
    private MenuItem? _itemWallpaper;
    private MenuItem? _itemHideTaskbar;
    private MenuItem? _itemHideDesktopIcons;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(nint hIcon);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint LoadIconW(nint hInstance, nint lpIconName);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint CreateIconFromResourceEx(
        byte[] pbIconBits,
        uint cbIconBits,
        [MarshalAs(UnmanagedType.Bool)] bool fIcon,
        uint dwVersion,
        int cxDesired,
        int cyDesired,
        uint uFlags);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public nint hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public nint hBalloonIcon;
    }

    public TrayIconService(IConfigService config, IShellCoordinator shell, IUpdateService? updates = null)
    {
        _config = config;
        _shell = shell;
        _updates = updates;
        _appIconHandle = LoadBrandIconHandle();

        if (System.Windows.Application.Current != null)
        {
            var p = new HwndSourceParameters("TaoViewTraySink")
            {
                Width = 0,
                Height = 0,
                WindowStyle = 0,
                ParentWindow = new nint(-3) // HWND_MESSAGE
            };
            _messageWindow = new HwndSource(p);
            _messageWindow.AddHook(WndProc);

            var nid = new NOTIFYICONDATAW
            {
                cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
                hWnd = _messageWindow.Handle,
                uID = 1,
                uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
                uCallbackMessage = WM_TRAYICON,
                hIcon = _appIconHandle,
                szTip = "TaoView 桌面套件",
                szInfo = string.Empty,
                szInfoTitle = string.Empty
            };
            _iconAdded = Shell_NotifyIconW(NIM_ADD, ref nid);
        }

        _config.ConfigChanged += SyncChecks;
        if (_updates is not null)
        {
            _updates.StatusChanged += OnUpdateStatusChanged;
        }
    }

    private ContextMenu EnsureContextMenu()
    {
        if (_contextMenu != null)
        {
            SyncChecks(_config.Current);
            return _contextMenu;
        }

        var menu = new ContextMenu();
        var ctxStyle = System.Windows.Application.Current?.TryFindResource("TaoContextMenuStyle") as Style;
        var itemStyle = System.Windows.Application.Current?.TryFindResource("TaoMenuItemStyle") as Style;
        var sepStyle = System.Windows.Application.Current?.TryFindResource("TaoMenuSeparatorStyle") as Style;
        var dangerStyle = System.Windows.Application.Current?.TryFindResource("TaoDangerMenuItemStyle") as Style;
        if (ctxStyle != null) menu.Style = ctxStyle;

        MenuItem MakeItem(string header, Action click, Style? style = null)
        {
            var mi = new MenuItem { Header = header };
            if (style != null) mi.Style = style;
            else if (itemStyle != null) mi.Style = itemStyle;
            mi.Click += (_, _) => click();
            return mi;
        }

        Separator MakeSep() => sepStyle != null ? new Separator { Style = sepStyle } : new Separator();

        var openSettings = MakeItem("设置中心...", () => _shell.OpenSettings(SettingsTab.General));
        openSettings.FontWeight = FontWeights.SemiBold;
        menu.Items.Add(openSettings);

        menu.Items.Add(MakeItem("检查更新...", () =>
        {
            _shell.OpenSettings(SettingsTab.About);
            _ = _updates?.CheckForUpdatesAsync(manual: true);
        }));
        menu.Items.Add(MakeSep());

        _itemTopBar = CreateToggle("顶部状态栏", "topbar", itemStyle);
        _itemDock = CreateToggle("底部悬浮 Dock", "dock", itemStyle);
        _itemWidgets = CreateToggle("桌面小组件", "widgets", itemStyle);
        _itemZones = CreateToggle("桌面图标", "zones", itemStyle);
        _itemGenie = CreateToggle("窗口收放动画", "genie", itemStyle);
        _itemWallpaper = CreateToggle("动态壁纸", "wallpaper", itemStyle);

        menu.Items.Add(_itemTopBar);
        menu.Items.Add(_itemDock);
        menu.Items.Add(_itemWidgets);
        menu.Items.Add(_itemZones);
        menu.Items.Add(_itemGenie);
        menu.Items.Add(_itemWallpaper);
        menu.Items.Add(MakeSep());

        _itemHideTaskbar = CreateToggle("隐藏原生任务栏", "taskbar", itemStyle);
        _itemHideDesktopIcons = CreateToggle("隐藏原生桌面图标", "nativeicons", itemStyle);
        menu.Items.Add(_itemHideTaskbar);
        menu.Items.Add(_itemHideDesktopIcons);
        menu.Items.Add(MakeItem("刷新桌面图层", () => _shell.ReattachDesktopLayers()));
        menu.Items.Add(MakeSep());

        var safeExit = MakeItem("安全退出并恢复原生桌面", () => _shell.SafeExitAndRestore(), dangerStyle);
        menu.Items.Add(safeExit);

        _contextMenu = menu;
        SyncChecks(_config.Current);
        return menu;
    }

    private MenuItem CreateToggle(string label, string moduleKey, Style? style)
    {
        var item = new MenuItem { Header = label, IsCheckable = true };
        if (style != null) item.Style = style;
        item.Click += (_, _) => _shell.ToggleModule(moduleKey);
        return item;
    }

    private void SyncChecks(TaoViewConfig cfg)
    {
        void Apply()
        {
            if (_itemTopBar is not null) _itemTopBar.IsChecked = cfg.TopBar.Enabled;
            if (_itemDock is not null) _itemDock.IsChecked = cfg.Dock.Enabled;
            if (_itemWidgets is not null) _itemWidgets.IsChecked = cfg.Widgets.Enabled;
            if (_itemZones is not null) _itemZones.IsChecked = cfg.DesktopZones.EnableDesktopZones;
            if (_itemGenie is not null) _itemGenie.IsChecked = cfg.Genie.EnableGenieAnimation;
            if (_itemWallpaper is not null) _itemWallpaper.IsChecked = cfg.Wallpaper.Enabled;
            if (_itemHideTaskbar is not null) _itemHideTaskbar.IsChecked = cfg.General.HideNativeTaskbar;
            if (_itemHideDesktopIcons is not null) _itemHideDesktopIcons.IsChecked = cfg.DesktopZones.HideNativeDesktopIcons;
        }
        DispatchUi(Apply);
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WM_TRAYICON)
        {
            uint mouseMsg = (uint)(lParam.ToInt64() & 0xFFFF);
            if (mouseMsg == WM_LBUTTONDBLCLK)
            {
                handled = true;
                DispatchUi(() => _shell.OpenSettings(SettingsTab.General));
            }
            else if (mouseMsg is WM_RBUTTONUP or WM_CONTEXTMENU)
            {
                handled = true;
                DispatchUi(ShowContextMenu);
            }
            else if (mouseMsg == NIN_BALLOONUSERCLICK)
            {
                handled = true;
                DispatchUi(() => _shell.OpenSettings(SettingsTab.About));
            }
        }
        return 0;
    }

    private void ShowContextMenu()
    {
        if (_disposed || _messageWindow == null) return;
        var menu = EnsureContextMenu();
        SetForegroundWindow(_messageWindow.Handle);
        menu.Placement = PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    private static void DispatchUi(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
            dispatcher.BeginInvoke(action);
        else
            action();
    }

    private static nint LoadBrandIconHandle()
    {
        try
        {
            byte[]? icoBytes = null;
            var res = System.Windows.Application.GetResourceStream(
                new Uri("pack://application:,,,/Assets/branding/taoview.ico", UriKind.Absolute));
            if (res?.Stream != null)
            {
                using var s = res.Stream;
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                icoBytes = ms.ToArray();
            }
            else
            {
                string icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "branding", "taoview.ico");
                if (File.Exists(icoPath)) icoBytes = File.ReadAllBytes(icoPath);
            }

            if (icoBytes != null && icoBytes.Length >= 22)
            {
                int count = BitConverter.ToUInt16(icoBytes, 4);
                int bestOffset = -1;
                int bestSize = 0;
                int bestScore = -1;
                for (int i = 0; i < count; i++)
                {
                    int entryOffset = 6 + i * 16;
                    if (entryOffset + 16 > icoBytes.Length) break;
                    int w = icoBytes[entryOffset] == 0 ? 256 : icoBytes[entryOffset];
                    int bytesInRes = BitConverter.ToInt32(icoBytes, entryOffset + 8);
                    int imgOffset = BitConverter.ToInt32(icoBytes, entryOffset + 12);
                    if (imgOffset <= 0 || imgOffset + bytesInRes > icoBytes.Length) continue;
                    // Prefer 32px or 48px frame; avoid 256px PNG frame for CreateIconFromResourceEx unless no smaller exists
                    int score = w == 32 ? 100 : (w == 48 ? 90 : (w == 64 ? 80 : 10));
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestOffset = imgOffset;
                        bestSize = bytesInRes;
                    }
                }

                if (bestOffset > 0 && bestSize > 0)
                {
                    byte[] frame = new byte[bestSize];
                    Buffer.BlockCopy(icoBytes, bestOffset, frame, 0, bestSize);
                    nint hIcon = CreateIconFromResourceEx(frame, (uint)frame.Length, true, 0x00030000, 32, 32, 0);
                    if (hIcon != 0) return hIcon;
                }
            }
        }
        catch { }

        return LoadIconW(0, new nint(32512)); // IDI_APPLICATION
    }

    /// <summary>Low-disturbance balloon notification (goes to the notification center on Win10/11).</summary>
    public void ShowBalloon(string title, string message)
    {
        DispatchUi(() =>
        {
            if (_disposed || !_iconAdded || _messageWindow == null) return;
            try
            {
                var nid = new NOTIFYICONDATAW
                {
                    cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
                    hWnd = _messageWindow.Handle,
                    uID = 1,
                    uFlags = NIF_INFO,
                    szTip = string.Empty,
                    szInfoTitle = title.Length > 63 ? title[..63] : title,
                    szInfo = message.Length > 255 ? message[..255] : message,
                    dwInfoFlags = NIIF_INFO
                };
                Shell_NotifyIconW(NIM_MODIFY, ref nid);
            }
            catch { }
        });
    }

    /// <summary>Updates the tray hover tooltip (e.g. live job progress); pass null to restore default.</summary>
    public void SetToolTip(string? text)
    {
        DispatchUi(() =>
        {
            if (_disposed || !_iconAdded || _messageWindow == null) return;
            try
            {
                string tip = string.IsNullOrEmpty(text) ? "TaoView 桌面套件" : text;
                if (tip.Length > 120) tip = tip[..120];
                var nid = new NOTIFYICONDATAW
                {
                    cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
                    hWnd = _messageWindow.Handle,
                    uID = 1,
                    uFlags = NIF_TIP,
                    szTip = tip
                };
                Shell_NotifyIconW(NIM_MODIFY, ref nid);
            }
            catch { }
        });
    }

    private void OnUpdateStatusChanged(UpdateStatusSnapshot snap)
    {
        if (snap.State != UpdateCheckState.UpdateAvailable || snap.LatestRelease is null) return;
        string ver = snap.LatestRelease.LatestVersion;
        if (string.Equals(_lastBalloonVersion, ver, StringComparison.OrdinalIgnoreCase)) return;
        _lastBalloonVersion = ver;

        DispatchUi(() =>
        {
            if (_disposed || !_iconAdded || _messageWindow == null) return;
            try
            {
                var nid = new NOTIFYICONDATAW
                {
                    cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
                    hWnd = _messageWindow.Handle,
                    uID = 1,
                    uFlags = NIF_INFO,
                    szTip = string.Empty,
                    szInfoTitle = "TaoView 发现新版本",
                    szInfo = $"v{ver} 已发布（当前 v{snap.CurrentVersion}），点击前往更新",
                    dwInfoFlags = NIIF_INFO
                };
                Shell_NotifyIconW(NIM_MODIFY, ref nid);
            }
            catch { }
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _config.ConfigChanged -= SyncChecks;
        if (_updates is not null)
        {
            _updates.StatusChanged -= OnUpdateStatusChanged;
        }

        if (_iconAdded && _messageWindow != null)
        {
            try
            {
                var nid = new NOTIFYICONDATAW
                {
                    cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
                    hWnd = _messageWindow.Handle,
                    uID = 1,
                    szTip = string.Empty,
                    szInfo = string.Empty,
                    szInfoTitle = string.Empty
                };
                Shell_NotifyIconW(NIM_DELETE, ref nid);
            }
            catch { }
            _iconAdded = false;
        }

        _messageWindow?.Dispose();
        if (_appIconHandle != 0)
        {
            DestroyIcon(_appIconHandle);
        }
    }
}
