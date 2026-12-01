#include "widgets_window.h"
#include "tokens.h"
#include <shellapi.h>
#include <cstdio>
#include <cmath>

using Microsoft::WRL::ComPtr;

namespace tao::widgets {

namespace {
constexpr UINT_PTR kClockTimerId = 30;
constexpr UINT_PTR kTeleTimerId = 31;
constexpr UINT_PTR kOrbTimerId = 32;
constexpr float kWidgetsLogW = 336.0f;
constexpr float kWidgetsLogH = 336.0f;
} // namespace

FluidOrbClickOutcome ResolveFluidOrbClick(bool wallpaperEnabled, const wchar_t* preset, bool promptConfirmed) noexcept {
    bool isOrbitActive = wallpaperEnabled && preset && _wcsicmp(preset, L"orbit-wave") == 0;
    if (isOrbitActive) {
        return FluidOrbClickOutcome::ToggleEnabledWallpaper;
    }
    return promptConfirmed ? FluidOrbClickOutcome::PromptUserConfirmedEnable
                           : FluidOrbClickOutcome::UserDeclinedPrompt;
}

void WidgetsWindow::EnsureBrushes(ID2D1DeviceContext* ctx) noexcept {
    if (m_cardBg) return;
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(tokens::kSurfaceGlassDark), &m_cardBg);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(tokens::kBorderHairline), &m_cardRim);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(0x22FFFFFFu), &m_innerBg);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(tokens::kTextPrimary), &m_textPrim);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(tokens::kTextSecondary), &m_textSec);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(tokens::kElectricBlue), &m_accentBlue);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(tokens::kVioletAccent), &m_accentViolet);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(tokens::kBorderHighlight), &m_orbHoverRim);
}

void WidgetsWindow::ReleaseBrushes() noexcept {
    m_cardBg.Reset();
    m_cardRim.Reset();
    m_innerBg.Reset();
    m_textPrim.Reset();
    m_textSec.Reset();
    m_accentBlue.Reset();
    m_accentViolet.Reset();
    m_orbHoverRim.Reset();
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
    SampleTelemetry();
}

void WidgetsWindow::StopTimers() noexcept {
    if (!m_hwnd) return;
    KillTimer(m_hwnd, kClockTimerId);
    KillTimer(m_hwnd, kTeleTimerId);
    KillTimer(m_hwnd, kOrbTimerId);
    m_orbAnimating = false;
    m_timersActive = false;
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
    MEMORYSTATUSEX ms{};
    ms.dwLength = sizeof(ms);
    if (GlobalMemoryStatusEx(&ms)) {
        m_ramPct = static_cast<int>(ms.dwMemoryLoad);
    }
    ULARGE_INTEGER freeAvail{};
    if (GetDiskFreeSpaceExW(L"C:\\", &freeAvail, nullptr, nullptr)) {
        m_ssdFreeGb = static_cast<int>(freeAvail.QuadPart / (1024ULL * 1024ULL * 1024ULL));
    }
    Render();
}

int WidgetsWindow::HitTestCard(float dipX, float dipY) const noexcept {
    if (dipX >= 16 && dipX <= 320 && dipY >= 16 && dipY <= 160) return 0;
    if (dipX >= 16 && dipX <= 160 && dipY >= 176 && dipY <= 320) return 1;
    if (dipX >= 176 && dipX <= 320 && dipY >= 176 && dipY <= 320) return 2;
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
    m_winW = static_cast<int>(kWidgetsLogW * m_dpiScale);
    m_winH = static_cast<int>(kWidgetsLogH * m_dpiScale);
    int left = mi.rcMonitor.right - m_winW - static_cast<int>(16.0f * m_dpiScale);
    int top = mi.rcMonitor.top + static_cast<int>((tokens::kTopBarHeightDip + 16.0f) * m_dpiScale);
    SetWindowPos(m_hwnd, nullptr, left, top, m_winW, m_winH, SWP_NOZORDER | SWP_NOACTIVATE);
    ReleaseBrushes();
    m_surface.Resize(m_winW, m_winH, m_dpiScale);
    Render();
}

