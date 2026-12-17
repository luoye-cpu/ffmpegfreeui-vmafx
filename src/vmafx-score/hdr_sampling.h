#pragma once

#include <math.h>

namespace {

#if defined(__CUDACC__)
#define VMAFX_HDR_INLINE __device__ __forceinline__
#else
#define VMAFX_HDR_INLINE inline
#endif

VMAFX_HDR_INLINE float clampf(float v, float lo, float hi)
{
    return v < lo ? lo : (v > hi ? hi : v);
}

VMAFX_HDR_INLINE int clampi(int v, int lo, int hi)
{
    return v < lo ? lo : (v > hi ? hi : v);
}

VMAFX_HDR_INLINE float sample_plane(const unsigned short *p, int w, int h,
                                    int stride_bytes, float luma_x, float luma_y)
{
    const int stride = stride_bytes / 2;

    // luma_x/y are source-luma coordinates. BT.2020 4:2:0 is horizontally
    // co-sited and vertically centred: chroma x = luma x / 2, chroma y =
    // (luma y + 0.5) / 2 - 0.5. Do not use the destination coordinate here,
    // otherwise 4K -> 1080 (and any other scale) samples the wrong chroma.
    // Clamp the continuous position before deriving interpolation weights;
    // clamping only the integer indices blends in the adjacent edge sample.
    const float cx = clampf(luma_x * 0.5f, 0.0f, (float)(w - 1));
    const float cy = clampf((luma_y + 0.5f) * 0.5f - 0.5f, 0.0f, (float)(h - 1));

    int x0 = (int)floorf(cx);
    int y0 = (int)floorf(cy);
    const float fx = cx - (float)x0;
    const float fy = cy - (float)y0;

    x0 = clampi(x0, 0, w - 1);
    y0 = clampi(y0, 0, h - 1);
    const int x1 = clampi(x0 + 1, 0, w - 1);
    const int y1 = clampi(y0 + 1, 0, h - 1);

    const float a = (float)(p[y0 * stride + x0]);
    const float b = (float)(p[y0 * stride + x1]);
    const float c = (float)(p[y1 * stride + x0]);
    const float d = (float)(p[y1 * stride + x1]);

    return (1.0f - fy) * ((1.0f - fx) * a + fx * b) +
           fy * ((1.0f - fx) * c + fx * d);
}

VMAFX_HDR_INLINE float sample_luma(const unsigned short *p, int w, int h,
                                   int stride_bytes, float x, float y)
{
    const int stride = stride_bytes / 2;
    // Centre-aligned scaling extends past the image at its borders. Replicate
    // the edge before calculating the bilinear interpolation weights.
    x = clampf(x, 0.0f, (float)(w - 1));
    y = clampf(y, 0.0f, (float)(h - 1));
    int x0 = (int)floorf(x);
    int y0 = (int)floorf(y);
    const float fx = x - (float)x0;
    const float fy = y - (float)y0;

    x0 = clampi(x0, 0, w - 1);
    y0 = clampi(y0, 0, h - 1);
    const int x1 = clampi(x0 + 1, 0, w - 1);
    const int y1 = clampi(y0 + 1, 0, h - 1);

    const float a = (float)(p[y0 * stride + x0]);
    const float b = (float)(p[y0 * stride + x1]);
    const float c = (float)(p[y1 * stride + x0]);
    const float d = (float)(p[y1 * stride + x1]);

    return (1.0f - fy) * ((1.0f - fx) * a + fx * b) +
           fy * ((1.0f - fx) * c + fx * d);
}

#undef VMAFX_HDR_INLINE

} // namespace
