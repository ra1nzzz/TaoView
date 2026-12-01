#include "dock_window.h"
#include "tokens.h"
#include <shellapi.h>
#include <shobjidl.h>
#include <psapi.h>
#include <cstring>
#include <cmath>

using Microsoft::WRL::ComPtr;

namespace tao::dock {

DockWindow* DockWindow::s_instance = nullptr;

namespace {

constexpr UINT_PTR kAnimTimerId = 10;
constexpr UINT_PTR kReconcileTimerId = 11;
constexpr float kBaseSlotPitchDip = 58.0f;
constexpr float kIconBoxDip = 48.0f;
constexpr float kCapsPadX = 16.0f;
constexpr float kPillBottomMarginDip = 10.0f;
constexpr float kPillHeightDip = 64.0f;

struct EnumCtx {
    DockWindow* dock;
    DockItem* items;
    int* count;
    int maxCount;
};

bool IsTaskbarCandidate(HWND hwnd) noexcept {
    if (!IsWindowVisible(hwnd)) return false;
    LONG_PTR ex = GetWindowLongPtrW(hwnd, GWL_EXSTYLE);
    if (ex & WS_EX_TOOLWINDOW) return false;
    if (GetWindow(hwnd, GW_OWNER) != nullptr && !(ex & WS_EX_APPWINDOW)) return false;
    int len = GetWindowTextLengthW(hwnd);
    if (len <= 0) return false;
    RECT rc{};
    GetWindowRect(hwnd, &rc);
    if ((rc.right - rc.left) < 40 || (rc.bottom - rc.top) < 40) return false;
    wchar_t cls[64]{};
    GetClassNameW(hwnd, cls, _countof(cls));
    if (_wcsicmp(cls, L"Progman") == 0 || _wcsicmp(cls, L"WorkerW") == 0 ||
        _wcsicmp(cls, L"Shell_TrayWnd") == 0 ||
        wcsncmp(cls, L"TaoView", 7) == 0) {
        return false;
    }
    return true;
}

} // namespace

ComPtr<ID2D1Bitmap> DockWindow::ExtractIconBitmap(HWND hwnd, const wchar_t* exePath, ID2D1DeviceContext* ctx) noexcept {
    if (!m_wic || !ctx) return nullptr;
    HICON hIcon = nullptr;
    if (hwnd && IsWindow(hwnd)) {
        DWORD_PTR res = 0;
        if (SendMessageTimeoutW(hwnd, WM_GETICON, ICON_BIG, 0, SMTO_ABORTIFHUNG, 60, &res) && res) {
            hIcon = reinterpret_cast<HICON>(res);
        }
        if (!hIcon) {
            hIcon = reinterpret_cast<HICON>(GetClassLongPtrW(hwnd, GCLP_HICON));
        }
    }
    bool ownsIcon = false;
    if (!hIcon && exePath && *exePath) {
        SHFILEINFOW sfi{};
        if (SHGetFileInfoW(exePath, 0, &sfi, sizeof(sfi), SHGFI_ICON | SHGFI_LARGEICON) && sfi.hIcon) {
            hIcon = sfi.hIcon;
            ownsIcon = true;
        }
    }
    if (!hIcon) return nullptr;

    ComPtr<IWICBitmap> wicBmp;
    HRESULT hr = m_wic->CreateBitmapFromHICON(hIcon, &wicBmp);
    if (ownsIcon) DestroyIcon(hIcon);
    if (FAILED(hr) || !wicBmp) return nullptr;

    ComPtr<IWICFormatConverter> conv;
    if (FAILED(m_wic->CreateFormatConverter(&conv))) return nullptr;
    if (FAILED(conv->Initialize(wicBmp.Get(), GUID_WICPixelFormat32bppPBGRA,
                                WICBitmapDitherTypeNone, nullptr, 0.0, WICBitmapPaletteTypeCustom))) {
        return nullptr;
    }
    ComPtr<ID2D1Bitmap> d2dBmp;
    ctx->CreateBitmapFromWicBitmap(conv.Get(), nullptr, &d2dBmp);
    return d2dBmp;
}

void DockWindow::RefreshItems() noexcept {
    DockItem next[kMaxItems]{};
    int count = 0;

    // Slot 0: Start launcher
    next[count].isStartButton = true;
    next[count].isRunning = false;
    std::wcscpy(next[count].title, L"开始");
    ++count;

    // Pinned built-in anchors (Explorer, Edge) + Live running windows (deduped by exePath)
    struct PinDef { const wchar_t* title; const wchar_t* exe; };
    static constexpr PinDef kPins[] = {
        { L"文件资源管理器", L"C:\\Windows\\explorer.exe" },
        { L"记事本", L"C:\\Windows\\System32\\notepad.exe" },
    };
    for (const auto& pin : kPins) {
        if (count >= kMaxItems) break;
        next[count].isStartButton = false;
        next[count].isRunning = false;
        std::wcsncpy(next[count].title, pin.title, _countof(next[count].title) - 1);
        std::wcsncpy(next[count].exePath, pin.exe, _countof(next[count].exePath) - 1);
        ++count;
    }

    struct LocalEnum {
        static BOOL CALLBACK Cb(HWND hwnd, LPARAM lp) {
            auto* c = reinterpret_cast<EnumCtx*>(lp);
            if (*c->count >= c->maxCount) return FALSE;
            if (!IsTaskbarCandidate(hwnd)) return TRUE;

            DWORD pid = 0;
            GetWindowThreadProcessId(hwnd, &pid);
            wchar_t exe[260]{};
            HANDLE hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid);
            if (hProc) {
                DWORD sz = _countof(exe);
                QueryFullProcessImageNameW(hProc, 0, exe, &sz);
                CloseHandle(hProc);
            }

            // Match pinned slot first
            for (int i = 1; i < *c->count; ++i) {
                if (!c->items[i].isRunning && exe[0] && _wcsicmp(c->items[i].exePath, exe) == 0) {
                    c->items[i].isRunning = true;
                    c->items[i].targetHwnd = hwnd;
                    GetWindowTextW(hwnd, c->items[i].title, _countof(c->items[i].title));
                    return TRUE;
                }
            }
            // Avoid duplicates for same hwnd
            int idx = (*c->count)++;
            c->items[idx].isRunning = true;
            c->items[idx].targetHwnd = hwnd;
            GetWindowTextW(hwnd, c->items[idx].title, _countof(c->items[idx].title));
            std::wcsncpy(c->items[idx].exePath, exe, _countof(c->items[idx].exePath) - 1);
            return TRUE;
        }
    };
    EnumCtx ectx{ this, next, &count, kMaxItems };
    EnumWindows(LocalEnum::Cb, reinterpret_cast<LPARAM>(&ectx));

