#include "topbar_window.h"
#include "window_identity.h"
#include "lunar_calendar.h"
#include "tokens.h"
#include "tray_icon.h"
#include <shellapi.h>
#include <cmath>
#include <cstdio>
#include <cstring>

using Microsoft::WRL::ComPtr;

namespace tao::topbar {

TopBarWindow* TopBarWindow::s_instance = nullptr;

namespace {
constexpr UINT_PTR kClockTimerId = 20;
constexpr UINT_PTR kTeleTimerId = 21;
constexpr UINT_PTR kHwTimerId = 22;
} // namespace

void TopBarWindow::OnPopupAction(void* ctx, int actionId) noexcept {
    auto* self = static_cast<TopBarWindow*>(ctx);
    if (!self) return;
    if (actionId == 2) {
        self->SampleHardwareStatus();
        if (!self->m_fullscreenYielded) self->Render();
        return;
    }
    if (!self->m_notifyHwnd) return;
    UINT cmd = 0;
    switch (actionId) {
    case 1: cmd = tray::kCmdOpenSettings; break;
    case 10: cmd = tray::kCmdOpenMagicStudio; break;
    case 11: cmd = tray::kCmdToggleWidgets; break;
    case 12: cmd = tray::kCmdToggleWallpaper; break;
    case 13: cmd = tray::kCmdToggleNativeIcons; break;
    case 14: cmd = tray::kCmdReattachLayers; break;
    case 15: cmd = tray::kCmdExit; break;
    default: break;
    }
    if (cmd != 0) {
        PostMessageW(self->m_notifyHwnd, tray::kMsgAppCommand, static_cast<WPARAM>(cmd), 0);
    }
}

void TopBarWindow::SetMagicTopBarSummary(const wchar_t* text) noexcept {
    if (!text) m_magicSummary[0] = L'\0';
    else {
        std::wcsncpy(m_magicSummary, text, _countof(m_magicSummary) - 1);
        m_magicSummary[_countof(m_magicSummary) - 1] = L'\0';
    }
    if (!m_fullscreenYielded) Render();
}

void TopBarWindow::EnsureBrushes(ID2D1DeviceContext* ctx) noexcept {
    if (m_bgBrush) return;
    float alpha = static_cast<float>(m_cfg.glassOpacity);
    if (alpha < 0.35f) alpha = 0.35f;
    if (alpha > 0.96f) alpha = 0.96f;
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(0xFF090C16u, alpha), &m_bgBrush);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(0x26FFFFFFu), &m_hoverBrush);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(0x28FFFFFFu), &m_lineBrush);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(tokens::kTextPrimary), &m_textBrush);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(tokens::kTextSecondary), &m_dimBrush);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(tokens::kElectricBlue), &m_accentBrush);
}

void TopBarWindow::ReleaseBrushes() noexcept {
    m_bgBrush.Reset();
    m_hoverBrush.Reset();
    m_lineBrush.Reset();
    m_textBrush.Reset();
    m_dimBrush.Reset();
    m_accentBrush.Reset();
}

void TopBarWindow::ScheduleNextMinuteTick() noexcept {
    if (!m_hwnd) return;
    if (m_cfg.topBarClockShowSeconds) {
        SetTimer(m_hwnd, kClockTimerId, 1000, nullptr);
        return;
    }
    SYSTEMTIME st{};
    GetLocalTime(&st);
    UINT ms = static_cast<UINT>((60 - st.wSecond) * 1000 + 50);
    if (ms < 250) ms = 250;
    SetTimer(m_hwnd, kClockTimerId, ms, nullptr);
}

void TopBarWindow::SyncAppBarState() noexcept {
    if (!m_hwnd) return;
    if (!m_cfg.topBarEnabled || !m_cfg.topBarReserveWorkArea) {
        m_appBar.Unregister();
        return;
    }
    HMONITOR mon = MonitorFromPoint(POINT{ 0, 0 }, MONITOR_DEFAULTTOPRIMARY);
    MONITORINFO mi{};
    mi.cbSize = sizeof(mi);
    if (GetMonitorInfoW(mon, &mi)) {
        m_monLeft = mi.rcMonitor.left;
        m_monTop = mi.rcMonitor.top;
        m_appBar.Register(m_hwnd, m_winH, mi.rcMonitor);
    }
}

