#pragma once
#include <dwrite.h>
#include <string>

namespace tao::desktop {

struct SingleLineLabelResult {
    std::wstring displayText;
    bool isTruncated = false;
};

using MeasureWidthFn = float (*)(const std::wstring& s, void* ctx) noexcept;

// Exact 1:1 native port of v2.4.5 IconLabelFormatter:
// Drops extra lines on \r/\n, fits within maxWidthDip using binary search on code-point/grapheme boundaries,
// and appends trailing '+' whenever truncated.
SingleLineLabelResult FormatSingleLineLabel(
    const wchar_t* text,
    float maxWidthDip,
    MeasureWidthFn measureFn,
    void* measureCtx) noexcept;

// Convenience DirectWrite measurement wrapper.
SingleLineLabelResult FormatSingleLineLabelDWrite(
    const wchar_t* text,
    float maxWidthDip,
    IDWriteFactory* dwriteFactory,
    IDWriteTextFormat* textFormat) noexcept;

} // namespace tao::desktop
