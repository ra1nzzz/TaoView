using System.Diagnostics;
using System.Runtime.InteropServices;
using TaoView.Models;

namespace TaoView.Native;

/// <summary>
/// Clean-room MIT Windows memory reclamation engine built strictly on documented Win32/NTAPI primitives:
/// 1) Enables SeProfileSingleProcessPrivilege &amp; SeIncreaseQuotaPrivilege when permitted (graceful degrade if unelevated).
/// 2) Trims accessible process working sets via psapi.dll EmptyWorkingSet + SetProcessWorkingSetSizeEx.
/// 3) Invokes ntdll.dll NtSetSystemInformation(SystemMemoryListInformation = 0x50) for MemoryEmptyWorkingSets,
///    MemoryFlushModifiedList, MemoryPurgeLowPriorityStandbyList, and MemoryPurgeStandbyList.
/// 4) Flushes system file cache via SetSystemFileCacheSize when SeIncreaseQuotaPrivilege is active.
/// </summary>
public static class MemoryCleaner
{
    private const int SystemMemoryListInformation = 80; // 0x50
    private const int MemoryEmptyWorkingSets = 2;
    private const int MemoryFlushModifiedList = 3;
    private const int MemoryPurgeStandbyList = 4;
    private const int MemoryPurgeLowPriorityStandbyList = 5;

