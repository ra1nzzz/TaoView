#include "topbar_popups.h"
#include "lunar_calendar.h"
#include "tokens.h"
#include <shellapi.h>
#include <cstdio>
#include <cmath>

namespace tao::topbar {

namespace {

void OpenSettingsUri(const wchar_t* uri) noexcept {
    ShellExecuteW(nullptr, L"open", uri, nullptr, nullptr, SW_SHOWNORMAL);
}

} // namespace

void TopBarPopupWindow::EnsureBrushes(ID2D1DeviceContext* ctx) noexcept {
    if (m_bgBrush) return;
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(tokens::kSurfacePopoverDark), &m_bgBrush);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(0x20FFFFFFu), &m_cardBrush);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(tokens::kBorderHairline), &m_rimBrush);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(tokens::kTextPrimary), &m_textPrim);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(tokens::kTextSecondary), &m_textSec);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(tokens::kElectricBlue), &m_accentBrush);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(0xFF34D399u), &m_greenBrush);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(0x38FFFFFFu), &m_trackBrush);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(0x28FFFFFFu), &m_hoverBrush);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(0x42E5484Du), &m_dangerBgBrush);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(0x88E5484Du), &m_dangerRimBrush);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(0xFFFFE0E2u), &m_dangerTextBrush);
}

void TopBarPopupWindow::ReleaseBrushes() noexcept {
    m_bgBrush.Reset();
    m_cardBrush.Reset();
    m_rimBrush.Reset();
    m_textPrim.Reset();
    m_textSec.Reset();
    m_accentBrush.Reset();
    m_greenBrush.Reset();
    m_trackBrush.Reset();
    m_hoverBrush.Reset();
    m_dangerBgBrush.Reset();
    m_dangerRimBrush.Reset();
    m_dangerTextBrush.Reset();
}

void TopBarPopupWindow::SetBrandHubState(bool widgetsEnabled, bool wallpaperEnabled, bool hideNativeIcons) noexcept {
    m_hubWidgetsEnabled = widgetsEnabled;
    m_hubWallpaperEnabled = wallpaperEnabled;
    m_hubHideNativeIcons = hideNativeIcons;
    if (m_visible && m_kind == TopBarPopupKind::BrandHub) {
        Render();
    }
}

