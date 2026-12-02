#include "widgets_window.h"
#include "json_value.h"
#include "lunar_calendar.h"
#include "tokens.h"
#include "tray_icon.h"
#include <shellapi.h>
#include <shlobj.h>
#include <commdlg.h>
#include <dwmapi.h>
#include <dxgi.h>
#include <cstdio>
#include <cmath>
#include <cstring>

using Microsoft::WRL::ComPtr;

namespace tao::widgets {

namespace {

constexpr UINT_PTR kClockTimerId = 30;
constexpr UINT_PTR kTeleTimerId = 31;
constexpr UINT_PTR kOrbTimerId = 32;
constexpr UINT_PTR kMagicTickTimerId = 33;
constexpr UINT_PTR kAlbumTimerId = 34;
constexpr UINT kMsgWeatherReady = WM_APP + 40;

bool IsImageExt(const wchar_t* name) noexcept {
    if (!name) return false;
    const wchar_t* dot = std::wcsrchr(name, L'.');
    if (!dot) return false;
    return _wcsicmp(dot, L".png") == 0 || _wcsicmp(dot, L".jpg") == 0 ||
           _wcsicmp(dot, L".jpeg") == 0 || _wcsicmp(dot, L".bmp") == 0 ||
           _wcsicmp(dot, L".webp") == 0;
}

void EnumerateAlbumFolderImages(const wchar_t* folder, std::vector<std::wstring>* outFiles) noexcept {
    outFiles->clear();
    if (!folder || !*folder) return;
    wchar_t pattern[MAX_PATH]{};
    std::swprintf(pattern, _countof(pattern), L"%s\\*", folder);
    WIN32_FIND_DATAW fd{};
    HANDLE hFind = FindFirstFileW(pattern, &fd);
    if (hFind == INVALID_HANDLE_VALUE) return;
    do {
        if ((fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0) continue;
        if (IsImageExt(fd.cFileName)) {
            wchar_t full[MAX_PATH]{};
            std::swprintf(full, _countof(full), L"%s\\%s", folder, fd.cFileName);
            outFiles->push_back(full);
        }
    } while (outFiles->size() < 64 && FindNextFileW(hFind, &fd));
    FindClose(hFind);
}

bool PickFolderModern(HWND owner, wchar_t* outPath, size_t cch) noexcept {
    if (!outPath || cch == 0) return false;
    outPath[0] = L'\0';
    ComPtr<IFileOpenDialog> dlg;
    if (FAILED(CoCreateInstance(CLSID_FileOpenDialog, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&dlg))) || !dlg) {
        return false;
    }
    DWORD opts = 0;
    dlg->GetOptions(&opts);
    dlg->SetOptions(opts | FOS_PICKFOLDERS | FOS_FORCEFILESYSTEM | FOS_PATHMUSTEXIST);
    dlg->SetTitle(L"选择桌面相册文件夹");
    if (SUCCEEDED(dlg->Show(owner))) {
        ComPtr<IShellItem> item;
        if (SUCCEEDED(dlg->GetResult(&item)) && item) {
            PWSTR psz = nullptr;
            if (SUCCEEDED(item->GetDisplayName(SIGDN_FILESYSPATH, &psz)) && psz) {
                std::wcsncpy(outPath, psz, cch - 1);
                outPath[cch - 1] = L'\0';
                CoTaskMemFree(psz);
                return outPath[0] != L'\0';
            }
        }
    }
    return false;
}

std::string NormalizeLineEndingsCrLf(const std::string& s) {
    std::string out;
    out.reserve(s.size() + 32);
    for (size_t i = 0; i < s.size(); ++i) {
        if (s[i] == '\r') {
            out += "\r\n";
            if (i + 1 < s.size() && s[i + 1] == '\n') ++i;
        } else if (s[i] == '\n') {
            out += "\r\n";
        } else {
            out.push_back(s[i]);
        }
    }
    return out;
}

std::string StripCr(const std::string& s) {
    std::string out;
    out.reserve(s.size());
    for (char c : s) {
        if (c != '\r') out.push_back(c);
    }
    return out;
}

// === Dark Win32 QuickNotes In-App Editor Dialog ===
struct NotesDlgState {
    HINSTANCE hInst = nullptr;
    HWND hwnd = nullptr;
    HWND list = nullptr;
    HWND edit = nullptr;
    HBRUSH bgBrush = nullptr;
    HFONT font = nullptr;
    std::vector<services::QuickNoteEntry>* notes = nullptr;
    int selectedIdx = 0;
    bool modified = false;
    bool done = false;
};

LRESULT CALLBACK NotesDlgProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp) {
    if (msg == WM_NCCREATE) {
        auto* cs = reinterpret_cast<CREATESTRUCTW*>(lp);
        SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(cs->lpCreateParams));
        return TRUE;
    }
    auto* st = reinterpret_cast<NotesDlgState*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
    if (!st) return DefWindowProcW(hwnd, msg, wp, lp);

    auto saveCurrentToMem = [&]() {
        if (!st->notes || st->selectedIdx < 0 || static_cast<size_t>(st->selectedIdx) >= st->notes->size()) return;
        int len = GetWindowTextLengthW(st->edit);
        std::wstring wtxt(static_cast<size_t>(len + 1), L'\0');
        GetWindowTextW(st->edit, wtxt.data(), len + 1);
        wtxt.resize(static_cast<size_t>(len));
        std::string utf8Raw;
        json::WideToUtf8(wtxt.c_str(), &utf8Raw);
        std::string utf8 = StripCr(utf8Raw);
        auto& entry = (*st->notes)[static_cast<size_t>(st->selectedIdx)];
        entry.content = utf8;
        size_t nl = utf8.find('\n');
        entry.title = (nl == std::string::npos) ? utf8.substr(0, 48) : utf8.substr(0, nl < 48 ? nl : 48);
        st->modified = true;
    };

    auto reloadList = [&](int selectIdx) {
        SendMessageW(st->list, LB_RESETCONTENT, 0, 0);
        for (size_t i = 0; i < st->notes->size(); ++i) {
            std::string lbl = (*st->notes)[i].title.empty() ? (*st->notes)[i].content : (*st->notes)[i].title;
            if (lbl.empty()) lbl = "(空白便签)";
            wchar_t wlbl[96]{};
            json::Utf8ToWide(lbl.c_str(), lbl.size(), wlbl, _countof(wlbl));
            SendMessageW(st->list, LB_ADDSTRING, 0, reinterpret_cast<LPARAM>(wlbl));
        }
        if (st->notes->empty()) {
            st->selectedIdx = -1;
            SetWindowTextW(st->edit, L"");
            return;
        }
        if (selectIdx < 0) selectIdx = 0;
        if (static_cast<size_t>(selectIdx) >= st->notes->size()) selectIdx = static_cast<int>(st->notes->size() - 1);
        st->selectedIdx = selectIdx;
        SendMessageW(st->list, LB_SETCURSEL, selectIdx, 0);
        std::string crlf = NormalizeLineEndingsCrLf((*st->notes)[static_cast<size_t>(selectIdx)].content);
        std::vector<wchar_t> wbuf(crlf.size() * 2 + 8, L'\0');
        json::Utf8ToWide(crlf.c_str(), crlf.size(), wbuf.data(), wbuf.size());
        SetWindowTextW(st->edit, wbuf.data());
    };

    switch (msg) {
    case WM_CTLCOLORSTATIC:
    case WM_CTLCOLOREDIT:
    case WM_CTLCOLORLISTBOX: {
        HDC hdc = reinterpret_cast<HDC>(wp);
        SetTextColor(hdc, RGB(236, 240, 248));
        SetBkColor(hdc, RGB(18, 22, 34));
        return reinterpret_cast<LRESULT>(st->bgBrush);
    }
    case WM_ERASEBKGND: {
        RECT rc{};
        GetClientRect(hwnd, &rc);
        FillRect(reinterpret_cast<HDC>(wp), &rc, st->bgBrush);
        return 1;
    }
    case WM_COMMAND: {
        int id = LOWORD(wp);
        int code = HIWORD(wp);
        if (id == 101 && code == LBN_SELCHANGE) {
            saveCurrentToMem();
            int nextIdx = static_cast<int>(SendMessageW(st->list, LB_GETCURSEL, 0, 0));
            reloadList(nextIdx);
            return 0;
        }
        if (id == 201) { // New
            saveCurrentToMem();
            services::QuickNoteEntry n{};
            char idb[40]{};
            std::snprintf(idb, sizeof(idb), "note-%llu", static_cast<unsigned long long>(GetTickCount64()));
            n.id = idb;
            n.title = "新便签";
            n.content = "";
            st->notes->insert(st->notes->begin(), std::move(n));
            st->modified = true;
            reloadList(0);
            SetFocus(st->edit);
            return 0;
        }
        if (id == 202) { // Save
            saveCurrentToMem();
            wchar_t dir[MAX_PATH]{};
            if (GetConfigDirectory(dir, MAX_PATH)) {
                services::SaveLocalNotes(dir, *st->notes);
            }
            reloadList(st->selectedIdx);
            return 0;
        }
        if (id == 203) { // Delete
            if (st->notes && st->selectedIdx >= 0 && static_cast<size_t>(st->selectedIdx) < st->notes->size()) {
                st->notes->erase(st->notes->begin() + st->selectedIdx);
                st->modified = true;
                wchar_t dir[MAX_PATH]{};
                if (GetConfigDirectory(dir, MAX_PATH)) services::SaveLocalNotes(dir, *st->notes);
                reloadList(st->selectedIdx);
            }
            return 0;
        }
        if (id == 204) {
            saveCurrentToMem();
            st->done = true;
            DestroyWindow(hwnd);
            return 0;
        }
        return 0;
    }
    case WM_CLOSE:
        saveCurrentToMem();
        st->done = true;
        DestroyWindow(hwnd);
        return 0;
    }
    return DefWindowProcW(hwnd, msg, wp, lp);
}

bool OpenQuickNotesEditor(HWND owner, HINSTANCE hInst, std::vector<services::QuickNoteEntry>* notes) noexcept {
    if (!notes) return false;
    NotesDlgState st{};
    st.hInst = hInst;
    st.notes = notes;
    st.bgBrush = CreateSolidBrush(RGB(18, 22, 34));
    float dpi = static_cast<float>(GetDpiForSystem()) / 96.0f;
    if (dpi < 0.75f) dpi = 1.0f;
    auto px = [dpi](int v) noexcept { return static_cast<int>(v * dpi + 0.5f); };
    st.font = CreateFontW(-px(13), 0, 0, 0, FW_NORMAL, FALSE, FALSE, FALSE, DEFAULT_CHARSET, 0, 0, CLEARTYPE_QUALITY, 0, L"Segoe UI");

    WNDCLASSEXW wc{};
    wc.cbSize = sizeof(wc);
    wc.lpfnWndProc = NotesDlgProc;
    wc.hInstance = hInst;
    wc.lpszClassName = L"TaoViewQuickNotesEditor";
    wc.hCursor = LoadCursorW(nullptr, IDC_ARROW);
    wc.hIcon = LoadIconW(hInst, MAKEINTRESOURCEW(101));
    wc.hIconSm = wc.hIcon;
    RegisterClassExW(&wc);

    int w = px(620), h = px(400);
    HMONITOR mon = MonitorFromPoint(POINT{ 0, 0 }, MONITOR_DEFAULTTOPRIMARY);
    MONITORINFO mi{}; mi.cbSize = sizeof(mi);
    GetMonitorInfoW(mon, &mi);
    int x = mi.rcWork.left + ((mi.rcWork.right - mi.rcWork.left) - w) / 2;
    int y = mi.rcWork.top + ((mi.rcWork.bottom - mi.rcWork.top) - h) / 2;

    HWND dlg = CreateWindowExW(0, wc.lpszClassName, L"TaoView 速记便签",
                               WS_OVERLAPPED | WS_CAPTION | WS_SYSMENU,
                               x, y, w, h, owner, nullptr, hInst, &st);
    if (!dlg) {
        DeleteObject(st.bgBrush);
        DeleteObject(st.font);
        return false;
    }
    st.hwnd = dlg;
    BOOL dark = TRUE;
    DwmSetWindowAttribute(dlg, 20, &dark, sizeof(dark));

    st.list = CreateWindowExW(WS_EX_CLIENTEDGE, L"LISTBOX", L"", WS_CHILD | WS_VISIBLE | LBS_NOTIFY | WS_VSCROLL,
                              px(14), px(14), px(185), px(300), dlg, reinterpret_cast<HMENU>(101), hInst, nullptr);
    st.edit = CreateWindowExW(WS_EX_CLIENTEDGE, L"EDIT", L"", WS_CHILD | WS_VISIBLE | ES_MULTILINE | ES_AUTOVSCROLL | WS_VSCROLL,
                              px(210), px(14), px(382), px(300), dlg, reinterpret_cast<HMENU>(102), hInst, nullptr);
    CreateWindowExW(0, L"BUTTON", L"新建", WS_CHILD | WS_VISIBLE | BS_PUSHBUTTON, px(14), px(326), px(70), px(28), dlg, reinterpret_cast<HMENU>(201), hInst, nullptr);
    CreateWindowExW(0, L"BUTTON", L"删除", WS_CHILD | WS_VISIBLE | BS_PUSHBUTTON, px(92), px(326), px(70), px(28), dlg, reinterpret_cast<HMENU>(203), hInst, nullptr);
    CreateWindowExW(0, L"BUTTON", L"保存", WS_CHILD | WS_VISIBLE | BS_PUSHBUTTON, px(432), px(326), px(74), px(28), dlg, reinterpret_cast<HMENU>(202), hInst, nullptr);
    CreateWindowExW(0, L"BUTTON", L"完成关闭", WS_CHILD | WS_VISIBLE | BS_PUSHBUTTON, px(514), px(326), px(78), px(28), dlg, reinterpret_cast<HMENU>(204), hInst, nullptr);

    EnumChildWindows(dlg, [](HWND ch, LPARAM fp) -> BOOL {
        SendMessageW(ch, WM_SETFONT, fp, TRUE);
        return TRUE;
    }, reinterpret_cast<LPARAM>(st.font));

    for (size_t i = 0; i < notes->size(); ++i) {
        std::string lbl = (*notes)[i].title.empty() ? (*notes)[i].content : (*notes)[i].title;
        if (lbl.empty()) lbl = "(空白便签)";
        wchar_t wlbl[96]{};
        json::Utf8ToWide(lbl.c_str(), lbl.size(), wlbl, _countof(wlbl));
        SendMessageW(st.list, LB_ADDSTRING, 0, reinterpret_cast<LPARAM>(wlbl));
    }
    if (!notes->empty()) {
        SendMessageW(st.list, LB_SETCURSEL, 0, 0);
        std::string crlf = NormalizeLineEndingsCrLf((*notes)[0].content);
        std::vector<wchar_t> wbuf(crlf.size() * 2 + 8, L'\0');
        json::Utf8ToWide(crlf.c_str(), crlf.size(), wbuf.data(), wbuf.size());
        SetWindowTextW(st.edit, wbuf.data());
    }

    ShowWindow(dlg, SW_SHOW);
    SetForegroundWindow(dlg);

    MSG msg{};
    while (!st.done && GetMessageW(&msg, nullptr, 0, 0) > 0) {
        TranslateMessage(&msg);
        DispatchMessageW(&msg);
    }

    if (st.modified) {
        wchar_t dir[MAX_PATH]{};
        if (GetConfigDirectory(dir, MAX_PATH)) services::SaveLocalNotes(dir, *notes);
    }
    DeleteObject(st.bgBrush);
    DeleteObject(st.font);
    return st.modified;
}