void TopBarWindow::UpdateForegroundAndClearance() noexcept {
    HWND fg = GetForegroundWindow();
    HMONITOR mon = MonitorFromPoint(POINT{ 0, 0 }, MONITOR_DEFAULTTOPRIMARY);
    MONITORINFO mi{};
    mi.cbSize = sizeof(mi);
    bool hasMon = GetMonitorInfoW(mon, &mi) != FALSE;

    bool full = (hasMon && fg && fg != m_hwnd && fg != m_popup.Hwnd() &&
                 AppBarHelper::IsWindowFullscreenOnMonitor(fg, mi.rcMonitor));
    if (full != m_fullscreenYielded) {
        m_fullscreenYielded = full;
        if (m_cfg.topBarEnabled) {
            ShowWindow(m_hwnd, full ? SW_HIDE : SW_SHOWNOACTIVATE);
            if (full) m_popup.Hide();
        }
    }

    if (fg && fg != m_hwnd && fg != m_popup.Hwnd()) {
        m_lastFgHwnd = fg;
        wchar_t buf[128]{};
        if (GetWindowTextW(fg, buf, _countof(buf)) > 0) {
            std::wcsncpy(m_activeTitle, buf, _countof(m_activeTitle) - 1);
            m_activeTitle[_countof(m_activeTitle) - 1] = L'\0';
        } else {
            m_activeTitle[0] = L'\0';
        }
        DWORD pid = 0;
        GetWindowThreadProcessId(fg, &pid);
        wchar_t exe[260]{};
        HANDLE hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid);
        if (hProc) {
            DWORD sz = _countof(exe);
            QueryFullProcessImageNameW(hProc, 0, exe, &sz);
            CloseHandle(hProc);
        }
        const wchar_t* file = std::wcsrchr(exe, L'\\');
        const wchar_t* baseName = file ? (file + 1) : exe;
        wchar_t stem[64]{};
        std::wcsncpy(stem, baseName, _countof(stem) - 1);
        wchar_t* dot = std::wcsrchr(stem, L'.');
        if (dot) *dot = L'\0';

        auto id = shell::ReadWindowIdentity(fg, stem, exe);
        const wchar_t* appLabel = !id.relaunchDisplayName.empty() ? id.relaunchDisplayName.c_str()
                                : (stem[0] ? stem : L"桌面");
        std::wcsncpy(m_activeAppName, appLabel, _countof(m_activeAppName) - 1);
        m_activeAppName[_countof(m_activeAppName) - 1] = L'\0';

        auto imeSnap = ime::QuerySnapshot(fg);
        if (!imeSnap.activeBadge.empty()) m_imeBadge = imeSnap.activeBadge;

        if (m_cfg.topBarEnabled && m_cfg.topBarReserveWorkArea && !full) {
            RECT wr{};
            int clearY = (m_hwnd && GetWindowRect(m_hwnd, &wr)) ? wr.bottom : (m_monTop + m_winH);
            AppBarHelper::EnsureForegroundWindowClearsTopBar(m_hwnd, clearY);
        }
    }
    if (!full) Render();
}

void TopBarWindow::SampleHardwareStatus() noexcept {
    auto audio = hw::CollectAudio();
    if (audio.available) {
        m_volPct = audio.volumePercent;
        m_volMuted = audio.muted;
    }
    auto net = hw::CollectNetwork();
    m_netOnline = net.isOnline;
    m_netWifi = net.isWifiPrimary;
    auto bt = hw::CollectBluetooth();
    m_btOn = bt.radioOn;
    auto notif = hw::CollectNotifications();
    m_dndOn = notif.doNotDisturb;
    auto imeSnap = ime::QuerySnapshot(m_lastFgHwnd);
    if (!imeSnap.activeBadge.empty()) m_imeBadge = imeSnap.activeBadge;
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
    if (!m_fullscreenYielded) Render();
}

