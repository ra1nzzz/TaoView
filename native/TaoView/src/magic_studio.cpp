#include "magic_studio.h"
#include "config.h"
#include "json_value.h"
#include <dwmapi.h>
#include <cstdio>

namespace tao::magic {

namespace {

constexpr int kIdListInstalled = 301;
constexpr int kIdCmbTemplate = 302;
constexpr int kIdBtnLoadTpl = 303;
constexpr int kIdBtnValidate = 304;
constexpr int kIdBtnInstall = 305;
constexpr int kIdBtnDelete = 306;
constexpr int kIdBtnRetry = 307;

const char* kTemplatePomodoro =
"{\n"
"  \"schemaVersion\": \"magic-widget-v1\",\n"
"  \"title\": \"番茄专注\",\n"
"  \"icon\": \"timer\",\n"
"  \"sizePreset\": \"17x8\",\n"
"  \"accentColor\": \"#FF5E5B\",\n"
"  \"state\": {\n"
"    \"pomo\": { \"type\": \"timer\", \"mode\": \"countdown\", \"durationSeconds\": 1500 },\n"
"    \"done\": { \"type\": \"number\", \"default\": 0 }\n"
"  },\n"
"  \"root\": {\n"
"    \"type\": \"hstack\", \"gap\": 10,\n"
"    \"children\": [\n"
"      { \"type\": \"progressRing\", \"size\": 88, \"value\": { \"expr\": \"duration(state.pomo) - remaining(state.pomo)\" }, \"max\": { \"expr\": \"duration(state.pomo)\" }, \"centerText\": { \"expr\": \"formatDuration(remaining(state.pomo))\" }, \"subtext\": { \"expr\": \"isRunning(state.pomo) ? '专注中' : '25分钟'\" } },\n"
"      { \"type\": \"vstack\", \"grow\": 1, \"gap\": 6, \"children\": [\n"
"        { \"type\": \"text\", \"text\": \"番茄专注\", \"role\": \"heading\" },\n"
"        { \"type\": \"badge\", \"text\": { \"expr\": \"state.done + ' 轮完成'\" }, \"tone\": \"accent\" },\n"
"        { \"type\": \"hstack\", \"gap\": 6, \"children\": [\n"
"          { \"id\": \"btnToggle\", \"type\": \"button\", \"variant\": \"primary\", \"label\": { \"expr\": \"isRunning(state.pomo) ? '暂停' : '开始'\" }, \"onClick\": [{ \"op\": \"timerToggle\", \"target\": \"pomo\" }] },\n"
"          { \"id\": \"btnReset\", \"type\": \"button\", \"variant\": \"subtle\", \"label\": \"重置\", \"onClick\": [{ \"op\": \"timerReset\", \"target\": \"pomo\" }] }\n"
"        ] }\n"
"      ] }\n"
"    ]\n"
"  }\n"
"}";

const char* kTemplateWater =
"{\n"
"  \"schemaVersion\": \"magic-widget-v1\",\n"
"  \"title\": \"每日喝水\",\n"
"  \"icon\": \"coffee\",\n"
"  \"sizePreset\": \"8x8\",\n"
"  \"accentColor\": \"#28B5F5\",\n"
"  \"state\": { \"cups\": { \"type\": \"number\", \"default\": 0 } },\n"
"  \"root\": {\n"
"    \"type\": \"vstack\", \"gap\": 6,\n"
"    \"children\": [\n"
"      { \"type\": \"text\", \"text\": \"每日喝水\", \"role\": \"heading\" },\n"
"      { \"type\": \"text\", \"text\": { \"expr\": \"'已喝 ' + state.cups + ' / 8 杯'\" }, \"tone\": \"accent\" },\n"
"      { \"type\": \"progressBar\", \"value\": { \"expr\": \"state.cups\" }, \"max\": 8, \"tone\": \"accent\" },\n"
"      { \"id\": \"btnDrink\", \"type\": \"button\", \"variant\": \"primary\", \"label\": \"+1 杯\", \"onClick\": [{ \"op\": \"increment\", \"target\": \"cups\", \"by\": 1 }] }\n"
"    ]\n"
"  }\n"
"}";

} // namespace

bool MagicStudioWindow::ShowOrFocus(HINSTANCE hInst, MagicWidgetService* svc, MagicInstalledCallback onChanged, void* ctx) noexcept {
    m_hInst = hInst;
    m_svc = svc;
    m_onChanged = onChanged;
    m_ctx = ctx;

    if (m_hwnd && IsWindow(m_hwnd)) {
        RefreshInstalledList();
        ShowWindow(m_hwnd, SW_SHOW);
        SetForegroundWindow(m_hwnd);
        return true;
    }

    WNDCLASSEXW wc{};
    wc.cbSize = sizeof(wc);
    wc.lpfnWndProc = WndProc;
    wc.hInstance = hInst;
    wc.lpszClassName = L"TaoViewMagicStudio";
    wc.hCursor = LoadCursorW(nullptr, IDC_ARROW);
    wc.hIcon = LoadIconW(hInst, MAKEINTRESOURCEW(101));
    wc.hIconSm = wc.hIcon;
    RegisterClassExW(&wc);

    m_dpiScale = static_cast<float>(GetDpiForSystem()) / 96.0f;
    if (m_dpiScale < 0.75f) m_dpiScale = 1.0f;
    auto px = [this](int dip) noexcept { return static_cast<int>(dip * m_dpiScale + 0.5f); };

    m_bgBrush = CreateSolidBrush(RGB(13, 17, 30));
    m_fontTitle = CreateFontW(-px(17), 0, 0, 0, FW_SEMIBOLD, FALSE, FALSE, FALSE, DEFAULT_CHARSET, 0, 0, CLEARTYPE_QUALITY, 0, L"Segoe UI");
    m_fontBody = CreateFontW(-px(13), 0, 0, 0, FW_NORMAL, FALSE, FALSE, FALSE, DEFAULT_CHARSET, 0, 0, CLEARTYPE_QUALITY, 0, L"Segoe UI");
    m_fontMono = CreateFontW(-px(12), 0, 0, 0, FW_NORMAL, FALSE, FALSE, FALSE, DEFAULT_CHARSET, 0, 0, CLEARTYPE_QUALITY, 0, L"Consolas");

    int winW = px(760);
    int winH = px(560);
    int winX = CW_USEDEFAULT, winY = CW_USEDEFAULT;
    HMONITOR mon = MonitorFromPoint(POINT{ 0, 0 }, MONITOR_DEFAULTTOPRIMARY);
    MONITORINFO mi{};
    mi.cbSize = sizeof(mi);
    if (GetMonitorInfoW(mon, &mi)) {
        winX = mi.rcWork.left + ((mi.rcWork.right - mi.rcWork.left) - winW) / 2;
        winY = mi.rcWork.top + ((mi.rcWork.bottom - mi.rcWork.top) - winH) / 2;
    }

    m_hwnd = CreateWindowExW(
        0, wc.lpszClassName, L"TaoView Magic Studio — 魔法组件工作台",
        WS_OVERLAPPED | WS_CAPTION | WS_SYSMENU | WS_MINIMIZEBOX,
        winX, winY, winW, winH,
        nullptr, nullptr, hInst, this);
    if (!m_hwnd) return false;

    BOOL darkMode = TRUE;
    DwmSetWindowAttribute(m_hwnd, 20 /* DWMWA_USE_IMMERSIVE_DARK_MODE */, &darkMode, sizeof(darkMode));

    CreateControls();
    RefreshInstalledList();
    LoadBuiltinTemplate(0);
    ShowWindow(m_hwnd, SW_SHOW);
    SetForegroundWindow(m_hwnd);
    return true;
}

void MagicStudioWindow::CreateControls() noexcept {
    auto px = [this](int dip) noexcept { return static_cast<int>(dip * m_dpiScale + 0.5f); };
    auto mk = [&](const wchar_t* cls, const wchar_t* txt, DWORD style, int x, int y, int w, int h, int id, HFONT f) -> HWND {
        HWND c = CreateWindowExW(0, cls, txt, WS_CHILD | WS_VISIBLE | style, px(x), px(y), px(w), px(h), m_hwnd,
                                 reinterpret_cast<HMENU>(static_cast<INT_PTR>(id)), m_hInst, nullptr);
        if (c && f) SendMessageW(c, WM_SETFONT, reinterpret_cast<WPARAM>(f), TRUE);
        return c;
    };

    mk(L"STATIC", L"Magic Studio · 声明式原生组件工作台", 0, 18, 14, 420, 26, 0, m_fontTitle);
    mk(L"STATIC", L"已安装组件", 0, 18, 50, 200, 20, 0, m_fontBody);
    m_lstInstalled = mk(L"LISTBOX", L"", WS_BORDER | WS_VSCROLL | LBS_NOTIFY, 18, 74, 210, 360, kIdListInstalled, m_fontBody);
    mk(L"BUTTON", L"重试恢复", BS_PUSHBUTTON, 18, 444, 100, 30, kIdBtnRetry, m_fontBody);
    mk(L"BUTTON", L"删除选中", BS_PUSHBUTTON, 128, 444, 100, 30, kIdBtnDelete, m_fontBody);

    mk(L"STATIC", L"模板:", 0, 246, 50, 48, 22, 0, m_fontBody);
    m_cmbTemplate = mk(L"COMBOBOX", L"", CBS_DROPDOWNLIST | WS_VSCROLL, 294, 46, 180, 120, kIdCmbTemplate, m_fontBody);
    SendMessageW(m_cmbTemplate, CB_ADDSTRING, 0, reinterpret_cast<LPARAM>(L"番茄专注 (19x9)"));
    SendMessageW(m_cmbTemplate, CB_ADDSTRING, 0, reinterpret_cast<LPARAM>(L"每日喝水 (9x9)"));
    SendMessageW(m_cmbTemplate, CB_SETCURSEL, 0, 0);
    mk(L"BUTTON", L"载入模板", BS_PUSHBUTTON, 484, 46, 84, 26, kIdBtnLoadTpl, m_fontBody);

    m_edtManifest = mk(L"EDIT", L"", WS_BORDER | WS_VSCROLL | WS_HSCROLL | ES_MULTILINE | ES_AUTOVSCROLL | ES_AUTOHSCROLL | ES_WANTRETURN,
                       246, 78, 486, 356, 0, m_fontMono);

    mk(L"BUTTON", L"校验 Manifest", BS_PUSHBUTTON, 246, 444, 116, 30, kIdBtnValidate, m_fontBody);
    mk(L"BUTTON", L"安装到桌面", BS_DEFPUSHBUTTON, 372, 444, 124, 30, kIdBtnInstall, m_fontBody);
    m_lblStatus = mk(L"STATIC", L"就绪", 0, 18, 486, 710, 24, 0, m_fontBody);
}

void MagicStudioWindow::RefreshInstalledList() noexcept {
    if (!m_lstInstalled || !m_svc) return;
    SendMessageW(m_lstInstalled, LB_RESETCONTENT, 0, 0);
    m_displayedIds.clear();
    auto summaries = m_svc->SnapshotSummaries();
    for (const auto& rec : summaries) {
        wchar_t titleW[128]{};
        json::Utf8ToWide(rec.title.c_str(), rec.title.size(), titleW, _countof(titleW));
        const wchar_t* tag = (rec.health == MagicHealth::Tripped) ? L" [已熔断]" : L"";
        wchar_t row[160];
        std::swprintf(row, _countof(row), L"%s%s", titleW, tag);
        SendMessageW(m_lstInstalled, LB_ADDSTRING, 0, reinterpret_cast<LPARAM>(row));
        m_displayedIds.push_back(rec.id);
    }
}

void MagicStudioWindow::LoadBuiltinTemplate(int idx) noexcept {
    if (!m_edtManifest) return;
    const char* tpl = (idx == 1) ? kTemplateWater : kTemplatePomodoro;
    // Win32 multiline EDIT controls require CRLF (\r\n) line breaks
    std::string crlf;
    crlf.reserve(std::strlen(tpl) + 64);
    for (const char* p = tpl; *p; ++p) {
        if (*p == '\n') crlf += "\r\n";
        else if (*p != '\r') crlf.push_back(*p);
    }
    wchar_t wbuf[8192]{};
    if (json::Utf8ToWide(crlf.c_str(), crlf.size(), wbuf, _countof(wbuf))) {
        SetWindowTextW(m_edtManifest, wbuf);
    }
}

void MagicStudioWindow::InstallCurrentManifest() noexcept {
    if (!m_edtManifest || !m_svc) return;
    int len = GetWindowTextLengthW(m_edtManifest);
    if (len <= 0 || len > 65536) return;
    std::wstring wtxt(static_cast<size_t>(len), L'\0');
    GetWindowTextW(m_edtManifest, wtxt.data(), len + 1);
    std::string utf8;
    json::WideToUtf8(wtxt.c_str(), &utf8);

    std::string wid, err;
    MagicOutcome oc = m_svc->InstallManifest(utf8, &wid, &err);
    if (oc == MagicOutcome::Ok) {
        wchar_t dir[MAX_PATH]{};
        if (GetConfigDirectory(dir, MAX_PATH)) {
            m_svc->SelfHealOrphanDesktopCards(dir);
        }
        RefreshInstalledList();
        SetWindowTextW(m_lblStatus, L"安装成功！已自动添加到桌面微网格。");
        if (m_onChanged) m_onChanged(m_ctx);
    } else {
        wchar_t errW[256]{};
        json::Utf8ToWide(err.c_str(), err.size(), errW, _countof(errW));
        wchar_t msg[320];
        std::swprintf(msg, _countof(msg), L"校验/安装失败: %s", errW);
        SetWindowTextW(m_lblStatus, msg);
    }
}

void MagicStudioWindow::Destroy() noexcept {
    if (m_hwnd) { DestroyWindow(m_hwnd); m_hwnd = nullptr; }
    if (m_fontTitle) { DeleteObject(m_fontTitle); m_fontTitle = nullptr; }
    if (m_fontBody) { DeleteObject(m_fontBody); m_fontBody = nullptr; }
    if (m_fontMono) { DeleteObject(m_fontMono); m_fontMono = nullptr; }
    if (m_bgBrush) { DeleteObject(m_bgBrush); m_bgBrush = nullptr; }
}

LRESULT CALLBACK MagicStudioWindow::WndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp) {
    if (msg == WM_NCCREATE) {
        auto* cs = reinterpret_cast<CREATESTRUCTW*>(lp);
        SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(cs->lpCreateParams));
        return TRUE;
    }
    auto* self = reinterpret_cast<MagicStudioWindow*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
    if (!self) return DefWindowProcW(hwnd, msg, wp, lp);

    switch (msg) {
    case WM_CTLCOLORSTATIC: {
        HDC hdc = reinterpret_cast<HDC>(wp);
        SetTextColor(hdc, RGB(236, 240, 248));
        SetBkColor(hdc, RGB(13, 17, 30));
        return reinterpret_cast<LRESULT>(self->m_bgBrush);
    }
    case WM_ERASEBKGND: {
        RECT rc{};
        GetClientRect(hwnd, &rc);
        FillRect(reinterpret_cast<HDC>(wp), &rc, self->m_bgBrush);
        return 1;
    }
    case WM_COMMAND: {
        int id = LOWORD(wp);
        if (id == kIdBtnLoadTpl) {
            int sel = static_cast<int>(SendMessageW(self->m_cmbTemplate, CB_GETCURSEL, 0, 0));
            self->LoadBuiltinTemplate(sel);
        } else if (id == kIdBtnValidate) {
            int len = GetWindowTextLengthW(self->m_edtManifest);
            std::wstring wtxt(static_cast<size_t>(len > 0 ? len : 0), L'\0');
            if (len > 0) GetWindowTextW(self->m_edtManifest, wtxt.data(), len + 1);
            std::string utf8;
            json::WideToUtf8(wtxt.c_str(), &utf8);
            auto vr = ValidateAndCompileManifest(utf8, GenerateWidgetIdHex());
            if (vr.outcome == MagicOutcome::Ok) {
                SetWindowTextW(self->m_lblStatus, L"Manifest 校验通过！(schemaVersion=magic-widget-v1)");
            } else {
                wchar_t errW[256]{};
                json::Utf8ToWide(vr.errorMessage.c_str(), vr.errorMessage.size(), errW, _countof(errW));
                SetWindowTextW(self->m_lblStatus, errW);
            }
        } else if (id == kIdBtnInstall) {
            self->InstallCurrentManifest();
        } else if (id == kIdBtnDelete && self->m_svc) {
            int sel = static_cast<int>(SendMessageW(self->m_lstInstalled, LB_GETCURSEL, 0, 0));
            if (sel >= 0 && static_cast<size_t>(sel) < self->m_displayedIds.size()) {
                std::string wid = self->m_displayedIds[static_cast<size_t>(sel)];
                self->m_svc->RemoveWidget(wid);
                self->RefreshInstalledList();
                SetWindowTextW(self->m_lblStatus, L"已移除选中的 Magic 组件。");
                if (self->m_onChanged) self->m_onChanged(self->m_ctx);
            }
        } else if (id == kIdBtnRetry && self->m_svc) {
            int sel = static_cast<int>(SendMessageW(self->m_lstInstalled, LB_GETCURSEL, 0, 0));
            if (sel >= 0 && static_cast<size_t>(sel) < self->m_displayedIds.size()) {
                std::string wid = self->m_displayedIds[static_cast<size_t>(sel)];
                self->m_svc->RetryTrippedWidget(wid);
                self->RefreshInstalledList();
                SetWindowTextW(self->m_lblStatus, L"已重置熔断状态。");
                if (self->m_onChanged) self->m_onChanged(self->m_ctx);
            }
        }
        return 0;
    }
    case WM_CLOSE:
        ShowWindow(hwnd, SW_HIDE);
        return 0;
    }
    return DefWindowProcW(hwnd, msg, wp, lp);
}

} // namespace tao::magic
