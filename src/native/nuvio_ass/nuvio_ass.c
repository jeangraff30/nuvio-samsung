#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>
#include <ass/ass.h>
#if defined(__ARM_NEON) || defined(__ARM_NEON__)
#include <arm_neon.h>
#define NUVIO_HAVE_NEON 1
#endif

#if defined(__GNUC__) || defined(__clang__)
#define NUVIO_API __attribute__((visibility("default")))
#else
#define NUVIO_API
#endif

#ifdef __cplusplus
extern "C" {
#endif

#define NUVIO_MAX_BANDS 2
#define NUVIO_MAX_HEIGHT 1080

typedef struct {
    int x;
    int y;
    int w;
    int h;
} NuvioRect;

typedef struct {
    ASS_Library* library;
    ASS_Renderer* renderer;
    ASS_Track* track;
    int max_width;
    int max_height;
    int width;
    int height;
    int storage_width;
    int storage_height;
    uint8_t* rgba;        /* Pre-allocated (or lazy) max_width * max_height * 4 premultiplied RGBA framebuffer */
    int lazy_rgba;
    int has_image;
    int force_redraw;
    int prev_band_count;
    NuvioRect prev_rects[NUVIO_MAX_BANDS];
    int cur_band_count;
    NuvioRect cur_rects[NUVIO_MAX_BANDS];
    int live_read_order;
    int is_live_track;
    int last_ass_us;
    int last_blend_us;
    char default_font_path[512];
} NuvioAssContext;

static inline long long nuvio_mono_us(void) {
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return (long long)ts.tv_sec * 1000000LL + (long long)(ts.tv_nsec / 1000L);
}

static int ensure_rgba_buffer(NuvioAssContext* ctx) {
    if (!ctx) return 0;
    if (ctx->rgba) return 1;
    ctx->rgba = (uint8_t*)calloc((size_t)ctx->max_width * (size_t)ctx->max_height, 4u);
    return ctx->rgba != NULL;
}

/* TrueType / OpenType / TTC magic bytes (prevents non-font firmware files from polluting libass) */
static int is_valid_font_bytes(const unsigned char* data, int size) {
    if (!data || size < 4) return 0;
    return (data[0] == 0x00 && data[1] == 0x01 && data[2] == 0x00 && data[3] == 0x00) ||
           memcmp(data, "OTTO", 4) == 0 ||
           memcmp(data, "true", 4) == 0 ||
           memcmp(data, "typ1", 4) == 0 ||
           memcmp(data, "ttcf", 4) == 0;
}

static void nuvio_ass_msg_cb(int level, const char* fmt, va_list va, void* data) {
    (void)level;
    (void)fmt;
    (void)va;
    (void)data;
}

/* Exact (a * b + 127) / 255 for all 0..255 with zero integer division (ARMv7 fast path) */
static inline uint32_t mul255(uint32_t a, uint32_t b) {
    uint32_t t = a * b + 128u;
    return (t + (t >> 8)) >> 8;
}

#ifdef NUVIO_HAVE_NEON
/* Bit-exact vectorized (a * b + 127) / 255 for 8 lanes in [0..255] with zero overflow */
static inline uint16x8_t vmul255_u16(uint16x8_t a, uint16x8_t b) {
    uint16x8_t t = vaddq_u16(vmulq_u16(a, b), vdupq_n_u16(128));
    return vshrq_n_u16(vaddq_u16(t, vshrq_n_u16(t, 8)), 8);
}
#endif

static void clear_rect(uint8_t* rgba, int stride_px, int x, int y, int w, int h) {
    if (!rgba || w <= 0 || h <= 0) return;
    size_t row_bytes = (size_t)w * 4u;
    for (int row = 0; row < h; row++) {
        uint8_t* dst = rgba + (((size_t)(y + row) * (size_t)stride_px + (size_t)x) * 4u);
        memset(dst, 0, row_bytes);
    }
}

static void clear_prev_rects(NuvioAssContext* ctx) {
    for (int i = 0; i < ctx->prev_band_count && i < NUVIO_MAX_BANDS; i++) {
        NuvioRect r = ctx->prev_rects[i];
        if (r.w > 0 && r.h > 0) {
            clear_rect(ctx->rgba, ctx->width, r.x, r.y, r.w, r.h);
        }
        ctx->prev_rects[i].x = ctx->prev_rects[i].y = ctx->prev_rects[i].w = ctx->prev_rects[i].h = 0;
    }
    ctx->prev_band_count = 0;
}

static void reset_cur_rects(NuvioAssContext* ctx) {
    for (int i = 0; i < NUVIO_MAX_BANDS; i++) {
        ctx->cur_rects[i].x = ctx->cur_rects[i].y = ctx->cur_rects[i].w = ctx->cur_rects[i].h = 0;
    }
    ctx->cur_band_count = 0;
    ctx->has_image = 0;
}

/*
 * Fast Porter-Duff Source-Over directly in PREMULTIPLIED RGBA8888 (zero divisions per pixel,
 * 4-pixel SWAR skip for empty runs and opaque-interior fast path for dense \p1 vector typesetting).
 * Output is ready for DALi ImageView(PreMultipliedAlpha = true) with zero C# post-processing.
 */
static void blend_ass_image_premul(NuvioAssContext* ctx, const ASS_Image* img) {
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
    if (sa == 0u) return;

    if (sa == 255u) {
        /* Fast path for fully opaque layers (90%+ of \p1 vector drawings & solid text interiors) */
        const uint8_t b_sr = (uint8_t)sr;
        const uint8_t b_sg = (uint8_t)sg;
        const uint8_t b_sb = (uint8_t)sb;
        const uint32_t packed_opaque = sr | (sg << 8) | (sb << 16) | 0xFF000000u;
#ifdef NUVIO_HAVE_NEON
        const uint32x4_t v_packed4 = vdupq_n_u32(packed_opaque);
        const uint16x8_t v_sr16 = vdupq_n_u16((uint16_t)sr);
        const uint16x8_t v_sg16 = vdupq_n_u16((uint16_t)sg);
        const uint16x8_t v_sb16 = vdupq_n_u16((uint16_t)sb);
        const uint16x8_t v_255 = vdupq_n_u16(255);
#endif

        for (int row = 0; row < h; row++) {
            const uint8_t* src_row = img->bitmap + (size_t)(src_y + row) * (size_t)img->stride + (size_t)src_x;
            uint8_t* dst_row = ctx->rgba + (((size_t)(dst_y + row) * (size_t)ctx->width + (size_t)dst_x) * 4u);
            int col = 0;

#ifdef NUVIO_HAVE_NEON
            for (; col + 8 <= w; col += 8) {
                uint64_t k8;
                memcpy(&k8, src_row + col, 8);
                if (k8 == 0ull) continue;

                uint8_t* px8 = dst_row + (size_t)col * 4u;
                if (k8 == 0xFFFFFFFFFFFFFFFFull) {
                    /* Solid 8-pixel interior run: two 128-bit NEON stores, zero reads/math */
                    uint32_t* d32 = (uint32_t*)px8;
                    vst1q_u32(d32, v_packed4);
                    vst1q_u32(d32 + 4, v_packed4);
                    continue;
                }

                uint8x8_t kv = vld1_u8(src_row + col);
                uint16x8_t k16 = vmovl_u8(kv);
                uint16x8_t inv16 = vsubq_u16(v_255, k16);
                uint8x8x4_t dst = vld4_u8(px8);

                uint16x8_t r = vaddq_u16(vmul255_u16(v_sr16, k16), vmul255_u16(vmovl_u8(dst.val[0]), inv16));
                uint16x8_t g = vaddq_u16(vmul255_u16(v_sg16, k16), vmul255_u16(vmovl_u8(dst.val[1]), inv16));
                uint16x8_t b = vaddq_u16(vmul255_u16(v_sb16, k16), vmul255_u16(vmovl_u8(dst.val[2]), inv16));
                uint16x8_t a = vaddq_u16(k16, vmul255_u16(vmovl_u8(dst.val[3]), inv16));

                dst.val[0] = vqmovn_u16(r);
                dst.val[1] = vqmovn_u16(g);
                dst.val[2] = vqmovn_u16(b);
                dst.val[3] = vqmovn_u16(a);
                vst4_u8(px8, dst);
            }
#endif

            for (; col + 4 <= w; col += 4) {
                uint32_t k4;
                memcpy(&k4, src_row + col, 4);
                if (k4 == 0u) continue;

                uint8_t* px4 = dst_row + (size_t)col * 4u;
                if (k4 == 0xFFFFFFFFu) {
                    /* Solid 4-pixel interior run: zero math, zero dst reads */
                    uint32_t* d32 = (uint32_t*)px4;
                    d32[0] = packed_opaque;
                    d32[1] = packed_opaque;
                    d32[2] = packed_opaque;
                    d32[3] = packed_opaque;
                    continue;
                }

                for (int sub = 0; sub < 4; sub++) {
                    uint32_t k = src_row[col + sub];
                    if (k == 0u) continue;
                    uint8_t* px = px4 + (size_t)sub * 4u;
                    if (k == 255u) {
                        px[0] = b_sr;
                        px[1] = b_sg;
                        px[2] = b_sb;
                        px[3] = 255u;
                        continue;
                    }
                    uint32_t da = px[3];
                    uint32_t pr = mul255(sr, k);
                    uint32_t pg = mul255(sg, k);
                    uint32_t pb = mul255(sb, k);
                    if (da == 0u) {
                        px[0] = (uint8_t)pr;
                        px[1] = (uint8_t)pg;
                        px[2] = (uint8_t)pb;
                        px[3] = (uint8_t)k;
                    } else {
                        uint32_t inv_a = 255u - k;
                        uint32_t r = pr + mul255(px[0], inv_a);
                        uint32_t g = pg + mul255(px[1], inv_a);
                        uint32_t b = pb + mul255(px[2], inv_a);
                        uint32_t oa = k + mul255(da, inv_a);
                        px[0] = (uint8_t)(r  > 255u ? 255u : r);
                        px[1] = (uint8_t)(g  > 255u ? 255u : g);
                        px[2] = (uint8_t)(b  > 255u ? 255u : b);
                        px[3] = (uint8_t)(oa > 255u ? 255u : oa);
                    }
                }
            }

            for (; col < w; col++) {
                uint32_t k = src_row[col];
                if (k == 0u) continue;
                uint8_t* px = dst_row + (size_t)col * 4u;
                if (k == 255u) {
                    px[0] = b_sr;
                    px[1] = b_sg;
                    px[2] = b_sb;
                    px[3] = 255u;
                    continue;
                }
                uint32_t da = px[3];
                uint32_t pr = mul255(sr, k);
                uint32_t pg = mul255(sg, k);
                uint32_t pb = mul255(sb, k);
                if (da == 0u) {
                    px[0] = (uint8_t)pr;
                    px[1] = (uint8_t)pg;
                    px[2] = (uint8_t)pb;
                    px[3] = (uint8_t)k;
                } else {
                    uint32_t inv_a = 255u - k;
                    uint32_t r = pr + mul255(px[0], inv_a);
                    uint32_t g = pg + mul255(px[1], inv_a);
                    uint32_t b = pb + mul255(px[2], inv_a);
                    uint32_t oa = k + mul255(da, inv_a);
                    px[0] = (uint8_t)(r  > 255u ? 255u : r);
                    px[1] = (uint8_t)(g  > 255u ? 255u : g);
                    px[2] = (uint8_t)(b  > 255u ? 255u : b);
                    px[3] = (uint8_t)(oa > 255u ? 255u : oa);
                }
            }
        }
        return;
    }

    /* Precompute full-coverage premultiplied RGB for semi-transparent layers (shadows, blurs, fades) */
    uint32_t full_pr = mul255(sr, sa);
    uint32_t full_pg = mul255(sg, sa);
    uint32_t full_pb = mul255(sb, sa);
    uint32_t full_inv_a = 255u - sa;
#ifdef NUVIO_HAVE_NEON
    const uint16x8_t v_sr16 = vdupq_n_u16((uint16_t)sr);
    const uint16x8_t v_sg16 = vdupq_n_u16((uint16_t)sg);
    const uint16x8_t v_sb16 = vdupq_n_u16((uint16_t)sb);
    const uint16x8_t v_sa16 = vdupq_n_u16((uint16_t)sa);
    const uint16x8_t v_255 = vdupq_n_u16(255);
#endif

    for (int row = 0; row < h; row++) {
        const uint8_t* src_row = img->bitmap + (size_t)(src_y + row) * (size_t)img->stride + (size_t)src_x;
        uint8_t* dst_row = ctx->rgba + (((size_t)(dst_y + row) * (size_t)ctx->width + (size_t)dst_x) * 4u);
        int col = 0;

#ifdef NUVIO_HAVE_NEON
        for (; col + 8 <= w; col += 8) {
            uint64_t k8;
            memcpy(&k8, src_row + col, 8);
            if (k8 == 0ull) continue;

            uint8_t* px8 = dst_row + (size_t)col * 4u;
            uint8x8_t kv = vld1_u8(src_row + col);
            uint16x8_t a16 = vmul255_u16(vmovl_u8(kv), v_sa16);
            uint16x8_t inv16 = vsubq_u16(v_255, a16);
            uint8x8x4_t dst = vld4_u8(px8);

            uint16x8_t r = vaddq_u16(vmul255_u16(v_sr16, a16), vmul255_u16(vmovl_u8(dst.val[0]), inv16));
            uint16x8_t g = vaddq_u16(vmul255_u16(v_sg16, a16), vmul255_u16(vmovl_u8(dst.val[1]), inv16));
            uint16x8_t b = vaddq_u16(vmul255_u16(v_sb16, a16), vmul255_u16(vmovl_u8(dst.val[2]), inv16));
            uint16x8_t a = vaddq_u16(a16, vmul255_u16(vmovl_u8(dst.val[3]), inv16));

            dst.val[0] = vqmovn_u16(r);
            dst.val[1] = vqmovn_u16(g);
            dst.val[2] = vqmovn_u16(b);
            dst.val[3] = vqmovn_u16(a);
            vst4_u8(px8, dst);
        }
#endif

        for (; col + 4 <= w; col += 4) {
            uint32_t k4;
            memcpy(&k4, src_row + col, 4);
            if (k4 == 0u) continue;

            uint8_t* px4 = dst_row + (size_t)col * 4u;
            for (int sub = 0; sub < 4; sub++) {
                uint32_t k = src_row[col + sub];
                if (k == 0u) continue;
                uint8_t* px = px4 + (size_t)sub * 4u;
                uint32_t da = px[3];
                if (k == 255u) {
                    if (da == 0u) {
                        px[0] = (uint8_t)full_pr;
                        px[1] = (uint8_t)full_pg;
                        px[2] = (uint8_t)full_pb;
                        px[3] = (uint8_t)sa;
                    } else {
                        uint32_t r = full_pr + mul255(px[0], full_inv_a);
                        uint32_t g = full_pg + mul255(px[1], full_inv_a);
                        uint32_t b = full_pb + mul255(px[2], full_inv_a);
                        uint32_t a = sa      + mul255(da,    full_inv_a);
                        px[0] = (uint8_t)(r > 255u ? 255u : r);
                        px[1] = (uint8_t)(g > 255u ? 255u : g);
                        px[2] = (uint8_t)(b > 255u ? 255u : b);
                        px[3] = (uint8_t)(a > 255u ? 255u : a);
                    }
                    continue;
                }
                uint32_t a = mul255(k, sa);
                if (a == 0u) continue;
                uint32_t pr = mul255(sr, a);
                uint32_t pg = mul255(sg, a);
                uint32_t pb = mul255(sb, a);
                if (da == 0u) {
                    px[0] = (uint8_t)pr;
                    px[1] = (uint8_t)pg;
                    px[2] = (uint8_t)pb;
                    px[3] = (uint8_t)a;
                } else {
                    uint32_t inv_a = 255u - a;
                    uint32_t r = pr + mul255(px[0], inv_a);
                    uint32_t g = pg + mul255(px[1], inv_a);
                    uint32_t b = pb + mul255(px[2], inv_a);
                    uint32_t oa = a + mul255(da,    inv_a);
                    px[0] = (uint8_t)(r  > 255u ? 255u : r);
                    px[1] = (uint8_t)(g  > 255u ? 255u : g);
                    px[2] = (uint8_t)(b  > 255u ? 255u : b);
                    px[3] = (uint8_t)(oa > 255u ? 255u : oa);
                }
            }
        }

        for (; col < w; col++) {
            uint32_t k = src_row[col];
            if (k == 0u) continue;

            uint8_t* px = dst_row + (size_t)col * 4u;
            uint32_t da = px[3];

            if (k == 255u) {
                if (da == 0u) {
                    px[0] = (uint8_t)full_pr;
                    px[1] = (uint8_t)full_pg;
                    px[2] = (uint8_t)full_pb;
                    px[3] = (uint8_t)sa;
                } else {
                    uint32_t r = full_pr + mul255(px[0], full_inv_a);
                    uint32_t g = full_pg + mul255(px[1], full_inv_a);
                    uint32_t b = full_pb + mul255(px[2], full_inv_a);
                    uint32_t a = sa      + mul255(da,    full_inv_a);
                    px[0] = (uint8_t)(r > 255u ? 255u : r);
                    px[1] = (uint8_t)(g > 255u ? 255u : g);
                    px[2] = (uint8_t)(b > 255u ? 255u : b);
                    px[3] = (uint8_t)(a > 255u ? 255u : a);
                }
                continue;
            }

            uint32_t a = mul255(k, sa);
            if (a == 0u) continue;

            uint32_t pr = mul255(sr, a);
            uint32_t pg = mul255(sg, a);
            uint32_t pb = mul255(sb, a);

            if (da == 0u) {
                px[0] = (uint8_t)pr;
                px[1] = (uint8_t)pg;
                px[2] = (uint8_t)pb;
                px[3] = (uint8_t)a;
            } else {
                uint32_t inv_a = 255u - a;
                uint32_t r = pr + mul255(px[0], inv_a);
                uint32_t g = pg + mul255(px[1], inv_a);
                uint32_t b = pb + mul255(px[2], inv_a);
                uint32_t oa = a + mul255(da,    inv_a);
                px[0] = (uint8_t)(r  > 255u ? 255u : r);
                px[1] = (uint8_t)(g  > 255u ? 255u : g);
                px[2] = (uint8_t)(b  > 255u ? 255u : b);
                px[3] = (uint8_t)(oa > 255u ? 255u : oa);
            }
        }
    }
}

NUVIO_API int nuvio_ass_version(void) {
    return ass_library_version();
}

NUVIO_API void* nuvio_ass_create_ex(int width, int height, int glyph_cache, int bitmap_cache_mb, int lazy_rgba) {
    if (width <= 0 || height <= 0 || width > 1920 || height > 1080) {
        width = 1920;
        height = 1080;
    }
    if (glyph_cache <= 0) glyph_cache = 4096;
    if (bitmap_cache_mb <= 0) bitmap_cache_mb = 32;

    NuvioAssContext* ctx = (NuvioAssContext*)calloc(1, sizeof(NuvioAssContext));
    if (!ctx) return NULL;

    ctx->max_width = width;
    ctx->max_height = height;
    ctx->width = width;
    ctx->height = height;
    ctx->storage_width = width;
    ctx->storage_height = height;
    ctx->lazy_rgba = lazy_rgba ? 1 : 0;
    if (!ctx->lazy_rgba) {
        ctx->rgba = (uint8_t*)calloc((size_t)width * (size_t)height, 4u);
        if (!ctx->rgba) {
            free(ctx);
            return NULL;
        }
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

    ass_set_shaper(ctx->renderer, ASS_SHAPING_COMPLEX);
    /* ASS_HINTING_NONE (mpv/libass standard): avoids grid-fitting distortion on thin
     * perspective-tilted typesetting fonts AND unlocks 256pt outline cache reuse across scales */
    ass_set_hinting(ctx->renderer, ASS_HINTING_NONE);
    ass_set_frame_size(ctx->renderer, width, height);
    ass_set_storage_size(ctx->renderer, width, height);
    ass_set_cache_limits(ctx->renderer, glyph_cache, bitmap_cache_mb);
    /* No fontconfig dependency: use bundled fonts added via nuvio_ass_add_font */
    ass_set_fonts(ctx->renderer, NULL, "sans-serif", ASS_FONTPROVIDER_NONE, NULL, 0);
    return ctx;
}

NUVIO_API void* nuvio_ass_create(int width, int height) {
    return nuvio_ass_create_ex(width, height, 4096, 32, 0);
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

/* Dynamically switches active canvas (e.g. 1920x1080 <-> 1280x720) with zero heap reallocation */
NUVIO_API int nuvio_ass_set_frame_size(void* handle, int width, int height) {
    NuvioAssContext* ctx = (NuvioAssContext*)handle;
    if (!ctx || !ctx->renderer) return 0;
    if (width <= 0 || height <= 0 || width > ctx->max_width || height > ctx->max_height) {
        return 0;
    }
    if (ctx->width == width && ctx->height == height) {
        return 1;
    }

    clear_prev_rects(ctx);
    reset_cur_rects(ctx);
    if (ctx->rgba) {
        memset(ctx->rgba, 0, (size_t)ctx->max_width * (size_t)ctx->max_height * 4u);
    }
    ctx->width = width;
    ctx->height = height;
    ctx->force_redraw = 1;
    ass_set_frame_size(ctx->renderer, width, height);
    ass_set_storage_size(ctx->renderer, ctx->storage_width, ctx->storage_height);
    return 1;
}

/* Sets decoded video resolution so libass scales borders/blur/positioning accurately for non-16:9 videos */
NUVIO_API void nuvio_ass_set_storage_size(void* handle, int video_w, int video_h) {
    NuvioAssContext* ctx = (NuvioAssContext*)handle;
    if (!ctx || !ctx->renderer) return;
    if (video_w < 2 || video_h < 2) {
        video_w = ctx->max_width;
        video_h = ctx->max_height;
    }
    if (ctx->storage_width == video_w && ctx->storage_height == video_h) return;
    ctx->storage_width = video_w;
    ctx->storage_height = video_h;
    ass_set_storage_size(ctx->renderer, video_w, video_h);
    ctx->force_redraw = 1;
}

NUVIO_API void nuvio_ass_set_default_font(void* handle, const char* font_path) {
    NuvioAssContext* ctx = (NuvioAssContext*)handle;
    if (!ctx || !ctx->renderer || !font_path || font_path[0] == '\0') return;
    size_t len = strlen(font_path);
    if (len >= sizeof(ctx->default_font_path)) len = sizeof(ctx->default_font_path) - 1;
    memcpy(ctx->default_font_path, font_path, len);
    ctx->default_font_path[len] = '\0';
    ass_set_fonts(ctx->renderer, ctx->default_font_path, "sans-serif", ASS_FONTPROVIDER_NONE, NULL, 0);
    ctx->force_redraw = 1;
}

/* Registers a font in memory without rebuilding fontselect on every call; call nuvio_ass_commit_fonts() after batch */
NUVIO_API int nuvio_ass_add_font(void* handle, const char* name, const unsigned char* data, int data_size) {
    NuvioAssContext* ctx = (NuvioAssContext*)handle;
    if (!ctx || !ctx->library || !name || !data || data_size <= 0) return 0;
    if (!is_valid_font_bytes(data, data_size)) return 0;
    ass_add_font(ctx->library, name, (const char*)data, data_size);
    ctx->force_redraw = 1;
    return 1;
}

NUVIO_API void nuvio_ass_commit_fonts(void* handle) {
    NuvioAssContext* ctx = (NuvioAssContext*)handle;
    if (!ctx || !ctx->renderer) return;
    const char* def = ctx->default_font_path[0] != '\0' ? ctx->default_font_path : NULL;
    ass_set_fonts(ctx->renderer, def, "sans-serif", ASS_FONTPROVIDER_NONE, NULL, 0);
    ctx->force_redraw = 1;
}

NUVIO_API void nuvio_ass_clear_track(void* handle) {
    NuvioAssContext* ctx = (NuvioAssContext*)handle;
    if (!ctx) return;
    if (ctx->track) {
        ass_free_track(ctx->track);
        ctx->track = NULL;
    }
    clear_prev_rects(ctx);
    reset_cur_rects(ctx);
    if (ctx->lazy_rgba && ctx->rgba) {
        free(ctx->rgba);
        ctx->rgba = NULL;
    }
    ctx->force_redraw = 0;
    ctx->live_read_order = 0;
    ctx->is_live_track = 0;
    ctx->last_ass_us = 0;
    ctx->last_blend_us = 0;
}

/*
 * Fast O(n_events) scan of ASS event timing boundaries around time_ms (< 0.02 ms):
 * - out_max_active_end_ms: contiguous end of active event chain (merges <=50ms frame-by-frame chains so
 *                          42ms motion-tracked typesetting never triggers false drops/blanks!)
 * - out_min_active_end_ms: earliest end among currently active events (-1 if none)
 * - out_next_start_ms:     earliest start strictly after time_ms (-1 if none) -> lookahead target
 * - out_active_count:      number of currently active events
 */
NUVIO_API void nuvio_ass_get_timing_window(
    void* handle,
    long long time_ms,
    long long* out_max_active_end_ms,
    long long* out_min_active_end_ms,
    long long* out_next_start_ms,
    int* out_active_count)
{
    long long max_end = -1;
    long long min_end = -1;
    long long next_start = -1;
    int active = 0;

    NuvioAssContext* ctx = (NuvioAssContext*)handle;
    if (ctx && ctx->track && ctx->track->events && ctx->track->n_events > 0) {
        int n = ctx->track->n_events;
        const ASS_Event* events = ctx->track->events;
        for (int i = 0; i < n; i++) {
            long long start = events[i].Start;
            long long dur = events[i].Duration;
            if (dur <= 0) continue;
            long long end = start + dur;
            if (start <= time_ms && time_ms < end) {
                active++;
                if (max_end < 0 || end > max_end) max_end = end;
                if (min_end < 0 || end < min_end) min_end = end;
            } else if (start > time_ms) {
                if (next_start < 0 || start < next_start) next_start = start;
            }
        }

        /* Merge contiguous/frame-by-frame chains (gap <= 50ms) so 42ms tracked typesetting
         * reports the end of the continuous block rather than expiring every single video frame. */
        if (active > 0 && max_end > 0) {
            long long limit = time_ms + 30000LL;
            for (int pass = 0; pass < 4 && max_end < limit; pass++) {
                int grew = 0;
                for (int i = 0; i < n; i++) {
                    long long start = events[i].Start;
                    long long dur = events[i].Duration;
                    if (dur <= 0) continue;
                    long long end = start + dur;
                    if (start <= max_end + 50LL && end > max_end) {
                        max_end = end > limit ? limit : end;
                        grew = 1;
                    }
                }
                if (!grew) break;
            }
        }
    }

    if (out_max_active_end_ms) *out_max_active_end_ms = max_end;
    if (out_min_active_end_ms) *out_min_active_end_ms = min_end;
    if (out_next_start_ms)     *out_next_start_ms = next_start;
    if (out_active_count)      *out_active_count = active;
}

NUVIO_API void nuvio_ass_get_last_render_us(void* handle, int* out_ass_us, int* out_blend_us) {
    NuvioAssContext* ctx = (NuvioAssContext*)handle;
    if (out_ass_us)   *out_ass_us   = ctx ? ctx->last_ass_us   : 0;
    if (out_blend_us) *out_blend_us = ctx ? ctx->last_blend_us : 0;
}

NUVIO_API int nuvio_ass_load_full_script(void* handle, const char* data, int data_size) {
    NuvioAssContext* ctx = (NuvioAssContext*)handle;
    if (!ctx || !ctx->library || !data || data_size <= 0) return 0;

    nuvio_ass_clear_track(ctx);
    ctx->track = ass_read_memory(ctx->library, (char*)data, (size_t)data_size, NULL);
    ctx->is_live_track = 0;
    ctx->force_redraw = 1;
    return ctx->track != NULL ? 1 : 0;
}

NUVIO_API int nuvio_ass_load_header(void* handle, const char* codec_private, int data_size) {
    NuvioAssContext* ctx = (NuvioAssContext*)handle;
    if (!ctx || !ctx->library || !codec_private || data_size <= 0) return 0;

    nuvio_ass_clear_track(ctx);
    ctx->track = ass_new_track(ctx->library);
    if (!ctx->track) return 0;

    ass_process_codec_private(ctx->track, (char*)codec_private, data_size);
    ctx->is_live_track = 1;
    ctx->force_redraw = 1;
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
    clear_prev_rects(ctx);
    reset_cur_rects(ctx);
    ctx->force_redraw = 1;
}

static void write_out_rects(const NuvioAssContext* ctx, int* out_band_count, int* out_rects_8) {
    if (out_band_count) *out_band_count = ctx->cur_band_count;
    if (out_rects_8) {
        for (int i = 0; i < NUVIO_MAX_BANDS; i++) {
            out_rects_8[i * 4 + 0] = (i < ctx->cur_band_count) ? ctx->cur_rects[i].x : 0;
            out_rects_8[i * 4 + 1] = (i < ctx->cur_band_count) ? ctx->cur_rects[i].y : 0;
            out_rects_8[i * 4 + 2] = (i < ctx->cur_band_count) ? ctx->cur_rects[i].w : 0;
            out_rects_8[i * 4 + 3] = (i < ctx->cur_band_count) ? ctx->cur_rects[i].h : 0;
        }
    }
}

/*
 * Renders into premultiplied RGBA and splits into up to 2 tight dirty bands (e.g. top romaji +
 * bottom PT-BR translation during anime openings) when a large vertical empty gap separates them,
 * eliminating ~80% of empty middle-screen copies and GPU texture uploads.
 */
NUVIO_API int nuvio_ass_render_bands(
    void* handle,
    long long time_ms,
    int* out_changed,
    int* out_band_count,
    int* out_rects_8)
{
    if (out_changed) *out_changed = 0;
    if (out_band_count) *out_band_count = 0;
    if (out_rects_8) memset(out_rects_8, 0, sizeof(int) * 8);

    NuvioAssContext* ctx = (NuvioAssContext*)handle;
    if (!ctx || !ctx->renderer || !ctx->track) return 0;

    /* Prune long-expired live MKV events so dense karaoke openings never accumulate unbounded dead events
     * while preserving a 10s lookback window for short backward seeks. */
    if (ctx->is_live_track && ctx->track->n_events > 1200 && time_ms > 12000) {
        long long cutoff = time_ms - 10000;
        int write_idx = 0;
        for (int i = 0; i < ctx->track->n_events; i++) {
            ASS_Event ev = ctx->track->events[i];
            if (ev.Start + ev.Duration < cutoff) {
                ass_free_event(ctx->track, i);
            } else {
                if (write_idx != i) {
                    ctx->track->events[write_idx] = ev;
                }
                write_idx++;
            }
        }
        ctx->track->n_events = write_idx;
    }

    int detect_change = 0;
    long long t0 = nuvio_mono_us();
    ASS_Image* img = ass_render_frame(ctx->renderer, ctx->track, time_ms, &detect_change);
    long long t1 = nuvio_mono_us();
    ctx->last_ass_us = (int)(t1 - t0);
    ctx->last_blend_us = 0;

    int now_has_image = (img != NULL) ? 1 : 0;
    if (!ctx->force_redraw && detect_change == 0 && now_has_image == ctx->has_image) {
        write_out_rects(ctx, out_band_count, out_rects_8);
        return ctx->has_image;
    }
    ctx->force_redraw = 0;

    /* Clear ONLY the previous 1 or 2 tight subtitle rects */
    clear_prev_rects(ctx);

    if (!img) {
        reset_cur_rects(ctx);
        if (out_changed) *out_changed = 1;
        return 0;
    }

    if (!ensure_rgba_buffer(ctx)) {
        reset_cur_rects(ctx);
        if (out_changed) *out_changed = 1;
        return 0;
    }

    long long tb0 = nuvio_mono_us();
    uint8_t row_has_ink[NUVIO_MAX_HEIGHT];
    int h_limit = ctx->height <= NUVIO_MAX_HEIGHT ? ctx->height : NUVIO_MAX_HEIGHT;
    memset(row_has_ink, 0, (size_t)h_limit);

    int min_x = ctx->width;
    int min_y = ctx->height;
    int max_x = 0;
    int max_y = 0;

    for (ASS_Image* cur = img; cur != NULL; cur = cur->next) {
        if (cur->w <= 0 || cur->h <= 0 || !cur->bitmap) continue;
        if ((255u - (cur->color & 0xFFu)) == 0u) continue;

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

        int ry1 = y1 <= h_limit ? y1 : h_limit;
        if (y0 < ry1) {
            memset(row_has_ink + y0, 1, (size_t)(ry1 - y0));
        }

        blend_ass_image_premul(ctx, cur);
    }
    ctx->last_blend_us = (int)(nuvio_mono_us() - tb0);

    if (max_x <= min_x || max_y <= min_y) {
        reset_cur_rects(ctx);
        if (out_changed) *out_changed = 1;
        return 0;
    }

    /* Find the widest vertical empty gap between min_y and max_y */
    int best_gap_start = -1;
    int best_gap_len = 0;
    int cur_gap_start = -1;
    int scan_end = max_y <= h_limit ? max_y : h_limit;

    for (int y = min_y; y < scan_end; y++) {
        if (row_has_ink[y] == 0) {
            if (cur_gap_start < 0) cur_gap_start = y;
        } else if (cur_gap_start >= 0) {
            int len = y - cur_gap_start;
            if (len > best_gap_len) {
                best_gap_len = len;
                best_gap_start = cur_gap_start;
            }
            cur_gap_start = -1;
        }
    }

    int min_split_gap = ctx->height / 9; /* >= 120px at 1080p, >= 80px at 720p */
    if (best_gap_len >= min_split_gap && best_gap_start > min_y) {
        int split_y = best_gap_start + (best_gap_len / 2);
        int b0_x0 = ctx->width, b0_y0 = ctx->height, b0_x1 = 0, b0_y1 = 0;
        int b1_x0 = ctx->width, b1_y0 = ctx->height, b1_x1 = 0, b1_y1 = 0;

        for (ASS_Image* cur = img; cur != NULL; cur = cur->next) {
            if (cur->w <= 0 || cur->h <= 0 || !cur->bitmap) continue;
            if ((255u - (cur->color & 0xFFu)) == 0u) continue;

            int x0 = cur->dst_x < 0 ? 0 : cur->dst_x;
            int y0 = cur->dst_y < 0 ? 0 : cur->dst_y;
            int x1 = cur->dst_x + cur->w;
            int y1 = cur->dst_y + cur->h;
            if (x1 > ctx->width)  x1 = ctx->width;
            if (y1 > ctx->height) y1 = ctx->height;
            if (x1 <= x0 || y1 <= y0) continue;

            if (y1 <= split_y) {
                if (x0 < b0_x0) b0_x0 = x0;
                if (y0 < b0_y0) b0_y0 = y0;
                if (x1 > b0_x1) b0_x1 = x1;
                if (y1 > b0_y1) b0_y1 = y1;
            } else {
                if (x0 < b1_x0) b1_x0 = x0;
                if (y0 < b1_y0) b1_y0 = y0;
                if (x1 > b1_x1) b1_x1 = x1;
                if (y1 > b1_y1) b1_y1 = y1;
            }
        }

        if (b0_x1 > b0_x0 && b0_y1 > b0_y0 && b1_x1 > b1_x0 && b1_y1 > b1_y0) {
            /* 1px transparent safety pad avoids GL_CLAMP_TO_EDGE bleeding when GPU scales bands */
            if (b0_x0 > 0) b0_x0--;
            if (b0_y0 > 0) b0_y0--;
            if (b0_x1 < ctx->width)  b0_x1++;
            if (b0_y1 < ctx->height) b0_y1++;
            if (b1_x0 > 0) b1_x0--;
            if (b1_y0 > 0) b1_y0--;
            if (b1_x1 < ctx->width)  b1_x1++;
            if (b1_y1 < ctx->height) b1_y1++;

            ctx->cur_rects[0].x = b0_x0;
            ctx->cur_rects[0].y = b0_y0;
            ctx->cur_rects[0].w = b0_x1 - b0_x0;
            ctx->cur_rects[0].h = b0_y1 - b0_y0;

            ctx->cur_rects[1].x = b1_x0;
            ctx->cur_rects[1].y = b1_y0;
            ctx->cur_rects[1].w = b1_x1 - b1_x0;
            ctx->cur_rects[1].h = b1_y1 - b1_y0;

            ctx->cur_band_count = 2;
            ctx->prev_band_count = 2;
            ctx->prev_rects[0] = ctx->cur_rects[0];
            ctx->prev_rects[1] = ctx->cur_rects[1];
            ctx->has_image = 1;

            if (out_changed) *out_changed = 1;
            write_out_rects(ctx, out_band_count, out_rects_8);
            return 1;
        }
    }

    /* 1px transparent safety pad avoids GL_CLAMP_TO_EDGE bleeding when GPU scales bands */
    if (min_x > 0) min_x--;
    if (min_y > 0) min_y--;
    if (max_x < ctx->width)  max_x++;
    if (max_y < ctx->height) max_y++;

    ctx->cur_rects[0].x = min_x;
    ctx->cur_rects[0].y = min_y;
    ctx->cur_rects[0].w = max_x - min_x;
    ctx->cur_rects[0].h = max_y - min_y;
    ctx->cur_rects[1].x = ctx->cur_rects[1].y = ctx->cur_rects[1].w = ctx->cur_rects[1].h = 0;
    ctx->cur_band_count = 1;
    ctx->prev_band_count = 1;
    ctx->prev_rects[0] = ctx->cur_rects[0];
    ctx->has_image = 1;

    if (out_changed) *out_changed = 1;
    write_out_rects(ctx, out_band_count, out_rects_8);
    return 1;
}

NUVIO_API int nuvio_ass_copy_band_rgba(void* handle, int band_index, unsigned char* dst, int dst_capacity) {
    NuvioAssContext* ctx = (NuvioAssContext*)handle;
    if (!ctx || !ctx->has_image || !dst) return 0;
    if (band_index < 0 || band_index >= ctx->cur_band_count || band_index >= NUVIO_MAX_BANDS) return 0;

    NuvioRect r = ctx->cur_rects[band_index];
    if (r.w <= 0 || r.h <= 0) return 0;

    int needed = r.w * r.h * 4;
    if (needed <= 0 || needed > dst_capacity) return 0;

    size_t row_bytes = (size_t)r.w * 4u;
    for (int row = 0; row < r.h; row++) {
        const uint8_t* src = ctx->rgba + (((size_t)(r.y + row) * (size_t)ctx->width + (size_t)r.x) * 4u);
        memcpy(dst + (size_t)row * row_bytes, src, row_bytes);
    }
    return needed;
}

/* Legacy single-rect wrappers retained for backwards ABI compatibility */
NUVIO_API int nuvio_ass_render(
    void* handle,
    long long time_ms,
    int* out_changed,
    int* out_x,
    int* out_y,
    int* out_w,
    int* out_h)
{
    int band_count = 0;
    int rects[8] = { 0 };
    int has = nuvio_ass_render_bands(handle, time_ms, out_changed, &band_count, rects);
    if (!has || band_count <= 0) {
        if (out_x) *out_x = 0;
        if (out_y) *out_y = 0;
        if (out_w) *out_w = 0;
        if (out_h) *out_h = 0;
        return 0;
    }

    int x0 = rects[0], y0 = rects[1], x1 = rects[0] + rects[2], y1 = rects[1] + rects[3];
    if (band_count > 1 && rects[6] > 0 && rects[7] > 0) {
        if (rects[4] < x0) x0 = rects[4];
        if (rects[5] < y0) y0 = rects[5];
        if (rects[4] + rects[6] > x1) x1 = rects[4] + rects[6];
        if (rects[5] + rects[7] > y1) y1 = rects[5] + rects[7];
    }
    if (out_x) *out_x = x0;
    if (out_y) *out_y = y0;
    if (out_w) *out_w = x1 - x0;
    if (out_h) *out_h = y1 - y0;
    return 1;
}

NUVIO_API int nuvio_ass_copy_dirty_rgba(void* handle, unsigned char* dst, int dst_capacity) {
    return nuvio_ass_copy_band_rgba(handle, 0, dst, dst_capacity);
}

#ifdef __cplusplus
}
#endif
