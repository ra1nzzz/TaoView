#include "taskbar_helper.h"
#include "config.h"
#include "json_dom.h"
#include <shellapi.h>
#include <cstdio>
#include <cstdlib>
#include <cstring>

namespace tao::taskbar {

namespace {

HWND DefaultFindPrimaryTray() noexcept {
    return FindWindowW(L"Shell_TrayWnd", nullptr);
}

HWND DefaultFindSecondaryTray(HWND after) noexcept {
    return FindWindowExW(nullptr, after, L"Shell_SecondaryTrayWnd", nullptr);
}

bool DefaultIsWindowVisible(HWND hwnd) noexcept {
    return hwnd && IsWindowVisible(hwnd) != FALSE;
}

bool DefaultShowWindow(HWND hwnd, int cmdShow) noexcept {
    if (!hwnd || !IsWindow(hwnd)) return false;
    ShowWindow(hwnd, cmdShow);
    return true;
}

bool DefaultGetAutoHide(HWND trayWnd, bool* outAutoHide) noexcept {
    if (!outAutoHide || !trayWnd) return false;
    APPBARDATA abd{};
    abd.cbSize = sizeof(abd);
    abd.hWnd = trayWnd;
    UINT_PTR st = SHAppBarMessage(ABM_GETSTATE, &abd);
    *outAutoHide = (st & ABS_AUTOHIDE) != 0;
    return true;
}

bool DefaultSetAutoHide(HWND trayWnd, bool autoHide) noexcept {
    if (!trayWnd) return false;
    APPBARDATA abd{};
    abd.cbSize = sizeof(abd);
    abd.hWnd = trayWnd;
    abd.lParam = autoHide ? (ABS_AUTOHIDE | ABS_ALWAYSONTOP) : ABS_ALWAYSONTOP;
    return SHAppBarMessage(ABM_SETSTATE, &abd) != 0;
}

bool ReadWholeFile(const wchar_t* path, char** outBuf, size_t* outLen) noexcept {
    *outBuf = nullptr;
    *outLen = 0;
    HANDLE h = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr,
                           OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h == INVALID_HANDLE_VALUE) return false;
    LARGE_INTEGER sz{};
    if (!GetFileSizeEx(h, &sz) || sz.QuadPart <= 0 || sz.QuadPart >= 1024 * 1024) {
        CloseHandle(h);
        return false;
    }
    size_t bytes = static_cast<size_t>(sz.QuadPart);
    char* buf = static_cast<char*>(HeapAlloc(GetProcessHeap(), 0, bytes + 1));
    if (!buf) { CloseHandle(h); return false; }
    DWORD total = 0;
    while (total < bytes) {
        DWORD chunk = 0;
        if (!ReadFile(h, buf + total, static_cast<DWORD>(bytes - total), &chunk, nullptr) || chunk == 0) break;
        total += chunk;
    }
    CloseHandle(h);
    if (total != bytes) {
        HeapFree(GetProcessHeap(), 0, buf);
        return false;
    }
    buf[total] = '\0';
    *outBuf = buf;
    *outLen = total;
    return true;
}

bool WriteWholeFileAtomic(const wchar_t* path, const char* data, size_t len) noexcept {
    wchar_t tmp[MAX_PATH];
    std::swprintf(tmp, _countof(tmp), L"%s.tmp", path);
    HANDLE h = CreateFileW(tmp, GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h == INVALID_HANDLE_VALUE) return false;
    DWORD wr = 0;
    BOOL ok = WriteFile(h, data, static_cast<DWORD>(len), &wr, nullptr);
    if (ok) FlushFileBuffers(h);
    CloseHandle(h);
    if (!ok || wr != len) {
        DeleteFileW(tmp);
        return false;
    }
    if (!MoveFileExW(tmp, path, MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH)) {
        DeleteFileW(tmp);
        return false;
    }
    return true;
}

} // namespace

