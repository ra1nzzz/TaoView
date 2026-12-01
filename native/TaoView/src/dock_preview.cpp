#include "dock_preview.h"
#include "tokens.h"
#include <cstring>

namespace tao::dock {

#ifndef DWMWA_WINDOW_CORNER_PREFERENCE
#define DWMWA_WINDOW_CORNER_PREFERENCE 33
#endif

bool DockPreviewWindow::Create(HINSTANCE hInst) noexcept {
    WNDCLASSEXW wc{};
    wc.cbSize = sizeof(wc);
    wc.lpfnWndProc = WndProc;
    wc.hInstance = hInst;
    wc.lpszClassName = L"TaoViewDockPreviewR16";
    wc.hCursor = LoadCursorW(nullptr, IDC_HAND);
    RegisterClassExW(&wc);

    // Crucial: Non-layered window so DwmRegisterThumbnail composites cleanly
    m_hwnd = CreateWindowExW(
        WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
        wc.lpszClassName, L"",
        WS_POPUP,
        0, 0, 224, 156,
        nullptr, nullptr, hInst, this);
    if (!m_hwnd) return false;

    int corner = 2; // DWMWCP_ROUND (R16 look via DWM)
    DwmSetWindowAttribute(m_hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, &corner, sizeof(corner));
    BOOL dark = TRUE;
    DwmSetWindowAttribute(m_hwnd, 20, &dark, sizeof(dark));

    m_font = CreateFontW(-12, 0, 0, 0, FW_SEMIBOLD, FALSE, FALSE, FALSE,
                         DEFAULT_CHARSET, OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS,
                         CLEARTYPE_QUALITY, DEFAULT_PITCH, L"Segoe UI");
    return true;
}

void DockPreviewWindow::UnregisterThumb() noexcept {
    if (m_thumb) {
        DwmUnregisterThumbnail(m_thumb);
        m_thumb = nullptr;
    }
}

void DockPreviewWindow::ShowForWindow(HWND targetWindow, const wchar_t* title, POINT anchorCenterBottom, float dpiScale) noexcept {
    if (!m_hwnd || !targetWindow || !IsWindow(targetWindow)) {
        Hide();
        return;
    }
    if (dpiScale < 0.75f) dpiScale = 1.0f;

    int winW = static_cast<int>(224.0f * dpiScale);
    int winH = static_cast<int>(158.0f * dpiScale);
    int pad = static_cast<int>(8.0f * dpiScale);
    int headerH = static_cast<int>(26.0f * dpiScale);

    m_targetHwnd = targetWindow;
    if (title) {
        std::wcsncpy(m_title, title, _countof(m_title) - 1);
        m_title[_countof(m_title) - 1] = L'\0';
    } else {
        m_title[0] = L'\0';
    }

    int left = anchorCenterBottom.x - winW / 2;
    int top = anchorCenterBottom.y - winH;
    if (left < 8) left = 8;
    if (top < 8) top = 8;

    SetWindowPos(m_hwnd, HWND_TOPMOST, left, top, winW, winH, SWP_NOACTIVATE | SWP_SHOWWINDOW);
    m_visible = true;

    UnregisterThumb();
    if (SUCCEEDED(DwmRegisterThumbnail(m_hwnd, targetWindow, &m_thumb)) && m_thumb) {
        SIZE srcSz{};
        DwmQueryThumbnailSourceSize(m_thumb, &srcSz);
        int availW = winW - pad * 2;
        int availH = winH - headerH - pad * 2;
        int dstW = availW, dstH = availH;
        if (srcSz.cx > 0 && srcSz.cy > 0) {
            double sx = static_cast<double>(availW) / srcSz.cx;
            double sy = static_cast<double>(availH) / srcSz.cy;
            double s = (sx < sy) ? sx : sy;
            dstW = static_cast<int>(srcSz.cx * s);
            dstH = static_cast<int>(srcSz.cy * s);
        }
        int dstX = pad + (availW - dstW) / 2;
        int dstY = headerH + (availH - dstH) / 2;

        DWM_THUMBNAIL_PROPERTIES props{};
        props.dwFlags = DWM_TNP_RECTDESTINATION | DWM_TNP_OPACITY | DWM_TNP_VISIBLE | DWM_TNP_SOURCECLIENTAREAONLY;
        props.rcDestination = RECT{ dstX, dstY, dstX + dstW, dstY + dstH };
        props.opacity = 255;
        props.fVisible = TRUE;
        props.fSourceClientAreaOnly = FALSE;
        DwmUpdateThumbnailProperties(m_thumb, &props);
    }
    InvalidateRect(m_hwnd, nullptr, TRUE);
}

void DockPreviewWindow::Hide() noexcept {
    if (!m_visible) return;
    m_visible = false;
    m_targetHwnd = nullptr;
    UnregisterThumb();
    if (m_hwnd) ShowWindow(m_hwnd, SW_HIDE);
}

void DockPreviewWindow::Destroy() noexcept {
    Hide();
    if (m_font) { DeleteObject(m_font); m_font = nullptr; }
    if (m_hwnd) { DestroyWindow(m_hwnd); m_hwnd = nullptr; }
}

void DockPreviewWindow::PaintChrome(HDC hdc, int w, int h) noexcept {
    RECT rc{ 0, 0, w, h };
    HBRUSH bg = CreateSolidBrush(RGB(14, 17, 28));
    FillRect(hdc, &rc, bg);
    DeleteObject(bg);

    HPEN pen = CreatePen(PS_SOLID, 1, RGB(52, 62, 92));
    HGDIOBJ oldPen = SelectObject(hdc, pen);
    HGDIOBJ oldBr = SelectObject(hdc, GetStockObject(NULL_BRUSH));
    Rectangle(hdc, 0, 0, w, h);
    SelectObject(hdc, oldBr);
    SelectObject(hdc, oldPen);
    DeleteObject(pen);

    SetBkMode(hdc, TRANSPARENT);
    SetTextColor(hdc, RGB(238, 242, 250));
    HGDIOBJ oldFont = m_font ? SelectObject(hdc, m_font) : nullptr;
    RECT trc{ 10, 6, w - 10, 28 };
    DrawTextW(hdc, m_title[0] ? m_title : L"窗口预览", -1, &trc,
              DT_LEFT | DT_VCENTER | DT_SINGLELINE | DT_END_ELLIPSIS | DT_NOPREFIX);
    if (oldFont) SelectObject(hdc, oldFont);
}

LRESULT CALLBACK DockPreviewWindow::WndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp) {
    if (msg == WM_NCCREATE) {
        auto* cs = reinterpret_cast<CREATESTRUCTW*>(lp);
        SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(cs->lpCreateParams));
        return TRUE;
    }
    auto* self = reinterpret_cast<DockPreviewWindow*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
    if (!self) return DefWindowProcW(hwnd, msg, wp, lp);

    if (msg == WM_PAINT) {
        PAINTSTRUCT ps{};
        HDC hdc = BeginPaint(hwnd, &ps);
        RECT rc{};
        GetClientRect(hwnd, &rc);
        self->PaintChrome(hdc, rc.right, rc.bottom);
        EndPaint(hwnd, &ps);
        return 0;
    }
    if (msg == WM_LBUTTONUP) {
        HWND tgt = self->m_targetHwnd;
        self->Hide();
        if (tgt && IsWindow(tgt)) {
            if (IsIconic(tgt)) ShowWindow(tgt, SW_RESTORE);
            SetForegroundWindow(tgt);
        }
        return 0;
    }
    return DefWindowProcW(hwnd, msg, wp, lp);
}

} // namespace tao::dock
