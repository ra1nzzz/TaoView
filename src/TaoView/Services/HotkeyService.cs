using TaoView.Models;
using TaoView.Native;

namespace TaoView.Services;

/// <summary>
/// Manages persistent global keyboard shortcuts via Win32 RegisterHotKey (zero global hooks, 0% idle CPU).
/// Validates conflicts both internally and against external apps, persists canonical shortcuts to config.json,
/// and unconditionally unregisters all hotkeys on shutdown.
/// </summary>
public sealed class HotkeyService : IHotkeyService, IDisposable
{
    private sealed record ActionDescriptor(
        int HotkeyId,
        string ActionId,
        string DisplayName,
        string Description,
        string Category,
        string DefaultShortcut,
        Func<HotkeysSettings, string> Getter,
        Action<HotkeysSettings, string> Setter);

    private static readonly ActionDescriptor[] Descriptors =
    {
        new(
            101,
            HotkeyActionIds.DesktopPrevPage,
            "桌面上一页",
            "向左翻页",
            "桌面翻页",
            "Ctrl+Alt+Left",
            h => h.DesktopPrevPage,
            (h, v) => h.DesktopPrevPage = v),
        new(
            102,
            HotkeyActionIds.DesktopNextPage,
            "桌面下一页",
            "向右翻页",
            "桌面翻页",
            "Ctrl+Alt+Right",
            h => h.DesktopNextPage,
            (h, v) => h.DesktopNextPage = v),
        new(
            103,
            HotkeyActionIds.OpenSettings,
            "打开设置中心",
            "呼出设置",
            "快捷操作",
            string.Empty,
            h => h.OpenSettings,
            (h, v) => h.OpenSettings = v),
        new(
            104,
            HotkeyActionIds.ToggleDesktopSearch,
            "桌面搜索",
            "聚焦检索",
            "快捷操作",
            string.Empty,
            h => h.ToggleDesktopSearch,
            (h, v) => h.ToggleDesktopSearch = v),
        new(
            105,
            HotkeyActionIds.ToggleNativeDesktopIcons,
            "切换原生桌面图标",
            "显隐原生图标",
            "快捷操作",
            string.Empty,
            h => h.ToggleNativeDesktopIcons,
            (h, v) => h.ToggleNativeDesktopIcons = v),
        new(
            106,
            HotkeyActionIds.OptimizeMemory,
            "一键内存加速",
            "释放工作集内存",
            "系统维护",
            string.Empty,
            h => h.OptimizeMemory,
            (h, v) => h.OptimizeMemory = v),
        new(
            107,
            HotkeyActionIds.OpenTaskManager,
            "打开任务管理器",
            "任务管理器 / Argus",
            "系统维护",
            string.Empty,
            h => h.OpenTaskManager,
            (h, v) => h.OpenTaskManager = v)
    };

    private readonly IConfigService _config;
    private readonly IShellCoordinator _shell;
    private readonly ISystemMonitorService _systemMonitor;
    private readonly GlobalHotkeyManager _manager;
    private readonly object _lock = new();
    private readonly Dictionary<string, HotkeyBindingInfo> _bindings = new(StringComparer.OrdinalIgnoreCase);

    private bool _recordingPaused;
    private bool _internalUpdating;
    private bool _disposed;

    public event Action<IReadOnlyList<HotkeyBindingInfo>>? BindingsChanged;
    public event Action<string>? ActionTriggered;

    public HotkeyService(
        IConfigService config,
        IShellCoordinator shell,
        ISystemMonitorService systemMonitor)
    {
        _config = config;
        _shell = shell;
        _systemMonitor = systemMonitor;
        _manager = new GlobalHotkeyManager();
        _manager.HotkeyPressed += OnHotkeyPressed;
        _config.ConfigChanged += OnExternalConfigChanged;

        ApplyAllFromConfig();
    }

    private void OnExternalConfigChanged(TaoViewConfig cfg)
    {
        if (_disposed || _internalUpdating || _recordingPaused) return;
        bool changed;
        lock (_lock)
        {
            changed = Descriptors.Any(d =>
                !_bindings.TryGetValue(d.ActionId, out var existing) ||
                !string.Equals(existing.Shortcut, d.Getter(cfg.Hotkeys)?.Trim() ?? string.Empty, StringComparison.OrdinalIgnoreCase));
        }
        if (changed) ApplyAllFromConfig();
    }

    public IReadOnlyList<HotkeyBindingInfo> GetAllBindings()
    {
        lock (_lock)
        {
            return Descriptors
                .Select(d => _bindings.TryGetValue(d.ActionId, out var b)
                    ? b
                    : BuildInfo(d, d.Getter(_config.Current.Hotkeys), HotkeyRegistrationStatus.Disabled, "未启用"))
                .ToList();
        }
    }

