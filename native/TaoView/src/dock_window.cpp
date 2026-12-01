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
constexpr UINT_PTR kPreviewHideTimerId = 12;
constexpr float kBaseSlotPitchDip = 58.0f;
constexpr float kMinSlotPitchDip = 34.0f;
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

void DockWindow::EnsureBrushes(ID2D1DeviceContext* ctx) noexcept {
    if (m_fillBrush) return;
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(tokens::kSurfaceGlassDark), &m_fillBrush);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(tokens::kBorderHairline), &m_rimBrush);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(0x28FFFFFFu), &m_tileBrush);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(tokens::kTextPrimary), &m_glyphBrush);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(tokens::kCyanAccent), &m_activeDotBrush);
}

void DockWindow::ReleaseBrushes() noexcept {
    m_fillBrush.Reset();
    m_rimBrush.Reset();
    m_tileBrush.Reset();
    m_glyphBrush.Reset();
    m_activeDotBrush.Reset();
}

float DockWindow::ComputeEffectivePitchDip() const noexcept {
    if (m_itemCount <= 0) return kBaseSlotPitchDip;
    float maxArea = m_monLogW - 24.0f - kCapsPadX * 2.0f - 84.0f;
    if (maxArea < kMinSlotPitchDip) maxArea = kMinSlotPitchDip;
    float pitch = maxArea / static_cast<float>(m_itemCount);
    if (pitch > kBaseSlotPitchDip) pitch = kBaseSlotPitchDip;
    if (pitch < kMinSlotPitchDip) pitch = kMinSlotPitchDip;
    return pitch;
}

float DockWindow::ComputePillLeftDip(float pillW) const noexcept {
    float logW = static_cast<float>(m_winW) / m_dpiScale;
    return (logW - pillW) * 0.5f;
}

ComPtr<ID2D1Bitmap> DockWindow::ExtractIconBitmap(
    HWND hwnd, const wchar_t* exePath, ID2D1DeviceContext* ctx,
    D2D1_RECT_F* outSrcRect, bool* outHasSrcRect) noexcept {
    if (outHasSrcRect) *outHasSrcRect = false;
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

    // Trim HICON transparent margins so visible glyph outer diameter matches Start menu tile 1:1
    UINT w = 0, h = 0;
    if (outSrcRect && outHasSrcRect && SUCCEEDED(conv->GetSize(&w, &h)) && w > 4 && h > 4 && w <= 512 && h <= 512) {
        size_t stride = static_cast<size_t>(w) * 4;
        uint8_t* px = static_cast<uint8_t*>(HeapAlloc(GetProcessHeap(), 0, stride * h));
        if (px) {
            if (SUCCEEDED(conv->CopyPixels(nullptr, static_cast<UINT>(stride), static_cast<UINT>(stride * h), px))) {
                int minX = static_cast<int>(w), maxX = -1, minY = static_cast<int>(h), maxY = -1;
                for (UINT y = 0; y < h; ++y) {
                    const uint8_t* row = px + y * stride;
                    for (UINT x = 0; x < w; ++x) {
                        if (row[x * 4 + 3] >= 16) {
                            if (static_cast<int>(x) < minX) minX = static_cast<int>(x);
                            if (static_cast<int>(x) > maxX) maxX = static_cast<int>(x);
                            if (static_cast<int>(y) < minY) minY = static_cast<int>(y);
                            if (static_cast<int>(y) > maxY) maxY = static_cast<int>(y);
                        }
                    }
                }
                if (maxX >= minX && maxY >= minY) {
                    *outSrcRect = D2D1::RectF(
                        static_cast<float>(minX), static_cast<float>(minY),
                        static_cast<float>(maxX + 1), static_cast<float>(maxY + 1));
                    *outHasSrcRect = true;
                }
            }
            HeapFree(GetProcessHeap(), 0, px);
        }
    }

    ComPtr<ID2D1Bitmap> d2dBmp;
    ctx->CreateBitmapFromWicBitmap(conv.Get(), nullptr, &d2dBmp);
    return d2dBmp;
}

