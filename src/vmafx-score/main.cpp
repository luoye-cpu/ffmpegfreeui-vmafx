// vmafx-score.exe - media-mode VMAFx scorer for the FFmpegFreeUI plugin.
//
// This program intentionally links libvmaf directly instead of wrapping the
// upstream vmaf.exe CLI:
//   * the CLI needs seekable input and hangs on Windows named pipes;
//   * the CLI's --model path= parser cannot express C:\... safely;
//   * HDR needs explicit input colorimetry, which the CLI only exposes through
//     a large option surface.
//
// Media mode reads two inputs through ffmpeg stdout pipes and feeds planar
// yuv420p / yuv420p10le frames straight into libvmaf. Raw mode is kept for
// regression tests and for the future host "serve" path.

#define NOMINMAX
#include <windows.h>
#include <stdlib.h>

#include <libvmaf/libvmaf.h>
#include <libvmaf/model.h>
#include <libvmaf/picture.h>
#ifdef VMAFX_ENABLE_CUDA
#include <libvmaf/libvmaf_cuda.h>
#endif
#ifdef VMAFX_ENABLE_SYCL
#include <libvmaf/libvmaf_sycl.h>
#endif
#ifdef VMAFX_ENABLE_HIP
#include <libvmaf/libvmaf_hip.h>
#endif
#include <vmafx/vmafx.h>
#include <vmafx/device.h>
#if defined(VMAFX_ZEROCOPY_CUDA)
#include <vmafx/frame.h>
#include <vmafx/context.h>
#include <vmafx/model.h>
#include <vmafx/score.h>
#endif
#ifdef VMAFX_ZEROCOPY_CUDA
extern "C" {
#include <libavformat/avformat.h>
#include <libavcodec/avcodec.h>
#include <libavutil/hwcontext.h>
#include <libavutil/hwcontext_cuda.h>
#include <libavutil/pixdesc.h>
#include <libavutil/error.h>
}
#endif

#include <algorithm>
#include <cerrno>
#include <chrono>
#include <deque>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <iomanip>
#include <iostream>
#include <sstream>
#include <stdexcept>
#include <string>
#include <vector>

namespace fs = std::filesystem;

static const char *kVersion = "0.2.0";

#if defined(VMAFX_ENABLE_SYCL)
static const char *kGpuBackend = "sycl";
#elif defined(VMAFX_ENABLE_HIP)
static const char *kGpuBackend = "hip";
#elif defined(VMAFX_ENABLE_CUDA)
static const char *kGpuBackend = "cuda";
#else
static const char *kGpuBackend = "cpu";
#endif

static uint32_t kBackendId()
{
#if defined(VMAFX_ENABLE_SYCL)
    return VMAFX_BACKEND_SYCL;
#elif defined(VMAFX_ENABLE_HIP)
    return VMAFX_BACKEND_HIP;
#elif defined(VMAFX_ENABLE_CUDA)
    return VMAFX_BACKEND_CUDA;
#else
    return VMAFX_BACKEND_CPU;
#endif
}

// ---------------------------------------------------------------------------
// UTF-8 / wide helpers
// ---------------------------------------------------------------------------

static std::string to_utf8(const std::wstring &w)
{
    if (w.empty()) return {};
    int n = WideCharToMultiByte(CP_UTF8, 0, w.data(), (int)w.size(), nullptr, 0, nullptr, nullptr);
    if (n <= 0) throw std::runtime_error("WideCharToMultiByte failed");
    std::string s((size_t)n, '\0');
    WideCharToMultiByte(CP_UTF8, 0, w.data(), (int)w.size(), s.data(), n, nullptr, nullptr);
    return s;
}

static std::wstring from_utf8(const std::string &s)
{
    if (s.empty()) return {};
    int n = MultiByteToWideChar(CP_UTF8, 0, s.data(), (int)s.size(), nullptr, 0);
    if (n <= 0) throw std::runtime_error("MultiByteToWideChar failed");
    std::wstring w((size_t)n, L'\0');
    MultiByteToWideChar(CP_UTF8, 0, s.data(), (int)s.size(), w.data(), n);
    return w;
}

static std::wstring quote_arg(const std::wstring &s)
{
    std::wstring out = L"\"";
    for (wchar_t c : s) {
        if (c == L'"') out += L'\\';
        out += c;
    }
    out += L"\"";
    return out;
}

static std::wstring dir_of(const std::wstring &path)
{
    fs::path p(path);
    return p.parent_path().wstring();
}

// ---------------------------------------------------------------------------
// Small process wrapper
// ---------------------------------------------------------------------------

struct ChildProcess {
    HANDLE process = nullptr;
    HANDLE read_pipe = nullptr;
    std::string stderr_text;
    DWORD exit_code = 0;
    bool finished = false;
};