    // Preserve previous springs & icon bitmaps where identity matches
    for (int i = 0; i < count; ++i) {
        for (int j = 0; j < m_itemCount; ++j) {
            bool same = (next[i].isStartButton && m_items[j].isStartButton) ||
                        (next[i].targetHwnd && next[i].targetHwnd == m_items[j].targetHwnd) ||
                        (next[i].exePath[0] && _wcsicmp(next[i].exePath, m_items[j].exePath) == 0);
            if (same) {
                next[i].scaleSpring = m_items[j].scaleSpring;
                next[i].iconBmp = m_items[j].iconBmp;
                break;
            }
        }
        m_items[i] = next[i];
    }
    m_itemCount = count;

    // Resize host window cleanly based on slot count + magnification headroom
    float pillW = kCapsPadX * 2.0f + m_itemCount * kBaseSlotPitchDip + 84.0f;
    float pillH = 128.0f;
    int pxW = static_cast<int>(pillW * m_dpiScale);
    int pxH = static_cast<int>(pillH * m_dpiScale);
    if (pxW != m_winW || pxH != m_winH) {
        m_winW = pxW;
        m_winH = pxH;
        HMONITOR mon = MonitorFromPoint(POINT{ 0, 0 }, MONITOR_DEFAULTTOPRIMARY);
        MONITORINFO mi{};
        mi.cbSize = sizeof(mi);
        GetMonitorInfoW(mon, &mi);
        int left = mi.rcMonitor.left + ((mi.rcMonitor.right - mi.rcMonitor.left) - m_winW) / 2;
        int top = mi.rcMonitor.bottom - m_winH;
        SetWindowPos(m_hwnd, HWND_TOPMOST, left, top, m_winW, m_winH, SWP_NOACTIVATE);
        m_surface.Resize(m_winW, m_winH, m_dpiScale);
    }
    Render();
}