void TopBarWindow::UpdatePlacementAndSurface(float dpiScale) noexcept {
    if (!m_hwnd) return;
    if (dpiScale < 0.75f) dpiScale = 1.0f;
    m_dpiScale = dpiScale;
    HMONITOR mon = MonitorFromPoint(POINT{ 0, 0 }, MONITOR_DEFAULTTOPRIMARY);
    MONITORINFO mi{};
    mi.cbSize = sizeof(mi);
    GetMonitorInfoW(mon, &mi);
    m_monLeft = mi.rcMonitor.left;
    m_monTop = mi.rcMonitor.top;
    m_winW = mi.rcMonitor.right - mi.rcMonitor.left;
    float barH = static_cast<float>(m_cfg.topBarHeight >= 24 && m_cfg.topBarHeight <= 48 ? m_cfg.topBarHeight : 32);
    m_winH = static_cast<int>(barH * m_dpiScale);
    if (m_cfg.topBarEnabled && m_cfg.topBarReserveWorkArea) {
        m_appBar.Register(m_hwnd, m_winH, mi.rcMonitor);
    } else {
        m_appBar.Unregister();
        SetWindowPos(m_hwnd, HWND_TOPMOST, mi.rcMonitor.left, mi.rcMonitor.top, m_winW, m_winH, SWP_NOACTIVATE);
    }
    ReleaseBrushes();
    m_surface.Resize(m_winW, m_winH, m_dpiScale);
    Render();
}

TopBarSegment TopBarWindow::HitTestSegment(float dipX) const noexcept {
    for (int i = 0; i < m_segCount; ++i) {
        if (dipX >= m_segRects[i].left && dipX <= m_segRects[i].right) {
            return m_segRects[i].seg;
        }
    }
    return TopBarSegment::None;
}

float TopBarWindow::GetSegmentCenterX(TopBarSegment seg) const noexcept {
    for (int i = 0; i < m_segCount; ++i) {
        if (m_segRects[i].seg == seg) {
            return (m_segRects[i].left + m_segRects[i].right) * 0.5f;
        }
    }
    return static_cast<float>(m_winW) / m_dpiScale - 100.0f;
}

