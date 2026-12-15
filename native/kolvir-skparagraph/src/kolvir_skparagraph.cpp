#include "kolvir_skparagraph.h"

#include "include/core/SkCanvas.h"
#include "include/core/SkData.h"
#include "include/core/SkFontMgr.h"
#include "include/core/SkFontStyle.h"
#include "include/core/SkPicture.h"
#include "include/core/SkPictureRecorder.h"
#include "include/core/SkStream.h"
#include "include/core/SkString.h"
#include "include/core/SkTextBlob.h"
#include "include/core/SkTypeface.h"
#include "modules/skparagraph/include/FontCollection.h"
#include "modules/skparagraph/include/Paragraph.h"
#include "modules/skparagraph/include/ParagraphBuilder.h"
#include "modules/skparagraph/include/ParagraphPainter.h"
#include "modules/skparagraph/include/ParagraphStyle.h"
#include "modules/skparagraph/include/TextStyle.h"
#include "modules/skparagraph/include/TypefaceFontProvider.h"
#include "modules/skunicode/include/SkUnicode_icu.h"

#if defined(SK_BUILD_FOR_WIN)
#include "include/ports/SkTypeface_win.h"
#elif defined(SK_BUILD_FOR_MAC) || defined(SK_BUILD_FOR_IOS)
#include "include/ports/SkFontMgr_mac_ct.h"
#elif defined(SK_FONTMGR_FONTCONFIG_AVAILABLE)
#include "include/ports/SkFontMgr_fontconfig.h"
#include "include/ports/SkFontScanner_FreeType.h"
#else
#include "include/ports/SkFontMgr_empty.h"
#endif

#include <algorithm>
#include <atomic>
#include <cstdlib>
#include <cstring>
#include <memory>
#include <new>
#include <string>
#include <unordered_map>
#include <utility>
#include <vector>

using skia::textlayout::FontCollection;
using skia::textlayout::LineMetrics;
using skia::textlayout::Paragraph;
using skia::textlayout::ParagraphBuilder;
using skia::textlayout::ParagraphStyle;
using skia::textlayout::PlaceholderAlignment;
using skia::textlayout::PlaceholderStyle;
using skia::textlayout::RectHeightStyle;
using skia::textlayout::StrutStyle;
using skia::textlayout::TextAlign;
using skia::textlayout::TextBox;
using skia::textlayout::TextDecoration;
using skia::textlayout::TextDirection;
using skia::textlayout::TextStyle;
using skia::textlayout::TypefaceFontProvider;

namespace skia::textlayout {
extern thread_local bool gSkParagraphSkipLineMetricsStyles;
}

extern bool gSkUseThreadLocalStrikeCaches_IAcknowledgeThisIsIncrediblyExperimental;
namespace {
// SkParagraph shapes each style run through SkShaper, whose HarfBuzz callbacks ask SkFont for
// glyph bounds/metrics. With a global strike cache those lookups serialize every worker on one
// mutex; per-thread strike caches keep paragraph layout concurrency-safe and scalable.
const bool kThreadLocalStrikeCaches =
    (gSkUseThreadLocalStrikeCaches_IAcknowledgeThisIsIncrediblyExperimental = true);
}  // namespace

struct ksp_font_collection {
    sk_sp<FontCollection> collection;
    sk_sp<TypefaceFontProvider> assetManager;
    sk_sp<SkFontMgr> systemManager;
    sk_sp<SkUnicode> unicode;
    std::string defaultFamily;
    bool systemFallback = true;
    std::unordered_map<uint32_t, std::string> aliases;
};

struct RecordedRun {
    int32_t typefaceId = 0;
    uint32_t color = 0xFF000000u;
    float fontSize = 0.0f;
    float scaleX = 1.0f;
    float skewX = 0.0f;
    float originX = 0.0f;
    float originY = 0.0f;
    std::vector<uint16_t> glyphs;
    std::vector<float> xs;
    std::vector<float> ys;
};

struct RecordedRect {
    ksp_rect rect{};
    uint32_t color = 0xFF000000u;
};

struct RecordedLine {
    float x0 = 0.0f;
    float y0 = 0.0f;
    float x1 = 0.0f;
    float y1 = 0.0f;
    uint32_t color = 0xFF000000u;
    float strokeWidth = 1.0f;
};

struct RecordedTypeface {
    int32_t id = 0;
    std::string family;
    int32_t weight = 400;
    int32_t width = 5;
    int32_t slant = 0;
    int32_t registeredAlias = 0;
};

class RecordingPainter final : public skia::textlayout::ParagraphPainter {
public:
    explicit RecordingPainter(const std::unordered_map<uint32_t, std::string>& aliases)
        : fAliases(aliases) {}

