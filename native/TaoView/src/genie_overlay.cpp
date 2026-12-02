#include "genie_overlay.h"
#include <cmath>
#include <cstring>

namespace tao::genie {

namespace {
constexpr UINT_PTR kGenieTimerId = 60;
constexpr float kPi = 3.14159265358979323846f;

float SmoothStep(float edge0, float edge1, float x) noexcept {
    if (edge1 <= edge0) return x >= edge1 ? 1.0f : 0.0f;
    float t = (x - edge0) / (edge1 - edge0);
    if (t < 0.0f) t = 0.0f;
    if (t > 1.0f) t = 1.0f;
    return t * t * (3.0f - 2.0f * t);
}

float EaseInOutCubic(float t) noexcept {
    if (t < 0.0f) t = 0.0f;
    if (t > 1.0f) t = 1.0f;
    return t < 0.5f ? 4.0f * t * t * t : 1.0f - std::pow(-2.0f * t + 2.0f, 3.0f) * 0.5f;
}
} // namespace

RectF ComputeTightOverlayBounds(RectF windowDip, RectF targetIconDip, RectF fallbackPrimaryDip) noexcept {
    bool hasWin = !windowDip.IsEmpty();
    bool hasIcon = !targetIconDip.IsEmpty();

    RectF uni{};
    if (hasWin && hasIcon) {
        float l = windowDip.left < targetIconDip.left ? windowDip.left : targetIconDip.left;
        float t = windowDip.top < targetIconDip.top ? windowDip.top : targetIconDip.top;
        float r = windowDip.Right() > targetIconDip.Right() ? windowDip.Right() : targetIconDip.Right();
        float b = windowDip.Bottom() > targetIconDip.Bottom() ? windowDip.Bottom() : targetIconDip.Bottom();
        uni = { l, t, r - l, b - t };
    } else if (hasWin) {
        uni = windowDip;
    } else if (hasIcon) {
        uni = targetIconDip;
    } else {
        uni = fallbackPrimaryDip;
    }

    constexpr float kPad = 18.0f;
    float left = uni.left - kPad;
    float top = uni.top - kPad;
    float width = uni.width + kPad * 2.0f;
    float height = uni.height + kPad * 2.0f;
    if (width < 160.0f) width = 160.0f;
    if (height < 120.0f) height = 120.0f;

    if (!fallbackPrimaryDip.IsEmpty()) {
        float minL = fallbackPrimaryDip.left < uni.left ? fallbackPrimaryDip.left : uni.left;
        float minT = fallbackPrimaryDip.top < uni.top ? fallbackPrimaryDip.top : uni.top;
        float maxR = fallbackPrimaryDip.Right() > uni.Right() ? fallbackPrimaryDip.Right() : uni.Right();
        float maxB = fallbackPrimaryDip.Bottom() > uni.Bottom() ? fallbackPrimaryDip.Bottom() : uni.Bottom();
        if (left < minL) { width -= (minL - left); left = minL; }
        if (top < minT) { height -= (minT - top); top = minT; }
        if (left + width > maxR) width = maxR - left;
        if (top + height > maxB) height = maxB - top;
        if (width < 160.0f) width = 160.0f;
        if (height < 120.0f) height = 120.0f;
    }

    return { left, top, width, height };
}

void ComputeGenieMeshVertices(
    const RectF& winLocal,
    const RectF& targetLocal,
    int cols, int rows,
    float progress,
    std::vector<GenieVertex>* outVerts) noexcept {

    if (!outVerts || cols < 1 || rows < 1) return;
    if (progress < 0.0f) progress = 0.0f;
    if (progress > 1.0f) progress = 1.0f;

    outVerts->clear();
    outVerts->reserve(static_cast<size_t>(cols + 1) * static_cast<size_t>(rows + 1));

    // Phase 1 (0..0.42): pinch sides into genie funnel; Phase 2 (0.20..1.0): slide down into Dock icon
    float pinchPhase = SmoothStep(0.0f, 0.55f, progress);
    float slidePhase = EaseInOutCubic(SmoothStep(0.18f, 1.0f, progress));

    float topY = winLocal.top + (targetLocal.top - winLocal.top) * slidePhase;
    float botY = winLocal.Bottom() + (targetLocal.Bottom() - winLocal.Bottom()) * SmoothStep(0.0f, 0.85f, progress);

    for (int r = 0; r <= rows; ++r) {
        float v = static_cast<float>(r) / static_cast<float>(rows);
        float y = topY + (botY - topY) * v;

        // S-curve funnel along vertical coordinate v
        float sCurve = 0.5f - 0.5f * std::cos(v * kPi);
        float funnel = sCurve * pinchPhase;
        float rowLeft = winLocal.left + (targetLocal.left - winLocal.left) * funnel;
        float rowRight = winLocal.Right() + (targetLocal.Right() - winLocal.Right()) * funnel;

        for (int c = 0; c <= cols; ++c) {
            float u = static_cast<float>(c) / static_cast<float>(cols);
            float x = rowLeft + (rowRight - rowLeft) * u;
            outVerts->push_back(GenieVertex{ x, y, u, v });
        }
    }
}

void SystemAnimationHelper::SuppressNativeMinAnimation() noexcept {
    if (m_saved) return;
    ANIMATIONINFO ai{};
    ai.cbSize = sizeof(ai);
    if (SystemParametersInfoW(SPI_GETANIMATION, sizeof(ai), &ai, 0)) {
        m_origMinAnimate = ai.iMinAnimate;
        m_saved = true;
        if (ai.iMinAnimate != 0) {
            ai.iMinAnimate = 0;
            SystemParametersInfoW(SPI_SETANIMATION, sizeof(ai), &ai, 0);
        }
    }
}

void SystemAnimationHelper::RestoreOriginalState() noexcept {
    if (!m_saved) return;
    ANIMATIONINFO ai{};
    ai.cbSize = sizeof(ai);
    ai.iMinAnimate = m_origMinAnimate;
    SystemParametersInfoW(SPI_SETANIMATION, sizeof(ai), &ai, 0);
    m_saved = false;
}

bool CaptureWindowBgra(HWND targetHwnd, int* outW, int* outH, std::vector<uint32_t>* outPixels) noexcept {
    if (!targetHwnd || !IsWindow(targetHwnd) || !outW || !outH || !outPixels) return false;
    RECT rc{};
    if (!GetWindowRect(targetHwnd, &rc)) return false;
    int w = rc.right - rc.left;
    int h = rc.bottom - rc.top;
    if (w <= 8 || h <= 8 || w > 4096 || h > 4096) return false;

    HDC screenDc = GetDC(nullptr);
    if (!screenDc) return false;
    HDC memDc = CreateCompatibleDC(screenDc);
    if (!memDc) {
        ReleaseDC(nullptr, screenDc);
        return false;
    }

    BITMAPINFO bmi{};
    bmi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    bmi.bmiHeader.biWidth = w;
    bmi.bmiHeader.biHeight = -h;
    bmi.bmiHeader.biPlanes = 1;
    bmi.bmiHeader.biBitCount = 32;
    bmi.bmiHeader.biCompression = BI_RGB;

    void* bits = nullptr;
    HBITMAP dib = CreateDIBSection(memDc, &bmi, DIB_RGB_COLORS, &bits, nullptr, 0);
    if (!dib || !bits) {
        DeleteDC(memDc);
        ReleaseDC(nullptr, screenDc);
        return false;
    }

    HGDIOBJ old = SelectObject(memDc, dib);
    // PW_RENDERFULLCONTENT = 0x2 captures DWM/Chromium/UWP hardware windows cleanly
    BOOL captured = PrintWindow(targetHwnd, memDc, 0x00000002u);
    if (!captured) {
        captured = PrintWindow(targetHwnd, memDc, 0);
    }
    if (!captured) {
        BitBlt(memDc, 0, 0, w, h, screenDc, rc.left, rc.top, SRCCOPY);
        captured = TRUE;
    }

    outPixels->resize(static_cast<size_t>(w) * static_cast<size_t>(h));
    std::memcpy(outPixels->data(), bits, static_cast<size_t>(w) * static_cast<size_t>(h) * 4);
    // Ensure opaque premultiplied alpha
    for (uint32_t& px : *outPixels) px |= 0xFF000000u;

    SelectObject(memDc, old);
    DeleteObject(dib);
    DeleteDC(memDc);
    ReleaseDC(nullptr, screenDc);

    *outW = w;
    *outH = h;
    return captured != FALSE;
}

bool GenieOverlayWindow::Create(HINSTANCE hInst, gfx::SharedGfxDevice* shared) noexcept {
    m_shared = shared;
    QueryPerformanceFrequency(&m_qpcFreq);

    WNDCLASSEXW wc{};
    wc.cbSize = sizeof(wc);
    wc.lpfnWndProc = WndProc;
    wc.hInstance = hInst;
    wc.lpszClassName = L"TaoViewNativeGenie";
    RegisterClassExW(&wc);

    m_hwnd = CreateWindowExW(
        WS_EX_NOREDIRECTIONBITMAP | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT,
        wc.lpszClassName, L"TaoView Genie",
        WS_POPUP,
        0, 0, 2, 2,
        nullptr, nullptr, hInst, this);
    if (!m_hwnd) return false;
    ShowWindow(m_hwnd, SW_HIDE);
    return true;
}

void GenieOverlayWindow::PlayMinimize(HWND targetHwnd, RECT targetIconPx, int durationMs) noexcept {
    StartAnimation(targetHwnd, targetIconPx, false, durationMs);
}

void GenieOverlayWindow::PlayRestore(HWND targetHwnd, RECT targetIconPx, int durationMs) noexcept {
    StartAnimation(targetHwnd, targetIconPx, true, durationMs);
}

void GenieOverlayWindow::StartAnimation(HWND targetHwnd, RECT targetIconPx, bool isRestore, int durationMs) noexcept {
    if (!m_hwnd || !m_shared || !targetHwnd || !IsWindow(targetHwnd)) return;
    if (m_playing) StopAnimation(false);

    if (isRestore) {
        m_sysAnim.SuppressNativeMinAnimation();
        ShowWindow(targetHwnd, SW_RESTORE);
    }

    int capW = 0, capH = 0;
    std::vector<uint32_t> pixels;
    if (!CaptureWindowBgra(targetHwnd, &capW, &capH, &pixels)) {
        if (!isRestore) ShowWindow(targetHwnd, SW_MINIMIZE);
        else SetForegroundWindow(targetHwnd);
        return;
    }

    RECT winPx{};
    GetWindowRect(targetHwnd, &winPx);

    HMONITOR mon = MonitorFromWindow(targetHwnd, MONITOR_DEFAULTTONEAREST);
    MONITORINFO mi{};
    mi.cbSize = sizeof(mi);
    GetMonitorInfoW(mon, &mi);

    UINT dpi = GetDpiForWindow(m_hwnd);
    m_dpiScale = dpi >= 96 ? static_cast<float>(dpi) / 96.0f : 1.0f;

    RectF winDip{
        static_cast<float>(winPx.left) / m_dpiScale,
        static_cast<float>(winPx.top) / m_dpiScale,
        static_cast<float>(winPx.right - winPx.left) / m_dpiScale,
        static_cast<float>(winPx.bottom - winPx.top) / m_dpiScale
    };
    RectF iconDip{
        static_cast<float>(targetIconPx.left) / m_dpiScale,
        static_cast<float>(targetIconPx.top) / m_dpiScale,
        static_cast<float>(targetIconPx.right - targetIconPx.left) / m_dpiScale,
        static_cast<float>(targetIconPx.bottom - targetIconPx.top) / m_dpiScale
    };
    RectF monDip{
        static_cast<float>(mi.rcMonitor.left) / m_dpiScale,
        static_cast<float>(mi.rcMonitor.top) / m_dpiScale,
        static_cast<float>(mi.rcMonitor.right - mi.rcMonitor.left) / m_dpiScale,
        static_cast<float>(mi.rcMonitor.bottom - mi.rcMonitor.top) / m_dpiScale
    };

    RectF ovDip = ComputeTightOverlayBounds(winDip, iconDip, monDip);
    m_overlayPx.left = static_cast<LONG>(ovDip.left * m_dpiScale);
    m_overlayPx.top = static_cast<LONG>(ovDip.top * m_dpiScale);
    int ovW = static_cast<int>(ovDip.width * m_dpiScale);
    int ovH = static_cast<int>(ovDip.height * m_dpiScale);
    m_overlayPx.right = m_overlayPx.left + ovW;
    m_overlayPx.bottom = m_overlayPx.top + ovH;

    m_winLocal = { winDip.left - ovDip.left, winDip.top - ovDip.top, winDip.width, winDip.height };
    m_iconLocal = { iconDip.left - ovDip.left, iconDip.top - ovDip.top, iconDip.width, iconDip.height };

    SetWindowPos(m_hwnd, HWND_TOPMOST, m_overlayPx.left, m_overlayPx.top, ovW, ovH, SWP_NOACTIVATE | SWP_SHOWWINDOW);
    m_surface.Destroy();
    if (!m_surface.Create(m_shared, m_hwnd, ovW, ovH, m_dpiScale)) {
        ShowWindow(m_hwnd, SW_HIDE);
        if (!isRestore) ShowWindow(targetHwnd, SW_MINIMIZE);
        else SetForegroundWindow(targetHwnd);
        return;
    }

    ID2D1DeviceContext* ctx = m_surface.BeginDraw();
    if (ctx) {
        ctx->Clear(D2D1::ColorF(0, 0, 0, 0));
        D2D1_BITMAP_PROPERTIES props{};
        props.pixelFormat = D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_PREMULTIPLIED);
        props.dpiX = 96.0f;
        props.dpiY = 96.0f;
        m_snapBmp.Reset();
        ctx->CreateBitmap(D2D1::SizeU(static_cast<UINT32>(capW), static_cast<UINT32>(capH)),
                          pixels.data(), static_cast<UINT32>(capW * 4), props, &m_snapBmp);
        m_surface.EndDraw();
    }