int DockWindow::HitTestSlot(float dipX, float dipY) const noexcept {
    float logW = static_cast<float>(m_winW) / m_dpiScale;
    float logH = static_cast<float>(m_winH) / m_dpiScale;
    float pillY = logH - kPillBottomMarginDip - kPillHeightDip;
    if (dipY < pillY - 14.0f || dipY > logH) return -1;

    float totalSlotsW = m_itemCount * kBaseSlotPitchDip;
    float startX = (logW - totalSlotsW) * 0.5f;
    float relX = dipX - startX;
    if (relX < 0.0f || relX >= totalSlotsW) return -1;
    int slot = static_cast<int>(relX / kBaseSlotPitchDip);
    return (slot >= 0 && slot < m_itemCount) ? slot : -1;
}

void DockWindow::UpdateAnimationTick() noexcept {
    LARGE_INTEGER now{};
    QueryPerformanceCounter(&now);
    float dt = static_cast<float>(static_cast<double>(now.QuadPart - m_lastTick.QuadPart) /
                                  static_cast<double>(m_qpcFreq.QuadPart));
    m_lastTick = now;

    float logW = static_cast<float>(m_winW) / m_dpiScale;
    float totalSlotsW = m_itemCount * kBaseSlotPitchDip;
    float startX = (logW - totalSlotsW) * 0.5f;
    float hoverSlotFloat = (m_hoverDipX - startX) / kBaseSlotPitchDip - 0.5f;

    bool magEnabled = m_cfg.dockEnableMagnification;
    float maxScale = m_cfg.dockMagnificationScale;
    if (maxScale < 1.10f) maxScale = 1.10f;
    if (maxScale > 1.35f) maxScale = 1.35f;

    bool anyMoving = false;
    for (int i = 0; i < m_itemCount; ++i) {
        float target = 1.0f;
        if (m_hovering && magEnabled) {
            float factor = ComputeDockWaveFactor(std::fabs(static_cast<float>(i) - hoverSlotFloat));
            target = 1.0f + (maxScale - 1.0f) * factor;
        }
        m_items[i].scaleSpring.Step(target, dt);
        if (std::fabs(m_items[i].scaleSpring.value - target) > 0.001f ||
            std::fabs(m_items[i].scaleSpring.velocity) > 0.001f) {
            anyMoving = true;
        }
    }

    Render();
    if (!anyMoving && !m_hovering) {
        m_animating = false;
        KillTimer(m_hwnd, kAnimTimerId);
    }
}