void WidgetsWindow::Render() noexcept {
    if (!m_cfgPtr || !m_cfgPtr->widgetsEnabled || !m_surface.IsValid()) return;
    ID2D1DeviceContext* ctx = m_surface.BeginDraw();
    if (!ctx) return;

    EnsureBrushes(ctx);
    ctx->Clear(D2D1::ColorF(0, 0, 0, 0));

    const float pad = tokens::kCardPadding; // 16.0
    const float rCard = tokens::kRadiusCard; // 24.0
    const float rInner = tokens::kRadiusMd;  // 8.0 (concentric: 24 - 16 = 8)

    // 1. Clock Card (19u x 9u = 304 x 144 DIP)
    D2D1_ROUNDED_RECT rClock{ D2D1::RectF(16, 16, 320, 160), rCard, rCard };
    ctx->FillRoundedRectangle(rClock, m_cardBg.Get());
    ctx->DrawRoundedRectangle(rClock, m_cardRim.Get(), 1.0f);

    SYSTEMTIME st{};
    GetLocalTime(&st);
    static constexpr const wchar_t* kDays[] = { L"周日", L"周一", L"周二", L"周三", L"周四", L"周五", L"周六" };
    wchar_t timeBuf[16], dateBuf[48];
    std::swprintf(timeBuf, _countof(timeBuf), L"%02d:%02d", st.wHour, st.wMinute);
    std::swprintf(dateBuf, _countof(dateBuf), L"%d月%d日 · %s", st.wMonth, st.wDay, kDays[st.wDayOfWeek % 7]);
    if (m_fontLarge && m_fontBody) {
        ctx->DrawTextW(timeBuf, static_cast<UINT32>(std::wcslen(timeBuf)), m_fontLarge.Get(),
                       D2D1::RectF(16 + pad, 28, 320 - pad, 108), m_textPrim.Get());
        ctx->DrawTextW(dateBuf, static_cast<UINT32>(std::wcslen(dateBuf)), m_fontBody.Get(),
                       D2D1::RectF(16 + pad, 108, 320 - pad, 144), m_textSec.Get());
    }

    // 2. RAM / SSD Telemetry Card (9u x 9u = 144 x 144 DIP)
    D2D1_ROUNDED_RECT rRam{ D2D1::RectF(16, 176, 160, 320), rCard, rCard };
    ctx->FillRoundedRectangle(rRam, m_cardBg.Get());
    ctx->DrawRoundedRectangle(rRam, m_cardRim.Get(), 1.0f);
    ctx->FillRoundedRectangle(D2D1::RoundedRect(D2D1::RectF(32, 232, 144, 240), rInner, rInner), m_innerBg.Get());
    float barW = 112.0f * (static_cast<float>(m_ramPct) / 100.0f);
    if (barW > 4.0f) {
        ctx->FillRoundedRectangle(D2D1::RoundedRect(D2D1::RectF(32, 232, 32 + barW, 240), rInner, rInner), m_accentBlue.Get());
    }
    if (m_fontTitle && m_fontBody) {
        wchar_t ramText[32], ssdText[32];
        std::swprintf(ramText, _countof(ramText), L"内存 %d%%", m_ramPct);
        std::swprintf(ssdText, _countof(ssdText), L"SSD 余 %dG", m_ssdFreeGb);
        ctx->DrawTextW(ramText, static_cast<UINT32>(std::wcslen(ramText)), m_fontTitle.Get(),
                       D2D1::RectF(32, 196, 144, 224), m_textPrim.Get());
        ctx->DrawTextW(ssdText, static_cast<UINT32>(std::wcslen(ssdText)), m_fontBody.Get(),
                       D2D1::RectF(32, 260, 144, 296), m_textSec.Get());
    }

    // 3. Fluid Orb Card (9u x 9u = 144 x 144 DIP) — 0 FPS at desktop idle!
    D2D1_ROUNDED_RECT rOrb{ D2D1::RectF(176, 176, 320, 320), rCard, rCard };
    ctx->FillRoundedRectangle(rOrb, m_cardBg.Get());
    ctx->DrawRoundedRectangle(rOrb, m_orbHovered ? m_orbHoverRim.Get() : m_cardRim.Get(), m_orbHovered ? 1.5f : 1.0f);

    float cx = 248.0f + std::sin(m_orbPhase) * 3.0f;
    float cy = 236.0f + std::cos(m_orbPhase * 0.8f) * 3.0f;
    float orbR = m_orbHovered ? 31.0f : 28.0f;
    ctx->FillEllipse(D2D1::Ellipse(D2D1::Point2F(cx, cy), orbR, orbR), m_accentViolet.Get());
    ctx->FillEllipse(D2D1::Ellipse(D2D1::Point2F(cx - 5.0f, cy - 5.0f), orbR * 0.65f, orbR * 0.65f), m_accentBlue.Get());
    if (m_fontBody) {
        const wchar_t* label = (m_cfgPtr->wallpaperEnabled && _wcsicmp(m_cfgPtr->wallpaperPreset, L"orbit-wave") == 0)
            ? L"流体桌面 · 开" : L"流体桌面 · 关";
        m_fontBody->SetTextAlignment(DWRITE_TEXT_ALIGNMENT_CENTER);
        ctx->DrawTextW(label, static_cast<UINT32>(std::wcslen(label)), m_fontBody.Get(),
                       D2D1::RectF(186, 282, 310, 308), m_textSec.Get());
        m_fontBody->SetTextAlignment(DWRITE_TEXT_ALIGNMENT_LEADING);
    }

    gfx::EndDrawStatus stDraw = m_surface.EndDraw();
    if (stDraw == gfx::EndDrawStatus::DeviceLost && !m_deviceLostPosted && m_notifyHwnd) {
        m_deviceLostPosted = true;
        PostMessageW(m_notifyHwnd, gfx::kMsgGraphicsDeviceLost, 0, 0);
    }
}