    if (!isRestore) {
        m_sysAnim.SuppressNativeMinAnimation();
        ShowWindow(targetHwnd, SW_MINIMIZE);
    }

    m_targetHwnd = targetHwnd;
    m_isRestore = isRestore;
    m_durationMs = durationMs < 120 ? 120 : (durationMs > 800 ? 800 : durationMs);
    m_playing = true;
    QueryPerformanceCounter(&m_startTick);
    SetTimer(m_hwnd, kGenieTimerId, 16, nullptr);
    RenderFrame();
}

void GenieOverlayWindow::RenderFrame() noexcept {
    if (!m_playing || !m_surface.IsValid() || !m_snapBmp) {
        StopAnimation(true);
        return;
    }

    LARGE_INTEGER now{};
    QueryPerformanceCounter(&now);
    double elapsedMs = static_cast<double>(now.QuadPart - m_startTick.QuadPart) * 1000.0 /
                       static_cast<double>(m_qpcFreq.QuadPart);
    float rawT = static_cast<float>(elapsedMs / static_cast<double>(m_durationMs));
    bool done = rawT >= 1.0f;
    if (rawT > 1.0f) rawT = 1.0f;
    float progress = m_isRestore ? (1.0f - rawT) : rawT;

    // Render 18 horizontal genie-warped scanline strips using Bezier funnel profile
    constexpr int kRows = 18;
    std::vector<GenieVertex> verts;
    ComputeGenieMeshVertices(m_winLocal, m_iconLocal, 1, kRows, progress, &verts);

    ID2D1DeviceContext* ctx = m_surface.BeginDraw();
    if (ctx) {
        ctx->Clear(D2D1::ColorF(0, 0, 0, 0));
        D2D1_SIZE_F bmpSz = m_snapBmp->GetSize();
        float alpha = 1.0f - SmoothStep(0.75f, 1.0f, progress) * 0.4f;
        for (int r = 0; r < kRows; ++r) {
            const GenieVertex& tl = verts[static_cast<size_t>(r) * 2];
            const GenieVertex& tr = verts[static_cast<size_t>(r) * 2 + 1];
            const GenieVertex& bl = verts[static_cast<size_t>(r + 1) * 2];
            const GenieVertex& br = verts[static_cast<size_t>(r + 1) * 2 + 1];
            float dstL = (tl.x + bl.x) * 0.5f;
            float dstR = (tr.x + br.x) * 0.5f;
            float dstT = tl.y;
            float dstB = bl.y;
            if (dstR - dstL < 1.0f || dstB - dstT < 0.5f) continue;

            D2D1_RECT_F srcRc = D2D1::RectF(0.0f, tl.v * bmpSz.height, bmpSz.width, bl.v * bmpSz.height);
            D2D1_RECT_F dstRc = D2D1::RectF(dstL, dstT, dstR, dstB + 0.5f);
            ctx->DrawBitmap(m_snapBmp.Get(), dstRc, alpha, D2D1_BITMAP_INTERPOLATION_MODE_LINEAR, &srcRc);
        }
        m_surface.EndDraw();
    }

    if (done) {
        StopAnimation(true);
    }
}