void DockWindow::Render() noexcept {
    if (!m_cfg.dockEnabled) return;
    ID2D1DeviceContext* ctx = m_surface.BeginDraw();
    if (!ctx) return;

    ctx->Clear(D2D1::ColorF(0, 0, 0, 0));

    float logW = static_cast<float>(m_winW) / m_dpiScale;
    float logH = static_cast<float>(m_winH) / m_dpiScale;

    // Symmetric push-apart displacement without resizing layout container
    float totalExtra = 0.0f;
    for (int i = 0; i < m_itemCount; ++i) {
        totalExtra += (m_items[i].scaleSpring.value - 1.0f) * kBaseSlotPitchDip * 0.55f;
    }

    float pillW = kCapsPadX * 2.0f + m_itemCount * kBaseSlotPitchDip + totalExtra;
    float pillX = (logW - pillW) * 0.5f;
    float pillY = logH - kPillBottomMarginDip - kPillHeightDip;

    D2D1_ROUNDED_RECT pillRect{
        D2D1::RectF(pillX, pillY, pillX + pillW, pillY + kPillHeightDip),
        tokens::kRadiusCapsule, tokens::kRadiusCapsule
    };

    ComPtr<ID2D1SolidColorBrush> fillBrush, rimBrush, tileBrush, glyphBrush, activeDotBrush;
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(tokens::kSurfaceGlassDark), &fillBrush);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(tokens::kBorderHairline), &rimBrush);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(0x28FFFFFFu), &tileBrush);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(tokens::kTextPrimary), &glyphBrush);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(tokens::kCyanAccent), &activeDotBrush);

    ctx->FillRoundedRectangle(pillRect, fillBrush.Get());
    ctx->DrawRoundedRectangle(pillRect, rimBrush.Get(), 1.0f);

    float curX = pillX + kCapsPadX;
    for (int i = 0; i < m_itemCount; ++i) {
        float s = m_items[i].scaleSpring.value;
        float slotW = kBaseSlotPitchDip + (s - 1.0f) * kBaseSlotPitchDip * 0.55f;
        float cx = curX + slotW * 0.5f;
        float lift = (s - 1.0f) * 28.0f;
        float cy = pillY + kPillHeightDip * 0.5f - 2.0f - lift;
        curX += slotW;

        float box = kIconBoxDip * s;
        float half = box * 0.5f;
        float corner = 12.0f * s;
        D2D1_ROUNDED_RECT tileRect{
            D2D1::RectF(cx - half, cy - half, cx + half, cy + half),
            corner, corner
        };

        // Liquid glass squircle container (-20% smaller inner glyph via kDockInnerIconScale)
        ctx->FillRoundedRectangle(tileRect, tileBrush.Get());
        ctx->DrawRoundedRectangle(tileRect, rimBrush.Get(), 0.9f);

        if (!m_items[i].iconBmp && !m_items[i].isStartButton) {
            m_items[i].iconBmp = ExtractIconBitmap(m_items[i].targetHwnd, m_items[i].exePath, ctx);
        }

        float inner = box * tokens::kDockInnerIconScale;
        float innerHalf = inner * 0.5f;
        D2D1_RECT_F iconDst = D2D1::RectF(cx - innerHalf, cy - innerHalf, cx + innerHalf, cy + innerHalf);
        if (m_items[i].isStartButton) {
            float g = inner * 0.42f;
            float gap = 1.5f;
            ctx->FillRectangle(D2D1::RectF(cx - g - gap, cy - g - gap, cx - gap, cy - gap), glyphBrush.Get());
            ctx->FillRectangle(D2D1::RectF(cx + gap, cy - g - gap, cx + g + gap, cy - gap), glyphBrush.Get());
            ctx->FillRectangle(D2D1::RectF(cx - g - gap, cy + gap, cx - gap, cy + g + gap), glyphBrush.Get());
            ctx->FillRectangle(D2D1::RectF(cx + gap, cy + gap, cx + g + gap, cy + g + gap), glyphBrush.Get());
        } else if (m_items[i].iconBmp) {
            ctx->DrawBitmap(m_items[i].iconBmp.Get(), iconDst, 1.0f, D2D1_BITMAP_INTERPOLATION_MODE_LINEAR);
        } else {
            ctx->DrawRoundedRectangle(D2D1::RoundedRect(iconDst, 4.0f, 4.0f), glyphBrush.Get(), 1.4f);
        }

        if (m_items[i].isRunning) {
            ctx->FillEllipse(D2D1::Ellipse(D2D1::Point2F(cx, pillY + kPillHeightDip - 5.5f), 2.5f, 2.5f),
                             activeDotBrush.Get());
        }
    }

    m_surface.EndDraw();
}