// === Dark Win32 Rename Prompt & FileCard Popover ===
struct PromptDlgState {
    HWND edit = nullptr;
    HBRUSH bg = nullptr;
    std::wstring result;
    bool accepted = false;
    bool done = false;
};

LRESULT CALLBACK PromptDlgProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp) {
    if (msg == WM_NCCREATE) {
        auto* cs = reinterpret_cast<CREATESTRUCTW*>(lp);
        SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(cs->lpCreateParams));
        return TRUE;
    }
    auto* st = reinterpret_cast<PromptDlgState*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
    if (!st) return DefWindowProcW(hwnd, msg, wp, lp);
    switch (msg) {
    case WM_CTLCOLORSTATIC:
    case WM_CTLCOLOREDIT:
        SetTextColor(reinterpret_cast<HDC>(wp), RGB(236, 240, 248));
        SetBkColor(reinterpret_cast<HDC>(wp), RGB(18, 22, 34));
        return reinterpret_cast<LRESULT>(st->bg);
    case WM_ERASEBKGND: {
        RECT rc{}; GetClientRect(hwnd, &rc);
        FillRect(reinterpret_cast<HDC>(wp), &rc, st->bg);
        return 1;
    }
    case WM_COMMAND:
        if (LOWORD(wp) == IDOK) {
            wchar_t buf[260]{};
            GetWindowTextW(st->edit, buf, _countof(buf));
            st->result = buf;
            st->accepted = !st->result.empty();
            st->done = true;
            DestroyWindow(hwnd);
            return 0;
        }
        if (LOWORD(wp) == IDCANCEL) {
            st->done = true;
            DestroyWindow(hwnd);
            return 0;
        }
        return 0;
    case WM_CLOSE:
        st->done = true;
        DestroyWindow(hwnd);
        return 0;
    }
    return DefWindowProcW(hwnd, msg, wp, lp);
}

bool PromptRenameDark(HWND owner, HINSTANCE hInst, const std::wstring& curName, std::wstring* outName) noexcept {
    if (!outName) return false;
    PromptDlgState st{};
    st.bg = CreateSolidBrush(RGB(18, 22, 34));
    float dpi = static_cast<float>(GetDpiForSystem()) / 96.0f;
    if (dpi < 0.75f) dpi = 1.0f;
    auto px = [dpi](int v) noexcept { return static_cast<int>(v * dpi + 0.5f); };
    HFONT font = CreateFontW(-px(13), 0, 0, 0, FW_NORMAL, FALSE, FALSE, FALSE, DEFAULT_CHARSET, 0, 0, CLEARTYPE_QUALITY, 0, L"Segoe UI");

    WNDCLASSEXW wc{};
    wc.cbSize = sizeof(wc);
    wc.lpfnWndProc = PromptDlgProc;
    wc.hInstance = hInst;
    wc.lpszClassName = L"TaoViewRenamePrompt";
    wc.hCursor = LoadCursorW(nullptr, IDC_ARROW);
    wc.hIcon = LoadIconW(hInst, MAKEINTRESOURCEW(101));
    wc.hIconSm = wc.hIcon;
    RegisterClassExW(&wc);

    int w = px(380), h = px(140);
    HMONITOR mon = MonitorFromPoint(POINT{ 0, 0 }, MONITOR_DEFAULTTOPRIMARY);
    MONITORINFO mi{}; mi.cbSize = sizeof(mi);
    GetMonitorInfoW(mon, &mi);
    int x = mi.rcWork.left + ((mi.rcWork.right - mi.rcWork.left) - w) / 2;
    int y = mi.rcWork.top + ((mi.rcWork.bottom - mi.rcWork.top) - h) / 2;

    HWND dlg = CreateWindowExW(0, wc.lpszClassName, L"重命名桌面项目",
                               WS_OVERLAPPED | WS_CAPTION | WS_SYSMENU,
                               x, y, w, h, owner, nullptr, hInst, &st);
    if (!dlg) { DeleteObject(st.bg); DeleteObject(font); return false; }
    BOOL dark = TRUE;
    DwmSetWindowAttribute(dlg, 20, &dark, sizeof(dark));

    st.edit = CreateWindowExW(WS_EX_CLIENTEDGE, L"EDIT", curName.c_str(),
                              WS_CHILD | WS_VISIBLE | ES_AUTOHSCROLL,
                              px(16), px(18), px(332), px(26), dlg, reinterpret_cast<HMENU>(10), hInst, nullptr);
    CreateWindowExW(0, L"BUTTON", L"确定", WS_CHILD | WS_VISIBLE | BS_DEFPUSHBUTTON, px(180), px(58), px(78), px(28), dlg, reinterpret_cast<HMENU>(IDOK), hInst, nullptr);
    CreateWindowExW(0, L"BUTTON", L"取消", WS_CHILD | WS_VISIBLE | BS_PUSHBUTTON, px(270), px(58), px(78), px(28), dlg, reinterpret_cast<HMENU>(IDCANCEL), hInst, nullptr);
    EnumChildWindows(dlg, [](HWND ch, LPARAM fp) -> BOOL {
        SendMessageW(ch, WM_SETFONT, fp, TRUE);
        return TRUE;
    }, reinterpret_cast<LPARAM>(font));

    ShowWindow(dlg, SW_SHOW);
    SetForegroundWindow(dlg);
    SetFocus(st.edit);
    SendMessageW(st.edit, EM_SETSEL, 0, -1);

    MSG msg{};
    while (!st.done && GetMessageW(&msg, nullptr, 0, 0) > 0) {
        if (!IsDialogMessageW(dlg, &msg)) {
            TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
    }
    DeleteObject(st.bg);
    DeleteObject(font);
    if (st.accepted) {
        *outName = st.result;
        return true;
    }
    return false;
}

struct FileCardDlgState {
    HWND list = nullptr;
    HBRUSH bg = nullptr;
    const std::vector<std::wstring>* paths = nullptr;
    bool done = false;
};

LRESULT CALLBACK FileCardDlgProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp) {
    if (msg == WM_NCCREATE) {
        auto* cs = reinterpret_cast<CREATESTRUCTW*>(lp);
        SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(cs->lpCreateParams));
        return TRUE;
    }
    auto* st = reinterpret_cast<FileCardDlgState*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
    if (!st) return DefWindowProcW(hwnd, msg, wp, lp);
    switch (msg) {
    case WM_CTLCOLORSTATIC:
    case WM_CTLCOLORLISTBOX:
        SetTextColor(reinterpret_cast<HDC>(wp), RGB(236, 240, 248));
        SetBkColor(reinterpret_cast<HDC>(wp), RGB(18, 22, 34));
        return reinterpret_cast<LRESULT>(st->bg);
    case WM_ERASEBKGND: {
        RECT rc{}; GetClientRect(hwnd, &rc);
        FillRect(reinterpret_cast<HDC>(wp), &rc, st->bg);
        return 1;
    }
    case WM_COMMAND: {
        int id = LOWORD(wp);
        int code = HIWORD(wp);
        int sel = static_cast<int>(SendMessageW(st->list, LB_GETCURSEL, 0, 0));
        if ((id == 101 && code == LBN_DBLCLK) || id == 201) {
            if (st->paths && sel >= 0 && static_cast<size_t>(sel) < st->paths->size()) {
                desktop::OpenDesktopItem((*st->paths)[static_cast<size_t>(sel)].c_str());
                st->done = true;
                DestroyWindow(hwnd);
            }
            return 0;
        }
        if (id == 202 && st->paths && sel >= 0 && static_cast<size_t>(sel) < st->paths->size()) {
            desktop::RevealDesktopItemInExplorer((*st->paths)[static_cast<size_t>(sel)].c_str());
            return 0;
        }
        if (id == IDCANCEL) {
            st->done = true;
            DestroyWindow(hwnd);
            return 0;
        }
        return 0;
    }
    case WM_CLOSE:
        st->done = true;
        DestroyWindow(hwnd);
        return 0;
    }
    return DefWindowProcW(hwnd, msg, wp, lp);
}

void OpenFileCardViewer(HWND owner, HINSTANCE hInst, const DesktopCardSlot& card) noexcept {
    FileCardDlgState st{};
    st.paths = &card.filePaths;
    st.bg = CreateSolidBrush(RGB(18, 22, 34));
    float dpi = static_cast<float>(GetDpiForSystem()) / 96.0f;
    if (dpi < 0.75f) dpi = 1.0f;
    auto px = [dpi](int v) noexcept { return static_cast<int>(v * dpi + 0.5f); };
    HFONT font = CreateFontW(-px(13), 0, 0, 0, FW_NORMAL, FALSE, FALSE, FALSE, DEFAULT_CHARSET, 0, 0, CLEARTYPE_QUALITY, 0, L"Segoe UI");

    WNDCLASSEXW wc{};
    wc.cbSize = sizeof(wc);
    wc.lpfnWndProc = FileCardDlgProc;
    wc.hInstance = hInst;
    wc.lpszClassName = L"TaoViewFileCardPopup";
    wc.hCursor = LoadCursorW(nullptr, IDC_ARROW);
    wc.hIcon = LoadIconW(hInst, MAKEINTRESOURCEW(101));
    wc.hIconSm = wc.hIcon;
    RegisterClassExW(&wc);

    int w = px(380), h = px(340);
    HMONITOR mon = MonitorFromPoint(POINT{ 0, 0 }, MONITOR_DEFAULTTOPRIMARY);
    MONITORINFO mi{}; mi.cbSize = sizeof(mi);
    GetMonitorInfoW(mon, &mi);
    int x = mi.rcWork.left + ((mi.rcWork.right - mi.rcWork.left) - w) / 2;
    int y = mi.rcWork.top + ((mi.rcWork.bottom - mi.rcWork.top) - h) / 2;

    std::wstring title = card.title.empty() ? L"桌面收纳" : card.title;
    HWND dlg = CreateWindowExW(0, wc.lpszClassName, title.c_str(),
                               WS_OVERLAPPED | WS_CAPTION | WS_SYSMENU,
                               x, y, w, h, owner, nullptr, hInst, &st);
    if (!dlg) { DeleteObject(st.bg); DeleteObject(font); return; }
    BOOL dark = TRUE;
    DwmSetWindowAttribute(dlg, 20, &dark, sizeof(dark));

    st.list = CreateWindowExW(WS_EX_CLIENTEDGE, L"LISTBOX", L"", WS_CHILD | WS_VISIBLE | LBS_NOTIFY | WS_VSCROLL,
                              px(14), px(14), px(336), px(236), dlg, reinterpret_cast<HMENU>(101), hInst, nullptr);
    CreateWindowExW(0, L"BUTTON", L"打开文件", WS_CHILD | WS_VISIBLE | BS_PUSHBUTTON, px(14), px(262), px(88), px(28), dlg, reinterpret_cast<HMENU>(201), hInst, nullptr);
    CreateWindowExW(0, L"BUTTON", L"打开位置", WS_CHILD | WS_VISIBLE | BS_PUSHBUTTON, px(110), px(262), px(88), px(28), dlg, reinterpret_cast<HMENU>(202), hInst, nullptr);
    CreateWindowExW(0, L"BUTTON", L"关闭", WS_CHILD | WS_VISIBLE | BS_PUSHBUTTON, px(272), px(262), px(78), px(28), dlg, reinterpret_cast<HMENU>(IDCANCEL), hInst, nullptr);
    EnumChildWindows(dlg, [](HWND ch, LPARAM fp) -> BOOL {
        SendMessageW(ch, WM_SETFONT, fp, TRUE);
        return TRUE;
    }, reinterpret_cast<LPARAM>(font));

    if (card.filePaths.empty()) {
        SendMessageW(st.list, LB_ADDSTRING, 0, reinterpret_cast<LPARAM>(L"(收纳卡内暂无文件)"));
    } else {
        for (const auto& fp : card.filePaths) {
            const wchar_t* sl = std::wcsrchr(fp.c_str(), L'\\');
            const wchar_t* nm = sl ? (sl + 1) : fp.c_str();
            SendMessageW(st.list, LB_ADDSTRING, 0, reinterpret_cast<LPARAM>(nm));
        }
        SendMessageW(st.list, LB_SETCURSEL, 0, 0);
    }

    ShowWindow(dlg, SW_SHOW);
    SetForegroundWindow(dlg);
    MSG msg{};
    while (!st.done && GetMessageW(&msg, nullptr, 0, 0) > 0) {
        TranslateMessage(&msg);
        DispatchMessageW(&msg);
    }
    DeleteObject(st.bg);
    DeleteObject(font);
}

