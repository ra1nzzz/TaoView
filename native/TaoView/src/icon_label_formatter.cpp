#include "icon_label_formatter.h"
#include <wrl/client.h>
#include <vector>
#include <cwctype>

using Microsoft::WRL::ComPtr;

namespace tao::desktop {

namespace {

std::wstring TrimEndWhitespace(const std::wstring& s) noexcept {
    size_t end = s.size();
    while (end > 0 && std::iswspace(s[end - 1])) --end;
    return s.substr(0, end);
}

bool IsCombiningMark(wchar_t ch) noexcept {
    // Common Unicode combining diacritical ranges + variation selectors + ZWJ
    return (ch >= 0x0300 && ch <= 0x036F) ||
           (ch >= 0x1AB0 && ch <= 0x1AFF) ||
           (ch >= 0x1DC0 && ch <= 0x1DFF) ||
           (ch >= 0x20D0 && ch <= 0x20FF) ||
           (ch >= 0xFE00 && ch <= 0xFE0F) ||
           (ch >= 0xFE20 && ch <= 0xFE2F) ||
           ch == 0x200D;
}

std::vector<size_t> BuildClusterEndOffsets(const std::wstring& s) noexcept {
    std::vector<size_t> ends;
    ends.push_back(0);
    size_t i = 0;
    while (i < s.size()) {
        size_t next = i + 1;
        // Keep UTF-16 surrogate pairs intact
        if (s[i] >= 0xD800 && s[i] <= 0xDBFF && next < s.size() &&
            s[next] >= 0xDC00 && s[next] <= 0xDFFF) {
            ++next;
        }
        // Attach following combining marks / ZWJ sequences
        while (next < s.size()) {
            if (IsCombiningMark(s[next])) {
                bool isZwj = (s[next] == 0x200D);
                ++next;
                if (isZwj && next < s.size()) {
                    ++next;
                    if (next > 0 && next < s.size() &&
                        s[next - 1] >= 0xD800 && s[next - 1] <= 0xDBFF &&
                        s[next] >= 0xDC00 && s[next] <= 0xDFFF) {
                        ++next;
                    }
                }
            } else {
                break;
            }
        }
        ends.push_back(next);
        i = next;
    }
    return ends;
}

struct DWriteMeasureCtx {
    IDWriteFactory* factory;
    IDWriteTextFormat* format;
};

float MeasureWithDWrite(const std::wstring& s, void* ctx) noexcept {
    auto* c = static_cast<DWriteMeasureCtx*>(ctx);
    if (!c || !c->factory || !c->format || s.empty()) return 0.0f;
    ComPtr<IDWriteTextLayout> layout;
    if (FAILED(c->factory->CreateTextLayout(
            s.c_str(), static_cast<UINT32>(s.size()), c->format, 10000.0f, 100.0f, &layout)) || !layout) {
        return static_cast<float>(s.size()) * 8.0f;
    }
    DWRITE_TEXT_METRICS m{};
    if (FAILED(layout->GetMetrics(&m))) return static_cast<float>(s.size()) * 8.0f;
    return m.widthIncludingTrailingWhitespace;
}

} // namespace

SingleLineLabelResult FormatSingleLineLabel(
    const wchar_t* text,
    float maxWidthDip,
    MeasureWidthFn measureFn,
    void* measureCtx) noexcept {

    if (!text || !*text || !measureFn) {
        return { L"", false };
    }

    std::wstring src(text);
    size_t nlIdx = src.find_first_of(L"\r\n");
    bool hasLineBreak = (nlIdx != std::wstring::npos);
    std::wstring firstLine = hasLineBreak ? src.substr(0, nlIdx) : src;

    if (maxWidthDip <= 0.0f) {
        return { L"+", true };
    }

    if (!hasLineBreak && measureFn(firstLine, measureCtx) <= maxWidthDip) {
        return { firstLine, false };
    }

    if (firstLine.empty()) {
        return { L"+", true };
    }

    std::wstring trimmedFirst = TrimEndWhitespace(firstLine);
    if (measureFn(trimmedFirst + L"+", measureCtx) <= maxWidthDip) {
        return { trimmedFirst + L"+", true };
    }

    auto ends = BuildClusterEndOffsets(firstLine);
    size_t lo = 0;
    size_t hi = ends.size() - 1;
    while (lo < hi) {
        size_t mid = lo + (hi - lo + 1) / 2;
        std::wstring cand = TrimEndWhitespace(firstLine.substr(0, ends[mid])) + L"+";
        if (measureFn(cand, measureCtx) <= maxWidthDip) {
            lo = mid;
        } else {
            hi = mid - 1;
        }
    }

    std::wstring prefix = TrimEndWhitespace(firstLine.substr(0, ends[lo]));
    return { prefix + L"+", true };
}

SingleLineLabelResult FormatSingleLineLabelDWrite(
    const wchar_t* text,
    float maxWidthDip,
    IDWriteFactory* dwriteFactory,
    IDWriteTextFormat* textFormat) noexcept {

    DWriteMeasureCtx ctx{ dwriteFactory, textFormat };
    return FormatSingleLineLabel(text, maxWidthDip, MeasureWithDWrite, &ctx);
}

} // namespace tao::desktop
