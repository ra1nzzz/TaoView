using System.Runtime.InteropServices;

namespace TaoView.Native;

/// <summary>
/// Out-of-context WinEvent hook (zero DLL injection!) monitoring foreground switches,
/// top-level window show events (for instant taskbar re-hide + Start Menu float positioning),
/// and window minimize/restore events (for Genie animation).
/// </summary>
public sealed class WinEventMonitor : IWinEventMonitor
{
    private const uint EVENT_OBJECT_SHOW = 0x8002;

    private delegate void WinEventDelegate(
        nint hWinEventHook,
        uint eventType,
        nint hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime);

    private readonly WinEventDelegate _callback; // Pinned as instance field to prevent GC collection
    private nint _foregroundHook;
    private nint _moveSizeHook;
    private nint _minimizeHook;
    private nint _showHook;
    private bool _running;

    [DllImport("user32.dll")]
    private static extern nint SetWinEventHook(
        uint eventMin,
        uint eventMax,
        nint hmodWinEventProc,
        WinEventDelegate lpfnWinEventProc,
        uint idProcess,
        uint idThread,
        uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(nint hWinEventHook);

    public event Action<nint>? ForegroundChanged;
    public event Action<nint>? WindowShown;
    public event Action<nint>? WindowMoveSizeEnded;
    public event Action<nint>? WindowMinimizeStarting;
    public event Action<nint>? WindowMinimizeEnded;

    public WinEventMonitor()
    {
        _callback = OnWinEvent;
    }

    public void Start()
    {
        if (_running) return;
        const uint flags = Win32Constants.WINEVENT_OUTOFCONTEXT | Win32Constants.WINEVENT_SKIPOWNPROCESS;

        _foregroundHook = SetWinEventHook(
            Win32Constants.EVENT_SYSTEM_FOREGROUND,
            Win32Constants.EVENT_SYSTEM_FOREGROUND,
            0, _callback, 0, 0, flags);

        _moveSizeHook = SetWinEventHook(
            Win32Constants.EVENT_SYSTEM_MOVESIZEEND,
            Win32Constants.EVENT_SYSTEM_MOVESIZEEND,
            0, _callback, 0, 0, flags);

        _minimizeHook = SetWinEventHook(
            Win32Constants.EVENT_SYSTEM_MINIMIZESTART,
            Win32Constants.EVENT_SYSTEM_MINIMIZEEND,
            0, _callback, 0, 0, flags);

        _showHook = SetWinEventHook(
            EVENT_OBJECT_SHOW,
            EVENT_OBJECT_SHOW,
            0, _callback, 0, 0, flags);

        _running = true;
    }

    public void Stop()
    {
        if (!_running) return;
        if (_foregroundHook != 0)
        {
            UnhookWinEvent(_foregroundHook);
            _foregroundHook = 0;
        }
        if (_moveSizeHook != 0)
        {
            UnhookWinEvent(_moveSizeHook);
            _moveSizeHook = 0;
        }
        if (_minimizeHook != 0)
        {
            UnhookWinEvent(_minimizeHook);
            _minimizeHook = 0;
        }
        if (_showHook != 0)
        {
            UnhookWinEvent(_showHook);
            _showHook = 0;
        }
        _running = false;
    }

    private void OnWinEvent(
        nint hWinEventHook,
        uint eventType,
        nint hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        // Only handle top-level window objects (OBJID_WINDOW = 0, CHILDID_SELF = 0)
        if (hwnd == 0 || idObject != 0 || idChild != 0) return;

        switch (eventType)
        {
            case Win32Constants.EVENT_SYSTEM_FOREGROUND:
                ForegroundChanged?.Invoke(hwnd);
                break;
            case EVENT_OBJECT_SHOW:
                WindowShown?.Invoke(hwnd);
                break;
            case Win32Constants.EVENT_SYSTEM_MOVESIZEEND:
                WindowMoveSizeEnded?.Invoke(hwnd);
                break;
            case Win32Constants.EVENT_SYSTEM_MINIMIZESTART:
                WindowMinimizeStarting?.Invoke(hwnd);
                break;
            case Win32Constants.EVENT_SYSTEM_MINIMIZEEND:
                WindowMinimizeEnded?.Invoke(hwnd);
                break;
        }
    }

    public void Dispose() => Stop();
}