TaskbarHelper::TaskbarHelper() noexcept {
    m_ops.findPrimaryTray = DefaultFindPrimaryTray;
    m_ops.findSecondaryTray = DefaultFindSecondaryTray;
    m_ops.isWindowVisible = DefaultIsWindowVisible;
    m_ops.showWindow = DefaultShowWindow;
    m_ops.getAutoHide = DefaultGetAutoHide;
    m_ops.setAutoHide = DefaultSetAutoHide;
}

void TaskbarHelper::SetBackupFilePath(const wchar_t* path) noexcept {
    if (!path || !*path) {
        m_backupPath[0] = L'\0';
        return;
    }
    std::wcsncpy(m_backupPath, path, MAX_PATH - 1);
    m_backupPath[MAX_PATH - 1] = L'\0';
}

void TaskbarHelper::SetOsOpsForTesting(const TaskbarOsOps& ops) noexcept {
    if (ops.findPrimaryTray) m_ops.findPrimaryTray = ops.findPrimaryTray;
    if (ops.findSecondaryTray) m_ops.findSecondaryTray = ops.findSecondaryTray;
    if (ops.isWindowVisible) m_ops.isWindowVisible = ops.isWindowVisible;
    if (ops.showWindow) m_ops.showWindow = ops.showWindow;
    if (ops.getAutoHide) m_ops.getAutoHide = ops.getAutoHide;
    if (ops.setAutoHide) m_ops.setAutoHide = ops.setAutoHide;
}

void TaskbarHelper::ResolveBackupPath(wchar_t* outPath, size_t cchPath) const noexcept {
    if (m_backupPath[0] != L'\0') {
        std::wcsncpy(outPath, m_backupPath, cchPath - 1);
        outPath[cchPath - 1] = L'\0';
        return;
    }
    wchar_t dir[MAX_PATH]{};
    if (tao::GetConfigDirectory(dir, MAX_PATH)) {
        std::swprintf(outPath, cchPath, L"%s\\backup.json", dir);
    } else {
        outPath[0] = L'\0';
    }
}

bool TaskbarHelper::ReadBackupAutoHide(bool* outHas, bool* outVal) const noexcept {
    *outHas = false;
    *outVal = false;
    wchar_t path[MAX_PATH]{};
    ResolveBackupPath(path, _countof(path));
    if (!path[0]) return false;

    char* raw = nullptr;
    size_t len = 0;
    if (!ReadWholeFile(path, &raw, &len) || !raw) return false;

    json::JsonValue root;
    bool ok = json::JsonValue::ParseUtf8(raw, len, &root) && root.type == json::JsonType::Object;
    HeapFree(GetProcessHeap(), 0, raw);
    if (!ok) return false;

    if (const auto* field = root.Find("OriginalTaskbarAutoHide", true)) {
        bool v = false;
        if (field->GetBool(&v)) {
            *outHas = true;
            *outVal = v;
        }
    }
    return true;
}

bool TaskbarHelper::WriteBackupAutoHide(bool hasVal, bool val) const noexcept {
    wchar_t path[MAX_PATH]{};
    ResolveBackupPath(path, _countof(path));
    if (!path[0]) return false;

    json::JsonValue root;
    char* raw = nullptr;
    size_t len = 0;
    if (ReadWholeFile(path, &raw, &len) && raw) {
        if (!json::JsonValue::ParseUtf8(raw, len, &root) || root.type != json::JsonType::Object) {
            root.SetObject();
        }
        HeapFree(GetProcessHeap(), 0, raw);
    } else {
        root.SetObject();
    }

    if (hasVal) {
        if (!root.SetBool("OriginalTaskbarAutoHide", val, true)) return false;
    } else {
        if (!root.SetNull("OriginalTaskbarAutoHide", true)) return false;
    }

    SYSTEMTIME st{};
    GetSystemTime(&st);
    char iso[40];
    std::snprintf(iso, sizeof(iso), "%04d-%02d-%02dT%02d:%02d:%02dZ",
                  st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond);
    root.SetStringUtf8("UpdatedAtUtc", iso, true);

    char* outJson = nullptr;
    size_t outLen = 0;
    if (!root.SerializeUtf8(&outJson, &outLen) || !outJson) return false;
    bool ok = WriteWholeFileAtomic(path, outJson, outLen);
    HeapFree(GetProcessHeap(), 0, outJson);
    return ok;
}

