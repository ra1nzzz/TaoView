using System.Buffers;
using System.IO;
using System.Runtime.InteropServices;
using TaoView.Models;

namespace TaoView.Native;

public sealed record WindowAppIdentity(
    string? AppUserModelId,
    string? RelaunchCommand,
    string? RelaunchIconResource,
    string? RelaunchDisplayName,
    bool IsStandaloneApp,
    string AppGroupKey);

/// <summary>
/// Reads Win32 Shell window identity properties (SHGetPropertyStoreForWindow -> PKEY_AppUserModel_*)
/// and classifies standalone Chromium/Edge PWAs (both Win11 MSIX "!App" packages and classic "--app-id=" apps)
/// so they never collapse into the parent browser's Dock icon.
/// </summary>
public static class WindowIdentityHelper
{
    private const ushort VT_BSTR = 8;
    private const ushort VT_LPWSTR = 31;
    private const string AppsFolderPrefix = "shell:AppsFolder\\";
    private const string AppIdFlag = "--app-id=";

    private static readonly Guid IID_IPropertyStore = new("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");
    private static readonly Guid FMTID_AppUserModel = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");

    private static readonly PROPERTYKEY PKEY_AppUserModel_RelaunchCommand = new(FMTID_AppUserModel, 2);
    private static readonly PROPERTYKEY PKEY_AppUserModel_RelaunchIconResource = new(FMTID_AppUserModel, 3);
    private static readonly PROPERTYKEY PKEY_AppUserModel_RelaunchDisplayNameResource = new(FMTID_AppUserModel, 4);
    private static readonly PROPERTYKEY PKEY_AppUserModel_ID = new(FMTID_AppUserModel, 5);

