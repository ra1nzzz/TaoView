#include "system_metrics.h"
#include <psapi.h>
#include <shellapi.h>
#include <cstdio>

namespace tao {

namespace {

uint64_t FileTimeToU64(const FILETIME& ft) noexcept {
    return (static_cast<uint64_t>(ft.dwHighDateTime) << 32) | ft.dwLowDateTime;
}

double ClampPct(double p) noexcept {
    if (p < 0.0) return 0.0;
    if (p > 100.0) return 100.0;
    return p;
}

void CleanDirectoryOldFiles(const wchar_t* dirPath, const FILETIME& cutoffFt, int depth,
                            int* outDeleted, uint64_t* outBytes) noexcept {
    if (!dirPath || depth > 4) return;
    wchar_t pattern[MAX_PATH];
    if (std::swprintf(pattern, MAX_PATH, L"%s\\*", dirPath) <= 0) return;

    WIN32_FIND_DATAW fd{};
    HANDLE hFind = FindFirstFileW(pattern, &fd);
    if (hFind == INVALID_HANDLE_VALUE) return;

    do {
        if (wcscmp(fd.cFileName, L".") == 0 || wcscmp(fd.cFileName, L"..") == 0) continue;
        wchar_t full[MAX_PATH];
        if (std::swprintf(full, MAX_PATH, L"%s\\%s", dirPath, fd.cFileName) <= 0) continue;

        if ((fd.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0) continue;
        if ((fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0) {
            CleanDirectoryOldFiles(full, cutoffFt, depth + 1, outDeleted, outBytes);
            RemoveDirectoryW(full); // only succeeds if now empty
        } else if (CompareFileTime(&fd.ftLastWriteTime, &cutoffFt) < 0) {
            uint64_t sz = (static_cast<uint64_t>(fd.nFileSizeHigh) << 32) | fd.nFileSizeLow;
            if (DeleteFileW(full)) {
                if (outDeleted) ++(*outDeleted);
                if (outBytes) *outBytes += sz;
            }
        }
    } while (FindNextFileW(hFind, &fd));

    FindClose(hFind);
}

} // namespace

SystemMetricsSnapshot SystemMetricsCollector::Sample() noexcept {
    SystemMetricsSnapshot s{};

    // 1. CPU via GetSystemTimes delta
    FILETIME ftIdle{}, ftKernel{}, ftUser{};
    if (GetSystemTimes(&ftIdle, &ftKernel, &ftUser)) {
        uint64_t idle = FileTimeToU64(ftIdle);
        uint64_t kernel = FileTimeToU64(ftKernel);
        uint64_t user = FileTimeToU64(ftUser);
        if (m_hasPrevCpu) {
            uint64_t dIdle = idle - m_prevIdle;
            uint64_t dKernel = kernel - m_prevKernel;
            uint64_t dUser = user - m_prevUser;
            uint64_t dTotal = dKernel + dUser;
            if (dTotal > 0 && dTotal >= dIdle) {
                s.cpuPercent = ClampPct(static_cast<double>(dTotal - dIdle) * 100.0 / static_cast<double>(dTotal));
            }
        }
        m_prevIdle = idle;
        m_prevKernel = kernel;
        m_prevUser = user;
        m_hasPrevCpu = true;
    }

    // 2. RAM via GlobalMemoryStatusEx
    MEMORYSTATUSEX mem{};
    mem.dwLength = sizeof(mem);
    if (GlobalMemoryStatusEx(&mem) && mem.ullTotalPhys > 0) {
        constexpr double kGiB = 1024.0 * 1024.0 * 1024.0;
        uint64_t used = mem.ullTotalPhys - mem.ullAvailPhys;
        s.ramTotalGb = static_cast<double>(mem.ullTotalPhys) / kGiB;
        s.ramUsedGb = static_cast<double>(used) / kGiB;
        s.ramPercent = ClampPct(static_cast<double>(mem.dwMemoryLoad));
    }

    // 3. System Drive SSD via GetDiskFreeSpaceExW
    wchar_t winDir[MAX_PATH]{};
    wchar_t rootDrive[4] = L"C:\\";
    if (GetWindowsDirectoryW(winDir, MAX_PATH) >= 3 && winDir[1] == L':') {
        rootDrive[0] = winDir[0];
    }
    ULARGE_INTEGER availBytes{}, totalBytes{}, freeBytes{};
    if (GetDiskFreeSpaceExW(rootDrive, &availBytes, &totalBytes, &freeBytes) && totalBytes.QuadPart > 0) {
        constexpr double kGiB = 1024.0 * 1024.0 * 1024.0;
        uint64_t usedDisk = totalBytes.QuadPart - freeBytes.QuadPart;
        s.ssdTotalGb = static_cast<double>(totalBytes.QuadPart) / kGiB;
        s.ssdUsedGb = static_cast<double>(usedDisk) / kGiB;
        s.ssdPercent = ClampPct(static_cast<double>(usedDisk) * 100.0 / static_cast<double>(totalBytes.QuadPart));
    }

    return s;
}

bool OptimizeMemoryWorkingSets(int* outTrimmedCount, double* outFreedMb) noexcept {
    if (outTrimmedCount) *outTrimmedCount = 0;
    if (outFreedMb) *outFreedMb = 0.0;

    DWORD pids[2048]{};
    DWORD cbNeeded = 0;
    if (!EnumProcesses(pids, sizeof(pids), &cbNeeded)) return false;

    DWORD selfPid = GetCurrentProcessId();
    DWORD count = cbNeeded / sizeof(DWORD);
    if (count > 2048) count = 2048;

    int trimmed = 0;
    int64_t freedBytes = 0;

    for (DWORD i = 0; i < count; ++i) {
        DWORD pid = pids[i];
        if (pid <= 4 || pid == selfPid) continue;

        HANDLE hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_QUOTA, FALSE, pid);
        if (!hProc) continue;

        PROCESS_MEMORY_COUNTERS before{};
        before.cb = sizeof(before);
        bool hadBefore = (GetProcessMemoryInfo(hProc, &before, sizeof(before)) != FALSE);

        if (EmptyWorkingSet(hProc)) {
            ++trimmed;
            if (hadBefore) {
                PROCESS_MEMORY_COUNTERS after{};
                after.cb = sizeof(after);
                if (GetProcessMemoryInfo(hProc, &after, sizeof(after)) && before.WorkingSetSize > after.WorkingSetSize) {
                    freedBytes += static_cast<int64_t>(before.WorkingSetSize - after.WorkingSetSize);
                }
            }
        }
        CloseHandle(hProc);
    }

    // Also gently compact TaoView's own working set
    SetProcessWorkingSetSize(GetCurrentProcess(), static_cast<SIZE_T>(-1), static_cast<SIZE_T>(-1));

    if (outTrimmedCount) *outTrimmedCount = trimmed;
    if (outFreedMb) *outFreedMb = static_cast<double>(freedBytes) / (1024.0 * 1024.0);
    return true;
}

bool CleanTempAndRecycleBin(bool includeRecycleBin, int* outDeletedFiles, double* outFreedMb) noexcept {
    int deleted = 0;
    uint64_t freedBytes = 0;

    wchar_t tempDir[MAX_PATH]{};
    DWORD len = GetTempPathW(MAX_PATH, tempDir);
    if (len > 0 && len < MAX_PATH) {
        if (tempDir[len - 1] == L'\\') tempDir[len - 1] = L'\0';
        FILETIME nowFt{};
        GetSystemTimeAsFileTime(&nowFt);
        ULARGE_INTEGER uNow{};
        uNow.LowPart = nowFt.dwLowDateTime;
        uNow.HighPart = nowFt.dwHighDateTime;
        // Skip files modified within the last 5 minutes (100ns intervals)
        constexpr uint64_t kFiveMinutes = 5ULL * 60ULL * 10000000ULL;
        if (uNow.QuadPart > kFiveMinutes) uNow.QuadPart -= kFiveMinutes;
        FILETIME cutoff{};
        cutoff.dwLowDateTime = uNow.LowPart;
        cutoff.dwHighDateTime = uNow.HighPart;

        CleanDirectoryOldFiles(tempDir, cutoff, 0, &deleted, &freedBytes);
    }

    if (includeRecycleBin) {
        SHEmptyRecycleBinW(nullptr, nullptr, SHERB_NOCONFIRMATION | SHERB_NOPROGRESSUI | SHERB_NOSOUND);
    }

    if (outDeletedFiles) *outDeletedFiles = deleted;
    if (outFreedMb) *outFreedMb = static_cast<double>(freedBytes) / (1024.0 * 1024.0);
    return true;
}

} // namespace tao