void CreateUniqueDesktopEntry(bool isFolder) noexcept {
    PWSTR desk = nullptr;
    if (FAILED(SHGetKnownFolderPath(FOLDERID_Desktop, 0, nullptr, &desk)) || !desk) return;
    const wchar_t* base = isFolder ? L"新建文件夹" : L"新建文本文档";
    const wchar_t* ext = isFolder ? L"" : L".txt";
    for (int i = 0; i < 50; ++i) {
        wchar_t target[MAX_PATH]{};
        if (i == 0) std::swprintf(target, _countof(target), L"%s\\%s%s", desk, base, ext);
        else std::swprintf(target, _countof(target), L"%s\\%s (%d)%s", desk, base, i + 1, ext);
        if (GetFileAttributesW(target) == INVALID_FILE_ATTRIBUTES) {
            if (isFolder) {
                CreateDirectoryW(target, nullptr);
            } else {
                HANDLE h = CreateFileW(target, GENERIC_WRITE, 0, nullptr, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr);
                if (h != INVALID_HANDLE_VALUE) CloseHandle(h);
            }
            break;
        }
    }
    CoTaskMemFree(desk);
}

void SaveAlbumPathToConfig(const std::string& cardId, const char* key, const wchar_t* val) noexcept {
    wchar_t dir[MAX_PATH]{};
    if (!GetConfigDirectory(dir, MAX_PATH)) return;
    wchar_t cfgPath[MAX_PATH]{};
    std::swprintf(cfgPath, _countof(cfgPath), L"%s\\config.json", dir);
    json::JsonValue doc;
    bool nf = false;
    if (!json::ReadJsonFile(cfgPath, &doc, &nf) || !doc.IsObject()) return;
    auto* wg = doc.Find("Widgets");
    auto* cards = wg ? wg->Find("Cards") : nullptr;
    if (!cards || !cards->IsArray()) return;
    for (auto& c : cards->arrVal) {
        std::string cid;
        if (c.IsObject() && c.Find("Id") && c.Find("Id")->TryGetUtf8(&cid) && cid == cardId) {
            c.Set(key, json::JsonValue::FromWide(val));
            json::WriteJsonFileAtomic(cfgPath, doc, 2);
            break;
        }
    }
}

int64_t NowUtcMs() noexcept {
    FILETIME ft{};
    GetSystemTimeAsFileTime(&ft);
    ULARGE_INTEGER uli{};
    uli.LowPart = ft.dwLowDateTime;
    uli.HighPart = ft.dwHighDateTime;
    return static_cast<int64_t>((uli.QuadPart - 116444736000000000ULL) / 10000ULL);
}

CardKind ParseCardKind(const json::JsonValue& v) noexcept {
    int iv = -1;
    if (v.TryGetInt(&iv)) {
        if (iv == 99 || iv == 14) return CardKind::MagicWidget;
        if (iv >= 0 && iv <= 10) return static_cast<CardKind>(iv);
    }
    std::string s;
    if (v.TryGetUtf8(&s)) {
        if (_stricmp(s.c_str(), "WeatherClock") == 0) return CardKind::WeatherClock;
        if (_stricmp(s.c_str(), "CpuGpu") == 0) return CardKind::CpuGpu;
        if (_stricmp(s.c_str(), "RamSsd") == 0) return CardKind::RamSsd;
        if (_stricmp(s.c_str(), "MonthCalendar") == 0) return CardKind::MonthCalendar;
        if (_stricmp(s.c_str(), "FluidOrb") == 0) return CardKind::FluidOrb;
        if (_stricmp(s.c_str(), "PhotoAlbum") == 0) return CardKind::PhotoAlbum;
        if (_stricmp(s.c_str(), "QuickNotes") == 0) return CardKind::QuickNotes;
        if (_stricmp(s.c_str(), "HerdrQuota") == 0) return CardKind::HerdrQuota;
        if (_stricmp(s.c_str(), "HerdrAgents") == 0) return CardKind::HerdrAgents;
        if (_stricmp(s.c_str(), "CodingTokens") == 0) return CardKind::CodingTokens;
        if (_stricmp(s.c_str(), "MagicCreator") == 0) return CardKind::MagicCreator;
        if (_stricmp(s.c_str(), "MagicWidget") == 0) return CardKind::MagicWidget;
    }
    return CardKind::WeatherClock;
}

bool PtInRectF(const D2D1_RECT_F& r, float x, float y) noexcept {
    return x >= r.left && x <= r.right && y >= r.top && y <= r.bottom;
}

} // namespace

FluidOrbClickOutcome ResolveFluidOrbClick(bool wallpaperEnabled, const wchar_t* preset, bool promptConfirmed) noexcept {
    bool isOrbitActive = wallpaperEnabled && preset && _wcsicmp(preset, L"orbit-wave") == 0;
    if (isOrbitActive) return FluidOrbClickOutcome::ToggleEnabledWallpaper;
    return promptConfirmed ? FluidOrbClickOutcome::PromptUserConfirmedEnable
                           : FluidOrbClickOutcome::UserDeclinedPrompt;
}

void WidgetsWindow::EnsureBrushes(ID2D1DeviceContext* ctx) noexcept {
    if (m_cardBg) return;
    float alpha = m_cfgPtr ? static_cast<float>(m_cfgPtr->glassOpacity) : 0.72f;
    if (alpha < 0.35f) alpha = 0.35f;
    if (alpha > 0.96f) alpha = 0.96f;
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(0xFF0D111Eu, alpha), &m_cardBg);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(tokens::kBorderHairline), &m_cardRim);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(0x22FFFFFFu), &m_innerBg);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(0x2CFFFFFFu), &m_hoverBg);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(tokens::kTextPrimary), &m_textPrim);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(tokens::kTextSecondary), &m_textSec);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(tokens::kElectricBlue), &m_accentBlue);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(tokens::kVioletAccent), &m_accentViolet);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(0xFF34D399u), &m_accentGreen);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(tokens::kBorderHighlight), &m_orbHoverRim);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(0xF2121622u), &m_expandBg);
}

void WidgetsWindow::ReleaseBrushes() noexcept {
    m_cardBg.Reset();
    m_cardRim.Reset();
    m_innerBg.Reset();
    m_hoverBg.Reset();
    m_textPrim.Reset();
    m_textSec.Reset();
    m_accentBlue.Reset();
    m_accentViolet.Reset();
    m_accentGreen.Reset();
    m_orbHoverRim.Reset();
    m_expandBg.Reset();
}

void WidgetsWindow::LoadCardsFromConfig() noexcept {
    m_cards.clear();
    wchar_t dir[MAX_PATH]{};
    if (GetConfigDirectory(dir, MAX_PATH)) {
        wchar_t cfgPath[MAX_PATH]{};
        std::swprintf(cfgPath, _countof(cfgPath), L"%s\\config.json", dir);
        json::JsonValue doc;
        bool nf = false;
        if (json::ReadJsonFile(cfgPath, &doc, &nf) && doc.IsObject()) {
            const auto* wg = doc.Find("Widgets");
            const auto* cards = wg ? wg->Find("Cards") : nullptr;
            if (cards && cards->IsArray()) {
                for (const auto& c : cards->arrVal) {
                    if (!c.IsObject()) continue;
                    DesktopCardSlot s{};
                    if (const auto* v = c.Find("Id")) v->TryGetUtf8(&s.id);
                    if (const auto* v = c.Find("Type")) s.kind = ParseCardKind(*v);
                    if (const auto* v = c.Find("Enabled")) v->TryGetBool(&s.enabled);
                    if (const auto* v = c.Find("PageId")) v->TryGetInt(&s.pageId);
                    if (const auto* v = c.Find("Col")) v->TryGetInt(&s.col);
                    if (const auto* v = c.Find("Row")) v->TryGetInt(&s.row);
                    if (const auto* v = c.Find("SpanCols")) v->TryGetInt(&s.spanCols);
                    if (const auto* v = c.Find("SpanRows")) v->TryGetInt(&s.spanRows);
                    if (const auto* v = c.Find("MagicWidgetId")) v->TryGetUtf8(&s.magicWidgetId);
                    wchar_t imgBuf[512]{};
                    if (const auto* v = c.Find("AlbumImagePath"); v && v->TryGetWide(imgBuf, _countof(imgBuf))) s.albumImagePath = imgBuf;
                    wchar_t dirBuf[512]{};
                    if (const auto* v = c.Find("AlbumFolderPath"); v && v->TryGetWide(dirBuf, _countof(dirBuf))) {
                        s.albumFolderPath = dirBuf;
                        EnumerateAlbumFolderImages(dirBuf, &s.albumFiles);
                        if (!s.albumFiles.empty()) s.albumImagePath = s.albumFiles[0];
                    }
                    if (s.spanCols <= 0) s.spanCols = 19;
                    if (s.spanRows <= 0) s.spanRows = 9;
                    m_cards.push_back(std::move(s));
                }
            }
            // Also load DesktopZones.FileCards as 9x9 FileCard slots
            const auto* dz = doc.Find("DesktopZones");
            const auto* fcards = dz ? dz->Find("FileCards") : nullptr;
            if (fcards && fcards->IsArray()) {
                for (const auto& fc : fcards->arrVal) {
                    if (!fc.IsObject()) continue;
                    DesktopCardSlot s{};
                    s.kind = CardKind::FileCard;
                    s.enabled = true;
                    s.spanCols = 9;
                    s.spanRows = 9;
                    if (const auto* v = fc.Find("Id")) v->TryGetUtf8(&s.id);
                    wchar_t tbuf[128]{};
                    if (const auto* v = fc.Find("Title"); v && v->TryGetWide(tbuf, _countof(tbuf))) s.title = tbuf;
                    else s.title = L"桌面收纳";
                    if (const auto* v = fc.Find("PageId")) v->TryGetInt(&s.pageId);
                    if (const auto* v = fc.Find("Col")) v->TryGetInt(&s.col);
                    if (const auto* v = fc.Find("Row")) v->TryGetInt(&s.row);
                    if (const auto* fps = fc.Find("FilePaths"); fps && fps->IsArray()) {
                        for (const auto& p : fps->arrVal) {
                            wchar_t pbuf[512]{};
                            if (p.TryGetWide(pbuf, _countof(pbuf))) s.filePaths.push_back(pbuf);
                        }
                    }
                    m_cards.push_back(std::move(s));
                }
            }
        }
        services::LoadLocalNotes(dir, &m_notes);
    }

    if (m_cards.empty()) {
        // Exact v2.4 default 3-row right column layout on 16px micro-grid
        m_cards = {
            { "card-weather-clock", CardKind::WeatherClock, true, 0, -19, 0, 19, 9, "", L"", L"", L"", {}, 0, {}, nullptr, {} },
            { "card-cpugpu", CardKind::CpuGpu, true, 0, -19, 10, 9, 9, "", L"", L"", L"", {}, 0, {}, nullptr, {} },
            { "card-ramssd", CardKind::RamSsd, true, 0, -9, 10, 9, 9, "", L"", L"", L"", {}, 0, {}, nullptr, {} },
            { "card-calendar", CardKind::MonthCalendar, true, 0, -19, 20, 9, 9, "", L"", L"", L"", {}, 0, {}, nullptr, {} },
            { "card-fluidorb", CardKind::FluidOrb, true, 0, -9, 20, 9, 9, "", L"", L"", L"", {}, 0, {}, nullptr, {} }
        };
    }
}

