#pragma once
#include "magic_contracts.h"
#include <d2d1_1.h>
#include <dwrite.h>
#include <vector>

namespace tao::magic {

struct MagicHitTarget {
    std::string nodeId;
    D2D1_RECT_F rectDip{};
};

// Native Direct2D declarative renderer for compiled Magic Widget trees.
// Records interactive button hit-rects in `outHits` so clicks dispatch directly to MagicWidgetService.
void RenderMagicNodeTreeD2D(
    ID2D1DeviceContext* ctx,
    IDWriteTextFormat* fontTitle,
    IDWriteTextFormat* fontBody,
    IDWriteTextFormat* fontSmall,
    const MagicRenderNode& root,
    const D2D1_RECT_F& boundsDip,
    uint32_t accentArgb,
    std::vector<MagicHitTarget>* outHits) noexcept;

uint32_t ParseHexColorArgb(const std::string& hex, uint32_t fallback = 0xFF3D7FFFu) noexcept;

} // namespace tao::magic
