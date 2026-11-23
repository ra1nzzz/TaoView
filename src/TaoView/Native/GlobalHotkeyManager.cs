using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace TaoView.Native;

/// <summary>
/// Zero-hook, Huorong-friendly Win32 global hotkey manager backed by RegisterHotKey / UnregisterHotKey
/// on a dedicated hidden HWND_MESSAGE window hosted on WPF's UI Dispatcher (0% idle CPU, guaranteed cleanup on Dispose).
/// </summary>
public sealed class GlobalHotkeyManager : IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    private const int ERROR_HOTKEY_ALREADY_REGISTERED = 1409;

    public const uint MOD_ALT = 0x0001;
    public const uint MOD_CONTROL = 0x0002;
    public const uint MOD_SHIFT = 0x0004;
    public const uint MOD_WIN = 0x0008;
    public const uint MOD_NOREPEAT = 0x4000;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(nint hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(nint hWnd, int id);

    private readonly HashSet<int> _registeredIds = new();
    private HwndSource? _messageSource;
    private bool _disposed;

    public event Action<int>? HotkeyPressed;

    public bool TryRegister(int id, uint modifiers, uint virtualKey, out int win32Error)
    {
        int err = 0;
        bool ok = InvokeOnUi(() =>
        {
            if (_disposed) return false;
            EnsureMessageWindow();
            if (_messageSource is null || _messageSource.Handle == 0)
            {
                err = -1;
                return false;
            }

            if (_registeredIds.Contains(id))
            {
                UnregisterHotKey(_messageSource.Handle, id);
                _registeredIds.Remove(id);
            }

            bool registered = RegisterHotKey(_messageSource.Handle, id, modifiers | MOD_NOREPEAT, virtualKey);
            if (registered)
            {
                _registeredIds.Add(id);
                return true;
            }

            err = Marshal.GetLastWin32Error();
            return false;
        });

        win32Error = err;
        return ok;
    }

    public static bool IsConflictError(int win32Error) => win32Error == ERROR_HOTKEY_ALREADY_REGISTERED;

    public void Unregister(int id)
    {
        InvokeOnUi(() =>
        {
            if (_messageSource is null || _messageSource.Handle == 0) return false;
            if (_registeredIds.Remove(id))
            {
                UnregisterHotKey(_messageSource.Handle, id);
            }
            return true;
        });
    }

    public void UnregisterAll()
    {
        InvokeOnUi(() =>
        {
            if (_messageSource is not null && _messageSource.Handle != 0)
            {
                foreach (int id in _registeredIds)
                {
                    UnregisterHotKey(_messageSource.Handle, id);
                }
            }
            _registeredIds.Clear();
            return true;
        });
    }

    private void EnsureMessageWindow()
    {
        if (_messageSource is not null) return;

        var parameters = new HwndSourceParameters("TaoViewHotkeySink")
        {
            ParentWindow = new nint(-3), // HWND_MESSAGE
            Width = 0,
            Height = 0,
            PositionX = 0,
            PositionY = 0,
            WindowStyle = 0
        };

        _messageSource = new HwndSource(parameters);
        _messageSource.AddHook(WndProc);
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY)
        {
            int id = (int)wParam;
            handled = true;
            HotkeyPressed?.Invoke(id);
        }
        return nint.Zero;
    }

    private static bool InvokeOnUi(Func<bool> func)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            return false;

        if (dispatcher.CheckAccess())
            return func();

        try
        {
            return dispatcher.Invoke(func);
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        InvokeOnUi(() =>
        {
            if (_messageSource is not null)
            {
                if (_messageSource.Handle != 0)
                {
                    foreach (int id in _registeredIds)
                    {
                        UnregisterHotKey(_messageSource.Handle, id);
                    }
                }
                _registeredIds.Clear();
                _messageSource.RemoveHook(WndProc);
                _messageSource.Dispose();
                _messageSource = null;
            }
            return true;
        });
    }

    /// <summary>
    /// Parses a hotkey string such as "Ctrl+Alt+Left" into Win32 modifiers + virtual-key code,
    /// deterministic canonical format ("Ctrl+Alt+Left"), and UI display format ("Ctrl + Alt + ←").
    /// </summary>
    public static bool TryParseShortcut(
        string? raw,
        out uint modifiers,
        out uint virtualKey,
        out string canonical,
        out string display,
        out string error)
    {
        modifiers = 0;
        virtualKey = 0;
        canonical = string.Empty;
        display = "未设置";
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(raw))
        {
            return true; // Valid disabled/empty shortcut
        }

        // Split on '+' while preserving a literal '+' key if the user wrote e.g. "Ctrl+Alt++"
        var tokens = new List<string>();
        string trimmed = raw.Trim();
        var parts = trimmed.Split('+', StringSplitOptions.TrimEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            if (parts[i].Length == 0)
            {
                // Trailing "++" represents the '+' (OemPlus) key
                if (i == parts.Length - 1 && tokens.Count > 0)
                    tokens.Add("+");
                continue;
            }
            tokens.Add(parts[i]);
        }

        if (tokens.Count == 0)
        {
            return true;
        }

        string? keyCanonical = null;
        string? keyDisplay = null;
        uint parsedVk = 0;
        bool isFunctionKey = false;

        foreach (string token in tokens)
        {
            string upper = token.Trim().ToUpperInvariant();
            switch (upper)
            {
                case "CTRL":
                case "CONTROL":
                case "LCTRL":
                case "RCTRL":
                case "LEFTCTRL":
                case "RIGHTCTRL":
                    modifiers |= MOD_CONTROL;
                    continue;

                case "ALT":
                case "MENU":
                case "LALT":
                case "RALT":
                case "LEFTALT":
                case "RIGHTALT":
                    modifiers |= MOD_ALT;
                    continue;

                case "SHIFT":
                case "LSHIFT":
                case "RSHIFT":
                case "LEFTSHIFT":
                case "RIGHTSHIFT":
                    modifiers |= MOD_SHIFT;
                    continue;

                case "WIN":
                case "WINDOWS":
                case "META":
                case "LWIN":
                case "RWIN":
                case "SUPER":
                    modifiers |= MOD_WIN;
                    continue;
            }

            if (parsedVk != 0)
            {
                error = "快捷键只能包含一个主键，请搭配 Ctrl / Alt / Shift / Win 使用";
                return false;
            }

            if (!TryParseKeyToken(token, out parsedVk, out keyCanonical, out keyDisplay, out isFunctionKey))
            {
                error = $"不支持的按键「{token}」";
                return false;
            }
        }

        if (parsedVk == 0 || keyCanonical is null || keyDisplay is null)
        {
            error = "请至少按下一个主键（如方向键、字母、数字或 F1–F12）";
            return false;
        }

        if (modifiers == 0 && !isFunctionKey)
        {
            error = "全局快捷键必须包含修饰键（Ctrl / Alt / Shift / Win），或使用功能键 F1–F12";
            return false;
        }

        var canonicalParts = new List<string>(5);
        var displayParts = new List<string>(5);
        if ((modifiers & MOD_CONTROL) != 0) { canonicalParts.Add("Ctrl"); displayParts.Add("Ctrl"); }
        if ((modifiers & MOD_ALT) != 0) { canonicalParts.Add("Alt"); displayParts.Add("Alt"); }
        if ((modifiers & MOD_SHIFT) != 0) { canonicalParts.Add("Shift"); displayParts.Add("Shift"); }
        if ((modifiers & MOD_WIN) != 0) { canonicalParts.Add("Win"); displayParts.Add("Win"); }

        canonicalParts.Add(keyCanonical);
        displayParts.Add(keyDisplay);

        virtualKey = parsedVk;
        canonical = string.Join("+", canonicalParts);
        display = string.Join(" + ", displayParts);
        return true;
    }

    public static string FormatDisplay(string? shortcut)
    {
        if (string.IsNullOrWhiteSpace(shortcut)) return "未设置";
        return TryParseShortcut(shortcut, out _, out _, out _, out var display, out _)
            ? display
            : shortcut.Trim();
    }

    private static bool TryParseKeyToken(
        string token,
        out uint vk,
        out string canonical,
        out string display,
        out bool isFunctionKey)
    {
        vk = 0;
        canonical = string.Empty;
        display = string.Empty;
        isFunctionKey = false;

        string t = token.Trim();
        if (t.Length == 1)
        {
            char c = char.ToUpperInvariant(t[0]);
            if (c is >= 'A' and <= 'Z')
            {
                vk = (uint)c;
                canonical = c.ToString();
                display = canonical;
                return true;
            }
            if (c is >= '0' and <= '9')
            {
                vk = (uint)c;
                canonical = c.ToString();
                display = canonical;
                return true;
            }
        }

        string u = t.ToUpperInvariant();

        // WPF D0..D9
        if (u.Length == 2 && u[0] == 'D' && u[1] is >= '0' and <= '9')
        {
            vk = (uint)u[1];
            canonical = u[1].ToString();
            display = canonical;
            return true;
        }

        // NumPad0..NumPad9
        if (u.StartsWith("NUMPAD", StringComparison.Ordinal) && u.Length == 7 && u[6] is >= '0' and <= '9')
        {
            vk = 0x60u + (uint)(u[6] - '0');
            canonical = "NumPad" + u[6];
            display = "Num" + u[6];
            return true;
        }

        // F1..F24
        if (u.Length is 2 or 3 && u[0] == 'F' && int.TryParse(u[1..], out int fNum) && fNum is >= 1 and <= 24)
        {
            vk = 0x70u + (uint)(fNum - 1);
            canonical = $"F{fNum}";
            display = canonical;
            isFunctionKey = true;
            return true;
        }

        switch (u)
        {
            case "LEFT":
            case "LEFTARROW":
            case "←":
                vk = 0x25; canonical = "Left"; display = "←"; return true;
            case "UP":
            case "UPARROW":
            case "↑":
                vk = 0x26; canonical = "Up"; display = "↑"; return true;
            case "RIGHT":
            case "RIGHTARROW":
            case "→":
                vk = 0x27; canonical = "Right"; display = "→"; return true;
            case "DOWN":
            case "DOWNARROW":
            case "↓":
                vk = 0x28; canonical = "Down"; display = "↓"; return true;

            case "SPACE":
            case "SPACEBAR":
                vk = 0x20; canonical = "Space"; display = "Space"; return true;
            case "TAB":
                vk = 0x09; canonical = "Tab"; display = "Tab"; return true;
            case "ENTER":
            case "RETURN":
                vk = 0x0D; canonical = "Enter"; display = "Enter"; return true;
            case "BACK":
            case "BACKSPACE":
                vk = 0x08; canonical = "Backspace"; display = "Backspace"; return true;
            case "HOME":
                vk = 0x24; canonical = "Home"; display = "Home"; return true;
            case "END":
                vk = 0x23; canonical = "End"; display = "End"; return true;
            case "PAGEUP":
            case "PRIOR":
            case "PGUP":
                vk = 0x21; canonical = "PageUp"; display = "PgUp"; return true;
            case "PAGEDOWN":
            case "NEXT":
            case "PGDN":
                vk = 0x22; canonical = "PageDown"; display = "PgDn"; return true;
            case "INSERT":
            case "INS":
                vk = 0x2D; canonical = "Insert"; display = "Ins"; return true;
            case "DELETE":
            case "DEL":
                vk = 0x2E; canonical = "Delete"; display = "Del"; return true;

            case "OEMMINUS":
            case "SUBTRACT":
            case "-":
                vk = 0xBD; canonical = "OemMinus"; display = "-"; return true;
            case "OEMPLUS":
            case "ADD":
            case "=":
            case "+":
                vk = 0xBB; canonical = "OemPlus"; display = "="; return true;
            case "OEM3":
            case "OEMTILDE":
            case "~":
            case "`":
                vk = 0xC0; canonical = "Oem3"; display = "`"; return true;
            case "OEMOPENBRACKETS":
            case "OEM4":
            case "[":
                vk = 0xDB; canonical = "OemOpenBrackets"; display = "["; return true;
            case "OEM6":
            case "OEMCLOSEBRACKETS":
            case "]":
                vk = 0xDD; canonical = "OemCloseBrackets"; display = "]"; return true;
            case "OEMCOMMA":
            case ",":
                vk = 0xBC; canonical = "OemComma"; display = ","; return true;
            case "OEMPERIOD":
            case ".":
                vk = 0xBE; canonical = "OemPeriod"; display = "."; return true;
            case "OEMQUESTION":
            case "OEM2":
            case "/":
                vk = 0xBF; canonical = "OemQuestion"; display = "/"; return true;
            case "OEMSEMICOLON":
            case "OEM1":
            case ";":
                vk = 0xBA; canonical = "OemSemicolon"; display = ";"; return true;
            case "OEMQUOTES":
            case "OEM7":
            case "'":
                vk = 0xDE; canonical = "OemQuotes"; display = "'"; return true;
            case "OEM5":
            case "OEMPIPE":
            case "\\":
                vk = 0xDC; canonical = "OemPipe"; display = "\\"; return true;

            default:
                return false;
        }
    }
}
