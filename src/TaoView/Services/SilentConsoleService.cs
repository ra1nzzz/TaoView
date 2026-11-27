using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TaoView.Models;
using TaoView.Native;

namespace TaoView.Services;

/// <summary>
/// Dual-layer zero-flash silent console isolation engine:
/// - Layer 1 (100% 0-frame physical flash): Scans interactive Windows Scheduled Tasks running console
///   binaries/scripts, backs up their exact ExecAction to disk, and wraps them into
///   `TaoView.exe --silent-run --b64 &lt;spec&gt;` (CreateDesktopW("TaoView_Silent") + CREATE_NO_WINDOW).
///   Every modification is 100% reversible with one click.
/// - Layer 2 (Creation-time interceptor): High-priority dedicated Win32 message-loop thread hooked to
///   EVENT_OBJECT_CREATE + EVENT_OBJECT_SHOW that classifies console windows via ConsoleOriginClassifier,
///   preserving user-manually-opened terminals/shells and instantly hiding background/system consoles
///   with full recall list + whitelist + automatic restore on disable/exit.
/// </summary>
public sealed class SilentConsoleService : ISilentConsoleService, IDisposable
{
    private const uint EVENT_OBJECT_CREATE = 0x8000;
    private const uint EVENT_OBJECT_SHOW = 0x8002;
    private const uint LWA_ALPHA = 0x02;
    private const uint WM_QUIT = 0x0012;

    private static readonly Regex ConsoleTaskExecRegex = new(
        @"(?i)(^|\\)(cmd|powershell|pwsh|python|node|bash|wsl|conhost|wscript|cscript|tunnel-client|tutti-computer-companion)(\.exe)?$|\.(bat|cmd|ps1|py|js|sh)$",
        RegexOptions.Compiled);

    private static readonly Regex SafeAlreadySilentExecRegex = new(
        @"(?i)(^|\\)(pythonw|wscript|taoview)(\.exe)?$",
        RegexOptions.Compiled);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private sealed record TaskBackupRecord(
        string TaskPath,
        string TaskName,
        string OriginalExecute,
        string OriginalArguments,
        string? OriginalWorkingDirectory,
        DateTimeOffset SilencedAtUtc);

    private readonly IConfigService _config;
    private readonly string _backupFilePath;
    private readonly int _selfPid = Environment.ProcessId;
    private readonly object _lock = new();
    private readonly Dictionary<nint, SilencedConsoleInfo> _silenced = new();
    private readonly ConcurrentDictionary<nint, byte> _userRestoredHwnds = new();

