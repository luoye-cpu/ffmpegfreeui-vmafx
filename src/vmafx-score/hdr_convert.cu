// CUDA HDR10 -> ICtCp conversion for the zero-copy scorer path.
//
// The host path uses zimg (see core/src/picture_convert.c).  This kernel
// reproduces its PQ/BT.2020 -> ICtCp math closely enough that the resulting
// VMAF score matches the host path, while keeping both decoded frames on the
// GPU.  It accepts a source and destination size so the model's display-target
// scaling (for example 4K -> 1080 or a small clip -> 1080) also stays on the
// device; the scaler is a centre-aligned bilinear filter.
//
// Chroma is upsampled with the left-sited bilinear filter zimg uses, converted
// at full resolution, then downsampled with zimg's 3-tap [1/4, 1/2, 1/4]
// resampler phase.  The 3-tap phase was derived from zimg's resize filter
// (shift = -0.5 for a 2:1 chroma reduction); it is not a generic box filter.

// NVRTC has no host headers; unsigned short is the 16-bit sample type.

namespace {

__device__ __forceinline__ float clampf(float v, float lo, float hi)
{
    return v < lo ? lo : (v > hi ? hi : v);
}

__device__ __forceinline__ int clampi(int v, int lo, int hi)
{
    return v < lo ? lo : (v > hi ? hi : v);
}

// SMPTE ST 2084 EOTF: non-linear PQ signal -> cd/m^2.
__device__ __forceinline__ float pq_eotf(float e)
{
    const float m1 = 2610.0f / 16384.0f;
    const float m2 = 2523.0f / 4096.0f * 128.0f;
    const float c1 = 3424.0f / 4096.0f;
    const float c2 = 2413.0f / 4096.0f * 32.0f;
    const float c3 = 2392.0f / 4096.0f * 32.0f;

    e = fmaxf(e, 0.0f);
    const float p = powf(e, 1.0f / m2);
    const float num = p - c1;
    const float den = c2 - c3 * p;
    if (num <= 0.0f || den <= 0.0f)
        return 0.0f;
    return powf(num / den, 1.0f / m1) * 10000.0f;
}

// Inverse ST 2084: cd/m^2 -> non-linear PQ signal.  Negative linear values
// stay negative (the sign is carried through), matching zimg.
__device__ __forceinline__ float pq_inv(float y)
{
    const float m1 = 2610.0f / 16384.0f;
    const float m2 = 2523.0f / 4096.0f * 128.0f;
    const float c1 = 3424.0f / 4096.0f;
    const float c2 = 2413.0f / 4096.0f * 32.0f;
    const float c3 = 2392.0f / 4096.0f * 32.0f;

    const float sign = y < 0.0f ? -1.0f : 1.0f;
    const float a = fabsf(y);
    const float p = powf(a / 10000.0f, m1);
    return sign * powf((c1 + c2 * p) / (1.0f + c3 * p), m2);
}

// BT.2020 non-constant-luminance YUV -> ICtCp.  Inputs are normalized
// (limited-range 10-bit code values already expanded to [0,1]).
__device__ __forceinline__ void yuv2020_to_ictcp(float y, float u, float v,
                                                 float &ictcp_i, float &ictcp_ct,
                                                 float &ictcp_cp)
{
    const float kr = 0.2627f;
    const float kb = 0.0593f;
    const float kg = 1.0f - kr - kb;

    const float r = y + 2.0f * (1.0f - kr) * v;
    const float b = y + 2.0f * (1.0f - kb) * u;
    const float g = y - (2.0f * kb * (1.0f - kb) / kg) * u -
                    (2.0f * kr * (1.0f - kr) / kg) * v;

    const float lr = pq_eotf(r);
    const float lg = pq_eotf(g);
    const float lb = pq_eotf(b);

    // BT.2100 RGB -> LMS, then PQ, then LMS' -> ICtCp.
    const float l = (1688.0f * lr + 2146.0f * lg + 262.0f * lb) / 4096.0f;
    const float m = (683.0f * lr + 2951.0f * lg + 462.0f * lb) / 4096.0f;
    const float s = (99.0f * lr + 309.0f * lg + 3688.0f * lb) / 4096.0f;

    const float lp = pq_inv(l);
    const float mp = pq_inv(m);
    const float sp = pq_inv(s);

    ictcp_i = (2048.0f * lp + 2048.0f * mp) / 4096.0f;
    ictcp_ct = (6610.0f * lp - 13613.0f * mp + 7003.0f * sp) / 4096.0f;
    ictcp_cp = (17933.0f * lp - 17390.0f * mp - 543.0f * sp) / 4096.0f;
}

__device__ __forceinline__ float sample_plane(const unsigned short *p, int w, int h,
                                              int stride_bytes, float luma_x, float luma_y)
{
    const int stride = stride_bytes / 2;

    // luma_x/y are source-luma coordinates.  BT.2020 4:2:0 is horizontally
    // co-sited and vertically centred: chroma x = luma x / 2, chroma y =
    // (luma y + 0.5) / 2 - 0.5.  Do not use the destination coordinate here,
    // otherwise 4K -> 1080 (and any other scale) samples the wrong chroma.
    const float cx = luma_x * 0.5f;
    const float cy = (luma_y + 0.5f) * 0.5f - 0.5f;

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

__device__ __forceinline__ float sample_luma(const unsigned short *p, int w, int h,
                                             int stride_bytes, float x, float y)
{
    const int stride = stride_bytes / 2;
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

__device__ __forceinline__ unsigned short enc_luma(float v)
{
    const float code = 4096.0f + 56064.0f * v;
    return (unsigned short)(unsigned int)((clampf(code, 0.0f, 65535.0f) + 0.5f));
}

__device__ __forceinline__ unsigned short enc_chroma(float v)
{
    const float code = 4096.0f + 57344.0f * (v + 0.5f);
    return (unsigned short)(unsigned int)((clampf(code, 0.0f, 65535.0f) + 0.5f));
}

__device__ __forceinline__ float decode_luma(unsigned short code)
{
    return ((float)(code) - 64.0f) / 876.0f;
}

__device__ __forceinline__ float decode_chroma(float code)
{
    return (code - 512.0f) / 896.0f;
}

} // namespace

// One thread per destination luma pixel: 10-bit limited BT.2020/PQ YUV ->
// 16-bit limited ICtCp, with a centre-aligned bilinear scale from (sw, sh) to
// (dw, dh).  Writes I into the destination luma plane and Ct/Cp into 4:4:4
// scratch planes; the chroma kernel reduces those to 4:2:0.
extern "C" __global__ void vmafx_hdr10_to_ictcp_444(
    const unsigned short *__restrict__ src_y, const unsigned short *__restrict__ src_u,
    const unsigned short *__restrict__ src_v, int src_y_stride, int src_u_stride,
    int src_v_stride, int sw, int sh, int dw, int dh, unsigned short *__restrict__ dst_y,
    unsigned short *__restrict__ scratch_ct, unsigned short *__restrict__ scratch_cp,
    int dst_y_stride, int scratch_stride)
{
    const int x = blockIdx.x * blockDim.x + threadIdx.x;
    const int y = blockIdx.y * blockDim.y + threadIdx.y;
    if (x >= dw || y >= dh)
        return;

    const float sx = ((float)x + 0.5f) * (float)sw / (float)dw - 0.5f;
    const float sy = ((float)y + 0.5f) * (float)sh / (float)dh - 0.5f;
    const float yy = ((float)(sample_luma(src_y, sw, sh, src_y_stride, sx, sy)) - 64.0f) / 876.0f;
    const float uu = decode_chroma(sample_plane(src_u, (sw + 1) / 2, (sh + 1) / 2,
                                                src_u_stride, sx, sy));
    const float vv = decode_chroma(sample_plane(src_v, (sw + 1) / 2, (sh + 1) / 2,
                                                src_v_stride, sx, sy));

    float i, ct, cp;
    yuv2020_to_ictcp(yy, uu, vv, i, ct, cp);

    dst_y[y * (dst_y_stride / 2) + x] = enc_luma(i);
    scratch_ct[y * (scratch_stride / 2) + x] = enc_chroma(ct);
    scratch_cp[y * (scratch_stride / 2) + x] = enc_chroma(cp);
}

// One thread per 4:2:0 chroma sample: zimg's 2:1 bilinear chroma reduction.
// The phase is [-1, 0, +1] around 2*i with weights [1/4, 1/2, 1/4], including
// zimg's mirrored edge handling.
extern "C" __global__ void vmafx_hdr10_ictcp_chroma_420(
    const unsigned short *__restrict__ scratch_ct, const unsigned short *__restrict__ scratch_cp,
    int scratch_stride, int w, int h, unsigned short *__restrict__ dst_u,
    unsigned short *__restrict__ dst_v, int dst_u_stride, int dst_v_stride)
{
    const int cw = (w + 1) / 2;
    const int ch = (h + 1) / 2;
    const int x = blockIdx.x * blockDim.x + threadIdx.x;
    const int y = blockIdx.y * blockDim.y + threadIdx.y;
    if (x >= cw || y >= ch)
        return;

    const float k[3] = {0.25f, 0.5f, 0.25f};
    float sum_ct = 0.0f;
    float sum_cp = 0.0f;

    for (int dy = 0; dy < 3; ++dy) {
        int sy = 2 * y - 1 + dy;
        if (sy < 0) sy = -sy;
        else if (sy >= h) sy = 2 * h - sy;
        sy = clampi(sy, 0, h - 1);

        for (int dx = 0; dx < 3; ++dx) {
            int sx = 2 * x - 1 + dx;
            if (sx < 0) sx = -sx;
            else if (sx >= w) sx = 2 * w - sx;
            sx = clampi(sx, 0, w - 1);

            const float weight = k[dy] * k[dx];
            sum_ct += weight * (float)(scratch_ct[sy * (scratch_stride / 2) + sx]);
            sum_cp += weight * (float)(scratch_cp[sy * (scratch_stride / 2) + sx]);
        }
    }

    dst_u[y * (dst_u_stride / 2) + x] = (unsigned short)(unsigned int)((clampf(sum_ct, 0.0f, 65535.0f) + 0.5f));
    dst_v[y * (dst_v_stride / 2) + x] = (unsigned short)(unsigned int)((clampf(sum_cp, 0.0f, 65535.0f) + 0.5f));
}