void DockWindow::UpdatePlacementAndSurface(float dpiScale) noexcept {
    if (!m_hwnd) return;
    if (dpiScale < 0.75f) dpiScale = 1.0f;
    m_dpiScale = dpiScale;

    HMONITOR mon = MonitorFromPoint(POINT{ 0, 0 }, MONITOR_DEFAULTTOPRIMARY);
    MONITORINFO mi{};
    mi.cbSize = sizeof(mi);
    GetMonitorInfoW(mon, &mi);
    float monPxW = static_cast<float>(mi.rcMonitor.right - mi.rcMonitor.left);
    m_monLogW = monPxW / m_dpiScale;

    float pitch = ComputeEffectivePitchDip();
    float pillW = kCapsPadX * 2.0f + m_itemCount * pitch + 84.0f;
    if (pillW > m_monLogW - 12.0f) pillW = m_monLogW - 12.0f;
    if (pillW < 220.0f) pillW = 220.0f;
    float pillH = 128.0f;
    m_winW = static_cast<int>(pillW * m_dpiScale);
    m_winH = static_cast<int>(pillH * m_dpiScale);
    if (m_winW > (mi.rcMonitor.right - mi.rcMonitor.left)) {
        m_winW = mi.rcMonitor.right - mi.rcMonitor.left;
    }

    int left = mi.rcMonitor.left + ((mi.rcMonitor.right - mi.rcMonitor.left) - m_winW) / 2;
    int top = mi.rcMonitor.bottom - m_winH;
    SetWindowPos(m_hwnd, HWND_TOPMOST, left, top, m_winW, m_winH, SWP_NOACTIVATE);
    ReleaseBrushes();
    m_surface.Resize(m_winW, m_winH, m_dpiScale);
    Render();
}

void DockWindow::RefreshItems() noexcept {
    DockItem next[kMaxItems]{};
    int count = 0;

    // Slot 0: Start launcher
    next[count].isStartButton = true;
    next[count].isRunning = false;
    std::wcscpy(next[count].title, L"开始");
    ++count;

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

            // Match existing pinned or running slot for the same exePath to avoid duplicate slots
            for (int i = 1; i < *c->count; ++i) {
                if (exe[0] && _wcsicmp(c->items[i].exePath, exe) == 0) {
                    if (!c->items[i].isRunning) {
                        c->items[i].isRunning = true;
                        c->items[i].targetHwnd = hwnd;
                        GetWindowTextW(hwnd, c->items[i].title, _countof(c->items[i].title));
                    }
                    return TRUE;
                }
            }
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

    for (int i = 0; i < count; ++i) {
        for (int j = 0; j < m_itemCount; ++j) {
            bool same = (next[i].isStartButton && m_items[j].isStartButton) ||
                        (next[i].targetHwnd && next[i].targetHwnd == m_items[j].targetHwnd) ||
                        (next[i].exePath[0] && _wcsicmp(next[i].exePath, m_items[j].exePath) == 0);
            if (same) {
                next[i].scaleSpring = m_items[j].scaleSpring;
                next[i].iconBmp = m_items[j].iconBmp;
                next[i].iconSrcRect = m_items[j].iconSrcRect;
                next[i].hasSrcRect = m_items[j].hasSrcRect;
                break;
            }
        }
        m_items[i] = next[i];
    }
    // Release stale ID2D1Bitmap ComPtrs on trailing slots when item count shrinks
    for (int i = count; i < kMaxItems; ++i) {
        m_items[i] = DockItem{};
    }
    m_itemCount = count;

    // Hide stale live preview if its target window closed
    if (m_preview.IsVisible()) {
        HWND tgt = m_preview.TargetWindow();
        bool stillPresent = false;
        for (int i = 0; i < m_itemCount; ++i) {
            if (m_items[i].isRunning && m_items[i].targetHwnd == tgt) {
                stillPresent = IsWindow(tgt) != FALSE;
                break;
            }
        }
        if (!stillPresent) {
            m_preview.Hide();
        }
    }

    UpdatePlacementAndSurface(m_dpiScale);
}