void CALLBACK DockWindow::WinEventProc(HWINEVENTHOOK, DWORD, HWND, LONG, LONG, DWORD, DWORD) {
    if (s_instance && s_instance->m_hwnd) {
        PostMessageW(s_instance->m_hwnd, WM_APP + 1, 0, 0);
    }
}

bool DockWindow::Create(HINSTANCE hInst, gfx::SharedGfxDevice* shared, const AppConfig& cfg) noexcept {
    s_instance = this;
    m_hInst = hInst;
    m_shared = shared;
    m_cfg = cfg;
    QueryPerformanceFrequency(&m_qpcFreq);
    QueryPerformanceCounter(&m_lastTick);

    CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&m_wic));

    WNDCLASSEXW wc{};
    wc.cbSize = sizeof(wc);
    wc.lpfnWndProc = WndProc;
    wc.hInstance = hInst;
    wc.lpszClassName = L"TaoViewNativeDock";
    wc.hCursor = LoadCursorW(nullptr, IDC_ARROW);
    RegisterClassExW(&wc);

    HMONITOR mon = MonitorFromPoint(POINT{ 0, 0 }, MONITOR_DEFAULTTOPRIMARY);
    MONITORINFO mi{};
    mi.cbSize = sizeof(mi);
    GetMonitorInfoW(mon, &mi);
    UINT dpi = GetDpiForSystem();
    m_dpiScale = static_cast<float>(dpi) / 96.0f;

    m_winW = static_cast<int>(680.0f * m_dpiScale);
    m_winH = static_cast<int>(128.0f * m_dpiScale);
    int left = mi.rcMonitor.left + ((mi.rcMonitor.right - mi.rcMonitor.left) - m_winW) / 2;
    int top = mi.rcMonitor.bottom - m_winH;

    m_hwnd = CreateWindowExW(
        WS_EX_NOREDIRECTIONBITMAP | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
        wc.lpszClassName, L"TaoView Dock",
        WS_POPUP,
        left, top, m_winW, m_winH,
        nullptr, nullptr, hInst, this);
    if (!m_hwnd) return false;

    if (!m_surface.Create(shared, m_hwnd, m_winW, m_winH, m_dpiScale)) return false;
    m_preview.Create(hInst);

    m_hook = SetWinEventHook(EVENT_OBJECT_CREATE, EVENT_SYSTEM_FOREGROUND, nullptr,
                             WinEventProc, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
    SetTimer(m_hwnd, kReconcileTimerId, 4000, nullptr); // 4s event-backed fallback reconcile

    RefreshItems();
    ApplyConfig(cfg);
    return true;
}

void DockWindow::ApplyConfig(const AppConfig& cfg) noexcept {
    m_cfg = cfg;
    if (!m_hwnd) return;
    ShowWindow(m_hwnd, cfg.dockEnabled ? SW_SHOWNOACTIVATE : SW_HIDE);
    if (cfg.dockEnabled) Render();
    else m_preview.Hide();
}

void DockWindow::Destroy() noexcept {
    if (m_hook) { UnhookWinEvent(m_hook); m_hook = nullptr; }
    m_preview.Destroy();
    m_surface.Destroy();
    for (int i = 0; i < m_itemCount; ++i) m_items[i].iconBmp.Reset();
    m_wic.Reset();
    if (m_hwnd) {
        KillTimer(m_hwnd, kAnimTimerId);
        KillTimer(m_hwnd, kReconcileTimerId);
        DestroyWindow(m_hwnd);
        m_hwnd = nullptr;
    }
    s_instance = nullptr;
}