    private static readonly HashSet<string> ChromiumBrowserProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "msedge", "msedge_proxy", "chrome", "chrome_proxy",
        "brave", "vivaldi", "opera", "arc", "chromium"
    };

    private static readonly HashSet<string> DefaultBrowserAumids = new(StringComparer.OrdinalIgnoreCase)
    {
        "MSEdge", "MSEdgeBeta", "MSEdgeDev", "MSEdgeCanary",
        "Chrome", "ChromeBeta", "ChromeDev", "ChromeCanary",
        "Brave", "BraveBeta", "BraveNightly",
        "Vivaldi", "OperaStable", "OperaGXStable"
    };

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public readonly struct PROPERTYKEY
    {
        public readonly Guid fmtid;
        public readonly uint pid;

        public PROPERTYKEY(Guid fmtid, uint pid)
        {
            this.fmtid = fmtid;
            this.pid = pid;
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    public struct PROPVARIANT
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public nint ptr;
    }

    [ComImport]
    [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint cProps);
        [PreserveSig] int GetAt(uint iProp, out PROPERTYKEY pkey);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
        [PreserveSig] int SetValue(ref PROPERTYKEY key, ref PROPVARIANT pv);
        [PreserveSig] int Commit();
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetPropertyStoreForWindow(
        nint hwnd,
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IPropertyStore? propertyStore);

    [DllImport("ole32.dll")]
    public static extern int PropVariantClear(ref PROPVARIANT pvar);

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int SHLoadIndirectString(string pszSource, [Out] char[] pszOutBuf, uint cchOutBuf, nint ppvReserved);

    public static WindowAppIdentity ReadWindowIdentity(nint hwnd, string processName, string executablePath)
    {
        string? aumid = null;
        string? relaunchCmd = null;
        string? relaunchIcon = null;
        string? relaunchDisplay = null;

        if (hwnd != 0)
        {
            IPropertyStore? store = null;
            try
            {
                Guid iid = IID_IPropertyStore;
                int hr = SHGetPropertyStoreForWindow(hwnd, ref iid, out store);
                if (hr == 0 && store is not null)
                {
                    aumid = ReadStringProperty(store, PKEY_AppUserModel_ID);
                    relaunchCmd = ReadStringProperty(store, PKEY_AppUserModel_RelaunchCommand);
                    relaunchIcon = ReadStringProperty(store, PKEY_AppUserModel_RelaunchIconResource);
                    string? rawName = ReadStringProperty(store, PKEY_AppUserModel_RelaunchDisplayNameResource);
                    relaunchDisplay = ResolveIndirectString(rawName);
                }
            }
            catch
            {
                // Non-fatal: some system/elevated windows refuse property store reads
            }
            finally
            {
                if (store is not null)
                {
                    try { Marshal.ReleaseComObject(store); } catch { }
                }
            }
        }

        return ClassifyIdentity(processName, executablePath, aumid, relaunchCmd, relaunchIcon, relaunchDisplay);
    }

    public static string? ReadAppUserModelIdFromPropertyStore(IPropertyStore store) =>
        ReadStringProperty(store, PKEY_AppUserModel_ID);

    public static WindowAppIdentity ClassifyIdentity(
        string processName,
        string executablePath,
        string? aumid,
        string? relaunchCommand,
        string? relaunchIconResource,
        string? relaunchDisplayName)
    {
        string? normAumid = TrimOrNull(aumid);
        string? normCmd = TrimOrNull(relaunchCommand);
        string? normIcon = TrimOrNull(relaunchIconResource);
        string? normName = TrimOrNull(relaunchDisplayName);

        ReadOnlySpan<char> appIdSpan = ReadOnlySpan<char>.Empty;
        bool hasAppId = normCmd is not null &&
            TryExtractChromiumAppIdSpan(normCmd.AsSpan(), out appIdSpan);
        bool hasAppFlag = hasAppId ||
            (normCmd is not null && normCmd.AsSpan().Contains("--app=".AsSpan(), StringComparison.OrdinalIgnoreCase));

        bool isBrowser = ChromiumBrowserProcesses.Contains(processName) ||
            processName.EndsWith("_proxy", StringComparison.OrdinalIgnoreCase);

        bool isStandalone = false;
        if (isBrowser)
        {
            if (hasAppFlag)
            {
                isStandalone = true;
            }
            else if (normAumid is not null)
            {
                isStandalone = !IsDefaultBrowserAumidSpan(normAumid.AsSpan());
            }
        }
        else if (normAumid is not null &&
            (normAumid.Contains('!', StringComparison.Ordinal) ||
             normAumid.Contains("_crx_", StringComparison.OrdinalIgnoreCase)))
        {
            isStandalone = true;
        }

        string groupKey;
        if (isStandalone)
        {
            if (normAumid is not null)
                groupKey = string.Concat("aumid:", normAumid);
            else if (hasAppId)
                groupKey = string.Concat("appid:".AsSpan(), appIdSpan);
            else if (normCmd is not null)
                groupKey = string.Concat("cmd:", normCmd);
            else
                groupKey = string.Concat("proc:", processName);
        }
        else
        {
            ReadOnlySpan<char> exeFile = !string.IsNullOrWhiteSpace(executablePath)
                ? Path.GetFileName(executablePath.AsSpan())
                : processName.AsSpan();
            groupKey = string.Concat("exe:".AsSpan(), exeFile);
        }

        return new WindowAppIdentity(normAumid, normCmd, normIcon, normName, isStandalone, groupKey);
    }

    public static bool IsDefaultBrowserAumid(string aumid)
    {
        if (string.IsNullOrEmpty(aumid)) return false;
        return IsDefaultBrowserAumidSpan(aumid.AsSpan().Trim());
    }

    private static bool IsDefaultBrowserAumidSpan(ReadOnlySpan<char> s)
    {
        if (s.IsEmpty) return false;

        if (s.IndexOf('!') >= 0 || s.Contains("_crx_".AsSpan(), StringComparison.OrdinalIgnoreCase))
            return false;

        if (s.StartsWith("MSEdge", StringComparison.OrdinalIgnoreCase))
        {
            return s.Length == 6 || s[6] == '.' ||
                s.Equals("MSEdgeBeta".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                s.StartsWith("MSEdgeBeta.".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                s.Equals("MSEdgeDev".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                s.StartsWith("MSEdgeDev.".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                s.Equals("MSEdgeCanary".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                s.StartsWith("MSEdgeCanary.".AsSpan(), StringComparison.OrdinalIgnoreCase);
        }

        if (s.StartsWith("Chrome", StringComparison.OrdinalIgnoreCase))
        {
            return s.Length == 6 || s[6] == '.' ||
                s.Equals("ChromeBeta".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                s.Equals("ChromeDev".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                s.Equals("ChromeCanary".AsSpan(), StringComparison.OrdinalIgnoreCase);
        }

        if (s.StartsWith("Brave", StringComparison.OrdinalIgnoreCase))
        {
            return s.Length == 5 || s[5] == '.' ||
                s.Equals("BraveBeta".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                s.Equals("BraveNightly".AsSpan(), StringComparison.OrdinalIgnoreCase);
        }

        return s.Equals("Vivaldi".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
            s.Equals("OperaStable".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
            s.Equals("OperaGXStable".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
            DefaultBrowserAumids.Contains(s.ToString());
    }

    public static string? ExtractChromiumAppId(string? argsOrCommand)
    {
        if (string.IsNullOrEmpty(argsOrCommand)) return null;
        return TryExtractChromiumAppIdSpan(argsOrCommand.AsSpan(), out ReadOnlySpan<char> span)
            ? new string(span)
            : null;
    }

    internal static bool TryExtractChromiumAppIdSpan(ReadOnlySpan<char> input, out ReadOnlySpan<char> appId)
    {
        appId = ReadOnlySpan<char>.Empty;
        if (input.Length <= AppIdFlag.Length) return false;
        if (input.IndexOf('-') < 0) return false;

        int idx = input.IndexOf(AppIdFlag.AsSpan(), StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return false;

        int start = idx + AppIdFlag.Length;
        if (start >= input.Length) return false;

        if (input[start] == '"')
        {
            int contentStart = start + 1;
            int closeOffset = input[contentStart..].IndexOf('"');
            if (closeOffset <= 0) return false;
            appId = input.Slice(contentStart, closeOffset);
            return true;
        }

        int end = start;
        while (end < input.Length && !char.IsWhiteSpace(input[end]))
        {
            end++;
        }

        if (end <= start) return false;
        appId = input.Slice(start, end - start);
        return true;
    }

    public static bool TrySplitCommandLine(string? commandLine, out string exePath, out string arguments)
    {
        exePath = string.Empty;
        arguments = string.Empty;
        if (string.IsNullOrWhiteSpace(commandLine)) return false;

        ReadOnlySpan<char> s = commandLine.AsSpan().Trim();
        if (s[0] == '"')
        {
            int close = s[1..].IndexOf('"');
            if (close <= 0) return false;
            close += 1;
            ReadOnlySpan<char> exeSpan = s.Slice(1, close - 1).Trim();
            if (exeSpan.IsEmpty) return false;
            exePath = new string(exeSpan);
            arguments = close + 1 < s.Length ? new string(s[(close + 1)..].Trim()) : string.Empty;
            return true;
        }

        int space = s.IndexOf(' ');
        if (space < 0)
        {
            exePath = new string(s);
            return true;
        }

        ReadOnlySpan<char> unquotedExe = s[..space].Trim();
        if (unquotedExe.IsEmpty) return false;
        exePath = new string(unquotedExe);
        arguments = new string(s[(space + 1)..].Trim());
        return true;
    }

    public static bool IsPinnedAppMatch(PinnedAppItem pin, WindowItem win)
    {
        if (pin.Kind == PinnedItemKind.WindowsSettings)
            return string.Equals(win.ProcessName, "SystemSettings", StringComparison.OrdinalIgnoreCase);

        if (pin.Kind != PinnedItemKind.App) return false;

        // 1. Exact AUMID match (zero-allocation span path)
        ReadOnlySpan<char> pinAumid = GetEffectivePinAumidSpan(pin);
        ReadOnlySpan<char> winAumid = win.AppUserModelId.AsSpan();
        if (!pinAumid.IsEmpty && !winAumid.IsEmpty)
        {
            return pinAumid.Equals(winAumid, StringComparison.OrdinalIgnoreCase);
        }

        // 2. Chromium --app-id match (zero-allocation span parser)
        bool hasPinAppId = TryExtractChromiumAppIdSpan(pin.Arguments.AsSpan(), out ReadOnlySpan<char> pinAppId);
        bool hasWinAppId = TryExtractChromiumAppIdSpan(win.RelaunchCommand.AsSpan(), out ReadOnlySpan<char> winAppId);
        if (hasPinAppId || hasWinAppId)
        {
            return hasPinAppId && hasWinAppId &&
                pinAppId.Equals(winAppId, StringComparison.OrdinalIgnoreCase);
        }

        // 3. Standalone apps (Edge PWAs, MSIX apps) must never match generic browser pins
        if (win.IsStandaloneApp || !pinAumid.IsEmpty)
        {
            return false;
        }

        // 4. Standard Win32 executable / process match
        if (!string.IsNullOrEmpty(pin.ExecutablePath))
        {
            if (!string.IsNullOrEmpty(win.ExecutablePath) &&
                string.Equals(pin.ExecutablePath, win.ExecutablePath, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            ReadOnlySpan<char> pinExeName = Path.GetFileNameWithoutExtension(pin.ExecutablePath.AsSpan());
            if (!pinExeName.IsEmpty &&
                pinExeName.Equals(win.ProcessName.AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static string? GetEffectivePinAumid(PinnedAppItem pin)
    {
        ReadOnlySpan<char> span = GetEffectivePinAumidSpan(pin);
        if (span.IsEmpty) return null;
        if (!string.IsNullOrEmpty(pin.AppUserModelId) && span.Length == pin.AppUserModelId.Length)
            return pin.AppUserModelId;
        return new string(span);
    }

    internal static ReadOnlySpan<char> GetEffectivePinAumidSpan(PinnedAppItem pin)
    {
        if (!string.IsNullOrEmpty(pin.AppUserModelId))
        {
            ReadOnlySpan<char> trimmed = pin.AppUserModelId.AsSpan().Trim();
            if (!trimmed.IsEmpty) return trimmed;
        }

        if (!string.IsNullOrEmpty(pin.ExecutablePath) &&
            pin.ExecutablePath.Length > AppsFolderPrefix.Length &&
            (pin.ExecutablePath[0] == 's' || pin.ExecutablePath[0] == 'S'))
        {
            ReadOnlySpan<char> exe = pin.ExecutablePath.AsSpan();
            if (exe.StartsWith(AppsFolderPrefix.AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                ReadOnlySpan<char> id = exe[AppsFolderPrefix.Length..].Trim();
                if (!id.IsEmpty) return id;
            }
        }

        return ReadOnlySpan<char>.Empty;
    }

    private static string? TrimOrNull(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        ReadOnlySpan<char> span = value.AsSpan();
        int start = 0;
        while (start < span.Length && char.IsWhiteSpace(span[start])) start++;
        if (start == span.Length) return null;
        int end = span.Length - 1;
        while (end > start && char.IsWhiteSpace(span[end])) end--;
        if (start == 0 && end == span.Length - 1) return value;
        return new string(span.Slice(start, end - start + 1));
    }

    private static string? ReadStringProperty(IPropertyStore store, PROPERTYKEY key)
    {
        PROPVARIANT pv = default;
        try
        {
            if (store.GetValue(ref key, out pv) != 0) return null;
            if (pv.vt == VT_LPWSTR && pv.ptr != 0)
                return Marshal.PtrToStringUni(pv.ptr);
            if (pv.vt == VT_BSTR && pv.ptr != 0)
                return Marshal.PtrToStringBSTR(pv.ptr);
            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            try { PropVariantClear(ref pv); } catch { }
        }
    }

    private static string? ResolveIndirectString(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string s = TrimOrNull(raw) ?? string.Empty;
        if (s.Length == 0) return null;
        if (s[0] != '@') return s;

        char[] buf = ArrayPool<char>.Shared.Rent(256);
        try
        {
            if (SHLoadIndirectString(s, buf, (uint)buf.Length, 0) != 0)
                return null;
            int len = Array.IndexOf(buf, '\0');
            if (len < 0) len = buf.Length;
            ReadOnlySpan<char> result = buf.AsSpan(0, len).Trim();
            return result.IsEmpty ? null : new string(result);
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buf);
        }
    }
}
