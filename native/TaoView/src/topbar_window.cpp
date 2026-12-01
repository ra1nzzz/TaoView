#include "topbar_window.h"
#include "tokens.h"
#include <cstdio>

using Microsoft::WRL::ComPtr;

namespace tao::topbar {

TopBarWindow* TopBarWindow::s_instance = nullptr;

namespace {
constexpr UINT_PTR kClockTimerId = 20;
constexpr UINT_PTR kTeleTimerId = 21;
} // namespace

void TopBarWindow::ScheduleNextMinuteTick() noexcept {
    SYSTEMTIME st{};
    GetLocalTime(&st);
    UINT ms = static_cast<UINT>((60 - st.wSecond) * 1000 + 50);
    if (ms < 250) ms = 250;
    SetTimer(m_hwnd, kClockTimerId, ms, nullptr);
}

void TopBarWindow::UpdateForegroundTitle() noexcept {
    HWND fg = GetForegroundWindow();
    if (fg && fg != m_hwnd) {
        wchar_t buf[128]{};
        if (GetWindowTextW(fg, buf, _countof(buf)) > 0) {
            std::wcsncpy(m_activeTitle, buf, _countof(m_activeTitle) - 1);
            m_activeTitle[_countof(m_activeTitle) - 1] = L'\0';
        }
    }
    Render();
}

void TopBarWindow::SampleTelemetry() noexcept {
    FILETIME ftIdle{}, ftKernel{}, ftUser{};
    if (GetSystemTimes(&ftIdle, &ftKernel, &ftUser)) {
        auto toU64 = [](const FILETIME& ft) noexcept {
            return (static_cast<ULONGLONG>(ft.dwHighDateTime) << 32) | ft.dwLowDateTime;
        };
        ULONGLONG idle = toU64(ftIdle);
        ULONGLONG kernel = toU64(ftKernel);
        ULONGLONG user = toU64(ftUser);
        if (m_prevKernel != 0) {
            ULONGLONG sys = (kernel - m_prevKernel) + (user - m_prevUser);
            ULONGLONG idl = idle - m_prevIdle;
            if (sys > 0) {
                int pct = static_cast<int>(((sys - idl) * 100ULL) / sys);
                m_cpuPct = (pct < 0) ? 0 : (pct > 100 ? 100 : pct);
            }
        }
        m_prevIdle = idle;
        m_prevKernel = kernel;
        m_prevUser = user;
    }
    MEMORYSTATUSEX ms{};
    ms.dwLength = sizeof(ms);
    if (GlobalMemoryStatusEx(&ms)) {
        m_ramPct = static_cast<int>(ms.dwMemoryLoad);
    }
    Render();
}

void TopBarWindow::Render() noexcept {
    if (!m_cfg.topBarEnabled) return;
    ID2D1DeviceContext* ctx = m_surface.BeginDraw();
    if (!ctx) return;

    float logW = static_cast<float>(m_winW) / m_dpiScale;
    float logH = tokens::kTopBarHeightDip;
    ctx->Clear(D2D1::ColorF(0, 0, 0, 0));

    ComPtr<ID2D1SolidColorBrush> bgBrush, lineBrush, textBrush, dimBrush, accentBrush;
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(0xC8090C16u), &bgBrush);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(0x28FFFFFFu), &lineBrush);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(tokens::kTextPrimary), &textBrush);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(tokens::kTextSecondary), &dimBrush);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(tokens::kElectricBlue), &accentBrush);

    ctx->FillRectangle(D2D1::RectF(0, 0, logW, logH), bgBrush.Get());
    ctx->DrawLine(D2D1::Point2F(0, logH - 0.5f), D2D1::Point2F(logW, logH - 0.5f), lineBrush.Get(), 1.0f);

    if (m_font) {
        m_font->SetTextAlignment(DWRITE_TEXT_ALIGNMENT_LEADING);
        ctx->DrawTextW(L"TaoView", 7, m_font.Get(), D2D1::RectF(16, 4, 100, logH - 4), accentBrush.Get());
        ctx->DrawTextW(m_activeTitle, static_cast<UINT32>(std::wcslen(m_activeTitle)),
                       m_font.Get(), D2D1::RectF(96, 4, logW * 0.55f, logH - 4), textBrush.Get());

        SYSTEMTIME st{};
        GetLocalTime(&st);
        wchar_t rightBuf[96];
        std::swprintf(rightBuf, _countof(rightBuf), L"CPU %d%%   RAM %d%%   %02d:%02d",
                      m_cpuPct, m_ramPct, st.wHour, st.wMinute);
        m_font->SetTextAlignment(DWRITE_TEXT_ALIGNMENT_TRAILING);
        ctx->DrawTextW(rightBuf, static_cast<UINT32>(std::wcslen(rightBuf)),
                       m_font.Get(), D2D1::RectF(logW * 0.55f, 4, logW - 16, logH - 4), dimBrush.Get());
    }
    m_surface.EndDraw();
}