int DockWindow::HitTestSlot(float dipX, float dipY) const noexcept {
    float logH = static_cast<float>(m_winH) / m_dpiScale;
    float pillY = logH - kPillBottomMarginDip - kPillHeightDip;
    if (dipY < pillY - 14.0f || dipY > logH) return -1;

    float pitch = ComputeEffectivePitchDip();
    float totalExtra = 0.0f;
    for (int i = 0; i < m_itemCount; ++i) {
        totalExtra += (m_items[i].scaleSpring.value - 1.0f) * pitch * 0.55f;
    }
    float pillW = kCapsPadX * 2.0f + m_itemCount * pitch + totalExtra;
    float curX = ComputePillLeftDip(pillW) + kCapsPadX;

    for (int i = 0; i < m_itemCount; ++i) {
        float s = m_items[i].scaleSpring.value;
        float slotW = pitch + (s - 1.0f) * pitch * 0.55f;
        if (dipX >= curX && dipX < curX + slotW) return i;
        curX += slotW;
    }
    return -1;
}

void DockWindow::UpdateAnimationTick() noexcept {
    LARGE_INTEGER now{};
    QueryPerformanceCounter(&now);
    float dt = static_cast<float>(static_cast<double>(now.QuadPart - m_lastTick.QuadPart) /
                                  static_cast<double>(m_qpcFreq.QuadPart));
    m_lastTick = now;

    float pitch = ComputeEffectivePitchDip();
    float totalSlotsW = m_itemCount * pitch;
    float logW = static_cast<float>(m_winW) / m_dpiScale;
    float startX = (logW - totalSlotsW) * 0.5f;
    float hoverSlotFloat = (m_hoverDipX - startX) / pitch - 0.5f;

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
    if (!m_cfg.dockEnabled || !m_surface.IsValid()) return;
    ID2D1DeviceContext* ctx = m_surface.BeginDraw();
    if (!ctx) return;

    EnsureBrushes(ctx);
    ctx->Clear(D2D1::ColorF(0, 0, 0, 0));

    float logH = static_cast<float>(m_winH) / m_dpiScale;
    float pitch = ComputeEffectivePitchDip();
    float baseIconBox = pitch < kIconBoxDip ? (pitch - 6.0f) : kIconBoxDip;

    float totalExtra = 0.0f;
    for (int i = 0; i < m_itemCount; ++i) {
        totalExtra += (m_items[i].scaleSpring.value - 1.0f) * pitch * 0.55f;
    }

    float pillW = kCapsPadX * 2.0f + m_itemCount * pitch + totalExtra;
    float pillX = ComputePillLeftDip(pillW);
    float pillY = logH - kPillBottomMarginDip - kPillHeightDip;

    D2D1_ROUNDED_RECT pillRect{
        D2D1::RectF(pillX, pillY, pillX + pillW, pillY + kPillHeightDip),
        tokens::kRadiusCapsule, tokens::kRadiusCapsule
    };

    ctx->FillRoundedRectangle(pillRect, m_fillBrush.Get());
    ctx->DrawRoundedRectangle(pillRect, m_rimBrush.Get(), 1.0f);

    float curX = pillX + kCapsPadX;
    for (int i = 0; i < m_itemCount; ++i) {
        float s = m_items[i].scaleSpring.value;
        float slotW = pitch + (s - 1.0f) * pitch * 0.55f;
        float cx = curX + slotW * 0.5f;
        float lift = (s - 1.0f) * 28.0f;
        float cy = pillY + kPillHeightDip * 0.5f - 2.0f - lift;
        curX += slotW;

        float box = baseIconBox * s;
        float half = box * 0.5f;
        float corner = 12.0f * s;
        D2D1_ROUNDED_RECT tileRect{
            D2D1::RectF(cx - half, cy - half, cx + half, cy + half),
            corner, corner
        };

        ctx->FillRoundedRectangle(tileRect, m_tileBrush.Get());
        ctx->DrawRoundedRectangle(tileRect, m_rimBrush.Get(), 0.9f);

        if (!m_items[i].iconBmp && !m_items[i].isStartButton) {
            m_items[i].iconBmp = ExtractIconBitmap(
                m_items[i].targetHwnd, m_items[i].exePath, ctx,
                &m_items[i].iconSrcRect, &m_items[i].hasSrcRect);
        }

        float inner = box * tokens::kDockInnerIconScale;
        float innerHalf = inner * 0.5f;
        D2D1_RECT_F iconDst = D2D1::RectF(cx - innerHalf, cy - innerHalf, cx + innerHalf, cy + innerHalf);
        if (m_items[i].isStartButton) {
            // Outer 4-pane square width/height = 2*(g + gap) = inner, matching app icons exactly
            float gap = 1.5f * s;
            float g = (inner - 2.0f * gap) * 0.5f;
            ctx->FillRectangle(D2D1::RectF(cx - g - gap, cy - g - gap, cx - gap, cy - gap), m_glyphBrush.Get());
            ctx->FillRectangle(D2D1::RectF(cx + gap, cy - g - gap, cx + g + gap, cy - gap), m_glyphBrush.Get());
            ctx->FillRectangle(D2D1::RectF(cx - g - gap, cy + gap, cx - gap, cy + g + gap), m_glyphBrush.Get());
            ctx->FillRectangle(D2D1::RectF(cx + gap, cy + gap, cx + g + gap, cy + g + gap), m_glyphBrush.Get());
        } else if (m_items[i].iconBmp) {
            D2D1_RECT_F fitDst = iconDst;
            const D2D1_RECT_F* srcPtr = nullptr;
            if (m_items[i].hasSrcRect) {
                srcPtr = &m_items[i].iconSrcRect;
                float sw = m_items[i].iconSrcRect.right - m_items[i].iconSrcRect.left;
                float sh = m_items[i].iconSrcRect.bottom - m_items[i].iconSrcRect.top;
                if (sw > 1.0f && sh > 1.0f) {
                    float fit = (sw >= sh) ? (inner / sw) : (inner / sh);
                    float dw = sw * fit * 0.5f;
                    float dh = sh * fit * 0.5f;
                    fitDst = D2D1::RectF(cx - dw, cy - dh, cx + dw, cy + dh);
                }
            }
            ctx->DrawBitmap(m_items[i].iconBmp.Get(), fitDst, 1.0f, D2D1_BITMAP_INTERPOLATION_MODE_LINEAR, srcPtr);
        } else {
            ctx->DrawRoundedRectangle(D2D1::RoundedRect(iconDst, 4.0f, 4.0f), m_glyphBrush.Get(), 1.4f);
        }

        if (m_items[i].isRunning) {
            ctx->FillEllipse(D2D1::Ellipse(D2D1::Point2F(cx, pillY + kPillHeightDip - 5.5f), 2.5f, 2.5f),
                             m_activeDotBrush.Get());
        }
    }

    gfx::EndDrawStatus stDraw = m_surface.EndDraw();
    if (stDraw == gfx::EndDrawStatus::DeviceLost && !m_deviceLostPosted && m_notifyHwnd) {
        m_deviceLostPosted = true;
        PostMessageW(m_notifyHwnd, gfx::kMsgGraphicsDeviceLost, 0, 0);
    }
}

