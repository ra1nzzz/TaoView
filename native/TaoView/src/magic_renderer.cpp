#include "magic_renderer.h"
#include "json_value.h"
#include "tokens.h"
#include <wrl/client.h>
#include <cmath>
#include <cstdlib>

using Microsoft::WRL::ComPtr;

namespace tao::magic {

uint32_t ParseHexColorArgb(const std::string& hex, uint32_t fallback) noexcept {
    if (hex.empty()) return fallback;
    const char* s = hex.c_str();
    if (*s == '#') ++s;
    size_t len = std::strlen(s);
    if (len != 6 && len != 8) return fallback;
    char* endp = nullptr;
    unsigned long val = std::strtoul(s, &endp, 16);
    if (!endp || *endp != '\0') return fallback;
    return len == 6 ? (0xFF000000u | static_cast<uint32_t>(val)) : static_cast<uint32_t>(val);
}

namespace {

uint32_t ToneToArgb(const std::string& tone, uint32_t accentArgb) noexcept {
    if (tone == "accent") return accentArgb;
    if (tone == "success") return 0xFF34D399u;
    if (tone == "warning") return 0xFFFBBF24u;
    if (tone == "danger") return 0xFFFB7185u;
    if (tone == "muted") return tokens::kTextSecondary;
    return tokens::kTextPrimary;
}

void DrawUtf8Text(ID2D1DeviceContext* ctx, IDWriteTextFormat* fmt, const std::string& utf8,
                  const D2D1_RECT_F& rc, ID2D1Brush* br, DWRITE_TEXT_ALIGNMENT align,
                  DWRITE_PARAGRAPH_ALIGNMENT valign = DWRITE_PARAGRAPH_ALIGNMENT_NEAR) noexcept {
    if (!ctx || !fmt || utf8.empty() || !br) return;
    wchar_t wbuf[256]{};
    if (!json::Utf8ToWide(utf8.c_str(), utf8.size(), wbuf, _countof(wbuf))) return;
    fmt->SetTextAlignment(align);
    fmt->SetParagraphAlignment(valign);
    ctx->DrawTextW(wbuf, static_cast<UINT32>(std::wcslen(wbuf)), fmt, rc, br);
    if (valign != DWRITE_PARAGRAPH_ALIGNMENT_NEAR) {
        fmt->SetParagraphAlignment(DWRITE_PARAGRAPH_ALIGNMENT_NEAR);
    }
}

void RenderNodeRecursive(
    ID2D1DeviceContext* ctx,
    IDWriteTextFormat* fTitle,
    IDWriteTextFormat* fBody,
    IDWriteTextFormat* fSmall,
    const MagicRenderNode& node,
    const D2D1_RECT_F& rc,
    uint32_t accentArgb,
    std::vector<MagicHitTarget>* outHits) noexcept {

    float w = rc.right - rc.left;
    float h = rc.bottom - rc.top;
    if (w <= 2.0f || h <= 2.0f) return;

    ComPtr<ID2D1SolidColorBrush> br;
    if (node.type == "vstack" || node.type == "hstack") {
        bool horiz = (node.type == "hstack");
        size_t n = node.children.size();
        if (n == 0) return;
        float gap = node.gap >= 0.0f ? node.gap : 4.0f;
        float avail = (horiz ? w : h) - gap * static_cast<float>(n - 1);
        if (avail < 4.0f) avail = 4.0f;
        float totalWeight = 0.0f;
        for (const auto& c : node.children) totalWeight += (c.grow > 0.0f ? c.grow : 1.0f);
        float cursor = horiz ? rc.left : rc.top;
        for (const auto& c : node.children) {
            float weight = (c.grow > 0.0f ? c.grow : 1.0f);
            float seg = avail * (weight / totalWeight);
            D2D1_RECT_F childRc = horiz
                ? D2D1::RectF(cursor, rc.top, cursor + seg, rc.bottom)
                : D2D1::RectF(rc.left, cursor, rc.right, cursor + seg);
            RenderNodeRecursive(ctx, fTitle, fBody, fSmall, c, childRc, accentArgb, outHits);
            cursor += seg + gap;
        }
        return;
    }

    if (node.type == "spacer") return;

    if (node.type == "divider") {
        ctx->CreateSolidColorBrush(tokens::ArgbToD2D(0x28FFFFFFu), &br);
        float my = (rc.top + rc.bottom) * 0.5f;
        ctx->DrawLine(D2D1::Point2F(rc.left, my), D2D1::Point2F(rc.right, my), br.Get(), 1.0f);
        return;
    }

    if (node.type == "text") {
        ctx->CreateSolidColorBrush(tokens::ArgbToD2D(ToneToArgb(node.tone, accentArgb)), &br);
        IDWriteTextFormat* fmt = (node.role == "heading" || node.role == "metric") ? fTitle
                               : (node.role == "caption" ? fSmall : fBody);
        DrawUtf8Text(ctx, fmt, node.text, rc, br.Get(), DWRITE_TEXT_ALIGNMENT_LEADING);
        return;
    }

    if (node.type == "badge") {
        ComPtr<ID2D1SolidColorBrush> bg;
        uint32_t c = ToneToArgb(node.tone, accentArgb);
        ctx->CreateSolidColorBrush(tokens::ArgbToD2D(c, 0.24f), &bg);
        ctx->CreateSolidColorBrush(tokens::ArgbToD2D(c), &br);
        D2D1_ROUNDED_RECT rr{ rc, 6.0f, 6.0f };
        ctx->FillRoundedRectangle(rr, bg.Get());
        DrawUtf8Text(ctx, fSmall, node.text, rc, br.Get(), DWRITE_TEXT_ALIGNMENT_CENTER, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
        return;
    }

    if (node.type == "button" || node.type == "iconButton") {
        uint32_t bgArgb = (node.variant == "primary") ? accentArgb : 0x26FFFFFFu;
        ctx->CreateSolidColorBrush(tokens::ArgbToD2D(bgArgb), &br);
        ctx->FillRoundedRectangle(D2D1::RoundedRect(rc, 8.0f, 8.0f), br.Get());
        ComPtr<ID2D1SolidColorBrush> txtBr;
        ctx->CreateSolidColorBrush(tokens::ArgbToD2D(tokens::kTextPrimary), &txtBr);
        DrawUtf8Text(ctx, fSmall, node.text, rc, txtBr.Get(), DWRITE_TEXT_ALIGNMENT_CENTER, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
        if (outHits && !node.id.empty()) {
            outHits->push_back(MagicHitTarget{ node.id, rc });
        }
        return;
    }

    if (node.type == "progressBar") {
        float ratio = (node.maxVal > 1e-6) ? static_cast<float>(node.value / node.maxVal) : 0.0f;
        if (ratio < 0.0f) ratio = 0.0f;
        if (ratio > 1.0f) ratio = 1.0f;
        float barY = (rc.top + rc.bottom) * 0.5f - 4.0f;
        ComPtr<ID2D1SolidColorBrush> trk;
        ctx->CreateSolidColorBrush(tokens::ArgbToD2D(0x28FFFFFFu), &trk);
        ctx->CreateSolidColorBrush(tokens::ArgbToD2D(ToneToArgb(node.tone.empty() ? "accent" : node.tone, accentArgb)), &br);
        ctx->FillRoundedRectangle(D2D1::RoundedRect(D2D1::RectF(rc.left, barY, rc.right, barY + 8.0f), 4, 4), trk.Get());
        if (ratio > 0.01f) {
            ctx->FillRoundedRectangle(D2D1::RoundedRect(D2D1::RectF(rc.left, barY, rc.left + w * ratio, barY + 8.0f), 4, 4), br.Get());
        }
        return;
    }

    if (node.type == "progressRing") {
        float dim = (w < h ? w : h) - 8.0f;
        if (node.size > 16.0f && node.size < dim) dim = node.size;
        float r = dim * 0.46f;
        float cx = (rc.left + rc.right) * 0.5f;
        float cy = (rc.top + rc.bottom) * 0.5f;
        float ratio = (node.maxVal > 1e-6) ? static_cast<float>(node.value / node.maxVal) : 0.0f;
        if (ratio < 0.0f) ratio = 0.0f;
        if (ratio > 1.0f) ratio = 1.0f;

        ComPtr<ID2D1SolidColorBrush> trk, txtBr;
        ctx->CreateSolidColorBrush(tokens::ArgbToD2D(0x28FFFFFFu), &trk);
        ctx->CreateSolidColorBrush(tokens::ArgbToD2D(ToneToArgb(node.tone.empty() ? "accent" : node.tone, accentArgb)), &br);
        ctx->CreateSolidColorBrush(tokens::ArgbToD2D(tokens::kTextPrimary), &txtBr);

        ctx->DrawEllipse(D2D1::Ellipse(D2D1::Point2F(cx, cy), r, r), trk.Get(), 5.0f);
        // Segmented arc approximation for zero-allocation hardware D2D rendering
        int segs = static_cast<int>(ratio * 36.0f);
        constexpr float kPi = 3.1415926535f;
        for (int i = 0; i < segs; ++i) {
            float a0 = -kPi * 0.5f + (static_cast<float>(i) / 36.0f) * 2.0f * kPi;
            float a1 = -kPi * 0.5f + (static_cast<float>(i + 1) / 36.0f) * 2.0f * kPi;
            ctx->DrawLine(D2D1::Point2F(cx + std::cos(a0) * r, cy + std::sin(a0) * r),
                          D2D1::Point2F(cx + std::cos(a1) * r, cy + std::sin(a1) * r), br.Get(), 5.0f);
        }
        DrawUtf8Text(ctx, fBody, node.centerText, D2D1::RectF(cx - r, cy - 12, cx + r, cy + 8), txtBr.Get(), DWRITE_TEXT_ALIGNMENT_CENTER);
        if (!node.subtext.empty()) {
            ComPtr<ID2D1SolidColorBrush> subBr;
            ctx->CreateSolidColorBrush(tokens::ArgbToD2D(tokens::kTextSecondary), &subBr);
            DrawUtf8Text(ctx, fSmall, node.subtext, D2D1::RectF(cx - r, cy + 6, cx + r, cy + 20), subBr.Get(), DWRITE_TEXT_ALIGNMENT_CENTER);
        }
    }
}

} // namespace

void RenderMagicNodeTreeD2D(
    ID2D1DeviceContext* ctx,
    IDWriteTextFormat* fontTitle,
    IDWriteTextFormat* fontBody,
    IDWriteTextFormat* fontSmall,
    const MagicRenderNode& root,
    const D2D1_RECT_F& boundsDip,
    uint32_t accentArgb,
    std::vector<MagicHitTarget>* outHits) noexcept {

    if (!ctx) return;
    RenderNodeRecursive(ctx, fontTitle, fontBody, fontSmall, root, boundsDip, accentArgb, outHits);
}

} // namespace tao::magic