    public string FormatDisplayShortcut(string? shortcut) => GlobalHotkeyManager.FormatDisplay(shortcut);

    public void SetRecordingPaused(bool paused)
    {
        lock (_lock)
        {
            if (_disposed || _recordingPaused == paused) return;
            _recordingPaused = paused;
            if (paused)
            {
                _manager.UnregisterAll();
            }
            else
            {
                ApplyAllLocked();
            }
        }
    }

    public HotkeyUpdateResult UpdateBinding(string actionId, string? shortcut)
    {
        var desc = Descriptors.FirstOrDefault(d => d.ActionId.Equals(actionId, StringComparison.OrdinalIgnoreCase));
        if (desc is null)
        {
            return new HotkeyUpdateResult
            {
                Succeeded = false,
                Status = HotkeyRegistrationStatus.Invalid,
                Message = $"未知快捷键动作：{actionId}"
            };
        }

        // Parse & validate first
        if (!GlobalHotkeyManager.TryParseShortcut(shortcut, out uint mods, out uint vk, out string canonical, out string display, out string parseError))
        {
            return new HotkeyUpdateResult
            {
                Succeeded = false,
                Status = HotkeyRegistrationStatus.Invalid,
                Message = parseError,
                Binding = GetBinding(desc.ActionId)
            };
        }

        IReadOnlyList<HotkeyBindingInfo> snapshot;
        HotkeyBindingInfo updated;

        lock (_lock)
        {
            // Clearing shortcut -> always succeeds
            if (string.IsNullOrEmpty(canonical))
            {
                _manager.Unregister(desc.HotkeyId);
                _internalUpdating = true;
                try { _config.Update(cfg => desc.Setter(cfg.Hotkeys, string.Empty)); }
                finally { _internalUpdating = false; }
                updated = BuildInfo(desc, string.Empty, HotkeyRegistrationStatus.Disabled, "未启用");
                _bindings[desc.ActionId] = updated;
                snapshot = SnapshotLocked();
            }
            else
            {
                // Check conflict against other TaoView actions first
                var dup = Descriptors.FirstOrDefault(other =>
                    !other.ActionId.Equals(desc.ActionId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(other.Getter(_config.Current.Hotkeys), canonical, StringComparison.OrdinalIgnoreCase));

                if (dup is not null)
                {
                    return new HotkeyUpdateResult
                    {
                        Succeeded = false,
                        Status = HotkeyRegistrationStatus.Conflict,
                        Message = $"快捷键 {display} 已被「{dup.DisplayName}」占用",
                        Binding = GetBindingLocked(desc.ActionId)
                    };
                }

                string previousShortcut = desc.Getter(_config.Current.Hotkeys);
                bool wasPaused = _recordingPaused;

                // Temporarily unregister this action's previous key so updating/re-testing works cleanly
                _manager.Unregister(desc.HotkeyId);

                bool registered = _manager.TryRegister(desc.HotkeyId, mods, vk, out int win32Err);
                if (!registered)
                {
                    // Restore previous binding if we are not paused
                    if (!wasPaused &&
                        !string.IsNullOrWhiteSpace(previousShortcut) &&
                        GlobalHotkeyManager.TryParseShortcut(previousShortcut, out uint prevMods, out uint prevVk, out _, out _, out _))
                    {
                        _manager.TryRegister(desc.HotkeyId, prevMods, prevVk, out _);
                    }

                    string msg = GlobalHotkeyManager.IsConflictError(win32Err)
                        ? $"快捷键 {display} 已被其他应用占用，请更换组合键"
                        : $"无法注册快捷键 {display}（系统错误码 {win32Err}）";

                    return new HotkeyUpdateResult
                    {
                        Succeeded = false,
                        Status = HotkeyRegistrationStatus.Conflict,
                        Message = msg,
                        Binding = GetBindingLocked(desc.ActionId)
                    };
                }

                // If caller left recording paused, unregister again until SetRecordingPaused(false)
                if (wasPaused)
                {
                    _manager.Unregister(desc.HotkeyId);
                }

                _internalUpdating = true;
                try { _config.Update(cfg => desc.Setter(cfg.Hotkeys, canonical)); }
                finally { _internalUpdating = false; }
                updated = BuildInfo(desc, canonical, HotkeyRegistrationStatus.Registered, "已生效");
                _bindings[desc.ActionId] = updated;
                snapshot = SnapshotLocked();
            }
        }

        NotifyBindingsChanged(snapshot);
        return new HotkeyUpdateResult
        {
            Succeeded = true,
            Status = updated.Status,
            Message = updated.Status == HotkeyRegistrationStatus.Disabled ? "已清除快捷键" : $"已绑定 {updated.DisplayShortcut}",
            Binding = updated
        };
    }

    public IReadOnlyList<HotkeyBindingInfo> ResetDefaults()
    {
        IReadOnlyList<HotkeyBindingInfo> snapshot;
        lock (_lock)
        {
            _recordingPaused = false;
            _internalUpdating = true;
            try
            {
                _config.Update(cfg =>
                {
                    cfg.Hotkeys = new HotkeysSettings();
                });
            }
            finally { _internalUpdating = false; }
            ApplyAllLocked();
            snapshot = SnapshotLocked();
        }

        NotifyBindingsChanged(snapshot);
        return snapshot;
    }

    public void UnregisterAllSafe()
    {
        lock (_lock)
        {
            _manager.UnregisterAll();
        }
    }

    private void ApplyAllFromConfig()
    {
        IReadOnlyList<HotkeyBindingInfo> snapshot;
        lock (_lock)
        {
            ApplyAllLocked();
            snapshot = SnapshotLocked();
        }
        NotifyBindingsChanged(snapshot);
    }

    private void ApplyAllLocked()
    {
        _manager.UnregisterAll();
        var hotkeys = _config.Current.Hotkeys;

        foreach (var desc in Descriptors)
        {
            string raw = desc.Getter(hotkeys)?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(raw))
            {
                _bindings[desc.ActionId] = BuildInfo(desc, string.Empty, HotkeyRegistrationStatus.Disabled, "未启用");
                continue;
            }

            if (!GlobalHotkeyManager.TryParseShortcut(raw, out uint mods, out uint vk, out string canonical, out _, out string err))
            {
                _bindings[desc.ActionId] = BuildInfo(desc, raw, HotkeyRegistrationStatus.Invalid, err);
                continue;
            }

            if (_manager.TryRegister(desc.HotkeyId, mods, vk, out int win32Err))
            {
                _bindings[desc.ActionId] = BuildInfo(desc, canonical, HotkeyRegistrationStatus.Registered, "已生效");
            }
            else
            {
                string msg = GlobalHotkeyManager.IsConflictError(win32Err)
                    ? "已被其他应用占用"
                    : $"注册失败 (错误码 {win32Err})";
                _bindings[desc.ActionId] = BuildInfo(desc, canonical, HotkeyRegistrationStatus.Conflict, msg);
            }
        }
    }