bool TopBarPopupWindow::RecreateSurface(gfx::SharedGfxDevice* shared) noexcept {
    m_shared = shared;
    ReleaseBrushes();
    m_fontTitle.Reset();
    m_fontBody.Reset();
    m_fontSmall.Reset();
    if (shared && shared->dwriteFactory) {
        shared->dwriteFactory->CreateTextFormat(L"Segoe UI", nullptr, DWRITE_FONT_WEIGHT_SEMI_BOLD,
            DWRITE_FONT_STYLE_NORMAL, DWRITE_FONT_STRETCH_NORMAL, 13.5f, L"zh-CN", &m_fontTitle);
        shared->dwriteFactory->CreateTextFormat(L"Segoe UI", nullptr, DWRITE_FONT_WEIGHT_NORMAL,
            DWRITE_FONT_STYLE_NORMAL, DWRITE_FONT_STRETCH_NORMAL, 12.0f, L"zh-CN", &m_fontBody);
        shared->dwriteFactory->CreateTextFormat(L"Segoe UI", nullptr, DWRITE_FONT_WEIGHT_NORMAL,
            DWRITE_FONT_STYLE_NORMAL, DWRITE_FONT_STRETCH_NORMAL, 10.0f, L"zh-CN", &m_fontSmall);
        if (m_fontTitle) m_fontTitle->SetParagraphAlignment(DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
        if (m_fontBody) m_fontBody->SetParagraphAlignment(DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
        if (m_fontSmall) m_fontSmall->SetParagraphAlignment(DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
    }
    if (!m_hwnd) return false;
    return m_surface.Create(shared, m_hwnd, m_winW, m_winH, m_dpiScale);
}

bool TopBarPopupWindow::Create(HINSTANCE hInst, gfx::SharedGfxDevice* shared, PopupActionCallback onAction, void* ctx) noexcept {
    m_shared = shared;
    m_onAction = onAction;
    m_ctx = ctx;

    WNDCLASSEXW wc{};
    wc.cbSize = sizeof(wc);
    wc.lpfnWndProc = WndProc;
    wc.hInstance = hInst;
    wc.lpszClassName = L"TaoViewTopBarPopup";
    wc.hCursor = LoadCursorW(nullptr, IDC_ARROW);
    RegisterClassExW(&wc);

    m_hwnd = CreateWindowExW(
        WS_EX_NOREDIRECTIONBITMAP | WS_EX_TOPMOST | WS_EX_TOOLWINDOW,
        wc.lpszClassName, L"TaoView Popup",
        WS_POPUP,
        0, 0, m_winW, m_winH,
        nullptr, nullptr, hInst, this);
    if (!m_hwnd) return false;

    SYSTEMTIME st{};
    GetLocalTime(&st);
    m_calYear = st.wYear;
    m_calMonth = st.wMonth;

    return RecreateSurface(shared);
}

void TopBarPopupWindow::RefreshPopupData() noexcept {
    switch (m_kind) {
    case TopBarPopupKind::Ime:
        m_ime = ime::QuerySnapshot(m_lastFgHwnd);
        break;
    case TopBarPopupKind::Network:
        m_net = hw::CollectNetwork();
        break;
    case TopBarPopupKind::Bluetooth:
        m_bt = hw::CollectBluetooth();
        break;
    case TopBarPopupKind::Volume:
        m_audio = hw::CollectAudio();
        break;
    case TopBarPopupKind::QuickPanel:
        m_audio = hw::CollectAudio();
        m_bright = hw::CollectBrightness();
        m_net = hw::CollectNetwork();
        m_bt = hw::CollectBluetooth();
        m_notif = hw::CollectNotifications();
        break;
    case TopBarPopupKind::Notifications:
        m_notif = hw::CollectNotifications();
        break;
    case TopBarPopupKind::Calendar: {
        SYSTEMTIME st{};
        GetLocalTime(&st);
        m_calYear = st.wYear;
        m_calMonth = st.wMonth;
        break;
    }
    default:
        break;
    }
}

void TopBarPopupWindow::ShowPopup(TopBarPopupKind kind, int anchorScreenX, int anchorScreenY, float dpiScale, HWND lastFgHwnd) noexcept {
    if (!m_hwnd) return;
    if (m_visible && m_kind == kind) {
        Hide();
        return;
    }
    m_kind = kind;
    m_lastFgHwnd = lastFgHwnd;
    m_dpiScale = dpiScale >= 0.75f ? dpiScale : 1.0f;
    RefreshPopupData();

    switch (kind) {
    case TopBarPopupKind::BrandHub:
        m_logW = 244.0f;
        m_logH = 334.0f;
        break;
    case TopBarPopupKind::Ime:
        m_logW = 260.0f;
        m_logH = 84.0f + static_cast<float>(m_ime.profiles.size()) * 34.0f;
        if (m_logH < 130.0f) m_logH = 130.0f;
        if (m_logH > 360.0f) m_logH = 360.0f;
        break;
    case TopBarPopupKind::Network:
        m_logW = 300.0f;
        m_logH = 104.0f + static_cast<float>(m_net.adapters.size()) * 44.0f + (m_net.activeVpnName.empty() ? 0.0f : 32.0f);
        if (m_logH < 150.0f) m_logH = 150.0f;
        break;
    case TopBarPopupKind::Bluetooth:
        m_logW = 300.0f;
        m_logH = 104.0f + static_cast<float>(m_bt.devices.size() > 6 ? 6 : m_bt.devices.size()) * 36.0f;
        if (m_logH < 150.0f) m_logH = 150.0f;
        break;
    case TopBarPopupKind::Volume:
        m_logW = 280.0f;
        m_logH = 116.0f;
        break;
    case TopBarPopupKind::QuickPanel:
        m_logW = 320.0f;
        m_logH = 268.0f;
        break;
    case TopBarPopupKind::Notifications:
        m_logW = 280.0f;
        m_logH = 148.0f;
        break;
    case TopBarPopupKind::Calendar:
        m_logW = 312.0f;
        m_logH = 336.0f;
        break;
    default:
        return;
    }

    m_winW = static_cast<int>(m_logW * m_dpiScale);
    m_winH = static_cast<int>(m_logH * m_dpiScale);

    HMONITOR mon = MonitorFromPoint(POINT{ anchorScreenX, anchorScreenY }, MONITOR_DEFAULTTOPRIMARY);
    MONITORINFO mi{};
    mi.cbSize = sizeof(mi);
    GetMonitorInfoW(mon, &mi);

    int x = (kind == TopBarPopupKind::BrandHub) ? anchorScreenX : (anchorScreenX - m_winW / 2);
    int y = anchorScreenY + static_cast<int>(6.0f * m_dpiScale);
    int pad = static_cast<int>(8.0f * m_dpiScale);
    if (x + m_winW > mi.rcMonitor.right - pad) x = mi.rcMonitor.right - pad - m_winW;
    if (x < mi.rcMonitor.left + pad) x = mi.rcMonitor.left + pad;
    if (y + m_winH > mi.rcMonitor.bottom - pad) y = mi.rcMonitor.bottom - pad - m_winH;

    SetWindowPos(m_hwnd, HWND_TOPMOST, x, y, m_winW, m_winH, SWP_SHOWWINDOW);
    ReleaseBrushes();
    m_surface.Resize(m_winW, m_winH, m_dpiScale);
    m_visible = true;
    SetForegroundWindow(m_hwnd);
    Render();
}

void TopBarPopupWindow::Hide() noexcept {
    if (!m_hwnd) return;
    m_visible = false;
    m_kind = TopBarPopupKind::None;
    m_draggingVol = false;
    m_draggingBright = false;
    m_hoverY = -1.0f;
    ShowWindow(m_hwnd, SW_HIDE);
}

void TopBarPopupWindow::Destroy() noexcept {
    Hide();
    ReleaseBrushes();
    m_fontTitle.Reset();
    m_fontBody.Reset();
    m_fontSmall.Reset();
    m_surface.Destroy();
    if (m_hwnd) {
        DestroyWindow(m_hwnd);
        m_hwnd = nullptr;
    }
}

void TopBarPopupWindow::Render() noexcept {
    if (!m_visible || !m_surface.IsValid()) return;
    ID2D1DeviceContext* ctx = m_surface.BeginDraw();
    if (!ctx) return;

    EnsureBrushes(ctx);
    ctx->Clear(D2D1::ColorF(0, 0, 0, 0));

    D2D1_ROUNDED_RECT panel{ D2D1::RectF(1.0f, 1.0f, m_logW - 1.0f, m_logH - 1.0f), tokens::kRadiusFloat, tokens::kRadiusFloat };
    ctx->FillRoundedRectangle(panel, m_bgBrush.Get());
    ctx->DrawRoundedRectangle(panel, m_rimBrush.Get(), 1.0f);

    const float pad = 14.0f;
    auto drawText = [&](IDWriteTextFormat* fmt, const wchar_t* txt, D2D1_RECT_F rc, ID2D1Brush* br,
                        DWRITE_TEXT_ALIGNMENT align = DWRITE_TEXT_ALIGNMENT_LEADING) {
        if (!fmt || !txt) return;
        fmt->SetTextAlignment(align);
        ctx->DrawTextW(txt, static_cast<UINT32>(std::wcslen(txt)), fmt, rc, br);
    };

    if (m_kind == TopBarPopupKind::BrandHub) {
        // Header with glowing FluidOrb + TAOVIEW v3.3.0
        D2D1_ELLIPSE orbOuter{ D2D1::Point2F(pad + 20.0f, 32.0f), 17.0f, 17.0f };
        ctx->FillEllipse(orbOuter, m_accentBrush.Get());
        D2D1_ELLIPSE orbInner{ D2D1::Point2F(pad + 15.0f, 27.0f), 9.0f, 9.0f };
        ctx->FillEllipse(orbInner, m_greenBrush.Get());
        drawText(m_fontTitle.Get(), L"TAOVIEW", D2D1::RectF(pad + 48.0f, 12.0f, m_logW - pad, 34.0f), m_textPrim.Get());
        wchar_t verSub[48]{};
        std::swprintf(verSub, _countof(verSub), L"v%s · Native C++20", tokens::kVersionW);
        drawText(m_fontSmall.Get(), verSub, D2D1::RectF(pad + 48.0f, 34.0f, m_logW - pad, 50.0f), m_textSec.Get());

        ctx->DrawLine(D2D1::Point2F(pad, 58.0f), D2D1::Point2F(m_logW - pad, 58.0f), m_rimBrush.Get(), 1.0f);

        const wchar_t* items[6] = {
            L"设置中心",
            L"魔法工坊 (Magic Studio)",
            m_hubWidgetsEnabled ? L"隐藏小组件" : L"显示小组件",
            m_hubWallpaperEnabled ? L"关闭动态壁纸" : L"开启动态壁纸",
            m_hubHideNativeIcons ? L"显示原生图标" : L"隐藏原生图标",
            L"刷新桌面图层"
        };
        float y = 66.0f;
        for (int i = 0; i < 6; ++i) {
            D2D1_ROUNDED_RECT row{ D2D1::RectF(pad, y, m_logW - pad, y + 32.0f), 8.0f, 8.0f };
            bool hovered = (m_hoverY >= y && m_hoverY < y + 32.0f);
            ctx->FillRoundedRectangle(row, hovered ? m_hoverBrush.Get() : m_cardBrush.Get());
            drawText(m_fontBody.Get(), items[i], D2D1::RectF(pad + 12.0f, y, m_logW - pad - 10.0f, y + 32.0f), m_textPrim.Get());
            y += 35.0f;
        }

        ctx->DrawLine(D2D1::Point2F(pad, 279.0f), D2D1::Point2F(m_logW - pad, 279.0f), m_rimBrush.Get(), 1.0f);

        float exitY = 287.0f;
        D2D1_ROUNDED_RECT exitBtn{ D2D1::RectF(pad, exitY, m_logW - pad, exitY + 35.0f), 10.0f, 10.0f };
        ctx->FillRoundedRectangle(exitBtn, m_dangerBgBrush.Get());
        ctx->DrawRoundedRectangle(exitBtn, m_dangerRimBrush.Get(), 1.0f);
        drawText(m_fontBody.Get(), L"安全退出并恢复原生桌面", exitBtn.rect, m_dangerTextBrush.Get(), DWRITE_TEXT_ALIGNMENT_CENTER);
    } else if (m_kind == TopBarPopupKind::Ime) {
        drawText(m_fontTitle.Get(), L"输入法切换", D2D1::RectF(pad, 12, m_logW - pad, 34), m_textPrim.Get());
        D2D1_ROUNDED_RECT toggleBtn{ D2D1::RectF(m_logW - 88, 10, m_logW - pad, 34), 8.0f, 8.0f };
        ctx->FillRoundedRectangle(toggleBtn, m_accentBrush.Get());
        drawText(m_fontSmall.Get(), m_ime.isChineseMode ? L"切换英文" : L"切换中文",
                 toggleBtn.rect, m_textPrim.Get(), DWRITE_TEXT_ALIGNMENT_CENTER);

        float y = 46.0f;
        for (size_t i = 0; i < m_ime.profiles.size() && y + 30.0f < m_logH - 10.0f; ++i) {
            const auto& p = m_ime.profiles[i];
            D2D1_ROUNDED_RECT row{ D2D1::RectF(pad, y, m_logW - pad, y + 28.0f), 8.0f, 8.0f };
            ctx->FillRoundedRectangle(row, p.isActive ? m_accentBrush.Get() : m_cardBrush.Get());
            drawText(m_fontBody.Get(), p.shortBadge.c_str(), D2D1::RectF(pad + 8, y + 4, pad + 36, y + 24), m_textPrim.Get());
            drawText(m_fontBody.Get(), p.displayName.c_str(), D2D1::RectF(pad + 38, y + 4, m_logW - pad - 8, y + 24), m_textPrim.Get());
            y += 34.0f;
        }
    } else if (m_kind == TopBarPopupKind::Network) {
        drawText(m_fontTitle.Get(), m_net.isOnline ? L"网络已连接" : L"网络未连接",
                 D2D1::RectF(pad, 12, m_logW - pad, 34), m_textPrim.Get());
        float y = 44.0f;
        for (const auto& ad : m_net.adapters) {
            D2D1_ROUNDED_RECT row{ D2D1::RectF(pad, y, m_logW - pad, y + 38.0f), 8.0f, 8.0f };
            ctx->FillRoundedRectangle(row, m_cardBrush.Get());
            std::wstring title = (ad.isWifi && !ad.ssid.empty()) ? (L"Wi-Fi · " + ad.ssid) : (L"以太网 · " + ad.name);
            drawText(m_fontBody.Get(), title.c_str(), D2D1::RectF(pad + 10, y + 4, m_logW - pad - 50, y + 22), m_textPrim.Get());
            wchar_t sub[96]{};
            if (ad.isWifi) {
                std::swprintf(sub, _countof(sub), L"信号 %d%% · IP %s", ad.signalQuality, ad.ipv4.c_str());
            } else {
                std::swprintf(sub, _countof(sub), L"%llu Mbps · IP %s", ad.linkSpeedMbps, ad.ipv4.c_str());
            }
            drawText(m_fontSmall.Get(), sub, D2D1::RectF(pad + 10, y + 21, m_logW - pad - 10, y + 36), m_textSec.Get());
            y += 44.0f;
        }
        if (!m_net.activeVpnName.empty()) {
            std::wstring vpn = L"VPN 隧道: " + m_net.activeVpnName;
            drawText(m_fontSmall.Get(), vpn.c_str(), D2D1::RectF(pad, y, m_logW - pad, y + 22), m_greenBrush.Get());
            y += 28.0f;
        }
        D2D1_ROUNDED_RECT btn{ D2D1::RectF(pad, m_logH - 38.0f, m_logW - pad, m_logH - 12.0f), 8.0f, 8.0f };
        ctx->FillRoundedRectangle(btn, m_cardBrush.Get());
        drawText(m_fontBody.Get(), L"打开 Windows 网络设置", btn.rect, m_textPrim.Get(), DWRITE_TEXT_ALIGNMENT_CENTER);
    } else if (m_kind == TopBarPopupKind::Bluetooth) {
        const wchar_t* hdr = !m_bt.hardwarePresent ? L"未检测到蓝牙适配器"
                           : (m_bt.radioOn ? L"蓝牙 · 已开启" : L"蓝牙 · 已关闭");
        drawText(m_fontTitle.Get(), hdr, D2D1::RectF(pad, 12, m_logW - pad, 34), m_textPrim.Get());
        float y = 44.0f;
        for (size_t i = 0; i < m_bt.devices.size() && i < 6; ++i) {
            const auto& d = m_bt.devices[i];
            D2D1_ROUNDED_RECT row{ D2D1::RectF(pad, y, m_logW - pad, y + 30.0f), 8.0f, 8.0f };
            ctx->FillRoundedRectangle(row, m_cardBrush.Get());
            ctx->FillEllipse(D2D1::Ellipse(D2D1::Point2F(pad + 12, y + 15), 3.5f, 3.5f),
                             d.connected ? m_greenBrush.Get() : m_textSec.Get());
            drawText(m_fontBody.Get(), d.name.c_str(), D2D1::RectF(pad + 22, y + 5, m_logW - pad - 54, y + 25), m_textPrim.Get());
            drawText(m_fontSmall.Get(), d.connected ? L"已连接" : d.category.c_str(),
                     D2D1::RectF(m_logW - pad - 52, y + 7, m_logW - pad - 8, y + 24), m_textSec.Get(), DWRITE_TEXT_ALIGNMENT_TRAILING);
            y += 36.0f;
        }
        D2D1_ROUNDED_RECT btn{ D2D1::RectF(pad, m_logH - 38.0f, m_logW - pad, m_logH - 12.0f), 8.0f, 8.0f };
        ctx->FillRoundedRectangle(btn, m_cardBrush.Get());
        drawText(m_fontBody.Get(), L"打开蓝牙与设备设置", btn.rect, m_textPrim.Get(), DWRITE_TEXT_ALIGNMENT_CENTER);
    } else if (m_kind == TopBarPopupKind::Volume) {
        wchar_t hdr[64]{};
        std::swprintf(hdr, _countof(hdr), L"主音量 · %d%%%s", m_audio.volumePercent, m_audio.muted ? L" (静音)" : L"");
        drawText(m_fontTitle.Get(), hdr, D2D1::RectF(pad, 12, m_logW - pad, 34), m_textPrim.Get());

        // Interactive volume track (x: 16..264, y: 48..60)
        D2D1_ROUNDED_RECT trk{ D2D1::RectF(16, 48, m_logW - 16, 58), 5.0f, 5.0f };
        ctx->FillRoundedRectangle(trk, m_trackBrush.Get());
        float fillW = (m_logW - 32.0f) * (static_cast<float>(m_audio.volumePercent) / 100.0f);
        if (fillW > 2.0f) {
            ctx->FillRoundedRectangle(D2D1::RoundedRect(D2D1::RectF(16, 48, 16 + fillW, 58), 5.0f, 5.0f), m_accentBrush.Get());
        }
        ctx->FillEllipse(D2D1::Ellipse(D2D1::Point2F(16 + fillW, 53.0f), 7.0f, 7.0f), m_textPrim.Get());

        D2D1_ROUNDED_RECT muteBtn{ D2D1::RectF(pad, 74, 126, 102), 8.0f, 8.0f };
        ctx->FillRoundedRectangle(muteBtn, m_audio.muted ? m_accentBrush.Get() : m_cardBrush.Get());
        drawText(m_fontBody.Get(), m_audio.muted ? L"取消静音" : L"静音", muteBtn.rect, m_textPrim.Get(), DWRITE_TEXT_ALIGNMENT_CENTER);

        D2D1_ROUNDED_RECT sndBtn{ D2D1::RectF(136, 74, m_logW - pad, 102), 8.0f, 8.0f };
        ctx->FillRoundedRectangle(sndBtn, m_cardBrush.Get());
        drawText(m_fontBody.Get(), L"声音设置", sndBtn.rect, m_textPrim.Get(), DWRITE_TEXT_ALIGNMENT_CENTER);
    } else if (m_kind == TopBarPopupKind::QuickPanel) {
        drawText(m_fontTitle.Get(), L"快速控制中心", D2D1::RectF(pad, 12, m_logW - pad, 34), m_textPrim.Get());

        // 2x2 Quick tiles (y: 42..126)
        float tileW = (m_logW - pad * 2.0f - 10.0f) * 0.5f;
        const wchar_t* labels[4] = {
            m_net.isOnline ? L"网络 · 已连" : L"网络 · 断开",
            m_bt.radioOn ? L"蓝牙 · 开启" : L"蓝牙 · 关闭",
            m_notif.doNotDisturb ? L"勿扰 · 开启" : L"勿扰 · 关闭",
            L"锁定屏幕"
        };
        bool active[4] = { m_net.isOnline, m_bt.radioOn, m_notif.doNotDisturb, false };
        for (int i = 0; i < 4; ++i) {
            float tx = pad + (i % 2) * (tileW + 10.0f);
            float ty = 42.0f + (i / 2) * 44.0f;
            D2D1_ROUNDED_RECT tr{ D2D1::RectF(tx, ty, tx + tileW, ty + 36.0f), 10.0f, 10.0f };
            ctx->FillRoundedRectangle(tr, active[i] ? m_accentBrush.Get() : m_cardBrush.Get());
            drawText(m_fontBody.Get(), labels[i], tr.rect, m_textPrim.Get(), DWRITE_TEXT_ALIGNMENT_CENTER);
        }

        // Volume slider (y: 142..172)
        wchar_t vLbl[32];
        std::swprintf(vLbl, _countof(vLbl), L"音量 %d%%", m_audio.volumePercent);
        drawText(m_fontSmall.Get(), vLbl, D2D1::RectF(pad, 136, m_logW - pad, 152), m_textSec.Get());
        ctx->FillRoundedRectangle(D2D1::RoundedRect(D2D1::RectF(pad, 156, m_logW - pad, 166), 5, 5), m_trackBrush.Get());
        float vw = (m_logW - pad * 2.0f) * (static_cast<float>(m_audio.volumePercent) / 100.0f);
        if (vw > 2.0f) ctx->FillRoundedRectangle(D2D1::RoundedRect(D2D1::RectF(pad, 156, pad + vw, 166), 5, 5), m_accentBrush.Get());

        // Brightness slider (y: 180..210)
        wchar_t bLbl[48];
        if (m_bright.supported) std::swprintf(bLbl, _countof(bLbl), L"亮度 %d%%", m_bright.percent);
        else std::wcscpy(bLbl, L"亮度 (DDC/CI 不可用)");
        drawText(m_fontSmall.Get(), bLbl, D2D1::RectF(pad, 178, m_logW - pad, 194), m_textSec.Get());
        ctx->FillRoundedRectangle(D2D1::RoundedRect(D2D1::RectF(pad, 198, m_logW - pad, 208), 5, 5), m_trackBrush.Get());
        float bw = (m_logW - pad * 2.0f) * (static_cast<float>(m_bright.percent) / 100.0f);
        if (bw > 2.0f) ctx->FillRoundedRectangle(D2D1::RoundedRect(D2D1::RectF(pad, 198, pad + bw, 208), 5, 5), m_accentBrush.Get());

        // Bottom settings button
        D2D1_ROUNDED_RECT setBtn{ D2D1::RectF(pad, 224, m_logW - pad, 254), 8.0f, 8.0f };
        ctx->FillRoundedRectangle(setBtn, m_cardBrush.Get());
        drawText(m_fontBody.Get(), L"打开 TaoView 设置", setBtn.rect, m_textPrim.Get(), DWRITE_TEXT_ALIGNMENT_CENTER);
    } else if (m_kind == TopBarPopupKind::Notifications) {
        drawText(m_fontTitle.Get(), L"通知与勿扰", D2D1::RectF(pad, 12, m_logW - pad, 34), m_textPrim.Get());
        D2D1_ROUNDED_RECT dndBtn{ D2D1::RectF(pad, 48, m_logW - pad, 82), 8.0f, 8.0f };
        ctx->FillRoundedRectangle(dndBtn, m_notif.doNotDisturb ? m_accentBrush.Get() : m_cardBrush.Get());
        drawText(m_fontBody.Get(), m_notif.doNotDisturb ? L"勿扰模式：已开启（点击关闭）" : L"勿扰模式：已关闭（点击开启）",
                 dndBtn.rect, m_textPrim.Get(), DWRITE_TEXT_ALIGNMENT_CENTER);

        D2D1_ROUNDED_RECT openBtn{ D2D1::RectF(pad, 94, m_logW - pad, 128), 8.0f, 8.0f };
        ctx->FillRoundedRectangle(openBtn, m_cardBrush.Get());
        drawText(m_fontBody.Get(), L"打开 Windows 通知中心 (Win+N)", openBtn.rect, m_textPrim.Get(), DWRITE_TEXT_ALIGNMENT_CENTER);
    } else if (m_kind == TopBarPopupKind::Calendar) {
        SYSTEMTIME today{};
        GetLocalTime(&today);
        wchar_t hdr[64]{};
        std::swprintf(hdr, _countof(hdr), L"%d年 %d月", m_calYear, m_calMonth);
        drawText(m_fontTitle.Get(), hdr, D2D1::RectF(pad, 12, 180, 34), m_textPrim.Get());

        // Prev / Today / Next buttons
        D2D1_ROUNDED_RECT prevBtn{ D2D1::RectF(m_logW - 96, 10, m_logW - 68, 34), 6, 6 };
        D2D1_ROUNDED_RECT nextBtn{ D2D1::RectF(m_logW - 42, 10, m_logW - 14, 34), 6, 6 };
        ctx->FillRoundedRectangle(prevBtn, m_cardBrush.Get());
        ctx->FillRoundedRectangle(nextBtn, m_cardBrush.Get());
        drawText(m_fontBody.Get(), L"<", prevBtn.rect, m_textPrim.Get(), DWRITE_TEXT_ALIGNMENT_CENTER);
        drawText(m_fontBody.Get(), L">", nextBtn.rect, m_textPrim.Get(), DWRITE_TEXT_ALIGNMENT_CENTER);

        std::wstring fullLunar = lunar::GetFullLunarString(today.wYear, today.wMonth, today.wDay);
        drawText(m_fontSmall.Get(), fullLunar.c_str(), D2D1::RectF(pad, 36, m_logW - pad, 54), m_textSec.Get());

        static constexpr const wchar_t* kCols[7] = { L"日", L"一", L"二", L"三", L"四", L"五", L"六" };
        float cellW = (m_logW - pad * 2.0f) / 7.0f;
        for (int c = 0; c < 7; ++c) {
            drawText(m_fontSmall.Get(), kCols[c],
                     D2D1::RectF(pad + c * cellW, 58, pad + (c + 1) * cellW, 74),
                     m_textSec.Get(), DWRITE_TEXT_ALIGNMENT_CENTER);
        }

        int firstDow = lunar::GetDayOfWeek(m_calYear, m_calMonth, 1);
        int days = lunar::GetDaysInSolarMonth(m_calYear, m_calMonth);
        for (int d = 1; d <= days; ++d) {
            int slot = firstDow + d - 1;
            int row = slot / 7;
            int col = slot % 7;
            float cx = pad + col * cellW;
            float cy = 78.0f + row * 40.0f;
            bool isToday = (m_calYear == today.wYear && m_calMonth == today.wMonth && d == today.wDay);
            if (isToday) {
                ctx->FillRoundedRectangle(D2D1::RoundedRect(D2D1::RectF(cx + 2, cy, cx + cellW - 2, cy + 36), 8, 8),
                                          m_accentBrush.Get());
            }
            wchar_t dStr[8];
            std::swprintf(dStr, _countof(dStr), L"%d", d);
            drawText(m_fontBody.Get(), dStr, D2D1::RectF(cx, cy + 2, cx + cellW, cy + 20),
                     m_textPrim.Get(), DWRITE_TEXT_ALIGNMENT_CENTER);
            std::wstring shortL = lunar::GetShortLunarDay(m_calYear, m_calMonth, d);
            drawText(m_fontSmall.Get(), shortL.c_str(), D2D1::RectF(cx, cy + 19, cx + cellW, cy + 35),
                     isToday ? m_textPrim.Get() : m_textSec.Get(), DWRITE_TEXT_ALIGNMENT_CENTER);
        }
    }

    m_surface.EndDraw();
}

void TopBarPopupWindow::HandleDrag(float dipX, float dipY) noexcept {
    (void)dipY;
    const float pad = (m_kind == TopBarPopupKind::Volume) ? 16.0f : 14.0f;
    float trackW = m_logW - pad * 2.0f;
    if (trackW < 10.0f) return;
    float ratio = (dipX - pad) / trackW;
    if (ratio < 0.0f) ratio = 0.0f;
    if (ratio > 1.0f) ratio = 1.0f;
    int pct = static_cast<int>(ratio * 100.0f + 0.5f);

    if (m_draggingVol) {
        m_audio.volumePercent = pct;
        hw::SetMasterVolume(pct);
        Render();
        if (m_onAction) m_onAction(m_ctx, 2);
    } else if (m_draggingBright && m_bright.supported) {
        m_bright.percent = pct;
        hw::SetMonitorBrightnessPercent(pct);
        Render();
    }
}

void TopBarPopupWindow::HandleClick(float dipX, float dipY) noexcept {
    const float pad = 14.0f;
    if (m_kind == TopBarPopupKind::BrandHub) {
        if (dipY >= 12.0f && dipY < 56.0f) {
            Hide();
            if (m_onAction) m_onAction(m_ctx, 12); // Header orb toggles dynamic wallpaper
            return;
        }
        int rowIdx = static_cast<int>((dipY - 66.0f) / 35.0f);
        if (dipY >= 66.0f && rowIdx >= 0 && rowIdx < 6 && (dipY - (66.0f + rowIdx * 35.0f)) <= 32.0f) {
            Hide();
            if (m_onAction) {
                static constexpr int kActions[6] = { 1, 10, 11, 12, 13, 14 };
                m_onAction(m_ctx, kActions[rowIdx]);
            }
            return;
        }
        if (dipY >= 285.0f && dipY <= 326.0f) {
            Hide();
            if (m_onAction) m_onAction(m_ctx, 15); // Safe Exit & Restore Native Desktop
            return;
        }
        return;
    } else if (m_kind == TopBarPopupKind::Ime) {
        if (dipX >= m_logW - 88 && dipY >= 10 && dipY <= 34) {
            ime::ToggleChineseEnglishMode(m_lastFgHwnd);
            Hide();
            return;
        }
        int idx = static_cast<int>((dipY - 46.0f) / 34.0f);
        if (dipY >= 46.0f && idx >= 0 && static_cast<size_t>(idx) < m_ime.profiles.size()) {
            ime::ActivateProfile(m_lastFgHwnd, m_ime.profiles[idx]);
            Hide();
        }
    } else if (m_kind == TopBarPopupKind::Network) {
        if (dipY >= m_logH - 40.0f) {
            OpenSettingsUri(L"ms-settings:network");
            Hide();
        }
    } else if (m_kind == TopBarPopupKind::Bluetooth) {
        if (dipY >= m_logH - 40.0f) {
            OpenSettingsUri(L"ms-settings:bluetooth");
            Hide();
        }
    } else if (m_kind == TopBarPopupKind::Volume) {
        if (dipY >= 42 && dipY <= 66) {
            m_draggingVol = true;
            HandleDrag(dipX, dipY);
            m_draggingVol = false;
        } else if (dipY >= 74 && dipY <= 102) {
            if (dipX < 130) {
                m_audio.muted = !m_audio.muted;
                hw::SetMasterMute(m_audio.muted);
                Render();
                if (m_onAction) m_onAction(m_ctx, 2);
            } else {
                OpenSettingsUri(L"ms-settings:sound");
                Hide();
            }
        }
    } else if (m_kind == TopBarPopupKind::QuickPanel) {
        float tileW = (m_logW - pad * 2.0f - 10.0f) * 0.5f;
        if (dipY >= 42 && dipY <= 78) {
            if (dipX < pad + tileW) OpenSettingsUri(L"ms-settings:network");
            else OpenSettingsUri(L"ms-settings:bluetooth");
            Hide();
        } else if (dipY >= 86 && dipY <= 122) {
            if (dipX < pad + tileW) {
                m_notif.doNotDisturb = !m_notif.doNotDisturb;
                hw::SetDoNotDisturb(m_notif.doNotDisturb);
                Render();
                if (m_onAction) m_onAction(m_ctx, 2);
            } else {
                Hide();
                hw::TriggerLockWorkstation();
            }
        } else if (dipY >= 148 && dipY <= 174) {
            m_draggingVol = true;
            HandleDrag(dipX, dipY);
            m_draggingVol = false;
        } else if (dipY >= 190 && dipY <= 216) {
            m_draggingBright = true;
            HandleDrag(dipX, dipY);
            m_draggingBright = false;
        } else if (dipY >= 224 && dipY <= 254) {
            Hide();
            if (m_onAction) m_onAction(m_ctx, 1); // Open Settings
        }
    } else if (m_kind == TopBarPopupKind::Notifications) {
        if (dipY >= 48 && dipY <= 82) {
            m_notif.doNotDisturb = !m_notif.doNotDisturb;
            hw::SetDoNotDisturb(m_notif.doNotDisturb);
            Render();
            if (m_onAction) m_onAction(m_ctx, 2);
        } else if (dipY >= 94 && dipY <= 128) {
            Hide();
            hw::OpenWindowsNotificationCenter();
        }
    } else if (m_kind == TopBarPopupKind::Calendar) {
        if (dipY >= 10 && dipY <= 34) {
            if (dipX >= m_logW - 96 && dipX <= m_logW - 68) {
                if (--m_calMonth < 1) { m_calMonth = 12; --m_calYear; }
                Render();
            } else if (dipX >= m_logW - 42 && dipX <= m_logW - 14) {
                if (++m_calMonth > 12) { m_calMonth = 1; ++m_calYear; }
                Render();
            }
        }
    }
}

LRESULT CALLBACK TopBarPopupWindow::WndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp) {
    if (msg == WM_NCCREATE) {
        auto* cs = reinterpret_cast<CREATESTRUCTW*>(lp);
        SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(cs->lpCreateParams));
        return TRUE;
    }
    auto* self = reinterpret_cast<TopBarPopupWindow*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
    if (!self) return DefWindowProcW(hwnd, msg, wp, lp);

    switch (msg) {
    case WM_ACTIVATE:
        if (LOWORD(wp) == WA_INACTIVE && self->m_visible) {
            self->Hide();
        }
        return 0;
    case WM_KEYDOWN:
        if (wp == VK_ESCAPE) self->Hide();
        return 0;
    case WM_LBUTTONDOWN: {
        float dipX = static_cast<float>(static_cast<short>(LOWORD(lp))) / self->m_dpiScale;
        float dipY = static_cast<float>(static_cast<short>(HIWORD(lp))) / self->m_dpiScale;
        if ((self->m_kind == TopBarPopupKind::Volume && dipY >= 42 && dipY <= 66) ||
            (self->m_kind == TopBarPopupKind::QuickPanel && dipY >= 148 && dipY <= 174)) {
            self->m_draggingVol = true;
            SetCapture(hwnd);
            self->HandleDrag(dipX, dipY);
            return 0;
        }
        if (self->m_kind == TopBarPopupKind::QuickPanel && dipY >= 190 && dipY <= 216) {
            self->m_draggingBright = true;
            SetCapture(hwnd);
            self->HandleDrag(dipX, dipY);
            return 0;
        }
        return 0;
    }
    case WM_MOUSEMOVE: {
        float dipX = static_cast<float>(static_cast<short>(LOWORD(lp))) / self->m_dpiScale;
        float dipY = static_cast<float>(static_cast<short>(HIWORD(lp))) / self->m_dpiScale;
        if (self->m_draggingVol || self->m_draggingBright) {
            self->HandleDrag(dipX, dipY);
        } else if (self->m_kind == TopBarPopupKind::BrandHub) {
            self->m_hoverY = dipY;
            TRACKMOUSEEVENT tme{ sizeof(tme), TME_LEAVE, hwnd, 0 };
            TrackMouseEvent(&tme);
            self->Render();
        }
        return 0;
    }
    case WM_MOUSELEAVE:
        if (self->m_hoverY >= 0.0f) {
            self->m_hoverY = -1.0f;
            self->Render();
        }
        return 0;
    case WM_LBUTTONUP: {
        if (self->m_draggingVol || self->m_draggingBright) {
            self->m_draggingVol = false;
            self->m_draggingBright = false;
            ReleaseCapture();
            return 0;
        }
        float dipX = static_cast<float>(static_cast<short>(LOWORD(lp))) / self->m_dpiScale;
        float dipY = static_cast<float>(static_cast<short>(HIWORD(lp))) / self->m_dpiScale;
        self->HandleClick(dipX, dipY);
        return 0;
    }
    }
    return DefWindowProcW(hwnd, msg, wp, lp);
}

} // namespace tao::topbar
