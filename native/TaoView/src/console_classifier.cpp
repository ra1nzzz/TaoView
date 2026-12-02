#include "console_classifier.h"
#include <tlhelp32.h>
#include <winternl.h>
#include <cwctype>
#include <cstring>
#include <unordered_map>

namespace tao::console {

namespace {

bool InSetICase(const std::wstring& s, const wchar_t* const* list, size_t count) noexcept {
    for (size_t i = 0; i < count; ++i) {
        if (_wcsicmp(s.c_str(), list[i]) == 0) return true;
    }
    return false;
}

bool ContainsICaseW(const std::wstring& hay, const wchar_t* needle) noexcept {
    if (!needle || !*needle) return false;
    size_t nLen = std::wcslen(needle);
    if (hay.size() < nLen) return false;
    for (size_t i = 0; i + nLen <= hay.size(); ++i) {
        if (_wcsnicmp(hay.c_str() + i, needle, nLen) == 0) return true;
    }
    return false;
}

bool HasNonInteractiveScriptFlags(const std::wstring& cmd) noexcept {
    static constexpr const wchar_t* kFlags[] = {
        L" /c ", L" /k ", L" -file ", L" -command ", L" -encodedcommand ", L" -enc ",
        L" -noninteractive", L" -windowstyle hidden",
        L".bat", L".cmd", L".ps1", L".py", L".pyw", L".js", L".mjs", L".cjs", L".sh"
    };
    for (const wchar_t* f : kFlags) {
        if (ContainsICaseW(cmd, f)) return true;
    }
    return false;
}

std::wstring TryReadProcessCommandLine(DWORD pid) noexcept {
    if (pid <= 4) return {};
    HANDLE hProc = OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_VM_READ, FALSE, pid);
    if (!hProc) return {};

    std::wstring out;
    HMODULE hNt = GetModuleHandleW(L"ntdll.dll");
    using FnNtQuery = NTSTATUS(NTAPI*)(HANDLE, PROCESSINFOCLASS, PVOID, ULONG, PULONG);
    auto pQuery = hNt ? reinterpret_cast<FnNtQuery>(GetProcAddress(hNt, "NtQueryInformationProcess")) : nullptr;
    if (pQuery) {
        PROCESS_BASIC_INFORMATION pbi{};
        ULONG retLen = 0;
        if (pQuery(hProc, ProcessBasicInformation, &pbi, sizeof(pbi), &retLen) == 0 && pbi.PebBaseAddress) {
            // x64 PEB: ProcessParameters at +0x20; RTL_USER_PROCESS_PARAMETERS.CommandLine at +0x70
            uintptr_t pebAddr = reinterpret_cast<uintptr_t>(pbi.PebBaseAddress);
            uintptr_t procParams = 0;
            SIZE_T read = 0;
            if (ReadProcessMemory(hProc, reinterpret_cast<LPCVOID>(pebAddr + 0x20), &procParams, sizeof(procParams), &read) &&
                procParams != 0) {
                UNICODE_STRING us{};
                if (ReadProcessMemory(hProc, reinterpret_cast<LPCVOID>(procParams + 0x70), &us, sizeof(us), &read) &&
                    us.Length > 0 && us.Buffer) {
                    size_t bytes = us.Length < 4096 ? us.Length : 4096;
                    std::wstring buf(bytes / sizeof(wchar_t), L'\0');
                    if (ReadProcessMemory(hProc, us.Buffer, buf.data(), bytes, &read) && read >= 2) {
                        buf.resize(read / sizeof(wchar_t));
                        while (!buf.empty() && buf.back() == L'\0') buf.pop_back();
                        out = std::move(buf);
                    }
                }
            }
        }
    }
    CloseHandle(hProc);
    return out;
}

} // namespace

std::wstring NormalizeProcName(const wchar_t* name) noexcept {
    if (!name || !*name) return {};
    std::wstring s(name);
    while (!s.empty() && (std::iswspace(s.front()) || s.front() == L'"')) s.erase(s.begin());
    while (!s.empty() && (std::iswspace(s.back()) || s.back() == L'"')) s.pop_back();
    size_t sl = s.find_last_of(L"\\/");
    if (sl != std::wstring::npos) s = s.substr(sl + 1);
    if (s.size() >= 4 && _wcsicmp(s.c_str() + s.size() - 4, L".exe") == 0) {
        s.resize(s.size() - 4);
    }
    for (wchar_t& ch : s) ch = static_cast<wchar_t>(std::towlower(ch));
    return s;
}

bool IsTargetConsoleClass(const wchar_t* className) noexcept {
    return className && _wcsicmp(className, L"ConsoleWindowClass") == 0;
}

bool IsTargetConsoleProcess(const wchar_t* processName) noexcept {
    static constexpr const wchar_t* kTargets[] = {
        L"cmd", L"powershell", L"pwsh", L"conhost", L"python", L"node", L"bash", L"wsl",
        L"wscript", L"cscript", L"tunnel-client", L"tutti-computer-companion"
    };
    std::wstring norm = NormalizeProcName(processName);
    return !norm.empty() && InSetICase(norm, kTargets, _countof(kTargets));
}