void TopBarWindow::Render() noexcept {
    if (!m_cfg.topBarEnabled || m_fullscreenYielded || !m_surface.IsValid()) return;
    ID2D1DeviceContext* ctx = m_surface.BeginDraw();
    if (!ctx) return;

    EnsureBrushes(ctx);
    float logW = static_cast<float>(m_winW) / m_dpiScale;
    float logH = static_cast<float>(m_winH) / m_dpiScale;
    ctx->Clear(D2D1::ColorF(0, 0, 0, 0));

    ctx->FillRectangle(D2D1::RectF(0, 0, logW, logH), m_bgBrush.Get());
    ctx->DrawLine(D2D1::Point2F(0, logH - 0.5f), D2D1::Point2F(logW, logH - 0.5f), m_lineBrush.Get(), 1.0f);

    m_segCount = 0;
    auto pushSeg = [&](TopBarSegment seg, float l, float r, const wchar_t* label, ID2D1Brush* br, bool bold = false) {
        if (m_segCount < 10) m_segRects[m_segCount++] = SegmentRect{ seg, l, r };
        if (m_hoveredSeg == seg) {
            ctx->FillRoundedRectangle(D2D1::RoundedRect(D2D1::RectF(l, 3.0f, r, logH - 3.0f), 6.0f, 6.0f), m_hoverBrush.Get());
        }
        IDWriteTextFormat* fmt = (bold && m_fontBold) ? m_fontBold.Get() : m_font.Get();
        if (fmt && label) {
            fmt->SetTextAlignment(DWRITE_TEXT_ALIGNMENT_CENTER);
            ctx->DrawTextW(label, static_cast<UINT32>(std::wcslen(label)), fmt,
                           D2D1::RectF(l + 4, 2, r - 4, logH - 2), br);
        }
    };

    // Left: Brand + Active App Identity + Window Title
    const wchar_t* brand = m_cfg.topBarBrandText[0] ? m_cfg.topBarBrandText : L"TAOVIEW";
    float brandW = static_cast<float>(std::wcslen(brand)) * 8.5f + 26.0f;
    if (brandW < 78.0f) brandW = 78.0f;
    if (brandW > 140.0f) brandW = 140.0f;
    pushSeg(TopBarSegment::Brand, 8.0f, 8.0f + brandW, brand, m_accentBrush.Get(), true);

    if (m_font && m_cfg.topBarShowActiveWindow) {
        wchar_t activeLine[200]{};
        if (m_activeTitle[0]) {
            std::swprintf(activeLine, _countof(activeLine), L"%s · %s", m_activeAppName, m_activeTitle);
        } else {
            std::wcsncpy(activeLine, m_activeAppName, _countof(activeLine) - 1);
        }
        m_font->SetTextAlignment(DWRITE_TEXT_ALIGNMENT_LEADING);
        ctx->DrawTextW(activeLine, static_cast<UINT32>(std::wcslen(activeLine)), m_font.Get(),
                       D2D1::RectF(16.0f + brandW, 2, logW * 0.48f, logH - 2), m_textBrush.Get());

        if (m_magicSummary[0]) {
            m_font->SetTextAlignment(DWRITE_TEXT_ALIGNMENT_CENTER);
            ctx->DrawTextW(m_magicSummary, static_cast<UINT32>(std::wcslen(m_magicSummary)), m_font.Get(),
                           D2D1::RectF(logW * 0.42f, 2, logW * 0.58f, logH - 2), m_dimBrush.Get());
        }
    }

    // Right segments laid out right-to-left for exact click hit-testing
    float rx = logW - 10.0f;
    if (m_cfg.topBarShowClock) {
        SYSTEMTIME st{};
        GetLocalTime(&st);
        int dispHour = st.wHour;
        const wchar_t* ampm = L"";
        if (!m_cfg.topBarClock24Hour) {
            ampm = (st.wHour >= 12) ? L"PM " : L"AM ";
            dispHour = st.wHour % 12;
            if (dispHour == 0) dispHour = 12;
        }
        wchar_t clockBuf[64]{};
        if (m_cfg.topBarClockShowSeconds) {
            std::swprintf(clockBuf, _countof(clockBuf), L"%d月%d日 %s %s%02d:%02d:%02d",
                          st.wMonth, st.wDay, lunar::GetWeekdayChinese(st.wDayOfWeek), ampm, dispHour, st.wMinute, st.wSecond);
        } else {
            std::swprintf(clockBuf, _countof(clockBuf), L"%d月%d日 %s %s%02d:%02d",
                          st.wMonth, st.wDay, lunar::GetWeekdayChinese(st.wDayOfWeek), ampm, dispHour, st.wMinute);
        }
        float clkW = m_cfg.topBarClockShowSeconds ? (m_cfg.topBarClock24Hour ? 156.0f : 178.0f)
                                                  : (m_cfg.topBarClock24Hour ? 134.0f : 156.0f);
        pushSeg(TopBarSegment::Clock, rx - clkW, rx, clockBuf, m_textBrush.Get(), true);
        rx -= (clkW + 4.0f);
    }

    if (m_cfg.topBarShowNotifications) {
        pushSeg(TopBarSegment::Notifications, rx - 30.0f, rx, m_dndOn ? L"🌙" : L"🔔", m_dndOn ? m_accentBrush.Get() : m_dimBrush.Get());
        rx -= 34.0f;
    }

    if (m_cfg.topBarShowQuickPanel) {
        pushSeg(TopBarSegment::QuickPanel, rx - 34.0f, rx, L"控制", m_dimBrush.Get());
        rx -= 38.0f;
    }

    if (m_cfg.topBarShowVolume) {
        wchar_t volBuf[24]{};
        if (m_volMuted) std::wcscpy(volBuf, L"静音");
        else std::swprintf(volBuf, _countof(volBuf), L"音%d%%", m_volPct);
        pushSeg(TopBarSegment::Volume, rx - 52.0f, rx, volBuf, m_dimBrush.Get());
        rx -= 56.0f;
    }

    if (m_cfg.topBarShowBluetooth) {
        pushSeg(TopBarSegment::Bluetooth, rx - 34.0f, rx, L"蓝牙", m_btOn ? m_textBrush.Get() : m_dimBrush.Get());
        rx -= 38.0f;
    }

    if (m_cfg.topBarShowNetwork) {
        const wchar_t* netLabel = !m_netOnline ? L"离线" : (m_netWifi ? L"Wi-Fi" : L"网络");
        pushSeg(TopBarSegment::Network, rx - 46.0f, rx, netLabel, m_netOnline ? m_textBrush.Get() : m_dimBrush.Get());
        rx -= 50.0f;
    }

    if (m_cfg.topBarShowIme) {
        pushSeg(TopBarSegment::Ime, rx - 30.0f, rx, m_imeBadge.c_str(), m_textBrush.Get(), true);
        rx -= 34.0f;
    }

    if (m_cfg.topBarShowStats) {
        wchar_t statBuf[48]{};
        std::swprintf(statBuf, _countof(statBuf), L"CPU %d%%  RAM %d%%", m_cpuPct, m_ramPct);
        pushSeg(TopBarSegment::Stats, rx - 118.0f, rx, statBuf, m_dimBrush.Get());
    }

    gfx::EndDrawStatus stDraw = m_surface.EndDraw();
    if (stDraw == gfx::EndDrawStatus::DeviceLost && !m_deviceLostPosted && m_notifyHwnd) {
        m_deviceLostPosted = true;
        PostMessageW(m_notifyHwnd, gfx::kMsgGraphicsDeviceLost, 0, 0);
    }
}