    private void OnHotkeyPressed(int hotkeyId)
    {
        if (_disposed || _recordingPaused) return;
        var desc = Descriptors.FirstOrDefault(d => d.HotkeyId == hotkeyId);
        if (desc is null) return;

        switch (desc.ActionId)
        {
            case HotkeyActionIds.DesktopPrevPage:
                _shell.NavigateDesktopPage(-1);
                break;
            case HotkeyActionIds.DesktopNextPage:
                _shell.NavigateDesktopPage(1);
                break;
            case HotkeyActionIds.OpenSettings:
                _shell.OpenSettings(SettingsTab.General);
                break;
            case HotkeyActionIds.ToggleDesktopSearch:
                _shell.RequestDesktopSearch();
                break;
            case HotkeyActionIds.ToggleNativeDesktopIcons:
                _shell.ToggleModule("nativeicons");
                break;
            case HotkeyActionIds.OptimizeMemory:
                _ = _systemMonitor.OptimizeMemoryAsync();
                break;
            case HotkeyActionIds.OpenTaskManager:
                _systemMonitor.OpenSystemControl("taskmgr");
                break;
        }

        ActionTriggered?.Invoke(desc.ActionId);
    }

    private HotkeyBindingInfo? GetBinding(string actionId)
    {
        lock (_lock) return GetBindingLocked(actionId);
    }

    private HotkeyBindingInfo? GetBindingLocked(string actionId) =>
        _bindings.TryGetValue(actionId, out var info) ? info : null;

    private IReadOnlyList<HotkeyBindingInfo> SnapshotLocked() =>
        Descriptors.Select(d => _bindings[d.ActionId]).ToList();

    private static HotkeyBindingInfo BuildInfo(
        ActionDescriptor desc,
        string shortcut,
        HotkeyRegistrationStatus status,
        string statusMessage) => new()
        {
            ActionId = desc.ActionId,
            DisplayName = desc.DisplayName,
            Description = desc.Description,
            Category = desc.Category,
            Shortcut = shortcut,
            DisplayShortcut = GlobalHotkeyManager.FormatDisplay(shortcut),
            DefaultShortcut = desc.DefaultShortcut,
            Status = status,
            StatusMessage = statusMessage
        };

    private void NotifyBindingsChanged(IReadOnlyList<HotkeyBindingInfo> snapshot)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            BindingsChanged?.Invoke(snapshot);
        }
        else
        {
            dispatcher.BeginInvoke(() => BindingsChanged?.Invoke(snapshot));
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _config.ConfigChanged -= OnExternalConfigChanged;
        _manager.HotkeyPressed -= OnHotkeyPressed;
        _manager.Dispose();
    }
}