LRESULT CALLBACK DockWindow::WndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp) {
    if (msg == WM_NCCREATE) {
        auto* cs = reinterpret_cast<CREATESTRUCTW*>(lp);
        SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(cs->lpCreateParams));
        return TRUE;
    }
    auto* self = reinterpret_cast<DockWindow*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
    if (!self) return DefWindowProcW(hwnd, msg, wp, lp);

    switch (msg) {
    case WM_APP + 1:
        self->RefreshItems();
        return 0;
    case WM_TIMER:
        if (wp == kAnimTimerId) self->UpdateAnimationTick();
        else if (wp == kReconcileTimerId) self->RefreshItems();
        return 0;
    case WM_MOUSEMOVE: {
        float dipX = static_cast<float>(static_cast<short>(LOWORD(lp))) / self->m_dpiScale;
        float dipY = static_cast<float>(static_cast<short>(HIWORD(lp))) / self->m_dpiScale;
        if (!self->m_hovering) {
            TRACKMOUSEEVENT tme{ sizeof(tme), TME_LEAVE, hwnd, 0 };
            TrackMouseEvent(&tme);
            self->m_hovering = true;
            QueryPerformanceCounter(&self->m_lastTick);
        }
        self->m_hoverDipX = dipX;
        if (!self->m_animating) {
            self->m_animating = true;
            SetTimer(hwnd, kAnimTimerId, 16, nullptr);
        }
        int slot = self->HitTestSlot(dipX, dipY);
        if (slot != self->m_hoveredSlot) {
            self->m_hoveredSlot = slot;
            // NEVER show hover text tooltip or preview on Start/Tray/unlaunched pins ("1 不弹")!
            if (slot >= 0 && slot < self->m_itemCount &&
                !self->m_items[slot].isStartButton &&
                self->m_items[slot].isRunning &&
                IsWindow(self->m_items[slot].targetHwnd)) {
                RECT wr{};
                GetWindowRect(hwnd, &wr);
                POINT anchor{ static_cast<LONG>(wr.left + dipX * self->m_dpiScale),
                              wr.top + static_cast<LONG>(44.0f * self->m_dpiScale) };
                self->m_preview.ShowForWindow(self->m_items[slot].targetHwnd,
                                              self->m_items[slot].title,
                                              anchor, self->m_dpiScale);
            } else {
                self->m_preview.Hide();
            }
        }
        return 0;
    }
    case WM_MOUSELEAVE:
        self->m_hovering = false;
        self->m_hoveredSlot = -1;
        self->m_preview.Hide();
        if (!self->m_animating) {
            self->m_animating = true;
            QueryPerformanceCounter(&self->m_lastTick);
            SetTimer(hwnd, kAnimTimerId, 16, nullptr);
        }
        return 0;
    case WM_LBUTTONUP: {
        float dipX = static_cast<float>(static_cast<short>(LOWORD(lp))) / self->m_dpiScale;
        float dipY = static_cast<float>(static_cast<short>(HIWORD(lp))) / self->m_dpiScale;
        int slot = self->HitTestSlot(dipX, dipY);
        self->m_preview.Hide();
        if (slot >= 0 && slot < self->m_itemCount) {
            const auto& it = self->m_items[slot];
            if (it.isStartButton) {
                INPUT in[2]{};
                in[0].type = INPUT_KEYBOARD; in[0].ki.wVk = VK_LWIN;
                in[1].type = INPUT_KEYBOARD; in[1].ki.wVk = VK_LWIN; in[1].ki.dwFlags = KEYEVENTF_KEYUP;
                SendInput(2, in, sizeof(INPUT));
            } else if (it.isRunning && IsWindow(it.targetHwnd)) {
                if (GetForegroundWindow() == it.targetHwnd && !IsIconic(it.targetHwnd)) {
                    ShowWindow(it.targetHwnd, SW_MINIMIZE);
                } else {
                    if (IsIconic(it.targetHwnd)) ShowWindow(it.targetHwnd, SW_RESTORE);
                    SetForegroundWindow(it.targetHwnd);
                }
            } else if (it.exePath[0]) {
                ShellExecuteW(nullptr, L"open", it.exePath, nullptr, nullptr, SW_SHOWNORMAL);
            }
        }
        return 0;
    }
    }
    return DefWindowProcW(hwnd, msg, wp, lp);
}

} // namespace tao::dock