void GenieOverlayWindow::StopAnimation(bool applyFinalWindowState) noexcept {
    if (m_hwnd) {
        KillTimer(m_hwnd, kGenieTimerId);
        ShowWindow(m_hwnd, SW_HIDE);
    }
    m_snapBmp.Reset();
    m_surface.Destroy();
    if (applyFinalWindowState && m_isRestore && m_targetHwnd && IsWindow(m_targetHwnd)) {
        SetForegroundWindow(m_targetHwnd);
    }
    m_playing = false;
    m_targetHwnd = nullptr;
}

void GenieOverlayWindow::Destroy() noexcept {
    StopAnimation(false);
    m_sysAnim.RestoreOriginalState();
    if (m_hwnd) {
        DestroyWindow(m_hwnd);
        m_hwnd = nullptr;
    }
}

LRESULT CALLBACK GenieOverlayWindow::WndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp) {
    if (msg == WM_NCCREATE) {
        auto* cs = reinterpret_cast<CREATESTRUCTW*>(lp);
        SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(cs->lpCreateParams));
        return TRUE;
    }
    auto* self = reinterpret_cast<GenieOverlayWindow*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
    if (!self) return DefWindowProcW(hwnd, msg, wp, lp);

    if (msg == WM_TIMER && wp == kGenieTimerId) {
        self->RenderFrame();
        return 0;
    }
    return DefWindowProcW(hwnd, msg, wp, lp);
}

} // namespace tao::genie