ConsoleOriginVerdict ClassifyConsoleOrigin(
    const wchar_t* processName,
    const wchar_t* parentProcessName,
    const wchar_t* grandparentProcessName,
    const wchar_t* commandLine,
    const std::vector<std::wstring>* userWhitelist) noexcept {

    static constexpr const wchar_t* kInteractiveShells[] = {
        L"cmd", L"powershell", L"pwsh", L"bash", L"wsl", L"windowsterminal", L"wt"
    };
    static constexpr const wchar_t* kUserLaunchers[] = {
        L"explorer", L"taoview", L"searchhost", L"startmenuexperiencehost", L"shellexperiencehost",
        L"utools", L"flow.launcher", L"powertoys.powerlauncher", L"everything",
        L"windowsterminal", L"wt", L"openconsole",
        L"code", L"cursor", L"windsurf", L"devenv", L"idea64", L"rider64", L"pycharm64", L"webstorm64",
        L"zed", L"sublime_text", L"totalcmd64"
    };
    static constexpr const wchar_t* kAutomatedParents[] = {
        L"svchost", L"services", L"wmiprvse", L"taskhostw", L"taskeng", L"schtasks",
        L"msiexec", L"sihost", L"wininit", L"dllhost", L"pythonw",
        L"herdr-core", L"herdr", L"kimi-cu", L"talamus-mcp", L"codex", L"agy", L"claude",
        L"lingxi", L"wps 灵犀", L"ollama", L"ollama app", L"msedge", L"chrome"
    };

    std::wstring proc = NormalizeProcName(processName);
    std::wstring parent = NormalizeProcName(parentProcessName);
    std::wstring gp = NormalizeProcName(grandparentProcessName);
    std::wstring cmd = commandLine ? commandLine : L"";

    // 1. User whitelist always wins
    if (userWhitelist) {
        for (const auto& entry : *userWhitelist) {
            if (entry.empty()) continue;
            if (_wcsicmp(proc.c_str(), NormalizeProcName(entry.c_str()).c_str()) == 0 ||
                ContainsICaseW(cmd, entry.c_str())) {
                return ConsoleOriginVerdict::AllowUserInteractive;
            }
        }
    }

    // 2. Windows Terminal is ALWAYS preserved
    if (proc == L"windowsterminal" || proc == L"wt") {
        return ConsoleOriginVerdict::AllowUserInteractive;
    }

    // 3. Explicit automated / service / scheduled-task / daemon parents -> SILENCE
    if (InSetICase(parent, kAutomatedParents, _countof(kAutomatedParents)) ||
        InSetICase(gp, kAutomatedParents, _countof(kAutomatedParents))) {
        return ConsoleOriginVerdict::SilenceBackground;
    }

    // 4. Non-interactive script runners
    bool hasFlags = HasNonInteractiveScriptFlags(cmd);
    bool parentIsUser = InSetICase(parent, kUserLaunchers, _countof(kUserLaunchers));
    if (hasFlags) {
        if (ContainsICaseW(cmd, L"-WindowStyle Hidden") ||
            ContainsICaseW(cmd, L"-NonInteractive") ||
            !parentIsUser) {
            return ConsoleOriginVerdict::SilenceBackground;
        }
    }

    // 5. User-launched interactive shell -> ALLOW
    bool isShell = InSetICase(proc, kInteractiveShells, _countof(kInteractiveShells));
    if (parentIsUser && isShell) {
        return ConsoleOriginVerdict::AllowUserInteractive;
    }

    // 6. Orphaned non-interactive or non-shell console -> SILENCE
    if (parent.empty() && (hasFlags || !isShell)) {
        return ConsoleOriginVerdict::SilenceBackground;
    }

    // 7. Non-shell console executable not hosted by user terminal -> SILENCE
    if (!isShell && !parentIsUser) {
        return ConsoleOriginVerdict::SilenceBackground;
    }

    return ConsoleOriginVerdict::AllowUserInteractive;
}

bool InspectProcessTree(DWORD pid, ConsoleProcessContext* outCtx) noexcept {
    if (pid == 0 || !outCtx) return false;
    HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
    if (snap == INVALID_HANDLE_VALUE) return false;

    struct PEntry { std::wstring name; DWORD parentPid; };
    std::unordered_map<DWORD, PEntry> map;
    PROCESSENTRY32W pe{};
    pe.dwSize = sizeof(pe);
    if (Process32FirstW(snap, &pe)) {
        do {
            map[pe.th32ProcessID] = { pe.szExeFile, pe.th32ParentProcessID };
        } while (Process32NextW(snap, &pe));
    }
    CloseHandle(snap);

    auto it = map.find(pid);
    if (it == map.end()) return false;

    DWORD targetPid = pid;
    std::wstring proc = NormalizeProcName(it->second.name.c_str());
    DWORD ppid = it->second.parentPid;

    // Unwrap conhost.exe -> parent is the actual console process
    if (proc == L"conhost" && ppid > 0) {
        auto pit = map.find(ppid);
        if (pit != map.end()) {
            targetPid = ppid;
            proc = NormalizeProcName(pit->second.name.c_str());
            ppid = pit->second.parentPid;
        }
    }

    std::wstring parentName, gpName;
    auto pit = map.find(ppid);
    if (pit != map.end()) {
        parentName = NormalizeProcName(pit->second.name.c_str());
        auto git = map.find(pit->second.parentPid);
        if (git != map.end()) gpName = NormalizeProcName(git->second.name.c_str());
    }

    outCtx->pid = targetPid;
    outCtx->processName = std::move(proc);
    outCtx->parentPid = ppid;
    outCtx->parentProcessName = std::move(parentName);
    outCtx->grandparentProcessName = std::move(gpName);
    outCtx->commandLine = TryReadProcessCommandLine(targetPid);
    return true;
}

} // namespace tao::console
