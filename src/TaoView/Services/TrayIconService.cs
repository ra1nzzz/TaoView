using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows.Forms;
using TaoView.Models;

namespace TaoView.Services;

/// <summary>
/// Lightweight native Win32 system tray icon using the Codex image2.6 TaoView icon (Assets/branding/taoview.ico),
/// with quick module toggles and prominent "安全退出并恢复原生桌面".
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private readonly IConfigService _config;
    private readonly IShellCoordinator _shell;
    private readonly IUpdateService? _updates;
    private readonly NotifyIcon _notifyIcon;
    private readonly Icon _appIcon;
    private string? _lastBalloonVersion;

    private ToolStripMenuItem? _itemTopBar;
    private ToolStripMenuItem? _itemDock;
    private ToolStripMenuItem? _itemWidgets;
    private ToolStripMenuItem? _itemZones;
    private ToolStripMenuItem? _itemGenie;
    private ToolStripMenuItem? _itemWallpaper;
    private ToolStripMenuItem? _itemHideTaskbar;
    private ToolStripMenuItem? _itemHideDesktopIcons;

    public TrayIconService(IConfigService config, IShellCoordinator shell, IUpdateService? updates = null)
    {
        _config = config;
        _shell = shell;
        _updates = updates;
        _appIcon = LoadBrandIcon();

        var menu = BuildContextMenu();
        _notifyIcon = new NotifyIcon
        {
            Icon = _appIcon,
            Text = "TaoView 桌面套件",
            ContextMenuStrip = menu,
            Visible = true
        };

        _notifyIcon.DoubleClick += (_, _) => DispatchUi(() => _shell.OpenSettings(SettingsTab.General));
        _notifyIcon.BalloonTipClicked += OnBalloonTipClicked;
        _config.ConfigChanged += SyncChecks;
        if (_updates is not null)
        {
            _updates.StatusChanged += OnUpdateStatusChanged;
        }
        SyncChecks(_config.Current);
    }

    private ContextMenuStrip BuildContextMenu()
    {
        var menu = new ContextMenuStrip();

        var openSettings = new ToolStripMenuItem("设置中心...");
        openSettings.Font = new Font(openSettings.Font, FontStyle.Bold);
        openSettings.Click += (_, _) => DispatchUi(() => _shell.OpenSettings(SettingsTab.General));
        menu.Items.Add(openSettings);

        var checkUpdates = new ToolStripMenuItem("检查更新...");
        checkUpdates.Click += (_, _) => DispatchUi(() =>
        {
            _shell.OpenSettings(SettingsTab.About);
            _ = _updates?.CheckForUpdatesAsync(manual: true);
        });
        menu.Items.Add(checkUpdates);
        menu.Items.Add(new ToolStripSeparator());

        _itemTopBar = CreateToggle("顶部状态栏", "topbar");
        _itemDock = CreateToggle("底部悬浮 Dock", "dock");
        _itemWidgets = CreateToggle("桌面小组件", "widgets");
        _itemZones = CreateToggle("桌面图标", "zones");
        _itemGenie = CreateToggle("窗口收放动画", "genie");
        _itemWallpaper = CreateToggle("动态壁纸", "wallpaper");

        menu.Items.AddRange(new ToolStripItem[]
        {
            _itemTopBar, _itemDock, _itemWidgets, _itemZones, _itemGenie, _itemWallpaper
        });

        menu.Items.Add(new ToolStripSeparator());

        _itemHideTaskbar = CreateToggle("隐藏原生任务栏", "taskbar");
        _itemHideDesktopIcons = CreateToggle("隐藏原生桌面图标", "nativeicons");
        menu.Items.Add(_itemHideTaskbar);
        menu.Items.Add(_itemHideDesktopIcons);

        var reattach = new ToolStripMenuItem("刷新桌面图层");
        reattach.Click += (_, _) => DispatchUi(() => _shell.ReattachDesktopLayers());
        menu.Items.Add(reattach);

        menu.Items.Add(new ToolStripSeparator());

        var safeExit = new ToolStripMenuItem("安全退出并恢复原生桌面");
        safeExit.ForeColor = Color.FromArgb(200, 48, 48);
        safeExit.Click += (_, _) => DispatchUi(() => _shell.SafeExitAndRestore());
        menu.Items.Add(safeExit);

        return menu;
    }

    private ToolStripMenuItem CreateToggle(string label, string moduleKey)
    {
        var item = new ToolStripMenuItem(label) { CheckOnClick = false };
        item.Click += (_, _) => DispatchUi(() => _shell.ToggleModule(moduleKey));
        return item;
    }

    private void SyncChecks(TaoViewConfig cfg)
    {
        if (_itemTopBar is not null) _itemTopBar.Checked = cfg.TopBar.Enabled;
        if (_itemDock is not null) _itemDock.Checked = cfg.Dock.Enabled;
        if (_itemWidgets is not null) _itemWidgets.Checked = cfg.Widgets.Enabled;
        if (_itemZones is not null) _itemZones.Checked = cfg.DesktopZones.EnableDesktopZones;
        if (_itemGenie is not null) _itemGenie.Checked = cfg.Genie.EnableGenieAnimation;
        if (_itemWallpaper is not null) _itemWallpaper.Checked = cfg.Wallpaper.Enabled;
        if (_itemHideTaskbar is not null) _itemHideTaskbar.Checked = cfg.General.HideNativeTaskbar;
        if (_itemHideDesktopIcons is not null) _itemHideDesktopIcons.Checked = cfg.DesktopZones.HideNativeDesktopIcons;
    }

    private static void DispatchUi(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
            dispatcher.BeginInvoke(action);
        else
            action();
    }

    private static Icon LoadBrandIcon()
    {
        try
        {
            var res = System.Windows.Application.GetResourceStream(
                new Uri("pack://application:,,,/Assets/branding/taoview.ico", UriKind.Absolute));
            if (res?.Stream != null)
            {
                using var s = res.Stream;
                return new Icon(s, new Size(32, 32));
            }
        }
        catch { }

        try
        {
            string icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "branding", "taoview.ico");
            if (File.Exists(icoPath))
            {
                return new Icon(icoPath, new Size(32, 32));
            }
        }
        catch { }

        return CreateFallbackBrandIcon();
    }

    private static Icon CreateFallbackBrandIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var bgBrush = new LinearGradientBrush(
                new Rectangle(0, 0, 32, 32),
                Color.FromArgb(255, 61, 127, 255),
                Color.FromArgb(255, 56, 217, 192),
                45f);
            using var path = RoundedRect(new Rectangle(2, 2, 28, 28), 8);
            g.FillPath(bgBrush, path);

            using var font = new Font("Segoe UI", 12, FontStyle.Bold, GraphicsUnit.Pixel);
            using var textBrush = new SolidBrush(Color.White);
            var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString("TV", font, textBrush, new RectangleF(1, 2, 30, 28), sf);
        }

        nint hIcon = bmp.GetHicon();
        using var temp = Icon.FromHandle(hIcon);
        var cloned = (Icon)temp.Clone();
        DestroyIcon(hIcon);
        return cloned;
    }

    private static GraphicsPath RoundedRect(Rectangle bounds, int radius)
    {
        int d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(nint hIcon);

    private void OnBalloonTipClicked(object? sender, EventArgs e)
    {
        DispatchUi(() => _shell.OpenSettings(SettingsTab.About));
    }

    private void OnUpdateStatusChanged(UpdateStatusSnapshot snap)
    {
        if (snap.State != UpdateCheckState.UpdateAvailable || snap.LatestRelease is null) return;
        string ver = snap.LatestRelease.LatestVersion;
        if (string.Equals(_lastBalloonVersion, ver, StringComparison.OrdinalIgnoreCase)) return;
        _lastBalloonVersion = ver;

        DispatchUi(() =>
        {
            try
            {
                _notifyIcon.ShowBalloonTip(
                    5000,
                    "TaoView 发现新版本",
                    $"v{ver} 已发布（当前 v{snap.CurrentVersion}），点击前往更新",
                    ToolTipIcon.Info);
            }
            catch { }
        });
    }

    public void Dispose()
    {
        _config.ConfigChanged -= SyncChecks;
        if (_updates is not null)
        {
            _updates.StatusChanged -= OnUpdateStatusChanged;
        }
        _notifyIcon.BalloonTipClicked -= OnBalloonTipClicked;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _appIcon.Dispose();
    }
}
