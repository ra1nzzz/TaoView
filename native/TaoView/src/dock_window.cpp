#include "dock_window.h"
#include "json_value.h"
#include "tokens.h"
#include "tray_icon.h"
#include <shellapi.h>
#include <shlobj.h>
#include <commdlg.h>
#include <cstdio>
#include <cstring>
#include <cmath>

using Microsoft::WRL::ComPtr;

namespace tao::dock {

DockWindow* DockWindow::s_instance = nullptr;

namespace {

constexpr UINT_PTR kAnimTimerId = 10;
constexpr UINT_PTR kReconcileTimerId = 11;
constexpr UINT_PTR kPreviewHideTimerId = 12;
constexpr UINT_PTR kDebounceRefreshTimerId = 13;
constexpr UINT_PTR kAutoHideTimerId = 14;
constexpr float kBaseSlotPitchDip = 58.0f;
constexpr float kMinSlotPitchDip = 34.0f;
constexpr float kIconBoxDip = 48.0f;
constexpr float kCapsPadX = 16.0f;
constexpr float kPillBottomMarginDip = 10.0f;
constexpr float kPillHeightDip = 64.0f;

int ParsePinKindString(const std::string& s) noexcept {
    if (_stricmp(s.c_str(), "ThisPC") == 0) return 1;
    if (_stricmp(s.c_str(), "RecycleBin") == 0) return 2;
    if (_stricmp(s.c_str(), "Settings") == 0) return 3;
    if (_stricmp(s.c_str(), "Folder") == 0) return 4;
    if (_stricmp(s.c_str(), "StartMenu") == 0) return 5;
    if (_stricmp(s.c_str(), "WindowsSettings") == 0) return 6;
    if (_stricmp(s.c_str(), "TrayDrawer") == 0) return 7;
    return 0;
}

const char* PinKindToString(int k) noexcept {
    switch (k) {
    case 1: return "ThisPC";
    case 2: return "RecycleBin";
    case 3: return "Settings";
    case 4: return "Folder";
    case 5: return "StartMenu";
    case 6: return "WindowsSettings";
    case 7: return "TrayDrawer";
    default: return "App";
    }
}

DockSlotKind PinKindToSlotKind(int k) noexcept {
    switch (k) {
    case 1: return DockSlotKind::ThisPC;
    case 2: return DockSlotKind::RecycleBin;
    case 6: return DockSlotKind::WindowsSettings;
    default: return DockSlotKind::PinnedApp;
    }
}

HICON ExtractKnownShellIcon(REFKNOWNFOLDERID folderId) noexcept {
    PIDLIST_ABSOLUTE pidl = nullptr;
    if (FAILED(SHGetKnownFolderIDList(folderId, 0, nullptr, &pidl)) || !pidl) return nullptr;
    SHFILEINFOW sfi{};
    HICON hIcon = nullptr;
    if (SHGetFileInfoW(reinterpret_cast<LPCWSTR>(pidl), 0, &sfi, sizeof(sfi),
                       SHGFI_PIDL | SHGFI_ICON | SHGFI_LARGEICON) && sfi.hIcon) {
        hIcon = sfi.hIcon;
    }
    CoTaskMemFree(pidl);
    return hIcon;
}

} // namespace

void DockWindow::LoadPinnedAppsFromConfig() noexcept {
    m_pinnedApps.clear();
    wchar_t dir[MAX_PATH]{};
    if (GetConfigDirectory(dir, MAX_PATH)) {
        wchar_t cfgPath[MAX_PATH]{};
        std::swprintf(cfgPath, _countof(cfgPath), L"%s\\config.json", dir);
        json::JsonValue doc;
        bool notFound = false;
        if (json::ReadJsonFile(cfgPath, &doc, &notFound) && doc.IsObject()) {
            const auto* dk = doc.Find("Dock");
            const auto* pins = dk ? dk->Find("PinnedApps") : nullptr;
            if (pins && pins->IsArray()) {
                for (const auto& entry : pins->arrVal) {
                    if (!entry.IsObject()) continue;
                    shell::PinnedAppSpec p{};
                    wchar_t buf[512]{};
                    if (const auto* v = entry.Find("Id"); v && v->TryGetWide(buf, _countof(buf))) p.id = buf;
                    if (const auto* v = entry.Find("Name"); v && v->TryGetWide(buf, _countof(buf))) p.name = buf;
                    if (const auto* v = entry.Find("ExecutablePath"); v && v->TryGetWide(buf, _countof(buf))) p.executablePath = buf;
                    if (const auto* v = entry.Find("Arguments"); v && v->TryGetWide(buf, _countof(buf))) p.arguments = buf;
                    if (const auto* v = entry.Find("IconPath"); v && v->TryGetWide(buf, _countof(buf))) p.iconPath = buf;
                    if (const auto* v = entry.Find("AppUserModelId"); v && v->TryGetWide(buf, _countof(buf))) p.appUserModelId = buf;
                    if (const auto* v = entry.Find("Kind")) {
                        int ik = 0;
                        std::string sk;
                        if (v->TryGetInt(&ik)) p.kind = ik;
                        else if (v->TryGetUtf8(&sk)) p.kind = ParsePinKindString(sk);
                    }
                    if (!p.executablePath.empty() || p.kind != 0) {
                        m_pinnedApps.push_back(std::move(p));
                    }
                }
            }
        }
    }

    if (m_pinnedApps.empty()) {
        // Default v2.4.7 pinned apps (matches DefaultConfigFactory::CreateDefaultV2PinnedApps)
        m_pinnedApps = {
            { L"pin-win-settings", L"Windows 设置", L"ms-settings:", L"", L"", L"", 6 },
            { L"pin-explorer", L"文件资源管理器", L"C:\\Windows\\explorer.exe", L"", L"", L"", 0 },
            { L"pin-edge", L"Microsoft Edge", L"C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe", L"", L"", L"", 0 },
            { L"pin-notepad", L"记事本", L"C:\\Windows\\System32\\notepad.exe", L"", L"", L"", 0 },
            { L"sys-pc", L"此电脑", L"shell:MyComputerFolder", L"", L"", L"", 1 },
            { L"sys-trash", L"回收站", L"shell:RecycleBinFolder", L"", L"", L"", 2 },
        };
    }
}

void DockWindow::SavePinnedAppsToConfig() noexcept {
    wchar_t dir[MAX_PATH]{};
    if (!GetConfigDirectory(dir, MAX_PATH)) return;
    wchar_t cfgPath[MAX_PATH]{};
    std::swprintf(cfgPath, _countof(cfgPath), L"%s\\config.json", dir);
    json::JsonValue doc;
    bool notFound = false;
    if (!json::ReadJsonFile(cfgPath, &doc, &notFound) || !doc.IsObject()) {
        doc = json::JsonValue::MakeObject();
    }
    auto& dk = doc.EnsureObject("Dock");
    json::JsonValue arr = json::JsonValue::MakeArray();
    for (const auto& p : m_pinnedApps) {
        json::JsonValue o = json::JsonValue::MakeObject();
        o.Set("Id", json::JsonValue::FromWide(p.id.c_str()));
        o.Set("Name", json::JsonValue::FromWide(p.name.c_str()));
        o.Set("ExecutablePath", json::JsonValue::FromWide(p.executablePath.c_str()));
        if (!p.arguments.empty()) o.Set("Arguments", json::JsonValue::FromWide(p.arguments.c_str()));
        if (!p.iconPath.empty()) o.Set("IconPath", json::JsonValue::FromWide(p.iconPath.c_str()));
        if (!p.appUserModelId.empty()) o.Set("AppUserModelId", json::JsonValue::FromWide(p.appUserModelId.c_str()));
        o.Set("Kind", json::JsonValue::MakeString(PinKindToString(p.kind)));
        arr.arrVal.push_back(std::move(o));
    }
    dk.Set("PinnedApps", std::move(arr));
    json::WriteJsonFileAtomic(cfgPath, doc, 2);
}

void DockWindow::EnsureBrushes(ID2D1DeviceContext* ctx) noexcept {
    if (m_fillBrush) return;
    float alpha = static_cast<float>(m_cfg.glassOpacity);
    if (alpha < 0.35f) alpha = 0.35f;
    if (alpha > 0.96f) alpha = 0.96f;
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(0xFF0D111Eu, alpha), &m_fillBrush);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(tokens::kBorderHairline), &m_rimBrush);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(0x28FFFFFFu), &m_tileBrush);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(tokens::kTextPrimary), &m_glyphBrush);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(tokens::kCyanAccent), &m_activeDotBrush);
    ctx->CreateSolidColorBrush(tokens::ArgbToD2D(tokens::kElectricBlue), &m_multiDotBrush);
}

