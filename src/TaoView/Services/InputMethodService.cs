using System.Diagnostics;
using System.Runtime.InteropServices;
using TaoView.Models;
using TaoView.Native;

namespace TaoView.Services;

/// <summary>
/// Full TSF + HKL Input Method service (#242):
/// - Tracks LastNonTaoViewForegroundHwnd via WinEventMonitor.ForegroundChanged (WINEVENT_SKIPOWNPROCESS)
///   so clicking the TopBar IME button never loses the user's real foreground app target.
/// - Exposes live installed profile enumeration, real session + window switching, and Chinese/English mode toggling.
/// </summary>
public sealed class InputMethodService : IInputMethodService, IDisposable
{
    private const string KeyForegroundRefresh = "ime.fg-refresh";
    private const string KeyPostSwitchRefresh = "ime.post-switch";

    private readonly IWinEventMonitor _winEvents;
    private readonly RuntimeScheduler _scheduler;
    private readonly bool _ownsScheduler;
    private readonly int _ownPid = Environment.ProcessId;
    private nint _lastNonTaoViewHwnd;
    private InputMethodSnapshot _latest;
    private bool _disposed;

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint hWnd);

    public InputMethodSnapshot Latest => _latest;
    public event Action<InputMethodSnapshot>? Changed;

    public InputMethodService(IWinEventMonitor winEvents)
        : this(winEvents, null)
    {
    }

    internal InputMethodService(IWinEventMonitor winEvents, RuntimeScheduler? scheduler)
    {
        _winEvents = winEvents;
        _ownsScheduler = scheduler is null;
        _scheduler = scheduler ?? new RuntimeScheduler();
        CaptureCurrentNonTaoViewForeground();
        _latest = InputMethodHelper.QuerySnapshot(_lastNonTaoViewHwnd);
        _winEvents.ForegroundChanged += OnForegroundChanged;
    }

    public InputMethodSnapshot RefreshNow()
    {
        CaptureCurrentNonTaoViewForeground();
        var snap = InputMethodHelper.QuerySnapshot(_lastNonTaoViewHwnd);
        _latest = snap;
        NotifyChanged(snap);
        return snap;
    }

    public bool ActivateProfile(string profileId)
    {
        if (string.IsNullOrWhiteSpace(profileId)) return false;

        var current = RefreshNow();
        var target = current.Profiles.FirstOrDefault(p => string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase));
        if (target is null) return false;

        bool ok = InputMethodHelper.ActivateProfile(target, _lastNonTaoViewHwnd);
        SchedulePostSwitchRefresh();
        return ok;
    }

    public bool SetChineseNativeMode(bool chineseMode)
    {
        CaptureCurrentNonTaoViewForeground();
        bool ok = InputMethodHelper.SetChineseNativeMode(chineseMode, _lastNonTaoViewHwnd);
        SchedulePostSwitchRefresh();
        return ok;
    }

    public bool CycleNextProfile()
    {
        var snap = RefreshNow();
        if (snap.Profiles.Count == 0) return false;
        if (snap.Profiles.Count == 1)
        {
            return snap.IsChineseLanguage && SetChineseNativeMode(!snap.IsChineseNativeMode);
        }

        int activeIdx = -1;
        for (int i = 0; i < snap.Profiles.Count; i++)
        {
            if (snap.Profiles[i].IsActive) { activeIdx = i; break; }
        }
        var next = snap.Profiles[(activeIdx + 1) % snap.Profiles.Count];
        bool ok = InputMethodHelper.ActivateProfile(next, _lastNonTaoViewHwnd);
        SchedulePostSwitchRefresh();
        return ok;
    }

    public void OpenLanguageSettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:regionlanguage") { UseShellExecute = true });
        }
        catch { }
    }

    internal nint LastNonTaoViewForegroundHwnd => _lastNonTaoViewHwnd;

    private void OnForegroundChanged(nint hwnd)
    {
        if (_disposed || hwnd == 0 || !IsWindow(hwnd)) return;
        _ = GetWindowThreadProcessId(hwnd, out uint pid);
        if ((int)pid == _ownPid) return;

        _lastNonTaoViewHwnd = hwnd;
        _scheduler.ScheduleDebounce(
            KeyForegroundRefresh,
            TimeSpan.FromMilliseconds(40),
            ct =>
            {
                if (_disposed || ct.IsCancellationRequested) return;
                try
                {
                    var snap = InputMethodHelper.QuerySnapshot(_lastNonTaoViewHwnd);
                    _latest = snap;
                    NotifyChanged(snap);
                }
                catch { }
            },
            RuntimeWorkClass.Interactive,
            maxWait: TimeSpan.FromMilliseconds(120));
    }

    private void CaptureCurrentNonTaoViewForeground()
    {
        nint fg = GetForegroundWindow();
        if (fg != 0 && IsWindow(fg))
        {
            _ = GetWindowThreadProcessId(fg, out uint pid);
            if ((int)pid != _ownPid)
                _lastNonTaoViewHwnd = fg;
        }
    }

    private void SchedulePostSwitchRefresh()
    {
        if (_disposed) return;
        _scheduler.ScheduleDebounce(
            KeyPostSwitchRefresh,
            TimeSpan.FromMilliseconds(90),
            ct =>
            {
                if (_disposed || ct.IsCancellationRequested) return;
                try
                {
                    var snap = InputMethodHelper.QuerySnapshot(_lastNonTaoViewHwnd);
                    _latest = snap;
                    NotifyChanged(snap);
                }
                catch { }
            },
            RuntimeWorkClass.Interactive);
    }

    private void NotifyChanged(InputMethodSnapshot snap)
    {
        var d = System.Windows.Application.Current?.Dispatcher;
        if (d is null || d.CheckAccess()) Changed?.Invoke(snap);
        else d.BeginInvoke(() => Changed?.Invoke(snap));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _winEvents.ForegroundChanged -= OnForegroundChanged;
        _scheduler.Cancel(KeyForegroundRefresh);
        _scheduler.Cancel(KeyPostSwitchRefresh);
        if (_ownsScheduler) _scheduler.Dispose();
    }
}