    void drawTextBlob(const sk_sp<SkTextBlob>& blob,
                      SkScalar x,
                      SkScalar y,
                      const SkPaintOrID& paint) override {
        if (!blob) {
            return;
        }
        uint32_t color = SK_ColorBLACK;
        if (const auto* skPaint = std::get_if<SkPaint>(&paint)) {
            color = skPaint->getColor();
        }
        SkTextBlob::Iter iter(*blob);
        SkTextBlob::Iter::ExperimentalRun run;
        while (iter.experimentalNext(&run)) {
            if (run.count <= 0 || run.glyphs == nullptr || run.positions == nullptr) {
                continue;
            }
            RecordedRun recorded;
            recorded.typefaceId = EnsureTypeface(run.font.refTypeface());
            recorded.color = color;
            recorded.fontSize = run.font.getSize();
            recorded.scaleX = run.font.getScaleX();
            recorded.skewX = run.font.getSkewX();
            recorded.originX = x + fTranslateX;
            recorded.originY = y + fTranslateY;
            recorded.glyphs.reserve(static_cast<size_t>(run.count));
            recorded.xs.reserve(static_cast<size_t>(run.count));
            recorded.ys.reserve(static_cast<size_t>(run.count));
            for (int i = 0; i < run.count; ++i) {
                recorded.glyphs.push_back(static_cast<uint16_t>(run.glyphs[i]));
                recorded.xs.push_back(run.positions[i].fX);
                recorded.ys.push_back(run.positions[i].fY);
            }
            fRuns.push_back(std::move(recorded));
        }
    }

    void drawTextShadow(const sk_sp<SkTextBlob>& blob,
                        SkScalar x,
                        SkScalar y,
                        SkColor color,
                        SkScalar blurSigma) override {
        SkPaint paint;
        paint.setColor(color);
        drawTextBlob(blob, x, y, paint);
        (void)blurSigma;
    }

    void drawRect(const SkRect& rect, const SkPaintOrID& paint) override {
        uint32_t color = SK_ColorBLACK;
        if (const auto* skPaint = std::get_if<SkPaint>(&paint)) {
            color = skPaint->getColor();
        }
        RecordedRect recorded;
        recorded.rect = TranslateRect(rect);
        recorded.color = color;
        fRects.push_back(recorded);
    }

    void drawFilledRect(const SkRect& rect, const DecorationStyle& decorStyle) override {
        RecordedRect recorded;
        recorded.rect = TranslateRect(rect);
        recorded.color = decorStyle.getColor();
        fRects.push_back(recorded);
    }

    void drawPath(const SkPath& path, const DecorationStyle& decorStyle) override {
        (void)path;
        (void)decorStyle;
    }

    void drawLine(SkScalar x0,
                  SkScalar y0,
                  SkScalar x1,
                  SkScalar y1,
                  const DecorationStyle& decorStyle) override {
        RecordedLine line;
        line.x0 = x0 + fTranslateX;
        line.y0 = y0 + fTranslateY;
        line.x1 = x1 + fTranslateX;
        line.y1 = y1 + fTranslateY;
        line.color = decorStyle.getColor();
        line.strokeWidth = decorStyle.getStrokeWidth();
        fLines.push_back(line);
    }

    void clipRect(const SkRect& rect) override { (void)rect; }

    void translate(SkScalar dx, SkScalar dy) override {
        fTranslateX += dx;
        fTranslateY += dy;
    }

    void save() override { fStateStack.emplace_back(fTranslateX, fTranslateY); }

    void restore() override {
        if (!fStateStack.empty()) {
            fTranslateX = fStateStack.back().first;
            fTranslateY = fStateStack.back().second;
            fStateStack.pop_back();
        }
    }

    std::vector<RecordedRun> fRuns;
    std::vector<RecordedRect> fRects;
    std::vector<RecordedLine> fLines;
    std::vector<RecordedTypeface> fTypefaces;

private:
    ksp_rect TranslateRect(const SkRect& rect) const {
        return ksp_rect{
            rect.fLeft + fTranslateX,
            rect.fTop + fTranslateY,
            rect.fRight + fTranslateX,
            rect.fBottom + fTranslateY,
        };
    }

    int32_t EnsureTypeface(const sk_sp<SkTypeface>& typeface) {
        if (!typeface) {
            return -1;
        }
        const uint32_t uniqueId = typeface->uniqueID();
        const auto existing = fTypefaceIds.find(uniqueId);
        if (existing != fTypefaceIds.end()) {
            return existing->second;
        }
        RecordedTypeface info;
        info.id = static_cast<int32_t>(fTypefaces.size());
        const auto alias = fAliases.find(uniqueId);
        if (alias != fAliases.end()) {
            info.family = alias->second;
            info.registeredAlias = 1;
        } else {
            SkString family;
            typeface->getFamilyName(&family);
            info.family = family.c_str();
            info.registeredAlias = 0;
        }
        const SkFontStyle style = typeface->fontStyle();
        info.weight = style.weight();
        info.width = style.width();
        info.slant = static_cast<int32_t>(style.slant());
        fTypefaceIds.emplace(uniqueId, info.id);
        fTypefaces.push_back(std::move(info));
        return fTypefaces.back().id;
    }

