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
#include <dxgi.h>

#include <libvmaf/libvmaf.h>
#include <libvmaf/model.h>
#include <libvmaf/picture.h>

// ---------------------------------------------------------------------------
// libvmaf version compatibility: some installed libvmaf headers predate the
// HDR colorimetry API (VmafColor / VMAF_COLOR_* / vmaf_set_input_colorimetry).
// Define the missing types so this translation unit compiles against older
// headers. Enum values below mirror upstream libvmaf ordering; verify against
// the shipped libvmaf.h before enabling HDR scoring. SDR scoring does not use
// these types, so SDR correctness is unaffected.
// ---------------------------------------------------------------------------
#if !defined(VMAF_COLOR_RANGE_UNKNOWN)
typedef enum VmafColorRange {
    VMAF_COLOR_RANGE_UNKNOWN = 0,
    VMAF_COLOR_RANGE_FULL = 1,
    VMAF_COLOR_RANGE_LIMITED = 2,
} VmafColorRange;
#endif
#if !defined(VMAF_COLOR_PRIMARIES_UNKNOWN)
typedef enum VmafColorPrimaries {
    VMAF_COLOR_PRIMARIES_UNKNOWN = 0,
    VMAF_COLOR_PRIMARIES_BT709 = 1,
    VMAF_COLOR_PRIMARIES_BT2020 = 2,
    VMAF_COLOR_PRIMARIES_SMPTE432 = 3,
} VmafColorPrimaries;
#endif
#if !defined(VMAF_COLOR_TRC_UNKNOWN)
typedef enum VmafColorTransferCharacteristic {
    VMAF_COLOR_TRC_UNKNOWN = 0,
    VMAF_COLOR_TRC_BT709 = 1,
    VMAF_COLOR_TRC_SMPTE2084 = 2,
    VMAF_COLOR_TRC_HLG = 3,
    VMAF_COLOR_TRC_SRGB = 4,
    VMAF_COLOR_TRC_LINEAR = 5,
} VmafColorTransferCharacteristic;
#endif
#if !defined(VMAF_COLOR_MATRIX_UNKNOWN)
typedef enum VmafColorMatrixCoefficients {
    VMAF_COLOR_MATRIX_UNKNOWN = 0,
    VMAF_COLOR_MATRIX_BT709 = 1,
    VMAF_COLOR_MATRIX_BT2020_NCL = 2,
    VMAF_COLOR_MATRIX_ICTCP = 3,
    VMAF_COLOR_MATRIX_BT601 = 4,
    VMAF_COLOR_MATRIX_BT2020_CL = 5,
} VmafColorMatrixCoefficients;
#endif
#if !defined(VMAF_COLOR_DEFINED)
typedef struct VmafColor {
    VmafColorRange range;
    VmafColorPrimaries primaries;
    VmafColorTransferCharacteristic trc;
    VmafColorMatrixCoefficients matrix;
} VmafColor;
#define VMAF_COLOR_DEFINED 1
#endif

// Older headers may not declare vmaf_set_input_colorimetry even though the
// shipped libvmaf-3.dll exports it; declare it explicitly so linking succeeds.
extern "C" int vmaf_set_input_colorimetry(VmafContext *ctx, const VmafColor *ref, const VmafColor *dist);

#include <algorithm>
#include <chrono>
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

static const char *kVersion = "0.1.0";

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
        samples += 2 * ((size_t)(width / 2) * (height / 2));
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

// 枚举 DXGI 适配器找 Intel (VendorId=0x8086) 核显的 adapter index。
// 双显卡笔记本上适配器 0 通常是 NVIDIA 独显，核显模式必须显式指定 Intel 设备。
static int find_intel_adapter_index()
{
    static const GUID kIID_IDXGIFactory1 =
        {0x770aae78, 0xf26f, 0x4dba, {0xa8, 0x29, 0x25, 0x3c, 0x83, 0xd1, 0xb3, 0x87}};
    IDXGIFactory1 *factory = nullptr;
    if (FAILED(CreateDXGIFactory1(kIID_IDXGIFactory1, (void **)&factory)) || !factory) return -1;
    int found = -1;
    for (UINT i = 0; ; ++i) {
        IDXGIAdapter1 *adapter = nullptr;
        if (factory->EnumAdapters1(i, &adapter) == DXGI_ERROR_NOT_FOUND) break;
        if (!adapter) break;
        DXGI_ADAPTER_DESC1 desc{};
        if (SUCCEEDED(adapter->GetDesc1(&desc)) && desc.VendorId == 0x8086) {
            found = (int)i;
            adapter->Release();
            break;
        }
        adapter->Release();
    }
    factory->Release();
    return found;
}

