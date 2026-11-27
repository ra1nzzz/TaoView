using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace TaoView.Native;

public enum ConsoleOriginVerdict
{
    AllowUserInteractive,
    SilenceBackground
}

public sealed record ConsoleProcessContext(
    int Pid,
    string ProcessName,
    int ParentPid,
    string ParentProcessName,
    string GrandparentProcessName,
    string CommandLine);

/// <summary>
/// Fast zero-WMI classifier distinguishing user-manually-opened terminals/shells from
/// scheduled-task, service, WMI, daemon, or non-interactive script console windows.
/// </summary>
public static class ConsoleOriginClassifier
{
    private static readonly HashSet<string> ConsoleTargetProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd", "powershell", "pwsh", "conhost", "python", "node", "bash", "wsl", "wscript", "cscript",
        "tunnel-client", "tutti-computer-companion"
    };

    private static readonly HashSet<string> InteractiveShellProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd", "powershell", "pwsh", "bash", "wsl", "windowsterminal", "wt"
    };

    private static readonly HashSet<string> UserLauncherParents = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "taoview", "searchhost", "startmenuexperiencehost", "shellexperiencehost",
        "utools", "flow.launcher", "powertoys.powerlauncher", "everything",
        "windowsterminal", "wt", "openconsole",
        "code", "cursor", "windsurf", "devenv", "idea64", "rider64", "pycharm64", "webstorm64",
        "zed", "sublime_text", "totalcmd64"
    };

    private static readonly HashSet<string> AutomatedSystemParents = new(StringComparer.OrdinalIgnoreCase)
    {
        "svchost", "services", "wmiprvse", "taskhostw", "taskeng", "schtasks",
        "msiexec", "sihost", "wininit", "dllhost", "pythonw",
        "herdr-core", "herdr", "kimi-cu", "talamus-mcp", "codex", "agy", "claude",
        "lingxi", "wps 灵犀", "ollama", "ollama app", "msedge", "chrome"
    };

    private static readonly Regex NonInteractiveFlagRegex = new(
        @"(?i)(\s/[ck]\s|\s-file\s|\s-command\s|\s-encodedcommand\s|\s-enc\s|\s-noninteractive\b|\s-windowstyle\s+hidden\b|\.(bat|cmd|ps1|py|pyw|js|mjs|cjs|sh)\b)",
        RegexOptions.Compiled);

    private const uint TH32CS_SNAPPROCESS = 0x00000002;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint PROCESS_VM_READ = 0x0010;
    private const uint PROCESS_QUERY_INFORMATION = 0x0400;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public nuint th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_BASIC_INFORMATION
    {
        public nint Reserved1;
        public nint PebBaseAddress;
        public nint Reserved2_0;
        public nint Reserved2_1;
        public nuint UniqueProcessId;
        public nint InheritedFromUniqueProcessId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UNICODE_STRING
    {
        public ushort Length;
        public ushort MaximumLength;
        public nint Buffer;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32FirstW(nint hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32NextW(nint hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(nint hProcess, nint lpBaseAddress, byte[] lpBuffer, nuint nSize, out nuint lpNumberOfBytesRead);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint hObject);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(nint processHandle, int processInformationClass, ref PROCESS_BASIC_INFORMATION processInformation, int processInformationLength, out int returnLength);

    public static bool IsTargetConsoleClass(string? className) =>
        string.Equals(className, "ConsoleWindowClass", StringComparison.OrdinalIgnoreCase);

    public static bool IsTargetConsoleProcess(string? processName)
    {
        string norm = NormalizeProcName(processName);
        return norm.Length > 0 && ConsoleTargetProcesses.Contains(norm);
    }

    /// <summary>
    /// Pure unit-testable classifier: preserves user-opened terminals/shells and isolates
    /// scheduled tasks, services, WMI/daemon children, and non-interactive script consoles.
    /// </summary>
    public static ConsoleOriginVerdict Classify(
        string? processName,
        string? parentProcessName,
        string? grandparentProcessName,
        string? commandLine,
        IEnumerable<string>? userWhitelist = null)
    {
        string proc = NormalizeProcName(processName);
        string parent = NormalizeProcName(parentProcessName);
        string gp = NormalizeProcName(grandparentProcessName);
        string cmd = commandLine ?? string.Empty;

        // 1. User whitelist always wins
        if (userWhitelist is not null)
        {
            foreach (string entry in userWhitelist)
            {
                if (string.IsNullOrWhiteSpace(entry)) continue;
                string token = entry.Trim();
                if (proc.Equals(NormalizeProcName(token), StringComparison.OrdinalIgnoreCase) ||
                    cmd.Contains(token, StringComparison.OrdinalIgnoreCase))
                {
                    return ConsoleOriginVerdict.AllowUserInteractive;
                }
            }
        }

        // 2. Windows Terminal interactive window is ALWAYS preserved for the user
        if (proc is "windowsterminal" or "wt")
        {
            return ConsoleOriginVerdict.AllowUserInteractive;
        }

        // 3. Explicit automated / scheduled-task / service / WMI / daemon parents -> SILENCE!
        if (AutomatedSystemParents.Contains(parent) || AutomatedSystemParents.Contains(gp))
        {
            return ConsoleOriginVerdict.SilenceBackground;
        }

        // 4. Non-interactive script runners (cmd /c, powershell -File/-Command/-WindowStyle Hidden, python foo.py)
        bool hasNonInteractiveFlags = NonInteractiveFlagRegex.IsMatch(cmd);
        if (hasNonInteractiveFlags)
        {
            // Even if launched from explorer (e.g. startup shortcut .bat/.cmd), non-interactive script with WindowStyle Hidden is background
            if (cmd.Contains("-WindowStyle Hidden", StringComparison.OrdinalIgnoreCase) ||
                cmd.Contains("-NonInteractive", StringComparison.OrdinalIgnoreCase) ||
                !UserLauncherParents.Contains(parent))
            {
                return ConsoleOriginVerdict.SilenceBackground;
            }
        }

        // 5. Explicitly launched by user shell / IDE / launcher with interactive shell -> ALLOW!
        if (UserLauncherParents.Contains(parent) && InteractiveShellProcesses.Contains(proc))
        {
            return ConsoleOriginVerdict.AllowUserInteractive;
        }

        // 6. Orphaned console process whose parent already died, running a script -> SILENCE!
        if (string.IsNullOrEmpty(parent) && (hasNonInteractiveFlags || !InteractiveShellProcesses.Contains(proc)))
        {
            return ConsoleOriginVerdict.SilenceBackground;
        }

        // 7. Non-shell console executable (python/node/tunnel-client) not hosted by user terminal -> SILENCE!
        if (!InteractiveShellProcesses.Contains(proc) && !UserLauncherParents.Contains(parent))
        {
            return ConsoleOriginVerdict.SilenceBackground;
        }

        return ConsoleOriginVerdict.AllowUserInteractive;
    }

    public static ConsoleProcessContext? InspectProcessTree(int pid)
    {
        if (pid <= 0) return null;
        try
        {
            var map = SnapshotProcessParents();
            if (!map.TryGetValue(pid, out var info)) return null;

            string procName = NormalizeProcName(info.Name);
            int parentPid = info.ParentPid;
            string parentName = map.TryGetValue(parentPid, out var pInfo) ? NormalizeProcName(pInfo.Name) : string.Empty;
            string gpName = pInfo.ParentPid > 0 && map.TryGetValue(pInfo.ParentPid, out var gpInfo)
                ? NormalizeProcName(gpInfo.Name)
                : string.Empty;

            // If window belongs to conhost.exe, its parent is the actual console app (cmd/powershell/python)!
            if (procName == "conhost" && parentPid > 0 && map.TryGetValue(parentPid, out var hostInfo))
            {
                int realPid = parentPid;
                string realName = NormalizeProcName(hostInfo.Name);
                int realParentPid = hostInfo.ParentPid;
                string realParentName = map.TryGetValue(realParentPid, out var rpInfo) ? NormalizeProcName(rpInfo.Name) : string.Empty;
                string realGpName = rpInfo.ParentPid > 0 && map.TryGetValue(rpInfo.ParentPid, out var rgpInfo)
                    ? NormalizeProcName(rgpInfo.Name)
                    : string.Empty;
                string realCmd = TryReadProcessCommandLine(realPid);
                return new ConsoleProcessContext(realPid, realName, realParentPid, realParentName, realGpName, realCmd);
            }

            string cmd = TryReadProcessCommandLine(pid);
            return new ConsoleProcessContext(pid, procName, parentPid, parentName, gpName, cmd);
        }
        catch
        {
            return null;
        }
    }

    private static Dictionary<int, (string Name, int ParentPid)> SnapshotProcessParents()
    {
        var map = new Dictionary<int, (string Name, int ParentPid)>(256);
        nint snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap == 0 || snap == -1) return map;
        try
        {
            var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (Process32FirstW(snap, ref entry))
            {
                do
                {
                    map[(int)entry.th32ProcessID] = (entry.szExeFile ?? string.Empty, (int)entry.th32ParentProcessID);
                }
                while (Process32NextW(snap, ref entry));
            }
        }
        finally
        {
            CloseHandle(snap);
        }
        return map;
    }

    private static string TryReadProcessCommandLine(int pid)
    {
        if (pid <= 4) return string.Empty;
        nint hProc = OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_VM_READ, false, (uint)pid);
        if (hProc == 0) return string.Empty;
        try
        {
            var pbi = new PROCESS_BASIC_INFORMATION();
            if (NtQueryInformationProcess(hProc, 0, ref pbi, Marshal.SizeOf<PROCESS_BASIC_INFORMATION>(), out _) != 0 ||
                pbi.PebBaseAddress == 0)
            {
                return string.Empty;
            }

            // 64-bit PEB: ProcessParameters pointer is at offset 0x20; RTL_USER_PROCESS_PARAMETERS.CommandLine is at offset 0x70
            int ptrSize = IntPtr.Size;
            int pebParamsOffset = ptrSize == 8 ? 0x20 : 0x10;
            int cmdLineOffset = ptrSize == 8 ? 0x70 : 0x40;

            byte[] ptrBuf = new byte[ptrSize];
            if (!ReadProcessMemory(hProc, pbi.PebBaseAddress + pebParamsOffset, ptrBuf, (nuint)ptrSize, out _))
                return string.Empty;

            nint procParamsAddr = ptrSize == 8
                ? (nint)BitConverter.ToInt64(ptrBuf, 0)
                : BitConverter.ToInt32(ptrBuf, 0);
            if (procParamsAddr == 0) return string.Empty;

            int usSize = Marshal.SizeOf<UNICODE_STRING>();
            byte[] usBuf = new byte[usSize];
            if (!ReadProcessMemory(hProc, procParamsAddr + cmdLineOffset, usBuf, (nuint)usSize, out _))
                return string.Empty;

            var handle = GCHandle.Alloc(usBuf, GCHandleType.Pinned);
            UNICODE_STRING us;
            try { us = Marshal.PtrToStructure<UNICODE_STRING>(handle.AddrOfPinnedObject()); }
            finally { handle.Free(); }

            if (us.Length == 0 || us.Buffer == 0) return string.Empty;
            int bytesToRead = Math.Min((int)us.Length, 4096);
            byte[] strBuf = new byte[bytesToRead];
            if (!ReadProcessMemory(hProc, us.Buffer, strBuf, (nuint)bytesToRead, out nuint read) || read == 0)
                return string.Empty;

            return Encoding.Unicode.GetString(strBuf, 0, (int)read).TrimEnd('\0');
        }
        catch
        {
            return string.Empty;
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    internal static string NormalizeProcName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;
        string s = Path.GetFileName(name.Trim().Trim('"'));
        if (s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            s = s[..^4];
        return s.ToLowerInvariant();
    }
}
