using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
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
    private readonly ITrayBridge? _trayBridge;
    private readonly Func<DisplayInfo>? _primaryDisplayProvider;
    private readonly Func<string, string?, bool>? _capabilityLauncher;
    private readonly Func<string, string, IReadOnlyDictionary<string, string>?, bool>? _capabilityActionInvoker;
    private readonly System.Threading.Timer _pollTimer;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _inFlightPinActivations = new(StringComparer.OrdinalIgnoreCase);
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
        Action<SettingsTab> openSettingsAction,
        ITrayBridge? trayBridge = null,
        Func<DisplayInfo>? primaryDisplayProvider = null,
        Func<string, string?, bool>? capabilityLauncher = null,
        Func<string, string, IReadOnlyDictionary<string, string>?, bool>? capabilityActionInvoker = null)
    {
        _config = config;
        _enumerator = enumerator;
        _iconExtractor = iconExtractor;
        _genie = genie;
        _openSettingsAction = openSettingsAction;
        _trayBridge = trayBridge;
        _primaryDisplayProvider = primaryDisplayProvider;
        _capabilityLauncher = capabilityLauncher;
        _capabilityActionInvoker = capabilityActionInvoker;

        _pollTimer = new System.Threading.Timer(_ => RefreshNow(), null, 200, 4000);
    }

    public void RefreshNow(bool force)
    {
        if (force)
        {
            _lastFingerprint = string.Empty;
        }
        RefreshNow();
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

    public bool IsWindowAliveAndVisible(nint hwnd) => _enumerator.IsWindowAliveAndVisible(hwnd);

    public void ActivateOrToggleWindowGroup(IReadOnlyList<nint> hwnds, Rect? dockIconScreenRectDip = null)
    {
        if (hwnds is null || hwnds.Count == 0) return;

        var aliveHwnds = hwnds.Where(h => _enumerator.IsWindowAliveAndVisible(h)).Distinct().ToList();
        if (aliveHwnds.Count == 0) return;

        var snapshot = _runningWindows;
        var groupItems = new List<WindowItem>(aliveHwnds.Count);
        foreach (nint h in aliveHwnds)
        {
            var found = snapshot.FirstOrDefault(w => w.Hwnd == h);
            if (found is not null)
                groupItems.Add(found);
            else
                groupItems.Add(new WindowItem { Hwnd = h });
        }

        nint fgHwnd = _enumerator.GetForegroundWindowInfo().Hwnd;
        var decision = DockActivationPolicy.ChooseMultiWindowAction(groupItems, fgHwnd);
        switch (decision.Kind)
        {
            case DockWindowGroupActionKind.Minimize:
                MinimizeWindow(decision.TargetHwnd, dockIconScreenRectDip);
                break;
            case DockWindowGroupActionKind.Restore:
                RestoreWindow(decision.TargetHwnd, dockIconScreenRectDip);
                break;
            case DockWindowGroupActionKind.Activate:
                _enumerator.FocusWindow(decision.TargetHwnd);
                Task.Delay(120).ContinueWith(_ => RefreshNow());
                break;
        }
    }

    public bool HasRunningBackgroundProcess(PinnedAppItem pinned)
    {
        if (pinned is null || DockActivationPolicy.IsMultiWindowOrShellApp(pinned))
            return false;
        return FindRunningProcessIdsForPin(pinned).Count > 0;
    }

    public void ActivateOrLaunchPinnedApp(PinnedAppItem pinned, Rect? dockIconScreenRectDip = null)
    {
        if (pinned is null || string.IsNullOrWhiteSpace(pinned.ExecutablePath)) return;

        string pinKey = !string.IsNullOrWhiteSpace(pinned.Id) ? pinned.Id : pinned.ExecutablePath;
        if (!_inFlightPinActivations.TryAdd(pinKey, 0))
            return;

        _ = Task.Run(() =>
        {
            try
            {
                // 1. Live visible window check (eliminates 1.5s poll staleness)
                var liveVisible = _enumerator.EnumerateVisibleWindows(_config.Current.Dock.PinnedApps);
                var matchedVisible = liveVisible.Where(w => WindowIdentityHelper.IsPinnedAppMatch(pinned, w)).ToList();
                if (matchedVisible.Count > 0)
                {
                    var fg = _enumerator.GetForegroundWindowInfo().Hwnd;
                    var action = DockActivationPolicy.ChooseMultiWindowAction(matchedVisible, fg);
                    var dispatcher = System.Windows.Application.Current?.Dispatcher;
                    Action runUi = () =>
                    {
                        switch (action.Kind)
                        {
                            case DockWindowGroupActionKind.Minimize:
                                MinimizeWindow(action.TargetHwnd, dockIconScreenRectDip);
                                break;
                            case DockWindowGroupActionKind.Restore:
                                RestoreWindow(action.TargetHwnd, dockIconScreenRectDip);
                                break;
                            case DockWindowGroupActionKind.Activate:
                                _enumerator.FocusWindow(action.TargetHwnd);
                                break;
                        }
                    };
                    if (dispatcher is not null) dispatcher.BeginInvoke(runUi);
                    else runUi();
                    Thread.Sleep(120);
                    RefreshNow();
                    return;
                }

                // 2. Multi-window / shell / browser apps always open a new window when 0 windows are visible
                if (DockActivationPolicy.IsMultiWindowOrShellApp(pinned))
                {
                    LaunchApp(pinned.ExecutablePath, pinned.Arguments);
                    return;
                }

                // 3. Check if a matching process is ALREADY running (minimized to tray / background)
                var runningPids = FindRunningProcessIdsForPin(pinned);
                if (runningPids.Count == 0)
                {
                    LaunchApp(pinned.ExecutablePath, pinned.Arguments);
                    return;
                }

                var aliases = DockActivationPolicy.GetEquivalentProcessNames(pinned);
                var localizedHints = DockActivationPolicy.BuildLocalizedHints(pinned);

                // 3a. Preferred wake path: invoke the app's real native System Tray icon via UIA (alpha=0 invisible, 0% taskbar flash!)
                bool trayInvoked = false;
                if (_trayBridge is not null)
                {
                    var display = _primaryDisplayProvider?.Invoke() ?? DisplayHelper.GetPrimaryDisplay();
                    trayInvoked = _trayBridge.TryActivateTrayIconForApp(
                        item => DockActivationPolicy.MatchesRealTrayItem(pinned, aliases, localizedHints, item),
                        display);

                    if (trayInvoked)
                    {
                        // Wait briefly for the woken window to surface and focus it cleanly
                        for (int i = 0; i < 9; i++)
                        {
                            Thread.Sleep(50);
                            var afterTray = _enumerator.EnumerateVisibleWindows(_config.Current.Dock.PinnedApps);
                            var woke = afterTray.FirstOrDefault(w => WindowIdentityHelper.IsPinnedAppMatch(pinned, w));
                            if (woke is not null)
                            {
                                _enumerator.FocusWindow(woke.Hwnd);
                                RefreshNow();
                                return;
                            }
                        }
                    }
                }

                // 3b. Fallback wake path: restore a high-confidence hidden top-level main window directly
                bool hiddenRestored = false;
                nint hiddenHwnd = _enumerator.FindHiddenRestorableWindowForPids(runningPids, localizedHints);
                if (hiddenHwnd != 0)
                {
                    hiddenRestored = _enumerator.RevealHiddenWindow(hiddenHwnd);
                    if (hiddenRestored)
                    {
                        Thread.Sleep(120);
                        RefreshNow();
                        return;
                    }
                }

                // 3c. Safety gate: NEVER blindly launch a second Weixin/WeChat/QQ/tray-resident instance (prevents new login window!)
                if (DockActivationPolicy.ShouldFallbackLaunchWhenProcessRunning(pinned, trayInvoked, hiddenRestored))
                {
                    LaunchApp(pinned.ExecutablePath, pinned.Arguments);
                }
                else
                {
                    RefreshNow();
                }
            }
            catch { }
            finally
            {
                // Short cooldown prevents accidental double-click from racing with tray wake-up
                Thread.Sleep(260);
                _inFlightPinActivations.TryRemove(pinKey, out _);
            }
        });
    }

    private static List<int> FindRunningProcessIdsForPin(PinnedAppItem pinned)
    {
        var pids = new List<int>();
        int selfPid = Environment.ProcessId;
        try
        {
            foreach (var proc in Process.GetProcesses())
            {
                try
                {
                    if (proc.Id == selfPid) continue;
                    string? exePath = TryGetProcessImagePathSafe(proc.Id);
                    if (DockActivationPolicy.MatchesRunningProcess(pinned, proc.ProcessName, exePath))
                    {
                        pids.Add(proc.Id);
                    }
                }
                catch { }
                finally { proc.Dispose(); }
            }
        }
        catch { }
        return pids;
    }

    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(nint hProcess, uint dwFlags, System.Text.StringBuilder lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint hObject);

    private static string? TryGetProcessImagePathSafe(int pid)
    {
        nint h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, unchecked((uint)pid));
        if (h == 0) return null;
        try
        {
            var sb = new System.Text.StringBuilder(520);
            uint len = (uint)sb.Capacity;
            return QueryFullProcessImageNameW(h, 0, sb, ref len) ? sb.ToString() : null;
        }
        catch { return null; }
        finally { CloseHandle(h); }
    }

    public void MinimizeWindow(nint hwnd, Rect? dockIconScreenRectDip = null)
    {
        bool animated = _genie.TriggerMinimizeAnimation(
            hwnd,
            dockIconScreenRectDip,
            onStarted: () =>
            {
                _enumerator.MinimizeWindow(hwnd);
                Task.Delay(160).ContinueWith(_ => RefreshNow());
            });

        if (!animated)
        {
            _enumerator.MinimizeWindow(hwnd);
            Task.Delay(160).ContinueWith(_ => RefreshNow());
        }
    }

    public void RestoreWindow(nint hwnd, Rect? dockIconScreenRectDip = null)
    {
        bool animated = _genie.TriggerRestoreAnimation(
            hwnd,
            dockIconScreenRectDip,
            onCompleted: () =>
            {
                _enumerator.RestoreWindow(hwnd);
                Task.Delay(120).ContinueWith(_ => RefreshNow());
            });

        if (!animated)
        {
            _enumerator.RestoreWindow(hwnd);
            Task.Delay(160).ContinueWith(_ => RefreshNow());
        }
    }

    private static readonly HashSet<string> ProtectedSystemProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "TaoView", "explorer", "dwm", "csrss", "winlogon", "svchost",
        "SearchHost", "ShellExperienceHost", "StartMenuExperienceHost", "ApplicationFrameHost",
        "System", "Idle", "smss", "services", "lsass", "sihost", "TextInputHost", "ctfmon"
    };

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    internal readonly record struct QuitWindowDecision(
        IReadOnlyList<int> KillPids,
        IReadOnlyList<nint> CloseOnlyHwnds);

    public void CloseWindow(nint hwnd)
    {
        _enumerator.CloseWindow(hwnd);
        Task.Delay(250).ContinueWith(_ => RefreshNow());
    }

    public void QuitRunningWindows(IReadOnlyList<nint> hwnds, bool isStandaloneApp = false)
    {
        if (hwnds is null || hwnds.Count == 0) return;

        var targetHwnds = hwnds.Where(h => h != 0).Distinct().ToList();
        if (targetHwnds.Count == 0) return;

        // Snapshot current windows & resolve any missing PIDs via Win32 GetWindowThreadProcessId
        var snapshot = _runningWindows.ToList();
        var pidToName = new Dictionary<int, string>();
        var hwndToPid = new Dictionary<nint, int>();

        foreach (var w in snapshot)
        {
            if (w.ProcessId > 0)
            {
                hwndToPid[w.Hwnd] = w.ProcessId;
                if (!string.IsNullOrWhiteSpace(w.ProcessName))
                    pidToName[w.ProcessId] = w.ProcessName;
            }
        }

        foreach (nint hwnd in targetHwnds)
        {
            if (hwndToPid.ContainsKey(hwnd)) continue;
            GetWindowThreadProcessId(hwnd, out uint rawPid);
            if (rawPid == 0) continue;
            int pid = unchecked((int)rawPid);
            hwndToPid[hwnd] = pid;
            if (!pidToName.ContainsKey(pid))
            {
                try
                {
                    using var p = Process.GetProcessById(pid);
                    pidToName[pid] = p.ProcessName;
                }
                catch { }
            }
        }

        var decision = DecideQuitAction(
            targetHwnds,
            isStandaloneApp,
            snapshot,
            hwndToPid,
            pidToName,
            Environment.ProcessId);

        foreach (nint closeHwnd in decision.CloseOnlyHwnds)
        {
            _enumerator.CloseWindow(closeHwnd);
        }

        if (decision.KillPids.Count > 0)
        {
            var pidsToKill = decision.KillPids.ToArray();
            _ = Task.Run(() =>
            {
                foreach (int pid in pidsToKill)
                {
                    try
                    {
                        using var proc = Process.GetProcessById(pid);
                        if (IsProtectedSystemProcess(proc.ProcessName)) continue;
                        proc.Kill(entireProcessTree: true);
                    }
                    catch (Win32Exception) { }
                    catch (InvalidOperationException) { }
                    catch (ArgumentException) { }
                    catch { }
                }
                Thread.Sleep(180);
                RefreshNow();
            });
        }
        else if (decision.CloseOnlyHwnds.Count > 0)
        {
            Task.Delay(220).ContinueWith(_ => RefreshNow());
        }
    }

    internal static bool IsProtectedSystemProcess(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return true;
        string normalized = processName.Trim();
        if (normalized.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            normalized = normalized[..^4];
        return normalized.Length == 0 || ProtectedSystemProcesses.Contains(normalized);
    }

    internal static QuitWindowDecision DecideQuitAction(
        IReadOnlyList<nint> targetHwnds,
        bool isStandaloneApp,
        IReadOnlyList<WindowItem> allVisibleWindows,
        IReadOnlyDictionary<nint, int> hwndToPid,
        IReadOnlyDictionary<int, string> pidToProcessName,
        int currentProcessId)
    {
        var targetSet = new HashSet<nint>(targetHwnds);
        var killPids = new List<int>();
        var killPidSet = new HashSet<int>();
        var closeOnly = new List<nint>();

        foreach (nint hwnd in targetHwnds)
        {
            if (hwnd == 0) continue;
            if (!hwndToPid.TryGetValue(hwnd, out int pid) || pid <= 0 || pid == currentProcessId)
            {
                closeOnly.Add(hwnd);
                continue;
            }

            pidToProcessName.TryGetValue(pid, out string? procName);
            if (IsProtectedSystemProcess(procName))
            {
                closeOnly.Add(hwnd);
                continue;
            }

            // Shared-host PWA protection: if standalone PWA shares PID with another visible window outside targetSet
            // (e.g. Muse PWA sharing msedge.exe with regular Edge tabs), fall back to WM_CLOSE only.
            if (isStandaloneApp &&
                allVisibleWindows.Any(w => w.ProcessId == pid && !targetSet.Contains(w.Hwnd)))
            {
                closeOnly.Add(hwnd);
                continue;
            }

            if (killPidSet.Add(pid))
            {
                killPids.Add(pid);
            }
        }

        return new QuitWindowDecision(killPids, closeOnly);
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

            if (string.IsNullOrWhiteSpace(arguments) &&
                Path.GetFileName(executablePath).Equals("explorer.exe", StringComparison.OrdinalIgnoreCase) &&
                _capabilityLauncher?.Invoke(ExtensionCapabilities.FileManager, null) == true)
            {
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

    public bool TryActivateOrToggleByExecutable(string executablePath, string activationMode)
    {
        if (string.IsNullOrWhiteSpace(executablePath)) return false;
        string fullTarget = Path.GetFullPath(executablePath);
        string procName = Path.GetFileNameWithoutExtension(fullTarget);

        var live = _enumerator.EnumerateVisibleWindows(_config.Current.Dock.PinnedApps);
        var matched = live.Where(w =>
            (!string.IsNullOrWhiteSpace(w.ExecutablePath) &&
             string.Equals(w.ExecutablePath, fullTarget, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrWhiteSpace(procName) &&
             string.Equals(w.ProcessName, procName, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        if (matched.Count == 0) return false;

        string normMode = ExtensionActivationModes.Normalize(activationMode);
        var hwnds = matched.Select(m => m.Hwnd).ToList();
        var primary = matched.FirstOrDefault(m => m.IsActive) ?? matched[0];

        void RunUi()
        {
            if (normMode == ExtensionActivationModes.Toggle)
            {
                ActivateOrToggleWindowGroup(hwnds);
            }
            else if (primary.IsMinimized)
            {
                RestoreWindow(primary.Hwnd);
            }
            else
            {
                _enumerator.FocusWindow(primary.Hwnd);
            }
        }

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
            dispatcher.BeginInvoke(RunUi);
        else
            RunUi();

        return true;
    }

    public void OpenSystemShortcut(PinnedItemKind kind)
    {
        switch (kind)
        {
            case PinnedItemKind.ThisPC:
                if (_capabilityActionInvoker?.Invoke(
                        ExtensionCapabilities.FileManager,
                        ExtensionActions.Open,
                        new Dictionary<string, string> { ["path"] = "shell:MyComputerFolder" }) == true)
                    break;
                LaunchApp("explorer.exe", "shell:MyComputerFolder");
                break;
            case PinnedItemKind.RecycleBin:
                if (_capabilityActionInvoker?.Invoke(
                        ExtensionCapabilities.FileManager,
                        ExtensionActions.Trash,
                        new Dictionary<string, string> { ["path"] = "shell:RecycleBinFolder" }) == true)
                    break;
                LaunchApp("explorer.exe", "shell:RecycleBinFolder");
                break;
            case PinnedItemKind.WindowsSettings:
                LaunchApp("ms-settings:");
                break;
            case PinnedItemKind.Settings:
                _openSettingsAction(SettingsTab.General);
                break;
            case PinnedItemKind.Folder:
                if (_capabilityActionInvoker?.Invoke(ExtensionCapabilities.FileManager, ExtensionActions.Open, null) == true ||
                    _capabilityLauncher?.Invoke(ExtensionCapabilities.FileManager, null) == true)
                    break;
                LaunchApp("explorer.exe");
                break;
        }
    }

    public PinnedAppItem? PickApplicationExecutable()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择要固定到 TaoView Dock 的应用程序",
            Filter = "应用程序与快捷方式 (*.exe;*.lnk)|*.exe;*.lnk|所有文件 (*.*)|*.*",
            CheckFileExists = true
        };

        if (dlg.ShowDialog() != true) return null;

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

    public void InvalidateShellIcon(PinnedItemKind kind) => _iconExtractor.InvalidateShellFolderIcon(kind);

    public double MeasureIconFillRatio(ImageSource? icon) => _iconExtractor.MeasureIconFillRatio(icon);

    public bool NeedsOpticalBackplate(ImageSource? icon) => _iconExtractor.MeasureIconFillRatio(icon) < 0.72;

    public void Dispose() => _pollTimer.Dispose();
}