bool WidgetsWindow::RecreateSurface(gfx::SharedGfxDevice* shared) noexcept {
    m_shared = shared;
    m_deviceLostPosted = false;
    ReleaseBrushes();
    m_fontLarge.Reset();
    m_fontTitle.Reset();
    m_fontBody.Reset();
    if (shared && shared->dwriteFactory) {
        shared->dwriteFactory->CreateTextFormat(L"Segoe UI", nullptr, DWRITE_FONT_WEIGHT_BOLD,
            DWRITE_FONT_STYLE_NORMAL, DWRITE_FONT_STRETCH_NORMAL, 42.0f, L"zh-CN", &m_fontLarge);
        shared->dwriteFactory->CreateTextFormat(L"Segoe UI", nullptr, DWRITE_FONT_WEIGHT_SEMI_BOLD,
            DWRITE_FONT_STYLE_NORMAL, DWRITE_FONT_STRETCH_NORMAL, 14.0f, L"zh-CN", &m_fontTitle);
        shared->dwriteFactory->CreateTextFormat(L"Segoe UI", nullptr, DWRITE_FONT_WEIGHT_NORMAL,
            DWRITE_FONT_STYLE_NORMAL, DWRITE_FONT_STRETCH_NORMAL, 12.5f, L"zh-CN", &m_fontBody);
    }
    if (!m_surface.Create(shared, m_hwnd, m_winW, m_winH, m_dpiScale)) return false;
    Render();
    return true;
}

bool WidgetsWindow::Create(HINSTANCE hInst, gfx::SharedGfxDevice* shared, HWND notifyHwnd, AppConfig* cfg,
                           WallpaperChangedCallback onWallpaperChanged, void* userCtx) noexcept {
    m_shared = shared;
    m_notifyHwnd = notifyHwnd;
    m_cfgPtr = cfg;
    m_onWallpaperChanged = onWallpaperChanged;
    m_userCtx = userCtx;

    WNDCLASSEXW wc{};
    wc.cbSize = sizeof(wc);
    wc.lpfnWndProc = WndProc;
    wc.hInstance = hInst;
    wc.lpszClassName = L"TaoViewNativeWidgets";
    wc.hCursor = LoadCursorW(nullptr, IDC_ARROW);
    RegisterClassExW(&wc);

    HMONITOR mon = MonitorFromPoint(POINT{ 0, 0 }, MONITOR_DEFAULTTOPRIMARY);
    MONITORINFO mi{};
    mi.cbSize = sizeof(mi);
    GetMonitorInfoW(mon, &mi);
    m_dpiScale = static_cast<float>(GetDpiForSystem()) / 96.0f;

    m_winW = static_cast<int>(kWidgetsLogW * m_dpiScale);
    m_winH = static_cast<int>(kWidgetsLogH * m_dpiScale);
    int left = mi.rcMonitor.right - m_winW - static_cast<int>(16.0f * m_dpiScale);
    int top = mi.rcMonitor.top + static_cast<int>((tokens::kTopBarHeightDip + 16.0f) * m_dpiScale);

    m_hwnd = CreateWindowExW(
        WS_EX_NOREDIRECTIONBITMAP | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
        wc.lpszClassName, L"TaoView Widgets",
        WS_POPUP,
        left, top, m_winW, m_winH,
        nullptr, nullptr, hInst, this);
    if (!m_hwnd) return false;

    UINT monDpi = GetDpiForWindow(m_hwnd);
    if (monDpi >= 96) {
        float perMonScale = static_cast<float>(monDpi) / 96.0f;
        if (std::fabs(perMonScale - m_dpiScale) > 0.01f) {
            m_dpiScale = perMonScale;
            m_winW = static_cast<int>(kWidgetsLogW * m_dpiScale);
            m_winH = static_cast<int>(kWidgetsLogH * m_dpiScale);
            left = mi.rcMonitor.right - m_winW - static_cast<int>(16.0f * m_dpiScale);
            top = mi.rcMonitor.top + static_cast<int>((tokens::kTopBarHeightDip + 16.0f) * m_dpiScale);
            SetWindowPos(m_hwnd, nullptr, left, top, m_winW, m_winH, SWP_NOZORDER | SWP_NOACTIVATE);
        }
    }

    if (!RecreateSurface(shared)) return false;
    ApplyConfig(*cfg);
    return true;
}