    const std::unordered_map<uint32_t, std::string>& fAliases;
    std::unordered_map<uint32_t, int32_t> fTypefaceIds;
    std::vector<std::pair<float, float>> fStateStack;
    float fTranslateX = 0.0f;
    float fTranslateY = 0.0f;
};

struct ksp_paragraph_builder {
    ksp_font_collection* owner = nullptr;
    sk_sp<FontCollection> collection;
    sk_sp<SkUnicode> unicode;
    std::unique_ptr<ParagraphBuilder> builder;
    ParagraphStyle style;
};

struct ksp_paragraph {
    std::unique_ptr<Paragraph> paragraph;
    float maxWidth = 0.0f;
    std::unordered_map<uint32_t, std::string> aliases;
    std::unique_ptr<RecordingPainter> recording;
    std::vector<LineMetrics> cachedLines;
    bool linesValid = false;
};

namespace {
std::atomic<int64_t> g_liveParagraphs{0};
}

namespace {

std::string ToString(const char* data, size_t length) {
    if (data == nullptr || length == 0) {
        return {};
    }
    return std::string(data, length);
}

SkFontStyle MakeFontStyle(int32_t weight, int32_t italic) {
    const int clampedWeight = std::clamp<int32_t>(weight, 1, 1000);
    const SkFontStyle::Slant slant = italic ? SkFontStyle::kItalic_Slant : SkFontStyle::kUpright_Slant;
    return SkFontStyle(clampedWeight, SkFontStyle::kNormal_Width, slant);
}

TextStyle MakeTextStyle(const ksp_text_style& raw, const char* family, size_t familyLen) {
    TextStyle style;
    const float size = raw.font_size > 0.0f ? raw.font_size : 14.0f;
    style.setFontSize(size);
    style.setFontStyle(MakeFontStyle(raw.weight > 0 ? raw.weight : 400, raw.italic));
    style.setColor(raw.color);
    const std::string familyName = ToString(family, familyLen);
    if (!familyName.empty()) {
        std::vector<SkString> families;
        families.emplace_back(familyName.c_str());
        style.setFontFamilies(std::move(families));
    }
    TextDecoration decoration = skia::textlayout::kNoDecoration;
    if (raw.underline) {
        decoration = static_cast<TextDecoration>(decoration | skia::textlayout::kUnderline);
    }
    if (raw.strikethrough) {
        decoration = static_cast<TextDecoration>(decoration | skia::textlayout::kLineThrough);
    }
    style.setDecoration(decoration);
    style.setDecorationColor(raw.color);
    style.setDecorationStyle(skia::textlayout::kSolid);
    if (raw.baseline_shift != 0.0f) {
        style.setBaselineShift(raw.baseline_shift);
    }
    if (raw.letter_spacing != 0.0f) {
        style.setLetterSpacing(raw.letter_spacing);
    }
    if (raw.word_spacing != 0.0f) {
        style.setWordSpacing(raw.word_spacing);
    }
    if (raw.height_multiplier > 0.0f || raw.height_override) {
        style.setHeight(raw.height_multiplier > 0.0f ? raw.height_multiplier : 1.0f);
        style.setHeightOverride(raw.height_override != 0);
    }
    style.setHalfLeading(raw.half_leading != 0);
    return style;
}

TextAlign ToTextAlign(int32_t value) {
    switch (value) {
        case 1: return TextAlign::kRight;
        case 2: return TextAlign::kCenter;
        case 3: return TextAlign::kJustify;
        default: return TextAlign::kLeft;
    }
}

PlaceholderAlignment ToPlaceholderAlignment(int32_t value) {
    switch (value) {
        case 0: return PlaceholderAlignment::kTop;
        case 1: return PlaceholderAlignment::kMiddle;
        case 2: return PlaceholderAlignment::kBottom;
        default: return PlaceholderAlignment::kBottom;
    }
}

RectHeightStyle ToRectHeightStyle(int32_t value) {
    switch (value) {
        case 0: return RectHeightStyle::kTight;
        case 2: return RectHeightStyle::kIncludeLineSpacingMiddle;
        case 3: return RectHeightStyle::kIncludeLineSpacingTop;
        case 4: return RectHeightStyle::kIncludeLineSpacingBottom;
        case 5: return RectHeightStyle::kStrut;
        default: return RectHeightStyle::kMax;
    }
}

ksp_rect ToRect(const SkRect& r) {
    return ksp_rect{r.fLeft, r.fTop, r.fRight, r.fBottom};
}

sk_sp<SkFontMgr> MakeDefaultFontMgr() {
#if defined(__EMSCRIPTEN__)
    return SkFontMgr::RefEmpty();
#elif defined(SK_BUILD_FOR_ANDROID)
    return SkFontMgr::RefEmpty();
#elif defined(SK_BUILD_FOR_MAC) || defined(SK_BUILD_FOR_IOS)
    return SkFontMgr_New_CoreText(nullptr);
#elif defined(SK_BUILD_FOR_WIN)
    return SkFontMgr_New_DirectWrite();
#elif defined(SK_FONTMGR_FONTCONFIG_AVAILABLE)
    return SkFontMgr_New_FontConfig(nullptr, SkFontScanner_Make_FreeType());
#else
    return SkFontMgr_New_Custom_Empty();
#endif
}

}  // namespace

