using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using TaoView.Models;
using TaoView.Native;

namespace TaoView.Services;

public sealed partial class WindowTrackerService
{
    private static readonly HashSet<string> ProtectedSystemProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "TaoView", "explorer", "dwm", "csrss", "winlogon", "svchost",
        "SearchHost", "ShellExperienceHost", "StartMenuExperienceHost", "ApplicationFrameHost",
        "System", "Idle", "smss", "services", "lsass", "sihost", "TextInputHost", "ctfmon"
    };

    internal readonly record struct QuitWindowDecision(
        IReadOnlyList<int> KillPids,
        IReadOnlyList<nint> CloseOnlyHwnds);

    public void ActivateOrToggleWindow(nint hwnd, Rect? dockIconScreenRectDip = null)
    {
        _snapshot.TryGetByHwnd(hwnd, out var item);
        if (item is not null && item.IsActive && !item.IsMinimized)
            MinimizeWindow(hwnd, dockIconScreenRectDip);
        else if (item is not null && item.IsMinimized)
            RestoreWindow(hwnd, dockIconScreenRectDip);
        else
        {
            _enumerator.FocusWindow(hwnd);
            _coordinator.ScheduleDelayedRefresh(120);
        }
    }

    public void ActivateOrToggleWindowGroup(IReadOnlyList<nint> hwnds, Rect? dockIconScreenRectDip = null)
    {
        if (hwnds is null || hwnds.Count == 0) return;

        var seen = new HashSet<nint>(hwnds.Count);
        var snapshot = _snapshot;
        var groupItems = new List<WindowItem>(hwnds.Count);

        for (int i = 0; i < hwnds.Count; i++)
        {
            nint h = hwnds[i];
            if (h == 0 || !seen.Add(h) || !_enumerator.IsWindowAliveAndVisible(h)) continue;
            groupItems.Add(snapshot.TryGetByHwnd(h, out var found) && found is not null
                ? found
                : new WindowItem { Hwnd = h });
        }

        if (groupItems.Count == 0) return;

        var decision = DockActivationPolicy.ChooseMultiWindowAction(groupItems, _enumerator.GetForegroundWindowInfo().Hwnd);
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
                _coordinator.ScheduleDelayedRefresh(120);
                break;
        }
    }

    public bool HasRunningBackgroundProcess(PinnedAppItem pinned) =>
        pinned is not null && !DockActivationPolicy.IsMultiWindowOrShellApp(pinned) && FindRunningProcessIdsForPin(pinned).Count > 0;

    public void ActivateOrLaunchPinnedApp(PinnedAppItem pinned, Rect? dockIconScreenRectDip = null)
    {
        if (pinned is null || string.IsNullOrWhiteSpace(pinned.ExecutablePath)) return;

        string pinKey = !string.IsNullOrWhiteSpace(pinned.Id) ? pinned.Id : pinned.ExecutablePath;
        if (!_inFlightPinActivations.TryAdd(pinKey, 0)) return;

        _ = Task.Run(async () =>
        {
            try
            {
                var liveVisible = _enumerator.EnumerateVisibleWindows(_config.Current.Dock.PinnedApps);
                var matchedVisible = new List<WindowItem>(4);
                for (int i = 0; i < liveVisible.Count; i++)
                    if (WindowIdentityHelper.IsPinnedAppMatch(pinned, liveVisible[i])) matchedVisible.Add(liveVisible[i]);

                if (matchedVisible.Count > 0)
                {
                    var action = DockActivationPolicy.ChooseMultiWindowAction(matchedVisible, _enumerator.GetForegroundWindowInfo().Hwnd);
                    var dispatcher = System.Windows.Application.Current?.Dispatcher;
                    Action runUi = () =>
                    {
                        if (action.Kind == DockWindowGroupActionKind.Minimize) MinimizeWindow(action.TargetHwnd, dockIconScreenRectDip);
                        else if (action.Kind == DockWindowGroupActionKind.Restore) RestoreWindow(action.TargetHwnd, dockIconScreenRectDip);
                        else if (action.Kind == DockWindowGroupActionKind.Activate) _enumerator.FocusWindow(action.TargetHwnd);
                    };
                    if (dispatcher is not null) _ = dispatcher.BeginInvoke(runUi);
                    else runUi();
                    _coordinator.ScheduleDelayedRefresh(120);
                    return;
                }

                if (DockActivationPolicy.IsMultiWindowOrShellApp(pinned))
                {
                    LaunchApp(pinned.ExecutablePath, pinned.Arguments);
                    return;
                }

                var runningPids = FindRunningProcessIdsForPin(pinned);
                if (runningPids.Count == 0)
                {
                    LaunchApp(pinned.ExecutablePath, pinned.Arguments);
                    return;
                }

                var aliases = DockActivationPolicy.GetEquivalentProcessNames(pinned);
                var localizedHints = DockActivationPolicy.BuildLocalizedHints(pinned);

                bool trayInvoked = false;
                if (_trayBridge is not null)
                {
                    var display = _primaryDisplayProvider?.Invoke() ?? DisplayHelper.GetPrimaryDisplay();
                    trayInvoked = _trayBridge.TryActivateTrayIconForApp(
                        item => DockActivationPolicy.MatchesRealTrayItem(pinned, aliases, localizedHints, item),
                        display);

                    if (trayInvoked && await WaitForTrayWokenWindowAsync(pinned).ConfigureAwait(false))
                        return;
                }

                bool hiddenRestored = false;
                nint hiddenHwnd = _enumerator.FindHiddenRestorableWindowForPids(runningPids, localizedHints);
                if (hiddenHwnd != 0 && _enumerator.RevealHiddenWindow(hiddenHwnd))
                {
                    _coordinator.ScheduleDelayedRefresh(120);
                    return;
                }

                if (DockActivationPolicy.ShouldFallbackLaunchWhenProcessRunning(pinned, trayInvoked, hiddenRestored))
                    LaunchApp(pinned.ExecutablePath, pinned.Arguments);
                else
                    RefreshNow();
            }
            catch { }
            finally
            {
                _coordinator.ScheduleOnce(260, () => _inFlightPinActivations.TryRemove(pinKey, out _));
            }
        });
    }

    private async Task<bool> WaitForTrayWokenWindowAsync(PinnedAppItem pinned)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(50));
        for (int attempt = 0; attempt < 9; attempt++)
        {
            if (_disposed || !await timer.WaitForNextTickAsync().ConfigureAwait(false)) return false;
            var afterTray = _enumerator.EnumerateVisibleWindows(_config.Current.Dock.PinnedApps);
            for (int i = 0; i < afterTray.Count; i++)
            {
                if (WindowIdentityHelper.IsPinnedAppMatch(pinned, afterTray[i]))
                {
                    _enumerator.FocusWindow(afterTray[i].Hwnd);
                    RefreshNow();
                    return true;
                }
            }
        }
        return false;
    }

    private static List<int> FindRunningProcessIdsForPin(PinnedAppItem pinned)
    {
        var pids = new List<int>(4);
        int selfPid = Environment.ProcessId;
        var candidateNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string alias in DockActivationPolicy.GetEquivalentProcessNames(pinned))
            if (!string.IsNullOrWhiteSpace(alias)) candidateNames.Add(alias);

        if (!string.IsNullOrWhiteSpace(pinned.ExecutablePath))
        {
            string stem = Path.GetFileNameWithoutExtension(pinned.ExecutablePath.Trim());
            if (!string.IsNullOrWhiteSpace(stem)) candidateNames.Add(stem);
        }

        var seenPids = new HashSet<int>();
        foreach (string procName in candidateNames)
        {
            Process[] matches;
            try { matches = Process.GetProcessesByName(procName); }
            catch { continue; }

            foreach (var proc in matches)
            {
                try
                {
                    int pid = proc.Id;
                    if (pid == selfPid || !seenPids.Add(pid)) continue;
                    string? exePath = WindowEnumerationInterop.TryGetProcessImagePathSafe(pid);
                    if (DockActivationPolicy.MatchesRunningProcess(pinned, proc.ProcessName, exePath))
                        pids.Add(pid);
                }
                catch { }
                finally { proc.Dispose(); }
            }
        }
        return pids;
    }

    public void MinimizeWindow(nint hwnd, Rect? dockIconScreenRectDip = null)
    {
        bool animated = _genie.TriggerMinimizeAnimation(hwnd, dockIconScreenRectDip, onStarted: () =>
        {
            _enumerator.MinimizeWindow(hwnd);
            _coordinator.ScheduleDelayedRefresh(160);
        });
        if (!animated) { _enumerator.MinimizeWindow(hwnd); _coordinator.ScheduleDelayedRefresh(160); }
    }

    public void RestoreWindow(nint hwnd, Rect? dockIconScreenRectDip = null)
    {
        bool animated = _genie.TriggerRestoreAnimation(hwnd, dockIconScreenRectDip, onCompleted: () =>
        {
            _enumerator.RestoreWindow(hwnd);
            _coordinator.ScheduleDelayedRefresh(120);
        });
        if (!animated) { _enumerator.RestoreWindow(hwnd); _coordinator.ScheduleDelayedRefresh(160); }
    }

    public void CloseWindow(nint hwnd)
    {
        _enumerator.CloseWindow(hwnd);
        _coordinator.ScheduleDelayedRefresh(250);
    }

    public void QuitRunningWindows(IReadOnlyList<nint> hwnds, bool isStandaloneApp = false)
    {
        if (hwnds is null || hwnds.Count == 0) return;

        var targetHwnds = new List<nint>(hwnds.Count);
        var targetSeen = new HashSet<nint>(hwnds.Count);
        for (int i = 0; i < hwnds.Count; i++)
            if (hwnds[i] != 0 && targetSeen.Add(hwnds[i])) targetHwnds.Add(hwnds[i]);
        if (targetHwnds.Count == 0) return;

        var snapshotWindows = _snapshot.Windows;
        var pidToName = new Dictionary<int, string>(snapshotWindows.Count);
        var hwndToPid = new Dictionary<nint, int>(snapshotWindows.Count + targetHwnds.Count);

        for (int i = 0; i < snapshotWindows.Count; i++)
        {
            var w = snapshotWindows[i];
            if (w.ProcessId <= 0) continue;
            hwndToPid[w.Hwnd] = w.ProcessId;
            if (!string.IsNullOrWhiteSpace(w.ProcessName)) pidToName[w.ProcessId] = w.ProcessName;
        }

        for (int i = 0; i < targetHwnds.Count; i++)
        {
            nint hwnd = targetHwnds[i];
            if (hwndToPid.ContainsKey(hwnd)) continue;
            WindowEnumerationInterop.GetWindowThreadProcessId(hwnd, out uint rawPid);
            if (rawPid == 0) continue;
            int pid = unchecked((int)rawPid);
            hwndToPid[hwnd] = pid;
            if (!pidToName.ContainsKey(pid))
            {
                string name = WindowEnumerationInterop.TryGetProcessName(pid);
                if (!string.IsNullOrEmpty(name)) pidToName[pid] = name;
            }
        }

        var decision = DecideQuitAction(targetHwnds, isStandaloneApp, snapshotWindows, hwndToPid, pidToName, Environment.ProcessId);
        for (int i = 0; i < decision.CloseOnlyHwnds.Count; i++)
            _enumerator.CloseWindow(decision.CloseOnlyHwnds[i]);

        if (decision.KillPids.Count > 0)
        {
            var pidsToKill = decision.KillPids.ToArray();
            _ = Task.Run(() =>
            {
                for (int i = 0; i < pidsToKill.Length; i++)
                {
                    try
                    {
                        using var proc = Process.GetProcessById(pidsToKill[i]);
                        if (IsProtectedSystemProcess(proc.ProcessName)) continue;
                        proc.Kill(entireProcessTree: true);
                    }
                    catch (Win32Exception) { }
                    catch (InvalidOperationException) { }
                    catch (ArgumentException) { }
                    catch { }
                }
                _coordinator.ScheduleDelayedRefresh(180);
            });
        }
        else if (decision.CloseOnlyHwnds.Count > 0)
        {
            _coordinator.ScheduleDelayedRefresh(220);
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
        HashSet<int>? pidsWithOtherVisibleWindows = null;

        if (isStandaloneApp && allVisibleWindows.Count > 0)
        {
            pidsWithOtherVisibleWindows = new HashSet<int>();
            for (int i = 0; i < allVisibleWindows.Count; i++)
            {
                var w = allVisibleWindows[i];
                if (w.ProcessId > 0 && !targetSet.Contains(w.Hwnd))
                    pidsWithOtherVisibleWindows.Add(w.ProcessId);
            }
        }

        var killPids = new List<int>();
        var killPidSet = new HashSet<int>();
        var closeOnly = new List<nint>();

        for (int i = 0; i < targetHwnds.Count; i++)
        {
            nint hwnd = targetHwnds[i];
            if (hwnd == 0) continue;
            if (!hwndToPid.TryGetValue(hwnd, out int pid) || pid <= 0 || pid == currentProcessId)
            {
                closeOnly.Add(hwnd);
                continue;
            }

            pidToProcessName.TryGetValue(pid, out string? procName);
            if (IsProtectedSystemProcess(procName) ||
                (pidsWithOtherVisibleWindows is not null && pidsWithOtherVisibleWindows.Contains(pid)))
            {
                closeOnly.Add(hwnd);
                continue;
            }

            if (killPidSet.Add(pid)) killPids.Add(pid);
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
                var psiApp = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
                psiApp.ArgumentList.Add(executablePath.Trim());
                Process.Start(psiApp);
                _coordinator.ScheduleDelayedRefresh(500);
                return;
            }

            if (string.IsNullOrWhiteSpace(arguments) &&
                Path.GetFileName(executablePath).Equals("explorer.exe", StringComparison.OrdinalIgnoreCase) &&
                _capabilityLauncher?.Invoke(ExtensionCapabilities.FileManager, null) == true)
            {
                _coordinator.ScheduleDelayedRefresh(500);
                return;
            }

            Process.Start(new ProcessStartInfo(executablePath)
            {
                Arguments = arguments ?? string.Empty,
                UseShellExecute = true
            });
            _coordinator.ScheduleDelayedRefresh(500);
        }
        catch { }
    }

    public bool TryActivateOrToggleByExecutable(string executablePath, string activationMode)
    {
        if (string.IsNullOrWhiteSpace(executablePath)) return false;
        string fullTarget = Path.GetFullPath(executablePath);
        string procName = Path.GetFileNameWithoutExtension(fullTarget);

        var live = _enumerator.EnumerateVisibleWindows(_config.Current.Dock.PinnedApps);
        var matched = new List<WindowItem>(4);
        for (int i = 0; i < live.Count; i++)
        {
            var w = live[i];
            if ((!string.IsNullOrWhiteSpace(w.ExecutablePath) &&
                 string.Equals(w.ExecutablePath, fullTarget, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrWhiteSpace(procName) &&
                 string.Equals(w.ProcessName, procName, StringComparison.OrdinalIgnoreCase)))
                matched.Add(w);
        }
        if (matched.Count == 0) return false;

        string normMode = ExtensionActivationModes.Normalize(activationMode);
        var hwnds = new List<nint>(matched.Count);
        WindowItem primary = matched[0];
        for (int i = 0; i < matched.Count; i++)
        {
            hwnds.Add(matched[i].Hwnd);
            if (matched[i].IsActive) primary = matched[i];
        }

        void RunUi()
        {
            if (normMode == ExtensionActivationModes.Toggle) ActivateOrToggleWindowGroup(hwnds);
            else if (primary.IsMinimized) RestoreWindow(primary.Hwnd);
            else _enumerator.FocusWindow(primary.Hwnd);
        }

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess()) dispatcher.BeginInvoke(RunUi);
        else RunUi();
        return true;
    }

    public void OpenSystemShortcut(PinnedItemKind kind)
    {
        switch (kind)
        {
            case PinnedItemKind.ThisPC:
                if (_capabilityActionInvoker?.Invoke(ExtensionCapabilities.FileManager, ExtensionActions.Open, null) == true) break;
                LaunchApp("explorer.exe", "shell:MyComputerFolder");
                break;
            case PinnedItemKind.RecycleBin:
                if (_capabilityActionInvoker?.Invoke(
                        ExtensionCapabilities.FileManager, ExtensionActions.Trash,
                        new Dictionary<string, string> { ["path"] = "shell:RecycleBinFolder" }) == true) break;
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
                    _capabilityLauncher?.Invoke(ExtensionCapabilities.FileManager, null) == true) break;
                LaunchApp("explorer.exe");
                break;
        }
    }
}
