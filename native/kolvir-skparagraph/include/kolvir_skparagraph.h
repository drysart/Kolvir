#ifndef KOLVIR_SKPARAGRAPH_H
#define KOLVIR_SKPARAGRAPH_H

#include <stddef.h>
#include <stdint.h>

#if defined(_WIN32)
#if defined(KOLVIR_SKPARAGRAPH_EXPORTS)
#define KSP_API __declspec(dllexport)
#else
#define KSP_API __declspec(dllimport)
#endif
#else
#define KSP_API __attribute__((visibility("default")))
#endif

#ifdef __cplusplus
extern "C" {
#endif

#define KSP_ABI_VERSION 2u

typedef struct ksp_font_collection ksp_font_collection;
typedef struct ksp_paragraph_builder ksp_paragraph_builder;
typedef struct ksp_paragraph ksp_paragraph;

typedef struct ksp_buffer {
    uint8_t* data;
    size_t size;
} ksp_buffer;

typedef struct ksp_text_style {
    uint32_t struct_size;
    float font_size;
    int32_t weight;
    int32_t italic;
    uint32_t color;
    int32_t underline;
    int32_t strikethrough;
    float baseline_shift;
    float letter_spacing;
    float word_spacing;
    float height_multiplier;
    int32_t height_override;
    int32_t half_leading;
} ksp_text_style;

typedef struct ksp_paragraph_metrics {
    float width;
    float height;
    float longest_line;
    float min_intrinsic_width;
    float max_intrinsic_width;
    float alphabetic_baseline;
    float ideographic_baseline;
    int32_t line_count;
    int32_t exceeded_max_lines;
} ksp_paragraph_metrics;

typedef struct ksp_line_metrics {
    uint32_t start;
    uint32_t end;
    uint32_t end_excluding_whitespace;
    uint32_t end_including_newline;
    int32_t hard_break;
    float ascent;
    float descent;
    float height;
    float width;
    float left;
    float baseline;
} ksp_line_metrics;

typedef struct ksp_rect {
    float left;
    float top;
    float right;
    float bottom;
} ksp_rect;

typedef struct ksp_glyph_info {
    ksp_rect bounds;
    uint32_t range_start;
    uint32_t range_end;
    int32_t is_rtl;
    int32_t is_ellipsis;
} ksp_glyph_info;

typedef struct ksp_paint_run_info {
    int32_t typeface_id;
    int32_t glyph_count;
    uint32_t color;
    float font_size;
    float scale_x;
    float skew_x;
    float origin_x;
    float origin_y;
} ksp_paint_run_info;

typedef struct ksp_typeface_info {
    int32_t id;
    int32_t weight;
    int32_t width;
    int32_t slant;
    int32_t registered_alias;
} ksp_typeface_info;

KSP_API uint32_t ksp_abi_version(void);
KSP_API const char* ksp_build_info(void);
KSP_API int64_t ksp_debug_live_paragraph_count(void);

KSP_API ksp_font_collection* ksp_font_collection_create(void);
KSP_API void ksp_font_collection_destroy(ksp_font_collection* collection);
KSP_API void ksp_font_collection_set_default_family(
    ksp_font_collection* collection,
    const char* family,
    size_t family_len);
KSP_API int32_t ksp_font_collection_register_face(
    ksp_font_collection* collection,
    const char* family,
    size_t family_len,
    const void* data,
    size_t data_len,
    int32_t weight,
    int32_t italic);
KSP_API void ksp_font_collection_clear_asset_faces(ksp_font_collection* collection);
KSP_API void ksp_font_collection_set_system_fallback(
    ksp_font_collection* collection,
    int32_t enable);

KSP_API ksp_paragraph_builder* ksp_builder_create(
    ksp_font_collection* collection,
    const char* default_family,
    size_t default_family_len,
    float default_font_size,
    int32_t text_align,
    float line_spacing);
KSP_API void ksp_builder_destroy(ksp_paragraph_builder* builder);
KSP_API int32_t ksp_builder_add_text(
    ksp_paragraph_builder* builder,
    const uint16_t* text,
    size_t text_len,
    const ksp_text_style* style,
    const char* family,
    size_t family_len);
KSP_API int32_t ksp_builder_add_placeholder(
    ksp_paragraph_builder* builder,
    float width,
    float height,
    int32_t alignment);
KSP_API ksp_paragraph* ksp_builder_build(ksp_paragraph_builder* builder);

KSP_API void ksp_paragraph_destroy(ksp_paragraph* paragraph);
KSP_API void ksp_paragraph_layout(ksp_paragraph* paragraph, float max_width);
KSP_API int32_t ksp_paragraph_get_metrics(
    ksp_paragraph* paragraph,
    ksp_paragraph_metrics* metrics);
KSP_API int32_t ksp_paragraph_get_line_metrics(
    ksp_paragraph* paragraph,
    int32_t index,
    ksp_line_metrics* metrics);
KSP_API int32_t ksp_paragraph_get_line_metrics_all(
    ksp_paragraph* paragraph,
    ksp_line_metrics* metrics,
    size_t capacity);
KSP_API int32_t ksp_paragraph_get_placeholder_rects(
    ksp_paragraph* paragraph,
    ksp_rect* rects,
    size_t capacity);
KSP_API int32_t ksp_paragraph_get_rects_for_range(
    ksp_paragraph* paragraph,
    uint32_t start,
    uint32_t end,
    int32_t height_style,
    ksp_rect* rects,
    size_t capacity);
KSP_API int32_t ksp_paragraph_get_glyph_position_at_coordinate(
    ksp_paragraph* paragraph,
    float x,
    float y,
    int32_t* position,
    int32_t* affinity);
KSP_API int32_t ksp_paragraph_get_closest_glyph_info(
    ksp_paragraph* paragraph,
    float x,
    float y,
    ksp_glyph_info* info);
KSP_API int32_t ksp_paragraph_paint_to_picture(
    ksp_paragraph* paragraph,
    ksp_buffer* buffer);
KSP_API void ksp_buffer_free(ksp_buffer* buffer);

KSP_API int32_t ksp_paragraph_record_paint(ksp_paragraph* paragraph);
KSP_API int32_t ksp_paragraph_get_paint_run_count(ksp_paragraph* paragraph);
KSP_API int32_t ksp_paragraph_get_paint_run_info(
    ksp_paragraph* paragraph,
    int32_t index,
    ksp_paint_run_info* info);
KSP_API int32_t ksp_paragraph_copy_paint_run_glyphs(
    ksp_paragraph* paragraph,
    int32_t index,
    uint16_t* glyphs,
    size_t capacity);
KSP_API int32_t ksp_paragraph_copy_paint_run_positions(
    ksp_paragraph* paragraph,
    int32_t index,
    float* xs,
    float* ys,
    size_t capacity);
KSP_API int32_t ksp_paragraph_get_paint_rect_count(ksp_paragraph* paragraph);
KSP_API int32_t ksp_paragraph_get_paint_rect(
    ksp_paragraph* paragraph,
    int32_t index,
    ksp_rect* rect,
    uint32_t* color);
KSP_API int32_t ksp_paragraph_get_paint_line_count(ksp_paragraph* paragraph);
KSP_API int32_t ksp_paragraph_get_paint_line(
    ksp_paragraph* paragraph,
    int32_t index,
    float* x0,
    float* y0,
    float* x1,
    float* y1,
    uint32_t* color,
    float* stroke_width);
KSP_API int32_t ksp_paragraph_get_typeface_count(ksp_paragraph* paragraph);
KSP_API int32_t ksp_paragraph_get_typeface_info(
    ksp_paragraph* paragraph,
    int32_t index,
    ksp_typeface_info* info,
    char* family_utf8,
    size_t family_capacity,
    size_t* family_size);

#ifdef __cplusplus
}
#endif

#endif
