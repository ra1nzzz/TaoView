#pragma once
#include "config.h"
#include "glass_surface.h"
#include "desktop_items.h"
#include "icon_label_formatter.h"
#include "desktop_services.h"
#include "system_metrics.h"
#include "magic_core.h"
#include "magic_renderer.h"
#include <dwrite.h>
#include <wincodec.h>
#include <wrl/client.h>
#include <string>
#include <vector>

namespace tao::widgets {

enum class FluidOrbClickOutcome {
    ToggleEnabledWallpaper,
    PromptUserConfirmedEnable,
    UserDeclinedPrompt
};

FluidOrbClickOutcome ResolveFluidOrbClick(bool wallpaperEnabled, const wchar_t* preset, bool promptConfirmed) noexcept;

enum class CardKind : uint8_t {
    WeatherClock = 0,
    CpuGpu = 1,
    RamSsd = 2,
    MonthCalendar = 3,
    FluidOrb = 4,
    PhotoAlbum = 5,
    QuickNotes = 6,
    HerdrQuota = 7,
    HerdrAgents = 8,
    CodingTokens = 9,
    MagicCreator = 10,
    MagicWidget = 11,
    FileCard = 12
};

struct DesktopCardSlot {
    std::string id;
    CardKind kind = CardKind::WeatherClock;
    bool enabled = true;
    int pageId = 0;
    int col = -19;
    int row = 0;
    int spanCols = 19;
    int spanRows = 9;
    std::string magicWidgetId;
    std::wstring title;
    std::wstring albumImagePath;
    std::wstring albumFolderPath;
    std::vector<std::wstring> albumFiles;
    int albumIndex = 0;
    std::vector<std::wstring> filePaths;
    Microsoft::WRL::ComPtr<ID2D1Bitmap> albumBmp;
    D2D1_RECT_F rectDip{};
};

struct DesktopIconSlot {
    desktop::DesktopFileItem item;
    std::wstring displaySingleLine;
    bool isTruncated = false;
    int pageId = 0;
    D2D1_RECT_F rectDip{};
    Microsoft::WRL::ComPtr<ID2D1Bitmap> iconBmp;
};

using WallpaperChangedCallback = void (*)(void* userCtx, const AppConfig& updatedCfg);
using OpenStudioCallback = void (*)(void* userCtx);

class WidgetsWindow {
public:
    bool Create(HINSTANCE hInst, gfx::SharedGfxDevice* shared, HWND notifyHwnd, AppConfig* cfg,
                magic::MagicWidgetService* magicSvc,
                WallpaperChangedCallback onWallpaperChanged,
                OpenStudioCallback onOpenStudio,
                void* userCtx) noexcept;
    bool RecreateSurface(gfx::SharedGfxDevice* shared) noexcept;
    void ApplyConfig(const AppConfig& cfg) noexcept;
    void ReloadCardsAndIcons() noexcept;
    void SwitchPage(int delta) noexcept;
    void Destroy() noexcept;
    HWND Hwnd() const noexcept { return m_hwnd; }

private:
    static LRESULT CALLBACK WndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp);
    static DWORD WINAPI AsyncWeatherThread(LPVOID param);

    void LoadCardsFromConfig() noexcept;
    void RefreshDesktopIcons() noexcept;
    void LayoutCardsAndIcons() noexcept;
    void UpdatePlacementAndSurface(float dpiScale) noexcept;
    void ScheduleNextMinuteTick() noexcept;
    void StartTimers() noexcept;
    void StopTimers() noexcept;
    void TriggerOrbPulse(DWORD durationMs) noexcept;
    void SampleTelemetry() noexcept;
    void RequestWeatherRefresh(const wchar_t* city) noexcept;
    void QueryGpuAdapterName() noexcept;
    void EnsureBrushes(ID2D1DeviceContext* ctx) noexcept;
    void ReleaseBrushes() noexcept;
    void Render() noexcept;
    void RenderCard(ID2D1DeviceContext* ctx, DesktopCardSlot& card) noexcept;
    void RenderIconHoverExpansion(ID2D1DeviceContext* ctx, const DesktopIconSlot& slot) noexcept;
    int HitTestCardIndex(float dipX, float dipY) const noexcept;
    int HitTestIconIndex(float dipX, float dipY) const noexcept;
    Microsoft::WRL::ComPtr<ID2D1Bitmap> ExtractShellIcon(const wchar_t* path, ID2D1DeviceContext* ctx) noexcept;
    Microsoft::WRL::ComPtr<ID2D1Bitmap> LoadImageBitmap(const wchar_t* path, ID2D1DeviceContext* ctx) noexcept;

    HINSTANCE m_hInst = nullptr;
    gfx::SharedGfxDevice* m_shared = nullptr;
    gfx::DCompSurfaceHost m_surface;
    HWND m_notifyHwnd = nullptr;
    AppConfig* m_cfgPtr = nullptr;
    magic::MagicWidgetService* m_magicSvc = nullptr;
    WallpaperChangedCallback m_onWallpaperChanged = nullptr;
    OpenStudioCallback m_onOpenStudio = nullptr;
    void* m_userCtx = nullptr;

    HWND m_hwnd = nullptr;
    Microsoft::WRL::ComPtr<IWICImagingFactory> m_wic;
    Microsoft::WRL::ComPtr<IDWriteTextFormat> m_fontLarge;
    Microsoft::WRL::ComPtr<IDWriteTextFormat> m_fontTitle;
    Microsoft::WRL::ComPtr<IDWriteTextFormat> m_fontBody;
    Microsoft::WRL::ComPtr<IDWriteTextFormat> m_fontSmall;

    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_cardBg;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_cardRim;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_innerBg;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_hoverBg;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_textPrim;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_textSec;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_accentBlue;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_accentViolet;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_accentGreen;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_orbHoverRim;
    Microsoft::WRL::ComPtr<ID2D1SolidColorBrush> m_expandBg;

    int m_winW = 1920;
    int m_winH = 1048;
    float m_logW = 1920.0f;
    float m_logH = 1048.0f;
    float m_dpiScale = 1.0f;

    SystemMetricsCollector m_metrics;
    SystemMetricsSnapshot m_snap{};
    services::WeatherSnapshot m_weather{};
    services::HerdrSnapshot m_herdr{};
    services::CodingTokensSnapshot m_coding{};
    std::vector<services::QuickNoteEntry> m_notes;

    std::vector<DesktopCardSlot> m_cards;
    std::vector<DesktopIconSlot> m_icons;
    struct MagicClickZone {
        std::string widgetId;
        std::string nodeId;
        D2D1_RECT_F rectDip{};
    };
    std::vector<MagicClickZone> m_magicHits;

    int m_currentPage = 0;
    int m_totalPages = 1;
    int m_hoveredIconIdx = -1;
    bool m_orbHovered = false;
    float m_orbPhase = 0.0f;
    bool m_orbAnimating = false;
    ULONGLONG m_orbAnimDeadlineTick = 0;
    bool m_timersActive = false;
    bool m_deviceLostPosted = false;
    std::wstring m_lastWeatherCity;
    desktop::DesktopSortMode m_sortMode = desktop::DesktopSortMode::Default;
    wchar_t m_gpuName[64] = L"DComp 60Hz";
    int m_calViewYear = 2026;
    int m_calViewMonth = 1;
    std::wstring m_ramActionFeedback;
    ULONGLONG m_ramFeedbackUntilTick = 0;
};

} // namespace tao::widgets