bool TaskbarHelper::IsTaskbarWindow(HWND hwnd) noexcept {
    if (!hwnd) return false;
    wchar_t cls[64]{};
    if (GetClassNameW(hwnd, cls, _countof(cls)) <= 0) return false;
    return _wcsicmp(cls, L"Shell_TrayWnd") == 0 ||
           _wcsicmp(cls, L"Shell_SecondaryTrayWnd") == 0;
}

void TaskbarHelper::HideAllTaskbarWindows() const noexcept {
    HWND primary = m_ops.findPrimaryTray();
    if (primary && m_ops.isWindowVisible(primary)) {
        m_ops.showWindow(primary, SW_HIDE);
    }
    HWND sec = nullptr;
    int guard = 0;
    while ((sec = m_ops.findSecondaryTray(sec)) != nullptr && guard++ < 16) {
        if (m_ops.isWindowVisible(sec)) {
            m_ops.showWindow(sec, SW_HIDE);
        }
    }
}

bool TaskbarHelper::ShowAllTaskbarWindows() const noexcept {
    HWND primary = m_ops.findPrimaryTray();
    if (!primary) return false;
    if (!m_ops.showWindow(primary, SW_SHOW)) return false;

    HWND sec = nullptr;
    int guard = 0;
    while ((sec = m_ops.findSecondaryTray(sec)) != nullptr && guard++ < 16) {
        m_ops.showWindow(sec, SW_SHOW);
    }
    return true;
}

bool TaskbarHelper::SetHidden(bool hide) noexcept {
    if (!hide) {
        return RestoreOriginalState();
    }

    HWND primary = m_ops.findPrimaryTray();
    if (!primary) return false;

    bool diskHas = false;
    bool diskVal = false;
    ReadBackupAutoHide(&diskHas, &diskVal);
    if (diskHas) {
        m_hasOrigAutoHide = true;
        m_origAutoHide = diskVal;
    } else if (!m_hasOrigAutoHide) {
        bool currentAutoHide = false;
        if (!m_ops.getAutoHide(primary, &currentAutoHide)) return false;
        if (!WriteBackupAutoHide(true, currentAutoHide)) return false;
        m_origAutoHide = currentAutoHide;
        m_hasOrigAutoHide = true;
    } else {
        if (!WriteBackupAutoHide(true, m_origAutoHide)) return false;
    }

    m_ops.setAutoHide(primary, true);
    m_isHidden = true;
    HideAllTaskbarWindows();
    return true;
}

void TaskbarHelper::EnsureHiddenIfEnabled() noexcept {
    if (!m_isHidden) return;
    HideAllTaskbarWindows();
}

bool TaskbarHelper::RestoreOriginalState() noexcept {
    m_isHidden = false;

    HWND primary = m_ops.findPrimaryTray();
    if (!primary) {
        // Keep backup intact so a later retry or next launch can still restore.
        return false;
    }
    if (!ShowAllTaskbarWindows()) {
        return false;
    }

    bool diskHas = false;
    bool diskVal = false;
    ReadBackupAutoHide(&diskHas, &diskVal);
    bool hasOrig = m_hasOrigAutoHide || diskHas;
    bool origVal = diskHas ? diskVal : m_origAutoHide;

    if (hasOrig) {
        if (!m_ops.setAutoHide(primary, origVal)) {
            return false;
        }
        m_hasOrigAutoHide = false;
        WriteBackupAutoHide(false, false);
    }
    return true;
}

bool TaskbarHelper::TryRetryPendingRestore() noexcept {
    bool diskHas = false;
    bool diskVal = false;
    ReadBackupAutoHide(&diskHas, &diskVal);
    if (!diskHas) return true;
    return RestoreOriginalState();
}

} // namespace tao::taskbar