void CALLBACK TopBarWindow::ForeEventProc(HWINEVENTHOOK, DWORD, HWND, LONG, LONG, DWORD, DWORD) {
    if (s_instance && s_instance->m_hwnd) {
        PostMessageW(s_instance->m_hwnd, WM_APP + 2, 0, 0);
    }
}

bool TopBarWindow::Create(HINSTANCE hInst, gfx::SharedGfxDevice* shared, const AppConfig& cfg) noexcept {
    s_instance = this;
    m_shared = shared;
    m_cfg = cfg;

    WNDCLASSEXW wc{};
    wc.cbSize = sizeof(wc);
    wc.lpfnWndProc = WndProc;
    wc.hInstance = hInst;
    wc.lpszClassName = L"TaoViewNativeTopBar";
    wc.hCursor = LoadCursorW(nullptr, IDC_ARROW);
    RegisterClassExW(&wc);

    HMONITOR mon = MonitorFromPoint(POINT{ 0, 0 }, MONITOR_DEFAULTTOPRIMARY);
    MONITORINFO mi{};
    mi.cbSize = sizeof(mi);
    GetMonitorInfoW(mon, &mi);
    m_dpiScale = static_cast<float>(GetDpiForSystem()) / 96.0f;
    m_winW = mi.rcMonitor.right - mi.rcMonitor.left;
    m_winH = static_cast<int>(tokens::kTopBarHeightDip * m_dpiScale);

    m_hwnd = CreateWindowExW(
        WS_EX_NOREDIRECTIONBITMAP | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
        wc.lpszClassName, L"TaoView TopBar",
        WS_POPUP,
        mi.rcMonitor.left, mi.rcMonitor.top, m_winW, m_winH,
        nullptr, nullptr, hInst, this);
    if (!m_hwnd) return false;
    if (!m_surface.Create(shared, m_hwnd, m_winW, m_winH, m_dpiScale)) return false;

    if (shared && shared->dwriteFactory) {
        shared->dwriteFactory->CreateTextFormat(
            L"Segoe UI", nullptr, DWRITE_FONT_WEIGHT_SEMI_BOLD, DWRITE_FONT_STYLE_NORMAL,
            DWRITE_FONT_STRETCH_NORMAL, 12.5f, L"zh-CN", &m_font);
        if (m_font) m_font->SetParagraphAlignment(DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
    }

    m_hook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, nullptr,
                             ForeEventProc, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
    SetTimer(m_hwnd, kTeleTimerId, 2000, nullptr);
    ScheduleNextMinuteTick();
    SampleTelemetry();
    UpdateForegroundTitle();
    ApplyConfig(cfg);
    return true;
}

void TopBarWindow::ApplyConfig(const AppConfig& cfg) noexcept {
    m_cfg = cfg;
    if (!m_hwnd) return;
    ShowWindow(m_hwnd, cfg.topBarEnabled ? SW_SHOWNOACTIVATE : SW_HIDE);
    if (cfg.topBarEnabled) Render();
}

void TopBarWindow::Destroy() noexcept {
    if (m_hook) { UnhookWinEvent(m_hook); m_hook = nullptr; }
    m_font.Reset();
    m_surface.Destroy();
    if (m_hwnd) {
        KillTimer(m_hwnd, kClockTimerId);
        KillTimer(m_hwnd, kTeleTimerId);
        DestroyWindow(m_hwnd);
        m_hwnd = nullptr;
    }
    s_instance = nullptr;
}

LRESULT CALLBACK TopBarWindow::WndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp) {
    if (msg == WM_NCCREATE) {
        auto* cs = reinterpret_cast<CREATESTRUCTW*>(lp);
        SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(cs->lpCreateParams));
        return TRUE;
    }
    auto* self = reinterpret_cast<TopBarWindow*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
    if (!self) return DefWindowProcW(hwnd, msg, wp, lp);

    if (msg == WM_APP + 2) {
        self->UpdateForegroundTitle();
        return 0;
    }
    if (msg == WM_TIMER) {
        if (wp == kClockTimerId) {
            self->ScheduleNextMinuteTick();
            self->Render();
        } else if (wp == kTeleTimerId) {
            self->SampleTelemetry();
        }
        return 0;
    }
    return DefWindowProcW(hwnd, msg, wp, lp);
}

} // namespace tao::topbar
