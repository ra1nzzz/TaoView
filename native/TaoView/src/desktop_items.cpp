#include "desktop_items.h"
#include <shlobj.h>
#include <shellapi.h>
#include <algorithm>
#include <cstdio>
#include <cstring>

namespace tao::desktop {

namespace {

bool InExtList(const wchar_t* ext, const wchar_t* const* list, size_t count) noexcept {
    if (!ext || !*ext) return false;
    for (size_t i = 0; i < count; ++i) {
        if (_wcsicmp(ext, list[i]) == 0) return true;
    }
    return false;
}

void ScanDesktopDir(const wchar_t* dirPath, bool isCommon, std::vector<DesktopFileItem>* out) noexcept {
    if (!dirPath || !*dirPath || !out) return;
    std::wstring pat = std::wstring(dirPath) + L"\\*";
    WIN32_FIND_DATAW fd{};
    HANDLE h = FindFirstFileW(pat.c_str(), &fd);
    if (h == INVALID_HANDLE_VALUE) return;

    do {
        if (std::wcscmp(fd.cFileName, L".") == 0 || std::wcscmp(fd.cFileName, L"..") == 0) continue;
        if (fd.dwFileAttributes & (FILE_ATTRIBUTE_HIDDEN | FILE_ATTRIBUTE_SYSTEM)) continue;
        if (_wcsicmp(fd.cFileName, L"desktop.ini") == 0) continue;

        DesktopFileItem item{};
        item.fullPath = std::wstring(dirPath) + L"\\" + fd.cFileName;
        item.isDirectory = (fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0;
        item.isCommonDesktop = isCommon;
        ULARGE_INTEGER uli{};
        uli.LowPart = fd.ftLastWriteTime.dwLowDateTime;
        uli.HighPart = fd.ftLastWriteTime.dwHighDateTime;
        item.modifiedTime = uli.QuadPart;

        const wchar_t* dot = item.isDirectory ? nullptr : std::wcsrchr(fd.cFileName, L'.');
        if (dot) {
            item.extension = dot;
            if (_wcsicmp(dot, L".lnk") == 0 || _wcsicmp(dot, L".url") == 0) {
                item.displayName.assign(fd.cFileName, static_cast<size_t>(dot - fd.cFileName));
            } else {
                item.displayName = fd.cFileName;
            }
        } else {
            item.displayName = fd.cFileName;
        }
        item.category = ClassifyExtension(item.extension.c_str(), item.isDirectory);
        out->push_back(std::move(item));
    } while (FindNextFileW(h, &fd) && out->size() < 256);

    FindClose(h);
}

} // namespace

DesktopItemCategory ClassifyExtension(const wchar_t* ext, bool isDirectory) noexcept {
    if (isDirectory) return DesktopItemCategory::Folder;
    static constexpr const wchar_t* kApp[] = { L".lnk", L".url", L".exe", L".bat", L".cmd", L".appref-ms" };
    static constexpr const wchar_t* kDoc[] = { L".pdf", L".doc", L".docx", L".xls", L".xlsx", L".ppt", L".pptx", L".txt", L".md", L".csv", L".json", L".xml", L".rtf" };
    static constexpr const wchar_t* kMedia[] = { L".png", L".jpg", L".jpeg", L".gif", L".webp", L".bmp", L".svg", L".mp4", L".mkv", L".avi", L".mov", L".mp3", L".wav", L".flac" };
    if (InExtList(ext, kApp, _countof(kApp))) return DesktopItemCategory::App;
    if (InExtList(ext, kDoc, _countof(kDoc))) return DesktopItemCategory::Document;
    if (InExtList(ext, kMedia, _countof(kMedia))) return DesktopItemCategory::Media;
    return DesktopItemCategory::Other;
}

std::vector<DesktopFileItem> EnumerateDesktopItems(DesktopSortMode sortMode) noexcept {
    std::vector<DesktopFileItem> items;
    PWSTR userDesk = nullptr;
    PWSTR commonDesk = nullptr;
    if (SUCCEEDED(SHGetKnownFolderPath(FOLDERID_Desktop, 0, nullptr, &userDesk)) && userDesk) {
        ScanDesktopDir(userDesk, false, &items);
    }
    if (SUCCEEDED(SHGetKnownFolderPath(FOLDERID_PublicDesktop, 0, nullptr, &commonDesk)) && commonDesk) {
        if (!userDesk || _wcsicmp(userDesk, commonDesk) != 0) {
            ScanDesktopDir(commonDesk, true, &items);
        }
    }
    if (userDesk) CoTaskMemFree(userDesk);
    if (commonDesk) CoTaskMemFree(commonDesk);

    std::sort(items.begin(), items.end(), [sortMode](const DesktopFileItem& a, const DesktopFileItem& b) {
        if (sortMode == DesktopSortMode::ModifiedDesc) {
            if (a.modifiedTime != b.modifiedTime) return a.modifiedTime > b.modifiedTime;
        } else if (sortMode == DesktopSortMode::Category) {
            if (a.category != b.category) return static_cast<int>(a.category) < static_cast<int>(b.category);
        }
        return _wcsicmp(a.displayName.c_str(), b.displayName.c_str()) < 0;
    });
    return items;
}

bool OpenDesktopItem(const wchar_t* fullPath) noexcept {
    if (!fullPath || !*fullPath) return false;
    return reinterpret_cast<intptr_t>(ShellExecuteW(nullptr, L"open", fullPath, nullptr, nullptr, SW_SHOWNORMAL)) > 32;
}

bool RevealDesktopItemInExplorer(const wchar_t* fullPath) noexcept {
    if (!fullPath || !*fullPath) return false;
    std::wstring arg = std::wstring(L"/select,\"") + fullPath + L"\"";
    return reinterpret_cast<intptr_t>(ShellExecuteW(nullptr, L"open", L"explorer.exe", arg.c_str(), nullptr, SW_SHOWNORMAL)) > 32;
}

bool RenameDesktopItem(const wchar_t* fullPath, const wchar_t* newFileName) noexcept {
    if (!fullPath || !*fullPath || !newFileName || !*newFileName) return false;
    const wchar_t* slash = std::wcsrchr(fullPath, L'\\');
    if (!slash) return false;
    std::wstring dir(fullPath, static_cast<size_t>(slash - fullPath));
    std::wstring dest = dir + L"\\" + newFileName;
    if (_wcsicmp(fullPath, dest.c_str()) == 0) return true;
    return MoveFileW(fullPath, dest.c_str()) != FALSE;
}

bool DeleteDesktopItemToRecycleBin(const wchar_t* fullPath) noexcept {
    if (!fullPath || !*fullPath) return false;
    size_t len = std::wcslen(fullPath);
    std::vector<wchar_t> dblNull(len + 2, L'\0');
    std::wmemcpy(dblNull.data(), fullPath, len);
    SHFILEOPSTRUCTW op{};
    op.wFunc = FO_DELETE;
    op.pFrom = dblNull.data();
    op.fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT;
    return SHFileOperationW(&op) == 0 && !op.fAnyOperationsAborted;
}

bool ShowDesktopItemProperties(HWND owner, const wchar_t* fullPath) noexcept {
    if (!fullPath || !*fullPath) return false;
    SHELLEXECUTEINFOW sei{};
    sei.cbSize = sizeof(sei);
    sei.fMask = SEE_MASK_INVOKEIDLIST;
    sei.hwnd = owner;
    sei.lpVerb = L"properties";
    sei.lpFile = fullPath;
    sei.nShow = SW_SHOW;
    return ShellExecuteExW(&sei) != FALSE;
}

} // namespace tao::desktop