static ChildProcess start_process(const std::wstring &command, const wchar_t *tag)
{
    (void)tag;
    ChildProcess cp;

    SECURITY_ATTRIBUTES sa{};
    sa.nLength = sizeof(sa);
    sa.bInheritHandle = TRUE;

    HANDLE stdout_read = nullptr, stdout_write = nullptr;
    if (!CreatePipe(&stdout_read, &stdout_write, &sa, 0))
        throw std::runtime_error("CreatePipe failed");
    SetHandleInformation(stdout_read, HANDLE_FLAG_INHERIT, 0);

    HANDLE err_null = CreateFileW(L"NUL", GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE,
                                  &sa, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (err_null == INVALID_HANDLE_VALUE) {
        DWORD e = GetLastError();
        CloseHandle(stdout_read);
        CloseHandle(stdout_write);
        throw std::runtime_error("cannot open NUL for stderr (GetLastError=" +
                                 std::to_string(e) + ")");
    }

    STARTUPINFOW si{};
    si.cb = sizeof(si);
    si.dwFlags = STARTF_USESTDHANDLES;
    si.hStdOutput = stdout_write;
    si.hStdError = err_null;
    si.hStdInput = nullptr;

    PROCESS_INFORMATION pi{};
    std::vector<wchar_t> cmd(command.begin(), command.end());
    cmd.push_back(0);
    BOOL ok = CreateProcessW(nullptr, cmd.data(), nullptr, nullptr, TRUE,
                             CREATE_NO_WINDOW, nullptr, nullptr, &si, &pi);
    CloseHandle(stdout_write);
    CloseHandle(err_null);
    if (!ok) {
        CloseHandle(stdout_read);
        throw std::runtime_error("CreateProcessW failed: " + to_utf8(command));
    }
    CloseHandle(pi.hThread);
    cp.process = pi.hProcess;
    cp.read_pipe = stdout_read;
    return cp;
}

static bool read_exact(HANDLE h, void *buf, size_t size)
{
    uint8_t *p = (uint8_t *)buf;
    size_t got = 0;
    while (got < size) {
        DWORD n = 0;
        BOOL ok = ReadFile(h, p + got, (DWORD)(size - got), &n, nullptr);
        if (!ok || n == 0) return false;
        got += n;
    }
    return true;
}

static std::string read_all(HANDLE h)
{
    std::string out;
    char buf[65536];
    for (;;) {
        DWORD n = 0;
        if (!ReadFile(h, buf, sizeof(buf), &n, nullptr) || n == 0) break;
        out.append(buf, n);
    }
    return out;
}

static void finish_process(ChildProcess &cp, bool wait = true)
{
    if (!cp.process) return;
    if (wait) {
        DWORD wr = WaitForSingleObject(cp.process, 120000);
        if (wr == WAIT_TIMEOUT) {
            TerminateProcess(cp.process, 124);
            WaitForSingleObject(cp.process, 5000);
        }
        GetExitCodeProcess(cp.process, &cp.exit_code);
    }
    if (cp.read_pipe) {
        CloseHandle(cp.read_pipe);
        cp.read_pipe = nullptr;
    }
    CloseHandle(cp.process);
    cp.process = nullptr;
    cp.finished = true;
}

static std::string run_capture(const std::wstring &command, DWORD &exit_code)
{
    ChildProcess cp = start_process(command, L"probe");
    std::string out = read_all(cp.read_pipe);
    finish_process(cp);
    exit_code = cp.exit_code;
    if (exit_code != 0)
        throw std::runtime_error("ffprobe failed (" + std::to_string(exit_code) + "): " + cp.stderr_text);
    return out;
}

// ---------------------------------------------------------------------------
// ffprobe metadata
// ---------------------------------------------------------------------------

struct VideoInfo {
    int width = 0;
    int height = 0;
    double fps = 0.0;
    std::string pix_fmt;
    int bitdepth = 8;
    std::string color_range;
    std::string color_primaries;
    std::string color_transfer;
    std::string color_space;
    long long nb_frames = 0;
};

static double parse_rate(const std::string &s)
{
    auto slash = s.find('/');
    if (slash == std::string::npos) {
        try { return std::stod(s); } catch (...) { return 0.0; }
    }
    try {
        double a = std::stod(s.substr(0, slash));
        double b = std::stod(s.substr(slash + 1));
        return b != 0.0 ? a / b : 0.0;
    } catch (...) {
        return 0.0;
    }
}

static VideoInfo probe_video(const std::wstring &ffprobe, const std::wstring &path)
{
    std::wstring cmd = quote_arg(ffprobe) +
        L" -v error -select_streams v:0 -show_entries "
        L"stream=width,height,pix_fmt,avg_frame_rate,r_frame_rate,nb_frames,"
        L"color_range,color_primaries,color_transfer,color_space "
        L"-of default=noprint_wrappers=1 " + quote_arg(path);
    DWORD code = 0;
    std::string out = run_capture(cmd, code);

    VideoInfo vi;
    std::istringstream is(out);
    std::string line;
    while (std::getline(is, line)) {
        if (!line.empty() && line.back() == '\r') line.pop_back();
        auto eq = line.find('=');
        if (eq == std::string::npos) continue;
        std::string k = line.substr(0, eq);
        std::string v = line.substr(eq + 1);
        if (k == "width") vi.width = std::stoi(v);
        else if (k == "height") vi.height = std::stoi(v);
        else if (k == "pix_fmt") vi.pix_fmt = v;
        else if (k == "avg_frame_rate") vi.fps = parse_rate(v);
        else if (k == "r_frame_rate" && vi.fps <= 0.0) vi.fps = parse_rate(v);
        else if (k == "nb_frames") { try { vi.nb_frames = std::stoll(v); } catch (...) {} }
        else if (k == "color_range") vi.color_range = v;
        else if (k == "color_primaries") vi.color_primaries = v;
        else if (k == "color_transfer") vi.color_transfer = v;
        else if (k == "color_space") vi.color_space = v;
    }
    if (vi.pix_fmt.find("10") != std::string::npos) vi.bitdepth = 10;
    else if (vi.pix_fmt.find("12") != std::string::npos) vi.bitdepth = 12;
    else vi.bitdepth = 8;
    if (vi.width <= 0 || vi.height <= 0)
        throw std::runtime_error("ffprobe returned no video dimensions");
    return vi;
}

// ---------------------------------------------------------------------------
// Frame sources
// ---------------------------------------------------------------------------

struct FrameSource {
    int width = 0;
    int height = 0;
    int bitdepth = 8;
    virtual ~FrameSource() = default;
    virtual bool read(std::vector<uint8_t> &frame) = 0;
    virtual void close() {}
    size_t frame_size() const
    {
        size_t samples = (size_t)width * height;
        // 4:2:0 chroma is ceil(w/2) x ceil(h/2); odd frame sizes are legal on
        // the pipe path and must not under-read the rawvideo stream.
        samples += 2 * ((size_t)((width + 1) / 2) * (size_t)((height + 1) / 2));
        return samples * (bitdepth > 8 ? 2 : 1);
    }
};

struct RawSource : FrameSource {
    std::ifstream file;
    RawSource(const std::wstring &path, int w, int h, int bpc)
    {
        width = w; height = h; bitdepth = bpc;
        file.open(fs::path(path), std::ios::binary);
        if (!file) throw std::runtime_error("cannot open raw input");
    }
    bool read(std::vector<uint8_t> &frame) override
    {
        frame.resize(frame_size());
        file.read((char *)frame.data(), (std::streamsize)frame.size());
        return file.gcount() == (std::streamsize)frame.size();
    }
};

struct PipeSource : FrameSource {
    ChildProcess cp;
    std::wstring cmd;
    PipeSource(const std::wstring &command, int w, int h, int bpc)
    {
        width = w; height = h; bitdepth = bpc;
        cmd = command;
        cp = start_process(command, L"ffmpeg");
    }
    bool read(std::vector<uint8_t> &frame) override
    {
        frame.resize(frame_size());
        return read_exact(cp.read_pipe, frame.data(), frame.size());
    }
    void close() override
    {
        if (!cp.finished) {
            finish_process(cp);
            if (cp.exit_code != 0 && !cp.stderr_text.empty())
                std::cerr << "ffmpeg exited " << cp.exit_code << ": " << cp.stderr_text << "\n";
        }
    }
};

static std::wstring build_ffmpeg_command(const std::wstring &ffmpeg, const std::wstring &input,
                                         int out_w, int out_h, const std::wstring &pix_fmt,
                                         const std::wstring &trim_start, const std::wstring &trim_dur,
                                         bool do_scale)
{
    std::wstring cmd = quote_arg(ffmpeg) + L" -hide_banner -loglevel error -nostdin";
    if (!trim_start.empty() && trim_start != L"0") cmd += L" -ss " + trim_start;
    if (!trim_dur.empty() && trim_dur != L"0") cmd += L" -t " + trim_dur;
    cmd += L" -i " + quote_arg(input);
    cmd += L" -map 0:v:0 -an -sn -dn -vf ";
    std::wstring filter = L"setpts=PTS-STARTPTS";
    if (do_scale) {
        filter += L",scale=" + std::to_wstring(out_w) + L":" + std::to_wstring(out_h) +
                  L":flags=bicubic";
    }
    filter += L",format=" + pix_fmt;
    cmd += quote_arg(filter);
    cmd += L" -f rawvideo -pix_fmt " + pix_fmt + L" pipe:1";
    return cmd;
}

// ---------------------------------------------------------------------------
// Model helpers
// ---------------------------------------------------------------------------

static std::string read_text_file(const std::wstring &path)
{
    std::ifstream f(fs::path(path), std::ios::binary);
    if (!f) throw std::runtime_error("cannot read model file");
    std::ostringstream ss;
    ss << f.rdbuf();
    return ss.str();
}

static bool model_is_hdr(const std::string &json)
{
    return json.find("\"conversion_target\"") != std::string::npos;
}

// `resolution.display` of the model's conversion_target, or 0 when the model
// has no display target. HDR-VMAF v1.1.8 pins 1080 or 2160; the conversion
// policy scales the input to that short side before feature extraction.
static int model_display_resolution(const std::string &json)
{
    const size_t target = json.find("\"conversion_target\"");
    if (target == std::string::npos) return 0;
    const size_t resolution = json.find("\"resolution\"", target);
    if (resolution == std::string::npos) return 0;
    const size_t display = json.find("\"display\"", resolution);
    if (display == std::string::npos) return 0;
    const size_t colon = json.find(':', display);
    if (colon == std::string::npos) return 0;
    size_t p = colon + 1;
    while (p < json.size() && (json[p] == ' ' || json[p] == '\t' || json[p] == '\r' || json[p] == '\n'))
        ++p;
    int value = 0;
    while (p < json.size() && json[p] >= '0' && json[p] <= '9') {
        value = value * 10 + (json[p] - '0');
        ++p;
    }
    return value;
}

// `bit_depth` of the model's conversion_target, or 0 when it does not pin one.
// This is the depth of the pictures the model's features read, not the depth of
// the caller's input; HDR-VMAF v1.1.8 pins 16.
static int model_target_bit_depth(const std::string &json)
{
    const size_t target = json.find("\"conversion_target\"");
    if (target == std::string::npos) return 0;
    const size_t depth = json.find("\"bit_depth\"", target);
    if (depth == std::string::npos) return 0;
    const size_t colon = json.find(':', depth);
    if (colon == std::string::npos) return 0;
    size_t p = colon + 1;
    while (p < json.size() && (json[p] == ' ' || json[p] == '\t' || json[p] == '\r' || json[p] == '\n'))
        ++p;
    int value = 0;
    while (p < json.size() && json[p] >= '0' && json[p] <= '9') {
        value = value * 10 + (json[p] - '0');
        ++p;
    }
    return value;
}

// The size vmaf_conversion_policy_scale() scales `w`x`h` to for
// `display_resolution`: the short side becomes the display resolution, the long
// side keeps the aspect ratio rounded to the nearest even pixel. A source
// already at the display size is kept exactly, including its odd dimensions.
static void hdr_target_size(int w, int h, int display_resolution, int &tw, int &th)
{
    tw = w;
    th = h;
    if (display_resolution <= 0 || w <= 0 || h <= 0)
        return;

    const bool portrait = h > w;
    const int short_side = portrait ? w : h;
    const int long_side = portrait ? h : w;
    if (short_side == display_resolution)
        return;

    const uint64_t scaled = ((uint64_t)long_side * (unsigned)display_resolution + (unsigned)short_side) /
                            (2ULL * (unsigned)short_side) * 2ULL;
    if (scaled > 4ULL * (unsigned)display_resolution)
        throw std::runtime_error("scaling " + std::to_string(w) + "x" + std::to_string(h) +
                                 " to a display resolution of " + std::to_string(display_resolution) +
                                 " would exceed the 4:1 aspect limit");
    tw = portrait ? display_resolution : (int)scaled;
    th = portrait ? (int)scaled : display_resolution;
}

static std::string json_escape(const std::string &s)
{
    std::string o;
    for (unsigned char c : s) {
        switch (c) {
        case '"': o += "\\\""; break;
        case '\\': o += "\\\\"; break;
        case '\n': o += "\\n"; break;
        case '\r': o += "\\r"; break;
        case '\t': o += "\\t"; break;
        default:
            if (c < 0x20) { char b[8]; snprintf(b, sizeof(b), "\\u%04x", c); o += b; }
            else o += (char)c;
        }
    }
    return o;
}

// ---------------------------------------------------------------------------
// Color mapping
// ---------------------------------------------------------------------------

static VmafColorRange map_range(const std::string &s)
{
    if (s == "full" || s == "pc" || s == "jpeg") return VMAF_COLOR_RANGE_FULL;
    if (s == "limited" || s == "tv" || s == "mpeg") return VMAF_COLOR_RANGE_LIMITED;
    return VMAF_COLOR_RANGE_UNKNOWN;
}

static VmafColorPrimaries map_primaries(const std::string &s)
{
    if (s == "bt709") return VMAF_COLOR_PRIMARIES_BT709;
    if (s == "bt2020") return VMAF_COLOR_PRIMARIES_BT2020;
    if (s == "smpte432" || s == "display-p3") return VMAF_COLOR_PRIMARIES_SMPTE432;
    return VMAF_COLOR_PRIMARIES_UNKNOWN;
}

static VmafColorTransferCharacteristic map_trc(const std::string &s)
{
    if (s == "bt709") return VMAF_COLOR_TRC_BT709;
    if (s == "smpte2084" || s == "pq") return VMAF_COLOR_TRC_SMPTE2084;
    if (s == "arib-std-b67" || s == "hlg") return VMAF_COLOR_TRC_HLG;
    if (s == "iec61966-2-1" || s == "srgb") return VMAF_COLOR_TRC_SRGB;
    if (s == "linear") return VMAF_COLOR_TRC_LINEAR;
    return VMAF_COLOR_TRC_UNKNOWN;
}

static VmafColorMatrixCoefficients map_matrix(const std::string &s)
{
    if (s == "bt709") return VMAF_COLOR_MATRIX_BT709;
    if (s == "bt2020nc" || s == "bt2020ncl") return VMAF_COLOR_MATRIX_BT2020_NCL;
    if (s == "ictcp") return VMAF_COLOR_MATRIX_ICTCP;
    if (s == "smpte170m" || s == "bt601") return VMAF_COLOR_MATRIX_BT601;
    if (s == "bt2020c" || s == "bt2020cl") return VMAF_COLOR_MATRIX_BT2020_CL;
    return VMAF_COLOR_MATRIX_UNKNOWN;
}

static bool color_complete(const VmafColor &c)
{
    return c.range != VMAF_COLOR_RANGE_UNKNOWN &&
           c.primaries != VMAF_COLOR_PRIMARIES_UNKNOWN &&
           c.trc != VMAF_COLOR_TRC_UNKNOWN &&
           c.matrix != VMAF_COLOR_MATRIX_UNKNOWN;
}

// ---------------------------------------------------------------------------
// Scoring
// ---------------------------------------------------------------------------

struct ScoreOptions {
    std::wstring ref, dist, model, json, ffmpeg, ffprobe;
    bool raw = false;
    int width = 0, height = 0;
    int bitdepth = 0;
    std::string pix_fmt;
    unsigned threads = 0;
    unsigned subsample = 0;
    bool gpu_off = false;
    bool decode_cuda = false;
    std::string backend;
    int device = -1;
    std::wstring cuda_device = L"0";
    int scale_w = 0, scale_h = 0;
    std::wstring trim_start, trim_dur;
    std::string color_range_ref, color_primaries_ref, color_trc_ref, color_matrix_ref;
    std::string color_range_dist, color_primaries_dist, color_trc_dist, color_matrix_dist;
};

static void copy_picture(VmafPicture &pic, const std::vector<uint8_t> &buf)
{
    size_t off = 0;
    const int bytes_per_sample = pic.bpc > 8 ? 2 : 1;
    for (int p = 0; p < 3; ++p) {
        const size_t row_bytes = (size_t)pic.w[p] * bytes_per_sample;
        uint8_t *dst = (uint8_t *)pic.data[p];
        for (unsigned y = 0; y < pic.h[p]; ++y) {
            memcpy(dst + (size_t)y * pic.stride[p], buf.data() + off, row_bytes);
            off += row_bytes;
        }
    }
}

#ifdef VMAFX_ZEROCOPY_CUDA

// ---------------------------------------------------------------------------
// Zero-copy CUDA path
//
// The normal CUDA path asks ffmpeg for raw CPU frames, then uploads them into
// preallocated VMAF pictures. This path keeps decoded frames on the GPU:
// libavcodec writes AV_PIX_FMT_CUDA frames, and VMAFx imports those device
// pointers directly through vmafx_context_import_frame(). VMAFX_IMPORT_ALLOW_COPY
// is deliberately not set, so a layout that cannot be bound is an error, never
// a silent host copy.
// ---------------------------------------------------------------------------

struct ZeroCopyUnavailable : std::runtime_error {
    explicit ZeroCopyUnavailable(const std::string &why) : std::runtime_error(why) {}
};

static std::string av_error_text(int ret)
{
    char buf[AV_ERROR_MAX_STRING_SIZE]{};
    if (av_strerror(ret, buf, sizeof(buf)) < 0) return std::to_string(ret);
    return buf;
}

static void throw_vmafx(VmafxStatus st, VmafxError *err, const std::string &what)
{
    std::string msg = what + " (status " + std::to_string((int)st) + ")";
    if (err) {
        const char *detail = vmafx_error_message(err);
        if (detail && *detail) msg += ": " + std::string(detail);
        vmafx_error_free(err);
    }
    throw std::runtime_error(msg);
}

static void throw_zero(VmafxStatus st, VmafxError *err, const std::string &what)
{
    std::string msg = what + " (status " + std::to_string((int)st) + ")";
    if (err) {
        const char *detail = vmafx_error_message(err);
        if (detail && *detail) msg += ": " + std::string(detail);
        vmafx_error_free(err);
    }
    throw ZeroCopyUnavailable(msg);
}

static uint32_t vmafx_range(const std::string &s)
{
    if (s == "full" || s == "pc" || s == "jpeg") return VMAFX_COLOR_RANGE_FULL;
    if (s == "limited" || s == "tv" || s == "mpeg") return VMAFX_COLOR_RANGE_LIMITED;
    return VMAFX_COLOR_RANGE_UNKNOWN;
}

static uint32_t vmafx_primaries(const std::string &s)
{
    if (s == "bt709") return VMAFX_COLOR_PRIMARIES_BT709;
    if (s == "bt2020") return VMAFX_COLOR_PRIMARIES_BT2020;
    if (s == "smpte432" || s == "display-p3") return VMAFX_COLOR_PRIMARIES_SMPTE432;
    return VMAFX_COLOR_PRIMARIES_UNKNOWN;
}

static uint32_t vmafx_trc(const std::string &s)
{
    if (s == "bt709") return VMAFX_COLOR_TRC_BT709;
    if (s == "smpte2084" || s == "pq") return VMAFX_COLOR_TRC_SMPTE2084;
    if (s == "arib-std-b67" || s == "hlg") return VMAFX_COLOR_TRC_HLG;
    if (s == "iec61966-2-1" || s == "srgb") return VMAFX_COLOR_TRC_SRGB;
    if (s == "linear") return VMAFX_COLOR_TRC_LINEAR;
    return VMAFX_COLOR_TRC_UNKNOWN;
}

static uint32_t vmafx_matrix(const std::string &s)
{
    if (s == "bt709") return VMAFX_COLOR_MATRIX_BT709;
    if (s == "bt2020nc" || s == "bt2020ncl") return VMAFX_COLOR_MATRIX_BT2020_NCL;
    if (s == "ictcp") return VMAFX_COLOR_MATRIX_ICTCP;
    if (s == "smpte170m" || s == "bt601") return VMAFX_COLOR_MATRIX_BT601;
    if (s == "bt2020c" || s == "bt2020cl") return VMAFX_COLOR_MATRIX_BT2020_CL;
    return VMAFX_COLOR_MATRIX_UNKNOWN;
}

static VmafxColor make_vmafx_color(const VideoInfo &vi,
                                   const std::string &range_override,
                                   const std::string &primaries_override,
                                   const std::string &trc_override,
                                   const std::string &matrix_override)
{
    VmafxColor c{};
    c.range = vmafx_range(range_override.empty() ? vi.color_range : range_override);
    c.primaries = vmafx_primaries(primaries_override.empty() ? vi.color_primaries : primaries_override);
    c.trc = vmafx_trc(trc_override.empty() ? vi.color_transfer : trc_override);
    c.matrix = vmafx_matrix(matrix_override.empty() ? vi.color_space : matrix_override);
    return c;
}

static bool vmafx_color_complete(const VmafxColor &c)
{
    return c.range != VMAFX_COLOR_RANGE_UNKNOWN &&
           c.primaries != VMAFX_COLOR_PRIMARIES_UNKNOWN &&
           c.trc != VMAFX_COLOR_TRC_UNKNOWN &&
           c.matrix != VMAFX_COLOR_MATRIX_UNKNOWN;
}

static enum AVPixelFormat cuda_get_format(AVCodecContext *, const enum AVPixelFormat *fmt)
{
    for (const enum AVPixelFormat *p = fmt; *p != AV_PIX_FMT_NONE; ++p)
        if (*p == AV_PIX_FMT_CUDA) return *p;
    return AV_PIX_FMT_NONE;
}

class CudaDecoder {
public:
    CudaDecoder() = default;
    ~CudaDecoder() { close(); }
    CudaDecoder(const CudaDecoder &) = delete;
    CudaDecoder &operator=(const CudaDecoder &) = delete;

    bool open(const std::wstring &path, AVBufferRef *hw, std::string &why)
    {
        std::string utf8 = to_utf8(path);
        int ret = avformat_open_input(&fmt_, utf8.c_str(), nullptr, nullptr);
        if (ret < 0) {
            why = "cannot open " + utf8 + ": " + av_error_text(ret);
            return false;
        }
        ret = avformat_find_stream_info(fmt_, nullptr);
        if (ret < 0) {
            why = "cannot read stream info: " + av_error_text(ret);
            return false;
        }
        const AVCodec *codec = nullptr;
        stream_ = av_find_best_stream(fmt_, AVMEDIA_TYPE_VIDEO, -1, -1, &codec, 0);
        if (stream_ < 0 || !codec) {
            why = "no video stream";
            return false;
        }
        dec_ = avcodec_alloc_context3(codec);
        if (!dec_) {
            why = "avcodec_alloc_context3 failed";
            return false;
        }
        ret = avcodec_parameters_to_context(dec_, fmt_->streams[stream_]->codecpar);
        if (ret < 0) {
            why = "avcodec_parameters_to_context failed: " + av_error_text(ret);
            return false;
        }
        dec_->hw_device_ctx = av_buffer_ref(hw);
        if (!dec_->hw_device_ctx) {
            why = "av_buffer_ref(hw_device_ctx) failed";
            return false;
        }
        dec_->get_format = cuda_get_format;
        dec_->thread_count = 0;
        ret = avcodec_open2(dec_, codec, nullptr);
        if (ret < 0) {
            why = "avcodec_open2 failed: " + av_error_text(ret);
            return false;
        }
        pkt_ = av_packet_alloc();
        if (!pkt_) {
            why = "cannot allocate packet";
            return false;
        }
        return true;
    }

    AVFrame *next(std::string &why)
    {
        if (!dec_) return nullptr;
        AVFrame *out = av_frame_alloc();
        if (!out) {
            why = "av_frame_alloc failed";
            return nullptr;
        }
        for (;;) {
            int ret = avcodec_receive_frame(dec_, out);
            if (ret == 0) return out;
            if (ret == AVERROR_EOF) {
                av_frame_free(&out);
                return nullptr;
            }
            if (ret != AVERROR(EAGAIN)) {
                why = "avcodec_receive_frame failed: " + av_error_text(ret);
                av_frame_free(&out);
                return nullptr;
            }
            if (eof_) {
                av_frame_free(&out);
                return nullptr;
            }

            for (;;) {
                ret = av_read_frame(fmt_, pkt_);
                if (ret == AVERROR_EOF) {
                    eof_ = true;
                    ret = avcodec_send_packet(dec_, nullptr);
                    if (ret < 0 && ret != AVERROR(EAGAIN)) {
                        why = "avcodec_send_packet(flush) failed: " + av_error_text(ret);
                        av_frame_free(&out);
                        return nullptr;
                    }
                    break;
                }
                if (ret < 0) {
                    why = "av_read_frame failed: " + av_error_text(ret);
                    av_frame_free(&out);
                    return nullptr;
                }
                if (pkt_->stream_index != stream_) {
                    av_packet_unref(pkt_);
                    continue;
                }
                ret = avcodec_send_packet(dec_, pkt_);
                av_packet_unref(pkt_);
                if (ret < 0 && ret != AVERROR(EAGAIN)) {
                    why = "avcodec_send_packet failed: " + av_error_text(ret);
                    av_frame_free(&out);
                    return nullptr;
                }
                break;
            }
        }
    }

    void close()
    {
        av_packet_free(&pkt_);
        avcodec_free_context(&dec_);
        avformat_close_input(&fmt_);
        stream_ = -1;
        eof_ = false;
    }

private:
    AVFormatContext *fmt_ = nullptr;
    AVCodecContext *dec_ = nullptr;
    AVPacket *pkt_ = nullptr;
    int stream_ = -1;
    bool eof_ = false;
};

static void sync_cuda_decode(CUcontext cuda_ctx)
{
    CUcontext previous = nullptr;
    CUresult r = cuCtxPushCurrent(cuda_ctx);
    if (r != CUDA_SUCCESS)
        throw std::runtime_error("cuCtxPushCurrent failed: " + std::to_string((int)r));
    r = cuCtxSynchronize();
    CUresult pop = cuCtxPopCurrent(&previous);
    if (r != CUDA_SUCCESS)
        throw std::runtime_error("cuCtxSynchronize failed: " + std::to_string((int)r));
    if (pop != CUDA_SUCCESS)
        throw std::runtime_error("cuCtxPopCurrent failed: " + std::to_string((int)pop));
}

struct PendingPair {
    AVFrame *ref = nullptr;
    AVFrame *dist = nullptr;
};

static void finish_pending(PendingPair &pair)
{
    av_frame_free(&pair.ref);
    av_frame_free(&pair.dist);
}

static void validate_cuda_frame(AVFrame *f, int out_w, int out_h)
{
    if (!f || f->format != AV_PIX_FMT_CUDA)
        throw ZeroCopyUnavailable("decoder did not produce AV_PIX_FMT_CUDA frames");
    if (!f->hw_frames_ctx)
        throw ZeroCopyUnavailable("CUDA frame has no hw_frames_ctx");
    auto *fc = reinterpret_cast<AVHWFramesContext *>(f->hw_frames_ctx->data);
    if (!fc)
        throw ZeroCopyUnavailable("CUDA frame has an invalid hw_frames_ctx");
    if (fc->sw_format != AV_PIX_FMT_NV12 && fc->sw_format != AV_PIX_FMT_P010)
        throw ZeroCopyUnavailable("unsupported CUDA surface format: " +
                                  std::string(av_get_pix_fmt_name(fc->sw_format) ?: "?"));
    if (f->width != out_w || f->height != out_h)
        throw ZeroCopyUnavailable("decoded frame is " + std::to_string(f->width) + "x" +
                                  std::to_string(f->height) + ", expected " +
                                  std::to_string(out_w) + "x" + std::to_string(out_h));
    if (!f->data[0] || !f->data[1])
        throw ZeroCopyUnavailable("CUDA frame has no luma/chroma plane");
}

static VmafxFrame *import_device_frame(VmafxContext *ctx, VmafxDevice *dev, AVFrame *f,
                                       const char *input, std::string &why){
    auto *fc = reinterpret_cast<AVHWFramesContext *>(f->hw_frames_ctx->data);
    const bool ten_bit = fc->sw_format == AV_PIX_FMT_P010;

    VmafxFrameImport fi = VMAFX_FRAME_IMPORT_INIT;
    fi.memory = VMAFX_MEMORY_DEVICE_POINTER;
    fi.pix_fmt = ten_bit ? VMAFX_PIXEL_FORMAT_P010 : VMAFX_PIXEL_FORMAT_NV12;
    fi.bpc = ten_bit ? 10 : 8;
    fi.w = (uint32_t)f->width;
    fi.h = (uint32_t)f->height;
    fi.n_planes = 2;
    fi.plane[0].handle = (uintptr_t)f->data[0];
    fi.plane[0].pitch = (uint64_t)f->linesize[0];
    fi.plane[1].handle = (uintptr_t)f->data[1];
    fi.plane[1].pitch = (uint64_t)f->linesize[1];
    fi.flags = 0; // zero copy only; never VMAFX_IMPORT_ALLOW_COPY

    fi.release = nullptr;
    fi.user = nullptr;

    VmafxFrame *vf = nullptr;
    VmafxError *err = nullptr;
    VmafxStatus st = vmafx_context_import_frame(ctx, dev, &fi, input, &vf, &err);
    if (st != VMAFX_OK) {
        why = "vmafx_context_import_frame(" + std::string(input) + ") failed";
        if (err) {
            const char *detail = vmafx_error_message(err);
            if (detail && *detail) why += ": " + std::string(detail);
            vmafx_error_free(err);
        }
        av_frame_free(&f);
        return nullptr;
    }
    return vf;
}

struct ZeroCopySession {
    AVBufferRef *hw = nullptr;
    AVCUDADeviceContext *cu = nullptr;
    CudaDecoder ref;
    CudaDecoder dist;
    VmafxDevice *dev = nullptr;
    VmafxContext *ctx = nullptr;
    VmafxModel *model = nullptr;
    std::string device_name;

    ~ZeroCopySession() { cleanup(); }

    void cleanup()
    {
        if (ctx) {
            VmafxError *err = nullptr;
            vmafx_context_destroy(ctx, &err);
            if (err) vmafx_error_free(err);
            ctx = nullptr;
        }
        vmafx_model_unref(model);
        model = nullptr;
        vmafx_device_unref(dev);
        dev = nullptr;
        ref.close();
        dist.close();
        av_buffer_unref(&hw);
        hw = nullptr;
        cu = nullptr;
    }

    void open_inputs(const ScoreOptions &opt)
    {
        std::string device = to_utf8(opt.cuda_device);
        int ret = av_hwdevice_ctx_create(&hw, AV_HWDEVICE_TYPE_CUDA,
                                         device.empty() ? nullptr : device.c_str(), nullptr, 0);
        if (ret < 0)
            throw ZeroCopyUnavailable("av_hwdevice_ctx_create(CUDA) failed: " + av_error_text(ret));
        auto *dc = reinterpret_cast<AVHWDeviceContext *>(hw->data);
        cu = reinterpret_cast<AVCUDADeviceContext *>(dc->hwctx);
        if (!cu)
            throw ZeroCopyUnavailable("CUDA device context has no hwctx");

        std::string why;
        if (!ref.open(opt.ref, hw, why))
            throw ZeroCopyUnavailable("reference: " + why);
        if (!dist.open(opt.dist, hw, why))
            throw ZeroCopyUnavailable("distorted: " + why);
    }

    void configure(const ScoreOptions &opt, bool hdr_model,
                   const VmafxColor &ref_color, const VmafxColor &dist_color)
    {
        if (!cu || !cu->cuda_ctx)
            throw ZeroCopyUnavailable("CUDA device context has no CUDA context after decoding");
        VmafxDeviceDesc dd = VMAFX_DEVICE_DESC_INIT;
        dd.backend = VMAFX_BACKEND_CUDA;
        dd.index = -1;
        dd.external[0] = (uintptr_t)cu->cuda_ctx;
        // FFmpeg 8 deliberately leaves AVCUDADeviceContext.stream NULL, which
        // means "the default CUstream". VMAFx cannot use the special legacy
        // handle as an external stream, so let it create a stream in the same
        // context and synchronise the decoded frame with cuCtxSynchronize().
        dd.external[1] = cu->stream ? (uintptr_t)cu->stream : (uintptr_t)0;
        VmafxError *err = nullptr;
        VmafxStatus st = vmafx_device_create(&dd, &dev, &err);
        if (st != VMAFX_OK) throw_zero(st, err, "vmafx_device_create(CUDA)");

        VmafxDeviceInfo di = VMAFX_DEVICE_INFO_INIT;
        if (vmafx_device_describe(dev, &di, &err) == VMAFX_OK && di.name)
            device_name = di.name;
        if (err) { vmafx_error_free(err); err = nullptr; }

        VmafxContextConfig cc = VMAFX_CONTEXT_CONFIG_INIT;
        cc.log_level = VMAFX_LOG_LEVEL_ERROR;
        cc.n_threads = opt.threads;
        cc.n_subsample = opt.subsample;
        st = vmafx_context_create(&cc, &ctx, &err);
        if (st != VMAFX_OK) throw_zero(st, err, "vmafx_context_create");

        st = vmafx_context_use_device(ctx, dev, &err);
        if (st != VMAFX_OK) throw_zero(st, err, "vmafx_context_use_device");

        std::string model_path = to_utf8(opt.model);
        st = vmafx_model_load_file(nullptr, model_path.c_str(), &model, &err);
        if (st != VMAFX_OK) throw_zero(st, err, "vmafx_model_load_file");

        st = vmafx_context_use_model(ctx, model, &err);
        if (st != VMAFX_OK) throw_zero(st, err, "vmafx_context_use_model");

        if (hdr_model) {
            st = vmafx_context_set_default_color(ctx, &ref_color, &dist_color, &err);
            if (st != VMAFX_OK) throw_zero(st, err, "vmafx_context_set_default_color");
        }
    }
};

static int do_score_cuda_zero(const ScoreOptions &opt)
{
    const std::wstring ffprobe = opt.ffprobe.empty() ? L"ffprobe.exe" : opt.ffprobe;

    VideoInfo ref_info = probe_video(ffprobe, opt.ref);
    VideoInfo dist_info = probe_video(ffprobe, opt.dist);
    const std::string model_json = read_text_file(opt.model);
    const bool hdr_model = model_is_hdr(model_json);

    // HDR-VMAF's conversion_target is a host-side zimg pipeline.  VMAFx
    // rejects device pictures for that target, so a zero-copy import can
    // never satisfy an HDR model.  Bail out before touching CUDA decode and
    // let the pipe path handle the host conversion.
    if (hdr_model)
        throw ZeroCopyUnavailable("HDR model needs host picture conversion; using the pipe path");

    const int out_w = opt.scale_w > 0 ? opt.scale_w : (opt.width > 0 ? opt.width : ref_info.width);
    const int out_h = opt.scale_h > 0 ? opt.scale_h : (opt.height > 0 ? opt.height : ref_info.height);
    if (out_w <= 0 || out_h <= 0) throw std::runtime_error("invalid output dimensions");

    const std::string requested_pix_fmt = opt.pix_fmt;
    std::string pix_fmt = requested_pix_fmt;
    if (pix_fmt.empty())
        pix_fmt = (hdr_model || ref_info.bitdepth > 8) ? "yuv420p10le" : "yuv420p";
    if (pix_fmt != "yuv420p" && pix_fmt != "yuv420p10le")
        throw std::runtime_error("only yuv420p and yuv420p10le are supported");
    const int bitdepth = pix_fmt == "yuv420p10le" ? 10 : 8;

    if (!opt.trim_start.empty() && opt.trim_start != L"0")
        throw ZeroCopyUnavailable("trim-start is not implemented on the zero-copy path");
    if (!opt.trim_dur.empty() && opt.trim_dur != L"0")
        throw ZeroCopyUnavailable("trim-duration is not implemented on the zero-copy path");
    if (out_w != ref_info.width || out_h != ref_info.height)
        throw ZeroCopyUnavailable("output scaling needs the pipe path");
    if (dist_info.width != out_w || dist_info.height != out_h)
        throw ZeroCopyUnavailable("reference/distorted geometry differs; pipe path scales them");
    if ((out_w & 1) || (out_h & 1))
        throw ZeroCopyUnavailable("odd frame dimensions are not supported by NV12/P010 import");
    if (ref_info.bitdepth != bitdepth || dist_info.bitdepth != bitdepth)
        throw ZeroCopyUnavailable("requested " + std::to_string(bitdepth) +
                                  "-bit output does not match decoded " +
                                  std::to_string(ref_info.bitdepth) + "-bit input");
    if (hdr_model && bitdepth < 10)
        throw ZeroCopyUnavailable("HDR model needs a 10-bit conversion; pipe path converts it");

    VmafxColor ref_color = make_vmafx_color(ref_info, opt.color_range_ref, opt.color_primaries_ref,
                                            opt.color_trc_ref, opt.color_matrix_ref);
    VmafxColor dist_color = make_vmafx_color(dist_info, opt.color_range_dist, opt.color_primaries_dist,
                                             opt.color_trc_dist, opt.color_matrix_dist);
    if (hdr_model) {
        if (!vmafx_color_complete(ref_color) || !vmafx_color_complete(dist_color))
            throw std::runtime_error(
                "HDR model needs complete colorimetry for both inputs: "
                "--color-range/--color-primaries/--color-trc/--color-matrix for ref and dist");
        if (ref_color.trc == VMAFX_COLOR_TRC_HLG || dist_color.trc == VMAFX_COLOR_TRC_HLG)
            throw std::runtime_error(
                "HLG is not supported by HDR-VMAF v1.1.8; use an SDR model and treat the score as a lower bound");
    } else if (ref_color.trc == VMAFX_COLOR_TRC_SMPTE2084 || ref_color.trc == VMAFX_COLOR_TRC_HLG) {
        std::cerr << "warning: SDR model selected for HDR input; score is not meaningful\n";
    }

    ZeroCopySession session;
    session.open_inputs(opt);

    std::string why;
    AVFrame *rf = session.ref.next(why);
    if (!rf) {
        if (!why.empty()) throw ZeroCopyUnavailable("CUDA reference decode failed: " + why);
        throw std::runtime_error("no frames decoded from reference");
    }
    AVFrame *df = session.dist.next(why);
    if (!df) {
        if (!why.empty()) throw ZeroCopyUnavailable("CUDA distorted decode failed: " + why);
        throw std::runtime_error("no frames decoded from distorted input");
    }
    validate_cuda_frame(rf, out_w, out_h);
    validate_cuda_frame(df, out_w, out_h);
    try {
        sync_cuda_decode(session.cu->cuda_ctx);
    } catch (const std::exception &e) {
        throw ZeroCopyUnavailable(std::string("cannot synchronise CUDA decode: ") + e.what());
    }

    // Decoding the first pair initialises the shared CUDA hwdevice; the
    // AVHWFramesContext / AVCUDADeviceContext handles are valid from here.
    session.configure(opt, hdr_model, ref_color, dist_color);
    uint32_t max_in_flight = vmafx_context_max_in_flight(session.ctx);
    if (max_in_flight < 1) max_in_flight = 1;
    std::deque<PendingPair> pending;

    VmafxFrame *ref_frame = import_device_frame(session.ctx, session.dev, rf, "reference", why);
    if (!ref_frame) throw ZeroCopyUnavailable(why);
    VmafxFrame *dist_frame = import_device_frame(session.ctx, session.dev, df, "distorted", why);
    if (!dist_frame) {
        vmafx_frame_unref(ref_frame);
        av_frame_free(&rf);
        av_frame_free(&df);
        throw ZeroCopyUnavailable(why);
    }

    PendingPair first_pair;
    first_pair.ref = rf;
    first_pair.dist = df;
    VmafxError *err = nullptr;
    VmafxStatus st = vmafx_submit(session.ctx, ref_frame, dist_frame, 0, &err);
    if (st != VMAFX_OK) throw_vmafx(st, err, "vmafx_submit(frame 0)");
    pending.push_back(std::move(first_pair));

    unsigned index = 1;
    auto started = std::chrono::steady_clock::now();
    while (true) {
        rf = session.ref.next(why);
        if (!rf && !why.empty())
            throw std::runtime_error("CUDA reference decode failed at frame " + std::to_string(index) + ": " + why);
        df = session.dist.next(why);
        if (!df && !why.empty())
            throw std::runtime_error("CUDA distorted decode failed at frame " + std::to_string(index) + ": " + why);
        if (!rf && !df) break;
        if (!rf || !df)
            throw std::runtime_error("reference and distorted frame counts differ at frame " +
                                     std::to_string(index));
        validate_cuda_frame(rf, out_w, out_h);
        validate_cuda_frame(df, out_w, out_h);
        sync_cuda_decode(session.cu->cuda_ctx);

        ref_frame = import_device_frame(session.ctx, session.dev, rf, "reference", why);
        if (!ref_frame) {
            av_frame_free(&rf);
            av_frame_free(&df);
            throw std::runtime_error("frame " + std::to_string(index) + ": " + why);
        }
        dist_frame = import_device_frame(session.ctx, session.dev, df, "distorted", why);
        if (!dist_frame) {
            vmafx_frame_unref(ref_frame);
            av_frame_free(&rf);
            av_frame_free(&df);
            throw std::runtime_error("frame " + std::to_string(index) + ": " + why);
        }
        PendingPair pair;
        pair.ref = rf;
        pair.dist = df;
        st = vmafx_submit(session.ctx, ref_frame, dist_frame, index, &err);
        if (st != VMAFX_OK) throw_vmafx(st, err, "vmafx_submit(frame " + std::to_string(index) + ")");
        pending.push_back(std::move(pair));
        while (pending.size() > max_in_flight) {
            finish_pending(pending.front());
            pending.pop_front();
        }

        ++index;
        if (index == 1 || index % 10 == 0) {
            double sec = std::chrono::duration<double>(std::chrono::steady_clock::now() - started).count();
            double fps = sec > 0 ? index / sec : 0.0;
            std::cout << "{\"event\":\"progress\",\"frame\":" << index
                      << ",\"fps\":" << std::fixed << std::setprecision(2) << fps << "}"
                      << std::endl;
        }
    }

    if (index == 0) throw std::runtime_error("no frames decoded");
    st = vmafx_flush(session.ctx, &err);
    if (st != VMAFX_OK) throw_vmafx(st, err, "vmafx_flush");
    while (!pending.empty()) {
        finish_pending(pending.front());
        pending.pop_front();
    }

    const unsigned step = opt.subsample > 1 ? opt.subsample : 1;
    std::vector<double> scores;
    std::vector<unsigned> score_indices;
    scores.reserve((index + step - 1) / step);
    score_indices.reserve(scores.capacity());
    for (unsigned i = 0; i < index; i += step) {
        VmafxScore score = VMAFX_SCORE_INIT;
        st = vmafx_score_frame(session.ctx, session.model, i, &score, &err);
        if (st != VMAFX_OK)
            throw_vmafx(st, err, "vmafx_score_frame(" + std::to_string(i) + ")");
        scores.push_back(score.value);
        score_indices.push_back(i);
    }
    if (scores.empty()) throw std::runtime_error("no scores produced");

    auto pooled = [&](uint32_t method, const char *name) {
        VmafxPooledScore score = VMAFX_POOLED_SCORE_INIT;
        VmafxError *e = nullptr;
        VmafxStatus s = vmafx_score_pooled(session.ctx, session.model, method, 0,
                                           (int64_t)index - 1, &score, &e);
        if (s != VMAFX_OK) throw_vmafx(s, e, std::string("vmafx_score_pooled(") + name + ")");
        return score.value;
    };
    const double mean = pooled(VMAFX_POOL_MEAN, "mean");
    const double mn = pooled(VMAFX_POOL_MIN, "min");
    const double mx = pooled(VMAFX_POOL_MAX, "max");
    const double hm = pooled(VMAFX_POOL_HARMONIC_MEAN, "harmonic_mean");

    if (!opt.json.empty()) {
        std::ofstream out(fs::path(opt.json), std::ios::binary);
        if (!out) throw std::runtime_error("cannot open JSON output");
        out << "{\n";
        out << "  \"version\": \"vmafx-score " << kVersion << "\",\n";
        out << "  \"backend\": \"cuda\",\n";
        out << "  \"decode\": \"cuda\",\n";
        out << "  \"model\": \"" << json_escape(to_utf8(opt.model)) << "\",\n";
        if (!session.device_name.empty())
            out << "  \"device\": \"" << json_escape(session.device_name) << "\",\n";
        out << "  \"width\": " << out_w << ",\n";
        out << "  \"height\": " << out_h << ",\n";
        out << "  \"bitdepth\": " << bitdepth << ",\n";
        out << "  \"frames\": [\n";
        for (size_t i = 0; i < scores.size(); ++i) {
            out << "    {\"frameNum\": " << score_indices[i] << ", \"metrics\": {\"vmaf\": "
                << std::fixed << std::setprecision(6) << scores[i] << "}}";
            if (i + 1 != scores.size()) out << ",";
            out << "\n";
        }
        out << "  ],\n";
        out << "  \"pooled_metrics\": {\"vmaf\": {";
        out << "\"min\": " << std::fixed << std::setprecision(6) << mn << ", ";
        out << "\"max\": " << mx << ", ";
        out << "\"mean\": " << mean << ", ";
        out << "\"harmonic_mean\": " << hm << "}}\n";
        out << "}\n";
    }

    std::cout << "{\"event\":\"result\",\"frames\":" << index
              << ",\"scored_frames\":" << scores.size()
              << ",\"backend\":\"cuda\",\"decode\":\"cuda\""
              << ",\"mean\":" << std::fixed << std::setprecision(6) << mean
              << ",\"min\":" << mn << ",\"max\":" << mx << ",\"harmonic_mean\":" << hm
              << ",\"json\":\"" << json_escape(to_utf8(opt.json)) << "\"}" << std::endl;
    return 0;
}

#endif // VMAFX_ZEROCOPY_CUDA

static int do_score_pipe(const ScoreOptions &opt, const char *decode_name)
{
    const std::wstring ffmpeg = opt.ffmpeg.empty() ? L"ffmpeg.exe" : opt.ffmpeg;
    const std::wstring ffprobe = opt.ffprobe.empty() ? L"ffprobe.exe" : opt.ffprobe;

    VideoInfo ref_info, dist_info;
    if (opt.raw) {
        if (opt.width <= 0 || opt.height <= 0)
            throw std::runtime_error("raw mode needs --width and --height");
        ref_info.width = dist_info.width = opt.width;
        ref_info.height = dist_info.height = opt.height;
        ref_info.bitdepth = dist_info.bitdepth = opt.bitdepth > 0 ? opt.bitdepth : 8;
        ref_info.pix_fmt = dist_info.pix_fmt = opt.pix_fmt;
    } else {
        ref_info = probe_video(ffprobe, opt.ref);
        dist_info = probe_video(ffprobe, opt.dist);
    }

    const std::string model_json = read_text_file(opt.model);
    const bool hdr_model = model_is_hdr(model_json);
    const int hdr_display = hdr_model ? model_display_resolution(model_json) : 0;
    const int hdr_target_bpc =
        hdr_model && model_target_bit_depth(model_json) > 0 ? model_target_bit_depth(model_json) : 16;

    const int out_w = opt.scale_w > 0 ? opt.scale_w : (opt.width > 0 ? opt.width : ref_info.width);
    const int out_h = opt.scale_h > 0 ? opt.scale_h : (opt.height > 0 ? opt.height : ref_info.height);
    if (out_w <= 0 || out_h <= 0) throw std::runtime_error("invalid output dimensions");

    // The pipe hands VMAFx `out_w`x`out_h` pictures; a conversion_target model
    // then scales them to its display resolution. The CUDA device pool must be
    // allocated at that *final* size and at the target bit depth, not at the
    // input format, or the upload after the host conversion cannot fit.
    int model_w = out_w;
    int model_h = out_h;
    if (hdr_model) hdr_target_size(out_w, out_h, hdr_display, model_w, model_h);

    std::string pix_fmt = opt.pix_fmt;
    if (pix_fmt.empty()) pix_fmt = (hdr_model || ref_info.bitdepth > 8) ? "yuv420p10le" : "yuv420p";
    if (pix_fmt != "yuv420p" && pix_fmt != "yuv420p10le")
        throw std::runtime_error("only yuv420p and yuv420p10le are supported");
    const int bitdepth = pix_fmt == "yuv420p10le" ? 10 : 8;

    // Colorimetry: explicit CLI wins, then container metadata.
    VmafColor ref_color{}, dist_color{};
    ref_color.range = map_range(opt.color_range_ref.empty() ? ref_info.color_range : opt.color_range_ref);
    ref_color.primaries = map_primaries(opt.color_primaries_ref.empty() ? ref_info.color_primaries : opt.color_primaries_ref);
    ref_color.trc = map_trc(opt.color_trc_ref.empty() ? ref_info.color_transfer : opt.color_trc_ref);
    ref_color.matrix = map_matrix(opt.color_matrix_ref.empty() ? ref_info.color_space : opt.color_matrix_ref);
    dist_color.range = map_range(opt.color_range_dist.empty() ? dist_info.color_range : opt.color_range_dist);
    dist_color.primaries = map_primaries(opt.color_primaries_dist.empty() ? dist_info.color_primaries : opt.color_primaries_dist);
    dist_color.trc = map_trc(opt.color_trc_dist.empty() ? dist_info.color_transfer : opt.color_trc_dist);
    dist_color.matrix = map_matrix(opt.color_matrix_dist.empty() ? dist_info.color_space : opt.color_matrix_dist);

    if (hdr_model) {
        if (!color_complete(ref_color) || !color_complete(dist_color))
            throw std::runtime_error(
                "HDR model needs complete colorimetry for both inputs: "
                "--color-range/--color-primaries/--color-trc/--color-matrix for ref and dist");
        if (ref_color.trc == VMAF_COLOR_TRC_HLG || dist_color.trc == VMAF_COLOR_TRC_HLG)
            throw std::runtime_error(
                "HLG is not supported by HDR-VMAF v1.1.8; use an SDR model and treat the score as a lower bound");
        if (ref_color.trc != dist_color.trc)
            throw std::runtime_error(
                "HDR model cannot compare different transfer characteristics "
                "(reference and distorted must both be PQ); tone mapping is not implemented");
    } else if (ref_color.trc == VMAF_COLOR_TRC_SMPTE2084 || ref_color.trc == VMAF_COLOR_TRC_HLG) {
        std::cerr << "warning: SDR model selected for HDR input; score is not meaningful\n";
    }

    VmafContext *ctx = nullptr;
    VmafConfiguration cfg{};
    cfg.log_level = VMAF_LOG_LEVEL_ERROR;
    cfg.n_threads = opt.threads;
    cfg.n_subsample = opt.subsample;
    cfg.cpumask = 0;

#if defined(VMAFX_ENABLE_CUDA) || defined(VMAFX_ENABLE_SYCL) || defined(VMAFX_ENABLE_HIP)
    // CUDA can run a conversion_target model on the GPU: the input stays a
    // 10-bit host picture, VMAFx converts it to the model target (16-bit
    // ICtCp), and the CUDA upload path copies that converted picture into a
    // 16-bit device pool. SYCL/HIP do not have the equivalent pool-format
    // separation yet, so HDR stays on the host there.
#if defined(VMAFX_ENABLE_CUDA)
    VmafCudaState *gpu_state = nullptr;
    const bool use_gpu = !opt.gpu_off;
#elif defined(VMAFX_ENABLE_SYCL)
    VmafSyclState *gpu_state = nullptr;
    const bool use_gpu = !opt.gpu_off && !hdr_model;
    if (hdr_model && !opt.gpu_off)
        std::cerr << "warning: HDR model on SYCL uses host scoring; GPU picture pool is not enabled\n";
#else
    VmafHipState *gpu_state = nullptr;
    const bool use_gpu = !opt.gpu_off && !hdr_model;
    if (hdr_model && !opt.gpu_off)
        std::cerr << "warning: HDR model on HIP uses host scoring; GPU picture pool is not enabled\n";
#endif
    if (use_gpu) {
#if defined(VMAFX_ENABLE_CUDA)
        VmafCudaConfiguration gpu_cfg{};
        int gpu_ret = vmaf_cuda_state_init(&gpu_state, gpu_cfg);
#elif defined(VMAFX_ENABLE_SYCL)
        VmafSyclConfiguration gpu_cfg{opt.device >= 0 ? opt.device : -1, 0};
        int gpu_ret = vmaf_sycl_state_init(&gpu_state, gpu_cfg);
#else
        VmafHipConfiguration gpu_cfg{opt.device >= 0 ? opt.device : -1, 0};
        int gpu_ret = vmaf_hip_state_init(&gpu_state, gpu_cfg);
#endif
        if (gpu_ret != 0) {
            throw std::runtime_error(std::string(kGpuBackend) +
                                     " state init failed: " + std::to_string(gpu_ret) +
                                     " (driver/GPU or backend support unavailable)");
        }
    }
    cfg.gpumask = use_gpu ? 0 : ~(uint64_t)0;
#else
    const bool use_gpu = false;
    cfg.gpumask = ~(uint64_t)0;
#endif

    int ret = vmaf_init(&ctx, cfg);
    if (ret != 0) throw std::runtime_error("vmaf_init failed: " + std::to_string(ret));

#if defined(VMAFX_ENABLE_CUDA) || defined(VMAFX_ENABLE_SYCL) || defined(VMAFX_ENABLE_HIP)
    if (use_gpu) {
#if defined(VMAFX_ENABLE_CUDA)
        ret = vmaf_cuda_import_state(ctx, gpu_state);
#elif defined(VMAFX_ENABLE_SYCL)
        ret = vmaf_sycl_import_state(ctx, gpu_state);
#else
        ret = vmaf_hip_import_state(ctx, gpu_state);
#endif
        if (ret != 0) {
            vmaf_close(ctx);
#if defined(VMAFX_ENABLE_CUDA)
            vmaf_cuda_state_free(gpu_state);
#elif defined(VMAFX_ENABLE_SYCL)
            vmaf_sycl_state_free(&gpu_state);
#else
            vmaf_hip_state_free(&gpu_state);
#endif
            throw std::runtime_error(std::string(kGpuBackend) +
                                     " import state failed: " + std::to_string(ret));
        }

#if defined(VMAFX_ENABLE_CUDA)
        VmafCudaPictureConfiguration pic_cfg{};
        pic_cfg.pic_params.w = (unsigned)(hdr_model ? model_w : out_w);
        pic_cfg.pic_params.h = (unsigned)(hdr_model ? model_h : out_h);
        pic_cfg.pic_params.bpc = (unsigned)(hdr_model ? hdr_target_bpc : bitdepth);
        pic_cfg.pic_params.pix_fmt = VMAF_PIX_FMT_YUV420P;
        pic_cfg.pic_prealloc_method = VMAF_CUDA_PICTURE_PREALLOCATION_METHOD_HOST;
        ret = vmaf_cuda_preallocate_pictures(ctx, pic_cfg);
        if (ret != 0) {
            vmaf_close(ctx);
            vmaf_cuda_state_free(gpu_state);
            throw std::runtime_error("CUDA preallocate pictures failed: " + std::to_string(ret));
        }
#endif
        // SYCL and HIP intentionally use vmaf_picture_alloc() host pictures.
        // The SYCL HOST-USM pool is caller-writable, but its pictures carry a
        // SYCL buffer type that the VMAFx frame bridge adopts as CPU memory;
        // the engine then rejects them at the first submit. Plain host
        // pictures take the supported upload path instead.
    }
#endif

    VmafModel *model = nullptr;
    VmafModelConfig mcfg{};
    mcfg.name = nullptr;
    mcfg.flags = VMAF_MODEL_FLAGS_DEFAULT;
    std::string model_utf8 = to_utf8(opt.model);
    ret = vmaf_model_load_from_path(&model, &mcfg, model_utf8.c_str());
    if (ret != 0) {
        vmaf_close(ctx);
        throw std::runtime_error("model load failed: " + model_utf8 + " (" + std::to_string(ret) + ")");
    }
    ret = vmaf_use_features_from_model(ctx, model);
    if (ret != 0) {
        vmaf_model_destroy(model);
        vmaf_close(ctx);
        throw std::runtime_error("use_features_from_model failed: " + std::to_string(ret));
    }
    if (hdr_model) {
        ret = vmaf_set_input_colorimetry(ctx, &ref_color, &dist_color);
        if (ret != 0) {
            vmaf_model_destroy(model);
            vmaf_close(ctx);
            throw std::runtime_error("set_input_colorimetry failed: " + std::to_string(ret));
        }
    }

    FrameSource *ref_src = nullptr;
    FrameSource *dist_src = nullptr;
    try {
        if (opt.raw) {
            ref_src = new RawSource(opt.ref, out_w, out_h, bitdepth);
            dist_src = new RawSource(opt.dist, out_w, out_h, bitdepth);
        } else {
            std::wstring ref_cmd = build_ffmpeg_command(
                ffmpeg, opt.ref, out_w, out_h, from_utf8(pix_fmt), opt.trim_start, opt.trim_dur,
                ref_info.width != out_w || ref_info.height != out_h || bitdepth != ref_info.bitdepth);
            std::wstring dist_cmd = build_ffmpeg_command(
                ffmpeg, opt.dist, out_w, out_h, from_utf8(pix_fmt), opt.trim_start, opt.trim_dur,
                dist_info.width != out_w || dist_info.height != out_h || bitdepth != dist_info.bitdepth);
            ref_src = new PipeSource(ref_cmd, out_w, out_h, bitdepth);
            dist_src = new PipeSource(dist_cmd, out_w, out_h, bitdepth);
        }

        std::vector<uint8_t> ref_buf, dist_buf;
        unsigned index = 0;
        auto started = std::chrono::steady_clock::now();
        while (true) {
            bool r1 = ref_src->read(ref_buf);
            bool r2 = dist_src->read(dist_buf);
            if (!r1 && !r2) break;
            if (r1 != r2)
                throw std::runtime_error("reference and distorted frame counts differ");

            VmafPicture ref_pic{}, dist_pic{};
#if defined(VMAFX_ENABLE_CUDA)
            if (use_gpu && !hdr_model) {
                ret = vmaf_cuda_fetch_preallocated_picture(ctx, &ref_pic);
                if (ret != 0) throw std::runtime_error("gpu fetch ref failed: " + std::to_string(ret));
                ret = vmaf_cuda_fetch_preallocated_picture(ctx, &dist_pic);
                if (ret != 0) {
                    vmaf_picture_unref(&ref_pic);
                    throw std::runtime_error("gpu fetch dist failed: " + std::to_string(ret));
                }
            } else
#endif
            {
                ret = vmaf_picture_alloc(&ref_pic, VMAF_PIX_FMT_YUV420P, (unsigned)bitdepth,
                                         (unsigned)out_w, (unsigned)out_h);
                if (ret != 0) throw std::runtime_error("picture_alloc(ref) failed");
                ret = vmaf_picture_alloc(&dist_pic, VMAF_PIX_FMT_YUV420P, (unsigned)bitdepth,
                                         (unsigned)out_w, (unsigned)out_h);
                if (ret != 0) {
                    vmaf_picture_unref(&ref_pic);
                    throw std::runtime_error("picture_alloc(dist) failed");
                }
            }
            copy_picture(ref_pic, ref_buf);
            copy_picture(dist_pic, dist_buf);
            ret = vmaf_read_pictures(ctx, &ref_pic, &dist_pic, index);
            vmaf_picture_unref(&ref_pic);
            vmaf_picture_unref(&dist_pic);
            if (ret != 0) throw std::runtime_error("read_pictures failed at " + std::to_string(index) +
                                                   ": " + std::to_string(ret));

            index++;
            if (index == 1 || index % 10 == 0) {
                double sec = std::chrono::duration<double>(std::chrono::steady_clock::now() - started).count();
                double fps = sec > 0 ? index / sec : 0.0;
                std::cout << "{\"event\":\"progress\",\"frame\":" << index
                          << ",\"fps\":" << std::fixed << std::setprecision(2) << fps << "}"
                          << std::endl;
            }
        }

        if (index == 0) throw std::runtime_error("no frames decoded");
        ret = vmaf_read_pictures(ctx, nullptr, nullptr, index);
        if (ret != 0) throw std::runtime_error("flush failed: " + std::to_string(ret));

        std::vector<double> scores;
        scores.reserve(index);
        for (unsigned i = 0; i < index; ++i) {
            double s = 0;
            ret = vmaf_score_at_index(ctx, model, &s, i);
            if (ret != 0) throw std::runtime_error("score_at_index(" + std::to_string(i) +
                                                   ") failed: " + std::to_string(ret));
            scores.push_back(s);
        }

        double mean = 0, mn = 0, mx = 0, hm = 0;
        ret = vmaf_score_pooled(ctx, model, VMAF_POOL_METHOD_MEAN, &mean, 0, index - 1);
        if (ret != 0) throw std::runtime_error("pooled mean failed");
        ret = vmaf_score_pooled(ctx, model, VMAF_POOL_METHOD_MIN, &mn, 0, index - 1);
        if (ret != 0) throw std::runtime_error("pooled min failed");
        ret = vmaf_score_pooled(ctx, model, VMAF_POOL_METHOD_MAX, &mx, 0, index - 1);
        if (ret != 0) throw std::runtime_error("pooled max failed");
        ret = vmaf_score_pooled(ctx, model, VMAF_POOL_METHOD_HARMONIC_MEAN, &hm, 0, index - 1);
        if (ret != 0) throw std::runtime_error("pooled harmonic_mean failed");

#if defined(VMAFX_ENABLE_CUDA) || defined(VMAFX_ENABLE_SYCL) || defined(VMAFX_ENABLE_HIP)
        const char *backend_name = use_gpu ? kGpuBackend : "cpu";
#else
        const char *backend_name = "cpu";
#endif
        if (!opt.json.empty()) {
            std::ofstream out(fs::path(opt.json), std::ios::binary);
            if (!out) throw std::runtime_error("cannot open JSON output");
            out << "{\n";
            out << "  \"version\": \"vmafx-score " << kVersion << "\",\n";
            out << "  \"backend\": \"" << backend_name << "\",\n";
            out << "  \"decode\": \"" << decode_name << "\",\n";
            out << "  \"model\": \"" << json_escape(to_utf8(opt.model)) << "\",\n";
            out << "  \"width\": " << out_w << ",\n";
            out << "  \"height\": " << out_h << ",\n";
            out << "  \"bitdepth\": " << bitdepth << ",\n";
            out << "  \"frames\": [\n";
            for (unsigned i = 0; i < index; ++i) {
                out << "    {\"frameNum\": " << i << ", \"metrics\": {\"vmaf\": "
                    << std::fixed << std::setprecision(6) << scores[i] << "}}";
                if (i + 1 != index) out << ",";
                out << "\n";
            }
            out << "  ],\n";
            out << "  \"pooled_metrics\": {\"vmaf\": {";
            out << "\"min\": " << std::fixed << std::setprecision(6) << mn << ", ";
            out << "\"max\": " << mx << ", ";
            out << "\"mean\": " << mean << ", ";
            out << "\"harmonic_mean\": " << hm << "}}\n";
            out << "}\n";
        }

        std::cout << "{\"event\":\"result\",\"frames\":" << index
                  << ",\"backend\":\"" << backend_name
                  << "\",\"decode\":\"" << decode_name
                  << "\",\"mean\":" << std::fixed << std::setprecision(6) << mean
                  << ",\"min\":" << mn << ",\"max\":" << mx << ",\"harmonic_mean\":" << hm
                  << ",\"json\":\"" << json_escape(to_utf8(opt.json)) << "\"}" << std::endl;

        ref_src->close();
        dist_src->close();
        delete ref_src;
        delete dist_src;
        vmaf_model_destroy(model);
        int close_ret = vmaf_close(ctx);
#if defined(VMAFX_ENABLE_CUDA) || defined(VMAFX_ENABLE_SYCL) || defined(VMAFX_ENABLE_HIP)
        if (use_gpu && gpu_state && close_ret == 0) {
#if defined(VMAFX_ENABLE_CUDA)
            vmaf_cuda_state_free(gpu_state);
#elif defined(VMAFX_ENABLE_SYCL)
            vmaf_sycl_state_free(&gpu_state);
#else
            vmaf_hip_state_free(&gpu_state);
#endif
        }
#endif
        return 0;
    } catch (...) {
        if (ref_src) { ref_src->close(); delete ref_src; }
        if (dist_src) { dist_src->close(); delete dist_src; }
        vmaf_model_destroy(model);
        int close_ret = vmaf_close(ctx);
#if defined(VMAFX_ENABLE_CUDA) || defined(VMAFX_ENABLE_SYCL) || defined(VMAFX_ENABLE_HIP)
        if (use_gpu && gpu_state && close_ret == 0) {
#if defined(VMAFX_ENABLE_CUDA)
            vmaf_cuda_state_free(gpu_state);
#elif defined(VMAFX_ENABLE_SYCL)
            vmaf_sycl_state_free(&gpu_state);
#else
            vmaf_hip_state_free(&gpu_state);
#endif
        }
#endif
        throw;
    }
}

static int do_score(const ScoreOptions &opt)
{
#ifdef VMAFX_ZEROCOPY_CUDA
    if (opt.decode_cuda && !opt.raw && !opt.gpu_off) {
        try {
            return do_score_cuda_zero(opt);
        } catch (const ZeroCopyUnavailable &e) {
            std::cerr << "warning: zero-copy CUDA path unavailable: " << e.what()
                      << "; falling back to pipe decode\n";
        }
    }
#endif
    return do_score_pipe(opt, opt.raw ? "raw" : "pipe");
}

// ---------------------------------------------------------------------------
// --list-models
// ---------------------------------------------------------------------------

static void list_models(const std::wstring &dir)
{
    std::cout << "[";
    bool first = true;
    for (auto &entry : fs::recursive_directory_iterator(fs::path(dir))) {
        if (!entry.is_regular_file()) continue;
        if (entry.path().extension() != L".json") continue;
        try {
            std::string text = read_text_file(entry.path().wstring());
            if (text.find("\"model_dict\"") == std::string::npos) continue;
            std::string name = to_utf8(entry.path().stem().wstring());
            std::string family = to_utf8(entry.path().parent_path().filename().wstring());
            bool hdr = model_is_hdr(text);
            double clip_min = 0, clip_max = 100;
            size_t search = 0;
            while (true) {
                auto pos = text.find("\"score_clip\"", search);
                if (pos == std::string::npos) break;
                auto colon = text.find(':', pos);
                if (colon != std::string::npos) {
                    size_t lb = colon + 1;
                    while (lb < text.size() && (text[lb] == ' ' || text[lb] == '\t' ||
                                                text[lb] == '\r' || text[lb] == '\n'))
                        ++lb;
                    if (lb < text.size() && text[lb] == '[') {
                        auto comma = text.find(',', lb);
                        auto rb = text.find(']', comma);
                        if (comma != std::string::npos && rb != std::string::npos) {
                            try {
                                clip_min = std::stod(text.substr(lb + 1, comma - lb - 1));
                                clip_max = std::stod(text.substr(comma + 1, rb - comma - 1));
                            } catch (...) {}
                        }
                        break;
                    }
                }
                search = pos + 12;
            }
            if (!first) std::cout << ",";
            first = false;
            std::cout << "{\"name\":\"" << json_escape(name) << "\","
                      << "\"family\":\"" << json_escape(family) << "\","
                      << "\"path\":\"" << json_escape(to_utf8(entry.path().wstring())) << "\","
                      << "\"hdr\":" << (hdr ? "true" : "false") << ","
                      << "\"scoreMin\":" << clip_min << ","
                      << "\"scoreMax\":" << clip_max << "}";
        } catch (...) {
        }
    }
    std::cout << "]" << std::endl;
}

// ---------------------------------------------------------------------------
// CLI
// ---------------------------------------------------------------------------

static bool starts_with(const std::wstring &s, const wchar_t *p)
{
    return s.rfind(p, 0) == 0;
}

static std::wstring need_value(int &i, int argc, wchar_t **argv)
{
    if (i + 1 >= argc) throw std::runtime_error("missing value for option");
    return argv[++i];
}

static int wmain_impl(int argc, wchar_t **argv)
{
    if (argc < 2) {
        std::cerr << "vmafx-score " << kVersion << "\n"
                  << "usage: vmafx-score --version | --list-models --model-dir DIR | score ...\n";
        return 2;
    }

    std::wstring mode = argv[1];
    if (mode == L"--version") {
        std::cout << "{\"name\":\"vmafx-score\",\"version\":\"" << kVersion
                  << "\",\"api\":\"libvmaf\",\"backend\":\"" << kGpuBackend
                  << "\",\"hdr\":true"
#ifdef VMAFX_ZEROCOPY_CUDA
                  << ",\"zerocopy\":true"
#else
                  << ",\"zerocopy\":false"
#endif
                  << "}" << std::endl;
        return 0;
    }
    if (mode == L"--list-models") {
        std::wstring dir;
        for (int i = 2; i < argc; ++i) {
            std::wstring a = argv[i];
            if (a == L"--model-dir") dir = need_value(i, argc, argv);
        }
        if (dir.empty()) throw std::runtime_error("--list-models needs --model-dir");
        list_models(dir);
        return 0;
    }
    if (mode == L"--list-devices") {
        const uint32_t backend = kBackendId();
        uint32_t count = 0;
        VmafxError *err = nullptr;
        VmafxStatus st = vmafx_device_count(backend, &count, &err);
        if (st != VMAFX_OK) {
            std::string message = "device_count failed";
            if (err) {
                if (vmafx_error_message(err)) message = vmafx_error_message(err);
                vmafx_error_free(err);
            }
            std::cout << "{\"backend\":\"" << kGpuBackend << "\",\"devices\":[],\"error\":\""
                      << json_escape(message) << "\"}" << std::endl;
            return 2;
        }
        std::cout << "{\"backend\":\"" << kGpuBackend << "\",\"devices\":[";
        bool first = true;
        for (uint32_t i = 0; i < count; ++i) {
            VmafxDeviceInfo info = VMAFX_DEVICE_INFO_INIT;
            err = nullptr;
            st = vmafx_device_info(backend, (int32_t)i, &info, &err);
            if (st != VMAFX_OK) {
                if (err) vmafx_error_free(err);
                continue;
            }
            if (!first) std::cout << ",";
            first = false;
            std::cout << "{\"index\":" << i
                      << ",\"name\":\"" << json_escape(info.name ? info.name : "")
                      << "\",\"memory\":" << info.total_memory
                      << ",\"runtime\":\"" << json_escape(info.runtime ? info.runtime : "") << "\"}";
        }
        std::cout << "]}" << std::endl;
        return 0;
    }
    if (mode == L"probe") {
        std::wstring input, ffprobe = L"ffprobe.exe";
        for (int i = 2; i < argc; ++i) {
            std::wstring a = argv[i];
            if (a == L"--input") input = need_value(i, argc, argv);
            else if (a == L"--ffprobe") ffprobe = need_value(i, argc, argv);
            else throw std::runtime_error("unknown option: " + to_utf8(a));
        }
        if (input.empty()) throw std::runtime_error("probe needs --input");
        VideoInfo vi = probe_video(ffprobe, input);
        std::cout << "{\"width\":" << vi.width << ",\"height\":" << vi.height
                  << ",\"fps\":" << vi.fps
                  << ",\"pix_fmt\":\"" << json_escape(vi.pix_fmt) << "\""
                  << ",\"bitdepth\":" << vi.bitdepth
                  << ",\"color_range\":\"" << json_escape(vi.color_range) << "\""
                  << ",\"color_primaries\":\"" << json_escape(vi.color_primaries) << "\""
                  << ",\"color_transfer\":\"" << json_escape(vi.color_transfer) << "\""
                  << ",\"color_space\":\"" << json_escape(vi.color_space) << "\""
                  << ",\"nb_frames\":" << vi.nb_frames << "}" << std::endl;
        return 0;
    }
    if (mode == L"gpu-info" || mode == L"cuda-info") {
#if defined(VMAFX_ZEROCOPY_CUDA)
        VmafxDeviceDesc dd = VMAFX_DEVICE_DESC_INIT;
        dd.backend = VMAFX_BACKEND_CUDA;
        dd.index = -1;
        VmafxDevice *dev = nullptr;
        VmafxError *err = nullptr;
        VmafxStatus st = vmafx_device_create(&dd, &dev, &err);
        if (st == VMAFX_OK) {
            VmafxDeviceInfo di = VMAFX_DEVICE_INFO_INIT;
            std::string name;
            if (vmafx_device_describe(dev, &di, &err) == VMAFX_OK && di.name)
                name = di.name;
            if (err) { vmafx_error_free(err); err = nullptr; }
            std::cout << "{\"backend\":\"cuda\",\"available\":true,\"device\":\""
                      << json_escape(name) << "\",\"cuda\":true,\"zerocopy\":true}"
                      << std::endl;
            vmafx_device_unref(dev);
            return 0;
        }
        std::string msg = "VMAFx CUDA device init failed";
        if (err) {
            const char *text = vmafx_error_message(err);
            if (text && *text) msg = text;
            vmafx_error_free(err);
        }
        std::cout << "{\"backend\":\"cuda\",\"available\":false,\"cuda\":false,"
                  << "\"error\":\"" << json_escape(msg) << "\"}" << std::endl;
        return 2;
#elif defined(VMAFX_ENABLE_CUDA)
        VmafCudaState *state = nullptr;
        VmafCudaConfiguration cfg{};
        int ret = vmaf_cuda_state_init(&state, cfg);
        if (ret == 0) {
            std::cout << "{\"backend\":\"cuda\",\"available\":true,\"cuda\":true,"
                      << "\"zerocopy\":false,\"device\":\"CUDA device\"}" << std::endl;
            vmaf_cuda_state_free(state);
            return 0;
        }
        std::cout << "{\"backend\":\"cuda\",\"available\":false,\"cuda\":false,"
                  << "\"error\":\"CUDA state init failed: " << ret << "\"}" << std::endl;
        return 2;
#elif defined(VMAFX_ENABLE_SYCL)
        VmafSyclState *state = nullptr;
        VmafSyclConfiguration cfg{-1, 0};
        int ret = vmaf_sycl_state_init(&state, cfg);
        if (ret == 0) {
            std::cout << "{\"backend\":\"sycl\",\"available\":true,\"zerocopy\":false,"
                      << "\"device\":\"Intel SYCL device\"}" << std::endl;
            vmaf_sycl_state_free(&state);
            return 0;
        }
        std::cout << "{\"backend\":\"sycl\",\"available\":false,"
                  << "\"error\":\"SYCL state init failed: " << ret << "\"}" << std::endl;
        return 2;
#elif defined(VMAFX_ENABLE_HIP)
        VmafHipState *state = nullptr;
        VmafHipConfiguration cfg{-1, 0};
        int ret = vmaf_hip_state_init(&state, cfg);
        if (ret == 0) {
            std::cout << "{\"backend\":\"hip\",\"available\":true,\"zerocopy\":false,"
                      << "\"device\":\"AMD HIP device\"}" << std::endl;
            vmaf_hip_state_free(&state);
            return 0;
        }
        std::cout << "{\"backend\":\"hip\",\"available\":false,"
                  << "\"error\":\"HIP state init failed: " << ret << "\"}" << std::endl;
        return 2;
#else
        std::cout << "{\"backend\":\"cpu\",\"available\":false,\"error\":\"cpu build\"}" << std::endl;
        return 2;
#endif
    }
    if (mode != L"score") throw std::runtime_error("unknown mode");

    ScoreOptions opt;
    for (int i = 2; i < argc; ++i) {
        std::wstring a = argv[i];
        if (a == L"--ref") opt.ref = need_value(i, argc, argv);
        else if (a == L"--dist") opt.dist = need_value(i, argc, argv);
        else if (a == L"--model") opt.model = need_value(i, argc, argv);
        else if (a == L"--json") opt.json = need_value(i, argc, argv);
        else if (a == L"--ffmpeg") opt.ffmpeg = need_value(i, argc, argv);
        else if (a == L"--ffprobe") opt.ffprobe = need_value(i, argc, argv);
        else if (a == L"--raw") opt.raw = true;
        else if (a == L"--width") opt.width = std::stoi(need_value(i, argc, argv));
        else if (a == L"--height") opt.height = std::stoi(need_value(i, argc, argv));
        else if (a == L"--bitdepth") opt.bitdepth = std::stoi(need_value(i, argc, argv));
        else if (a == L"--pix-fmt") opt.pix_fmt = to_utf8(need_value(i, argc, argv));
        else if (a == L"--threads") opt.threads = (unsigned)std::stoul(need_value(i, argc, argv));
        else if (a == L"--subsample") opt.subsample = (unsigned)std::stoul(need_value(i, argc, argv));
        else if (a == L"--gpu-off") opt.gpu_off = true;
        else if (a == L"--backend") {
            std::wstring v = need_value(i, argc, argv);
            if (v != L"auto" && v != L"cpu" && v != L"cuda" && v != L"sycl" && v != L"hip")
                throw std::runtime_error("--backend must be auto, cpu, cuda, sycl or hip");
            opt.backend = to_utf8(v);
        }
        else if (a == L"--decode") {
            std::wstring v = need_value(i, argc, argv);
            if (v == L"cuda") opt.decode_cuda = true;
            else if (v == L"pipe") opt.decode_cuda = false;
            else throw std::runtime_error("--decode must be cuda or pipe");
        }
        else if (a == L"--cuda-device") opt.cuda_device = need_value(i, argc, argv);
        else if (a == L"--device") opt.device = std::stoi(need_value(i, argc, argv));
        else if (a == L"--scale") {
            std::wstring v = need_value(i, argc, argv);
            auto x = v.find(L'x');
            if (x == std::wstring::npos) throw std::runtime_error("--scale must be WxH");
            opt.scale_w = std::stoi(v.substr(0, x));
            opt.scale_h = std::stoi(v.substr(x + 1));
        }
        else if (a == L"--trim-start") opt.trim_start = need_value(i, argc, argv);
        else if (a == L"--trim-duration") opt.trim_dur = need_value(i, argc, argv);
        else if (a == L"--color-range-ref") opt.color_range_ref = to_utf8(need_value(i, argc, argv));
        else if (a == L"--color-primaries-ref") opt.color_primaries_ref = to_utf8(need_value(i, argc, argv));
        else if (a == L"--color-trc-ref") opt.color_trc_ref = to_utf8(need_value(i, argc, argv));
        else if (a == L"--color-matrix-ref") opt.color_matrix_ref = to_utf8(need_value(i, argc, argv));
        else if (a == L"--color-range-dist") opt.color_range_dist = to_utf8(need_value(i, argc, argv));
        else if (a == L"--color-primaries-dist") opt.color_primaries_dist = to_utf8(need_value(i, argc, argv));
        else if (a == L"--color-trc-dist") opt.color_trc_dist = to_utf8(need_value(i, argc, argv));
        else if (a == L"--color-matrix-dist") opt.color_matrix_dist = to_utf8(need_value(i, argc, argv));
        else throw std::runtime_error("unknown option: " + to_utf8(a));
    }
    if (opt.ref.empty() || opt.dist.empty() || opt.model.empty())
        throw std::runtime_error("score needs --ref, --dist and --model");

    return do_score(opt);
}

int wmain(int argc, wchar_t **argv)
{
#if defined(VMAFX_ENABLE_SYCL) && defined(_WIN32)
    // Intel Level Zero is the backend whose SYCL Graph extension supports the
    // feature kernels. The Windows OpenCL backend advertises the device but
    // rejects graph_submit with "opencl backend is not supported by SYCL Graph
    // extension"; allow only Level Zero before the state is created.
    // (SYCL_DEVICE_ALLOWLIST is the selector this runtime still honours;
    // SYCL_DEVICE_FILTER is ignored by oneAPI 2026.)
    _putenv_s("SYCL_DEVICE_ALLOWLIST", "BackendName:level_zero");
#endif
    try {
        return wmain_impl(argc, argv);
    } catch (const std::exception &e) {
        std::cout << "{\"event\":\"error\",\"message\":\"" << json_escape(e.what()) << "\"}" << std::endl;
        std::cerr << "vmafx-score: " << e.what() << "\n";
        return 1;
    }
}