    private const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
    private const uint TOKEN_QUERY = 0x0008;
    private const uint SE_PRIVILEGE_ENABLED = 0x00000002;
    private const uint PROCESS_SET_QUOTA = 0x0100;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES
    {
        public uint PrivilegeCount;
        public LUID Luid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSizeEx(nint hProcess, nint dwMinimumWorkingSetSize, nint dwMaximumWorkingSetSize, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetSystemFileCacheSize(nuint MinimumFileCacheSize, nuint MaximumFileCacheSize, uint Flags);

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool EmptyWorkingSet(nint hProcess);

    [DllImport("ntdll.dll")]
    private static extern int NtSetSystemInformation(int SystemInformationClass, ref int SystemInformation, int SystemInformationLength);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(nint ProcessHandle, uint DesiredAccess, out nint TokenHandle);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LookupPrivilegeValueW(string? lpSystemName, string lpName, out LUID lpLuid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(
        nint TokenHandle,
        bool DisableAllPrivileges,
        ref TOKEN_PRIVILEGES NewState,
        uint BufferLength,
        nint PreviousState,
        nint ReturnLength);

    public static CleanupResult CleanNow()
    {
        var (beforeUsedBytes, beforeAvailBytes, totalBytes) = SampleMemoryBytes();
        var categories = new List<string>();
        bool usedElevatedApi = false;

        // 1. Best-effort enable kernel memory list privileges (gracefully no-ops when unelevated)
        bool hasProfilePriv = TryEnablePrivilege("SeProfileSingleProcessPrivilege");
        bool hasQuotaPriv = TryEnablePrivilege("SeIncreaseQuotaPrivilege");

        // 2. Trim current & accessible user process working sets
        int trimmedProcs = TrimAllProcessWorkingSets();
        if (trimmedProcs > 0)
        {
            categories.Add($"工作集 ({trimmedProcs} 进程)");
        }

        // 3. Flush system file cache if SeIncreaseQuotaPrivilege succeeded
        if (hasQuotaPriv)
        {
            try
            {
                nuint flushAll = unchecked((nuint)(-1L));
                if (SetSystemFileCacheSize(flushAll, flushAll, 0))
                {
                    usedElevatedApi = true;
                    categories.Add("系统文件缓存");
                }
            }
            catch { }
        }

        // 4. Invoke NtSetSystemInformation(SystemMemoryListInformation) when SeProfileSingleProcessPrivilege succeeded
        if (hasProfilePriv)
        {
            if (TryMemoryListCommand(MemoryEmptyWorkingSets))
            {
                usedElevatedApi = true;
            }
            if (TryMemoryListCommand(MemoryFlushModifiedList))
            {
                usedElevatedApi = true;
                categories.Add("修改页刷盘");
            }
            if (TryMemoryListCommand(MemoryPurgeLowPriorityStandbyList))
            {
                usedElevatedApi = true;
            }
            if (TryMemoryListCommand(MemoryPurgeStandbyList))
            {
                usedElevatedApi = true;
                categories.Add("备用内存列表");
            }
        }

        // Allow Windows memory manager to update counters cleanly
        Thread.Sleep(150);

        var (afterUsedBytes, afterAvailBytes, _) = SampleMemoryBytes();
        long freedBytes = afterAvailBytes > beforeAvailBytes
            ? (long)(afterAvailBytes - beforeAvailBytes)
            : (beforeUsedBytes > afterUsedBytes ? (long)(beforeUsedBytes - afterUsedBytes) : 0L);

        const double gb = 1024.0 * 1024.0 * 1024.0;
        double beforeUsedGb = Math.Round(beforeUsedBytes / gb, 2);
        double afterUsedGb = Math.Round(afterUsedBytes / gb, 2);

        string summary = FormatMemorySummary(freedBytes, trimmedProcs);

        return new CleanupResult
        {
            Success = true,
            Kind = "Memory",
            FreedBytes = freedBytes,
            TrimmedProcessesCount = trimmedProcs,
            BeforeUsedGb = beforeUsedGb,
            AfterUsedGb = afterUsedGb,
            UsedElevatedApi = usedElevatedApi,
            CleanedCategories = categories,
            SummaryText = summary
        };
    }

    private static string FormatMemorySummary(long freedBytes, int trimmedProcs)
    {
        double mb = freedBytes / (1024.0 * 1024.0);
        if (mb >= 1024.0)
            return $"已释放 {mb / 1024.0:0.00} GB";
        if (mb >= 1.0)
            return $"已释放 {mb:0} MB";
        return trimmedProcs > 0 ? $"已优化 {trimmedProcs} 进程" : "内存已处于最佳状态";
    }

    private static int TrimAllProcessWorkingSets()
    {
        int count = 0;
        try
        {
            GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
            using var self = Process.GetCurrentProcess();
            if (EmptyWorkingSet(self.Handle)) count++;
        }
        catch { }

        int selfPid = Environment.ProcessId;
        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                if (proc.Id <= 4 || proc.Id == selfPid) continue;
                nint hProc = OpenProcess(PROCESS_SET_QUOTA | PROCESS_QUERY_LIMITED_INFORMATION, false, proc.Id);
                if (hProc == 0) continue;
                try
                {
                    if (EmptyWorkingSet(hProc) || SetProcessWorkingSetSizeEx(hProc, -1, -1, 0))
                    {
                        count++;
                    }
                }
                finally
                {
                    CloseHandle(hProc);
                }
            }
            catch
            {
                // Protected / elevated processes are skipped silently
            }
            finally
            {
                proc.Dispose();
            }
        }
        return count;
    }

    private static bool TryMemoryListCommand(int command)
    {
        try
        {
            int cmd = command;
            return NtSetSystemInformation(SystemMemoryListInformation, ref cmd, sizeof(int)) == 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryEnablePrivilege(string privilegeName)
    {
        nint token = 0;
        try
        {
            using var cur = Process.GetCurrentProcess();
            if (!OpenProcessToken(cur.Handle, TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out token) || token == 0)
                return false;

            if (!LookupPrivilegeValueW(null, privilegeName, out LUID luid))
                return false;

            var tp = new TOKEN_PRIVILEGES
            {
                PrivilegeCount = 1,
                Luid = luid,
                Attributes = SE_PRIVILEGE_ENABLED
            };

            if (!AdjustTokenPrivileges(token, false, ref tp, 0, 0, 0))
                return false;

            // ERROR_SUCCESS (0) means privilege was actually assigned; ERROR_NOT_ALL_ASSIGNED (1300) means unelevated
            return Marshal.GetLastWin32Error() == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (token != 0) CloseHandle(token);
        }
    }

    /// <summary>
    /// Lightweight self-process working-set trim (borrowed from WindowsEx's trim_process_working_set).
    /// Releases cold startup/shader/bitmap pages back to the OS standby list with zero GC pause.
    /// </summary>
    public static void TrimCurrentProcessWorkingSetSafe()
    {
        try
        {
            using var cur = Process.GetCurrentProcess();
            EmptyWorkingSet(cur.Handle);
        }
        catch { }
    }

    private static (ulong UsedBytes, ulong AvailBytes, ulong TotalBytes) SampleMemoryBytes()
    {
        var ms = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref ms) || ms.ullTotalPhys == 0) return (0, 0, 0);
        return (ms.ullTotalPhys - ms.ullAvailPhys, ms.ullAvailPhys, ms.ullTotalPhys);
    }
}