void WidgetsWindow::RefreshDesktopIcons() noexcept {
    m_icons.clear();
    if (!m_cfgPtr || !m_cfgPtr->desktopZonesEnabled || !m_cfgPtr->hideNativeDesktopIcons) {
        m_totalPages = 1;
        return;
    }

    auto raw = desktop::EnumerateDesktopItems(m_sortMode);
    int perPage = 35;
    int idx = 0;
    for (auto& it : raw) {
        DesktopIconSlot slot{};
        slot.pageId = idx / perPage;
        slot.item = std::move(it);
        if (m_shared && m_shared->dwriteFactory && m_fontSmall) {
            auto fmt = desktop::FormatSingleLineLabelDWrite(
                slot.item.displayName.c_str(), 72.0f, m_shared->dwriteFactory.Get(), m_fontSmall.Get());
            slot.displaySingleLine = std::move(fmt.displayText);
            slot.isTruncated = fmt.isTruncated;
        } else {
            slot.displaySingleLine = slot.item.displayName;
        }
        m_icons.push_back(std::move(slot));
        ++idx;
    }
    m_totalPages = (static_cast<int>(m_icons.size()) + perPage - 1) / perPage;
    if (m_totalPages < 1) m_totalPages = 1;
    if (m_currentPage >= m_totalPages) m_currentPage = m_totalPages - 1;
}

void WidgetsWindow::LayoutCardsAndIcons() noexcept {
    const float u = tokens::kGridU; // 16.0 DIP
    const float marginX = 16.0f;
    const float marginY = 16.0f;
    int totalCols = static_cast<int>((m_logW - marginX * 2.0f) / u);
    if (totalCols < 19) totalCols = 19;

    for (auto& c : m_cards) {
        int effCol = (c.col < 0) ? (totalCols + c.col) : c.col;
        if (effCol < 0) effCol = 0;
        float x = marginX + static_cast<float>(effCol) * u;
        float y = marginY + static_cast<float>(c.row) * u;
        float w = static_cast<float>(c.spanCols) * u;
        float h = static_cast<float>(c.spanRows) * u;
        c.rectDip = D2D1::RectF(x, y, x + w, y + h);
    }

    // Open 16px micro-grid desktop icons: 5u x 6u (80 x 96 DIP) column-major from top-left
    int maxRows = static_cast<int>((m_logH - 120.0f) / (6.0f * u));
    if (maxRows < 4) maxRows = 4;
    int pageLocalIdx[8]{};
    for (auto& ic : m_icons) {
        int p = (ic.pageId >= 0 && ic.pageId < 8) ? ic.pageId : 0;
        int li = pageLocalIdx[p]++;
        int col = li / maxRows;
        int row = li % maxRows;
        float x = marginX + static_cast<float>(col) * (5.5f * u);
        float y = marginY + static_cast<float>(row) * (6.2f * u);
        ic.rectDip = D2D1::RectF(x, y, x + 5.0f * u, y + 6.0f * u);
    }
}

ComPtr<ID2D1Bitmap> WidgetsWindow::ExtractShellIcon(const wchar_t* path, ID2D1DeviceContext* ctx) noexcept {
    if (!path || !*path || !m_wic || !ctx) return nullptr;
    SHFILEINFOW sfi{};
    if (!SHGetFileInfoW(path, 0, &sfi, sizeof(sfi), SHGFI_ICON | SHGFI_LARGEICON) || !sfi.hIcon) return nullptr;
    ComPtr<IWICBitmap> wicBmp;
    HRESULT hr = m_wic->CreateBitmapFromHICON(sfi.hIcon, &wicBmp);
    DestroyIcon(sfi.hIcon);
    if (FAILED(hr) || !wicBmp) return nullptr;
    ComPtr<IWICFormatConverter> conv;
    if (FAILED(m_wic->CreateFormatConverter(&conv))) return nullptr;
    if (FAILED(conv->Initialize(wicBmp.Get(), GUID_WICPixelFormat32bppPBGRA,
                                WICBitmapDitherTypeNone, nullptr, 0.0, WICBitmapPaletteTypeCustom))) return nullptr;
    ComPtr<ID2D1Bitmap> bmp;
    ctx->CreateBitmapFromWicBitmap(conv.Get(), nullptr, &bmp);
    return bmp;
}

ComPtr<ID2D1Bitmap> WidgetsWindow::LoadImageBitmap(const wchar_t* path, ID2D1DeviceContext* ctx) noexcept {
    if (!path || !*path || !m_wic || !ctx) return nullptr;
    ComPtr<IWICBitmapDecoder> dec;
    if (FAILED(m_wic->CreateDecoderFromFilename(path, nullptr, GENERIC_READ, WICDecodeMetadataCacheOnLoad, &dec))) return nullptr;
    ComPtr<IWICBitmapFrameDecode> frame;
    if (FAILED(dec->GetFrame(0, &frame))) return nullptr;
    ComPtr<IWICFormatConverter> conv;
    if (FAILED(m_wic->CreateFormatConverter(&conv))) return nullptr;
    if (FAILED(conv->Initialize(frame.Get(), GUID_WICPixelFormat32bppPBGRA,
                                WICBitmapDitherTypeNone, nullptr, 0.0, WICBitmapPaletteTypeCustom))) return nullptr;
    ComPtr<ID2D1Bitmap> bmp;
    ctx->CreateBitmapFromWicBitmap(conv.Get(), nullptr, &bmp);
    return bmp;
}

void WidgetsWindow::ScheduleNextMinuteTick() noexcept {
    if (!m_hwnd) return;
    SYSTEMTIME st{};
    GetLocalTime(&st);
    UINT ms = static_cast<UINT>((60 - st.wSecond) * 1000 + 50);
    if (ms < 250) ms = 250;
    SetTimer(m_hwnd, kClockTimerId, ms, nullptr);
}

void WidgetsWindow::StartTimers() noexcept {
    if (!m_hwnd || m_timersActive) return;
    m_timersActive = true;
    ScheduleNextMinuteTick();
    SetTimer(m_hwnd, kTeleTimerId, 3000, nullptr);
    SetTimer(m_hwnd, kMagicTickTimerId, 1000, nullptr);
    SetTimer(m_hwnd, kAlbumTimerId, 15000, nullptr);
    SampleTelemetry();
}

void WidgetsWindow::StopTimers() noexcept {
    if (!m_hwnd) return;
    KillTimer(m_hwnd, kClockTimerId);
    KillTimer(m_hwnd, kTeleTimerId);
    KillTimer(m_hwnd, kOrbTimerId);
    KillTimer(m_hwnd, kMagicTickTimerId);
    KillTimer(m_hwnd, kAlbumTimerId);
    m_orbAnimating = false;
    m_timersActive = false;
}

void WidgetsWindow::QueryGpuAdapterName() noexcept {
    ComPtr<IDXGIFactory1> fac;
    if (FAILED(CreateDXGIFactory1(IID_PPV_ARGS(&fac))) || !fac) return;
    ComPtr<IDXGIAdapter1> ad;
    if (SUCCEEDED(fac->EnumAdapters1(0, &ad)) && ad) {
        DXGI_ADAPTER_DESC1 desc{};
        if (SUCCEEDED(ad->GetDesc1(&desc)) && desc.Description[0]) {
            std::wcsncpy(m_gpuName, desc.Description, _countof(m_gpuName) - 1);
            m_gpuName[_countof(m_gpuName) - 1] = L'\0';
        }
    }
}

void WidgetsWindow::TriggerOrbPulse(DWORD durationMs) noexcept {
    if (!m_hwnd || !m_cfgPtr || !m_cfgPtr->widgetsEnabled) return;
    ULONGLONG until = GetTickCount64() + durationMs;
    if (until > m_orbAnimDeadlineTick) m_orbAnimDeadlineTick = until;
    if (!m_orbAnimating) {
        m_orbAnimating = true;
        SetTimer(m_hwnd, kOrbTimerId, 16, nullptr);
    }
}

void WidgetsWindow::SampleTelemetry() noexcept {
    m_snap = m_metrics.Sample();
    m_herdr = services::ProbeHerdrStatus();
    m_coding = services::CollectLocalCodingTokens();
    Render();
}

struct WeatherReqCtx {
    HWND targetHwnd;
    wchar_t city[64];
};

DWORD WINAPI WidgetsWindow::AsyncWeatherThread(LPVOID param) {
    auto* req = static_cast<WeatherReqCtx*>(param);
    if (!req) return 0;
    HWND target = req->targetHwnd;
    wchar_t city[64]{};
    std::wcsncpy(city, req->city, _countof(city) - 1);
    delete req;

    auto* ws = new (std::nothrow) services::WeatherSnapshot();
    if (!ws) return 0;
    if (services::FetchWeatherOpenMeteo(city, ws) && ws->valid && IsWindow(target)) {
        if (!PostMessageW(target, kMsgWeatherReady, 0, reinterpret_cast<LPARAM>(ws))) {
            delete ws;
        }
    } else {
        delete ws;
    }
    return 0;
}

void WidgetsWindow::RequestWeatherRefresh(const wchar_t* city) noexcept {
    if (!m_hwnd) return;
    const wchar_t* effCity = (city && *city) ? city : L"auto";
    m_lastWeatherCity = effCity;
    auto* wReq = new (std::nothrow) WeatherReqCtx{};
    if (!wReq) return;
    wReq->targetHwnd = m_hwnd;
    std::wcsncpy(wReq->city, effCity, _countof(wReq->city) - 1);
    HANDLE hW = CreateThread(nullptr, 0, AsyncWeatherThread, wReq, 0, nullptr);
    if (hW) CloseHandle(hW);
    else delete wReq;
}

int WidgetsWindow::HitTestCardIndex(float dipX, float dipY) const noexcept {
    for (size_t i = 0; i < m_cards.size(); ++i) {
        if (!m_cards[i].enabled) continue;
        if (m_cards[i].pageId != m_currentPage && m_cards[i].pageId != 0) continue;
        if (PtInRectF(m_cards[i].rectDip, dipX, dipY)) return static_cast<int>(i);
    }
    return -1;
}

int WidgetsWindow::HitTestIconIndex(float dipX, float dipY) const noexcept {
    for (size_t i = 0; i < m_icons.size(); ++i) {
        if (m_icons[i].pageId != m_currentPage) continue;
        if (PtInRectF(m_icons[i].rectDip, dipX, dipY)) return static_cast<int>(i);
    }
    return -1;
}

void WidgetsWindow::UpdatePlacementAndSurface(float dpiScale) noexcept {
    if (!m_hwnd) return;
    if (dpiScale < 0.75f) dpiScale = 1.0f;
    m_dpiScale = dpiScale;
    HMONITOR mon = MonitorFromPoint(POINT{ 0, 0 }, MONITOR_DEFAULTTOPRIMARY);
    MONITORINFO mi{};
    mi.cbSize = sizeof(mi);
    GetMonitorInfoW(mon, &mi);

    bool fullCanvas = (m_cfgPtr && m_cfgPtr->desktopZonesEnabled && m_cfgPtr->hideNativeDesktopIcons);
    float topBarDip = (m_cfgPtr && m_cfgPtr->topBarEnabled)
        ? static_cast<float>(m_cfgPtr->topBarHeight >= 24 && m_cfgPtr->topBarHeight <= 48 ? m_cfgPtr->topBarHeight : 32)
        : 0.0f;
    int topOffset = static_cast<int>(topBarDip * m_dpiScale);
    if (fullCanvas) {
        m_winW = mi.rcMonitor.right - mi.rcMonitor.left;
        m_winH = (mi.rcMonitor.bottom - mi.rcMonitor.top) - topOffset;
        m_logW = static_cast<float>(m_winW) / m_dpiScale;
        m_logH = static_cast<float>(m_winH) / m_dpiScale;
        SetWindowPos(m_hwnd, HWND_BOTTOM, mi.rcMonitor.left, mi.rcMonitor.top + topOffset, m_winW, m_winH, SWP_NOACTIVATE);
    } else {
        // Lean right-column footprint when native desktop icons stay visible:
        // 16px left + 19*16px cards + 16px right = 336 DIP (exact unclipped fit)
        m_logW = 336.0f;
        m_logH = static_cast<float>((mi.rcMonitor.bottom - mi.rcMonitor.top) - topOffset - 96) / m_dpiScale;
        if (m_logH < 480.0f) m_logH = 480.0f;
        m_winW = static_cast<int>(m_logW * m_dpiScale);
        m_winH = static_cast<int>(m_logH * m_dpiScale);
        int left = mi.rcMonitor.right - m_winW;
        SetWindowPos(m_hwnd, HWND_BOTTOM, left, mi.rcMonitor.top + topOffset, m_winW, m_winH, SWP_NOACTIVATE);
    }

    LayoutCardsAndIcons();
    ReleaseBrushes();
    m_surface.Resize(m_winW, m_winH, m_dpiScale);
    Render();
}

