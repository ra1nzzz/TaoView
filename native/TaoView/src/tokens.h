#pragma once
#include <cstdint>
#include <cmath>
#include <d2d1.h>
#include "version.h"

namespace tao::tokens {

inline constexpr wchar_t kVersionW[] = TAOVIEW_VER_WSTR;
inline constexpr char kVersionA[] = TAOVIEW_VER_STR;
inline constexpr int kConfigSchemaVersion = 5;

// Modular 16px Micro-Grid Geometry (Design System 2.0)
inline constexpr float kGridU = 16.0f;
inline constexpr int kCardSmallCols = 9;    // 9 * 16 = 144 DIP
inline constexpr int kCardSmallRows = 9;
inline constexpr int kCardMediumCols = 19;  // 19 * 16 = 304 DIP
inline constexpr int kCardMediumRows = 9;
inline constexpr float kTopBarHeightDip = 32.0f;

// Concentric Corner Radius Ladder (Outer = Inner + Padding)
inline constexpr float kRadiusCapsule = 22.0f;  // Dock pill (22 - 8 = 14)
inline constexpr float kRadiusCard = 24.0f;     // Widget card (24 - 16 = 8)
inline constexpr float kRadiusFloat = 16.0f;    // Unified L3 popovers & Dock DWM preview (16 - 8 = 8)
inline constexpr float kRadiusLg = 14.0f;
inline constexpr float kRadiusMd = 8.0f;
inline constexpr float kDockPadding = 8.0f;
inline constexpr float kCardPadding = 16.0f;
inline constexpr float kFloatPadding = 8.0f;

// Dock Liquid Glass Icon Framing: matches Start menu white window outer diameter (~56% of glass tile)
inline constexpr float kDockInnerIconScale = 0.56f;
inline constexpr float kDesktopInnerIconScale = 0.65f;
inline constexpr float kDockMagnificationDefault = 1.25f;

// Tokyo-Night OLED Surface & Accent Tokens (0xAARRGGBB)
inline constexpr uint32_t kVoidArgb = 0xFF050712u;
inline constexpr uint32_t kCanvasDeepArgb = 0xFF0A0D18u;
inline constexpr uint32_t kSurfaceGlassDark = 0xCC0D111Eu;
inline constexpr uint32_t kSurfacePopoverDark = 0xEC121622u;
inline constexpr uint32_t kBorderHairline = 0x33FFFFFFu;
inline constexpr uint32_t kBorderHighlight = 0x55A4B4FFu;
inline constexpr uint32_t kElectricBlue = 0xFF4259F0u;
inline constexpr uint32_t kVioletAccent = 0xFF7D34FFu;
inline constexpr uint32_t kCyanAccent = 0xFF28B5F5u;
inline constexpr uint32_t kTextPrimary = 0xFFF2F5FAu;
inline constexpr uint32_t kTextSecondary = 0xB8C2CCDFu;

inline constexpr D2D1_COLOR_F ArgbToD2D(uint32_t argb, float alphaOverride = -1.0f) noexcept {
    float a = alphaOverride >= 0.0f ? alphaOverride : ((argb >> 24) & 0xFF) / 255.0f;
    float r = ((argb >> 16) & 0xFF) / 255.0f;
    float g = ((argb >> 8) & 0xFF) / 255.0f;
    float b = (argb & 0xFF) / 255.0f;
    return D2D1_COLOR_F{ r, g, b, a };
}

inline constexpr bool VerifyConcentricInvariants() noexcept {
    return (kRadiusCard - kCardPadding == kRadiusMd) &&
           (kRadiusFloat - kFloatPadding == kRadiusMd) &&
           (kRadiusCapsule - kDockPadding == kRadiusLg) &&
           (kCardSmallCols * kGridU == 144.0f) &&
           (kCardMediumCols * kGridU == 304.0f);
}

static_assert(VerifyConcentricInvariants(), "Design System 2.0 concentric invariants must hold");

} // namespace tao::tokens
