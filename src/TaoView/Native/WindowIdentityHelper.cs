using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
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

    private static readonly Regex AppIdRegex = new(@"--app-id=(?:""([^""]+)""|(\S+))", RegexOptions.IgnoreCase | RegexOptions.Compiled);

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
    private static extern int SHLoadIndirectString(string pszSource, StringBuilder pszOutBuf, uint cchOutBuf, nint ppvReserved);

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
        string? normAumid = string.IsNullOrWhiteSpace(aumid) ? null : aumid.Trim();
        string? normCmd = string.IsNullOrWhiteSpace(relaunchCommand) ? null : relaunchCommand.Trim();
        string? normIcon = string.IsNullOrWhiteSpace(relaunchIconResource) ? null : relaunchIconResource.Trim();
        string? normName = string.IsNullOrWhiteSpace(relaunchDisplayName) ? null : relaunchDisplayName.Trim();

        string? appId = ExtractChromiumAppId(normCmd);
        bool hasAppFlag = !string.IsNullOrEmpty(appId) ||
                          (normCmd is not null && normCmd.Contains("--app=", StringComparison.OrdinalIgnoreCase));

        bool isBrowser = ChromiumBrowserProcesses.Contains(processName) ||
                         processName.EndsWith("_proxy", StringComparison.OrdinalIgnoreCase);

        bool isStandalone = false;
        if (isBrowser)
        {
            if (hasAppFlag)
            {
                isStandalone = true;
            }
            else if (!string.IsNullOrEmpty(normAumid))
            {
                isStandalone = !IsDefaultBrowserAumid(normAumid);
            }
        }
        else if (!string.IsNullOrEmpty(normAumid) &&
                 (normAumid.Contains('!', StringComparison.Ordinal) || normAumid.Contains("_crx_", StringComparison.OrdinalIgnoreCase)))
        {
            // UWP / MSIX / packaged web apps (e.g. ApplicationFrameHost hosting packaged apps)
            isStandalone = true;
        }

        string groupKey;
        if (isStandalone)
        {
            if (!string.IsNullOrEmpty(normAumid))
                groupKey = "aumid:" + normAumid;
            else if (!string.IsNullOrEmpty(appId))
                groupKey = "appid:" + appId;
            else if (!string.IsNullOrEmpty(normCmd))
                groupKey = "cmd:" + normCmd;
            else
                groupKey = "proc:" + processName;
        }
        else
        {
            string exeFile = !string.IsNullOrWhiteSpace(executablePath)
                ? Path.GetFileName(executablePath)
                : processName;
            groupKey = "exe:" + exeFile;
        }

        return new WindowAppIdentity(normAumid, normCmd, normIcon, normName, isStandalone, groupKey);
    }

    public static bool IsDefaultBrowserAumid(string aumid)
    {
        string s = aumid.Trim();
        if (DefaultBrowserAumids.Contains(s)) return true;

        // Edge/Chrome profile-scoped browser AUMIDs look like "MSEdge.UserData.Profile1" or "Chrome.ABC123"
        // whereas PWAs always contain "_crx_" (classic) or "!" (Win11 MSIX package like "muse.ai-B8452CE7_...!App").
        if (s.Contains('!', StringComparison.Ordinal) || s.Contains("_crx_", StringComparison.OrdinalIgnoreCase))
            return false;

        if (s.StartsWith("MSEdge.", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("MSEdgeBeta.", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("MSEdgeDev.", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("MSEdgeCanary.", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("Chrome.", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("Brave.", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    public static string? ExtractChromiumAppId(string? argsOrCommand)
    {
        if (string.IsNullOrWhiteSpace(argsOrCommand)) return null;
        var m = AppIdRegex.Match(argsOrCommand);
        if (!m.Success) return null;
        return !string.IsNullOrEmpty(m.Groups[1].Value) ? m.Groups[1].Value : m.Groups[2].Value;
    }

    public static bool TrySplitCommandLine(string? commandLine, out string exePath, out string arguments)
    {
        exePath = string.Empty;
        arguments = string.Empty;
        if (string.IsNullOrWhiteSpace(commandLine)) return false;

        string s = commandLine.Trim();
        if (s[0] == '"')
        {
            int close = s.IndexOf('"', 1);
            if (close <= 1) return false;
            exePath = s[1..close].Trim();
            arguments = close + 1 < s.Length ? s[(close + 1)..].Trim() : string.Empty;
            return exePath.Length > 0;
        }

        int space = s.IndexOf(' ');
        if (space < 0)
        {
            exePath = s;
            return true;
        }
        exePath = s[..space].Trim();
        arguments = s[(space + 1)..].Trim();
        return exePath.Length > 0;
    }

    public static bool IsPinnedAppMatch(PinnedAppItem pin, WindowItem win)
    {
        if (pin.Kind == PinnedItemKind.WindowsSettings)
            return string.Equals(win.ProcessName, "SystemSettings", StringComparison.OrdinalIgnoreCase);

        if (pin.Kind != PinnedItemKind.App) return false;

        // 1. Exact AUMID match (handles Win11 MSIX Edge PWAs like Muse and classic AUMID pins)
        string? pinAumid = GetEffectivePinAumid(pin);
        if (!string.IsNullOrEmpty(pinAumid) && !string.IsNullOrEmpty(win.AppUserModelId))
        {
            return string.Equals(pinAumid, win.AppUserModelId, StringComparison.OrdinalIgnoreCase);
        }

        // 2. Chromium --app-id match (handles classic msedge_proxy.exe --app-id=... shortcuts)
        string? pinAppId = ExtractChromiumAppId(pin.Arguments);
        string? winAppId = ExtractChromiumAppId(win.RelaunchCommand);
        if (!string.IsNullOrEmpty(pinAppId) || !string.IsNullOrEmpty(winAppId))
        {
            return !string.IsNullOrEmpty(pinAppId) &&
                   !string.IsNullOrEmpty(winAppId) &&
                   string.Equals(pinAppId, winAppId, StringComparison.OrdinalIgnoreCase);
        }

        // 3. CRITICAL: Standalone apps (Edge PWAs, MSIX apps) must NEVER match generic browser pins (e.g. pin-edge)!
        if (win.IsStandaloneApp || !string.IsNullOrEmpty(pinAumid))
        {
            return false;
        }

        // 4. Standard Win32 executable / process match
        if (!string.IsNullOrEmpty(pin.ExecutablePath) &&
            !string.IsNullOrEmpty(win.ExecutablePath) &&
            string.Equals(pin.ExecutablePath, win.ExecutablePath, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string pinExeName = string.IsNullOrWhiteSpace(pin.ExecutablePath)
            ? string.Empty
            : Path.GetFileNameWithoutExtension(pin.ExecutablePath);
        return !string.IsNullOrEmpty(pinExeName) &&
               string.Equals(win.ProcessName, pinExeName, StringComparison.OrdinalIgnoreCase);
    }

    public static string? GetEffectivePinAumid(PinnedAppItem pin)
    {
        if (!string.IsNullOrWhiteSpace(pin.AppUserModelId))
            return pin.AppUserModelId.Trim();

        const string prefix = "shell:AppsFolder\\";
        if (!string.IsNullOrWhiteSpace(pin.ExecutablePath) &&
            pin.ExecutablePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            string id = pin.ExecutablePath[prefix.Length..].Trim();
            return id.Length > 0 ? id : null;
        }
        return null;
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
        string s = raw.Trim();
        if (!s.StartsWith('@')) return s;

        var sb = new StringBuilder(256);
        return SHLoadIndirectString(s, sb, (uint)sb.Capacity, 0) == 0 && sb.Length > 0
            ? sb.ToString().Trim()
            : null;
    }
}