void CALLBACK DockWindow::WinEventProc(HWINEVENTHOOK, DWORD, HWND, LONG, LONG, DWORD, DWORD) {
    if (s_instance && s_instance->m_hwnd) {
        PostMessageW(s_instance->m_hwnd, WM_APP + 1, 0, 0);
    }
}

void DockWindow::OnPreviewPointerLeft(void* ctx) noexcept {
    auto* self = static_cast<DockWindow*>(ctx);
    if (self && self->m_hwnd && !self->m_hovering) {
        SetTimer(self->m_hwnd, kPreviewHideTimerId, 180, nullptr);
    }
}

bool DockWindow::RecreateSurface(gfx::SharedGfxDevice* shared) noexcept {
    m_shared = shared;
    m_deviceLostPosted = false;
    ReleaseBrushes();
    for (int i = 0; i < kMaxItems; ++i) m_items[i].iconBmp.Reset();
    if (!m_surface.Create(shared, m_hwnd, m_winW, m_winH, m_dpiScale)) return false;
    Render();
    return true;
}

bool DockWindow::Create(HINSTANCE hInst, gfx::SharedGfxDevice* shared, HWND notifyHwnd, const AppConfig& cfg) noexcept {
    s_instance = this;
    m_hInst = hInst;
    m_shared = shared;
    m_notifyHwnd = notifyHwnd;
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
    m_dpiScale = static_cast<float>(GetDpiForSystem()) / 96.0f;
    m_monLogW = static_cast<float>(mi.rcMonitor.right - mi.rcMonitor.left) / m_dpiScale;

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

    UINT monDpi = GetDpiForWindow(m_hwnd);
    if (monDpi >= 96) {
        m_dpiScale = static_cast<float>(monDpi) / 96.0f;
        m_monLogW = static_cast<float>(mi.rcMonitor.right - mi.rcMonitor.left) / m_dpiScale;
    }

    if (!m_surface.Create(shared, m_hwnd, m_winW, m_winH, m_dpiScale)) return false;
    m_preview.Create(hInst, OnPreviewPointerLeft, this);

    m_hook = SetWinEventHook(EVENT_OBJECT_CREATE, EVENT_SYSTEM_FOREGROUND, nullptr,
                             WinEventProc, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
    SetTimer(m_hwnd, kReconcileTimerId, 4000, nullptr);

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
    ReleaseBrushes();
    m_surface.Destroy();
    for (int i = 0; i < kMaxItems; ++i) m_items[i].iconBmp.Reset();
    m_wic.Reset();
    if (m_hwnd) {
        KillTimer(m_hwnd, kAnimTimerId);
        KillTimer(m_hwnd, kReconcileTimerId);
        KillTimer(m_hwnd, kPreviewHideTimerId);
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
    case WM_DISPLAYCHANGE:
        self->UpdatePlacementAndSurface(self->m_dpiScale);
        return 0;
    case WM_DPICHANGED:
        self->UpdatePlacementAndSurface(static_cast<float>(HIWORD(wp)) / 96.0f);
        return 0;
    case WM_APP + 1:
        self->RefreshItems();
        return 0;
    case WM_TIMER:
        if (wp == kAnimTimerId) self->UpdateAnimationTick();
        else if (wp == kReconcileTimerId) self->RefreshItems();
        else if (wp == kPreviewHideTimerId) {
            KillTimer(hwnd, kPreviewHideTimerId);
            if (!self->m_hovering && !self->m_preview.IsPointerInside()) {
                self->m_preview.Hide();
            }
        }
        return 0;
    case WM_MOUSEMOVE: {
        float dipX = static_cast<float>(static_cast<short>(LOWORD(lp))) / self->m_dpiScale;
        float dipY = static_cast<float>(static_cast<short>(HIWORD(lp))) / self->m_dpiScale;
        KillTimer(hwnd, kPreviewHideTimerId);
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
        // Delay preview hide briefly so user can move pointer up into preview card cleanly
        if (self->m_preview.IsVisible()) {
            SetTimer(hwnd, kPreviewHideTimerId, 220, nullptr);
        }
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