static std::wstring build_ffmpeg_command(const std::wstring &ffmpeg, const std::wstring &input,
                                         int out_w, int out_h, const std::wstring &pix_fmt,
                                         const std::wstring &trim_start, const std::wstring &trim_dur,
                                         bool do_scale, const std::wstring &hwaccel)
{
    std::wstring cmd = quote_arg(ffmpeg) + L" -hide_banner -loglevel error -nostdin";
    // 硬件加速：在 -i 之前放置 -hwaccel，让解码在 GPU 上完成，减轻 CPU 解码压力。
    // 不设置 -hwaccel_output_format，帧由 ffmpeg 自动下载回系统内存，
    // 后续滤镜/输出链路与软解完全一致（hwdownload 在 CLI 滤镜图里配置不可靠）。
    if (!hwaccel.empty() && hwaccel != L"none") {
        cmd += L" -hwaccel " + hwaccel;
        if (hwaccel == L"qsv") {
            cmd += L" -hwaccel_device 0";
        } else if (hwaccel == L"d3d11va") {
            // 核显模式：优先选 Intel 适配器（找不到 Intel 时用默认适配器）
            int intel_idx = find_intel_adapter_index();
            if (intel_idx >= 0) cmd += L" -hwaccel_device " + std::to_wstring(intel_idx);
        }
    }
    if (!trim_start.empty() && trim_start != L"0") cmd += L" -ss " + trim_start;
    if (!trim_dur.empty() && trim_dur != L"0") cmd += L" -t " + trim_dur;
    cmd += L" -i " + quote_arg(input);
    cmd += L" -map 0:v:0 -an -sn -dn";
    // 软解/硬解统一：rawvideo 管线不携带时间戳，无需 setpts；像素格式转换由 ffmpeg
    // 自动插入 scale 完成。不缩放时连 -vf 都省略，最大化兼容精简版宿主 ffmpeg。
    if (do_scale) {
        std::wstring filter = L"scale=" + std::to_wstring(out_w) + L":" + std::to_wstring(out_h) +
                              L":flags=bicubic,format=" + pix_fmt;
        cmd += L" -vf " + quote_arg(filter);
    }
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
// libvmaf runtime loading: vmafx-score.exe itself never links libvmaf-3.dll.
// The DLL is loaded with LoadLibrary at score time, so the exe import table
// stays clean (kernel32 + msvcrt only) and there is no CRT/fpos collision with
// any other module in the process.
// ---------------------------------------------------------------------------

typedef int     (*vmaf_init_t)(VmafContext **, VmafConfiguration);
typedef void    (*vmaf_model_destroy_t)(VmafModel *);
typedef int     (*vmaf_model_load_from_path_t)(VmafModel **, VmafModelConfig *, const char *);
typedef int     (*vmaf_use_features_from_model_t)(VmafContext *, VmafModel *);
typedef int     (*vmaf_set_input_colorimetry_t)(VmafContext *, const VmafColor *, const VmafColor *);
typedef int     (*vmaf_picture_alloc_t)(VmafPicture *, enum VmafPixelFormat, unsigned, unsigned, unsigned);
typedef int     (*vmaf_picture_unref_t)(VmafPicture *);
typedef int     (*vmaf_read_pictures_t)(VmafContext *, VmafPicture *, VmafPicture *, unsigned);
typedef int     (*vmaf_score_at_index_t)(VmafContext *, VmafModel *, double *, unsigned);
typedef int     (*vmaf_score_pooled_t)(VmafContext *, VmafModel *, VmafPoolingMethod, double *, unsigned, unsigned);
typedef int     (*vmaf_close_t)(VmafContext *);

struct VmafApi {
    HMODULE module = NULL;
    vmaf_init_t init = NULL;
    vmaf_close_t close = NULL;
    vmaf_model_load_from_path_t model_load_from_path = NULL;
    vmaf_model_destroy_t model_destroy = NULL;
    vmaf_use_features_from_model_t use_features_from_model = NULL;
    vmaf_set_input_colorimetry_t set_input_colorimetry = NULL;
    vmaf_picture_alloc_t picture_alloc = NULL;
    vmaf_picture_unref_t picture_unref = NULL;
    vmaf_read_pictures_t read_pictures = NULL;
    vmaf_score_at_index_t score_at_index = NULL;
    vmaf_score_pooled_t score_pooled = NULL;
};

static VmafApi g_vmaf;

static bool load_vmaf_api()
{
    if (g_vmaf.module) return true;
    g_vmaf.module = LoadLibraryA("libvmaf-3.dll");
    if (!g_vmaf.module) {
        std::cerr << "vmafx-score: cannot load libvmaf-3.dll\n";
        return false;
    }
    auto sym = [&](const char *name, void **ptr) {
        *ptr = (void *)GetProcAddress(g_vmaf.module, name);
        return *ptr != NULL;
    };
    bool ok = true;
    ok &= sym("vmaf_init", (void **)&g_vmaf.init);
    ok &= sym("vmaf_close", (void **)&g_vmaf.close);
    ok &= sym("vmaf_model_load_from_path", (void **)&g_vmaf.model_load_from_path);
    ok &= sym("vmaf_model_destroy", (void **)&g_vmaf.model_destroy);
    ok &= sym("vmaf_use_features_from_model", (void **)&g_vmaf.use_features_from_model);
    ok &= sym("vmaf_set_input_colorimetry", (void **)&g_vmaf.set_input_colorimetry);
    ok &= sym("vmaf_picture_alloc", (void **)&g_vmaf.picture_alloc);
    ok &= sym("vmaf_picture_unref", (void **)&g_vmaf.picture_unref);
    ok &= sym("vmaf_read_pictures", (void **)&g_vmaf.read_pictures);
    ok &= sym("vmaf_score_at_index", (void **)&g_vmaf.score_at_index);
    ok &= sym("vmaf_score_pooled", (void **)&g_vmaf.score_pooled);
    if (!ok) {
        std::cerr << "vmafx-score: libvmaf-3.dll missing required symbols\n";
        return false;
    }
    return true;
}

static void unload_vmaf_api()
{
    if (g_vmaf.module) { FreeLibrary(g_vmaf.module); g_vmaf.module = NULL; }
    g_vmaf = VmafApi{};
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
    std::wstring hwaccel;   // L"none" | L"auto" | L"qsv" | L"d3d11va" | L"dxva2" ; L"none"=纯CPU软解(默认), L"auto"=依次尝试 qsv/d3d11va/软解
    int scale_w = 0, scale_h = 0;
    std::wstring trim_start, trim_dur;
    std::string color_range_ref, color_primaries_ref, color_trc_ref, color_matrix_ref;
    std::string color_range_dist, color_primaries_dist, color_trc_dist, color_matrix_dist;
};

static void copy_picture(VmafPicture &pic, const std::vector<uint8_t> &buf, int src_bpc)
{
    size_t off = 0;
    const int dst_bps = pic.bpc > 8 ? 2 : 1;
    const int src_bps = src_bpc > 8 ? 2 : 1;
    const bool downconvert = (src_bps == 2 && dst_bps == 1);
    for (int p = 0; p < 3; ++p) {
        const size_t dst_row_bytes = (size_t)pic.w[p] * dst_bps;
        const size_t src_row_bytes = (size_t)pic.w[p] * src_bps;
        uint8_t *dst = (uint8_t *)pic.data[p];
        for (unsigned y = 0; y < pic.h[p]; ++y) {
            if (downconvert) {
                // 10-bit source (LE, 10 valid bits in low 10 bits) -> 8-bit:
                // take the top 8 bits (sample >> 2).
                const uint16_t *src = (const uint16_t *)(buf.data() + off);
                uint8_t *d = dst + (size_t)y * pic.stride[p];
                for (unsigned x = 0; x < pic.w[p]; ++x)
                    d[x] = (uint8_t)(src[x] >> 2);
            } else {
                memcpy(dst + (size_t)y * pic.stride[p], buf.data() + off, dst_row_bytes);
            }
            off += src_row_bytes;
        }
    }
}

static int do_score(const ScoreOptions &opt)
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

    const int out_w = opt.scale_w > 0 ? opt.scale_w : (opt.width > 0 ? opt.width : ref_info.width);
    const int out_h = opt.scale_h > 0 ? opt.scale_h : (opt.height > 0 ? opt.height : ref_info.height);
    if (out_w <= 0 || out_h <= 0) throw std::runtime_error("invalid output dimensions");

    std::string pix_fmt = opt.pix_fmt;
    if (pix_fmt.empty()) pix_fmt = hdr_model ? "yuv420p10le" : "yuv420p";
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
    } else if (ref_color.trc == VMAF_COLOR_TRC_SMPTE2084 || ref_color.trc == VMAF_COLOR_TRC_HLG) {
        std::cerr << "warning: SDR model selected for HDR input; score is not meaningful\n";
    }

    if (!load_vmaf_api())
        throw std::runtime_error("cannot load libvmaf-3.dll");
    VmafContext *ctx = nullptr;
    VmafConfiguration cfg{};
    cfg.log_level = VMAF_LOG_LEVEL_ERROR;
    cfg.n_threads = opt.threads;
    cfg.n_subsample = opt.subsample;
    cfg.cpumask = 0;
    cfg.gpumask = opt.gpu_off ? ~(uint64_t)0 : 0;
    int ret = g_vmaf.init(&ctx, cfg);
    if (ret != 0) throw std::runtime_error("vmaf_init failed: " + std::to_string(ret));

    VmafModel *model = nullptr;
    VmafModelConfig mcfg{};
    mcfg.name = nullptr;
    mcfg.flags = VMAF_MODEL_FLAGS_DEFAULT;
    std::string model_utf8 = to_utf8(opt.model);
    ret = g_vmaf.model_load_from_path(&model, &mcfg, model_utf8.c_str());
    if (ret != 0) {
        g_vmaf.close(ctx);
        throw std::runtime_error("model load failed: " + model_utf8 + " (" + std::to_string(ret) + ")");
    }
    ret = g_vmaf.use_features_from_model(ctx, model);
    if (ret != 0) {
        g_vmaf.model_destroy(model);
        g_vmaf.close(ctx);
        throw std::runtime_error("use_features_from_model failed: " + std::to_string(ret));
    }
    if (hdr_model) {
        ret = g_vmaf.set_input_colorimetry(ctx, &ref_color, &dist_color);
        if (ret != 0) {
            g_vmaf.model_destroy(model);
            g_vmaf.close(ctx);
            throw std::runtime_error("set_input_colorimetry failed: " + std::to_string(ret));
        }
    }

    FrameSource *ref_src = nullptr;
    FrameSource *dist_src = nullptr;
    std::vector<uint8_t> ref_buf, dist_buf;
    bool first_ready = false;
    try {
        if (opt.raw) {
            ref_src = new RawSource(opt.ref, out_w, out_h, bitdepth);
            dist_src = new RawSource(opt.dist, out_w, out_h, bitdepth);
        } else {
            // 核显低负载模式：硬件解码帧数=0 或解码器启动失败时自动回退软解，
            // 保证任何宿主 ffmpeg（哪怕没编译 hwaccel hook）都能出分。
            std::vector<std::wstring> candidates;
            if (opt.hwaccel == L"auto") {
                candidates = {L"qsv", L"d3d11va", L"none"};
            } else {
                candidates = {opt.hwaccel};
            }

            auto make_sources = [&](const std::wstring &hw) {
                std::wstring ref_cmd = build_ffmpeg_command(
                    ffmpeg, opt.ref, out_w, out_h, from_utf8(pix_fmt), opt.trim_start, opt.trim_dur,
                    ref_info.width != out_w || ref_info.height != out_h || bitdepth != ref_info.bitdepth,
                    hw);
                std::wstring dist_cmd = build_ffmpeg_command(
                    ffmpeg, opt.dist, out_w, out_h, from_utf8(pix_fmt), opt.trim_start, opt.trim_dur,
                    dist_info.width != out_w || dist_info.height != out_h || bitdepth != dist_info.bitdepth,
                    hw);
                ref_src = new PipeSource(ref_cmd, out_w, out_h, bitdepth);
                dist_src = new PipeSource(dist_cmd, out_w, out_h, bitdepth);
            };

            // 非软解候选先读第一帧探测可用性；探测产生的首帧交给主循环直接消费。
            for (size_t ci = 0; ci < candidates.size(); ++ci) {
                const std::wstring &hw = candidates[ci];
                make_sources(hw);
                if (hw == L"none") break;   // 软解兜底无需探测，主循环自然处理
                std::vector<uint8_t> rb, db;
                bool r1 = ref_src->read(rb);
                bool r2 = dist_src->read(db);
                if (r1 && r2) {
                    ref_buf = std::move(rb);
                    dist_buf = std::move(db);
                    first_ready = true;
                    break;
                }
                // 探测失败：清理本次源，尝试下一个候选
                ref_src->close();
                dist_src->close();
                delete ref_src; ref_src = nullptr;
                delete dist_src; dist_src = nullptr;
                std::cerr << "warning: --hwaccel " << to_utf8(hw)
                          << " unavailable, trying next decode path" << std::endl;
            }
        }

        unsigned index = 0;
        auto started = std::chrono::steady_clock::now();
        while (true) {
            if (first_ready) {
                first_ready = false;
            } else {
                bool r1 = ref_src->read(ref_buf);
                bool r2 = dist_src->read(dist_buf);
                if (!r1 && !r2) break;
                if (r1 != r2)
                    throw std::runtime_error("reference and distorted frame counts differ");
            }

            VmafPicture ref_pic{}, dist_pic{};
            // v1.0.16 model family is 8-bit; always feed 8-bit pictures.
            // 10-bit input is downconverted in copy_picture (sample >> 2).
            ret = g_vmaf.picture_alloc(&ref_pic, VMAF_PIX_FMT_YUV420P, 8u,
                                       (unsigned)out_w, (unsigned)out_h);
            if (ret != 0) throw std::runtime_error("picture_alloc(ref) failed");
            ret = g_vmaf.picture_alloc(&dist_pic, VMAF_PIX_FMT_YUV420P, 8u,
                                       (unsigned)out_w, (unsigned)out_h);
            if (ret != 0) {
                g_vmaf.picture_unref(&ref_pic);
                throw std::runtime_error("picture_alloc(dist) failed");
            }
            copy_picture(ref_pic, ref_buf, bitdepth);
            copy_picture(dist_pic, dist_buf, bitdepth);
            ret = g_vmaf.read_pictures(ctx, &ref_pic, &dist_pic, index);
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
        ret = g_vmaf.read_pictures(ctx, nullptr, nullptr, index);
        if (ret != 0) throw std::runtime_error("flush failed: " + std::to_string(ret));

        std::vector<double> scores;
        scores.reserve(index);
        for (unsigned i = 0; i < index; ++i) {
            double s = 0;
            ret = g_vmaf.score_at_index(ctx, model, &s, i);
            if (ret != 0) throw std::runtime_error("score_at_index(" + std::to_string(i) +
                                                   ") failed: " + std::to_string(ret));
            scores.push_back(s);
        }

        double mean = 0, mn = 0, mx = 0, hm = 0;
        ret = g_vmaf.score_pooled(ctx, model, VMAF_POOL_METHOD_MEAN, &mean, 0, index - 1);
        if (ret != 0) throw std::runtime_error("pooled mean failed");
        ret = g_vmaf.score_pooled(ctx, model, VMAF_POOL_METHOD_MIN, &mn, 0, index - 1);
        if (ret != 0) throw std::runtime_error("pooled min failed");
        ret = g_vmaf.score_pooled(ctx, model, VMAF_POOL_METHOD_MAX, &mx, 0, index - 1);
        if (ret != 0) throw std::runtime_error("pooled max failed");
        ret = g_vmaf.score_pooled(ctx, model, VMAF_POOL_METHOD_HARMONIC_MEAN, &hm, 0, index - 1);
        if (ret != 0) throw std::runtime_error("pooled harmonic_mean failed");

        if (!opt.json.empty()) {
            std::ofstream out(fs::path(opt.json), std::ios::binary);
            if (!out) throw std::runtime_error("cannot open JSON output");
            out << "{\n";
            out << "  \"version\": \"vmafx-score " << kVersion << "\",\n";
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
                  << ",\"mean\":" << std::fixed << std::setprecision(6) << mean
                  << ",\"min\":" << mn << ",\"max\":" << mx << ",\"harmonic_mean\":" << hm
                  << ",\"json\":\"" << json_escape(to_utf8(opt.json)) << "\"}" << std::endl;

        ref_src->close();
        dist_src->close();
        delete ref_src;
        delete dist_src;
        g_vmaf.model_destroy(model);
        g_vmaf.close(ctx);
        return 0;
    } catch (...) {
        if (ref_src) { ref_src->close(); delete ref_src; }
        if (dist_src) { dist_src->close(); delete dist_src; }
        g_vmaf.model_destroy(model);
        g_vmaf.close(ctx);
        throw;
    }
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
                  << "\",\"api\":\"libvmaf\",\"hdr\":true}" << std::endl;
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
        else if (a == L"--hwaccel") opt.hwaccel = need_value(i, argc, argv);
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
    try {
        return wmain_impl(argc, argv);
    } catch (const std::exception &e) {
        std::cout << "{\"event\":\"error\",\"message\":\"" << json_escape(e.what()) << "\"}" << std::endl;
        std::cerr << "vmafx-score: " << e.what() << "\n";
        return 1;
    }
}
