#include "silent_run.h"
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shellapi.h>

namespace tao {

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
            // Build concatenated command line preserving quoting for CreateProcessW
            wchar_t cmdBuf[4096];
            cmdBuf[0] = L'\0';
            size_t pos = 0;
            for (int j = i + 1; j < argc && pos + 4 < 4096; ++j) {
                if (j > i + 1) cmdBuf[pos++] = L' ';
                bool needsQuote = false;
                for (const wchar_t* p = argv[j]; *p; ++p) {
                    if (*p == L' ' || *p == L'\t') { needsQuote = true; break; }
                }
                if (needsQuote && pos + 2 < 4096) cmdBuf[pos++] = L'"';
                for (const wchar_t* p = argv[j]; *p && pos + 4 < 4096; ++p) {
                    cmdBuf[pos++] = *p;
                }
                if (needsQuote && pos + 2 < 4096) cmdBuf[pos++] = L'"';
            }
            cmdBuf[pos] = L'\0';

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
            break;
        }
    }

    LocalFree(argv);
    if (outExitCode) *outExitCode = exitCode;
    return handled;
}

} // namespace tao