extern "C" {

KSP_API uint32_t ksp_abi_version(void) {
    return KSP_ABI_VERSION;
}

KSP_API const char* ksp_build_info(void) {
    return "kolvir_skparagraph: SkiaSharp 4.154.0 / mono/skia 993e88f35c9d107669824cf5575c002964e4b087";
}

KSP_API int64_t ksp_debug_live_paragraph_count(void) {
    return g_liveParagraphs.load();
}

KSP_API ksp_font_collection* ksp_font_collection_create(void) {
    auto* result = new (std::nothrow) ksp_font_collection();
    if (result == nullptr) {
        return nullptr;
    }
    result->collection = sk_sp<FontCollection>(new FontCollection());
    result->assetManager = sk_sp<TypefaceFontProvider>(new TypefaceFontProvider());
    result->systemManager = MakeDefaultFontMgr();
    result->unicode = SkUnicodes::ICU::Make();
    if (!result->unicode) {
        delete result;
        return nullptr;
    }
    result->collection->setAssetFontManager(result->assetManager);
    if (result->systemManager) {
        result->collection->setDefaultFontManager(result->systemManager);
    }
    return result;
}

KSP_API void ksp_font_collection_destroy(ksp_font_collection* collection) {
    delete collection;
}

KSP_API void ksp_font_collection_set_default_family(
    ksp_font_collection* collection,
    const char* family,
    size_t family_len) {
    if (collection == nullptr || collection->collection == nullptr) {
        return;
    }
    const std::string name = ToString(family, family_len);
    collection->defaultFamily = name;
    if (!name.empty()) {
        collection->collection->setDefaultFontManager(
            collection->systemManager, name.c_str());
    }
}

KSP_API int32_t ksp_font_collection_register_face(
    ksp_font_collection* collection,
    const char* family,
    size_t family_len,
    const void* data,
    size_t data_len,
    int32_t weight,
    int32_t italic) {
    if (collection == nullptr || collection->assetManager == nullptr ||
        family == nullptr || family_len == 0 || data == nullptr || data_len == 0) {
        return 0;
    }
    sk_sp<SkData> fontData = SkData::MakeWithCopy(data, data_len);
    if (!fontData) {
        return 0;
    }
    sk_sp<SkTypeface> typeface;
    if (collection->systemManager) {
        typeface = collection->systemManager->makeFromData(fontData, 0);
    }
    if (!typeface) {
        typeface = SkFontMgr::RefEmpty()->makeFromData(fontData, 0);
    }
    if (!typeface) {
        return 0;
    }
    if (collection->collection) {
        collection->collection->clearCaches();
    }
    const std::string aliasName = ToString(family, family_len);
    const SkString alias(aliasName.c_str());
    collection->aliases[typeface->uniqueID()] = aliasName;
    collection->assetManager->registerTypeface(std::move(typeface), alias);
    (void)weight;
    (void)italic;
    return 1;
}

KSP_API void ksp_font_collection_clear_asset_faces(ksp_font_collection* collection) {
    if (collection == nullptr || collection->collection == nullptr) {
        return;
    }
    collection->assetManager = sk_sp<TypefaceFontProvider>(new TypefaceFontProvider());
    collection->collection->setAssetFontManager(collection->assetManager);
    collection->aliases.clear();
    collection->collection->clearCaches();
}

KSP_API void ksp_font_collection_set_system_fallback(
    ksp_font_collection* collection,
    int32_t enable) {
    if (collection == nullptr || collection->collection == nullptr) {
        return;
    }
    collection->systemFallback = enable != 0;
    if (enable) {
        collection->collection->enableFontFallback();
        if (collection->systemManager) {
            collection->collection->setDefaultFontManager(collection->systemManager);
        }
    } else {
        collection->collection->disableFontFallback();
    }
    collection->collection->clearCaches();
}

KSP_API ksp_paragraph_builder* ksp_builder_create(
    ksp_font_collection* collection,
    const char* default_family,
    size_t default_family_len,
    float default_font_size,
    int32_t text_align,
    float line_spacing) {
    if (collection == nullptr || collection->collection == nullptr) {
        return nullptr;
    }
    auto* result = new (std::nothrow) ksp_paragraph_builder();
    if (result == nullptr) {
        return nullptr;
    }
    result->owner = collection;
    result->collection = collection->collection;
    result->unicode = collection->unicode;
    if (!result->unicode) {
        delete result;
        return nullptr;
    }

    ParagraphStyle style;
    style.setTextAlign(ToTextAlign(text_align));
    style.setTextDirection(TextDirection::kLtr);
    const float defaultSize = default_font_size > 0.0f ? default_font_size : 14.0f;
    TextStyle defaultStyle;
    defaultStyle.setFontSize(defaultSize);
    const std::string defaultName = ToString(default_family, default_family_len);
    if (!defaultName.empty()) {
        std::vector<SkString> families;
        families.emplace_back(defaultName.c_str());
        defaultStyle.setFontFamilies(std::move(families));
    }
    style.setTextStyle(defaultStyle);
    style.setFakeMissingFontStyles(false);

    if (line_spacing > 0.0f) {
        StrutStyle strut;
        strut.setStrutEnabled(true);
        strut.setFontSize(defaultSize);
        strut.setLeading(line_spacing / defaultSize);
        strut.setFontFamilies(defaultStyle.getFontFamilies());
        strut.setFontStyle(defaultStyle.getFontStyle());
        style.setStrutStyle(std::move(strut));
    }

    result->style = style;
    result->builder = ParagraphBuilder::make(style, result->collection, result->unicode);
    if (!result->builder) {
        delete result;
        return nullptr;
    }
    return result;
}

KSP_API void ksp_builder_destroy(ksp_paragraph_builder* builder) {
    delete builder;
}

KSP_API int32_t ksp_builder_add_text(
    ksp_paragraph_builder* builder,
    const uint16_t* text,
    size_t text_len,
    const ksp_text_style* style,
    const char* family,
    size_t family_len) {
    if (builder == nullptr || builder->builder == nullptr || text == nullptr || text_len == 0 || style == nullptr) {
        return 0;
    }
    if (style->struct_size != 0 && style->struct_size < sizeof(ksp_text_style)) {
        return 0;
    }
    TextStyle paragraphStyle = MakeTextStyle(*style, family, family_len);
    builder->builder->pushStyle(paragraphStyle);
    std::u16string utf16(reinterpret_cast<const char16_t*>(text), text_len);
    builder->builder->addText(utf16);
    builder->builder->pop();
    return 1;
}

KSP_API int32_t ksp_builder_add_placeholder(
    ksp_paragraph_builder* builder,
    float width,
    float height,
    int32_t alignment) {
    if (builder == nullptr || builder->builder == nullptr) {
        return 0;
    }
    PlaceholderStyle placeholder(
        std::max(0.0f, width),
        std::max(0.0f, height),
        ToPlaceholderAlignment(alignment),
        skia::textlayout::TextBaseline::kAlphabetic,
        0.0f);
    builder->builder->addPlaceholder(placeholder);
    return 1;
}

KSP_API ksp_paragraph* ksp_builder_build(ksp_paragraph_builder* builder) {
    if (builder == nullptr || builder->builder == nullptr) {
        return nullptr;
    }
    auto* result = new (std::nothrow) ksp_paragraph();
    if (result == nullptr) {
        return nullptr;
    }
    result->paragraph = builder->builder->Build();
    if (!result->paragraph) {
        delete result;
        return nullptr;
    }
    if (builder->owner != nullptr) {
        result->aliases = builder->owner->aliases;
    }
    g_liveParagraphs.fetch_add(1, std::memory_order_relaxed);
    return result;
}

KSP_API void ksp_paragraph_destroy(ksp_paragraph* paragraph) {
    if (paragraph != nullptr) {
        g_liveParagraphs.fetch_sub(1, std::memory_order_relaxed);
    }
    delete paragraph;
}

KSP_API void ksp_paragraph_layout(ksp_paragraph* paragraph, float max_width) {
    if (paragraph == nullptr || paragraph->paragraph == nullptr) {
        return;
    }
    const float width = max_width > 0.0f && SkIsFinite(max_width) ? max_width : 1.0e9f;
    paragraph->maxWidth = width;
    paragraph->linesValid = false;
    paragraph->paragraph->layout(width);
}

KSP_API int32_t ksp_paragraph_get_metrics(
    ksp_paragraph* paragraph,
    ksp_paragraph_metrics* metrics) {
    if (paragraph == nullptr || paragraph->paragraph == nullptr || metrics == nullptr) {
        return 0;
    }
    auto& p = *paragraph->paragraph;
    metrics->width = p.getMaxWidth();
    metrics->height = p.getHeight();
    metrics->longest_line = p.getLongestLine();
    metrics->min_intrinsic_width = p.getMinIntrinsicWidth();
    metrics->max_intrinsic_width = p.getMaxIntrinsicWidth();
    metrics->alphabetic_baseline = p.getAlphabeticBaseline();
    metrics->ideographic_baseline = p.getIdeographicBaseline();
    metrics->line_count = static_cast<int32_t>(p.lineNumber());
    metrics->exceeded_max_lines = p.didExceedMaxLines() ? 1 : 0;
    return 1;
}

KSP_API int32_t ksp_paragraph_get_line_metrics(
    ksp_paragraph* paragraph,
    int32_t index,
    ksp_line_metrics* metrics) {
    if (paragraph == nullptr || paragraph->paragraph == nullptr || metrics == nullptr || index < 0) {
        return 0;
    }
    if (!paragraph->linesValid) {
        paragraph->cachedLines.clear();
        skia::textlayout::gSkParagraphSkipLineMetricsStyles = true;
        paragraph->paragraph->getLineMetrics(paragraph->cachedLines);
        skia::textlayout::gSkParagraphSkipLineMetricsStyles = false;
        paragraph->linesValid = true;
    }
    const auto& lines = paragraph->cachedLines;
    if (static_cast<size_t>(index) >= lines.size()) {
        return 0;
    }
    const LineMetrics& line = lines[static_cast<size_t>(index)];
    metrics->start = static_cast<uint32_t>(line.fStartIndex);
    metrics->end = static_cast<uint32_t>(line.fEndIndex);
    metrics->end_excluding_whitespace = static_cast<uint32_t>(line.fEndExcludingWhitespaces);
    metrics->end_including_newline = static_cast<uint32_t>(line.fEndIncludingNewline);
    metrics->hard_break = line.fHardBreak ? 1 : 0;
    metrics->ascent = static_cast<float>(line.fAscent);
    metrics->descent = static_cast<float>(line.fDescent);
    metrics->height = static_cast<float>(line.fHeight);
    metrics->width = static_cast<float>(line.fWidth);
    metrics->left = static_cast<float>(line.fLeft);
    metrics->baseline = static_cast<float>(line.fBaseline);
    return 1;
}

KSP_API int32_t ksp_paragraph_get_line_metrics_all(
    ksp_paragraph* paragraph,
    ksp_line_metrics* metrics,
    size_t capacity) {
    if (paragraph == nullptr || paragraph->paragraph == nullptr) {
        return 0;
    }
    if (!paragraph->linesValid) {
        paragraph->cachedLines.clear();
        skia::textlayout::gSkParagraphSkipLineMetricsStyles = true;
        paragraph->paragraph->getLineMetrics(paragraph->cachedLines);
        skia::textlayout::gSkParagraphSkipLineMetricsStyles = false;
        paragraph->linesValid = true;
    }
    const auto& lines = paragraph->cachedLines;
    const int32_t count = static_cast<int32_t>(lines.size());
    if (metrics == nullptr || capacity == 0) {
        return count;
    }
    const size_t writeCount = std::min(capacity, lines.size());
    for (size_t i = 0; i < writeCount; ++i) {
        const LineMetrics& line = lines[i];
        ksp_line_metrics& out = metrics[i];
        out.start = static_cast<uint32_t>(line.fStartIndex);
        out.end = static_cast<uint32_t>(line.fEndIndex);
        out.end_excluding_whitespace = static_cast<uint32_t>(line.fEndExcludingWhitespaces);
        out.end_including_newline = static_cast<uint32_t>(line.fEndIncludingNewline);
        out.hard_break = line.fHardBreak ? 1 : 0;
        out.ascent = static_cast<float>(line.fAscent);
        out.descent = static_cast<float>(line.fDescent);
        out.height = static_cast<float>(line.fHeight);
        out.width = static_cast<float>(line.fWidth);
        out.left = static_cast<float>(line.fLeft);
        out.baseline = static_cast<float>(line.fBaseline);
    }
    return count;
}

KSP_API int32_t ksp_paragraph_get_placeholder_rects(
    ksp_paragraph* paragraph,
    ksp_rect* rects,
    size_t capacity) {
    if (paragraph == nullptr || paragraph->paragraph == nullptr) {
        return -1;
    }
    std::vector<TextBox> boxes = paragraph->paragraph->getRectsForPlaceholders();
    const int32_t count = static_cast<int32_t>(boxes.size());
    if (rects != nullptr && capacity > 0) {
        const size_t writeCount = std::min(capacity, boxes.size());
        for (size_t i = 0; i < writeCount; ++i) {
            rects[i] = ToRect(boxes[i].rect);
        }
    }
    return count;
}

KSP_API int32_t ksp_paragraph_get_rects_for_range(
    ksp_paragraph* paragraph,
    uint32_t start,
    uint32_t end,
    int32_t height_style,
    ksp_rect* rects,
    size_t capacity) {
    if (paragraph == nullptr || paragraph->paragraph == nullptr) {
        return -1;
    }
    std::vector<TextBox> boxes = paragraph->paragraph->getRectsForRange(
        start,
        end,
        ToRectHeightStyle(height_style),
        skia::textlayout::RectWidthStyle::kTight);
    const int32_t count = static_cast<int32_t>(boxes.size());
    if (rects != nullptr && capacity > 0) {
        const size_t writeCount = std::min(capacity, boxes.size());
        for (size_t i = 0; i < writeCount; ++i) {
            rects[i] = ToRect(boxes[i].rect);
        }
    }
    return count;
}

KSP_API int32_t ksp_paragraph_get_glyph_position_at_coordinate(
    ksp_paragraph* paragraph,
    float x,
    float y,
    int32_t* position,
    int32_t* affinity) {
    if (paragraph == nullptr || paragraph->paragraph == nullptr) {
        return 0;
    }
    const auto result = paragraph->paragraph->getGlyphPositionAtCoordinate(x, y);
    if (position != nullptr) {
        *position = result.position;
    }
    if (affinity != nullptr) {
        *affinity = result.affinity == skia::textlayout::kUpstream ? 1 : 0;
    }
    return 1;
}

KSP_API int32_t ksp_paragraph_get_closest_glyph_info(
    ksp_paragraph* paragraph,
    float x,
    float y,
    ksp_glyph_info* info) {
    if (paragraph == nullptr || paragraph->paragraph == nullptr || info == nullptr) {
        return 0;
    }
    Paragraph::GlyphInfo glyph{};
    if (!paragraph->paragraph->getClosestUTF16GlyphInfoAt(x, y, &glyph)) {
        return 0;
    }
    info->bounds = ToRect(glyph.fGraphemeLayoutBounds);
    info->range_start = static_cast<uint32_t>(glyph.fGraphemeClusterTextRange.start);
    info->range_end = static_cast<uint32_t>(glyph.fGraphemeClusterTextRange.end);
    info->is_rtl = glyph.fDirection == TextDirection::kRtl ? 1 : 0;
    info->is_ellipsis = glyph.fIsEllipsis ? 1 : 0;
    return 1;
}

KSP_API int32_t ksp_paragraph_paint_to_picture(
    ksp_paragraph* paragraph,
    ksp_buffer* buffer) {
    if (paragraph == nullptr || paragraph->paragraph == nullptr || buffer == nullptr) {
        return 0;
    }
    buffer->data = nullptr;
    buffer->size = 0;

    const float width = std::max(paragraph->paragraph->getMaxWidth(), paragraph->paragraph->getLongestLine());
    const float height = paragraph->paragraph->getHeight();
    const SkRect cull = SkRect::MakeLTRB(
        -10000.0f,
        -10000.0f,
        std::max(width, 1.0f) + 10000.0f,
        std::max(height, 1.0f) + 10000.0f);

    SkPictureRecorder recorder;
    SkCanvas* canvas = recorder.beginRecording(cull);
    if (canvas == nullptr) {
        return 0;
    }
    paragraph->paragraph->paint(canvas, 0.0f, 0.0f);
    sk_sp<SkPicture> picture = recorder.finishRecordingAsPicture();
    if (!picture) {
        return 0;
    }
    sk_sp<SkData> data = picture->serialize();
    if (!data || data->size() == 0) {
        return 0;
    }
    void* memory = std::malloc(data->size());
    if (memory == nullptr) {
        return 0;
    }
    std::memcpy(memory, data->data(), data->size());
    buffer->data = static_cast<uint8_t*>(memory);
    buffer->size = data->size();
    return 1;
}

KSP_API void ksp_buffer_free(ksp_buffer* buffer) {
    if (buffer == nullptr) {
        return;
    }
    std::free(buffer->data);
    buffer->data = nullptr;
    buffer->size = 0;
}

KSP_API int32_t ksp_paragraph_record_paint(ksp_paragraph* paragraph) {
    if (paragraph == nullptr || paragraph->paragraph == nullptr) {
        return 0;
    }
    auto recorder = std::make_unique<RecordingPainter>(paragraph->aliases);
    paragraph->paragraph->paint(recorder.get(), 0.0f, 0.0f);
    paragraph->recording = std::move(recorder);
    return 1;
}

KSP_API int32_t ksp_paragraph_get_paint_run_count(ksp_paragraph* paragraph) {
    if (paragraph == nullptr || paragraph->recording == nullptr) {
        return 0;
    }
    return static_cast<int32_t>(paragraph->recording->fRuns.size());
}

KSP_API int32_t ksp_paragraph_get_paint_run_info(
    ksp_paragraph* paragraph,
    int32_t index,
    ksp_paint_run_info* info) {
    if (paragraph == nullptr || paragraph->recording == nullptr || info == nullptr ||
        index < 0 || static_cast<size_t>(index) >= paragraph->recording->fRuns.size()) {
        return 0;
    }
    const RecordedRun& run = paragraph->recording->fRuns[static_cast<size_t>(index)];
    info->typeface_id = run.typefaceId;
    info->glyph_count = static_cast<int32_t>(run.glyphs.size());
    info->color = run.color;
    info->font_size = run.fontSize;
    info->scale_x = run.scaleX;
    info->skew_x = run.skewX;
    info->origin_x = run.originX;
    info->origin_y = run.originY;
    return 1;
}

KSP_API int32_t ksp_paragraph_copy_paint_run_glyphs(
    ksp_paragraph* paragraph,
    int32_t index,
    uint16_t* glyphs,
    size_t capacity) {
    if (paragraph == nullptr || paragraph->recording == nullptr ||
        index < 0 || static_cast<size_t>(index) >= paragraph->recording->fRuns.size()) {
        return -1;
    }
    const RecordedRun& run = paragraph->recording->fRuns[static_cast<size_t>(index)];
    const size_t count = run.glyphs.size();
    if (glyphs != nullptr && capacity > 0) {
        const size_t writeCount = std::min(capacity, count);
        std::memcpy(glyphs, run.glyphs.data(), writeCount * sizeof(uint16_t));
    }
    return static_cast<int32_t>(count);
}

KSP_API int32_t ksp_paragraph_copy_paint_run_positions(
    ksp_paragraph* paragraph,
    int32_t index,
    float* xs,
    float* ys,
    size_t capacity) {
    if (paragraph == nullptr || paragraph->recording == nullptr ||
        index < 0 || static_cast<size_t>(index) >= paragraph->recording->fRuns.size()) {
        return -1;
    }
    const RecordedRun& run = paragraph->recording->fRuns[static_cast<size_t>(index)];
    const size_t count = run.xs.size();
    if (xs != nullptr && ys != nullptr && capacity > 0) {
        const size_t writeCount = std::min(capacity, count);
        std::memcpy(xs, run.xs.data(), writeCount * sizeof(float));
        std::memcpy(ys, run.ys.data(), writeCount * sizeof(float));
    }
    return static_cast<int32_t>(count);
}

KSP_API int32_t ksp_paragraph_get_paint_rect_count(ksp_paragraph* paragraph) {
    if (paragraph == nullptr || paragraph->recording == nullptr) {
        return 0;
    }
    return static_cast<int32_t>(paragraph->recording->fRects.size());
}

KSP_API int32_t ksp_paragraph_get_paint_rect(
    ksp_paragraph* paragraph,
    int32_t index,
    ksp_rect* rect,
    uint32_t* color) {
    if (paragraph == nullptr || paragraph->recording == nullptr || rect == nullptr ||
        index < 0 || static_cast<size_t>(index) >= paragraph->recording->fRects.size()) {
        return 0;
    }
    const RecordedRect& recorded = paragraph->recording->fRects[static_cast<size_t>(index)];
    *rect = recorded.rect;
    if (color != nullptr) {
        *color = recorded.color;
    }
    return 1;
}

KSP_API int32_t ksp_paragraph_get_paint_line_count(ksp_paragraph* paragraph) {
    if (paragraph == nullptr || paragraph->recording == nullptr) {
        return 0;
    }
    return static_cast<int32_t>(paragraph->recording->fLines.size());
}

KSP_API int32_t ksp_paragraph_get_paint_line(
    ksp_paragraph* paragraph,
    int32_t index,
    float* x0,
    float* y0,
    float* x1,
    float* y1,
    uint32_t* color,
    float* stroke_width) {
    if (paragraph == nullptr || paragraph->recording == nullptr ||
        index < 0 || static_cast<size_t>(index) >= paragraph->recording->fLines.size()) {
        return 0;
    }
    const RecordedLine& line = paragraph->recording->fLines[static_cast<size_t>(index)];
    if (x0) *x0 = line.x0;
    if (y0) *y0 = line.y0;
    if (x1) *x1 = line.x1;
    if (y1) *y1 = line.y1;
    if (color) *color = line.color;
    if (stroke_width) *stroke_width = line.strokeWidth;
    return 1;
}

KSP_API int32_t ksp_paragraph_get_typeface_count(ksp_paragraph* paragraph) {
    if (paragraph == nullptr || paragraph->recording == nullptr) {
        return 0;
    }
    return static_cast<int32_t>(paragraph->recording->fTypefaces.size());
}

KSP_API int32_t ksp_paragraph_get_typeface_info(
    ksp_paragraph* paragraph,
    int32_t index,
    ksp_typeface_info* info,
    char* family_utf8,
    size_t family_capacity,
    size_t* family_size) {
    if (paragraph == nullptr || paragraph->recording == nullptr || info == nullptr ||
        index < 0 || static_cast<size_t>(index) >= paragraph->recording->fTypefaces.size()) {
        return 0;
    }
    const RecordedTypeface& tf = paragraph->recording->fTypefaces[static_cast<size_t>(index)];
    info->id = tf.id;
    info->weight = tf.weight;
    info->width = tf.width;
    info->slant = tf.slant;
    info->registered_alias = tf.registeredAlias;
    if (family_size != nullptr) {
        *family_size = tf.family.size();
    }
    if (family_utf8 != nullptr && family_capacity > 0) {
        const size_t writeCount = std::min(family_capacity, tf.family.size());
        std::memcpy(family_utf8, tf.family.data(), writeCount);
        if (writeCount < family_capacity) {
            family_utf8[writeCount] = '\0';
        }
    }
    return 1;
}

}  // extern "C"
