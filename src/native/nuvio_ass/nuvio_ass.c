#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include <ass/ass.h>

#if defined(__GNUC__) || defined(__clang__)
#define NUVIO_API __attribute__((visibility("default")))
#else
#define NUVIO_API
#endif

#ifdef __cplusplus
extern "C" {
#endif

typedef struct {
    ASS_Library* library;
    ASS_Renderer* renderer;
    ASS_Track* track;
    int width;
    int height;
    uint8_t* rgba;        /* Pre-allocated width * height * 4 framebuffer (zero GC/realloc) */
    int has_image;
    int prev_x;
    int prev_y;
    int prev_w;
    int prev_h;
    int cur_x;
    int cur_y;
    int cur_w;
    int cur_h;
    int live_read_order;
    char default_font_path[512];
} NuvioAssContext;

static void nuvio_ass_msg_cb(int level, const char* fmt, va_list va, void* data) {
    (void)level;
    (void)fmt;
    (void)va;
    (void)data;
}

static void clear_rect(uint8_t* rgba, int stride_px, int x, int y, int w, int h) {
    if (!rgba || w <= 0 || h <= 0) return;
    size_t row_bytes = (size_t)w * 4u;
    for (int row = 0; row < h; row++) {
        uint8_t* dst = rgba + (((size_t)(y + row) * (size_t)stride_px + (size_t)x) * 4u);
        memset(dst, 0, row_bytes);
    }
}

static void blend_ass_image(NuvioAssContext* ctx, const ASS_Image* img) {
    if (!img || img->w <= 0 || img->h <= 0 || !img->bitmap) return;

    int dst_x = img->dst_x;
    int dst_y = img->dst_y;
    int src_x = 0;
    int src_y = 0;
    int w = img->w;
    int h = img->h;

    if (dst_x < 0) { src_x = -dst_x; w += dst_x; dst_x = 0; }
    if (dst_y < 0) { src_y = -dst_y; h += dst_y; dst_y = 0; }
    if (dst_x + w > ctx->width)  w = ctx->width - dst_x;
    if (dst_y + h > ctx->height) h = ctx->height - dst_y;
    if (w <= 0 || h <= 0) return;

    /* libass color is 0xRRGGBBAA where AA is transparency (0 = opaque, 255 = invisible) */
    uint32_t c = img->color;
    uint32_t sr = (c >> 24) & 0xFFu;
    uint32_t sg = (c >> 16) & 0xFFu;
    uint32_t sb = (c >> 8)  & 0xFFu;
    uint32_t sa = 255u - (c & 0xFFu);
    if (sa == 0) return;

    for (int row = 0; row < h; row++) {
        const uint8_t* src_row = img->bitmap + (size_t)(src_y + row) * (size_t)img->stride + (size_t)src_x;
        uint8_t* dst_row = ctx->rgba + (((size_t)(dst_y + row) * (size_t)ctx->width + (size_t)dst_x) * 4u);

        for (int col = 0; col < w; col++) {
            uint32_t k = src_row[col];
            if (k == 0) continue;

            /* Effective source alpha in 0..255 */
            uint32_t a = (k * sa + 127u) / 255u;
            if (a == 0) continue;

            uint8_t* px = dst_row + (size_t)col * 4u;
            uint32_t da = px[3];

            if (a == 255u || da == 0u) {
                px[0] = (uint8_t)sr;
                px[1] = (uint8_t)sg;
                px[2] = (uint8_t)sb;
                px[3] = (uint8_t)a;
            } else {
                /* Porter-Duff source-over in straight RGBA */
                uint32_t inv_a = 255u - a;
                uint32_t out_a = a + (da * inv_a + 127u) / 255u;
                if (out_a > 0u) {
                    uint32_t da_scaled = (da * inv_a + 127u) / 255u;
                    px[0] = (uint8_t)((sr * a + (uint32_t)px[0] * da_scaled + out_a / 2u) / out_a);
                    px[1] = (uint8_t)((sg * a + (uint32_t)px[1] * da_scaled + out_a / 2u) / out_a);
                    px[2] = (uint8_t)((sb * a + (uint32_t)px[2] * da_scaled + out_a / 2u) / out_a);
                    px[3] = (uint8_t)(out_a > 255u ? 255u : out_a);
                }
            }
        }
    }
}

NUVIO_API int nuvio_ass_version(void) {
    return ass_library_version();
}

NUVIO_API void* nuvio_ass_create(int width, int height) {
    if (width <= 0 || height <= 0 || width > 1920 || height > 1080) {
        width = 1280;
        height = 720;
    }

    NuvioAssContext* ctx = (NuvioAssContext*)calloc(1, sizeof(NuvioAssContext));
    if (!ctx) return NULL;

    ctx->width = width;
    ctx->height = height;
    ctx->rgba = (uint8_t*)calloc((size_t)width * (size_t)height, 4u);
    if (!ctx->rgba) {
        free(ctx);
        return NULL;
    }

    ctx->library = ass_library_init();
    if (!ctx->library) {
        free(ctx->rgba);
        free(ctx);
        return NULL;
    }

    ass_set_message_cb(ctx->library, nuvio_ass_msg_cb, NULL);
    ass_set_extract_fonts(ctx->library, 1);

    ctx->renderer = ass_renderer_init(ctx->library);
    if (!ctx->renderer) {
        ass_library_done(ctx->library);
        free(ctx->rgba);
        free(ctx);
        return NULL;
    }

    ass_set_frame_size(ctx->renderer, width, height);
    ass_set_storage_size(ctx->renderer, width, height);
    /* No fontconfig dependency: use bundled fonts added via nuvio_ass_add_font */
    ass_set_fonts(ctx->renderer, NULL, "sans-serif", ASS_FONTPROVIDER_NONE, NULL, 0);
    return ctx;
}

NUVIO_API void nuvio_ass_destroy(void* handle) {
    NuvioAssContext* ctx = (NuvioAssContext*)handle;
    if (!ctx) return;
    if (ctx->track) ass_free_track(ctx->track);
    if (ctx->renderer) ass_renderer_done(ctx->renderer);
    if (ctx->library) ass_library_done(ctx->library);
    free(ctx->rgba);
    free(ctx);
}

NUVIO_API void nuvio_ass_set_default_font(void* handle, const char* font_path) {
    NuvioAssContext* ctx = (NuvioAssContext*)handle;
    if (!ctx || !ctx->renderer || !font_path || font_path[0] == '\0') return;
    size_t len = strlen(font_path);
    if (len >= sizeof(ctx->default_font_path)) len = sizeof(ctx->default_font_path) - 1;
    memcpy(ctx->default_font_path, font_path, len);
    ctx->default_font_path[len] = '\0';
    ass_set_fonts(ctx->renderer, ctx->default_font_path, NULL, ASS_FONTPROVIDER_NONE, NULL, 0);
}

NUVIO_API void nuvio_ass_add_font(void* handle, const char* name, const unsigned char* data, int data_size) {
    NuvioAssContext* ctx = (NuvioAssContext*)handle;
    if (!ctx || !ctx->library || !name || !data || data_size <= 0) return;
    ass_add_font(ctx->library, name, (const char*)data, data_size);
    const char* def = ctx->default_font_path[0] != '\0' ? ctx->default_font_path : NULL;
    ass_set_fonts(ctx->renderer, def, NULL, ASS_FONTPROVIDER_NONE, NULL, 0);
}

NUVIO_API void nuvio_ass_clear_track(void* handle) {
    NuvioAssContext* ctx = (NuvioAssContext*)handle;
    if (!ctx) return;
    if (ctx->track) {
        ass_free_track(ctx->track);
        ctx->track = NULL;
    }
    if (ctx->prev_w > 0 && ctx->prev_h > 0) {
        clear_rect(ctx->rgba, ctx->width, ctx->prev_x, ctx->prev_y, ctx->prev_w, ctx->prev_h);
    }
    ctx->has_image = 0;
    ctx->prev_x = ctx->prev_y = ctx->prev_w = ctx->prev_h = 0;
    ctx->cur_x = ctx->cur_y = ctx->cur_w = ctx->cur_h = 0;
    ctx->live_read_order = 0;
}

NUVIO_API int nuvio_ass_load_full_script(void* handle, const char* data, int data_size) {
    NuvioAssContext* ctx = (NuvioAssContext*)handle;
    if (!ctx || !ctx->library || !data || data_size <= 0) return 0;

    nuvio_ass_clear_track(ctx);
    ctx->track = ass_read_memory(ctx->library, (char*)data, (size_t)data_size, NULL);
    return ctx->track != NULL ? 1 : 0;
}

NUVIO_API int nuvio_ass_load_header(void* handle, const char* codec_private, int data_size) {
    NuvioAssContext* ctx = (NuvioAssContext*)handle;
    if (!ctx || !ctx->library || !codec_private || data_size <= 0) return 0;

    nuvio_ass_clear_track(ctx);
    ctx->track = ass_new_track(ctx->library);
    if (!ctx->track) return 0;

    ass_process_codec_private(ctx->track, (char*)codec_private, data_size);
    return 1;
}

NUVIO_API void nuvio_ass_process_chunk(
    void* handle,
    const char* chunk,
    int chunk_size,
    long long start_ms,
    long long duration_ms)
{
    NuvioAssContext* ctx = (NuvioAssContext*)handle;
    if (!ctx || !ctx->track || !chunk || chunk_size <= 0) return;
    if (duration_ms <= 0) duration_ms = 4000;
    ass_process_chunk(ctx->track, (char*)chunk, chunk_size, start_ms, duration_ms);
}

NUVIO_API void nuvio_ass_flush_events(void* handle) {
    NuvioAssContext* ctx = (NuvioAssContext*)handle;
    if (!ctx || !ctx->track) return;
    ass_flush_events(ctx->track);
    if (ctx->prev_w > 0 && ctx->prev_h > 0) {
        clear_rect(ctx->rgba, ctx->width, ctx->prev_x, ctx->prev_y, ctx->prev_w, ctx->prev_h);
    }
    ctx->has_image = 0;
    ctx->prev_x = ctx->prev_y = ctx->prev_w = ctx->prev_h = 0;
    ctx->cur_x = ctx->cur_y = ctx->cur_w = ctx->cur_h = 0;
}

NUVIO_API int nuvio_ass_render(
    void* handle,
    long long time_ms,
    int* out_changed,
    int* out_x,
    int* out_y,
    int* out_w,
    int* out_h)
{
    if (out_changed) *out_changed = 0;
    if (out_x) *out_x = 0;
    if (out_y) *out_y = 0;
    if (out_w) *out_w = 0;
    if (out_h) *out_h = 0;

    NuvioAssContext* ctx = (NuvioAssContext*)handle;
    if (!ctx || !ctx->renderer || !ctx->track) return 0;

    int detect_change = 0;
    ASS_Image* img = ass_render_frame(ctx->renderer, ctx->track, time_ms, &detect_change);

    int now_has_image = (img != NULL) ? 1 : 0;
    if (detect_change == 0 && now_has_image == ctx->has_image) {
        if (out_x) *out_x = ctx->cur_x;
        if (out_y) *out_y = ctx->cur_y;
        if (out_w) *out_w = ctx->cur_w;
        if (out_h) *out_h = ctx->cur_h;
        return ctx->has_image;
    }

    /* Dirty-rect clear of ONLY the previous subtitle area */
    if (ctx->prev_w > 0 && ctx->prev_h > 0) {
        clear_rect(ctx->rgba, ctx->width, ctx->prev_x, ctx->prev_y, ctx->prev_w, ctx->prev_h);
    }

    if (!img) {
        ctx->has_image = 0;
        ctx->prev_x = ctx->prev_y = ctx->prev_w = ctx->prev_h = 0;
        ctx->cur_x = ctx->cur_y = ctx->cur_w = ctx->cur_h = 0;
        if (out_changed) *out_changed = 1;
        return 0;
    }

    int min_x = ctx->width;
    int min_y = ctx->height;
    int max_x = 0;
    int max_y = 0;

    for (ASS_Image* cur = img; cur != NULL; cur = cur->next) {
        if (cur->w <= 0 || cur->h <= 0) continue;
        int x0 = cur->dst_x < 0 ? 0 : cur->dst_x;
        int y0 = cur->dst_y < 0 ? 0 : cur->dst_y;
        int x1 = cur->dst_x + cur->w;
        int y1 = cur->dst_y + cur->h;
        if (x1 > ctx->width)  x1 = ctx->width;
        if (y1 > ctx->height) y1 = ctx->height;
        if (x1 <= x0 || y1 <= y0) continue;

        if (x0 < min_x) min_x = x0;
        if (y0 < min_y) min_y = y0;
        if (x1 > max_x) max_x = x1;
        if (y1 > max_y) max_y = y1;

        blend_ass_image(ctx, cur);
    }

    if (max_x <= min_x || max_y <= min_y) {
        ctx->has_image = 0;
        ctx->prev_x = ctx->prev_y = ctx->prev_w = ctx->prev_h = 0;
        ctx->cur_x = ctx->cur_y = ctx->cur_w = ctx->cur_h = 0;
        if (out_changed) *out_changed = 1;
        return 0;
    }

    ctx->has_image = 1;
    ctx->cur_x = min_x;
    ctx->cur_y = min_y;
    ctx->cur_w = max_x - min_x;
    ctx->cur_h = max_y - min_y;
    ctx->prev_x = ctx->cur_x;
    ctx->prev_y = ctx->cur_y;
    ctx->prev_w = ctx->cur_w;
    ctx->prev_h = ctx->cur_h;

    if (out_changed) *out_changed = 1;
    if (out_x) *out_x = ctx->cur_x;
    if (out_y) *out_y = ctx->cur_y;
    if (out_w) *out_w = ctx->cur_w;
    if (out_h) *out_h = ctx->cur_h;
    return 1;
}

NUVIO_API int nuvio_ass_copy_dirty_rgba(void* handle, unsigned char* dst, int dst_capacity) {
    NuvioAssContext* ctx = (NuvioAssContext*)handle;
    if (!ctx || !ctx->has_image || !dst || ctx->cur_w <= 0 || ctx->cur_h <= 0) return 0;

    int needed = ctx->cur_w * ctx->cur_h * 4;
    if (needed <= 0 || needed > dst_capacity) return 0;

    size_t row_bytes = (size_t)ctx->cur_w * 4u;
    for (int row = 0; row < ctx->cur_h; row++) {
        const uint8_t* src = ctx->rgba + (((size_t)(ctx->cur_y + row) * (size_t)ctx->width + (size_t)ctx->cur_x) * 4u);
        memcpy(dst + (size_t)row * row_bytes, src, row_bytes);
    }
    return needed;
}

#ifdef __cplusplus
}
#endif