    private delegate bool EnumWindowsProc(nint hWnd, nint lParam);
    private delegate void WinEventDelegate(nint hWinEventHook, uint eventType, nint hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public nint hwnd;
        public uint message;
        public nint wParam;
        public nint lParam;
        public uint time;
        public POINT pt;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(nint hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(nint hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern nint GetWindowLongPtrW(nint hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetWindowLongPtrW(nint hWnd, int nIndex, nint dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetLayeredWindowAttributes(nint hwnd, uint crKey, byte bAlpha, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern nint SetWinEventHook(uint eventMin, uint eventMax, nint hmodWinEventProc, WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(nint hWinEventHook);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern nint DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessageW(uint idThread, uint Msg, nint wParam, nint lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    private Thread? _hookThread;
    private uint _hookThreadId;
    private WinEventDelegate? _hookCallback;
    private volatile bool _active;
    private bool _disposed;

    public bool IsEnabled => _active;
    public event Action<IReadOnlyList<SilencedConsoleInfo>>? SilencedWindowsChanged;

    public IReadOnlyList<SilencedConsoleInfo> SilencedWindows
    {
        get
        {
            lock (_lock)
            {
                PruneDeadWindowsLocked();
                return _silenced.Values.OrderByDescending(x => x.SilencedAtUtc).ToList();
            }
        }
    }

    public SilentConsoleService(IConfigService config)
    {
        _config = config;
        _backupFilePath = Path.Combine(config.DataDirectory, "silent_tasks_backup.json");
        _config.ConfigChanged += OnConfigChanged;
        ApplyConfig(_config.Current);
    }

    private void OnConfigChanged(TaoViewConfig cfg) => ApplyConfig(cfg);

    private void ApplyConfig(TaoViewConfig cfg)
    {
        bool want = cfg.SilentConsole?.Enabled ?? true;
        if (want == _active) return;

        if (want)
        {
            StartInterceptor();
        }
        else
        {
            StopInterceptor(restoreWindows: true);
        }
    }

    private void StartInterceptor()
    {
        if (_active || _disposed) return;
        _active = true;

        _hookThread = new Thread(RunWinEventLoop)
        {
            IsBackground = true,
            Name = "TaoView.SilentConsoleHook",
            Priority = ThreadPriority.AboveNormal
        };
        _hookThread.SetApartmentState(ApartmentState.STA);
        _hookThread.Start();

        // Sweep any already-visible background consoles shortly after startup
        _ = Task.Run(() =>
        {
            Thread.Sleep(250);
            if (_active) SweepNow();
        });
    }

    private void StopInterceptor(bool restoreWindows)
    {
        _active = false;
        uint tid = _hookThreadId;
        if (tid != 0)
        {
            try { PostThreadMessageW(tid, WM_QUIT, 0, 0); } catch { }
        }
        _hookThread = null;
        _hookThreadId = 0;

        if (restoreWindows)
        {
            RestoreAllSilencedWindows();
        }
    }

    private void RunWinEventLoop()
    {
        _hookThreadId = GetCurrentThreadId();
        _hookCallback = OnConsoleWinEvent;
        const uint flags = Win32Constants.WINEVENT_OUTOFCONTEXT | Win32Constants.WINEVENT_SKIPOWNPROCESS;
        nint createHook = SetWinEventHook(EVENT_OBJECT_CREATE, EVENT_OBJECT_CREATE, 0, _hookCallback, 0, 0, flags);
        nint showHook = SetWinEventHook(EVENT_OBJECT_SHOW, EVENT_OBJECT_SHOW, 0, _hookCallback, 0, 0, flags);

        try
        {
            while (GetMessageW(out MSG msg, 0, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }
        }
        finally
        {
            if (createHook != 0) UnhookWinEvent(createHook);
            if (showHook != 0) UnhookWinEvent(showHook);
            _hookThreadId = 0;
        }
    }

    private void OnConsoleWinEvent(nint hWinEventHook, uint eventType, nint hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (!_active || hwnd == 0 || idObject != 0 || idChild != 0) return;
        if (_userRestoredHwnds.ContainsKey(hwnd)) return;

        string cls = GetWindowClass(hwnd);
        if (!ConsoleOriginClassifier.IsTargetConsoleClass(cls)) return;

        EvaluateAndSilenceWindow(hwnd);
    }

    public void SweepNow()
    {
        if (!_active || _disposed) return;

        EnumWindows((hwnd, _) =>
        {
            if (!_active) return false;
            if (!IsWindowVisible(hwnd) || _userRestoredHwnds.ContainsKey(hwnd)) return true;

            string cls = GetWindowClass(hwnd);
            if (ConsoleOriginClassifier.IsTargetConsoleClass(cls))
            {
                EvaluateAndSilenceWindow(hwnd);
            }
            return true;
        }, 0);
    }

    private void EvaluateAndSilenceWindow(nint hwnd)
    {
        if (hwnd == 0 || !IsWindow(hwnd)) return;

        GetWindowThreadProcessId(hwnd, out uint rawPid);
        int pid = unchecked((int)rawPid);
        if (pid <= 4 || pid == _selfPid) return;

        var ctx = ConsoleOriginClassifier.InspectProcessTree(pid);
        if (ctx is null) return;

        var whitelist = _config.Current.SilentConsole?.Whitelist;
        var verdict = ConsoleOriginClassifier.Classify(
            ctx.ProcessName,
            ctx.ParentProcessName,
            ctx.GrandparentProcessName,
            ctx.CommandLine,
            whitelist);

        if (verdict != ConsoleOriginVerdict.SilenceBackground)
            return;

        // Instant zero-paint hide: set alpha=0 first + SW_HIDE immediately
        try
        {
            long ex = GetWindowLongPtrW(hwnd, Win32Constants.GWL_EXSTYLE).ToInt64();
            if ((ex & Win32Constants.WS_EX_LAYERED) == 0)
            {
                SetWindowLongPtrW(hwnd, Win32Constants.GWL_EXSTYLE, (nint)(ex | Win32Constants.WS_EX_LAYERED));
            }
            SetLayeredWindowAttributes(hwnd, 0, 0, LWA_ALPHA);
            ShowWindow(hwnd, Win32Constants.SW_HIDE);
        }
        catch
        {
            return;
        }

        string title = GetWindowTitle(hwnd);
        var record = new SilencedConsoleInfo(
            Hwnd: hwnd,
            Pid: ctx.Pid,
            ProcessName: ctx.ProcessName,
            ParentProcessName: ctx.ParentProcessName,
            Title: string.IsNullOrWhiteSpace(title) ? ctx.ProcessName : title,
            CommandLine: ctx.CommandLine,
            SilencedAtUtc: DateTimeOffset.UtcNow);

        bool changed;
        lock (_lock)
        {
            PruneDeadWindowsLocked();
            changed = !_silenced.ContainsKey(hwnd);
            _silenced[hwnd] = record;
        }

        if (changed) NotifyChanged();
    }

    public bool RestoreSilencedWindow(nint hwnd)
    {
        if (hwnd == 0) return false;
        _userRestoredHwnds[hwnd] = 1;

        bool removed;
        lock (_lock)
        {
            removed = _silenced.Remove(hwnd);
        }

        if (IsWindow(hwnd))
        {
            try
            {
                SetLayeredWindowAttributes(hwnd, 0, 255, LWA_ALPHA);
                ShowWindow(hwnd, Win32Constants.SW_SHOW);
                SetForegroundWindow(hwnd);
            }
            catch { }
        }

        if (removed) NotifyChanged();
        return removed;
    }

    public bool WhitelistAndRestoreWindow(nint hwnd)
    {
        SilencedConsoleInfo? info;
        lock (_lock)
        {
            _silenced.TryGetValue(hwnd, out info);
        }

        if (info is not null && !string.IsNullOrWhiteSpace(info.ProcessName))
        {
            string token = ExtractWhitelistToken(info);
            _config.Update(cfg =>
            {
                cfg.SilentConsole ??= new SilentConsoleSettings();
                if (!cfg.SilentConsole.Whitelist.Contains(token, StringComparer.OrdinalIgnoreCase))
                {
                    cfg.SilentConsole.Whitelist.Add(token);
                }
            });
        }

        return RestoreSilencedWindow(hwnd);
    }

    public void RestoreAllSilencedWindows()
    {
        List<nint> hwnds;
        lock (_lock)
        {
            hwnds = _silenced.Keys.ToList();
            _silenced.Clear();
        }

        foreach (nint hwnd in hwnds)
        {
            if (!IsWindow(hwnd)) continue;
            try
            {
                SetLayeredWindowAttributes(hwnd, 0, 255, LWA_ALPHA);
                ShowWindow(hwnd, Win32Constants.SW_SHOW);
            }
            catch { }
        }

        if (hwnds.Count > 0) NotifyChanged();
    }

    // ==================== Layer 1: Scheduled Task 0-Flash Silencer (Native COM Schedule.Service) ====================

    public Task<IReadOnlyList<ScheduledTaskSilenceItem>> ScanFlashingScheduledTasksAsync(CancellationToken ct = default)
        => Task.Run(() => ScanFlashingScheduledTasksSync(), ct);

    private IReadOnlyList<ScheduledTaskSilenceItem> ScanFlashingScheduledTasksSync()
    {
        var results = new List<ScheduledTaskSilenceItem>();
        var backups = LoadTaskBackups();

        try
        {
            Type? schedType = Type.GetTypeFromProgID("Schedule.Service");
            if (schedType is null) return results;

            dynamic service = Activator.CreateInstance(schedType)!;
            service.Connect();
            dynamic rootFolder = service.GetFolder("\\");
            EnumerateTaskFolder(rootFolder, backups, results);
        }
        catch
        {
            // Keep resilient if Task Scheduler COM is restricted
        }

        return results
            .OrderBy(t => t.IsSilencedByTaoView ? 1 : 0)
            .ThenBy(t => t.TaskName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static void EnumerateTaskFolder(dynamic folder, Dictionary<string, TaskBackupRecord> backups, List<ScheduledTaskSilenceItem> results)
    {
        string folderPath = (string)folder.Path;
        if (folderPath.StartsWith("\\Microsoft", StringComparison.OrdinalIgnoreCase))
            return;

        try
        {
            dynamic tasks = folder.GetTasks(0); // TASK_ENUM_HIDDEN = 1? 0 omits hidden OS internal ones, 1 includes hidden custom ones
            foreach (dynamic task in tasks)
            {
                try
                {
                    if (!(bool)task.Enabled) continue;
                    string taskName = (string)task.Name;
                    string taskPath = NormalizeTaskPath(folderPath);
                    if (taskName.StartsWith("TaoView", StringComparison.OrdinalIgnoreCase)) continue;

                    dynamic def = task.Definition;
                    int logonType = (int)def.Principal.LogonType;
                    // Only Interactive (3) or Group (4) or InteractiveTokenOrPassword (6) can flash on user desktop!
                    // ServiceAccount (5) / S4U (2) run in Session 0 and never flash.
                    if (logonType is not (3 or 4 or 6)) continue;

                    dynamic actions = def.Actions;
                    if ((int)actions.Count != 1) continue;
                    dynamic action = actions[1];
                    if ((int)action.Type != 0) continue; // TASK_ACTION_EXEC = 0

                    string exec = ((string?)action.Path ?? string.Empty).Trim();
                    string args = ((string?)action.Arguments ?? string.Empty).Trim();
                    string? workDir = (string?)action.WorkingDirectory;
                    if (string.IsNullOrEmpty(exec)) continue;

                    bool isSilencedByTaoView =
                        exec.EndsWith("TaoView.exe", StringComparison.OrdinalIgnoreCase) &&
                        args.Contains("--silent-run", StringComparison.OrdinalIgnoreCase);

                    string key = MakeTaskKey(taskPath, taskName);
                    backups.TryGetValue(key, out var backup);

                    if (!isSilencedByTaoView)
                    {
                        if (SafeAlreadySilentExecRegex.IsMatch(exec.Trim('"'))) continue;
                        if (!IsFlashingConsoleAction(exec, args)) continue;
                    }

                    string state = ((int)task.State) switch
                    {
                        4 => "运行中",
                        3 => "就绪",
                        2 => "排队",
                        _ => "启用"
                    };

                    results.Add(new ScheduledTaskSilenceItem(
                        TaskPath: taskPath,
                        TaskName: taskName,
                        State: state,
                        Execute: exec,
                        Arguments: args,
                        WorkingDirectory: workDir,
                        IsSilencedByTaoView: isSilencedByTaoView,
                        OriginalExecute: backup?.OriginalExecute,
                        OriginalArguments: backup?.OriginalArguments));
                }
                catch { }
            }

            dynamic subFolders = folder.GetFolders(0);
            foreach (dynamic sub in subFolders)
            {
                EnumerateTaskFolder(sub, backups, results);
            }
        }
        catch { }
    }

    internal static bool IsFlashingConsoleAction(string execute, string arguments)
    {
        string cleanExec = (execute ?? string.Empty).Trim().Trim('"');
        if (cleanExec.Length == 0) return false;
        if (SafeAlreadySilentExecRegex.IsMatch(cleanExec)) return false;
        if (ConsoleTaskExecRegex.IsMatch(cleanExec)) return true;
        return false;
    }

    public Task<(bool Ok, string Message)> SilenceScheduledTaskAsync(string taskPath, string taskName, CancellationToken ct = default)
        => Task.Run(() => SilenceScheduledTaskSync(taskPath, taskName), ct);

    private (bool Ok, string Message) SilenceScheduledTaskSync(string taskPath, string taskName)
    {
        try
        {
            string taoExe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "TaoView.exe");
            if (!File.Exists(taoExe)) return (false, "未找到 TaoView.exe 路径");

            Type? schedType = Type.GetTypeFromProgID("Schedule.Service");
            if (schedType is null) return (false, "计划任务 COM 不可用");

            dynamic service = Activator.CreateInstance(schedType)!;
            service.Connect();
            dynamic folder = service.GetFolder(NormalizeFolderForCom(taskPath));
            dynamic task = folder.GetTask(taskName);
            dynamic def = task.Definition;
            dynamic action = def.Actions[1];

            string origExec = ((string?)action.Path ?? string.Empty).Trim();
            string origArgs = ((string?)action.Arguments ?? string.Empty).Trim();
            string? origWorkDir = (string?)action.WorkingDirectory;

            if (origExec.EndsWith("TaoView.exe", StringComparison.OrdinalIgnoreCase) &&
                origArgs.Contains("--silent-run", StringComparison.OrdinalIgnoreCase))
            {
                return (true, "该任务已处于 0 闪屏静音状态");
            }

            var backups = LoadTaskBackups();
            string key = MakeTaskKey(NormalizeTaskPath(taskPath), taskName);
            backups[key] = new TaskBackupRecord(NormalizeTaskPath(taskPath), taskName, origExec, origArgs, origWorkDir, DateTimeOffset.UtcNow);
            SaveTaskBackups(backups);

            var spec = new SilentRunSpec(origExec, origArgs, origWorkDir, WaitForExit: true);
            string b64 = SilentRunnerHost.EncodeSpec(spec);

            action.Path = taoExe;
            action.Arguments = $"--silent-run --b64 {b64}";
            def.Settings.Hidden = true;

            // TASK_CREATE_OR_UPDATE = 6
            int logonType = (int)def.Principal.LogonType;
            folder.RegisterTaskDefinition(taskName, def, 6, null, null, logonType, null);
            return (true, $"已接管「{taskName}」为 0 闪屏隐藏虚拟屏运行");
        }
        catch (Exception ex)
        {
            return (false, $"静音失败（可能需要管理员权限）：{ex.Message}");
        }
    }

    public Task<(bool Ok, string Message)> RestoreScheduledTaskAsync(string taskPath, string taskName, CancellationToken ct = default)
        => Task.Run(() => RestoreScheduledTaskSync(taskPath, taskName), ct);

    private (bool Ok, string Message) RestoreScheduledTaskSync(string taskPath, string taskName)
    {
        try
        {
            var backups = LoadTaskBackups();
            string normPath = NormalizeTaskPath(taskPath);
            string key = MakeTaskKey(normPath, taskName);

            Type? schedType = Type.GetTypeFromProgID("Schedule.Service");
            if (schedType is null) return (false, "计划任务 COM 不可用");

            dynamic service = Activator.CreateInstance(schedType)!;
            service.Connect();
            dynamic folder = service.GetFolder(NormalizeFolderForCom(normPath));
            dynamic task = folder.GetTask(taskName);
            dynamic def = task.Definition;
            dynamic action = def.Actions[1];

            string origExec;
            string origArgs;
            string? origWorkDir;

            if (backups.TryGetValue(key, out var rec))
            {
                origExec = rec.OriginalExecute;
                origArgs = rec.OriginalArguments;
                origWorkDir = rec.OriginalWorkingDirectory;
            }
            else
            {
                // Recover directly from --b64 payload even if backup file was removed!
                string curArgs = ((string?)action.Arguments ?? string.Empty).Trim();
                int b64Idx = curArgs.IndexOf("--b64 ", StringComparison.OrdinalIgnoreCase);
                if (b64Idx < 0 || !SilentRunnerHost.TryDecodeSpec(curArgs[(b64Idx + 6)..], out var decoded) || decoded is null)
                    return (false, "未找到该任务的原始配置备份");
                origExec = decoded.Execute;
                origArgs = decoded.Arguments;
                origWorkDir = decoded.WorkingDirectory;
            }

            action.Path = origExec;
            action.Arguments = origArgs;
            if (!string.IsNullOrWhiteSpace(origWorkDir))
                action.WorkingDirectory = origWorkDir;

            int logonType = (int)def.Principal.LogonType;
            folder.RegisterTaskDefinition(taskName, def, 6, null, null, logonType, null);

            if (backups.Remove(key))
                SaveTaskBackups(backups);

            return (true, $"已还原「{taskName}」原始命令");
        }
        catch (Exception ex)
        {
            return (false, $"还原失败：{ex.Message}");
        }
    }

    public async Task<(int Count, string Message)> SilenceAllFlashingTasksAsync(CancellationToken ct = default)
    {
        var items = await ScanFlashingScheduledTasksAsync(ct).ConfigureAwait(false);
        int ok = 0;
        int fail = 0;
        foreach (var item in items.Where(x => !x.IsSilencedByTaoView))
        {
            var res = await SilenceScheduledTaskAsync(item.TaskPath, item.TaskName, ct).ConfigureAwait(false);
            if (res.Ok) ok++;
            else fail++;
        }
        return (ok, fail == 0 ? $"已将 {ok} 个计划任务切至 0 闪屏模式" : $"已静音 {ok} 个，{fail} 个因权限跳过");
    }

    public async Task<(int Count, string Message)> RestoreAllScheduledTasksAsync(CancellationToken ct = default)
    {
        var items = await ScanFlashingScheduledTasksAsync(ct).ConfigureAwait(false);
        int ok = 0;
        foreach (var item in items.Where(x => x.IsSilencedByTaoView))
        {
            var res = await RestoreScheduledTaskAsync(item.TaskPath, item.TaskName, ct).ConfigureAwait(false);
            if (res.Ok) ok++;
        }
        return (ok, $"已还原 {ok} 个计划任务");
    }

    private Dictionary<string, TaskBackupRecord> LoadTaskBackups()
    {
        var map = new Dictionary<string, TaskBackupRecord>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(_backupFilePath)) return map;
            string json = File.ReadAllText(_backupFilePath, Encoding.UTF8);
            var list = JsonSerializer.Deserialize<List<TaskBackupRecord>>(json, JsonOptions);
            if (list is not null)
            {
                foreach (var rec in list)
                    map[MakeTaskKey(rec.TaskPath, rec.TaskName)] = rec;
            }
        }
        catch { }
        return map;
    }

    private void SaveTaskBackups(Dictionary<string, TaskBackupRecord> map)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_backupFilePath)!);
            string tmp = _backupFilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(map.Values.ToList(), JsonOptions), Encoding.UTF8);
            File.Move(tmp, _backupFilePath, overwrite: true);
        }
        catch { }
    }

    private void PruneDeadWindowsLocked()
    {
        var dead = _silenced.Keys.Where(h => !IsWindow(h)).ToList();
        foreach (var h in dead) _silenced.Remove(h);
    }

    private void NotifyChanged()
    {
        var snap = SilencedWindows;
        var d = System.Windows.Application.Current?.Dispatcher;
        if (d is null || d.CheckAccess()) SilencedWindowsChanged?.Invoke(snap);
        else d.BeginInvoke(() => SilencedWindowsChanged?.Invoke(snap));
    }

    private static string ExtractWhitelistToken(SilencedConsoleInfo info)
    {
        if (!string.IsNullOrWhiteSpace(info.CommandLine))
        {
            foreach (string part in info.CommandLine.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                string clean = part.Trim('"');
                if (clean.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase) ||
                    clean.EndsWith(".py", StringComparison.OrdinalIgnoreCase) ||
                    clean.EndsWith(".bat", StringComparison.OrdinalIgnoreCase) ||
                    clean.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
                    clean.EndsWith(".js", StringComparison.OrdinalIgnoreCase))
                {
                    return Path.GetFileName(clean);
                }
            }
        }
        return info.ProcessName;
    }

    private static string NormalizeTaskPath(string path)
    {
        string p = (path ?? "\\").Trim();
        if (!p.StartsWith('\\')) p = "\\" + p;
        if (!p.EndsWith('\\')) p += "\\";
        return p;
    }

    private static string NormalizeFolderForCom(string path)
    {
        string p = NormalizeTaskPath(path);
        return p.Length > 1 ? p.TrimEnd('\\') : "\\";
    }

    private static string MakeTaskKey(string taskPath, string taskName) => $"{NormalizeTaskPath(taskPath)}{taskName}";

    private static string GetWindowClass(nint hwnd)
    {
        var sb = new StringBuilder(128);
        GetClassNameW(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private static string GetWindowTitle(nint hwnd)
    {
        var sb = new StringBuilder(256);
        GetWindowTextW(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _config.ConfigChanged -= OnConfigChanged;
        StopInterceptor(restoreWindows: true);
    }
}