void WidgetsWindow::RenderCard(ID2D1DeviceContext* ctx, DesktopCardSlot& card) noexcept {
    const D2D1_RECT_F& r = card.rectDip;
    const float pad = tokens::kCardPadding;
    const float rCard = tokens::kRadiusCard;
    const float rInner = tokens::kRadiusMd;

    bool isOrb = (card.kind == CardKind::FluidOrb);
    D2D1_ROUNDED_RECT rr{ r, rCard, rCard };
    ctx->FillRoundedRectangle(rr, m_cardBg.Get());
    ctx->DrawRoundedRectangle(rr, (isOrb && m_orbHovered) ? m_orbHoverRim.Get() : m_cardRim.Get(),
                              (isOrb && m_orbHovered) ? 1.5f : 1.0f);

    auto drawTxt = [&](IDWriteTextFormat* fmt, const wchar_t* s, D2D1_RECT_F box, ID2D1Brush* br,
                       DWRITE_TEXT_ALIGNMENT align = DWRITE_TEXT_ALIGNMENT_LEADING,
                       DWRITE_PARAGRAPH_ALIGNMENT valign = DWRITE_PARAGRAPH_ALIGNMENT_NEAR) {
        if (!fmt || !s || !*s) return;
        fmt->SetTextAlignment(align);
        fmt->SetParagraphAlignment(valign);
        ctx->DrawTextW(s, static_cast<UINT32>(std::wcslen(s)), fmt, box, br);
        if (valign != DWRITE_PARAGRAPH_ALIGNMENT_NEAR) {
            fmt->SetParagraphAlignment(DWRITE_PARAGRAPH_ALIGNMENT_NEAR);
        }
    };

    switch (card.kind) {
    case CardKind::WeatherClock: {
        SYSTEMTIME st{};
        GetLocalTime(&st);
        wchar_t timeBuf[16], dateBuf[64], weatherBuf[64];
        std::swprintf(timeBuf, _countof(timeBuf), L"%02d:%02d", st.wHour, st.wMinute);
        std::wstring lunarShort = lunar::GetShortLunarDay(st.wYear, st.wMonth, st.wDay);
        std::swprintf(dateBuf, _countof(dateBuf), L"%d月%d日 %s · 农历%s",
                      st.wMonth, st.wDay, lunar::GetWeekdayChinese(st.wDayOfWeek), lunarShort.c_str());
        drawTxt(m_fontLarge.Get(), timeBuf, D2D1::RectF(r.left + pad, r.top + 12, r.right - pad, r.top + 84), m_textPrim.Get());
        drawTxt(m_fontBody.Get(), dateBuf, D2D1::RectF(r.left + pad, r.top + 88, r.right - pad, r.top + 112), m_textSec.Get());
        if (m_weather.valid) {
            std::swprintf(weatherBuf, _countof(weatherBuf), L"%s %s %.0f° (%.0f°/%.0f°)",
                          m_weather.city.c_str(), m_weather.condition.c_str(),
                          m_weather.tempC, m_weather.lowC, m_weather.highC);
        } else {
            std::wcscpy(weatherBuf, L"天气同步中...");
        }
        drawTxt(m_fontSmall.Get(), weatherBuf, D2D1::RectF(r.left + pad, r.top + 114, r.right - pad, r.bottom - 8), m_accentBlue.Get());
        break;
    }
    case CardKind::CpuGpu: {
        wchar_t t1[32];
        std::swprintf(t1, _countof(t1), L"CPU %.0f%%", m_snap.cpuPercent);
        drawTxt(m_fontTitle.Get(), t1, D2D1::RectF(r.left + pad, r.top + 16, r.right - pad, r.top + 42), m_textPrim.Get());
        ctx->FillRoundedRectangle(D2D1::RoundedRect(D2D1::RectF(r.left + pad, r.top + 52, r.right - pad, r.top + 60), rInner, rInner), m_innerBg.Get());
        float bw = (r.right - r.left - pad * 2.0f) * static_cast<float>(m_snap.cpuPercent / 100.0);
        if (bw > 4.0f) ctx->FillRoundedRectangle(D2D1::RoundedRect(D2D1::RectF(r.left + pad, r.top + 52, r.left + pad + bw, r.top + 60), rInner, rInner), m_accentViolet.Get());
        drawTxt(m_fontSmall.Get(), m_gpuName, D2D1::RectF(r.left + pad, r.top + 74, r.right - pad, r.bottom - 12), m_textSec.Get());
        break;
    }
    case CardKind::RamSsd: {
        wchar_t ramT[32], ssdT[32];
        std::swprintf(ramT, _countof(ramT), L"内存 %.0f%%", m_snap.ramPercent);
        std::swprintf(ssdT, _countof(ssdT), L"SSD %.0f/%.0fG", m_snap.ssdUsedGb, m_snap.ssdTotalGb);
        drawTxt(m_fontTitle.Get(), ramT, D2D1::RectF(r.left + pad, r.top + 14, r.right - pad, r.top + 38), m_textPrim.Get());
        ctx->FillRoundedRectangle(D2D1::RoundedRect(D2D1::RectF(r.left + pad, r.top + 44, r.right - pad, r.top + 52), rInner, rInner), m_innerBg.Get());
        float bw = (r.right - r.left - pad * 2.0f) * static_cast<float>(m_snap.ramPercent / 100.0);
        if (bw > 4.0f) ctx->FillRoundedRectangle(D2D1::RoundedRect(D2D1::RectF(r.left + pad, r.top + 44, r.left + pad + bw, r.top + 52), rInner, rInner), m_accentBlue.Get());
        if (!m_ramActionFeedback.empty() && GetTickCount64() < m_ramFeedbackUntilTick) {
            drawTxt(m_fontSmall.Get(), m_ramActionFeedback.c_str(), D2D1::RectF(r.left + pad, r.top + 58, r.right - pad, r.top + 80), m_accentGreen.Get());
        } else {
            drawTxt(m_fontSmall.Get(), ssdT, D2D1::RectF(r.left + pad, r.top + 58, r.right - pad, r.top + 80), m_textSec.Get());
        }
        // 1-click Boost & Clean buttons
        D2D1_ROUNDED_RECT b1{ D2D1::RectF(r.left + pad, r.bottom - 40, r.left + (r.right - r.left) * 0.5f - 3, r.bottom - 14), 8, 8 };
        D2D1_ROUNDED_RECT b2{ D2D1::RectF(r.left + (r.right - r.left) * 0.5f + 3, r.bottom - 40, r.right - pad, r.bottom - 14), 8, 8 };
        ctx->FillRoundedRectangle(b1, m_innerBg.Get());
        ctx->FillRoundedRectangle(b2, m_innerBg.Get());
        drawTxt(m_fontSmall.Get(), L"加速", b1.rect, m_textPrim.Get(), DWRITE_TEXT_ALIGNMENT_CENTER, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
        drawTxt(m_fontSmall.Get(), L"清理", b2.rect, m_textPrim.Get(), DWRITE_TEXT_ALIGNMENT_CENTER, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
        break;
    }
    case CardKind::MonthCalendar: {
        SYSTEMTIME st{};
        GetLocalTime(&st);
        wchar_t hdr[32];
        std::swprintf(hdr, _countof(hdr), L"%d/%d", m_calViewYear % 100, m_calViewMonth);
        drawTxt(m_fontSmall.Get(), L"<", D2D1::RectF(r.left + pad, r.top + 8, r.left + pad + 18, r.top + 26), m_textSec.Get(), DWRITE_TEXT_ALIGNMENT_CENTER);
        drawTxt(m_fontSmall.Get(), hdr, D2D1::RectF(r.left + pad + 18, r.top + 8, r.right - pad - 18, r.top + 26), m_textPrim.Get(), DWRITE_TEXT_ALIGNMENT_CENTER);
        drawTxt(m_fontSmall.Get(), L">", D2D1::RectF(r.right - pad - 18, r.top + 8, r.right - pad, r.top + 26), m_textSec.Get(), DWRITE_TEXT_ALIGNMENT_CENTER);
        static constexpr const wchar_t* kWk[7] = { L"日", L"一", L"二", L"三", L"四", L"五", L"六" };
        float cw = (r.right - r.left - pad * 2.0f) / 7.0f;
        for (int c = 0; c < 7; ++c) {
            drawTxt(m_fontSmall.Get(), kWk[c], D2D1::RectF(r.left + pad + c * cw, r.top + 26, r.left + pad + (c + 1) * cw, r.top + 40),
                    m_textSec.Get(), DWRITE_TEXT_ALIGNMENT_CENTER, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
        }
        int firstDow = lunar::GetDayOfWeek(m_calViewYear, m_calViewMonth, 1);
        int days = lunar::GetDaysInSolarMonth(m_calViewYear, m_calViewMonth);
        for (int d = 1; d <= days; ++d) {
            int slot = firstDow + d - 1;
            int row = slot / 7;
            int col = slot % 7;
            if (row >= 6) break;
            float dx = r.left + pad + col * cw;
            float dy = r.top + 41.0f + row * 15.0f;
            if (m_calViewYear == st.wYear && m_calViewMonth == st.wMonth && d == st.wDay) {
                ctx->FillRoundedRectangle(D2D1::RoundedRect(D2D1::RectF(dx, dy, dx + cw, dy + 14), 4, 4), m_accentBlue.Get());
            }
            wchar_t ds[4];
            std::swprintf(ds, _countof(ds), L"%d", d);
            drawTxt(m_fontSmall.Get(), ds, D2D1::RectF(dx, dy, dx + cw, dy + 14), m_textPrim.Get(),
                    DWRITE_TEXT_ALIGNMENT_CENTER, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
        }
        break;
    }
    case CardKind::FluidOrb: {
        float cx = (r.left + r.right) * 0.5f + std::sin(m_orbPhase) * 3.0f;
        float cy = r.top + 60.0f + std::cos(m_orbPhase * 0.8f) * 3.0f;
        float orbR = m_orbHovered ? 32.0f : 29.0f;
        D2D1_GRADIENT_STOP stops[3] = {
            { 0.0f, tokens::ArgbToD2D(tokens::kCyanAccent) },
            { 0.55f, tokens::ArgbToD2D(tokens::kElectricBlue) },
            { 1.0f, tokens::ArgbToD2D(tokens::kVioletAccent) }
        };
        ComPtr<ID2D1GradientStopCollection> gsc;
        ComPtr<ID2D1RadialGradientBrush> rbr;
        if (SUCCEEDED(ctx->CreateGradientStopCollection(stops, 3, &gsc)) &&
            SUCCEEDED(ctx->CreateRadialGradientBrush(
                D2D1::RadialGradientBrushProperties(D2D1::Point2F(cx - orbR * 0.25f, cy - orbR * 0.25f),
                                                    D2D1::Point2F(0, 0), orbR * 1.15f, orbR * 1.15f),
                gsc.Get(), &rbr)) && rbr) {
            ctx->FillEllipse(D2D1::Ellipse(D2D1::Point2F(cx, cy), orbR, orbR), rbr.Get());
        } else {
            ctx->FillEllipse(D2D1::Ellipse(D2D1::Point2F(cx, cy), orbR, orbR), m_accentViolet.Get());
        }
        bool active = (m_cfgPtr && m_cfgPtr->wallpaperEnabled && _wcsicmp(m_cfgPtr->wallpaperPreset, L"orbit-wave") == 0);
        drawTxt(m_fontBody.Get(), active ? L"流体桌面 · 开" : L"流体桌面 · 关",
                D2D1::RectF(r.left + 8, r.bottom - 38, r.right - 8, r.bottom - 12), m_textSec.Get(), DWRITE_TEXT_ALIGNMENT_CENTER);
        break;
    }
    case CardKind::QuickNotes: {
        drawTxt(m_fontTitle.Get(), L"速记便签", D2D1::RectF(r.left + pad, r.top + 12, r.right - pad, r.top + 34), m_textPrim.Get());
        float y = r.top + 38.0f;
        if (m_notes.empty()) {
            drawTxt(m_fontBody.Get(), L"暂无便签，点击新建或同步 GitHub", D2D1::RectF(r.left + pad, y, r.right - pad, y + 32), m_textSec.Get());
        } else {
            for (size_t i = 0; i < m_notes.size() && i < 3; ++i) {
                wchar_t buf[128]{};
                std::string line = m_notes[i].title.empty() ? m_notes[i].content : m_notes[i].title;
                json::Utf8ToWide(line.c_str(), line.size(), buf, _countof(buf));
                drawTxt(m_fontBody.Get(), buf, D2D1::RectF(r.left + pad, y, r.right - pad, y + 26), m_textSec.Get());
                y += 28.0f;
            }
        }
        break;
    }
    case CardKind::PhotoAlbum:
        if (!card.albumBmp && !card.albumImagePath.empty()) {
            card.albumBmp = LoadImageBitmap(card.albumImagePath.c_str(), ctx);
        }
        if (card.albumBmp) {
            D2D1_RECT_F imgRc = D2D1::RectF(r.left + 8, r.top + 8, r.right - 8, r.bottom - 8);
            ctx->DrawBitmap(card.albumBmp.Get(), imgRc, 1.0f, D2D1_BITMAP_INTERPOLATION_MODE_LINEAR);
        } else {
            drawTxt(m_fontTitle.Get(), L"相册卡片", D2D1::RectF(r.left + pad, r.top + 14, r.right - pad, r.top + 36), m_textPrim.Get());
            drawTxt(m_fontBody.Get(), L"点击选择相册图片", D2D1::RectF(r.left + pad, r.top + 48, r.right - pad, r.bottom - 14), m_textSec.Get());
        }
        break;
    case CardKind::HerdrQuota: {
        drawTxt(m_fontTitle.Get(), L"Herdr 配额", D2D1::RectF(r.left + pad, r.top + 12, r.right - pad, r.top + 34), m_textPrim.Get());
        if (!m_herdr.installed || m_herdr.quotas.empty()) {
            drawTxt(m_fontBody.Get(), m_herdr.installed ? L"暂无活跃配额数据" : L"未检测到本地 Herdr",
                    D2D1::RectF(r.left + pad, r.top + 46, r.right - pad, r.bottom - 14), m_textSec.Get());
        } else {
            float y = r.top + 42.0f;
            for (size_t i = 0; i < m_herdr.quotas.size() && i < 3; ++i) {
                wchar_t line[96];
                std::swprintf(line, _countof(line), L"%s: %d%% %s",
                              m_herdr.quotas[i].provider.c_str(), m_herdr.quotas[i].usedPercent, m_herdr.quotas[i].resetLabel.c_str());
                drawTxt(m_fontBody.Get(), line, D2D1::RectF(r.left + pad, y, r.right - pad, y + 24), m_textSec.Get());
                y += 28.0f;
            }
        }
        break;
    }
    case CardKind::HerdrAgents: {
        wchar_t hdr[64];
        std::swprintf(hdr, _countof(hdr), L"Herdr Agents · %.1f tok/s", m_herdr.totalTokensPerSec);
        drawTxt(m_fontTitle.Get(), hdr, D2D1::RectF(r.left + pad, r.top + 12, r.right - pad, r.top + 34), m_textPrim.Get());
        drawTxt(m_fontBody.Get(), m_herdr.agents.empty() ? L"当前无运行中 Agent" : L"Agent 实时流运行中",
                D2D1::RectF(r.left + pad, r.top + 46, r.right - pad, r.bottom - 14), m_accentGreen.Get());
        break;
    }
    case CardKind::CodingTokens: {
        drawTxt(m_fontTitle.Get(), L"Coding Tokens", D2D1::RectF(r.left + pad, r.top + 12, r.right - pad, r.top + 34), m_textPrim.Get());
        wchar_t line[128];
        std::swprintf(line, _countof(line), L"今日 %llu · 本月 %llu · 累计 %llu",
                      static_cast<unsigned long long>(m_coding.todayTokens),
                      static_cast<unsigned long long>(m_coding.monthTokens),
                      static_cast<unsigned long long>(m_coding.totalTokens));
        drawTxt(m_fontBody.Get(), line, D2D1::RectF(r.left + pad, r.top + 52, r.right - pad, r.bottom - 14), m_textSec.Get());
        break;
    }
    case CardKind::MagicCreator:
        drawTxt(m_fontTitle.Get(), L"✨ Magic Creator", D2D1::RectF(r.left + pad, r.top + 14, r.right - pad, r.top + 38), m_accentBlue.Get());
        drawTxt(m_fontBody.Get(), L"点击打开 Magic Studio 创建原生桌面组件", D2D1::RectF(r.left + pad, r.top + 52, r.right - pad, r.bottom - 14), m_textSec.Get());
        break;
    case CardKind::FileCard:
        drawTxt(m_fontTitle.Get(), card.title.c_str(), D2D1::RectF(r.left + pad, r.top + 12, r.right - pad, r.top + 34), m_textPrim.Get());
        drawTxt(m_fontSmall.Get(), L"点击展开收纳文件", D2D1::RectF(r.left + pad, r.top + 46, r.right - pad, r.bottom - 12), m_textSec.Get());
        break;
    case CardKind::MagicWidget:
        if (m_magicSvc && !card.magicWidgetId.empty()) {
            magic::MagicRenderNode tree{};
            std::string accentHex;
            magic::MagicHealth health = magic::MagicHealth::Healthy;
            if (m_magicSvc->TryBuildRenderSnapshot(card.magicWidgetId, NowUtcMs(), &tree, &accentHex, &health)) {
                if (health != magic::MagicHealth::Tripped) {
                    std::vector<magic::MagicHitTarget> localHits;
                    D2D1_RECT_F inner = D2D1::RectF(r.left + 12, r.top + 12, r.right - 12, r.bottom - 12);
                    magic::RenderMagicNodeTreeD2D(
                        ctx, m_fontTitle.Get(), m_fontBody.Get(), m_fontSmall.Get(),
                        tree, inner, magic::ParseHexColorArgb(accentHex), &localHits);
                    for (auto& h : localHits) {
                        m_magicHits.push_back(MagicClickZone{ card.magicWidgetId, std::move(h.nodeId), h.rectDip });
                    }
                } else {
                    drawTxt(m_fontBody.Get(), L"Magic 组件已隔离 · 点击重试",
                            D2D1::RectF(r.left + pad, r.top + 40, r.right - pad, r.bottom - 14), m_textSec.Get());
                }
            }
        }
        break;
    }
}

void WidgetsWindow::RenderIconHoverExpansion(ID2D1DeviceContext* ctx, const DesktopIconSlot& slot) noexcept {
    // v2.4.5 User Directive: Front-most unoccluded hover expansion showing complete label text
    // (and ZERO FullPath/.lnk TIPS tooltip per v2.4.6!)
    if (!slot.isTruncated || !m_fontSmall || !m_shared || !m_shared->dwriteFactory) return;
    const std::wstring& full = slot.item.displayName;
    if (full.empty()) return;

    ComPtr<IDWriteTextLayout> layout;
    if (FAILED(m_shared->dwriteFactory->CreateTextLayout(
            full.c_str(), static_cast<UINT32>(full.size()), m_fontSmall.Get(), 220.0f, 80.0f, &layout)) || !layout) {
        return;
    }
    DWRITE_TEXT_METRICS m{};
    layout->GetMetrics(&m);

    float cx = (slot.rectDip.left + slot.rectDip.right) * 0.5f;
    float pillW = (m.widthIncludingTrailingWhitespace < 76.0f ? 76.0f : m.widthIncludingTrailingWhitespace) + 16.0f;
    float pillH = m.height + 10.0f;
    float left = cx - pillW * 0.5f;
    if (left < 6.0f) left = 6.0f;
    if (left + pillW > m_logW - 6.0f) left = m_logW - 6.0f - pillW;
    float top = slot.rectDip.top + 58.0f;
    if (top + pillH > m_logH - 6.0f) top = m_logH - 6.0f - pillH;

    D2D1_ROUNDED_RECT pill{ D2D1::RectF(left, top, left + pillW, top + pillH), 8.0f, 8.0f };
    ctx->FillRoundedRectangle(pill, m_expandBg.Get());
    ctx->DrawRoundedRectangle(pill, m_orbHoverRim.Get(), 1.0f);
    m_fontSmall->SetTextAlignment(DWRITE_TEXT_ALIGNMENT_CENTER);
    ctx->DrawTextW(full.c_str(), static_cast<UINT32>(full.size()), m_fontSmall.Get(),
                   D2D1::RectF(left + 6, top + 4, left + pillW - 6, top + pillH - 4), m_textPrim.Get());
}

void WidgetsWindow::Render() noexcept {
    if (!m_cfgPtr || !m_cfgPtr->widgetsEnabled || !m_surface.IsValid()) return;
    ID2D1DeviceContext* ctx = m_surface.BeginDraw();
    if (!ctx) return;

    EnsureBrushes(ctx);
    ctx->Clear(D2D1::ColorF(0, 0, 0, 0));
    m_magicHits.clear();

    // Pass 1: Open micro-grid desktop icons (single-line '+' labels, NO FullPath tooltip)
    for (size_t i = 0; i < m_icons.size(); ++i) {
        auto& ic = m_icons[i];
        if (ic.pageId != m_currentPage) continue;
        bool hovered = (static_cast<int>(i) == m_hoveredIconIdx);
        if (hovered) {
            ctx->FillRoundedRectangle(D2D1::RoundedRect(ic.rectDip, 10.0f, 10.0f), m_hoverBg.Get());
        }
        if (!ic.iconBmp) {
            ic.iconBmp = ExtractShellIcon(ic.item.fullPath.c_str(), ctx);
        }
        float iconDip = m_cfgPtr ? static_cast<float>(m_cfgPtr->desktopZoneIconSize >= 36 && m_cfgPtr->desktopZoneIconSize <= 56 ? m_cfgPtr->desktopZoneIconSize : 48) : 48.0f;
        float halfIcon = iconDip * 0.46f;
        float cx = (ic.rectDip.left + ic.rectDip.right) * 0.5f;
        D2D1_RECT_F bmpRc = D2D1::RectF(cx - halfIcon, ic.rectDip.top + 8.0f, cx + halfIcon, ic.rectDip.top + 8.0f + halfIcon * 2.0f);
        if (ic.iconBmp) {
            ctx->DrawBitmap(ic.iconBmp.Get(), bmpRc);
        } else {
            ctx->DrawRoundedRectangle(D2D1::RoundedRect(bmpRc, 8, 8), m_cardRim.Get(), 1.2f);
        }
        if (m_fontSmall) {
            m_fontSmall->SetTextAlignment(DWRITE_TEXT_ALIGNMENT_CENTER);
            ctx->DrawTextW(ic.displaySingleLine.c_str(), static_cast<UINT32>(ic.displaySingleLine.size()),
                           m_fontSmall.Get(),
                           D2D1::RectF(ic.rectDip.left + 2, ic.rectDip.top + 58, ic.rectDip.right - 2, ic.rectDip.bottom - 4),
                           m_textPrim.Get());
        }
    }

    // Pass 2: Built-in & MagicWidget cards
    for (auto& card : m_cards) {
        if (!card.enabled) continue;
        if (card.pageId != m_currentPage && card.pageId != 0) continue;
        RenderCard(ctx, card);
    }

    // Pass 3 (Front-most unoccluded): Hover full-label expansion for truncated single-line '+' icon
    if (m_hoveredIconIdx >= 0 && static_cast<size_t>(m_hoveredIconIdx) < m_icons.size()) {
        RenderIconHoverExpansion(ctx, m_icons[static_cast<size_t>(m_hoveredIconIdx)]);
    }

    // Pass 4: Multi-page sliding pill indicator dots
    if (m_totalPages > 1 && m_cfgPtr && m_cfgPtr->desktopZonesEnabled && m_cfgPtr->hideNativeDesktopIcons) {
        float dotSpacing = 14.0f;
        float totalW = (m_totalPages - 1) * dotSpacing;
        float startX = (m_logW - totalW) * 0.5f;
        float dotY = m_logH - 96.0f;
        for (int p = 0; p < m_totalPages; ++p) {
            float dx = startX + p * dotSpacing;
            if (p == m_currentPage) {
                ctx->FillRoundedRectangle(D2D1::RoundedRect(D2D1::RectF(dx - 8.0f, dotY - 3.0f, dx + 8.0f, dotY + 3.0f), 3.0f, 3.0f),
                                          m_textPrim.Get());
            } else {
                ctx->FillEllipse(D2D1::Ellipse(D2D1::Point2F(dx, dotY), 3.0f, 3.0f), m_textSec.Get());
            }
        }
    }

    gfx::EndDrawStatus stDraw = m_surface.EndDraw();
    if (stDraw == gfx::EndDrawStatus::DeviceLost && !m_deviceLostPosted && m_notifyHwnd) {
        m_deviceLostPosted = true;
        PostMessageW(m_notifyHwnd, gfx::kMsgGraphicsDeviceLost, 0, 0);
    }
}

void WidgetsWindow::ReloadCardsAndIcons() noexcept {
    LoadCardsFromConfig();
    RefreshDesktopIcons();
    LayoutCardsAndIcons();
    Render();
}

void WidgetsWindow::SwitchPage(int delta) noexcept {
    if (m_totalPages <= 1) return;
    int next = m_currentPage + delta;
    if (next < 0) next = m_totalPages - 1;
    if (next >= m_totalPages) next = 0;
    if (next != m_currentPage) {
        m_currentPage = next;
        m_hoveredIconIdx = -1;
        Render();
    }
}

bool WidgetsWindow::RecreateSurface(gfx::SharedGfxDevice* shared) noexcept {
    m_shared = shared;
    m_deviceLostPosted = false;
    ReleaseBrushes();
    for (auto& ic : m_icons) ic.iconBmp.Reset();
    for (auto& c : m_cards) c.albumBmp.Reset();
    m_fontLarge.Reset();
    m_fontTitle.Reset();
    m_fontBody.Reset();
    m_fontSmall.Reset();
    if (shared && shared->dwriteFactory) {
        shared->dwriteFactory->CreateTextFormat(L"Segoe UI", nullptr, DWRITE_FONT_WEIGHT_BOLD,
            DWRITE_FONT_STYLE_NORMAL, DWRITE_FONT_STRETCH_NORMAL, 42.0f, L"zh-CN", &m_fontLarge);
        shared->dwriteFactory->CreateTextFormat(L"Segoe UI", nullptr, DWRITE_FONT_WEIGHT_SEMI_BOLD,
            DWRITE_FONT_STYLE_NORMAL, DWRITE_FONT_STRETCH_NORMAL, 14.0f, L"zh-CN", &m_fontTitle);
        shared->dwriteFactory->CreateTextFormat(L"Segoe UI", nullptr, DWRITE_FONT_WEIGHT_NORMAL,
            DWRITE_FONT_STYLE_NORMAL, DWRITE_FONT_STRETCH_NORMAL, 12.0f, L"zh-CN", &m_fontBody);
        shared->dwriteFactory->CreateTextFormat(L"Segoe UI", nullptr, DWRITE_FONT_WEIGHT_NORMAL,
            DWRITE_FONT_STYLE_NORMAL, DWRITE_FONT_STRETCH_NORMAL, 11.0f, L"zh-CN", &m_fontSmall);
    }
    if (!m_surface.Create(shared, m_hwnd, m_winW, m_winH, m_dpiScale)) return false;
    ReloadCardsAndIcons();
    return true;
}

bool WidgetsWindow::Create(HINSTANCE hInst, gfx::SharedGfxDevice* shared, HWND notifyHwnd, AppConfig* cfg,
                           magic::MagicWidgetService* magicSvc,
                           WallpaperChangedCallback onWallpaperChanged,
                           OpenStudioCallback onOpenStudio,
                           void* userCtx) noexcept {
    m_hInst = hInst;
    m_shared = shared;
    m_notifyHwnd = notifyHwnd;
    m_cfgPtr = cfg;
    m_magicSvc = magicSvc;
    m_onWallpaperChanged = onWallpaperChanged;
    m_onOpenStudio = onOpenStudio;
    m_userCtx = userCtx;

    SYSTEMTIME st{};
    GetLocalTime(&st);
    m_calViewYear = st.wYear;
    m_calViewMonth = st.wMonth;
    QueryGpuAdapterName();

    CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&m_wic));

    WNDCLASSEXW wc{};
    wc.cbSize = sizeof(wc);
    wc.lpfnWndProc = WndProc;
    wc.hInstance = hInst;
    wc.lpszClassName = L"TaoViewNativeWidgets";
    wc.hCursor = LoadCursorW(nullptr, IDC_ARROW);
    wc.style = CS_DBLCLKS;
    RegisterClassExW(&wc);

    m_dpiScale = static_cast<float>(GetDpiForSystem()) / 96.0f;
    m_hwnd = CreateWindowExW(
        WS_EX_NOREDIRECTIONBITMAP | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
        wc.lpszClassName, L"TaoView Widgets",
        WS_POPUP,
        0, 32, 352, 540,
        nullptr, nullptr, hInst, this);
    if (!m_hwnd) return false;

    UINT monDpi = GetDpiForWindow(m_hwnd);
    if (monDpi >= 96) m_dpiScale = static_cast<float>(monDpi) / 96.0f;

    m_metrics.Sample(); // Prime baseline GetSystemTimes sample before first render
    UpdatePlacementAndSurface(m_dpiScale);
    if (!RecreateSurface(shared)) return false;

    RequestWeatherRefresh(cfg->weatherCity);

    ApplyConfig(*cfg);
    return true;
}

void WidgetsWindow::ApplyConfig(const AppConfig& cfg) noexcept {
    if (!m_hwnd || !m_cfgPtr) return;
    *m_cfgPtr = cfg;
    const wchar_t* city = cfg.weatherCity[0] ? cfg.weatherCity : L"auto";
    if (_wcsicmp(city, m_lastWeatherCity.c_str()) != 0) {
        RequestWeatherRefresh(city);
    }
    UpdatePlacementAndSurface(m_dpiScale);
    ReloadCardsAndIcons();
    ShowWindow(m_hwnd, cfg.widgetsEnabled ? SW_SHOWNOACTIVATE : SW_HIDE);
    if (cfg.widgetsEnabled) {
        StartTimers();
        Render();
    } else {
        StopTimers();
    }
}

void WidgetsWindow::Destroy() noexcept {
    StopTimers();
    ReleaseBrushes();
    for (auto& ic : m_icons) ic.iconBmp.Reset();
    for (auto& c : m_cards) c.albumBmp.Reset();
    m_wic.Reset();
    m_fontLarge.Reset();
    m_fontTitle.Reset();
    m_fontBody.Reset();
    m_fontSmall.Reset();
    m_surface.Destroy();
    if (m_hwnd) {
        DestroyWindow(m_hwnd);
        m_hwnd = nullptr;
    }
}

LRESULT CALLBACK WidgetsWindow::WndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp) {
    if (msg == WM_NCCREATE) {
        auto* cs = reinterpret_cast<CREATESTRUCTW*>(lp);
        SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(cs->lpCreateParams));
        return TRUE;
    }
    auto* self = reinterpret_cast<WidgetsWindow*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
    if (!self) return DefWindowProcW(hwnd, msg, wp, lp);

    switch (msg) {
    case WM_WINDOWPOSCHANGING: {
        // DesktopLayer z-order lock: always remain behind normal app windows
        auto* pos = reinterpret_cast<WINDOWPOS*>(lp);
        if (pos) pos->hwndInsertAfter = HWND_BOTTOM;
        return 0;
    }
    case WM_DISPLAYCHANGE:
        self->UpdatePlacementAndSurface(self->m_dpiScale);
        return 0;
    case WM_DPICHANGED:
        self->UpdatePlacementAndSurface(static_cast<float>(HIWORD(wp)) / 96.0f);
        return 0;
    case kMsgWeatherReady: {
        auto* ws = reinterpret_cast<services::WeatherSnapshot*>(lp);
        if (ws) {
            self->m_weather = std::move(*ws);
            delete ws;
            self->Render();
        }
        return 0;
    }
    case WM_TIMER:
        if (wp == kClockTimerId) {
            self->ScheduleNextMinuteTick();
            self->Render();
        } else if (wp == kTeleTimerId) {
            self->SampleTelemetry();
        } else if (wp == kMagicTickTimerId) {
            if (self->m_magicSvc && self->m_magicSvc->TickCountdowns(NowUtcMs())) {
                self->Render();
            }
        } else if (wp == kAlbumTimerId) {
            bool changed = false;
            for (auto& c : self->m_cards) {
                if (c.kind == CardKind::PhotoAlbum && c.enabled && c.albumFiles.size() > 1) {
                    c.albumIndex = (c.albumIndex + 1) % static_cast<int>(c.albumFiles.size());
                    c.albumImagePath = c.albumFiles[static_cast<size_t>(c.albumIndex)];
                    c.albumBmp.Reset();
                    changed = true;
                }
            }
            if (changed) self->Render();
        } else if (wp == kOrbTimerId) {
            if (!self->m_orbHovered && GetTickCount64() >= self->m_orbAnimDeadlineTick) {
                KillTimer(hwnd, kOrbTimerId);
                self->m_orbAnimating = false;
                return 0;
            }
            self->m_orbPhase += 0.08f;
            self->Render();
        }
        return 0;
    case WM_MOUSEMOVE: {
        float dipX = static_cast<float>(static_cast<short>(LOWORD(lp))) / self->m_dpiScale;
        float dipY = static_cast<float>(static_cast<short>(HIWORD(lp))) / self->m_dpiScale;
        int ci = self->HitTestCardIndex(dipX, dipY);
        bool orb = (ci >= 0 && self->m_cards[static_cast<size_t>(ci)].kind == CardKind::FluidOrb);
        int ii = self->HitTestIconIndex(dipX, dipY);

        bool needRender = false;
        if (ii != self->m_hoveredIconIdx) {
            self->m_hoveredIconIdx = ii;
            needRender = true;
            if (ii >= 0) {
                TRACKMOUSEEVENT tme{ sizeof(tme), TME_LEAVE, hwnd, 0 };
                TrackMouseEvent(&tme);
            }
        }
        if (orb != self->m_orbHovered) {
            self->m_orbHovered = orb;
            if (orb) {
                TRACKMOUSEEVENT tme{ sizeof(tme), TME_LEAVE, hwnd, 0 };
                TrackMouseEvent(&tme);
                self->TriggerOrbPulse(1500);
            } else {
                self->TriggerOrbPulse(600);
            }
            needRender = true;
        }
        if (needRender) self->Render();
        return 0;
    }
    case WM_MOUSELEAVE: {
        bool needRender = false;
        if (self->m_hoveredIconIdx != -1) { self->m_hoveredIconIdx = -1; needRender = true; }
        if (self->m_orbHovered) { self->m_orbHovered = false; self->TriggerOrbPulse(600); needRender = true; }
        if (needRender) self->Render();
        return 0;
    }
    case WM_MOUSEWHEEL: {
        int delta = GET_WHEEL_DELTA_WPARAM(wp);
        if (self->m_totalPages > 1) {
            self->SwitchPage(delta < 0 ? 1 : -1);
        }
        return 0;
    }
    case WM_LBUTTONDBLCLK: {
        float dipX = static_cast<float>(static_cast<short>(LOWORD(lp))) / self->m_dpiScale;
        float dipY = static_cast<float>(static_cast<short>(HIWORD(lp))) / self->m_dpiScale;
        int ii = self->HitTestIconIndex(dipX, dipY);
        if (ii >= 0 && static_cast<size_t>(ii) < self->m_icons.size()) {
            desktop::OpenDesktopItem(self->m_icons[static_cast<size_t>(ii)].item.fullPath.c_str());
        }
        return 0;
    }
    case WM_LBUTTONUP: {
        float dipX = static_cast<float>(static_cast<short>(LOWORD(lp))) / self->m_dpiScale;
        float dipY = static_cast<float>(static_cast<short>(HIWORD(lp))) / self->m_dpiScale;

        // 1. Check MagicWidget interactive button hits first
        if (self->m_magicSvc) {
            for (const auto& hz : self->m_magicHits) {
                if (PtInRectF(hz.rectDip, dipX, dipY)) {
                    if (self->m_magicSvc->DispatchWidgetClick(hz.widgetId, hz.nodeId, NowUtcMs())) {
                        self->Render();
                    }
                    return 0;
                }
            }
        }

        // 2. Check built-in cards
        int ci = self->HitTestCardIndex(dipX, dipY);
        if (ci >= 0 && self->m_cfgPtr) {
            const auto& card = self->m_cards[static_cast<size_t>(ci)];
            if (card.kind == CardKind::FluidOrb) {
                self->TriggerOrbPulse(1200);
                bool isOrbit = self->m_cfgPtr->wallpaperEnabled &&
                               _wcsicmp(self->m_cfgPtr->wallpaperPreset, L"orbit-wave") == 0;
                if (isOrbit) {
                    self->m_cfgPtr->wallpaperEnabled = false;
                    SaveConfig(*self->m_cfgPtr);
                    if (self->m_onWallpaperChanged) self->m_onWallpaperChanged(self->m_userCtx, *self->m_cfgPtr);
                    self->Render();
                } else {
                    int ans = MessageBoxW(hwnd,
                        L"当前动态壁纸尚未启用（或正在使用自定义静态壁纸）。\n是否启用 Orbit Wave 动态壁纸？",
                        L"启用动态桌面", MB_YESNO | MB_ICONQUESTION);
                    if (ans == IDYES) {
                        self->m_cfgPtr->wallpaperEnabled = true;
                        std::wcscpy(self->m_cfgPtr->wallpaperPreset, L"orbit-wave");
                        SaveConfig(*self->m_cfgPtr);
                        if (self->m_onWallpaperChanged) self->m_onWallpaperChanged(self->m_userCtx, *self->m_cfgPtr);
                        self->Render();
                    }
                }
            } else if (card.kind == CardKind::MonthCalendar) {
                const auto& r = card.rectDip;
                if (dipY >= r.top + 6.0f && dipY <= r.top + 30.0f) {
                    if (dipX <= r.left + 38.0f) {
                        if (--self->m_calViewMonth < 1) { self->m_calViewMonth = 12; --self->m_calViewYear; }
                    } else if (dipX >= r.right - 38.0f) {
                        if (++self->m_calViewMonth > 12) { self->m_calViewMonth = 1; ++self->m_calViewYear; }
                    } else {
                        SYSTEMTIME st{}; GetLocalTime(&st);
                        self->m_calViewYear = st.wYear;
                        self->m_calViewMonth = st.wMonth;
                    }
                    self->Render();
                }
            } else if (card.kind == CardKind::RamSsd) {
                const auto& r = card.rectDip;
                if (dipY >= r.bottom - 42.0f) {
                    float midX = (r.left + r.right) * 0.5f;
                    wchar_t fb[48]{};
                    if (dipX < midX) {
                        int trimmed = 0; double freedMb = 0;
                        OptimizeMemoryWorkingSets(&trimmed, &freedMb);
                        std::swprintf(fb, _countof(fb), L"已释放 %.0f MB", freedMb);
                        self->m_ramActionFeedback = fb;
                        self->m_ramFeedbackUntilTick = GetTickCount64() + 4000;
                        self->SampleTelemetry();
                    } else {
                        int delFiles = 0; double freedMb = 0;
                        CleanTempAndRecycleBin(self->m_cfgPtr->cleanRecycleBinOnDiskClean, &delFiles, &freedMb);
                        std::swprintf(fb, _countof(fb), L"清理 %d 项 (%.1fM)", delFiles, freedMb);
                        self->m_ramActionFeedback = fb;
                        self->m_ramFeedbackUntilTick = GetTickCount64() + 4000;
                        self->SampleTelemetry();
                    }
                }
            } else if (card.kind == CardKind::QuickNotes) {
                if (OpenQuickNotesEditor(hwnd, self->m_hInst, &self->m_notes)) {
                    self->Render();
                }
            } else if (card.kind == CardKind::PhotoAlbum) {
                if (static_cast<size_t>(ci) < self->m_cards.size() && self->m_cards[static_cast<size_t>(ci)].albumFiles.size() > 1) {
                    auto& ac = self->m_cards[static_cast<size_t>(ci)];
                    ac.albumIndex = (ac.albumIndex + 1) % static_cast<int>(ac.albumFiles.size());
                    ac.albumImagePath = ac.albumFiles[static_cast<size_t>(ac.albumIndex)];
                    ac.albumBmp.Reset();
                    self->Render();
                    return 0;
                }
                wchar_t imgPath[512]{};
                OPENFILENAMEW ofn{};
                ofn.lStructSize = sizeof(ofn);
                ofn.hwndOwner = hwnd;
                ofn.lpstrFilter = L"图片文件 (*.png;*.jpg;*.jpeg;*.bmp;*.webp)\0*.png;*.jpg;*.jpeg;*.bmp;*.webp\0";
                ofn.lpstrFile = imgPath;
                ofn.nMaxFile = _countof(imgPath);
                ofn.Flags = OFN_FILEMUSTEXIST | OFN_PATHMUSTEXIST;
                if (GetOpenFileNameW(&ofn) && imgPath[0] && static_cast<size_t>(ci) < self->m_cards.size()) {
                    auto& ac = self->m_cards[static_cast<size_t>(ci)];
                    ac.albumFiles.clear();
                    ac.albumFolderPath.clear();
                    ac.albumImagePath = imgPath;
                    ac.albumBmp.Reset();
                    SaveAlbumPathToConfig(ac.id, "AlbumImagePath", imgPath);
                    self->Render();
                }
            } else if (card.kind == CardKind::FileCard) {
                OpenFileCardViewer(hwnd, self->m_hInst, card);
            } else if (card.kind == CardKind::MagicCreator && self->m_onOpenStudio) {
                self->m_onOpenStudio(self->m_userCtx);
            } else if (card.kind == CardKind::MagicWidget && self->m_magicSvc) {
                if (self->m_magicSvc->RetryIfTripped(card.magicWidgetId)) {
                    self->Render();
                }
            }
        }
        return 0;
    }
    case WM_RBUTTONUP: {
        float dipX = static_cast<float>(static_cast<short>(LOWORD(lp))) / self->m_dpiScale;
        float dipY = static_cast<float>(static_cast<short>(HIWORD(lp))) / self->m_dpiScale;
        POINT pt{};
        GetCursorPos(&pt);

        int ii = self->HitTestIconIndex(dipX, dipY);
        if (ii >= 0 && static_cast<size_t>(ii) < self->m_icons.size()) {
            const std::wstring path = self->m_icons[static_cast<size_t>(ii)].item.fullPath;
            const std::wstring curName = self->m_icons[static_cast<size_t>(ii)].item.displayName;
            HMENU menu = CreatePopupMenu();
            AppendMenuW(menu, MF_STRING, 2001, L"打开");
            AppendMenuW(menu, MF_STRING, 2002, L"在资源管理器中显示");
            AppendMenuW(menu, MF_STRING, 2005, L"重命名...");
            AppendMenuW(menu, MF_STRING, 2003, L"移至回收站");
            AppendMenuW(menu, MF_STRING, 2004, L"属性");
            SetForegroundWindow(hwnd);
            int cmd = TrackPopupMenu(menu, TPM_RETURNCMD | TPM_RIGHTBUTTON, pt.x, pt.y, 0, hwnd, nullptr);
            DestroyMenu(menu);
            if (cmd == 2001) desktop::OpenDesktopItem(path.c_str());
            else if (cmd == 2002) desktop::RevealDesktopItemInExplorer(path.c_str());
            else if (cmd == 2005) {
                std::wstring newName;
                if (PromptRenameDark(hwnd, self->m_hInst, curName, &newName)) {
                    if (desktop::RenameDesktopItem(path.c_str(), newName.c_str())) self->ReloadCardsAndIcons();
                }
            } else if (cmd == 2003) {
                if (desktop::DeleteDesktopItemToRecycleBin(path.c_str())) self->ReloadCardsAndIcons();
            } else if (cmd == 2004) desktop::ShowDesktopItemProperties(hwnd, path.c_str());
            return 0;
        }

        int ci = self->HitTestCardIndex(dipX, dipY);
        if (ci >= 0 && self->m_cards[static_cast<size_t>(ci)].kind == CardKind::RamSsd) {
            HMENU menu = CreatePopupMenu();
            AppendMenuW(menu, MF_STRING, 1001, L"一键内存优化");
            AppendMenuW(menu, MF_STRING, 1002, L"清理系统临时文件");
            AppendMenuW(menu, MF_STRING, 1003, L"打开任务管理器");
            SetForegroundWindow(hwnd);
            int cmd = TrackPopupMenu(menu, TPM_RETURNCMD | TPM_RIGHTBUTTON, pt.x, pt.y, 0, hwnd, nullptr);
            DestroyMenu(menu);
            if (cmd == 1001) { OptimizeMemoryWorkingSets(); self->SampleTelemetry(); }
            else if (cmd == 1002) { CleanTempAndRecycleBin(self->m_cfgPtr ? self->m_cfgPtr->cleanRecycleBinOnDiskClean : false); self->SampleTelemetry(); }
            else if (cmd == 1003) ShellExecuteW(nullptr, L"open", L"taskmgr.exe", nullptr, nullptr, SW_SHOWNORMAL);
            return 0;
        }
        if (ci >= 0 && self->m_cards[static_cast<size_t>(ci)].kind == CardKind::PhotoAlbum) {
            HMENU menu = CreatePopupMenu();
            AppendMenuW(menu, MF_STRING, 4001, L"选择相册文件夹（自动轮播）...");
            AppendMenuW(menu, MF_STRING, 4002, L"选择单张图片...");
            AppendMenuW(menu, MF_STRING, 4003, L"下一张照片");
            SetForegroundWindow(hwnd);
            int cmd = TrackPopupMenu(menu, TPM_RETURNCMD | TPM_RIGHTBUTTON, pt.x, pt.y, 0, hwnd, nullptr);
            DestroyMenu(menu);
            if (cmd == 4001) {
                wchar_t folder[512]{};
                if (PickFolderModern(hwnd, folder, _countof(folder))) {
                    auto& ac = self->m_cards[static_cast<size_t>(ci)];
                    ac.albumFolderPath = folder;
                    EnumerateAlbumFolderImages(folder, &ac.albumFiles);
                    ac.albumIndex = 0;
                    if (!ac.albumFiles.empty()) ac.albumImagePath = ac.albumFiles[0];
                    ac.albumBmp.Reset();
                    SaveAlbumPathToConfig(ac.id, "AlbumFolderPath", folder);
                    self->Render();
                }
            } else if (cmd == 4002) {
                wchar_t imgPath[512]{};
                OPENFILENAMEW ofn{};
                ofn.lStructSize = sizeof(ofn);
                ofn.hwndOwner = hwnd;
                ofn.lpstrFilter = L"图片文件 (*.png;*.jpg;*.jpeg;*.bmp;*.webp)\0*.png;*.jpg;*.jpeg;*.bmp;*.webp\0";
                ofn.lpstrFile = imgPath;
                ofn.nMaxFile = _countof(imgPath);
                ofn.Flags = OFN_FILEMUSTEXIST | OFN_PATHMUSTEXIST;
                if (GetOpenFileNameW(&ofn) && imgPath[0]) {
                    auto& ac = self->m_cards[static_cast<size_t>(ci)];
                    ac.albumFiles.clear();
                    ac.albumFolderPath.clear();
                    ac.albumImagePath = imgPath;
                    ac.albumBmp.Reset();
                    SaveAlbumPathToConfig(ac.id, "AlbumImagePath", imgPath);
                    self->Render();
                }
            } else if (cmd == 4003) {
                auto& ac = self->m_cards[static_cast<size_t>(ci)];
                if (ac.albumFiles.size() > 1) {
                    ac.albumIndex = (ac.albumIndex + 1) % static_cast<int>(ac.albumFiles.size());
                    ac.albumImagePath = ac.albumFiles[static_cast<size_t>(ac.albumIndex)];
                    ac.albumBmp.Reset();
                    self->Render();
                }
            }
            return 0;
        }

        // Empty canvas context menu
        HMENU menu = CreatePopupMenu();
        AppendMenuW(menu, MF_STRING, 3001, L"刷新桌面与组件");
        AppendMenuW(menu, MF_STRING, 3007, L"新建文件夹");
        AppendMenuW(menu, MF_STRING, 3008, L"新建文本文档");
        AppendMenuW(menu, MF_STRING, 3009, L"在此处打开终端");
        AppendMenuW(menu, MF_SEPARATOR, 0, nullptr);
        AppendMenuW(menu, MF_STRING, 3002, L"图标排序：按名称");
        AppendMenuW(menu, MF_STRING, 3003, L"图标排序：按修改时间");
        AppendMenuW(menu, MF_STRING, 3004, L"图标排序：按文件类型");
        AppendMenuW(menu, MF_SEPARATOR, 0, nullptr);
        AppendMenuW(menu, MF_STRING, 3005, L"打开 Magic Studio...");
        AppendMenuW(menu, MF_STRING, 3006, L"TaoView 设置中心...");
        AppendMenuW(menu, MF_STRING, 3010, (self->m_cfgPtr && self->m_cfgPtr->wallpaperEnabled) ? L"关闭动态壁纸" : L"开启动态壁纸");
        AppendMenuW(menu, MF_STRING, 3011, (self->m_cfgPtr && self->m_cfgPtr->hideNativeDesktopIcons) ? L"显示原生图标" : L"隐藏原生图标");
        AppendMenuW(menu, MF_SEPARATOR, 0, nullptr);
        AppendMenuW(menu, MF_STRING, 3012, L"安全退出并恢复原生桌面");
        SetForegroundWindow(hwnd);
        int cmd = TrackPopupMenu(menu, TPM_RETURNCMD | TPM_RIGHTBUTTON, pt.x, pt.y, 0, hwnd, nullptr);
        DestroyMenu(menu);
        if (cmd == 3001) self->ReloadCardsAndIcons();
        else if (cmd == 3007) { CreateUniqueDesktopEntry(true); self->ReloadCardsAndIcons(); }
        else if (cmd == 3008) { CreateUniqueDesktopEntry(false); self->ReloadCardsAndIcons(); }
        else if (cmd == 3009) {
            PWSTR desk = nullptr;
            if (SUCCEEDED(SHGetKnownFolderPath(FOLDERID_Desktop, 0, nullptr, &desk)) && desk) {
                ShellExecuteW(nullptr, L"open", L"wt.exe", L"-d .", desk, SW_SHOWNORMAL);
                CoTaskMemFree(desk);
            }
        }
        else if (cmd == 3002) { self->m_sortMode = desktop::DesktopSortMode::Default; self->ReloadCardsAndIcons(); }
        else if (cmd == 3003) { self->m_sortMode = desktop::DesktopSortMode::ModifiedDesc; self->ReloadCardsAndIcons(); }
        else if (cmd == 3004) { self->m_sortMode = desktop::DesktopSortMode::Category; self->ReloadCardsAndIcons(); }
        else if (cmd == 3005 && self->m_onOpenStudio) self->m_onOpenStudio(self->m_userCtx);
        else if (cmd == 3006 && self->m_notifyHwnd) PostMessageW(self->m_notifyHwnd, tray::kMsgAppCommand, static_cast<WPARAM>(tray::kCmdOpenSettings), 0);
        else if (cmd == 3010 && self->m_notifyHwnd) PostMessageW(self->m_notifyHwnd, tray::kMsgAppCommand, static_cast<WPARAM>(tray::kCmdToggleWallpaper), 0);
        else if (cmd == 3011 && self->m_notifyHwnd) PostMessageW(self->m_notifyHwnd, tray::kMsgAppCommand, static_cast<WPARAM>(tray::kCmdToggleNativeIcons), 0);
        else if (cmd == 3012 && self->m_notifyHwnd) PostMessageW(self->m_notifyHwnd, tray::kMsgAppCommand, static_cast<WPARAM>(tray::kCmdExit), 0);
        return 0;
    }
    }
    return DefWindowProcW(hwnd, msg, wp, lp);
}

} // namespace tao::widgets
