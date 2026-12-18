using System.Runtime.InteropServices;

namespace TaoView.Native;

/// <summary>
/// Out-of-context WinEvent hook (zero DLL injection) monitoring foreground switches,
/// top-level window show/hide/destroy/title events, move-size completion,
/// and window minimize/restore events.
/// </summary>
public sealed class WinEventMonitor : IWinEventMonitor
{
    private const uint EVENT_OBJECT_DESTROY = 0x8001;
    private const uint EVENT_OBJECT_SHOW = 0x8002;
    private const uint EVENT_OBJECT_HIDE = 0x8003;
    private const uint EVENT_OBJECT_NAMECHANGE = 0x800C;

    private delegate void WinEventDelegate(
        nint hWinEventHook,
        uint eventType,
        nint hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime);

    private readonly WinEventDelegate _callback;
    private nint _foregroundHook;
    private nint _moveSizeHook;
    private nint _minimizeHook;
    private nint _lifecycleHook;
    private nint _nameChangeHook;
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

    internal event Action<nint>? WindowHidden;
    internal event Action<nint>? WindowDestroyed;
    internal event Action<nint>? WindowTitleChanged;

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

        _lifecycleHook = SetWinEventHook(
            EVENT_OBJECT_DESTROY,
            EVENT_OBJECT_HIDE,
            0, _callback, 0, 0, flags);

        _nameChangeHook = SetWinEventHook(
            EVENT_OBJECT_NAMECHANGE,
            EVENT_OBJECT_NAMECHANGE,
            0, _callback, 0, 0, flags);

        _running = true;
    }

    public void Stop()
    {
        if (!_running) return;
        UnhookSafe(ref _foregroundHook);
        UnhookSafe(ref _moveSizeHook);
        UnhookSafe(ref _minimizeHook);
        UnhookSafe(ref _lifecycleHook);
        UnhookSafe(ref _nameChangeHook);
        _running = false;
    }

    private static void UnhookSafe(ref nint hook)
    {
        if (hook == 0) return;
        UnhookWinEvent(hook);
        hook = 0;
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
            case EVENT_OBJECT_HIDE:
                WindowHidden?.Invoke(hwnd);
                break;
            case EVENT_OBJECT_DESTROY:
                WindowDestroyed?.Invoke(hwnd);
                break;
            case EVENT_OBJECT_NAMECHANGE:
                WindowTitleChanged?.Invoke(hwnd);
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
