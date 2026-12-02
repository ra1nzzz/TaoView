#pragma once
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <string>
#include <vector>

namespace tao::console {

enum class ConsoleOriginVerdict : uint8_t {
    AllowUserInteractive = 0,
    SilenceBackground = 1
};

struct ConsoleProcessContext {
    DWORD pid = 0;
    std::wstring processName;
    DWORD parentPid = 0;
    std::wstring parentProcessName;
    std::wstring grandparentProcessName;
    std::wstring commandLine;
};

std::wstring NormalizeProcName(const wchar_t* name) noexcept;
bool IsTargetConsoleClass(const wchar_t* className) noexcept;
bool IsTargetConsoleProcess(const wchar_t* processName) noexcept;

ConsoleOriginVerdict ClassifyConsoleOrigin(
    const wchar_t* processName,
    const wchar_t* parentProcessName,
    const wchar_t* grandparentProcessName,
    const wchar_t* commandLine,
    const std::vector<std::wstring>* userWhitelist = nullptr) noexcept;

bool InspectProcessTree(DWORD pid, ConsoleProcessContext* outCtx) noexcept;

} // namespace tao::console