void CALLBACK TopBarWindow::ForeEventProc(HWINEVENTHOOK, DWORD, HWND, LONG, LONG, DWORD, DWORD) {
    if (s_instance && s_instance->m_hwnd) {
        PostMessageW(s_instance->m_hwnd, WM_APP + 2, 0, 0);
    }
}

bool TopBarWindow::RecreateSurface(gfx::SharedGfxDevice* shared) noexcept {
    m_shared = shared;
    m_deviceLostPosted = false;
    ReleaseBrushes();
    m_font.Reset();
    m_fontBold.Reset();
    if (shared && shared->dwriteFactory) {
        shared->dwriteFactory->CreateTextFormat(
            L"Segoe UI", nullptr, DWRITE_FONT_WEIGHT_NORMAL, DWRITE_FONT_STYLE_NORMAL,
            DWRITE_FONT_STRETCH_NORMAL, 12.0f, L"zh-CN", &m_font);
        shared->dwriteFactory->CreateTextFormat(
            L"Segoe UI", nullptr, DWRITE_FONT_WEIGHT_SEMI_BOLD, DWRITE_FONT_STYLE_NORMAL,
            DWRITE_FONT_STRETCH_NORMAL, 12.0f, L"zh-CN", &m_fontBold);
        if (m_font) {
            m_font->SetParagraphAlignment(DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
            m_font->SetWordWrapping(DWRITE_WORD_WRAPPING_NO_WRAP);
            ComPtr<IDWriteInlineObject> ellip;
            if (SUCCEEDED(shared->dwriteFactory->CreateEllipsisTrimmingSign(m_font.Get(), &ellip)) && ellip) {
                DWRITE_TRIMMING tr{ DWRITE_TRIMMING_GRANULARITY_CHARACTER, 0, 0 };
                m_font->SetTrimming(&tr, ellip.Get());
            }
        }
        if (m_fontBold) {
            m_fontBold->SetParagraphAlignment(DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
            m_fontBold->SetWordWrapping(DWRITE_WORD_WRAPPING_NO_WRAP);
        }
    }
    m_popup.RecreateSurface(shared);
    if (!m_surface.Create(shared, m_hwnd, m_winW, m_winH, m_dpiScale)) return false;
    Render();
    return true;
}

bool TopBarWindow::Create(HINSTANCE hInst, gfx::SharedGfxDevice* shared, HWND notifyHwnd, const AppConfig& cfg) noexcept {
    s_instance = this;
    m_hInst = hInst;
    m_shared = shared;
    m_notifyHwnd = notifyHwnd;
    m_cfg = cfg;
    m_msgTaskbarCreated = RegisterWindowMessageW(L"TaskbarCreated");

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
    m_monLeft = mi.rcMonitor.left;
    m_monTop = mi.rcMonitor.top;
    m_dpiScale = static_cast<float>(GetDpiForSystem()) / 96.0f;
    m_winW = mi.rcMonitor.right - mi.rcMonitor.left;
    float barH = static_cast<float>(cfg.topBarHeight >= 24 && cfg.topBarHeight <= 48 ? cfg.topBarHeight : 32);
    m_winH = static_cast<int>(barH * m_dpiScale);

    m_hwnd = CreateWindowExW(
        WS_EX_NOREDIRECTIONBITMAP | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
        wc.lpszClassName, L"TaoView TopBar",
        WS_POPUP,
        mi.rcMonitor.left, mi.rcMonitor.top, m_winW, m_winH,
        nullptr, nullptr, hInst, this);
    if (!m_hwnd) return false;

    UINT monDpi = GetDpiForWindow(m_hwnd);
    if (monDpi >= 96) {
        float perMon = static_cast<float>(monDpi) / 96.0f;
        if (std::fabs(perMon - m_dpiScale) > 0.01f) {
            m_dpiScale = perMon;
            m_winH = static_cast<int>(barH * m_dpiScale);
            SetWindowPos(m_hwnd, nullptr, mi.rcMonitor.left, mi.rcMonitor.top, m_winW, m_winH,
                         SWP_NOZORDER | SWP_NOACTIVATE);
        }
    }

    m_popup.Create(hInst, shared, OnPopupAction, this);
    if (!RecreateSurface(shared)) return false;

    m_hook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_MOVESIZEEND, nullptr,
                             ForeEventProc, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
    ApplyConfig(cfg);
    return true;
}

void TopBarWindow::ApplyConfig(const AppConfig& cfg) noexcept {
    m_cfg = cfg;
    if (!m_hwnd) return;
    ReleaseBrushes();
    UpdatePlacementAndSurface(m_dpiScale);
    ShowWindow(m_hwnd, (cfg.topBarEnabled && !m_fullscreenYielded) ? SW_SHOWNOACTIVATE : SW_HIDE);
    if (cfg.topBarEnabled) {
        SetTimer(m_hwnd, kTeleTimerId, 2000, nullptr);
        SetTimer(m_hwnd, kHwTimerId, 5000, nullptr);
        ScheduleNextMinuteTick();
        SampleHardwareStatus();
        SampleTelemetry();
        UpdateForegroundAndClearance();
    } else {
        m_popup.Hide();
        KillTimer(m_hwnd, kClockTimerId);
        KillTimer(m_hwnd, kTeleTimerId);
        KillTimer(m_hwnd, kHwTimerId);
    }
}

void TopBarWindow::Destroy() noexcept {
    m_popup.Destroy();
    m_appBar.Unregister();
    if (m_hook) { UnhookWinEvent(m_hook); m_hook = nullptr; }
    ReleaseBrushes();
    m_font.Reset();
    m_fontBold.Reset();
    m_surface.Destroy();
    if (m_hwnd) {
        KillTimer(m_hwnd, kClockTimerId);
        KillTimer(m_hwnd, kTeleTimerId);
        KillTimer(m_hwnd, kHwTimerId);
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

    if (self->m_msgTaskbarCreated != 0 && msg == self->m_msgTaskbarCreated) {
        self->SyncAppBarState();
        return 0;
    }
    if (msg == WM_DISPLAYCHANGE) {
        self->UpdatePlacementAndSurface(self->m_dpiScale);
        return 0;
    }
    if (msg == WM_DPICHANGED) {
        self->UpdatePlacementAndSurface(static_cast<float>(HIWORD(wp)) / 96.0f);
        return 0;
    }
    if (msg == WM_APP + 2) {
        self->UpdateForegroundAndClearance();
        return 0;
    }
    if (msg == WM_MOUSEMOVE) {
        float dipX = static_cast<float>(static_cast<short>(LOWORD(lp))) / self->m_dpiScale;
        TopBarSegment seg = self->HitTestSegment(dipX);
        if (seg != self->m_hoveredSeg) {
            self->m_hoveredSeg = seg;
            TRACKMOUSEEVENT tme{ sizeof(tme), TME_LEAVE, hwnd, 0 };
            TrackMouseEvent(&tme);
            self->Render();
        }
        return 0;
    }
    if (msg == WM_MOUSELEAVE) {
        if (self->m_hoveredSeg != TopBarSegment::None) {
            self->m_hoveredSeg = TopBarSegment::None;
            self->Render();
        }
        return 0;
    }
    if (msg == WM_LBUTTONUP) {
        float dipX = static_cast<float>(static_cast<short>(LOWORD(lp))) / self->m_dpiScale;
        TopBarSegment seg = self->HitTestSegment(dipX);
        RECT wr{};
        int baseLeft = self->m_monLeft;
        int baseBottom = self->m_monTop + self->m_winH;
        if (GetWindowRect(hwnd, &wr)) {
            baseLeft = wr.left;
            baseBottom = wr.bottom;
        }
        int anchorX = baseLeft + static_cast<int>(self->GetSegmentCenterX(seg) * self->m_dpiScale);
        int anchorY = baseBottom;

        switch (seg) {
        case TopBarSegment::Brand:
            self->m_popup.SetBrandHubState(self->m_cfg.widgetsEnabled, self->m_cfg.wallpaperEnabled, self->m_cfg.hideNativeDesktopIcons);
            self->m_popup.ShowPopup(TopBarPopupKind::BrandHub,
                                    baseLeft + static_cast<int>(8.0f * self->m_dpiScale),
                                    anchorY, self->m_dpiScale, self->m_lastFgHwnd);
            break;
        case TopBarSegment::Stats:
            self->m_popup.Hide();
            ShellExecuteW(nullptr, L"open", L"taskmgr.exe", nullptr, nullptr, SW_SHOWNORMAL);
            break;
        case TopBarSegment::Ime:
            self->m_popup.ShowPopup(TopBarPopupKind::Ime, anchorX, anchorY, self->m_dpiScale, self->m_lastFgHwnd);
            break;
        case TopBarSegment::Network:
            self->m_popup.ShowPopup(TopBarPopupKind::Network, anchorX, anchorY, self->m_dpiScale, self->m_lastFgHwnd);
            break;
        case TopBarSegment::Bluetooth:
            self->m_popup.ShowPopup(TopBarPopupKind::Bluetooth, anchorX, anchorY, self->m_dpiScale, self->m_lastFgHwnd);
            break;
        case TopBarSegment::Volume:
            self->m_popup.ShowPopup(TopBarPopupKind::Volume, anchorX, anchorY, self->m_dpiScale, self->m_lastFgHwnd);
            break;
        case TopBarSegment::QuickPanel:
            self->m_popup.ShowPopup(TopBarPopupKind::QuickPanel, anchorX, anchorY, self->m_dpiScale, self->m_lastFgHwnd);
            break;
        case TopBarSegment::Notifications:
            self->m_popup.ShowPopup(TopBarPopupKind::Notifications, anchorX, anchorY, self->m_dpiScale, self->m_lastFgHwnd);
            break;
        case TopBarSegment::Clock:
            self->m_popup.ShowPopup(TopBarPopupKind::Calendar, anchorX, anchorY, self->m_dpiScale, self->m_lastFgHwnd);
            break;
        default:
            break;
        }
        return 0;
    }
    if (msg == WM_MOUSEWHEEL) {
        POINT pt{ static_cast<short>(LOWORD(lp)), static_cast<short>(HIWORD(lp)) };
        ScreenToClient(hwnd, &pt);
        float dipX = static_cast<float>(pt.x) / self->m_dpiScale;
        if (self->HitTestSegment(dipX) == TopBarSegment::Volume) {
            int delta = GET_WHEEL_DELTA_WPARAM(wp);
            int nextVol = self->m_volPct + (delta > 0 ? 4 : -4);
            if (nextVol < 0) nextVol = 0;
            if (nextVol > 100) nextVol = 100;
            hw::SetMasterVolume(nextVol);
            self->SampleHardwareStatus();
            if (!self->m_fullscreenYielded) self->Render();
            return 0;
        }
    }
    if (msg == WM_MBUTTONUP) {
        float dipX = static_cast<float>(static_cast<short>(LOWORD(lp))) / self->m_dpiScale;
        if (self->HitTestSegment(dipX) == TopBarSegment::Volume) {
            hw::SetMasterMute(!self->m_volMuted);
            self->SampleHardwareStatus();
            if (!self->m_fullscreenYielded) self->Render();
            return 0;
        }
    }
    if (msg == WM_RBUTTONUP) {
        self->m_popup.Hide();
        POINT pt{};
        GetCursorPos(&pt);
        SetForegroundWindow(hwnd);
        HMENU menu = CreatePopupMenu();
        if (menu) {
            AppendMenuW(menu, MF_STRING, tray::kCmdOpenSettings, L"设置中心...");
            AppendMenuW(menu, MF_STRING, tray::kCmdOpenMagicStudio, L"魔法工坊 (Magic Studio)...");
            AppendMenuW(menu, MF_SEPARATOR, 0, nullptr);
            AppendMenuW(menu, MF_STRING, tray::kCmdToggleWidgets, self->m_cfg.widgetsEnabled ? L"隐藏小组件" : L"显示小组件");
            AppendMenuW(menu, MF_STRING, tray::kCmdToggleWallpaper, self->m_cfg.wallpaperEnabled ? L"关闭动态壁纸" : L"开启动态壁纸");
            AppendMenuW(menu, MF_STRING, tray::kCmdToggleNativeIcons, self->m_cfg.hideNativeDesktopIcons ? L"显示原生图标" : L"隐藏原生图标");
            AppendMenuW(menu, MF_STRING, tray::kCmdReattachLayers, L"刷新桌面图层");
            AppendMenuW(menu, MF_SEPARATOR, 0, nullptr);
            AppendMenuW(menu, MF_STRING, tray::kCmdExit, L"安全退出并恢复原生桌面");
            int cmd = TrackPopupMenu(menu, TPM_RETURNCMD | TPM_RIGHTBUTTON, pt.x, pt.y, 0, hwnd, nullptr);
            DestroyMenu(menu);
            if (cmd > 0 && self->m_notifyHwnd) {
                PostMessageW(self->m_notifyHwnd, tray::kMsgAppCommand, static_cast<WPARAM>(cmd), 0);
            }
        }
        return 0;
    }
    if (msg == WM_TIMER) {
        if (wp == kClockTimerId) {
            self->ScheduleNextMinuteTick();
            self->Render();
        } else if (wp == kTeleTimerId) {
            self->SampleTelemetry();
        } else if (wp == kHwTimerId) {
            self->SampleHardwareStatus();
            if (!self->m_fullscreenYielded) self->Render();
        }
        return 0;
    }
    return DefWindowProcW(hwnd, msg, wp, lp);
}

} // namespace tao::topbar