void DockWindow::ReleaseBrushes() noexcept {
    m_fillBrush.Reset();
    m_rimBrush.Reset();
    m_tileBrush.Reset();
    m_glyphBrush.Reset();
    m_activeDotBrush.Reset();
    m_multiDotBrush.Reset();
}

float DockWindow::ComputeEffectivePitchDip() const noexcept {
    float iconDip = static_cast<float>(m_cfg.dockIconSize >= 36 && m_cfg.dockIconSize <= 64 ? m_cfg.dockIconSize : 48);
    float basePitch = iconDip + 10.0f;
    if (m_itemCount <= 0) return basePitch;
    float maxArea = m_monLogW - 24.0f - kCapsPadX * 2.0f - 84.0f;
    if (maxArea < kMinSlotPitchDip) maxArea = kMinSlotPitchDip;
    float pitch = maxArea / static_cast<float>(m_itemCount);
    if (pitch > basePitch) pitch = basePitch;
    if (pitch < kMinSlotPitchDip) pitch = kMinSlotPitchDip;
    return pitch;
}

float DockWindow::ComputePillLeftDip(float pillW) const noexcept {
    float logW = static_cast<float>(m_winW) / m_dpiScale;
    return (logW - pillW) * 0.5f;
}

ComPtr<ID2D1Bitmap> DockWindow::ExtractIconBitmap(
    const DockItem& item, ID2D1DeviceContext* ctx,
    D2D1_RECT_F* outSrcRect, bool* outHasSrcRect) noexcept {

    if (outHasSrcRect) *outHasSrcRect = false;
    if (!m_wic || !ctx) return nullptr;

    HICON hIcon = nullptr;
    bool ownsIcon = false;

    if (item.kind == DockSlotKind::RecycleBin) {
        hIcon = ExtractKnownShellIcon(FOLDERID_RecycleBinFolder);
        ownsIcon = (hIcon != nullptr);
    } else if (item.kind == DockSlotKind::ThisPC) {
        hIcon = ExtractKnownShellIcon(FOLDERID_ComputerFolder);
        ownsIcon = (hIcon != nullptr);
    }

    if (!hIcon && item.targetHwnd && IsWindow(item.targetHwnd)) {
        DWORD_PTR res = 0;
        if (SendMessageTimeoutW(item.targetHwnd, WM_GETICON, ICON_BIG, 0, SMTO_ABORTIFHUNG, 60, &res) && res) {
            hIcon = reinterpret_cast<HICON>(res);
        }
        if (!hIcon) {
            hIcon = reinterpret_cast<HICON>(GetClassLongPtrW(item.targetHwnd, GCLP_HICON));
        }
    }
    if (!hIcon && !item.exePath.empty() && _wcsnicmp(item.exePath.c_str(), L"shell:", 6) != 0 &&
        _wcsnicmp(item.exePath.c_str(), L"ms-", 3) != 0) {
        SHFILEINFOW sfi{};
        if (SHGetFileInfoW(item.exePath.c_str(), 0, &sfi, sizeof(sfi), SHGFI_ICON | SHGFI_LARGEICON) && sfi.hIcon) {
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
    int top = mi.rcMonitor.bottom - m_winH - static_cast<int>(m_cfg.dockBottomMargin * m_dpiScale);
    if (m_cfg.dockAutoHide && m_autoHidden) {
        // Tuck pill below bottom edge leaving only a 4px wake strip
        top = mi.rcMonitor.bottom - 4;
    }
    SetWindowPos(m_hwnd, HWND_TOPMOST, left, top, m_winW, m_winH, SWP_NOACTIVATE);
    ReleaseBrushes();
    m_surface.Resize(m_winW, m_winH, m_dpiScale);
    UpdateHitRegion(m_hovering || m_animating);
    Render();
}

void DockWindow::UpdateHitRegion(bool expandedForHover) noexcept {
    if (!m_hwnd) return;
    m_regionExpanded = expandedForHover;
    if (expandedForHover) {
        // Clear region clip while hovering/animating so magnified icons lifting upward are never clipped
        SetWindowRgn(m_hwnd, nullptr, TRUE);
        return;
    }
    float logH = static_cast<float>(m_winH) / m_dpiScale;
    float pitch = ComputeEffectivePitchDip();
    float pillW = kCapsPadX * 2.0f + m_itemCount * pitch;
    float pillX = ComputePillLeftDip(pillW);
    float pillY = logH - kPillBottomMarginDip - kPillHeightDip;

    int x1 = static_cast<int>((pillX - 4.0f) * m_dpiScale);
    int y1 = static_cast<int>((pillY - 4.0f) * m_dpiScale);
    int x2 = static_cast<int>((pillX + pillW + 4.0f) * m_dpiScale + 0.5f);
    int y2 = static_cast<int>((pillY + kPillHeightDip + 4.0f) * m_dpiScale + 0.5f);
    if (x1 < 0) x1 = 0;
    if (y1 < 0) y1 = 0;
    if (x2 > m_winW) x2 = m_winW;
    if (y2 > m_winH) y2 = m_winH;
    int rad = static_cast<int>((tokens::kRadiusCapsule + 4.0f) * m_dpiScale);
    HRGN rgn = CreateRoundRectRgn(x1, y1, x2 + 1, y2 + 1, rad * 2, rad * 2);
    if (rgn) {
        if (!SetWindowRgn(m_hwnd, rgn, TRUE)) {
            DeleteObject(rgn);
        }
    }
}

bool DockWindow::IsDipPointInActivePill(float dipX, float dipY) const noexcept {
    if (m_cfg.dockAutoHide && m_autoHidden) return false;
    float logH = static_cast<float>(m_winH) / m_dpiScale;
    float pitch = ComputeEffectivePitchDip();
    float totalExtra = 0.0f;
    float maxScale = 1.0f;
    for (int i = 0; i < m_itemCount; ++i) {
        float s = m_items[i].scaleSpring.value;
        totalExtra += (s - 1.0f) * pitch * 0.55f;
        if (s > maxScale) maxScale = s;
    }
    float pillW = kCapsPadX * 2.0f + m_itemCount * pitch + totalExtra;
    float pillX = ComputePillLeftDip(pillW);
    float pillY = logH - kPillBottomMarginDip - kPillHeightDip;
    float topReach = pillY - (maxScale > 1.02f ? ((maxScale - 1.0f) * 44.0f + 8.0f) : 4.0f);
    float botReach = logH - kPillBottomMarginDip + 4.0f;
    return dipX >= pillX - 4.0f && dipX <= pillX + pillW + 4.0f &&
           dipY >= topReach && dipY <= botReach;
}

void DockWindow::UpdateAutoHidePoll() noexcept {
    if (!m_hwnd || !m_cfg.dockEnabled || !m_cfg.dockAutoHide) return;
    HMONITOR mon = MonitorFromPoint(POINT{ 0, 0 }, MONITOR_DEFAULTTOPRIMARY);
    MONITORINFO mi{};
    mi.cbSize = sizeof(mi);
    if (!GetMonitorInfoW(mon, &mi)) return;

    POINT pt{};
    if (!GetCursorPos(&pt)) return;
    bool nearBottomEdge = (pt.x >= mi.rcMonitor.left && pt.x <= mi.rcMonitor.right &&
                           pt.y >= mi.rcMonitor.bottom - 6 && pt.y <= mi.rcMonitor.bottom);
    if (m_autoHidden) {
        if (nearBottomEdge) {
            m_autoHidden = false;
            UpdatePlacementAndSurface(m_dpiScale);
        }
    } else {
        if (!m_hovering && !m_preview.IsVisible() && pt.y < mi.rcMonitor.bottom - static_cast<int>(84.0f * m_dpiScale)) {
            m_autoHidden = true;
            UpdatePlacementAndSurface(m_dpiScale);
        }
    }
}

void DockWindow::RefreshItems() noexcept {
    DockItem next[kMaxItems]{};
    int count = 0;

    if (m_cfg.dockShowStartButton && count < kMaxItems) {
        next[count].kind = DockSlotKind::StartButton;
        next[count].title = L"开始";
        ++count;
    }

    auto runningWins = EnumerateAppWindows();
    auto groups = GroupWindows(runningWins);
    std::vector<bool> groupClaimed(groups.size(), false);

    // 1. Add pinned apps (keeping system shortcuts RecycleBin / ThisPC near right end)
    std::vector<const shell::PinnedAppSpec*> tailPins;
    for (const auto& pin : m_pinnedApps) {
        if (pin.kind == 1 || pin.kind == 2) {
            if (m_cfg.dockShowSystemShortcuts) tailPins.push_back(&pin);
            continue;
        }
        if (count >= kMaxItems - 3) break;
        DockItem& slot = next[count++];
        slot.kind = PinKindToSlotKind(pin.kind);
        slot.isPinned = true;
        slot.pinId = pin.id;
        slot.title = pin.name;
        slot.exePath = pin.executablePath;
        slot.arguments = pin.arguments;
        slot.appUserModelId = pin.appUserModelId;

        for (size_t gi = 0; gi < groups.size(); ++gi) {
            if (groupClaimed[gi]) continue;
            const auto& g = groups[gi];
            shell::WindowIdentityProbe probe{};
            probe.hwnd = g.windows.empty() ? nullptr : g.windows[0].hwnd;
            probe.processName = g.processName;
            probe.executablePath = g.executablePath;
            probe.appUserModelId = g.appUserModelId;
            probe.relaunchCommand = g.relaunchCommand;
            probe.isStandaloneApp = g.isStandaloneApp;
            probe.appGroupKey = g.groupKey;
            if (shell::IsPinnedAppMatch(pin, probe)) {
                groupClaimed[gi] = true;
                slot.isRunning = true;
                slot.groupKey = g.groupKey;
                slot.windows = g.windows;
                slot.targetHwnd = g.windows.empty() ? nullptr : g.windows[0].hwnd;
                break;
            }
        }
    }

    // 2. Add unclaimed running app groups (including standalone Edge/Chrome PWAs!)
    for (size_t gi = 0; gi < groups.size(); ++gi) {
        if (groupClaimed[gi]) continue;
        if (count >= kMaxItems - static_cast<int>(tailPins.size()) - 1) break;
        const auto& g = groups[gi];
        DockItem& slot = next[count++];
        slot.kind = DockSlotKind::RunningApp;
        slot.isPinned = false;
        slot.isRunning = true;
        slot.groupKey = g.groupKey;
        slot.title = g.displayName;
        slot.exePath = g.executablePath;
        slot.appUserModelId = g.appUserModelId;
        slot.windows = g.windows;
        slot.targetHwnd = g.windows.empty() ? nullptr : g.windows[0].hwnd;
    }

    // 3. Tail system shortcuts (This PC, Recycle Bin)
    for (const auto* pin : tailPins) {
        if (count >= kMaxItems - 1) break;
        DockItem& slot = next[count++];
        slot.kind = PinKindToSlotKind(pin->kind);
        slot.isPinned = true;
        slot.pinId = pin->id;
        slot.title = pin->name;
        slot.exePath = pin->executablePath;
    }

    // 4. Tray overflow button
    if (m_cfg.dockShowTrayButton && count < kMaxItems) {
        next[count].kind = DockSlotKind::TrayButton;
        next[count].title = L"系统托盘";
        ++count;
    }

    // Preserve spring animations & cached icon bitmaps across refreshes
    for (int i = 0; i < count; ++i) {
        for (int j = 0; j < m_itemCount; ++j) {
            bool same = (next[i].kind == m_items[j].kind) &&
                        ((!next[i].pinId.empty() && next[i].pinId == m_items[j].pinId) ||
                         (!next[i].groupKey.empty() && _wcsicmp(next[i].groupKey.c_str(), m_items[j].groupKey.c_str()) == 0) ||
                         (next[i].kind == DockSlotKind::StartButton || next[i].kind == DockSlotKind::TrayButton));
            if (same) {
                next[i].scaleSpring = m_items[j].scaleSpring;
                next[i].iconBmp = m_items[j].iconBmp;
                next[i].iconSrcRect = m_items[j].iconSrcRect;
                next[i].hasSrcRect = m_items[j].hasSrcRect;
                break;
            }
        }
        m_items[i] = std::move(next[i]);
    }
    for (int i = count; i < kMaxItems; ++i) m_items[i] = DockItem{};
    m_itemCount = count;

    if (m_preview.IsVisible()) {
        HWND tgt = m_preview.TargetWindow();
        bool stillPresent = false;
        for (int i = 0; i < m_itemCount; ++i) {
            for (const auto& w : m_items[i].windows) {
                if (w.hwnd == tgt && IsWindow(tgt)) { stillPresent = true; break; }
            }
            if (stillPresent) break;
        }
        if (!stillPresent) m_preview.Hide();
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

RECT DockWindow::GetSlotScreenRect(int slotIdx) const noexcept {
    RECT wr{};
    GetWindowRect(m_hwnd, &wr);
    float pitch = ComputeEffectivePitchDip();
    float totalExtra = 0.0f;
    for (int i = 0; i < m_itemCount; ++i) {
        totalExtra += (m_items[i].scaleSpring.value - 1.0f) * pitch * 0.55f;
    }
    float pillW = kCapsPadX * 2.0f + m_itemCount * pitch + totalExtra;
    float curX = ComputePillLeftDip(pillW) + kCapsPadX;
    for (int i = 0; i < slotIdx && i < m_itemCount; ++i) {
        curX += pitch + (m_items[i].scaleSpring.value - 1.0f) * pitch * 0.55f;
    }
    int sx = wr.left + static_cast<int>(curX * m_dpiScale);
    int sy = wr.bottom - static_cast<int>((kPillBottomMarginDip + kPillHeightDip) * m_dpiScale);
    int sw = static_cast<int>(kIconBoxDip * m_dpiScale);
    return RECT{ sx, sy, sx + sw, sy + sw };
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
        if (m_regionExpanded) UpdateHitRegion(false);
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
    float cfgIconDip = static_cast<float>(m_cfg.dockIconSize >= 36 && m_cfg.dockIconSize <= 64 ? m_cfg.dockIconSize : 48);
    float baseIconBox = (pitch - 8.0f) < cfgIconDip ? (pitch - 8.0f) : cfgIconDip;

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
        auto& item = m_items[i];
        float s = item.scaleSpring.value;
        float slotW = pitch + (s - 1.0f) * pitch * 0.55f;
        float cx = curX + slotW * 0.5f;
        float lift = (s - 1.0f) * 28.0f;
        float cy = pillY + kPillHeightDip * 0.5f - 2.0f - lift;
        curX += slotW;

        float box = baseIconBox * s;
        float half = box * 0.5f;
        float corner = 12.0f * s;
        D2D1_ROUNDED_RECT tileRect{ D2D1::RectF(cx - half, cy - half, cx + half, cy + half), corner, corner };
        ctx->FillRoundedRectangle(tileRect, m_tileBrush.Get());
        ctx->DrawRoundedRectangle(tileRect, m_rimBrush.Get(), 0.9f);

        if (!item.iconBmp && item.kind != DockSlotKind::StartButton &&
            item.kind != DockSlotKind::TrayButton && item.kind != DockSlotKind::WindowsSettings) {
            item.iconBmp = ExtractIconBitmap(item, ctx, &item.iconSrcRect, &item.hasSrcRect);
        }

        float inner = box * tokens::kDockInnerIconScale;
        float innerHalf = inner * 0.5f;
        D2D1_RECT_F iconDst = D2D1::RectF(cx - innerHalf, cy - innerHalf, cx + innerHalf, cy + innerHalf);

        if (item.kind == DockSlotKind::StartButton) {
            float gap = 1.5f * s;
            float g = (inner - 2.0f * gap) * 0.5f;
            ctx->FillRectangle(D2D1::RectF(cx - g - gap, cy - g - gap, cx - gap, cy - gap), m_glyphBrush.Get());
            ctx->FillRectangle(D2D1::RectF(cx + gap, cy - g - gap, cx + g + gap, cy - gap), m_glyphBrush.Get());
            ctx->FillRectangle(D2D1::RectF(cx - g - gap, cy + gap, cx - gap, cy + g + gap), m_glyphBrush.Get());
            ctx->FillRectangle(D2D1::RectF(cx + gap, cy + gap, cx + g + gap, cy + g + gap), m_glyphBrush.Get());
        } else if (item.kind == DockSlotKind::TrayButton) {
            float r = innerHalf * 0.65f;
            ctx->DrawLine(D2D1::Point2F(cx - r, cy + r * 0.35f), D2D1::Point2F(cx, cy - r * 0.45f), m_glyphBrush.Get(), 2.0f * s);
            ctx->DrawLine(D2D1::Point2F(cx, cy - r * 0.45f), D2D1::Point2F(cx + r, cy + r * 0.35f), m_glyphBrush.Get(), 2.0f * s);
        } else if (item.kind == DockSlotKind::WindowsSettings) {
            ctx->DrawEllipse(D2D1::Ellipse(D2D1::Point2F(cx, cy), innerHalf * 0.72f, innerHalf * 0.72f), m_glyphBrush.Get(), 2.2f * s);
            ctx->FillEllipse(D2D1::Ellipse(D2D1::Point2F(cx, cy), innerHalf * 0.28f, innerHalf * 0.28f), m_activeDotBrush.Get());
        } else if (item.iconBmp) {
            D2D1_RECT_F fitDst = iconDst;
            const D2D1_RECT_F* srcPtr = nullptr;
            if (item.hasSrcRect) {
                srcPtr = &item.iconSrcRect;
                float sw = item.iconSrcRect.right - item.iconSrcRect.left;
                float sh = item.iconSrcRect.bottom - item.iconSrcRect.top;
                if (sw > 1.0f && sh > 1.0f) {
                    float fit = (sw >= sh) ? (inner / sw) : (inner / sh);
                    float dw = sw * fit * 0.5f;
                    float dh = sh * fit * 0.5f;
                    fitDst = D2D1::RectF(cx - dw, cy - dh, cx + dw, cy + dh);
                }
            }
            ctx->DrawBitmap(item.iconBmp.Get(), fitDst, 1.0f, D2D1_BITMAP_INTERPOLATION_MODE_LINEAR, srcPtr);
        } else {
            ctx->DrawRoundedRectangle(D2D1::RoundedRect(iconDst, 4.0f, 4.0f), m_glyphBrush.Get(), 1.4f);
        }

        if (item.isRunning && m_cfg.dockShowRunningDot) {
            float dotY = pillY + kPillHeightDip - 5.5f;
            if (item.windows.size() > 1) {
                ctx->FillRoundedRectangle(D2D1::RoundedRect(D2D1::RectF(cx - 7.0f, dotY - 2.0f, cx + 7.0f, dotY + 2.0f), 2.0f, 2.0f),
                                          m_multiDotBrush.Get());
            } else {
                ctx->FillEllipse(D2D1::Ellipse(D2D1::Point2F(cx, dotY), 2.5f, 2.5f), m_activeDotBrush.Get());
            }
        }
    }

    gfx::EndDrawStatus stDraw = m_surface.EndDraw();
    if (stDraw == gfx::EndDrawStatus::DeviceLost && !m_deviceLostPosted && m_notifyHwnd) {
        m_deviceLostPosted = true;
        PostMessageW(m_notifyHwnd, gfx::kMsgGraphicsDeviceLost, 0, 0);
    }
}

void DockWindow::HandleSlotLeftClick(int slotIdx) noexcept {
    if (slotIdx < 0 || slotIdx >= m_itemCount) return;
    const auto& it = m_items[slotIdx];
    RECT slotRc = GetSlotScreenRect(slotIdx);

    if (it.kind == DockSlotKind::StartButton) {
        RECT wr{};
        GetWindowRect(m_hwnd, &wr);
        TrayBridge::ToggleStartMenuAboveDock(wr.top + static_cast<int>(54.0f * m_dpiScale));
        return;
    }
    if (it.kind == DockSlotKind::TrayButton) {
        POINT pt{};
        GetCursorPos(&pt);
        SetForegroundWindow(m_hwnd);
        HMENU tmenu = CreatePopupMenu();
        if (tmenu) {
            AppendMenuW(tmenu, MF_STRING, 1, L"展开 Windows 系统托盘");
            AppendMenuW(tmenu, MF_SEPARATOR, 0, nullptr);
            AppendMenuW(tmenu, MF_STRING, tray::kCmdOpenSettings, L"打开设置中心...");
            AppendMenuW(tmenu, MF_STRING, tray::kCmdOpenMagicStudio, L"打开 Magic Studio...");
            AppendMenuW(tmenu, MF_STRING, tray::kCmdToggleWallpaper, m_cfg.wallpaperEnabled ? L"关闭动态壁纸" : L"开启动态壁纸");
            AppendMenuW(tmenu, MF_STRING, tray::kCmdReattachLayers, L"刷新桌面图层");
            AppendMenuW(tmenu, MF_SEPARATOR, 0, nullptr);
            AppendMenuW(tmenu, MF_STRING, tray::kCmdExit, L"安全退出并恢复原生桌面");
            UINT chosen = static_cast<UINT>(TrackPopupMenu(tmenu, TPM_RETURNCMD | TPM_LEFTBUTTON, pt.x, pt.y, 0, m_hwnd, nullptr));
            DestroyMenu(tmenu);
            if (chosen == 1) {
                TrayBridge::OpenSystemTrayOverflow();
            } else if (chosen > 1 && m_notifyHwnd) {
                PostMessageW(m_notifyHwnd, tray::kMsgAppCommand, static_cast<WPARAM>(chosen), 0);
            }
        }
        return;
    }
    if (it.kind == DockSlotKind::RecycleBin) {
        ShellExecuteW(nullptr, L"open", L"shell:RecycleBinFolder", nullptr, nullptr, SW_SHOWNORMAL);
        return;
    }
    if (it.kind == DockSlotKind::ThisPC) {
        ShellExecuteW(nullptr, L"open", L"shell:MyComputerFolder", nullptr, nullptr, SW_SHOWNORMAL);
        return;
    }
    if (it.kind == DockSlotKind::WindowsSettings) {
        ShellExecuteW(nullptr, L"open", L"ms-settings:", nullptr, nullptr, SW_SHOWNORMAL);
        return;
    }

    if (it.isRunning && !it.windows.empty()) {
        auto act = ChooseMultiWindowAction(it.windows, GetForegroundWindow());
        if (act.targetHwnd && IsWindow(act.targetHwnd)) {
            if (act.kind == DockWindowGroupActionKind::Minimize) {
                if (m_cfg.genieEnabled) m_genie.PlayMinimize(act.targetHwnd, slotRc, m_cfg.genieMinimizeMs);
                else ShowWindow(act.targetHwnd, SW_MINIMIZE);
            } else if (act.kind == DockWindowGroupActionKind::Restore) {
                if (m_cfg.genieEnabled) m_genie.PlayRestore(act.targetHwnd, slotRc, m_cfg.genieRestoreMs);
                else {
                    ShowWindow(act.targetHwnd, SW_RESTORE);
                    SetForegroundWindow(act.targetHwnd);
                }
            } else if (act.kind == DockWindowGroupActionKind::Activate) {
                SetForegroundWindow(act.targetHwnd);
            }
            return;
        }
    }

    // Check tray-resident wake policy before spawning a new instance (prevents duplicate WeChat/Feishu login windows!)
    shell::PinnedAppSpec pinSpec{};
    pinSpec.id = it.pinId;
    pinSpec.name = it.title;
    pinSpec.executablePath = it.exePath;
    pinSpec.arguments = it.arguments;
    pinSpec.appUserModelId = it.appUserModelId;
    pinSpec.kind = 0;
    if (TrayBridge::TryWakeTrayResidentApp(pinSpec)) {
        return;
    }

    if (!it.exePath.empty()) {
        ShellExecuteW(nullptr, L"open", it.exePath.c_str(),
                      it.arguments.empty() ? nullptr : it.arguments.c_str(),
                      nullptr, SW_SHOWNORMAL);
    }
}

void DockWindow::HandleSlotMiddleClick(int slotIdx) noexcept {
    if (slotIdx < 0 || slotIdx >= m_itemCount) return;
    const auto& it = m_items[slotIdx];
    if (!it.exePath.empty()) {
        ShellExecuteW(nullptr, L"open", it.exePath.c_str(),
                      it.arguments.empty() ? nullptr : it.arguments.c_str(),
                      nullptr, SW_SHOWNORMAL);
    }
}

void DockWindow::HandleSlotRightClick(int slotIdx) noexcept {
    bool hasSlot = (slotIdx >= 0 && slotIdx < m_itemCount);
    // Snapshot item by value because TrackPopupMenu / MessageBoxW run modal loops where RefreshItems() may mutate m_items[]
    DockItem it{};
    if (hasSlot) it = m_items[slotIdx];
    POINT pt{};
    GetCursorPos(&pt);

    HMENU menu = CreatePopupMenu();
    if (!menu) return;

    constexpr UINT kCmdOpen = 1001;
    constexpr UINT kCmdEmptyRecycle = 1002;
    constexpr UINT kCmdPinToggle = 1003;
    constexpr UINT kCmdCloseAll = 1004;
    constexpr UINT kCmdQuitApp = 1008;
    constexpr UINT kCmdAddApp = 1005;
    constexpr UINT kCmdDockSettings = 1006;
    constexpr UINT kCmdSafeExit = 1007;

    if (hasSlot && it.kind == DockSlotKind::RecycleBin) {
        AppendMenuW(menu, MF_STRING, kCmdOpen, L"打开回收站");
        RecycleBinInfo rb = QueryRecycleBin();
        wchar_t emptyLbl[96]{};
        if (rb.available) {
            if (rb.itemCount > 0) {
                std::swprintf(emptyLbl, _countof(emptyLbl), L"清空回收站（%lld 项）...", static_cast<long long>(rb.itemCount));
            } else {
                std::wcscpy(emptyLbl, L"清空回收站（已空）");
            }
        } else {
            std::wcscpy(emptyLbl, L"清空回收站...");
        }
        UINT flags = MF_STRING | ((rb.available && rb.itemCount == 0) ? MF_GRAYED : 0);
        AppendMenuW(menu, flags, kCmdEmptyRecycle, emptyLbl);
        AppendMenuW(menu, MF_SEPARATOR, 0, nullptr);
    } else if (hasSlot && it.kind != DockSlotKind::StartButton && it.kind != DockSlotKind::TrayButton) {
        AppendMenuW(menu, MF_STRING, kCmdOpen, it.isRunning ? L"新建窗口 / 打开" : L"打开");
        if (it.kind == DockSlotKind::PinnedApp || it.kind == DockSlotKind::RunningApp) {
            AppendMenuW(menu, MF_STRING, kCmdPinToggle, it.isPinned ? L"从 Dock 取消固定" : L"固定到 Dock");
        }
        if (it.isRunning && !it.windows.empty()) {
            AppendMenuW(menu, MF_STRING, kCmdCloseAll, L"关闭窗口");
            AppendMenuW(menu, MF_STRING, kCmdQuitApp, L"完全退出");
        }
        AppendMenuW(menu, MF_SEPARATOR, 0, nullptr);
    }

    AppendMenuW(menu, MF_STRING, kCmdAddApp, L"添加应用到 Dock...");
    AppendMenuW(menu, MF_STRING, kCmdDockSettings, L"Dock / 系统设置...");
    AppendMenuW(menu, MF_SEPARATOR, 0, nullptr);
    AppendMenuW(menu, MF_STRING, kCmdSafeExit, L"安全退出并恢复原生桌面");

    SetForegroundWindow(m_hwnd);
    UINT cmd = static_cast<UINT>(TrackPopupMenu(menu, TPM_RETURNCMD | TPM_RIGHTBUTTON, pt.x, pt.y, 0, m_hwnd, nullptr));
    DestroyMenu(menu);

    if (cmd == kCmdOpen && hasSlot) {
        if (!it.exePath.empty()) {
            ShellExecuteW(nullptr, L"open", it.exePath.c_str(),
                          it.arguments.empty() ? nullptr : it.arguments.c_str(),
                          nullptr, SW_SHOWNORMAL);
        }
    } else if (cmd == kCmdEmptyRecycle) {
        auto resetRecycleIcon = [this]() noexcept {
            for (int i = 0; i < m_itemCount; ++i) {
                if (m_items[i].kind == DockSlotKind::RecycleBin) m_items[i].iconBmp.Reset();
            }
        };
        RecycleBinInfo fresh = QueryRecycleBin();
        if (fresh.available && fresh.itemCount == 0) {
            resetRecycleIcon();
            Render();
            return;
        }
        std::wstring msg = BuildEmptyRecycleBinConfirmMessage(fresh);
        int ans = MessageBoxW(m_hwnd, msg.c_str(), L"清空回收站", MB_YESNO | MB_ICONWARNING | MB_DEFBUTTON2);
        if (ans == IDYES) {
            EmptyRecycleBinNow(false, true);
            resetRecycleIcon();
            RefreshItems();
        }
    } else if (cmd == kCmdPinToggle && hasSlot) {
        if (it.isPinned) {
            for (auto iter = m_pinnedApps.begin(); iter != m_pinnedApps.end(); ++iter) {
                if (iter->id == it.pinId) { m_pinnedApps.erase(iter); break; }
            }
        } else if (!it.exePath.empty()) {
            shell::PinnedAppSpec p{};
            wchar_t idBuf[48];
            std::swprintf(idBuf, _countof(idBuf), L"pin-%llu", static_cast<unsigned long long>(GetTickCount64()));
            p.id = idBuf;
            p.name = it.title;
            p.executablePath = it.exePath;
            p.appUserModelId = it.appUserModelId;
            p.kind = 0;
            m_pinnedApps.push_back(std::move(p));
        }
        SavePinnedAppsToConfig();
        RefreshItems();
    } else if (cmd == kCmdCloseAll && hasSlot) {
        for (const auto& w : it.windows) {
            if (IsWindow(w.hwnd)) PostMessageW(w.hwnd, WM_CLOSE, 0, 0);
        }
    } else if (cmd == kCmdQuitApp && hasSlot) {
        auto isProtectedProc = [](const wchar_t* name) noexcept -> bool {
            static constexpr const wchar_t* kProt[] = {
                L"explorer.exe", L"explorer", L"dwm.exe", L"csrss.exe", L"lsass.exe",
                L"winlogon.exe", L"services.exe", L"svchost.exe", L"ApplicationFrameHost.exe",
                L"SearchHost.exe", L"ShellExperienceHost.exe", L"StartMenuExperienceHost.exe", L"TaoView.exe"
            };
            for (const wchar_t* p : kProt) {
                if (_wcsicmp(name, p) == 0) return true;
            }
            return false;
        };
        DWORD ownPid = GetCurrentProcessId();
        for (const auto& w : it.windows) {
            if (IsWindow(w.hwnd)) PostMessageW(w.hwnd, WM_CLOSE, 0, 0);
            DWORD pid = 0;
            GetWindowThreadProcessId(w.hwnd, &pid);
            if (pid == 0 || pid == ownPid) continue;
            HANDLE hp = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_TERMINATE | SYNCHRONIZE, FALSE, pid);
            if (!hp) continue;
            wchar_t exe[MAX_PATH]{};
            DWORD sz = _countof(exe);
            QueryFullProcessImageNameW(hp, 0, exe, &sz);
            const wchar_t* base = std::wcsrchr(exe, L'\\');
            const wchar_t* procName = base ? (base + 1) : exe;
            if (!isProtectedProc(procName)) {
                if (WaitForSingleObject(hp, 250) == WAIT_TIMEOUT) {
                    TerminateProcess(hp, 0);
                }
            }
            CloseHandle(hp);
        }
    } else if (cmd == kCmdAddApp) {
        wchar_t filePath[MAX_PATH]{};
        OPENFILENAMEW ofn{};
        ofn.lStructSize = sizeof(ofn);
        ofn.hwndOwner = m_hwnd;
        ofn.lpstrFilter = L"应用程序 (*.exe;*.lnk)\0*.exe;*.lnk\0所有文件 (*.*)\0*.*\0";
        ofn.lpstrFile = filePath;
        ofn.nMaxFile = MAX_PATH;
        ofn.Flags = OFN_FILEMUSTEXIST | OFN_PATHMUSTEXIST;
        if (GetOpenFileNameW(&ofn) && filePath[0]) {
            const wchar_t* sl = std::wcsrchr(filePath, L'\\');
            std::wstring nm = sl ? (sl + 1) : filePath;
            size_t dot = nm.find_last_of(L'.');
            if (dot != std::wstring::npos) nm = nm.substr(0, dot);
            wchar_t idBuf[48];
            std::swprintf(idBuf, _countof(idBuf), L"pin-%llu", static_cast<unsigned long long>(GetTickCount64()));
            m_pinnedApps.push_back({ idBuf, nm, filePath, L"", L"", L"", 0 });
            SavePinnedAppsToConfig();
            RefreshItems();
        }
    } else if (cmd == kCmdDockSettings && m_notifyHwnd) {
        PostMessageW(m_notifyHwnd, tray::kMsgAppCommand, static_cast<WPARAM>(tray::kCmdOpenSettings), 0);
    } else if (cmd == kCmdSafeExit && m_notifyHwnd) {
        PostMessageW(m_notifyHwnd, tray::kMsgAppCommand, static_cast<WPARAM>(tray::kCmdExit), 0);
    }
}

void DockWindow::HandleDroppedFiles(HDROP hDrop) noexcept {
    UINT cnt = DragQueryFileW(hDrop, 0xFFFFFFFFu, nullptr, 0);
    bool added = false;
    for (UINT i = 0; i < cnt && i < 8; ++i) {
        wchar_t path[MAX_PATH]{};
        if (DragQueryFileW(hDrop, i, path, MAX_PATH) > 0) {
            const wchar_t* sl = std::wcsrchr(path, L'\\');
            std::wstring nm = sl ? (sl + 1) : path;
            size_t dot = nm.find_last_of(L'.');
            if (dot != std::wstring::npos) nm = nm.substr(0, dot);
            wchar_t idBuf[48];
            std::swprintf(idBuf, _countof(idBuf), L"pin-%llu-%u", static_cast<unsigned long long>(GetTickCount64()), i);
            m_pinnedApps.push_back({ idBuf, nm, path, L"", L"", L"", 0 });
            added = true;
        }
    }
    DragFinish(hDrop);
    if (added) {
        SavePinnedAppsToConfig();
        RefreshItems();
    }
}

void CALLBACK DockWindow::WinEventProc(HWINEVENTHOOK, DWORD event, HWND, LONG idObject, LONG idChild, DWORD, DWORD) {
    if (!s_instance || !s_instance->m_hwnd) return;
    if (event >= EVENT_OBJECT_CREATE && (idObject != OBJID_WINDOW || idChild != CHILDID_SELF)) {
        return;
    }
    PostMessageW(s_instance->m_hwnd, WM_APP + 1, 0, 0);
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
    LoadPinnedAppsFromConfig();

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
    DragAcceptFiles(m_hwnd, TRUE);

    UINT monDpi = GetDpiForWindow(m_hwnd);
    if (monDpi >= 96) {
        m_dpiScale = static_cast<float>(monDpi) / 96.0f;
        m_monLogW = static_cast<float>(mi.rcMonitor.right - mi.rcMonitor.left) / m_dpiScale;
    }

    if (!m_surface.Create(shared, m_hwnd, m_winW, m_winH, m_dpiScale)) return false;
    m_preview.Create(hInst, OnPreviewPointerLeft, this);
    m_genie.Create(hInst, shared);

    m_hookSys = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_MINIMIZEEND, nullptr,
                                WinEventProc, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
    m_hookObj = SetWinEventHook(EVENT_OBJECT_CREATE, EVENT_OBJECT_HIDE, nullptr,
                                WinEventProc, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
    SetTimer(m_hwnd, kReconcileTimerId, 4000, nullptr);

    RefreshItems();
    ApplyConfig(cfg);
    return true;
}

void DockWindow::ApplyConfig(const AppConfig& cfg) noexcept {
    m_cfg = cfg;
    if (!m_hwnd) return;
    ReleaseBrushes();
    if (!cfg.dockAutoHide) {
        m_autoHidden = false;
        KillTimer(m_hwnd, kAutoHideTimerId);
    } else if (cfg.dockEnabled) {
        SetTimer(m_hwnd, kAutoHideTimerId, 180, nullptr);
    }
    ShowWindow(m_hwnd, cfg.dockEnabled ? SW_SHOWNOACTIVATE : SW_HIDE);
    if (cfg.dockEnabled) RefreshItems();
    else {
        KillTimer(m_hwnd, kAutoHideTimerId);
        m_preview.Hide();
    }
}

void DockWindow::Destroy() noexcept {
    if (m_hookSys) { UnhookWinEvent(m_hookSys); m_hookSys = nullptr; }
    if (m_hookObj) { UnhookWinEvent(m_hookObj); m_hookObj = nullptr; }
    m_genie.Destroy();
    m_preview.Destroy();
    ReleaseBrushes();
    m_surface.Destroy();
    for (int i = 0; i < kMaxItems; ++i) m_items[i].iconBmp.Reset();
    m_wic.Reset();
    if (m_hwnd) {
        KillTimer(m_hwnd, kAnimTimerId);
        KillTimer(m_hwnd, kReconcileTimerId);
        KillTimer(m_hwnd, kPreviewHideTimerId);
        KillTimer(m_hwnd, kDebounceRefreshTimerId);
        KillTimer(m_hwnd, kAutoHideTimerId);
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
    case WM_NCHITTEST: {
        // Let clicks on transparent margins & top hover-headroom pass straight through to windows underneath
        POINT pt{ static_cast<short>(LOWORD(lp)), static_cast<short>(HIWORD(lp)) };
        ScreenToClient(hwnd, &pt);
        float dipX = static_cast<float>(pt.x) / self->m_dpiScale;
        float dipY = static_cast<float>(pt.y) / self->m_dpiScale;
        return self->IsDipPointInActivePill(dipX, dipY) ? HTCLIENT : HTTRANSPARENT;
    }
    case WM_DISPLAYCHANGE:
        self->UpdatePlacementAndSurface(self->m_dpiScale);
        return 0;
    case WM_DPICHANGED:
        self->UpdatePlacementAndSurface(static_cast<float>(HIWORD(wp)) / 96.0f);
        return 0;
    case WM_APP + 1:
        SetTimer(hwnd, kDebounceRefreshTimerId, 120, nullptr);
        return 0;
    case WM_DROPFILES:
        self->HandleDroppedFiles(reinterpret_cast<HDROP>(wp));
        return 0;
    case WM_TIMER:
        if (wp == kAnimTimerId) self->UpdateAnimationTick();
        else if (wp == kReconcileTimerId) self->RefreshItems();
        else if (wp == kDebounceRefreshTimerId) {
            KillTimer(hwnd, kDebounceRefreshTimerId);
            self->RefreshItems();
        } else if (wp == kAutoHideTimerId) {
            self->UpdateAutoHidePoll();
        } else if (wp == kPreviewHideTimerId) {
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
            if (!self->m_regionExpanded) self->UpdateHitRegion(true);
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
            if (slot >= 0 && slot < self->m_itemCount &&
                self->m_items[slot].isRunning &&
                self->m_items[slot].targetHwnd &&
                IsWindow(self->m_items[slot].targetHwnd)) {
                RECT wr{};
                GetWindowRect(hwnd, &wr);
                POINT anchor{ static_cast<LONG>(wr.left + dipX * self->m_dpiScale),
                              wr.top + static_cast<LONG>(44.0f * self->m_dpiScale) };
                self->m_preview.ShowForWindow(self->m_items[slot].targetHwnd,
                                              self->m_items[slot].title.c_str(),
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
        self->HandleSlotLeftClick(slot);
        return 0;
    }
    case WM_MBUTTONUP: {
        float dipX = static_cast<float>(static_cast<short>(LOWORD(lp))) / self->m_dpiScale;
        float dipY = static_cast<float>(static_cast<short>(HIWORD(lp))) / self->m_dpiScale;
        int slot = self->HitTestSlot(dipX, dipY);
        self->m_preview.Hide();
        self->HandleSlotMiddleClick(slot);
        return 0;
    }
    case WM_RBUTTONUP: {
        float dipX = static_cast<float>(static_cast<short>(LOWORD(lp))) / self->m_dpiScale;
        float dipY = static_cast<float>(static_cast<short>(HIWORD(lp))) / self->m_dpiScale;
        int slot = self->HitTestSlot(dipX, dipY);
        self->m_preview.Hide();
        self->HandleSlotRightClick(slot);
        return 0;
    }
    }
    return DefWindowProcW(hwnd, msg, wp, lp);
}

} // namespace tao::dock
