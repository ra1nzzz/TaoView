using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Media;
using TaoView.Models;
using TaoView.Native;

namespace TaoView.Services;

public sealed class WindowTrackerService : IWindowTrackerService, IDisposable
{
    private readonly IConfigService _config;
    private readonly IWindowEnumerator _enumerator;
    private readonly IIconExtractor _iconExtractor;
    private readonly IGenieService _genie;
    private readonly Action<SettingsTab> _openSettingsAction;
    private readonly System.Threading.Timer _pollTimer;
    private int _refreshing;

    private IReadOnlyList<WindowItem> _runningWindows = Array.Empty<WindowItem>();
    private string _lastFingerprint = string.Empty;

    public IReadOnlyList<WindowItem> RunningWindows => _runningWindows;
    public event Action<IReadOnlyList<WindowItem>>? WindowsChanged;

    public WindowTrackerService(
        IConfigService config,
        IWindowEnumerator enumerator,
        IIconExtractor iconExtractor,
        IGenieService genie,
        Action<SettingsTab> openSettingsAction)
    {
        _config = config;
        _enumerator = enumerator;
        _iconExtractor = iconExtractor;
        _genie = genie;
        _openSettingsAction = openSettingsAction;

        _pollTimer = new System.Threading.Timer(_ => RefreshNow(), null, 200, 1500);
    }

