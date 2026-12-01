#include "silent_run.h"
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shellapi.h>

namespace tao {

namespace {

constexpr size_t kMaxWin32CmdChars = 32767;

bool AppendChar(wchar_t* buf, size_t* pos, wchar_t ch) noexcept {
    if (*pos + 1 >= kMaxWin32CmdChars) return false;
    buf[(*pos)++] = ch;
    return true;
}

// Appends a single argument using exact Win32 CommandLineToArgvW quoting/backslash rules.
bool AppendWin32QuotedArg(wchar_t* buf, size_t* pos, const wchar_t* arg) noexcept {
    if (!arg || *arg == L'\0') {
        return AppendChar(buf, pos, L'"') && AppendChar(buf, pos, L'"');
    }
    bool needsQuote = false;
    for (const wchar_t* p = arg; *p; ++p) {
        if (*p == L' ' || *p == L'\t' || *p == L'\n' || *p == L'\v' || *p == L'"') {
            needsQuote = true;
            break;
        }
    }
    if (!needsQuote) {
        for (const wchar_t* p = arg; *p; ++p) {
            if (!AppendChar(buf, pos, *p)) return false;
        }
        return true;
    }

    if (!AppendChar(buf, pos, L'"')) return false;
    for (const wchar_t* p = arg;; ++p) {
        size_t backslashes = 0;
        while (*p == L'\\') {
            ++backslashes;
            ++p;
        }
        if (*p == L'\0') {
            // Double all trailing backslashes so they don't escape the closing quote
            for (size_t k = 0; k < backslashes * 2; ++k) {
                if (!AppendChar(buf, pos, L'\\')) return false;
            }
            break;
        }
        if (*p == L'"') {
            for (size_t k = 0; k < backslashes * 2 + 1; ++k) {
                if (!AppendChar(buf, pos, L'\\')) return false;
            }
            if (!AppendChar(buf, pos, L'"')) return false;
        } else {
            for (size_t k = 0; k < backslashes; ++k) {
                if (!AppendChar(buf, pos, L'\\')) return false;
            }
            if (!AppendChar(buf, pos, *p)) return false;
        }
    }
    return AppendChar(buf, pos, L'"');
}

} // namespace

bool TryHandleSilentRunEarly(int* outExitCode) noexcept {
    int argc = 0;
    LPWSTR* argv = CommandLineToArgvW(GetCommandLineW(), &argc);
    if (!argv) return false;

    bool handled = false;
    int exitCode = 0;

    for (int i = 1; i < argc; ++i) {
        if (lstrcmpiW(argv[i], L"--silent-run") == 0) {
            handled = true;
            if (i + 1 >= argc) {
                exitCode = 2;
                break;
            }

            wchar_t* cmdBuf = static_cast<wchar_t*>(
                HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, sizeof(wchar_t) * kMaxWin32CmdChars));
            if (!cmdBuf) {
                exitCode = ERROR_OUTOFMEMORY;
                break;
            }

            size_t pos = 0;
            bool overflow = false;
            for (int j = i + 1; j < argc; ++j) {
                if (j > i + 1 && !AppendChar(cmdBuf, &pos, L' ')) {
                    overflow = true;
                    break;
                }
                if (!AppendWin32QuotedArg(cmdBuf, &pos, argv[j])) {
                    overflow = true;
                    break;
                }
            }
            cmdBuf[pos] = L'\0';

            if (overflow) {
                HeapFree(GetProcessHeap(), 0, cmdBuf);
                exitCode = ERROR_BAD_LENGTH;
                break;
            }

            STARTUPINFOW si{};
            si.cb = sizeof(si);
            si.dwFlags = STARTF_USESHOWWINDOW;
            si.wShowWindow = SW_HIDE;
            PROCESS_INFORMATION pi{};
            if (CreateProcessW(nullptr, cmdBuf, nullptr, nullptr, FALSE,
                               CREATE_NO_WINDOW | DETACHED_PROCESS, nullptr, nullptr, &si, &pi)) {
                CloseHandle(pi.hThread);
                CloseHandle(pi.hProcess);
                exitCode = 0;
            } else {
                exitCode = static_cast<int>(GetLastError());
            }
            HeapFree(GetProcessHeap(), 0, cmdBuf);
            break;
        }
    }

    LocalFree(argv);
    if (outExitCode) *outExitCode = exitCode;
    return handled;
}

} // namespace tao