void WidgetsWindow::ApplyConfig(const AppConfig& cfg) noexcept {
    if (!m_hwnd || !m_cfgPtr) return;
    *m_cfgPtr = cfg;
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
    m_fontLarge.Reset();
    m_fontTitle.Reset();
    m_fontBody.Reset();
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
    case WM_DISPLAYCHANGE:
        self->UpdatePlacementAndSurface(self->m_dpiScale);
        return 0;
    case WM_DPICHANGED:
        self->UpdatePlacementAndSurface(static_cast<float>(HIWORD(wp)) / 96.0f);
        return 0;
    case WM_TIMER:
        if (wp == kClockTimerId) {
            self->ScheduleNextMinuteTick();
            self->Render();
        } else if (wp == kTeleTimerId) {
            self->SampleTelemetry();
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
        bool orb = (self->HitTestCard(dipX, dipY) == 2);
        if (orb != self->m_orbHovered) {
            self->m_orbHovered = orb;
            if (orb) {
                TRACKMOUSEEVENT tme{ sizeof(tme), TME_LEAVE, hwnd, 0 };
                TrackMouseEvent(&tme);
                self->TriggerOrbPulse(1500);
            } else {
                self->TriggerOrbPulse(600);
            }
            self->Render();
        }
        return 0;
    }
    case WM_MOUSELEAVE:
        if (self->m_orbHovered) {
            self->m_orbHovered = false;
            self->TriggerOrbPulse(600);
            self->Render();
        }
        return 0;
    case WM_LBUTTONUP: {
        float dipX = static_cast<float>(static_cast<short>(LOWORD(lp))) / self->m_dpiScale;
        float dipY = static_cast<float>(static_cast<short>(HIWORD(lp))) / self->m_dpiScale;
        if (self->HitTestCard(dipX, dipY) == 2 && self->m_cfgPtr) {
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
        }
        return 0;
    }
    case WM_RBUTTONUP: {
        float dipX = static_cast<float>(static_cast<short>(LOWORD(lp))) / self->m_dpiScale;
        float dipY = static_cast<float>(static_cast<short>(HIWORD(lp))) / self->m_dpiScale;
        if (self->HitTestCard(dipX, dipY) == 1) {
            POINT pt{};
            GetCursorPos(&pt);
            HMENU menu = CreatePopupMenu();
            AppendMenuW(menu, MF_STRING, 1001, L"打开任务管理器 (加速)");
            AppendMenuW(menu, MF_STRING, 1002, L"磁盘清理 (cleanmgr)");
            int cmd = TrackPopupMenu(menu, TPM_RETURNCMD | TPM_RIGHTBUTTON, pt.x, pt.y, 0, hwnd, nullptr);
            DestroyMenu(menu);
            if (cmd == 1001) ShellExecuteW(nullptr, L"open", L"taskmgr.exe", nullptr, nullptr, SW_SHOWNORMAL);
            else if (cmd == 1002) ShellExecuteW(nullptr, L"open", L"cleanmgr.exe", nullptr, nullptr, SW_SHOWNORMAL);
        }
        return 0;
    }
    }
    return DefWindowProcW(hwnd, msg, wp, lp);
}

} // namespace tao::widgets