    public void RefreshNow()
    {
        if (Interlocked.Exchange(ref _refreshing, 1) == 1) return;
        try
        {
            var list = _enumerator.EnumerateVisibleWindows(_config.Current.Dock.PinnedApps);
            string fingerprint = BuildFingerprint(list);
            if (fingerprint == _lastFingerprint)
            {
                return;
            }

            _lastFingerprint = fingerprint;
            _runningWindows = list;

            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher is not null && !dispatcher.CheckAccess())
            {
                dispatcher.BeginInvoke(() => WindowsChanged?.Invoke(list));
            }
            else
            {
                WindowsChanged?.Invoke(list);
            }
        }
        catch
        {
            // Keep polling resilient
        }
        finally
        {
            Interlocked.Exchange(ref _refreshing, 0);
        }
    }

    private static string BuildFingerprint(IReadOnlyList<WindowItem> list)
    {
        if (list.Count == 0) return string.Empty;
        var sb = new System.Text.StringBuilder(list.Count * 48);
        for (int i = 0; i < list.Count; i++)
        {
            var w = list[i];
            sb.Append(w.Hwnd.ToInt64())
              .Append('|').Append(w.IsActive ? '1' : '0')
              .Append(w.IsMinimized ? '1' : '0')
              .Append(w.IsMaximized ? '1' : '0')
              .Append(w.IsStandaloneApp ? '1' : '0')
              .Append('|').Append(w.PinnedId ?? string.Empty)
              .Append('|').Append(w.AppUserModelId ?? string.Empty)
              .Append('|').Append(w.AppDisplayName ?? string.Empty)
              .Append('|').Append(w.Title)
              .Append('\n');
        }
        return sb.ToString();
    }

    public void ActivateOrToggleWindow(nint hwnd, Rect? dockIconScreenRectDip = null)
    {
        var item = _runningWindows.FirstOrDefault(w => w.Hwnd == hwnd);
        if (item is not null && item.IsActive && !item.IsMinimized)
        {
            MinimizeWindow(hwnd, dockIconScreenRectDip);
        }
        else if (item is not null && item.IsMinimized)
        {
            RestoreWindow(hwnd, dockIconScreenRectDip);
        }
        else
        {
            _enumerator.FocusWindow(hwnd);
            Task.Delay(120).ContinueWith(_ => RefreshNow());
        }
    }

    public void MinimizeWindow(nint hwnd, Rect? dockIconScreenRectDip = null)
    {
        _genie.TriggerMinimizeAnimation(hwnd, dockIconScreenRectDip);
        _enumerator.MinimizeWindow(hwnd);
        Task.Delay(180).ContinueWith(_ => RefreshNow());
    }

    public void RestoreWindow(nint hwnd, Rect? dockIconScreenRectDip = null)
    {
        _genie.TriggerRestoreAnimation(hwnd, dockIconScreenRectDip);
        _enumerator.RestoreWindow(hwnd);
        Task.Delay(180).ContinueWith(_ => RefreshNow());
    }

    public void CloseWindow(nint hwnd)
    {
        _enumerator.CloseWindow(hwnd);
        Task.Delay(250).ContinueWith(_ => RefreshNow());
    }

    public void LaunchApp(string executablePath, string? arguments = null)
    {
        if (string.IsNullOrWhiteSpace(executablePath)) return;
        try
        {
            if (executablePath.StartsWith("shell:AppsFolder\\", StringComparison.OrdinalIgnoreCase))
            {
                var psiApp = new ProcessStartInfo("explorer.exe")
                {
                    UseShellExecute = false
                };
                psiApp.ArgumentList.Add(executablePath.Trim());
                Process.Start(psiApp);
                Task.Delay(500).ContinueWith(_ => RefreshNow());
                return;
            }

            var psi = new ProcessStartInfo(executablePath)
            {
                Arguments = arguments ?? string.Empty,
                UseShellExecute = true
            };
            Process.Start(psi);
            Task.Delay(500).ContinueWith(_ => RefreshNow());
        }
        catch
        {
            // Ignore failed launches
        }
    }

    public void OpenSystemShortcut(PinnedItemKind kind)
    {
        switch (kind)
        {
            case PinnedItemKind.ThisPC:
                LaunchApp("explorer.exe", "shell:MyComputerFolder");
                break;
            case PinnedItemKind.RecycleBin:
                LaunchApp("explorer.exe", "shell:RecycleBinFolder");
                break;
            case PinnedItemKind.WindowsSettings:
                LaunchApp("ms-settings:");
                break;
            case PinnedItemKind.Settings:
                _openSettingsAction(SettingsTab.General);
                break;
            case PinnedItemKind.Folder:
                LaunchApp("explorer.exe");
                break;
        }
    }

    public PinnedAppItem? PickApplicationExecutable()
    {
        using var dlg = new OpenFileDialog
        {
            Title = "选择要固定到 TaoView Dock 的应用程序",
            Filter = "应用程序与快捷方式 (*.exe;*.lnk)|*.exe;*.lnk|所有文件 (*.*)|*.*",
            CheckFileExists = true
        };

        if (dlg.ShowDialog() != DialogResult.OK) return null;

        string path = dlg.FileName;
        string name = Path.GetFileNameWithoutExtension(path);
        string exePath = path;
        string? arguments = null;
        string? iconPath = null;
        string? aumid = null;

        if (path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            var shortcut = _iconExtractor.ResolveShortcutDetailed(path);
            if (shortcut is not null)
            {
                if (!string.IsNullOrWhiteSpace(shortcut.Value.AppUserModelId))
                    aumid = shortcut.Value.AppUserModelId;
                if (!string.IsNullOrWhiteSpace(shortcut.Value.TargetPath))
                    exePath = shortcut.Value.TargetPath;
                if (!string.IsNullOrWhiteSpace(shortcut.Value.Arguments))
                    arguments = shortcut.Value.Arguments;
                if (!string.IsNullOrWhiteSpace(shortcut.Value.IconLocation))
                    iconPath = shortcut.Value.IconLocation;
            }
        }

        return new PinnedAppItem
        {
            Id = "pin-" + Guid.NewGuid().ToString("N")[..8],
            Name = name,
            ExecutablePath = exePath,
            Arguments = arguments,
            IconPath = iconPath,
            AppUserModelId = aumid,
            Kind = PinnedItemKind.App
        };
    }

    public ImageSource? GetIconForPath(string path, int preferredSize = 128)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (path.Equals("ms-settings:", StringComparison.OrdinalIgnoreCase))
            return _iconExtractor.ExtractWindowsSettingsIcon();
        if (path.Equals("shell:MyComputerFolder", StringComparison.OrdinalIgnoreCase))
            return _iconExtractor.ExtractShellFolderIcon(PinnedItemKind.ThisPC);
        if (path.Equals("shell:RecycleBinFolder", StringComparison.OrdinalIgnoreCase))
            return _iconExtractor.ExtractShellFolderIcon(PinnedItemKind.RecycleBin);

        int capped = Math.Clamp(preferredSize, 32, 128);
        const string appsFolderPrefix = "shell:AppsFolder\\";
        if (path.StartsWith(appsFolderPrefix, StringComparison.OrdinalIgnoreCase))
        {
            string aumid = path[appsFolderPrefix.Length..].Trim();
            if (!string.IsNullOrEmpty(aumid))
                return _iconExtractor.ExtractAppUserModelIcon(aumid, capped);
        }

        if (path.Contains(',') ||
            path.EndsWith(".ico", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
        {
            var resIcon = _iconExtractor.ExtractIconFromResource(path, capped);
            if (resIcon is not null) return resIcon;
        }

        return _iconExtractor.ExtractIcon(path, capped);
    }

    public ImageSource? GetWindowsSettingsIcon() => _iconExtractor.ExtractWindowsSettingsIcon();

    public double MeasureIconFillRatio(ImageSource? icon) => _iconExtractor.MeasureIconFillRatio(icon);

    public bool NeedsOpticalBackplate(ImageSource? icon) => _iconExtractor.MeasureIconFillRatio(icon) < 0.72;

    public void Dispose() => _pollTimer.Dispose();
}
