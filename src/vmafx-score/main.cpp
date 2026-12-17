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
#include "hdr_convert_ptx.h"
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

#if defined(VMAFX_ZEROCOPY_CUDA)
#include <libavutil/mastering_display_metadata.h>
#include <libavutil/hdr_dynamic_metadata.h>
#include <libavutil/dovi_meta.h>
#endif

#include <algorithm>
#include <cctype>
#include <cerrno>
#include <chrono>
#include <cwctype>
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
#include <thread>
#include <memory>
#include <utility>
#include <vector>

namespace fs = std::filesystem;

static const char *kVersion = "0.3.0";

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
    HANDLE job = nullptr;
    HANDLE read_pipe = nullptr;
    HANDLE stderr_pipe = nullptr;
    std::shared_ptr<std::string> stderr_capture;
    std::thread stderr_thread;
    std::string stderr_text;
    DWORD exit_code = 0;
    bool finished = false;
    ChildProcess() = default;
    ChildProcess(const ChildProcess &) = delete;
    ChildProcess &operator=(const ChildProcess &) = delete;
    ChildProcess(ChildProcess &&other) noexcept;
    ChildProcess &operator=(ChildProcess &&other) noexcept;
    ~ChildProcess();
    void swap(ChildProcess &other) noexcept;
};

static constexpr size_t kMaxCapturedStderr = 64 * 1024;

static void drain_stderr(HANDLE pipe, const std::shared_ptr<std::string> &capture)
{
    char buf[4096];
    for (;;) {
        DWORD n = 0;
        if (!ReadFile(pipe, buf, sizeof(buf), &n, nullptr) || n == 0) break;
        if (capture->size() + n > kMaxCapturedStderr)
            capture->erase(0, capture->size() + n - kMaxCapturedStderr);
        capture->append(buf, n);
    }
}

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

    HANDLE stderr_read = nullptr, stderr_write = nullptr;
    if (!CreatePipe(&stderr_read, &stderr_write, &sa, 0)) {
        DWORD e = GetLastError();
        CloseHandle(stdout_read);
        CloseHandle(stdout_write);
        throw std::runtime_error("CreatePipe(stderr) failed (GetLastError=" +
                                 std::to_string(e) + ")");
    }
    SetHandleInformation(stderr_read, HANDLE_FLAG_INHERIT, 0);

    STARTUPINFOW si{};
    si.cb = sizeof(si);
    si.dwFlags = STARTF_USESTDHANDLES;
    si.hStdOutput = stdout_write;
    si.hStdError = stderr_write;
    si.hStdInput = nullptr;

    PROCESS_INFORMATION pi{};
    std::vector<wchar_t> cmd(command.begin(), command.end());
    cmd.push_back(0);
    cp.job = CreateJobObjectW(nullptr, nullptr);
    JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits{};
    limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
    if (!cp.job || !SetInformationJobObject(cp.job, JobObjectExtendedLimitInformation, &limits, sizeof(limits))) {
        CloseHandle(stdout_read);
        CloseHandle(stdout_write);
        CloseHandle(stderr_read);
        CloseHandle(stderr_write);
        throw std::runtime_error("cannot create child process job");
    }
    BOOL ok = CreateProcessW(nullptr, cmd.data(), nullptr, nullptr, TRUE,
                             CREATE_NO_WINDOW | CREATE_SUSPENDED, nullptr, nullptr, &si, &pi);
    CloseHandle(stdout_write);
    CloseHandle(stderr_write);
    if (!ok) {
        CloseHandle(stdout_read);
        CloseHandle(stderr_read);
        throw std::runtime_error("CreateProcessW failed: " + to_utf8(command));
    }
    cp.process = pi.hProcess;
    cp.read_pipe = stdout_read;
    cp.stderr_pipe = stderr_read;
    if (!AssignProcessToJobObject(cp.job, cp.process)) {
        TerminateProcess(cp.process, 124);
        CloseHandle(pi.hThread);
        throw std::runtime_error("cannot assign child process to cleanup job");
    }
    if (ResumeThread(pi.hThread) == (DWORD)-1) {
        CloseHandle(pi.hThread);
        throw std::runtime_error("cannot resume child process");
    }
    CloseHandle(pi.hThread);
    cp.stderr_capture = std::make_shared<std::string>();
    const HANDLE drain_handle = cp.stderr_pipe;
    const auto capture = cp.stderr_capture;
    cp.stderr_thread = std::thread([drain_handle, capture] { drain_stderr(drain_handle, capture); });
    return cp;
}

enum class ExactReadResult { Complete, Eof, Truncated, Error };

static ExactReadResult read_frame(HANDLE h, void *buf, size_t size, DWORD &error)
{
    uint8_t *p = (uint8_t *)buf;
    size_t got = 0;
    while (got < size) {
        DWORD n = 0;
        BOOL ok = ReadFile(h, p + got, (DWORD)(size - got), &n, nullptr);
        if (!ok) {
            error = GetLastError();
            if (error == ERROR_BROKEN_PIPE || error == ERROR_HANDLE_EOF)
                return got == 0 ? ExactReadResult::Eof : ExactReadResult::Truncated;
            return ExactReadResult::Error;
        }
        if (n == 0) return got == 0 ? ExactReadResult::Eof : ExactReadResult::Truncated;
        got += n;
    }
    return ExactReadResult::Complete;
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
    if (cp.finished) return;
    if (cp.process) {
        DWORD wr = wait ? WaitForSingleObject(cp.process, 10000) : WAIT_TIMEOUT;
        if (wr != WAIT_OBJECT_0) {
            TerminateProcess(cp.process, 124);
            if (cp.job) {
                CloseHandle(cp.job);
                cp.job = nullptr;
            }
            WaitForSingleObject(cp.process, 5000);
        }
        if (!GetExitCodeProcess(cp.process, &cp.exit_code))
            cp.exit_code = STILL_ACTIVE;
    }
    if (cp.job) {
        CloseHandle(cp.job);
        cp.job = nullptr;
    }
    if (cp.read_pipe) {
        CloseHandle(cp.read_pipe);
        cp.read_pipe = nullptr;
    }
    if (cp.stderr_thread.joinable()) cp.stderr_thread.join();
    if (cp.stderr_capture) cp.stderr_text = *cp.stderr_capture;
    if (cp.stderr_pipe) {
        CloseHandle(cp.stderr_pipe);
        cp.stderr_pipe = nullptr;
    }
    if (cp.process) {
        CloseHandle(cp.process);
        cp.process = nullptr;
    }
    cp.finished = true;
}

static void terminate_process(ChildProcess &cp)
{
    finish_process(cp, false);
}

ChildProcess::~ChildProcess() { terminate_process(*this); }
ChildProcess::ChildProcess(ChildProcess &&other) noexcept { swap(other); }
ChildProcess &ChildProcess::operator=(ChildProcess &&other) noexcept
{
    if (this != &other) { terminate_process(*this); swap(other); }
    return *this;
}
void ChildProcess::swap(ChildProcess &other) noexcept
{
    std::swap(process, other.process);
    std::swap(job, other.job);
    std::swap(read_pipe, other.read_pipe);
    std::swap(stderr_pipe, other.stderr_pipe);
    std::swap(stderr_capture, other.stderr_capture);
    stderr_thread.swap(other.stderr_thread);
    stderr_text.swap(other.stderr_text);
    std::swap(exit_code, other.exit_code);
    std::swap(finished, other.finished);
}

static std::string run_capture(const std::wstring &command, DWORD &exit_code)
{
    ChildProcess cp = start_process(command, L"probe");
    std::string out = read_all(cp.read_pipe);
    finish_process(cp);
    exit_code = cp.exit_code;
    if (exit_code != 0) {
        throw std::runtime_error("ffprobe failed (" + std::to_string(exit_code) + "): " + cp.stderr_text);
    }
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
    std::string codec_name;
    std::string format_name;
    long long nb_frames = 0;
    bool is_image = false;
    bool animated = false;
    bool is_rgb = false;
};

static std::string ascii_lower(std::string s)
{
    std::transform(s.begin(), s.end(), s.begin(),
                   [](unsigned char c) { return (char)std::tolower(c); });
    return s;
}

static std::wstring lower_extension(const std::wstring &path)
{
    std::wstring ext = fs::path(path).extension().wstring();
    std::transform(ext.begin(), ext.end(), ext.begin(),
                   [](wchar_t c) { return (wchar_t)std::towlower(c); });
    return ext;
}

static bool is_image_path(const std::wstring &path)
{
    static const wchar_t *const extensions[] = {
        L".avif", L".avifs", L".jxl", L".jpg", L".jpeg", L".jpe", L".jfif",
        L".png", L".apng", L".webp", L".bmp", L".dib", L".tif", L".tiff",
        L".gif", L".heic", L".heif", L".hif", L".jp2", L".j2k", L".j2c",
        L".jpx", L".jpf", L".ico", L".tga", L".exr", L".hdr", L".pfm", L".qoi",
    };
    const std::wstring ext = lower_extension(path);
    for (const wchar_t *candidate : extensions) {
        if (ext == candidate) return true;
    }
    return false;
}

static bool is_rgb_pix_fmt(const std::string &pix_fmt)
{
    const std::string p = ascii_lower(pix_fmt);
    return p.rfind("rgb", 0) == 0 || p.rfind("bgr", 0) == 0 || p.rfind("argb", 0) == 0 ||
           p.rfind("abgr", 0) == 0 || p.rfind("0rgb", 0) == 0 || p.rfind("0bgr", 0) == 0 ||
           p.find("gbr") != std::string::npos || p.find("gbrap") != std::string::npos ||
           p == "pal8" || p == "pal" || p.rfind("gray", 0) == 0 || p.rfind("ya", 0) == 0 ||
           p == "monob" || p == "monow";
}

static bool is_xyb_pix_fmt(const std::string &pix_fmt)
{
    return ascii_lower(pix_fmt).find("xyb") != std::string::npos;
}

static bool has_alpha_pix_fmt(const std::string &pix_fmt)
{
    const std::string p = ascii_lower(pix_fmt);
    return p.find("rgba") != std::string::npos || p.find("bgra") != std::string::npos ||
           p.find("argb") != std::string::npos || p.find("abgr") != std::string::npos ||
           p.find("gbrap") != std::string::npos || p.rfind("ya", 0) == 0;
}

// zscale accepts RGB, YUV and some grey layouts, but not palette or every
// grey/alpha spelling.  Expanding these to packed RGB before the colour
// transform keeps a paletted PNG from being read as if its indices were YUV.
static bool needs_rgb_expand(const std::string &pix_fmt)
{
    const std::string p = ascii_lower(pix_fmt);
    return p == "pal8" || p == "pal" || p.rfind("gray", 0) == 0 || p.rfind("ya", 0) == 0 ||
           p == "monob" || p == "monow" || (is_rgb_pix_fmt(p) && has_alpha_pix_fmt(p));
}

static bool is_high_bit_pix_fmt(const std::string &pix_fmt)
{
    const std::string p = ascii_lower(pix_fmt);
    return p.find("10") != std::string::npos || p.find("12") != std::string::npos ||
           p.find("14") != std::string::npos || p.find("16") != std::string::npos;
}

static bool is_image_format(const std::string &format_name)
{
    const std::string f = ascii_lower(format_name);
    return f.find("avif") != std::string::npos || f.find("jpegxl") != std::string::npos ||
           f.find("jxl") != std::string::npos || f.find("png_pipe") != std::string::npos ||
           f.find("jpeg_pipe") != std::string::npos || f.find("webp_pipe") != std::string::npos ||
           f.find("gif") != std::string::npos || f.find("bmp_pipe") != std::string::npos ||
           f.find("tiff_pipe") != std::string::npos || f.find("image2") != std::string::npos;
}

static bool is_hdr_transfer_name(const std::string &trc)
{
    const std::string t = ascii_lower(trc);
    return t == "smpte2084" || t == "pq" || t == "arib-std-b67" || t == "hlg";
}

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
        L"codec_name,color_range,color_primaries,color_transfer,color_space"
        L":format=format_name "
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
        else if (k == "codec_name") vi.codec_name = v;
        else if (k == "format_name") vi.format_name = v;
        else if (k == "color_range") vi.color_range = v;
        else if (k == "color_primaries") vi.color_primaries = v;
        else if (k == "color_transfer") vi.color_transfer = v;
        else if (k == "color_space") vi.color_space = v;
    }
    if (vi.pix_fmt.find("10") != std::string::npos) vi.bitdepth = 10;
    else if (vi.pix_fmt.find("12") != std::string::npos) vi.bitdepth = 12;
    else vi.bitdepth = 8;
    vi.is_rgb = is_rgb_pix_fmt(vi.pix_fmt);
    vi.is_image = is_image_path(path) || is_image_format(vi.format_name);
    vi.animated = vi.is_image && vi.nb_frames > 1;
    if (vi.width <= 0 || vi.height <= 0)
        throw std::runtime_error("ffprobe returned no video dimensions");
    return vi;
}

// ---------------------------------------------------------------------------
// Still-image HDR metadata
//
// A still image has no frame side data once it is turned into a rawvideo pipe.
// ffprobe can still show the static HDR side data that the demuxer/decoder
// attached (mastering display, content light, DoVi configuration), and AVIF,
// HEIC and PNG commonly carry the same values in mDCv/cLLi chunks or boxes.
// This report is informational: HDR-VMAF scores PQ pixels, not metadata.
// ---------------------------------------------------------------------------

struct ImageHdrMetadata {
    bool available = false;
    std::string error;
    bool has_mastering = false;
    bool has_mastering_primaries = false;
    bool has_mastering_luminance = false;
    double primaries[8] = {};
    double min_luminance = 0.0;
    double max_luminance = 0.0;
    bool has_cll = false;
    unsigned max_cll = 0;
    unsigned max_fall = 0;
    bool has_dovi = false;
    int dovi_profile = 0;
    int dovi_level = 0;
    bool dovi_bl = false;
    bool dovi_el = false;
    bool has_hdr10plus = false;
    double hdr10_target_max = 0.0;

    bool any() const
    {
        return has_mastering || has_cll || has_dovi || has_hdr10plus;
    }
};

static std::string trim_ascii(std::string s)
{
    size_t first = 0;
    while (first < s.size() && (s[first] == ' ' || s[first] == '\t')) ++first;
    size_t last = s.size();
    while (last > first && (s[last - 1] == ' ' || s[last - 1] == '\t' || s[last - 1] == '\r'))
        --last;
    return s.substr(first, last - first);
}

static std::string unquote_ffprobe_value(std::string s)
{
    s = trim_ascii(std::move(s));
    if (s.size() >= 2 && s.front() == '"' && s.back() == '"')
        return s.substr(1, s.size() - 2);
    return s;
}

static bool parse_ffprobe_number(const std::string &text, double &out)
{
    const std::string s = unquote_ffprobe_value(text);
    const auto slash = s.find('/');
    try {
        if (slash == std::string::npos) {
            out = std::stod(s);
        } else {
            const double a = std::stod(s.substr(0, slash));
            const double b = std::stod(s.substr(slash + 1));
            if (b == 0.0) return false;
            out = a / b;
        }
        return true;
    } catch (...) {
        return false;
    }
}

static bool parse_ffprobe_uint(const std::string &text, unsigned &out)
{
    const std::string s = unquote_ffprobe_value(text);
    try {
        out = (unsigned)std::stoul(s);
        return true;
    } catch (...) {
        return false;
    }
}

static void parse_ffprobe_side_data_flat(const std::string &flat, ImageHdrMetadata &m)
{
    std::istringstream in(flat);
    std::string line;
    std::string current_type;
    while (std::getline(in, line)) {
        if (!line.empty() && line.back() == '\r') line.pop_back();
        const auto eq = line.find('=');
        if (eq == std::string::npos) continue;
        const std::string key = line.substr(0, eq);
        if (key.find(".side_data.") == std::string::npos) continue;
        const std::string leaf = key.substr(key.rfind('.') + 1);
        const std::string value = line.substr(eq + 1);
        if (leaf == "side_data_type") {
            current_type = unquote_ffprobe_value(value);
            const std::string type = ascii_lower(current_type);
            if (type.find("mastering display metadata") != std::string::npos)
                m.has_mastering = true;
            else if (type.find("content light level metadata") != std::string::npos)
                m.has_cll = true;
            else if (type.find("dovi") != std::string::npos ||
                     type.find("dolby vision") != std::string::npos)
                m.has_dovi = true;
            else if (type.find("hdr10+") != std::string::npos ||
                     type.find("smpte2094-40") != std::string::npos)
                m.has_hdr10plus = true;
            continue;
        }
        const std::string type = ascii_lower(current_type);
        if (type.find("mastering display metadata") != std::string::npos) {
            double v = 0.0;
            if (leaf == "red_x") m.primaries[0] = parse_ffprobe_number(value, v) ? v : 0.0;
            else if (leaf == "red_y") m.primaries[1] = parse_ffprobe_number(value, v) ? v : 0.0;
            else if (leaf == "green_x") m.primaries[2] = parse_ffprobe_number(value, v) ? v : 0.0;
            else if (leaf == "green_y") m.primaries[3] = parse_ffprobe_number(value, v) ? v : 0.0;
            else if (leaf == "blue_x") m.primaries[4] = parse_ffprobe_number(value, v) ? v : 0.0;
            else if (leaf == "blue_y") m.primaries[5] = parse_ffprobe_number(value, v) ? v : 0.0;
            else if (leaf == "white_point_x") m.primaries[6] = parse_ffprobe_number(value, v) ? v : 0.0;
            else if (leaf == "white_point_y") m.primaries[7] = parse_ffprobe_number(value, v) ? v : 0.0;
            else if (leaf == "min_luminance") {
                if (parse_ffprobe_number(value, v)) { m.min_luminance = v; m.has_mastering_luminance = true; }
            } else if (leaf == "max_luminance") {
                if (parse_ffprobe_number(value, v)) { m.max_luminance = v; m.has_mastering_luminance = true; }
            }
            if (leaf == "red_x" || leaf == "red_y" || leaf == "green_x" || leaf == "green_y" ||
                leaf == "blue_x" || leaf == "blue_y" || leaf == "white_point_x" || leaf == "white_point_y")
                m.has_mastering_primaries = true;
        } else if (type.find("content light level metadata") != std::string::npos) {
            unsigned v = 0;
            if (leaf == "max_content" && parse_ffprobe_uint(value, v)) m.max_cll = v;
            else if (leaf == "max_average" && parse_ffprobe_uint(value, v)) m.max_fall = v;
        } else if (type.find("dovi") != std::string::npos ||
                   type.find("dolby vision") != std::string::npos) {
            unsigned v = 0;
            if (leaf == "dv_profile" && parse_ffprobe_uint(value, v)) m.dovi_profile = (int)v;
            else if (leaf == "dv_level" && parse_ffprobe_uint(value, v)) m.dovi_level = (int)v;
            else if (leaf == "bl_present_flag" && parse_ffprobe_uint(value, v)) m.dovi_bl = v != 0;
            else if (leaf == "el_present_flag" && parse_ffprobe_uint(value, v)) m.dovi_el = v != 0;
        } else if (type.find("hdr10+") != std::string::npos ||
                   type.find("smpte2094-40") != std::string::npos) {
            double v = 0.0;
            if (leaf == "targeted_system_display_maximum_luminance" &&
                parse_ffprobe_number(value, v))
                m.hdr10_target_max = v;
        }
    }
}

static uint32_t read_be32(const uint8_t *p)
{
    return ((uint32_t)p[0] << 24) | ((uint32_t)p[1] << 16) | ((uint32_t)p[2] << 8) | p[3];
}

static uint16_t read_be16(const uint8_t *p)
{
    return (uint16_t)(((uint16_t)p[0] << 8) | p[1]);
}

static void parse_mdcv_payload(const uint8_t *p, size_t n, ImageHdrMetadata &m)
{
    if (n < 24) return;
    for (int i = 0; i < 8; ++i) m.primaries[i] = read_be16(p + i * 2) / 50000.0;
    m.max_luminance = read_be32(p + 16) / 10000.0;
    m.min_luminance = read_be32(p + 20) / 10000.0;
    m.has_mastering = true;
    m.has_mastering_primaries = true;
    m.has_mastering_luminance = true;
}

static void parse_clli_payload(const uint8_t *p, size_t n, ImageHdrMetadata &m)
{
    if (n < 4) return;
    m.max_cll = read_be16(p);
    m.max_fall = read_be16(p + 2);
    m.has_cll = true;
}

static void parse_dovi_config_payload(const uint8_t *p, size_t n, ImageHdrMetadata &m)
{
    if (n < 4) return;
    m.has_dovi = true;
    m.dovi_profile = p[2] >> 1;
    m.dovi_level = (int)(((p[2] & 1) << 5) | (p[3] >> 3));
    m.dovi_bl = (p[3] & 1) != 0;
    m.dovi_el = (p[3] & 2) != 0;
}

static bool read_binary_file(const std::wstring &path, std::vector<uint8_t> &data, std::string &error)
{
    std::ifstream in(fs::path(path), std::ios::binary);
    if (!in) {
        error = "cannot open image for container HDR metadata";
        return false;
    }
    in.seekg(0, std::ios::end);
    const std::streamoff size = in.tellg();
    if (size <= 0) {
        error = "empty image";
        return false;
    }
    in.seekg(0, std::ios::beg);
    data.resize((size_t)size);
    in.read((char *)data.data(), size);
    if (in.gcount() != size) {
        error = "short read while scanning image metadata";
        return false;
    }
    return true;
}

static void scan_png_hdr_chunks(const std::vector<uint8_t> &data, ImageHdrMetadata &m)
{
    static const uint8_t signature[] = {0x89, 'P', 'N', 'G', '\r', '\n', 0x1a, '\n'};
    if (data.size() < sizeof(signature) ||
        std::memcmp(data.data(), signature, sizeof(signature)) != 0)
        return;
    size_t pos = sizeof(signature);
    while (pos + 12 <= data.size()) {
        const uint32_t length = read_be32(data.data() + pos);
        if (length > data.size() - pos - 12) break;
        const char *type = (const char *)data.data() + pos + 4;
        const uint8_t *payload = data.data() + pos + 8;
        if (std::memcmp(type, "mDCv", 4) == 0 || std::memcmp(type, "mdcv", 4) == 0)
            parse_mdcv_payload(payload, length, m);
        else if (std::memcmp(type, "cLLi", 4) == 0 || std::memcmp(type, "clli", 4) == 0)
            parse_clli_payload(payload, length, m);
        pos += 12 + (size_t)length;
    }
}

static void scan_isobmff_hdr_boxes(const std::vector<uint8_t> &data, ImageHdrMetadata &m)
{
    for (size_t pos = 4; pos + 4 <= data.size(); ++pos) {
        const uint32_t box_size = read_be32(data.data() + pos - 4);
        if (box_size < 8 || box_size > data.size() - (pos - 4)) continue;
        const uint8_t *payload = data.data() + pos + 4;
        const size_t payload_size = (size_t)box_size - 8;
        if (std::memcmp(data.data() + pos, "mdcv", 4) == 0 ||
            std::memcmp(data.data() + pos, "mDCv", 4) == 0)
            parse_mdcv_payload(payload, payload_size, m);
        else if (std::memcmp(data.data() + pos, "clli", 4) == 0 ||
                 std::memcmp(data.data() + pos, "cLLi", 4) == 0)
            parse_clli_payload(payload, payload_size, m);
        else if (std::memcmp(data.data() + pos, "dvcC", 4) == 0 ||
                 std::memcmp(data.data() + pos, "dvvC", 4) == 0)
            parse_dovi_config_payload(payload, payload_size, m);
    }
}

static ImageHdrMetadata probe_image_hdr_metadata(const std::wstring &ffprobe,
                                                 const std::wstring &path)
{
    ImageHdrMetadata m;
    const std::wstring cmd = quote_arg(ffprobe) +
        L" -v error -select_streams v:0 -show_frames -show_streams"
        L" -show_entries stream=side_data_list:frame=side_data_list -of flat " +
        quote_arg(path);
    DWORD code = 0;
    try {
        parse_ffprobe_side_data_flat(run_capture(cmd, code), m);
        m.available = true;
    } catch (const std::exception &e) {
        m.error = e.what();
    }

    std::vector<uint8_t> data;
    std::string scan_error;
    if (read_binary_file(path, data, scan_error)) {
        scan_png_hdr_chunks(data, m);
        scan_isobmff_hdr_boxes(data, m);
        if (m.any()) m.available = true;
    } else if (m.error.empty()) {
        m.error = scan_error;
    }
    return m;
}

struct DoviProbe {
    bool present = false;
    int profile = 0;
    int level = 0;
    bool bl = false;
    bool el = false;
};

static DoviProbe parse_dovi_probe_flat(const std::string &flat)
{
    DoviProbe d;
    std::istringstream in(flat);
    std::string line;
    while (std::getline(in, line)) {
        if (!line.empty() && line.back() == '\r') line.pop_back();
        const auto eq = line.find('=');
        if (eq == std::string::npos) continue;
        const std::string key = line.substr(0, eq);
        if (key.find(".side_data.") == std::string::npos) continue;
        const std::string leaf = key.substr(key.rfind('.') + 1);
        const std::string value = line.substr(eq + 1);
        unsigned v = 0;
        if (leaf == "side_data_type") {
            const std::string type = ascii_lower(unquote_ffprobe_value(value));
            if (type.find("dovi") != std::string::npos ||
                type.find("dolby vision") != std::string::npos)
                d.present = true;
        } else if (leaf == "dv_profile") {
            if (parse_ffprobe_uint(value, v)) { d.present = true; d.profile = (int)v; }
        } else if (leaf == "dv_level") {
            if (parse_ffprobe_uint(value, v)) { d.present = true; d.level = (int)v; }
        } else if (leaf == "bl_present_flag" || leaf == "dv_bl_present_flag") {
            if (parse_ffprobe_uint(value, v)) { d.present = true; d.bl = v != 0; }
        } else if (leaf == "el_present_flag" || leaf == "dv_el_present_flag") {
            if (parse_ffprobe_uint(value, v)) { d.present = true; d.el = v != 0; }
        }
    }
    return d;
}

// Fast probe used only when HDR base mode is active.  Stream side data is
// normally enough for MP4/MKV; the one-frame fallback covers containers that
// only expose the RPU header after decoding.
static DoviProbe probe_dovi_profile(const std::wstring &ffprobe, const std::wstring &path)
{
    const std::wstring base = quote_arg(ffprobe) +
        L" -v error -select_streams v:0 ";
    try {
        DWORD code = 0;
        DoviProbe d = parse_dovi_probe_flat(run_capture(
            base + L"-show_streams -show_entries stream=side_data_list -of flat " +
                quote_arg(path), code));
        if (d.present) return d;
    } catch (...) {
    }
    try {
        DWORD code = 0;
        return parse_dovi_probe_flat(run_capture(
            base + L"-read_intervals %+#1 -show_frames"
                   L" -show_entries frame=side_data_list -of flat " +
                quote_arg(path), code));
    } catch (...) {
        return {};
    }
}

static void reject_dovi_profile5(int profile, const char *side)
{
    if (profile != 5) return;
    throw std::runtime_error(
        std::string("Dolby Vision profile 5 has no HDR10 base layer; ") + side +
        " cannot be tested as a basic HDR10 stream. Use a profile 7/8 HDR10-compatible "
        "source or a plain HDR10 encode.");
}

struct ImageHdrSummary {
    bool available = false;
    bool any = false;
    bool presence_mismatch = false;
    double error = 0.0;
    double score = 100.0;
    double static_error = 0.0;
    double dovi_error = 0.0;
    double hdr10plus_error = 0.0;
    bool has_static = false;
    bool has_dovi = false;
    bool has_hdr10plus = false;

    unsigned frames_with_metadata() const { return any ? 1u : 0u; }
    unsigned dovi_frames() const { return (any && (has_dovi)) ? 1u : 0u; }
    unsigned hdr10plus_frames() const { return (any && has_hdr10plus) ? 1u : 0u; }
};

static double image_hdr_pq_nits(double nits)
{
    if (!(nits > 0.0)) return 0.0;
    const double y = std::pow(std::min(nits, 10000.0) / 10000.0, 0.1593017578125);
    return std::pow((0.8359375 + 18.8515625 * y) / (1.0 + 18.6875 * y), 78.84375);
}

static double image_hdr_abs(double a, double b) { return std::abs(a - b); }

static double image_mastering_error(const ImageHdrMetadata &a, const ImageHdrMetadata &b)
{
    if (!a.has_mastering && !b.has_mastering) return 0.0;
    if (a.has_mastering != b.has_mastering) return 1.0;
    double sum = 0.0;
    int n = 0;
    if (a.has_mastering_luminance && b.has_mastering_luminance) {
        sum += image_hdr_abs(image_hdr_pq_nits(a.max_luminance), image_hdr_pq_nits(b.max_luminance));
        sum += image_hdr_abs(image_hdr_pq_nits(a.min_luminance), image_hdr_pq_nits(b.min_luminance));
        n += 2;
    } else if (a.has_mastering_luminance != b.has_mastering_luminance) {
        sum += 1.0;
        ++n;
    }
    if (a.has_mastering_primaries && b.has_mastering_primaries) {
        double pd = 0.0;
        for (int i = 0; i < 8; ++i) pd = std::max(pd, image_hdr_abs(a.primaries[i], b.primaries[i]));
        sum += std::min(pd / 0.2, 1.0);
        ++n;
    } else if (a.has_mastering_primaries != b.has_mastering_primaries) {
        sum += 1.0;
        ++n;
    }
    return n ? sum / n : 1.0;
}

static double image_cll_error(const ImageHdrMetadata &a, const ImageHdrMetadata &b)
{
    if (!a.has_cll && !b.has_cll) return 0.0;
    if (a.has_cll != b.has_cll) return 1.0;
    const double d = std::max(image_hdr_abs(a.max_cll, b.max_cll) / 1000.0,
                              image_hdr_abs(a.max_fall, b.max_fall) / 1000.0);
    return std::min(d, 1.0);
}

static ImageHdrSummary summarize_image_hdr(const ImageHdrMetadata &ref,
                                           const ImageHdrMetadata &dist)
{
    ImageHdrSummary s;
    s.available = ref.available || dist.available;
    s.any = ref.any() || dist.any();
    s.presence_mismatch =
        (ref.has_mastering != dist.has_mastering) || (ref.has_cll != dist.has_cll) ||
        (ref.has_dovi != dist.has_dovi) || (ref.has_hdr10plus != dist.has_hdr10plus);
    s.has_static = ref.has_mastering || ref.has_cll || dist.has_mastering || dist.has_cll;
    s.has_dovi = ref.has_dovi || dist.has_dovi;
    s.has_hdr10plus = ref.has_hdr10plus || dist.has_hdr10plus;

    double sum = 0.0;
    int n = 0;
    if (s.has_static) {
        s.static_error = std::max(image_mastering_error(ref, dist), image_cll_error(ref, dist));
        sum += s.static_error;
        ++n;
    }
    if (s.has_dovi) {
        if (ref.has_dovi != dist.has_dovi) s.dovi_error = 1.0;
        else {
            s.dovi_error = 0.0;
            if (ref.dovi_profile != dist.dovi_profile) s.dovi_error += 0.6;
            if (ref.dovi_level != dist.dovi_level) s.dovi_error += 0.2;
            if (ref.dovi_bl != dist.dovi_bl) s.dovi_error += 0.1;
            if (ref.dovi_el != dist.dovi_el) s.dovi_error += 0.1;
            s.dovi_error = std::min(s.dovi_error, 1.0);
        }
        sum += s.dovi_error;
        ++n;
    }
    if (s.has_hdr10plus) {
        if (ref.has_hdr10plus != dist.has_hdr10plus) s.hdr10plus_error = 1.0;
        else if (ref.hdr10_target_max > 0.0 && dist.hdr10_target_max > 0.0)
            s.hdr10plus_error = std::min(
                image_hdr_abs(ref.hdr10_target_max, dist.hdr10_target_max) / 1000.0, 1.0);
        sum += s.hdr10plus_error;
        ++n;
    }
    s.error = n ? sum / n : 0.0;
    s.score = 100.0 * (1.0 - std::min(std::max(s.error, 0.0), 1.0));
    return s;
}

// ---------------------------------------------------------------------------
// Frame sources
// ---------------------------------------------------------------------------

struct FrameSource {
    int width = 0;
    int height = 0;
    int bitdepth = 8;
    virtual ~FrameSource() = default;
    enum class ReadResult { Frame, Eof };
    virtual ReadResult read(std::vector<uint8_t> &frame) = 0;
    virtual void close(bool abort = false) { (void)abort; }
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
    ReadResult read(std::vector<uint8_t> &frame) override
    {
        frame.resize(frame_size());
        file.read((char *)frame.data(), (std::streamsize)frame.size());
        if (file.gcount() == (std::streamsize)frame.size()) return ReadResult::Frame;
        if (file.gcount() == 0 && file.eof()) return ReadResult::Eof;
        throw std::runtime_error("truncated raw input frame");
    }
};

struct DecodeFailure : std::runtime_error {
    unsigned decoded_frames;
    explicit DecodeFailure(const std::string &message, unsigned frames = 0)
        : std::runtime_error(message), decoded_frames(frames) {}
};

enum class HwAccel { None, Qsv, D3d11va };

struct PipeSource : FrameSource {
    ChildProcess cp;
    std::wstring cmd;
    PipeSource(const std::wstring &command, int w, int h, int bpc)
    {
        width = w; height = h; bitdepth = bpc;
        cmd = command;
        try {
            cp = start_process(command, L"ffmpeg");
        } catch (const std::exception &e) {
            throw DecodeFailure(std::string("cannot start ffmpeg decoder: ") + e.what());
        }
    }
    ReadResult read(std::vector<uint8_t> &frame) override
    {
        frame.resize(frame_size());
        DWORD error = 0;
        const ExactReadResult result = read_frame(cp.read_pipe, frame.data(), frame.size(), error);
        if (result == ExactReadResult::Complete) return ReadResult::Frame;
        if (result == ExactReadResult::Eof) return ReadResult::Eof;
        if (result == ExactReadResult::Truncated)
            throw DecodeFailure("ffmpeg produced a truncated rawvideo frame");
        throw DecodeFailure("ffmpeg stdout read failed (GetLastError=" + std::to_string(error) + ")");
    }
    void close(bool abort = false) override
    {
        if (!cp.finished) {
            finish_process(cp, !abort);
            if (!abort && cp.exit_code != 0) {
                std::string detail = cp.stderr_text.empty() ? "" : ": " + cp.stderr_text;
                throw DecodeFailure("ffmpeg exited " + std::to_string(cp.exit_code) + detail);
            }
        }
    }
};

static std::wstring build_ffmpeg_command(const std::wstring &ffmpeg, const std::wstring &input,
                                         const VideoInfo &info, int out_w, int out_h,
                                         const std::wstring &pix_fmt,
                                         const std::wstring &trim_start, const std::wstring &trim_dur,
                                         bool do_scale, HwAccel hwaccel)
{
    std::wstring cmd = quote_arg(ffmpeg) + L" -hide_banner -loglevel error -nostdin -xerror";
    if (hwaccel == HwAccel::Qsv) {
        cmd += L" -init_hw_device d3d11va=intel:,vendor_id=0x8086";
        cmd += L" -init_hw_device qsv=qsv@intel -hwaccel qsv -hwaccel_device qsv"
               L" -hwaccel_output_format qsv";
    } else if (hwaccel == HwAccel::D3d11va) {
        cmd += L" -init_hw_device d3d11va=intel:,vendor_id=0x8086"
               L" -hwaccel d3d11va -hwaccel_device intel"
               L" -hwaccel_output_format d3d11";
    }
    if (!trim_start.empty() && trim_start != L"0") cmd += L" -ss " + trim_start;
    if (!trim_dur.empty() && trim_dur != L"0") cmd += L" -t " + trim_dur;
    cmd += L" -i " + quote_arg(input);
    cmd += L" -map 0:v:0 -an -sn -dn -vf ";
    std::wstring filter;
    if (hwaccel != HwAccel::None)
        filter = info.bitdepth > 8 ? L"hwdownload,format=p010le" : L"hwdownload,format=nv12";
    else
        filter = L"setpts=PTS-STARTPTS";
    if (do_scale) {
        filter += L",scale=" + std::to_wstring(out_w) + L":" + std::to_wstring(out_h) +
                  L":flags=bicubic";
    }
    filter += L",format=" + pix_fmt;
    cmd += quote_arg(filter);
    cmd += L" -fps_mode passthrough -f rawvideo -pix_fmt " + pix_fmt + L" pipe:1";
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

static std::string json_string_after(const std::string &json, const char *key, size_t start)
{
    const std::string needle = std::string("\"") + key + "\"";
    const size_t at = json.find(needle, start);
    if (at == std::string::npos) return {};
    const size_t colon = json.find(':', at + needle.size());
    if (colon == std::string::npos) return {};
    size_t p = json.find('"', colon + 1);
    if (p == std::string::npos) return {};
    const size_t end = json.find('"', p + 1);
    if (end == std::string::npos) return {};
    return json.substr(p + 1, end - p - 1);
}

// The colour and geometry of a model's conversion_target.  Returns false when
// the model names a target this scorer's CUDA HDR converter does not implement.
static bool model_hdr_target(const std::string &json, VmafxFrameDesc &desc)
{
    const size_t target = json.find("\"conversion_target\"");
    if (target == std::string::npos) return false;
    const size_t colorspace = json.find("\"colorspace\"", target);
    if (colorspace == std::string::npos) return false;

    const std::string range = json_string_after(json, "range", colorspace);
    const std::string primaries = json_string_after(json, "primaries", colorspace);
    const std::string trc = json_string_after(json, "trc", colorspace);
    const std::string matrix = json_string_after(json, "matrix", colorspace);
    const std::string pixel_format = json_string_after(json, "pixel_format", target);

    if (range != "limited" || primaries != "bt2020" || trc != "smpte2084" ||
        matrix != "ictcp" || pixel_format != "420")
        return false;

    desc = VMAFX_FRAME_DESC_INIT;
    desc.pix_fmt = VMAFX_PIXEL_FORMAT_YUV420P;
    desc.bpc = (uint32_t)model_target_bit_depth(json);
    if (desc.bpc != 16) return false;
    desc.color.range = VMAFX_COLOR_RANGE_LIMITED;
    desc.color.primaries = VMAFX_COLOR_PRIMARIES_BT2020;
    desc.color.trc = VMAFX_COLOR_TRC_SMPTE2084;
    desc.color.matrix = VMAFX_COLOR_MATRIX_ICTCP;
    return true;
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

static void write_image_hdr_raw_json(std::ostream &out, const ImageHdrMetadata &m)
{
    out << "{\"available\": " << (m.available ? "true" : "false");
    if (!m.available) {
        if (!m.error.empty())
            out << ", \"error\": \"" << json_escape(m.error) << "\"";
        out << "}";
        return;
    }
    out << ", \"has_mastering_display\": " << (m.has_mastering ? "true" : "false")
        << ", \"has_content_light\": " << (m.has_cll ? "true" : "false")
        << ", \"has_dovi\": " << (m.has_dovi ? "true" : "false")
        << ", \"has_hdr10plus\": " << (m.has_hdr10plus ? "true" : "false")
        << ", \"mastering_display\": {\"present\": " << (m.has_mastering ? "true" : "false")
        << ", \"has_primaries\": " << (m.has_mastering_primaries ? "true" : "false")
        << ", \"has_luminance\": " << (m.has_mastering_luminance ? "true" : "false")
        << ", \"primaries\": {\"red\": [" << m.primaries[0] << ", " << m.primaries[1]
        << "], \"green\": [" << m.primaries[2] << ", " << m.primaries[3]
        << "], \"blue\": [" << m.primaries[4] << ", " << m.primaries[5]
        << "], \"white\": [" << m.primaries[6] << ", " << m.primaries[7] << "]}"
        << ", \"min_luminance_nits\": " << m.min_luminance
        << ", \"max_luminance_nits\": " << m.max_luminance << "}"
        << ", \"content_light\": {\"present\": " << (m.has_cll ? "true" : "false")
        << ", \"max_cll\": " << m.max_cll
        << ", \"max_fall\": " << m.max_fall << "}"
        << ", \"dovi\": {\"present\": " << (m.has_dovi ? "true" : "false")
        << ", \"profile\": " << m.dovi_profile
        << ", \"level\": " << m.dovi_level
        << ", \"bl_present\": " << (m.dovi_bl ? "true" : "false")
        << ", \"el_present\": " << (m.dovi_el ? "true" : "false") << "}"
        << ", \"hdr10plus\": {\"present\": " << (m.has_hdr10plus ? "true" : "false")
        << ", \"targeted_system_display_maximum_luminance\": " << m.hdr10_target_max << "}"
        << "}";
}

static void write_image_metadata_json(std::ostream &out, const ImageHdrMetadata &ref,
                                      const ImageHdrMetadata &dist)
{
    const ImageHdrSummary s = summarize_image_hdr(ref, dist);
    out << "  \"metadata\": {\n";
    out << "    \"available\": " << (s.available ? "true" : "false") << ",\n";
    out << "    \"source\": \"ffprobe side_data_list + container mDCv/cLLi\",\n";
    out << "    \"frames\": 1,\n";
    out << "    \"frames_with_metadata\": " << s.frames_with_metadata() << ",\n";
    out << "    \"coverage\": " << (s.any ? "1.0" : "0.0") << ",\n";
    out << "    \"mean_score\": " << std::fixed << std::setprecision(6) << s.score << ",\n";
    out << "    \"min_score\": " << s.score << ",\n";
    out << "    \"max_score\": " << s.score << ",\n";
    out << "    \"mean_error\": " << s.error << ",\n";
    out << "    \"presence_mismatch_frames\": " << (s.presence_mismatch ? 1 : 0) << ",\n";
    out << "    \"dovi_frames\": " << s.dovi_frames() << ",\n";
    out << "    \"hdr10plus_frames\": " << s.hdr10plus_frames() << ",\n";
    out << "    \"mastering_display_frames\": "
        << ((ref.has_mastering || dist.has_mastering) ? 1 : 0) << ",\n";
    out << "    \"content_light_frames\": " << ((ref.has_cll || dist.has_cll) ? 1 : 0) << ",\n";
    out << "    \"components\": {\n";
    out << "      \"static\": {\"frames\": " << (s.has_static ? 1 : 0)
        << ", \"mean_error\": " << s.static_error << "},\n";
    out << "      \"dovi\": {\"frames\": " << s.dovi_frames()
        << ", \"mean_error\": " << s.dovi_error << "},\n";
    out << "      \"hdr10plus\": {\"frames\": " << s.hdr10plus_frames()
        << ", \"mean_error\": " << s.hdr10plus_error << "}\n";
    out << "    },\n";
    out << "    \"reference\": ";
    write_image_hdr_raw_json(out, ref);
    out << ",\n";
    out << "    \"distorted\": ";
    write_image_hdr_raw_json(out, dist);
    out << "\n";
    out << "  }\n";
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
    bool image = false;
    int width = 0, height = 0;
    int bitdepth = 0;
    std::string pix_fmt;
    unsigned threads = 0;
    unsigned subsample = 0;
    bool gpu_off = false;
    bool decode_cuda = false;
    bool keep_dynamic_hdr = false;
    std::wstring hwaccel = L"none";
    std::string backend;
    int device = -1;
    std::wstring cuda_device = L"0";
    bool cuda_device_explicit = false;
    int scale_w = 0, scale_h = 0;
    std::wstring trim_start, trim_dur;
    std::string color_range_ref, color_primaries_ref, color_trc_ref, color_matrix_ref;
    std::string color_range_dist, color_primaries_dist, color_trc_dist, color_matrix_dist;
};

// ---------------------------------------------------------------------------
// Still-image colour and decode
//
// Images are not videos with one frame: JPEG and PNG are full-range RGB, AVIF
// and JPEG XL may be RGB or YUV, and the JXL XYB transform is already undone by
// the decoder.  Never let swscale guess the matrix, and never feed RGB samples
// to a YUV model by renaming the plane.  The filter below states the input
// colour and writes the limited-range Y'CbCr the model was trained on.
// ---------------------------------------------------------------------------

struct ImageColorSpec {
    std::string range;
    std::string matrix;
    std::string transfer;
    std::string primaries;
};

static std::string image_range(const std::string &tag, const VideoInfo &info)
{
    const std::string v = ascii_lower(tag);
    if (v == "full" || v == "pc" || v == "jpeg") return "full";
    if (v == "limited" || v == "tv" || v == "mpeg") return "limited";
    if (info.is_rgb || ascii_lower(info.pix_fmt).rfind("yuvj", 0) == 0) return "full";
    return "limited";
}

static std::string image_matrix(const std::string &tag, const VideoInfo &info, bool hdr_output)
{
    const std::string v = ascii_lower(tag);
    if (v == "gbr" || v == "rgb" || v.empty() || v == "unknown") {
        if (info.is_rgb) return {};
        if (info.codec_name == "mjpeg" || info.codec_name == "jpeg" ||
            info.format_name.find("jpeg_pipe") != std::string::npos)
            return "bt470bg";
        return hdr_output ? "bt2020nc" : "bt709";
    }
    return v;
}

static std::string image_transfer(const std::string &tag, const VideoInfo &info, bool hdr_output)
{
    const std::string v = ascii_lower(tag);
    if (!v.empty() && v != "unknown" && v != "unspecified") return v;
    if (info.is_rgb) return "iec61966-2-1";
    if (info.codec_name == "mjpeg" || info.codec_name == "jpeg" ||
        info.format_name.find("jpeg_pipe") != std::string::npos)
        return "iec61966-2-1";
    return hdr_output ? "smpte2084" : "bt709";
}

static std::string image_primaries(const std::string &tag, const VideoInfo &, bool hdr_output)
{
    const std::string v = ascii_lower(tag);
    if (!v.empty() && v != "unknown" && v != "unspecified") return v;
    return hdr_output ? "bt2020" : "bt709";
}

static ImageColorSpec image_color_spec(const VideoInfo &info, const ScoreOptions &opt, bool ref,
                                       bool hdr_output)
{
    ImageColorSpec c;
    const std::string &range_tag = ref ? opt.color_range_ref : opt.color_range_dist;
    const std::string &matrix_tag = ref ? opt.color_matrix_ref : opt.color_matrix_dist;
    const std::string &trc_tag = ref ? opt.color_trc_ref : opt.color_trc_dist;
    const std::string &primaries_tag = ref ? opt.color_primaries_ref : opt.color_primaries_dist;
    c.range = image_range(range_tag.empty() ? info.color_range : range_tag, info);
    c.matrix = image_matrix(matrix_tag.empty() ? info.color_space : matrix_tag, info, hdr_output);
    c.transfer = image_transfer(trc_tag.empty() ? info.color_transfer : trc_tag, info, hdr_output);
    c.primaries = image_primaries(primaries_tag.empty() ? info.color_primaries : primaries_tag,
                                  info, hdr_output);
    return c;
}

static std::wstring build_image_ffmpeg_command(const std::wstring &ffmpeg, const std::wstring &input,
                                               int out_w, int out_h, const std::wstring &pix_fmt,
                                               const ImageColorSpec &color, bool hdr_output,
                                               bool do_scale, bool expand_rgb, bool expand_high)
{
    std::wstring filter = L"setpts=PTS-STARTPTS,";
    if (expand_rgb) filter += expand_high ? L"format=rgb48le," : L"format=rgb24,";
    filter += L"pad=ceil(iw/2)*2:ceil(ih/2)*2:0:0:black,zscale=";
    if (!color.matrix.empty()) filter += L"matrixin=" + from_utf8(color.matrix) + L":";
    filter += L"rangein=" + from_utf8(color.range) + L":";
    filter += L"transferin=" + from_utf8(color.transfer) + L":";
    filter += L"primariesin=" + from_utf8(color.primaries) + L":";
    if (do_scale) {
        filter += L"w=" + std::to_wstring(out_w) + L":h=" + std::to_wstring(out_h) +
                  L":filter=lanczos:";
    }
    filter += std::wstring(L"matrix=") + (hdr_output ? L"bt2020nc" : L"bt709") +
              L":range=limited:transfer=" + (hdr_output ? L"smpte2084" : L"bt709") +
              L":primaries=" + (hdr_output ? L"bt2020" : L"bt709") +
              L",format=" + pix_fmt;

    std::wstring cmd = quote_arg(ffmpeg) + L" -hide_banner -loglevel error -nostdin";
    cmd += L" -i " + quote_arg(input);
    cmd += L" -map 0:v:0 -an -sn -dn -frames:v 1 -vf ";
    cmd += quote_arg(filter);
    cmd += L" -f rawvideo -pix_fmt " + pix_fmt + L" pipe:1";
    return cmd;
}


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

static void validate_cuda_decode_device(const ScoreOptions &opt)
{
    AVBufferRef *hw = nullptr;
    const std::string device = to_utf8(opt.cuda_device);
    const int ret = av_hwdevice_ctx_create(&hw, AV_HWDEVICE_TYPE_CUDA,
                                           device.empty() ? nullptr : device.c_str(), nullptr, 0);
    if (ret < 0) {
        const std::string message = "requested CUDA decode device '" + device +
                                    "' could not be initialized: av_hwdevice_ctx_create(CUDA) failed: " +
                                    av_error_text(ret);
        av_buffer_unref(&hw);
        throw std::runtime_error(message);
    }
    av_buffer_unref(&hw);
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

// Netflix HDR-VMAF is format-agnostic and does not model display mapping.
// Dynamic metadata (DoVi RPU / HDR10+) only changes that mapping, so the
// base-HDR test deliberately removes it before VMAFx sees the frame.  Static
// HDR10 mastering/CLL side data is left alone; it does not change pixels
// either, but it remains useful in the diagnostic report.
static void strip_dynamic_hdr_frame(AVFrame *frame)
{
    if (!frame) return;
    av_frame_remove_side_data(frame, AV_FRAME_DATA_DOVI_METADATA);
    av_frame_remove_side_data(frame, AV_FRAME_DATA_DOVI_RPU_BUFFER);
    av_frame_remove_side_data(frame, AV_FRAME_DATA_DYNAMIC_HDR_PLUS);
    av_frame_remove_side_data(frame, AV_FRAME_DATA_DYNAMIC_HDR_VIVID);
    av_frame_remove_side_data(frame, AV_FRAME_DATA_DYNAMIC_HDR_SMPTE_2094_APP5);
}

static void strip_dynamic_hdr_packet(AVPacket *packet)
{
    if (!packet || !packet->side_data) return;
    av_packet_side_data_remove(packet->side_data, &packet->side_data_elems,
                               AV_PKT_DATA_DOVI_CONF);
    av_packet_side_data_remove(packet->side_data, &packet->side_data_elems,
                               AV_PKT_DATA_DYNAMIC_HDR10_PLUS);
    av_packet_side_data_remove(packet->side_data, &packet->side_data_elems,
                               AV_PKT_DATA_DYNAMIC_HDR_SMPTE_2094_APP5);
}

static void strip_dynamic_hdr_coded_side_data(AVCodecContext *dec)
{
    if (!dec || !dec->coded_side_data) return;
    av_packet_side_data_remove(dec->coded_side_data, &dec->nb_coded_side_data,
                               AV_PKT_DATA_DOVI_CONF);
    av_packet_side_data_remove(dec->coded_side_data, &dec->nb_coded_side_data,
                               AV_PKT_DATA_DYNAMIC_HDR10_PLUS);
    av_packet_side_data_remove(dec->coded_side_data, &dec->nb_coded_side_data,
                               AV_PKT_DATA_DYNAMIC_HDR_SMPTE_2094_APP5);
}

// Read the DoVi profile before the configuration record is stripped.  This is
// the last-resort profile check when the ffprobe side-data probe is unavailable.
static int dovi_conf_profile(const AVPacketSideData *sd, int count)
{
    if (!sd) return 0;
    for (int i = 0; i < count; ++i) {
        if (sd[i].type != AV_PKT_DATA_DOVI_CONF || !sd[i].data) continue;
        if (sd[i].size < (int)sizeof(AVDOVIDecoderConfigurationRecord)) continue;
        return ((const AVDOVIDecoderConfigurationRecord *)sd[i].data)->dv_profile;
    }
    return 0;
}

class CudaDecoder {
public:
    CudaDecoder() = default;
    ~CudaDecoder() { close(); }
    CudaDecoder(const CudaDecoder &) = delete;
    CudaDecoder &operator=(const CudaDecoder &) = delete;

    bool open(const std::wstring &path, AVBufferRef *hw, std::string &why,
              bool strip_dynamic = false)
    {
        strip_dynamic_ = strip_dynamic;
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
        if (strip_dynamic_) {
            dovi_profile_ = dovi_conf_profile(dec_->coded_side_data, dec_->nb_coded_side_data);
            strip_dynamic_hdr_coded_side_data(dec_);
        }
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
            if (ret == 0) {
                if (strip_dynamic_) {
                    const AVFrameSideData *dovi =
                        av_frame_get_side_data(out, AV_FRAME_DATA_DOVI_METADATA);
                    if (dovi && dovi->data) {
                        const auto *header = av_dovi_get_header(
                            (const AVDOVIMetadata *)dovi->data);
                        if (header) dovi_profile_ = header->vdr_rpu_profile;
                    }
                    strip_dynamic_hdr_frame(out);
                }
                return out;
            }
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
                if (!dovi_profile_)
                    dovi_profile_ = dovi_conf_profile(pkt_->side_data, pkt_->side_data_elems);
                if (strip_dynamic_) strip_dynamic_hdr_packet(pkt_);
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
        dovi_profile_ = 0;
    }

    int dovi_profile() const { return dovi_profile_; }

private:
    AVFormatContext *fmt_ = nullptr;
    AVCodecContext *dec_ = nullptr;
    AVPacket *pkt_ = nullptr;
    int stream_ = -1;
    bool eof_ = false;
    bool strip_dynamic_ = false;
    int dovi_profile_ = 0;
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

static void validate_hdr_p010_frame(AVFrame *f)
{
    auto *fc = reinterpret_cast<AVHWFramesContext *>(f->hw_frames_ctx->data);
    if (!fc || fc->sw_format != AV_PIX_FMT_P010)
        throw ZeroCopyUnavailable("HDR zero-copy needs P010 CUDA frames; using the pipe path");
}

static VmafxFrame *import_device_frame(VmafxContext *ctx, VmafxDevice *dev, AVFrame *f,
                                       const char *input, std::string &why)
{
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

#if defined(VMAFX_ZEROCOPY_CUDA)
// ---------------------------------------------------------------------------
// Dynamic/static HDR metadata fidelity
//
// HDR-VMAF scores PQ ICtCp pixels, not metadata. Two encodes can be
// bit-identical and still render differently if one carries Dolby Vision RPU
// or HDR10+ while the other does not. This report measures that separate
// dimension; it is never folded into the VMAF score unless the caller opts in.
// ---------------------------------------------------------------------------

static double meta_rat(AVRational r)
{
    return r.den ? (double)r.num / (double)r.den : 0.0;
}

static double meta_pq_nits(double nits)
{
    if (!(nits > 0.0)) return 0.0;
    const double y = std::pow(std::min(nits, 10000.0) / 10000.0, 0.1593017578125);
    return std::pow((0.8359375 + 18.8515625 * y) / (1.0 + 18.6875 * y), 78.84375);
}

static double meta_pq_linear(double v)
{
    return meta_pq_nits(std::min(std::max(v, 0.0), 1.0) * 10000.0);
}

static double meta_abs(double a, double b) { return std::fabs(a - b); }

struct HdrMetadata {
    bool has_mastering = false;
    bool has_luminance = false;
    double mastering_min = 0.0, mastering_max = 0.0;
    bool has_primaries = false;
    double primaries[8] = {}; // rx, ry, gx, gy, bx, by, wx, wy

    bool has_cll = false;
    unsigned max_cll = 0, max_fall = 0;

    bool has_dovi = false;
    int dovi_profile = 0, dovi_level = 0;
    bool dovi_bl = false, dovi_el = false;
    bool has_dovi_l1 = false;
    double dovi_l1_min = 0, dovi_l1_max = 0, dovi_l1_avg = 0; // normalized 0..1
    bool has_dovi_l2 = false;
    double dovi_l2_target = 0, dovi_l2_slope = 0, dovi_l2_offset = 0;
    double dovi_l2_power = 0, dovi_l2_chroma = 0, dovi_l2_sat = 0, dovi_l2_ms = 0;
    bool has_dovi_l5 = false;
    unsigned dovi_l5_left = 0, dovi_l5_right = 0, dovi_l5_top = 0, dovi_l5_bottom = 0;
    bool has_dovi_l6 = false;
    double dovi_l6_max = 0, dovi_l6_min = 0;
    unsigned dovi_l6_cll = 0, dovi_l6_fall = 0;

    bool has_hdr10plus = false;
    double hdr10_target_max = 0; // nits
    double hdr10_maxscl[3] = {};
    double hdr10_avg = 0;
    int hdr10_percentiles = 0;
    double hdr10_percentile[15] = {};
    double hdr10_bright_fraction = 0;
    bool hdr10_tone_mapping = false;
    double hdr10_knee_x = 0, hdr10_knee_y = 0;
    int hdr10_bezier_count = 0;
    double hdr10_bezier[15] = {};
    double hdr10_sat_weight = 0;
};

static HdrMetadata extract_hdr_metadata(const AVFrame *f)
{
    HdrMetadata m;
    for (int i = 0; f && i < f->nb_side_data; ++i) {
        const AVFrameSideData *sd = f->side_data[i];
        if (!sd || !sd->data) continue;
        switch (sd->type) {
        case AV_FRAME_DATA_MASTERING_DISPLAY_METADATA: {
            const auto *md = (const AVMasteringDisplayMetadata *)sd->data;
            m.has_mastering = true;
            if (md->has_luminance) {
                m.has_luminance = true;
                m.mastering_min = meta_rat(md->min_luminance);
                m.mastering_max = meta_rat(md->max_luminance);
            }
            if (md->has_primaries) {
                m.has_primaries = true;
                for (int p = 0; p < 3; ++p) {
                    m.primaries[p * 2] = meta_rat(md->display_primaries[p][0]);
                    m.primaries[p * 2 + 1] = meta_rat(md->display_primaries[p][1]);
                }
                m.primaries[6] = meta_rat(md->white_point[0]);
                m.primaries[7] = meta_rat(md->white_point[1]);
            }
            break;
        }
        case AV_FRAME_DATA_CONTENT_LIGHT_LEVEL: {
            const auto *cl = (const AVContentLightMetadata *)sd->data;
            m.has_cll = true;
            m.max_cll = cl->MaxCLL;
            m.max_fall = cl->MaxFALL;
            break;
        }
        case AV_FRAME_DATA_DOVI_METADATA: {
            const auto *dm = (const AVDOVIMetadata *)sd->data;
            const auto *h = av_dovi_get_header(dm);
            m.has_dovi = true;
            m.dovi_profile = h->vdr_rpu_profile;
            m.dovi_level = h->vdr_rpu_level;
            m.dovi_bl = h->bl_bit_depth > 0;
            m.dovi_el = h->el_bit_depth > 0;
            auto find_level = [dm](uint8_t level) -> const AVDOVIDmData * {
                for (int i = 0; i < dm->num_ext_blocks; ++i) {
                    const auto *blk = av_dovi_get_ext(dm, i);
                    if (blk->level == level) return blk;
                }
                return nullptr;
            };
            if (const auto *l1 = find_level(1)) {
                m.has_dovi_l1 = true;
                m.dovi_l1_min = l1->l1.min_pq / 4095.0;
                m.dovi_l1_max = l1->l1.max_pq / 4095.0;
                m.dovi_l1_avg = l1->l1.avg_pq / 4095.0;
            }
            if (const auto *l2 = find_level(2)) {
                m.has_dovi_l2 = true;
                m.dovi_l2_target = l2->l2.target_max_pq / 4095.0;
                m.dovi_l2_slope = l2->l2.trim_slope / 4095.0;
                m.dovi_l2_offset = l2->l2.trim_offset / 4095.0;
                m.dovi_l2_power = l2->l2.trim_power / 4095.0;
                m.dovi_l2_chroma = l2->l2.trim_chroma_weight / 4095.0;
                m.dovi_l2_sat = l2->l2.trim_saturation_gain / 4095.0;
                m.dovi_l2_ms = l2->l2.ms_weight / 4095.0;
            }
            if (const auto *l5 = find_level(5)) {
                m.has_dovi_l5 = true;
                m.dovi_l5_left = l5->l5.left_offset;
                m.dovi_l5_right = l5->l5.right_offset;
                m.dovi_l5_top = l5->l5.top_offset;
                m.dovi_l5_bottom = l5->l5.bottom_offset;
            }
            if (const auto *l6 = find_level(6)) {
                m.has_dovi_l6 = true;
                m.dovi_l6_max = l6->l6.max_luminance;
                m.dovi_l6_min = l6->l6.min_luminance;
                m.dovi_l6_cll = l6->l6.max_cll;
                m.dovi_l6_fall = l6->l6.max_fall;
            }
            break;
        }
        case AV_FRAME_DATA_DYNAMIC_HDR_PLUS: {
            const auto *hp = (const AVDynamicHDRPlus *)sd->data;
            m.has_hdr10plus = true;
            m.hdr10_target_max = meta_rat(hp->targeted_system_display_maximum_luminance) * 0.0001;
            const auto &p = hp->params[0];
            for (int c = 0; c < 3; ++c) m.hdr10_maxscl[c] = meta_rat(p.maxscl[c]);
            m.hdr10_avg = meta_rat(p.average_maxrgb);
            m.hdr10_percentiles = std::min<int>(p.num_distribution_maxrgb_percentiles, 15);
            for (int k = 0; k < m.hdr10_percentiles; ++k)
                m.hdr10_percentile[k] = meta_rat(p.distribution_maxrgb[k].percentile);
            m.hdr10_bright_fraction = meta_rat(p.fraction_bright_pixels);
            m.hdr10_tone_mapping = p.tone_mapping_flag != 0;
            m.hdr10_knee_x = meta_rat(p.knee_point_x);
            m.hdr10_knee_y = meta_rat(p.knee_point_y);
            m.hdr10_bezier_count = std::min<int>(p.num_bezier_curve_anchors, 15);
            for (int k = 0; k < m.hdr10_bezier_count; ++k)
                m.hdr10_bezier[k] = meta_rat(p.bezier_curve_anchors[k]);
            m.hdr10_sat_weight = meta_rat(p.color_saturation_weight);
            break;
        }
        default:
            break;
        }
    }
    return m;
}

struct HdrMetadataError {
    bool any = false;
    double total = 0.0; // 0 = identical metadata, 1 = maximally different
    double dovi = 0.0, hdr10plus = 0.0, stat = 0.0;
    bool has_dovi = false, has_hdr10plus = false, has_static = false;
};

static double compare_static_metadata(const HdrMetadata &a, const HdrMetadata &b)
{
    double sum = 0.0;
    int n = 0;
    if (a.has_mastering || b.has_mastering) {
        if (a.has_mastering != b.has_mastering) {
            sum += 1.0;
            ++n;
        } else {
            double sub = 0.0;
            int sn = 0;
            if (a.has_luminance && b.has_luminance) {
                sub += meta_abs(meta_pq_nits(a.mastering_max), meta_pq_nits(b.mastering_max));
                sub += meta_abs(meta_pq_nits(a.mastering_min), meta_pq_nits(b.mastering_min));
                sn += 2;
            } else if (a.has_luminance != b.has_luminance) {
                sub += 1.0;
                ++sn;
            }
            if (a.has_primaries && b.has_primaries) {
                double pd = 0.0;
                for (int k = 0; k < 8; ++k) pd = std::max(pd, meta_abs(a.primaries[k], b.primaries[k]));
                sub += std::min(pd / 0.2, 1.0);
                ++sn;
            } else if (a.has_primaries != b.has_primaries) {
                sub += 1.0;
                ++sn;
            }
            sum += sn ? sub / sn : 1.0;
            ++n;
        }
    }
    if (a.has_cll || b.has_cll) {
        if (a.has_cll != b.has_cll) {
            sum += 1.0;
            ++n;
        } else {
            const double d = std::max(meta_abs(meta_pq_nits(a.max_cll), meta_pq_nits(b.max_cll)),
                                      meta_abs(meta_pq_nits(a.max_fall), meta_pq_nits(b.max_fall)));
            sum += std::min(d * 4.0, 1.0);
            ++n;
        }
    }
    return n ? sum / n : 0.0;
}

static double compare_dovi_metadata(const HdrMetadata &a, const HdrMetadata &b)
{
    double sum = 0.0, weight = 0.0;

    double header = 0.0;
    if (a.dovi_profile != b.dovi_profile) header += 0.6;
    if (a.dovi_level != b.dovi_level) header += 0.2;
    if (a.dovi_bl != b.dovi_bl) header += 0.1;
    if (a.dovi_el != b.dovi_el) header += 0.1;
    sum += std::min(header, 1.0) * 0.2;
    weight += 0.2;

    if (a.has_dovi_l1 || b.has_dovi_l1) {
        double e = 1.0;
        if (a.has_dovi_l1 && b.has_dovi_l1)
            e = (meta_abs(a.dovi_l1_min, b.dovi_l1_min) +
                 meta_abs(a.dovi_l1_max, b.dovi_l1_max) +
                 meta_abs(a.dovi_l1_avg, b.dovi_l1_avg)) / 3.0;
        sum += e * 0.45;
        weight += 0.45;
    }
    if (a.has_dovi_l2 || b.has_dovi_l2) {
        double e = 1.0;
        if (a.has_dovi_l2 && b.has_dovi_l2) {
            e = (meta_abs(a.dovi_l2_target, b.dovi_l2_target) +
                 meta_abs(a.dovi_l2_slope, b.dovi_l2_slope) +
                 meta_abs(a.dovi_l2_offset, b.dovi_l2_offset) +
                 meta_abs(a.dovi_l2_power, b.dovi_l2_power) +
                 meta_abs(a.dovi_l2_chroma, b.dovi_l2_chroma) +
                 meta_abs(a.dovi_l2_sat, b.dovi_l2_sat) +
                 meta_abs(a.dovi_l2_ms, b.dovi_l2_ms)) / 7.0;
        }
        sum += e * 0.25;
        weight += 0.25;
    }
    if (a.has_dovi_l5 || b.has_dovi_l5) {
        double e = 1.0;
        if (a.has_dovi_l5 && b.has_dovi_l5)
            e = (a.dovi_l5_left == b.dovi_l5_left && a.dovi_l5_right == b.dovi_l5_right &&
                 a.dovi_l5_top == b.dovi_l5_top && a.dovi_l5_bottom == b.dovi_l5_bottom)
                    ? 0.0
                    : 1.0;
        sum += e * 0.1;
        weight += 0.1;
    }
    return weight ? sum / weight : 0.0;
}

static double compare_hdr10plus_metadata(const HdrMetadata &a, const HdrMetadata &b)
{
    double sum = 0.0, weight = 0.0;

    auto add = [&](double e, double w) {
        sum += std::min(std::max(e, 0.0), 1.0) * w;
        weight += w;
    };

    add(meta_abs(meta_pq_nits(a.hdr10_target_max), meta_pq_nits(b.hdr10_target_max)) * 4.0, 0.15);
    double scl = 0.0;
    for (int c = 0; c < 3; ++c)
        scl = std::max(scl, meta_abs(meta_pq_linear(a.hdr10_maxscl[c]), meta_pq_linear(b.hdr10_maxscl[c])));
    add(scl, 0.20);
    add(meta_abs(meta_pq_linear(a.hdr10_avg), meta_pq_linear(b.hdr10_avg)), 0.15);

    if (a.hdr10_percentiles || b.hdr10_percentiles) {
        double e = 1.0;
        if (a.hdr10_percentiles == b.hdr10_percentiles && a.hdr10_percentiles > 0) {
            e = 0.0;
            for (int k = 0; k < a.hdr10_percentiles; ++k)
                e += meta_abs(meta_pq_linear(a.hdr10_percentile[k]), meta_pq_linear(b.hdr10_percentile[k]));
            e /= a.hdr10_percentiles;
        }
        add(e, 0.20);
    }
    add(meta_abs(a.hdr10_bright_fraction, b.hdr10_bright_fraction), 0.10);

    if (a.hdr10_tone_mapping || b.hdr10_tone_mapping) {
        double e = 1.0;
        if (a.hdr10_tone_mapping && b.hdr10_tone_mapping) {
            e = (meta_abs(a.hdr10_knee_x, b.hdr10_knee_x) + meta_abs(a.hdr10_knee_y, b.hdr10_knee_y)) / 2.0;
            if (a.hdr10_bezier_count == b.hdr10_bezier_count && a.hdr10_bezier_count > 0) {
                double bd = 0.0;
                for (int k = 0; k < a.hdr10_bezier_count; ++k)
                    bd += meta_abs(a.hdr10_bezier[k], b.hdr10_bezier[k]);
                e = (e + bd / a.hdr10_bezier_count) / 2.0;
            }
        }
        add(e, 0.10);
    }
    add(meta_abs(a.hdr10_sat_weight, b.hdr10_sat_weight) / 8.0, 0.10);
    return weight ? sum / weight : 0.0;
}

static HdrMetadataError compare_hdr_metadata(const HdrMetadata &a, const HdrMetadata &b)
{
    HdrMetadataError e;
    e.has_dovi = a.has_dovi || b.has_dovi;
    e.has_hdr10plus = a.has_hdr10plus || b.has_hdr10plus;
    e.has_static = a.has_mastering || b.has_mastering || a.has_cll || b.has_cll;
    e.any = e.has_dovi || e.has_hdr10plus || e.has_static;
    if (!e.any) return e;

    double sum = 0.0, weight = 0.0;
    if (e.has_dovi) {
        e.dovi = (a.has_dovi != b.has_dovi) ? 1.0 : compare_dovi_metadata(a, b);
        sum += e.dovi * 0.45;
        weight += 0.45;
    }
    if (e.has_hdr10plus) {
        e.hdr10plus = (a.has_hdr10plus != b.has_hdr10plus) ? 1.0 : compare_hdr10plus_metadata(a, b);
        sum += e.hdr10plus * 0.40;
        weight += 0.40;
    }
    if (e.has_static) {
        e.stat = compare_static_metadata(a, b);
        sum += e.stat * 0.15;
        weight += 0.15;
    }
    e.total = weight ? sum / weight : 0.0;
    return e;
}

struct HdrMetadataSummary {
    bool base_hdr = false;
    unsigned frames = 0;
    unsigned frames_with_metadata = 0;
    unsigned presence_mismatch_frames = 0;
    unsigned dovi_frames = 0;
    unsigned hdr10plus_frames = 0;
    unsigned mastering_frames = 0;
    unsigned cll_frames = 0;
    double score_sum = 0.0, error_sum = 0.0;
    double min_score = 100.0, max_score = 0.0;
    double dovi_error_sum = 0.0, hdr10plus_error_sum = 0.0, static_error_sum = 0.0;
    unsigned dovi_frames_seen = 0, hdr10plus_frames_seen = 0, static_frames_seen = 0;

    void observe(const AVFrame *ref, const AVFrame *dist)
    {
        ++frames;
        HdrMetadata ra = extract_hdr_metadata(ref);
        HdrMetadata rb = extract_hdr_metadata(dist);
        HdrMetadataError e = compare_hdr_metadata(ra, rb);
        if (!e.any) return;
        ++frames_with_metadata;
        if ((ra.has_dovi != rb.has_dovi) || (ra.has_hdr10plus != rb.has_hdr10plus) ||
            (ra.has_mastering != rb.has_mastering) || (ra.has_cll != rb.has_cll))
            ++presence_mismatch_frames;
        if (ra.has_dovi || rb.has_dovi) ++dovi_frames;
        if (ra.has_hdr10plus || rb.has_hdr10plus) ++hdr10plus_frames;
        if (ra.has_mastering || rb.has_mastering) ++mastering_frames;
        if (ra.has_cll || rb.has_cll) ++cll_frames;
        if (e.has_dovi) {
            dovi_error_sum += e.dovi;
            ++dovi_frames_seen;
        }
        if (e.has_hdr10plus) {
            hdr10plus_error_sum += e.hdr10plus;
            ++hdr10plus_frames_seen;
        }
        if (e.has_static) {
            static_error_sum += e.stat;
            ++static_frames_seen;
        }
        const double score = 100.0 * (1.0 - std::min(std::max(e.total, 0.0), 1.0));
        score_sum += score;
        error_sum += e.total;
        min_score = std::min(min_score, score);
        max_score = std::max(max_score, score);
    }

    double mean_score() const
    {
        return frames_with_metadata ? score_sum / frames_with_metadata : 100.0;
    }
    double mean_error() const
    {
        return frames_with_metadata ? error_sum / frames_with_metadata : 0.0;
    }
};

#endif // VMAFX_ZEROCOPY_CUDA

struct CudaContextScope {
    CUcontext previous = nullptr;
    bool active = false;
    explicit CudaContextScope(CUcontext ctx)
    {
        if (ctx) active = cuCtxPushCurrent(ctx) == CUDA_SUCCESS;
    }
    ~CudaContextScope()
    {
        if (active) cuCtxPopCurrent(&previous);
    }
};

struct ZeroCopySession {
    AVBufferRef *hw = nullptr;
    AVCUDADeviceContext *cu = nullptr;
    CudaDecoder ref;
    CudaDecoder dist;
    VmafxDevice *dev = nullptr;
    VmafxContext *ctx = nullptr;
    VmafxModel *model = nullptr;
    std::string device_name;

    // HDR10 zero-copy: convert decoded P010 frames to the model's 16-bit
    // ICtCp target on the same CUDA stream VMAFx scores on.  `hdr_desc` is
    // the model's conversion target; `hdr_pool` holds target frames.
    bool hdr_zero_copy = false;
    VmafxFrameDesc hdr_desc = VMAFX_FRAME_DESC_INIT;
    VmafxFramePool *hdr_pool = nullptr;
    CUmodule hdr_module = nullptr;
    CUfunction hdr_luma = nullptr;
    CUfunction hdr_chroma = nullptr;
    CUdeviceptr hdr_scratch = 0;
    size_t hdr_scratch_bytes = 0;
    CUstream stream = nullptr;

    ~ZeroCopySession() { cleanup(); }

    void cleanup()
    {
        CudaContextScope cuda_scope(cu ? cu->cuda_ctx : nullptr);
        if (ctx) {
            VmafxError *err = nullptr;
            vmafx_context_destroy(ctx, &err);
            if (err) vmafx_error_free(err);
            ctx = nullptr;
        }
        vmafx_model_unref(model);
        model = nullptr;
        if (hdr_pool) {
            vmafx_frame_pool_destroy(hdr_pool);
            hdr_pool = nullptr;
        }
        vmafx_device_unref(dev);
        dev = nullptr;
        if (hdr_scratch) {
            if (cuda_scope.active) cuMemFree(hdr_scratch);
            hdr_scratch = 0;
            hdr_scratch_bytes = 0;
        }
        if (hdr_module) {
            if (cuda_scope.active) cuModuleUnload(hdr_module);
            hdr_module = nullptr;
            hdr_luma = nullptr;
            hdr_chroma = nullptr;
        }
        if (stream) {
            if (cuda_scope.active) cuStreamDestroy(stream);
            stream = nullptr;
        }
        ref.close();
        dist.close();
        av_buffer_unref(&hw);
        hw = nullptr;
        cu = nullptr;
    }

    void open_inputs(const ScoreOptions &opt, bool strip_dynamic)
    {
        std::string device = to_utf8(opt.cuda_device);
        int ret = av_hwdevice_ctx_create(&hw, AV_HWDEVICE_TYPE_CUDA,
                                         device.empty() ? nullptr : device.c_str(), nullptr, 0);
        if (ret < 0) {
            const std::string message = "av_hwdevice_ctx_create(CUDA) failed: " + av_error_text(ret);
            if (opt.cuda_device_explicit) {
                throw std::runtime_error("requested CUDA decode device '" + device +
                                         "' could not be initialized: " + message);
            }
            throw ZeroCopyUnavailable(message);
        }
        auto *dc = reinterpret_cast<AVHWDeviceContext *>(hw->data);
        cu = reinterpret_cast<AVCUDADeviceContext *>(dc->hwctx);
        if (!cu)
            throw ZeroCopyUnavailable("CUDA device context has no hwctx");

        std::string why;
        if (!ref.open(opt.ref, hw, why, strip_dynamic))
            throw ZeroCopyUnavailable("reference: " + why);
        if (!dist.open(opt.dist, hw, why, strip_dynamic))
            throw ZeroCopyUnavailable("distorted: " + why);
    }

    void configure(const ScoreOptions &opt, bool hdr_model,
                   const VmafxColor &ref_color, const VmafxColor &dist_color,
                   bool enable_hdr_zero_copy, const VmafxFrameDesc &hdr_target)
    {
        if (!cu || !cu->cuda_ctx)
            throw ZeroCopyUnavailable("CUDA device context has no CUDA context after decoding");
        CudaContextScope cuda_scope(cu->cuda_ctx);
        if (!cuda_scope.active)
            throw ZeroCopyUnavailable("cuCtxPushCurrent failed; using the pipe path");
        hdr_zero_copy = enable_hdr_zero_copy;
        if (hdr_zero_copy)
            hdr_desc = hdr_target;

        // Use one stream for the converter, VMAFx's feature kernels and frame
        // release, so the converted frame is ordered before its readers.
        if (hdr_zero_copy) {
            CUresult cr = cuStreamCreate(&stream, CU_STREAM_NON_BLOCKING);
            if (cr != CUDA_SUCCESS)
                throw ZeroCopyUnavailable("cuStreamCreate failed: " + std::to_string((int)cr));
        }

        VmafxDeviceDesc dd = VMAFX_DEVICE_DESC_INIT;
        dd.backend = VMAFX_BACKEND_CUDA;
        dd.index = -1;
        dd.external[0] = (uintptr_t)cu->cuda_ctx;
        // FFmpeg 8 deliberately leaves AVCUDADeviceContext.stream NULL, which
        // means "the default CUstream". VMAFx cannot use the special legacy
        // handle as an external stream, so it either creates a stream in the
        // same context (pipe path) or uses ours (HDR zero-copy).
        dd.external[1] = hdr_zero_copy ? (uintptr_t)stream
                                       : (cu->stream ? (uintptr_t)cu->stream : (uintptr_t)0);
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
            // On the zero-copy path the frames handed to VMAFx are already
            // 16-bit ICtCp, so their declared color is the model target. On the
            // pipe path they are still the decoded PQ/BT.2020 pictures and zimg
            // has to perform the conversion.
            const VmafxColor &model_ref_color = hdr_zero_copy ? hdr_desc.color : ref_color;
            const VmafxColor &model_dist_color = hdr_zero_copy ? hdr_desc.color : dist_color;
            st = vmafx_context_set_default_color(ctx, &model_ref_color, &model_dist_color, &err);
            if (st != VMAFX_OK) throw_zero(st, err, "vmafx_context_set_default_color");
        }

        if (hdr_zero_copy) {
            CUresult cr = cuModuleLoadData(&hdr_module, kHdrConvertPtx);
            if (cr != CUDA_SUCCESS)
                throw ZeroCopyUnavailable("cuModuleLoadData(HDR kernel) failed: " + std::to_string((int)cr));
            cr = cuModuleGetFunction(&hdr_luma, hdr_module, "vmafx_hdr10_to_ictcp_444");
            if (cr == CUDA_SUCCESS)
                cr = cuModuleGetFunction(&hdr_chroma, hdr_module, "vmafx_hdr10_ictcp_chroma_420");
            if (cr != CUDA_SUCCESS)
                throw ZeroCopyUnavailable("cuModuleGetFunction(HDR kernel) failed: " + std::to_string((int)cr));

            const size_t pixels = (size_t)hdr_desc.w * hdr_desc.h;
            hdr_scratch_bytes = pixels * 2 * sizeof(unsigned short);
            cr = cuMemAlloc(&hdr_scratch, hdr_scratch_bytes);
            if (cr != CUDA_SUCCESS)
                throw ZeroCopyUnavailable("cuMemAlloc(HDR scratch) failed: " + std::to_string((int)cr));

            uint32_t max_frames = vmafx_context_max_in_flight(ctx);
            if (max_frames < 1) max_frames = 1;
            st = vmafx_frame_pool_create(dev, &hdr_desc, max_frames * 2 + 8, &hdr_pool, &err);
            if (st != VMAFX_OK) throw_zero(st, err, "vmafx_frame_pool_create(HDR target)");
        }
    }

    VmafxFrame *convert_hdr_frame(VmafxFrame *src, const char *input, std::string &why)
    {
        CudaContextScope cuda_scope(cu ? cu->cuda_ctx : nullptr);
        if (!cuda_scope.active) {
            why = "cuCtxPushCurrent failed for HDR conversion";
            vmafx_frame_unref(src);
            return nullptr;
        }
        VmafxError *err = nullptr;
        VmafxFrame *dst = nullptr;
        VmafxStatus st = vmafx_frame_pool_acquire(hdr_pool, &dst, &err);
        if (st != VMAFX_OK) {
            why = std::string("vmafx_frame_pool_acquire(") + input + ") failed";
            if (err) {
                const char *detail = vmafx_error_message(err);
                if (detail && *detail) why += ": " + std::string(detail);
                vmafx_error_free(err);
            }
            vmafx_frame_unref(src);
            return nullptr;
        }

        VmafxFramePlanes sp = VMAFX_FRAME_PLANES_INIT;
        VmafxFramePlanes dp = VMAFX_FRAME_PLANES_INIT;
        st = vmafx_frame_planes(src, &sp, &err);
        if (st == VMAFX_OK)
            st = vmafx_frame_planes(dst, &dp, &err);
        if (st != VMAFX_OK || sp.n_planes < 3 || dp.n_planes < 3 || sp.bpc != 10 ||
            sp.w[0] == 0 || sp.h[0] == 0) {
            why = std::string("HDR conversion cannot read ") + input + " frame planes";
            if (err) {
                const char *detail = vmafx_error_message(err);
                if (detail && *detail) why += ": " + std::string(detail);
                vmafx_error_free(err);
            }
            vmafx_frame_unref(dst);
            vmafx_frame_unref(src);
            return nullptr;
        }

        const int sw = (int)sp.w[0];
        const int sh = (int)sp.h[0];
        const int dw = (int)hdr_desc.w;
        const int dh = (int)hdr_desc.h;
        const int src_y_stride = (int)sp.stride[0];
        const int src_u_stride = (int)sp.stride[1];
        const int src_v_stride = (int)sp.stride[2];
        const int dst_y_stride = (int)dp.stride[0];
        const int dst_u_stride = (int)dp.stride[1];
        const int dst_v_stride = (int)dp.stride[2];
        const int scratch_stride = dw * (int)sizeof(unsigned short);

        const unsigned short *sy = (const unsigned short *)sp.data[0];
        const unsigned short *su = (const unsigned short *)sp.data[1];
        const unsigned short *sv = (const unsigned short *)sp.data[2];
        unsigned short *dy = (unsigned short *)dp.data[0];
        unsigned short *du = (unsigned short *)dp.data[1];
        unsigned short *dv = (unsigned short *)dp.data[2];
        unsigned short *sct = (unsigned short *)hdr_scratch;
        unsigned short *scp = sct + (size_t)dw * dh;

        const unsigned int block_x = 16, block_y = 16;
        const unsigned int luma_grid_x = (dw + 15) / 16, luma_grid_y = (dh + 15) / 16;
        const unsigned int chroma_grid_x = ((dw + 1) / 2 + 15) / 16;
        const unsigned int chroma_grid_y = ((dh + 1) / 2 + 15) / 16;

        void *luma_args[] = {(void *)&sy, (void *)&su, (void *)&sv, (void *)&src_y_stride,
                             (void *)&src_u_stride, (void *)&src_v_stride, (void *)&sw,
                             (void *)&sh, (void *)&dw, (void *)&dh, (void *)&dy, (void *)&sct,
                             (void *)&scp, (void *)&dst_y_stride, (void *)&scratch_stride};
        CUresult cr = cuLaunchKernel(hdr_luma, luma_grid_x, luma_grid_y, 1, block_x, block_y, 1,
                                     0, stream, luma_args, nullptr);
        if (cr == CUDA_SUCCESS) {
            void *chroma_args[] = {(void *)&sct, (void *)&scp, (void *)&scratch_stride,
                                   (void *)&dw, (void *)&dh, (void *)&du, (void *)&dv,
                                   (void *)&dst_u_stride, (void *)&dst_v_stride};
            cr = cuLaunchKernel(hdr_chroma, chroma_grid_x, chroma_grid_y, 1, block_x, block_y, 1,
                                0, stream, chroma_args, nullptr);
        }
        if (cr != CUDA_SUCCESS) {
            why = "HDR conversion kernel failed: " + std::to_string((int)cr);
            vmafx_frame_unref(dst);
            vmafx_frame_unref(src);
            return nullptr;
        }

        // The decoded AVFrame, not the imported wrapper, owns the source
        // planes; the caller keeps it alive in PendingPair until VMAFx has
        // consumed the converted frame.
        vmafx_frame_unref(src);
        return dst;
    }
};

static int do_score_cuda_zero(const ScoreOptions &opt)
{
    const std::wstring ffprobe = opt.ffprobe.empty() ? L"ffprobe.exe" : opt.ffprobe;

    VideoInfo ref_info = probe_video(ffprobe, opt.ref);
    VideoInfo dist_info = probe_video(ffprobe, opt.dist);
    const std::string model_json = read_text_file(opt.model);
    const bool hdr_model = model_is_hdr(model_json);
    // Base-HDR policy: Netflix HDR-VMAF scores the signal, not display mapping.
    // For HDR models remove dynamic metadata before VMAFx sees the frames.
    const bool base_hdr = hdr_model && !opt.keep_dynamic_hdr;
    if (base_hdr) {
        const DoviProbe ref_dv = probe_dovi_profile(ffprobe, opt.ref);
        const DoviProbe dist_dv = probe_dovi_profile(ffprobe, opt.dist);
        reject_dovi_profile5(ref_dv.profile, "reference");
        reject_dovi_profile5(dist_dv.profile, "distorted");
    }

    // The HDR-VMAF conversion_target is a 16-bit ICtCp picture.  On the CUDA
    // zero-copy path we can reach it without a host round trip when the decoded
    // picture is 10-bit BT.2020/PQ; the kernel also performs the model's
    // display-size scaling on the device.  SDR, HLG, 4:2:2 and 12-bit inputs
    // still fall back to the host zimg pipe path.
    VmafxFrameDesc hdr_target = VMAFX_FRAME_DESC_INIT;
    bool hdr_zero_copy = false;
    if (hdr_model) {
        if (!model_hdr_target(model_json, hdr_target))
            throw ZeroCopyUnavailable("HDR model conversion_target is not 16-bit BT.2020/PQ ICtCp; using the pipe path");
        const int display = model_display_resolution(model_json);
        int target_w = 0, target_h = 0;
        hdr_target_size(ref_info.width, ref_info.height, display, target_w, target_h);
        hdr_target.w = (uint32_t)target_w;
        hdr_target.h = (uint32_t)target_h;
        hdr_zero_copy = true;
    }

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
        if (hdr_zero_copy) {
            const auto pq_bt2020 = [](const VmafxColor &c) {
                return c.range == VMAFX_COLOR_RANGE_LIMITED &&
                       c.primaries == VMAFX_COLOR_PRIMARIES_BT2020 &&
                       c.trc == VMAFX_COLOR_TRC_SMPTE2084 &&
                       c.matrix == VMAFX_COLOR_MATRIX_BT2020_NCL;
            };
            if (bitdepth != 10)
                throw ZeroCopyUnavailable("HDR zero-copy needs 10-bit P010 input; using the pipe path");
            if (!pq_bt2020(ref_color) || !pq_bt2020(dist_color))
                throw ZeroCopyUnavailable(
                    "HDR zero-copy needs limited-range BT.2020/PQ/BT.2020-NCL input; using the pipe path");
        }
    } else if (ref_color.trc == VMAFX_COLOR_TRC_SMPTE2084 || ref_color.trc == VMAFX_COLOR_TRC_HLG) {
        std::cerr << "warning: SDR model selected for HDR input; score is not meaningful\n";
    }

    ZeroCopySession session;
    session.open_inputs(opt, base_hdr);

    HdrMetadataSummary meta_summary;
    meta_summary.base_hdr = base_hdr;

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
    if (hdr_zero_copy) {
        validate_hdr_p010_frame(rf);
        validate_hdr_p010_frame(df);
    }
    if (base_hdr) {
        reject_dovi_profile5(session.ref.dovi_profile(), "reference");
        reject_dovi_profile5(session.dist.dovi_profile(), "distorted");
    }
    meta_summary.observe(rf, df);
    try {
        sync_cuda_decode(session.cu->cuda_ctx);
    } catch (const std::exception &e) {
        throw ZeroCopyUnavailable(std::string("cannot synchronise CUDA decode: ") + e.what());
    }

    // Decoding the first pair initialises the shared CUDA hwdevice; the
    // AVHWFramesContext / AVCUDADeviceContext handles are valid from here.
    session.configure(opt, hdr_model, ref_color, dist_color, hdr_zero_copy, hdr_target);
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
    if (hdr_zero_copy) {
        ref_frame = session.convert_hdr_frame(ref_frame, "reference", why);
        if (!ref_frame) {
            vmafx_frame_unref(dist_frame);
            av_frame_free(&rf);
            av_frame_free(&df);
            throw ZeroCopyUnavailable(why);
        }
        dist_frame = session.convert_hdr_frame(dist_frame, "distorted", why);
        if (!dist_frame) {
            vmafx_frame_unref(ref_frame);
            av_frame_free(&rf);
            av_frame_free(&df);
            throw ZeroCopyUnavailable(why);
        }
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
        if (hdr_zero_copy) {
            validate_hdr_p010_frame(rf);
            validate_hdr_p010_frame(df);
        }
        meta_summary.observe(rf, df);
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
        if (hdr_zero_copy) {
            ref_frame = session.convert_hdr_frame(ref_frame, "reference", why);
            if (!ref_frame) {
                vmafx_frame_unref(dist_frame);
                av_frame_free(&rf);
                av_frame_free(&df);
                throw std::runtime_error("frame " + std::to_string(index) + ": " + why);
            }
            dist_frame = session.convert_hdr_frame(dist_frame, "distorted", why);
            if (!dist_frame) {
                vmafx_frame_unref(ref_frame);
                av_frame_free(&rf);
                av_frame_free(&df);
                throw std::runtime_error("frame " + std::to_string(index) + ": " + why);
            }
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
        out << "  \"hdr_base\": " << (base_hdr ? "true" : "false") << ",\n";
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
        out << "\"harmonic_mean\": " << hm << "}},\n";
        out << "  \"metadata\": {";
        out << "\"available\": true, ";
        out << "\"dynamic_stripped\": " << (meta_summary.base_hdr ? "true" : "false") << ", ";
        out << "\"policy\": \"" << (meta_summary.base_hdr ? "base-hdr" : "full") << "\", ";
        out << "\"frames_with_metadata\": " << meta_summary.frames_with_metadata << ", ";
        out << "\"coverage\": " << std::fixed << std::setprecision(6)
            << (meta_summary.frames ? (double)meta_summary.frames_with_metadata / meta_summary.frames : 0.0) << ", ";
        out << "\"mean_score\": " << meta_summary.mean_score() << ", ";
        out << "\"min_score\": "
            << (meta_summary.frames_with_metadata ? meta_summary.min_score : 100.0) << ", ";
        out << "\"max_score\": "
            << (meta_summary.frames_with_metadata ? meta_summary.max_score : 100.0) << ", ";
        out << "\"mean_error\": " << meta_summary.mean_error() << ", ";
        out << "\"presence_mismatch_frames\": " << meta_summary.presence_mismatch_frames << ", ";
        out << "\"dovi_frames\": " << meta_summary.dovi_frames << ", ";
        out << "\"hdr10plus_frames\": " << meta_summary.hdr10plus_frames << ", ";
        out << "\"mastering_display_frames\": " << meta_summary.mastering_frames << ", ";
        out << "\"content_light_frames\": " << meta_summary.cll_frames << ", ";
        out << "\"components\": {";
        out << "\"dovi\": {\"frames\": " << meta_summary.dovi_frames_seen << ", \"mean_error\": "
            << (meta_summary.dovi_frames_seen ? meta_summary.dovi_error_sum / meta_summary.dovi_frames_seen : 0.0) << "}, ";
        out << "\"hdr10plus\": {\"frames\": " << meta_summary.hdr10plus_frames_seen
            << ", \"mean_error\": "
            << (meta_summary.hdr10plus_frames_seen
                    ? meta_summary.hdr10plus_error_sum / meta_summary.hdr10plus_frames_seen
                    : 0.0)
            << "}, ";
        out << "\"static\": {\"frames\": " << meta_summary.static_frames_seen << ", \"mean_error\": "
            << (meta_summary.static_frames_seen
                    ? meta_summary.static_error_sum / meta_summary.static_frames_seen
                    : 0.0)
            << "}}}\n";
        out << "}\n";
    }

    std::cout << "{\"event\":\"result\",\"frames\":" << index
              << ",\"scored_frames\":" << scores.size()
              << ",\"backend\":\"cuda\",\"decode\":\"cuda\""
              << ",\"hdr_base\":" << (base_hdr ? "true" : "false")
              << ",\"mean\":" << std::fixed << std::setprecision(6) << mean
              << ",\"min\":" << mn << ",\"max\":" << mx << ",\"harmonic_mean\":" << hm
              << ",\"metadata_score\":" << std::fixed << std::setprecision(6)
              << meta_summary.mean_score()
              << ",\"json\":\"" << json_escape(to_utf8(opt.json)) << "\"}" << std::endl;
    return 0;
}

#endif // VMAFX_ZEROCOPY_CUDA

// A retry creates a new instance, so no feature history, pictures, decoder
// processes or GPU state from a failed pass can leak into the next pass.
struct PipeScoringSession {
    VmafContext *ctx = nullptr;
    VmafModel *model = nullptr;
    std::unique_ptr<FrameSource> ref, dist;
#if defined(VMAFX_ENABLE_CUDA)
    VmafCudaState *gpu_state = nullptr;
#elif defined(VMAFX_ENABLE_SYCL)
    VmafSyclState *gpu_state = nullptr;
#elif defined(VMAFX_ENABLE_HIP)
    VmafHipState *gpu_state = nullptr;
#endif
    ~PipeScoringSession()
    {
        if (ref) { try { ref->close(true); } catch (...) {} }
        if (dist) { try { dist->close(true); } catch (...) {} }
        if (model) vmaf_model_destroy(model);
        const int close_ret = ctx ? vmaf_close(ctx) : 0;
#if defined(VMAFX_ENABLE_CUDA) || defined(VMAFX_ENABLE_SYCL) || defined(VMAFX_ENABLE_HIP)
        if (gpu_state && close_ret == 0) {
#if defined(VMAFX_ENABLE_CUDA)
            vmaf_cuda_state_free(gpu_state);
#elif defined(VMAFX_ENABLE_SYCL)
            vmaf_sycl_state_free(&gpu_state);
#else
            vmaf_hip_state_free(&gpu_state);
#endif
        }
#endif
    }

    std::string abort_decoders()
    {
        std::string diagnostic;
        auto stop = [&](std::unique_ptr<FrameSource> &source, const char *label) {
            if (!source) return;
            source->close(true);
            const auto *pipe = dynamic_cast<const PipeSource *>(source.get());
            if (pipe && !pipe->cp.stderr_text.empty())
                diagnostic += std::string("\n") + label + " stderr: " + pipe->cp.stderr_text;
        };
        stop(ref, "reference");
        stop(dist, "distorted");
        return diagnostic;
    }
};

static int do_score_pipe(const ScoreOptions &opt, const char *decode_name,
                         HwAccel hwaccel = HwAccel::None)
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
    const bool image = opt.image;
    const bool base_hdr = hdr_model && !opt.keep_dynamic_hdr;
    if (base_hdr && !image && !opt.raw) {
        const DoviProbe ref_dv = probe_dovi_profile(ffprobe, opt.ref);
        const DoviProbe dist_dv = probe_dovi_profile(ffprobe, opt.dist);
        reject_dovi_profile5(ref_dv.profile, "reference");
        reject_dovi_profile5(dist_dv.profile, "distorted");
    }
    if (image) {
        if (ref_info.animated || dist_info.animated)
            throw std::runtime_error(
                "animated images are not supported yet: extract the frames or compare them as a video");
        if (is_xyb_pix_fmt(ref_info.pix_fmt) || is_xyb_pix_fmt(dist_info.pix_fmt))
            throw std::runtime_error(
                "XYB is an internal JPEG XL transform, not a transport pixel format; "
                "decode the image to RGB before scoring");
        if (!ref_info.is_image && !dist_info.is_image && !ref_info.is_rgb && !dist_info.is_rgb)
            throw std::runtime_error("--image was given but ffprobe found no still-image input");
    }

    ImageHdrMetadata ref_hdr_metadata, dist_hdr_metadata;
    ImageHdrSummary image_hdr_summary;
    if (image) {
        ref_hdr_metadata = probe_image_hdr_metadata(ffprobe, opt.ref);
        dist_hdr_metadata = probe_image_hdr_metadata(ffprobe, opt.dist);
        image_hdr_summary = summarize_image_hdr(ref_hdr_metadata, dist_hdr_metadata);
    }
    const std::string source_ref_trc =
        opt.color_trc_ref.empty() ? ref_info.color_transfer : opt.color_trc_ref;
    const std::string source_dist_trc =
        opt.color_trc_dist.empty() ? dist_info.color_transfer : opt.color_trc_dist;
    const bool source_hdr = is_hdr_transfer_name(source_ref_trc) || is_hdr_transfer_name(source_dist_trc);
    const bool image_hdr = hdr_model || (image && source_hdr);
    const int hdr_display = hdr_model ? model_display_resolution(model_json) : 0;
    const int hdr_target_bpc =
        hdr_model && model_target_bit_depth(model_json) > 0 ? model_target_bit_depth(model_json) : 16;

    int out_w = opt.scale_w > 0 ? opt.scale_w : (opt.width > 0 ? opt.width : ref_info.width);
    int out_h = opt.scale_h > 0 ? opt.scale_h : (opt.height > 0 ? opt.height : ref_info.height);
    if (out_w <= 0 || out_h <= 0) throw std::runtime_error("invalid output dimensions");
    // zscale refuses a 4:2:0 output with an odd dimension. Still images can be
    // any size, so pad one row/column of black and score the padded frame; the
    // reference and distorted sides get the same treatment.
    if (image) {
        out_w += out_w & 1;
        out_h += out_h & 1;
    }

    // The pipe hands VMAFx `out_w`x`out_h` pictures; a conversion_target model
    // then scales them to its display resolution. The CUDA device pool must be
    // allocated at that *final* size and at the target bit depth, not at the
    // input format, or the upload after the host conversion cannot fit.
    int model_w = out_w;
    int model_h = out_h;
    if (hdr_model) hdr_target_size(out_w, out_h, hdr_display, model_w, model_h);

    std::string pix_fmt = opt.pix_fmt;
    if (pix_fmt.empty())
        pix_fmt = (image_hdr || ref_info.bitdepth > 8 || dist_info.bitdepth > 8)
                      ? "yuv420p10le" : "yuv420p";
    if (pix_fmt != "yuv420p" && pix_fmt != "yuv420p10le")
        throw std::runtime_error("only yuv420p and yuv420p10le are supported");
    const int bitdepth = pix_fmt == "yuv420p10le" ? 10 : 8;

    // Colorimetry: explicit CLI wins, then container metadata. For images the
    // pipe carries the filter's output, not the source's RGB/YUV description;
    // stating the source description here would make a conversion_target model
    // reinterpret limited-range BT.709 as full-range RGB.
    VmafColor ref_color{}, dist_color{};
    if (image) {
        ref_color.range = dist_color.range = VMAF_COLOR_RANGE_LIMITED;
        if (image_hdr) {
            ref_color.primaries = dist_color.primaries = VMAF_COLOR_PRIMARIES_BT2020;
            ref_color.trc = dist_color.trc = VMAF_COLOR_TRC_SMPTE2084;
            ref_color.matrix = dist_color.matrix = VMAF_COLOR_MATRIX_BT2020_NCL;
        } else {
            ref_color.primaries = dist_color.primaries = VMAF_COLOR_PRIMARIES_BT709;
            ref_color.trc = dist_color.trc = VMAF_COLOR_TRC_BT709;
            ref_color.matrix = dist_color.matrix = VMAF_COLOR_MATRIX_BT709;
        }
    } else {
        ref_color.range = map_range(opt.color_range_ref.empty() ? ref_info.color_range : opt.color_range_ref);
        ref_color.primaries = map_primaries(opt.color_primaries_ref.empty() ? ref_info.color_primaries : opt.color_primaries_ref);
        ref_color.trc = map_trc(opt.color_trc_ref.empty() ? ref_info.color_transfer : opt.color_trc_ref);
        ref_color.matrix = map_matrix(opt.color_matrix_ref.empty() ? ref_info.color_space : opt.color_matrix_ref);
        dist_color.range = map_range(opt.color_range_dist.empty() ? dist_info.color_range : opt.color_range_dist);
        dist_color.primaries = map_primaries(opt.color_primaries_dist.empty() ? dist_info.color_primaries : opt.color_primaries_dist);
        dist_color.trc = map_trc(opt.color_trc_dist.empty() ? dist_info.color_transfer : opt.color_trc_dist);
        dist_color.matrix = map_matrix(opt.color_matrix_dist.empty() ? dist_info.color_space : opt.color_matrix_dist);
    }

    if (hdr_model) {
        VmafColor ref_source{};
        VmafColor dist_source{};
        ref_source.trc = map_trc(source_ref_trc);
        dist_source.trc = map_trc(source_dist_trc);
        if (!color_complete(ref_color) || !color_complete(dist_color))
            throw std::runtime_error(
                "HDR model needs complete colorimetry for both inputs: "
                "--color-range/--color-primaries/--color-trc/--color-matrix for ref and dist");
        if (ref_source.trc == VMAF_COLOR_TRC_HLG || dist_source.trc == VMAF_COLOR_TRC_HLG)
            throw std::runtime_error(
                "HLG is not supported by HDR-VMAF v1.1.8; use an SDR model and treat the score as a lower bound");
        if (ref_source.trc != dist_source.trc)
            throw std::runtime_error(
                "HDR model cannot compare different transfer characteristics "
                "(reference and distorted must both be PQ); tone mapping is not implemented");
    } else if (source_hdr) {
        std::cerr << "warning: SDR model selected for HDR input; score is not meaningful\n";
    }

    PipeScoringSession session;
    VmafContext *&ctx = session.ctx;
    VmafModel *&model = session.model;
    auto &ref_src = session.ref;
    auto &dist_src = session.dist;
    VmafConfiguration cfg{};
    cfg.log_level = VMAF_LOG_LEVEL_ERROR;
    cfg.n_threads = opt.threads;
    cfg.n_subsample = opt.subsample;
    cfg.cpumask = 0;

#if defined(VMAFX_ENABLE_CUDA) || defined(VMAFX_ENABLE_SYCL) || defined(VMAFX_ENABLE_HIP)
    // CUDA preallocates a 16-bit device pool for the HDR conversion_target and
    // uploads the host-converted picture into it. SYCL/HIP use the normal
    // upload path: the 10-bit host picture is converted to the model target on
    // the host and uploaded into the backend's device pool, so HDR runs on the
    // GPU on all three backends.
#if defined(VMAFX_ENABLE_CUDA)
    VmafCudaState *&gpu_state = session.gpu_state;
    const bool use_gpu = !opt.gpu_off;
#elif defined(VMAFX_ENABLE_SYCL)
    VmafSyclState *&gpu_state = session.gpu_state;
    const bool use_gpu = !opt.gpu_off;
#else
    VmafHipState *&gpu_state = session.gpu_state;
    const bool use_gpu = !opt.gpu_off;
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

    VmafModelConfig mcfg{};
    mcfg.name = nullptr;
    mcfg.flags = VMAF_MODEL_FLAGS_DEFAULT;
    std::string model_utf8 = to_utf8(opt.model);
    ret = vmaf_model_load_from_path(&model, &mcfg, model_utf8.c_str());
    if (ret != 0) {
        throw std::runtime_error("model load failed: " + model_utf8 + " (" + std::to_string(ret) + ")");
    }
    ret = vmaf_use_features_from_model(ctx, model);
    if (ret != 0) {
        throw std::runtime_error("use_features_from_model failed: " + std::to_string(ret));
    }
    if (hdr_model) {
        ret = vmaf_set_input_colorimetry(ctx, &ref_color, &dist_color);
        if (ret != 0) {
            throw std::runtime_error("set_input_colorimetry failed: " + std::to_string(ret));
        }
    }

    unsigned index = 0;
    try {
        if (opt.raw) {
            ref_src = std::make_unique<RawSource>(opt.ref, out_w, out_h, bitdepth);
            dist_src = std::make_unique<RawSource>(opt.dist, out_w, out_h, bitdepth);
        } else if (image) {
            const ImageColorSpec ref_spec = image_color_spec(ref_info, opt, true, image_hdr);
            const ImageColorSpec dist_spec = image_color_spec(dist_info, opt, false, image_hdr);
            const std::wstring ref_cmd = build_image_ffmpeg_command(
                ffmpeg, opt.ref, out_w, out_h, from_utf8(pix_fmt), ref_spec, image_hdr,
                ref_info.width != out_w || ref_info.height != out_h,
                needs_rgb_expand(ref_info.pix_fmt), is_high_bit_pix_fmt(ref_info.pix_fmt));
            const std::wstring dist_cmd = build_image_ffmpeg_command(
                ffmpeg, opt.dist, out_w, out_h, from_utf8(pix_fmt), dist_spec, image_hdr,
                dist_info.width != out_w || dist_info.height != out_h,
                needs_rgb_expand(dist_info.pix_fmt), is_high_bit_pix_fmt(dist_info.pix_fmt));
            ref_src = std::make_unique<PipeSource>(ref_cmd, out_w, out_h, bitdepth);
            dist_src = std::make_unique<PipeSource>(dist_cmd, out_w, out_h, bitdepth);
        } else {
            std::wstring ref_cmd = build_ffmpeg_command(
                ffmpeg, opt.ref, ref_info, out_w, out_h, from_utf8(pix_fmt), opt.trim_start, opt.trim_dur,
                ref_info.width != out_w || ref_info.height != out_h || bitdepth != ref_info.bitdepth,
                hwaccel);
            std::wstring dist_cmd = build_ffmpeg_command(
                ffmpeg, opt.dist, dist_info, out_w, out_h, from_utf8(pix_fmt), opt.trim_start, opt.trim_dur,
                dist_info.width != out_w || dist_info.height != out_h || bitdepth != dist_info.bitdepth,
                hwaccel);
            ref_src = std::make_unique<PipeSource>(ref_cmd, out_w, out_h, bitdepth);
            dist_src = std::make_unique<PipeSource>(dist_cmd, out_w, out_h, bitdepth);
        }

        std::vector<uint8_t> ref_buf, dist_buf;
        auto started = std::chrono::steady_clock::now();
        while (true) {
            const auto r1 = ref_src->read(ref_buf);
            const auto r2 = dist_src->read(dist_buf);
            if (r1 == FrameSource::ReadResult::Eof && r2 == FrameSource::ReadResult::Eof) {
                ref_src->close();
                dist_src->close();
                break;
            }
            if (r1 != r2) {
                if (r1 == FrameSource::ReadResult::Eof) ref_src->close();
                if (r2 == FrameSource::ReadResult::Eof) dist_src->close();
                throw DecodeFailure("reference and distorted frame counts differ at frame " +
                                    std::to_string(index));
            }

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

        if (index == 0) throw DecodeFailure("no frames decoded");
        ret = vmaf_read_pictures(ctx, nullptr, nullptr, index);
        if (ret != 0) throw std::runtime_error("flush failed: " + std::to_string(ret));

        const unsigned score_step = opt.subsample > 1 ? opt.subsample : 1;
        std::vector<double> scores;
        std::vector<unsigned> score_indices;
        scores.reserve((index + score_step - 1) / score_step);
        score_indices.reserve(scores.capacity());
        for (unsigned i = 0; i < index; i += score_step) {
            double s = 0;
            ret = vmaf_score_at_index(ctx, model, &s, i);
            if (ret != 0) throw std::runtime_error("score_at_index(" + std::to_string(i) +
                                                   ") failed: " + std::to_string(ret));
            scores.push_back(s);
            score_indices.push_back(i);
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
        const char *kind = image ? "image" : "video";
        const char *metadata_reason =
            base_hdr ? "base HDR mode: dynamic metadata is stripped; pipe decoding carries no frame side data"
                     : "pipe decoding carries no frame side data; use CUDA zero-copy for the HDR metadata report";
        if (!opt.json.empty()) {
            std::ofstream out(fs::path(opt.json), std::ios::binary);
            if (!out) throw std::runtime_error("cannot open JSON output");
            out << "{\n";
            out << "  \"version\": \"vmafx-score " << kVersion << "\",\n";
            out << "  \"backend\": \"" << backend_name << "\",\n";
            out << "  \"kind\": \"" << kind << "\",\n";
            out << "  \"decode\": \"" << decode_name << "\",\n";
            out << "  \"hdr_base\": " << (base_hdr && !image ? "true" : "false") << ",\n";
            out << "  \"model\": \"" << json_escape(to_utf8(opt.model)) << "\",\n";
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
            out << "\"harmonic_mean\": " << hm << "}},\n";
            if (image) {
                write_image_metadata_json(out, ref_hdr_metadata, dist_hdr_metadata);
            } else {
                out << "  \"metadata\": {\"available\": false, \"dynamic_stripped\": "
                    << (base_hdr ? "true" : "false") << ", \"policy\": \""
                    << (base_hdr ? "base-hdr" : "full") << "\", \"reason\": \""
                    << metadata_reason << "\"}\n";
            }
            out << "}\n";
        }

        std::cout << "{\"event\":\"result\",\"frames\":" << index
                  << ",\"scored_frames\":" << scores.size()
                  << ",\"kind\":\"" << kind << "\""
                  << ",\"backend\":\"" << backend_name
                  << "\",\"decode\":\"" << decode_name
                  << "\",\"hdr_base\":" << ((base_hdr && !image) ? "true" : "false")
                  << ",\"mean\":" << std::fixed << std::setprecision(6) << mean
                  << ",\"min\":" << mn << ",\"max\":" << mx << ",\"harmonic_mean\":" << hm;
        if (image) {
            std::cout << ",\"metadata_score\":" << image_hdr_summary.score
                      << ",\"metadata_available\":" << (image_hdr_summary.available ? "true" : "false");
        }
        std::cout << ",\"json\":\"" << json_escape(to_utf8(opt.json)) << "\"}" << std::endl;

        return 0;
    } catch (const DecodeFailure &e) {
        const std::string detail = session.abort_decoders();
        throw DecodeFailure(std::string(e.what()) + detail, index);
    }
}

static int do_score(const ScoreOptions &opt)
{
    ScoreOptions local = opt;
    if (local.hwaccel != L"none" && local.hwaccel != L"auto" &&
        local.hwaccel != L"qsv" && local.hwaccel != L"d3d11va")
        throw std::runtime_error("--hwaccel must be none, auto, qsv or d3d11va");
    if (local.decode_cuda && local.hwaccel != L"none")
        throw std::runtime_error("--decode cuda cannot be combined with --hwaccel auto/qsv/d3d11va");
    if (!local.backend.empty() && local.backend != "auto") {
        if (local.backend == "cpu") {
            local.gpu_off = true;
        } else {
            if (local.backend != kGpuBackend)
                throw std::runtime_error("--backend " + local.backend +
                                         " is unavailable in this " + kGpuBackend + " build");
            if (local.gpu_off)
                throw std::runtime_error("--gpu-off conflicts with --backend " + local.backend);
        }
    }
    if (!local.raw) {
        const bool ref_image = is_image_path(local.ref);
        const bool dist_image = is_image_path(local.dist);
        if (!local.image) {
            if (ref_image && dist_image) {
                local.image = true;
            } else if (ref_image != dist_image) {
                throw std::runtime_error(
                    "cannot compare an image with a video; use two images or two videos");
            }
        }
    }
    if (local.raw && local.image)
        throw std::runtime_error("--image cannot be combined with --raw");
    if (local.image && local.decode_cuda) {
        std::cerr << "warning: still images use the host decode + upload path; --decode cuda is ignored\n";
        local.decode_cuda = false;
    }
#ifdef VMAFX_ZEROCOPY_CUDA
    if (local.decode_cuda && !local.raw && !local.gpu_off) {
        // An explicitly selected adapter is part of the user's requested
        // configuration, not a zero-copy capability hint. Validate it before
        // compatibility checks can route the run to pipe decode and hide a bad
        // device ordinal. Unsupported codecs/formats still use the normal pipe
        // fallback after a valid device has been confirmed.
        if (local.cuda_device_explicit) validate_cuda_decode_device(local);
        try {
            return do_score_cuda_zero(local);
        } catch (const ZeroCopyUnavailable &e) {
            std::cerr << "warning: zero-copy CUDA path unavailable: " << e.what()
                      << "; falling back to pipe decode\n";
        }
    }
#endif

    if (local.raw || local.image)
        return do_score_pipe(local, local.raw ? "raw" : "image");

    std::vector<HwAccel> candidates;
    if (local.hwaccel == L"none") {
        candidates.push_back(HwAccel::None);
    } else if (local.hwaccel == L"auto") {
        candidates = {HwAccel::Qsv, HwAccel::D3d11va, HwAccel::None};
    } else if (local.hwaccel == L"qsv") {
        candidates = {HwAccel::Qsv, HwAccel::None};
    } else if (local.hwaccel == L"d3d11va") {
        candidates = {HwAccel::D3d11va, HwAccel::None};
    } else {
        throw std::runtime_error("--hwaccel must be none, auto, qsv or d3d11va");
    }

    for (size_t i = 0; i < candidates.size(); ++i) {
        const HwAccel hw = candidates[i];
        const char *name = hw == HwAccel::Qsv ? "qsv" :
                           hw == HwAccel::D3d11va ? "d3d11va" : "pipe";
        try {
            return do_score_pipe(local, name, hw);
        } catch (const DecodeFailure &e) {
            if (hw == HwAccel::None || i + 1 == candidates.size()) throw;
            std::cerr << "warning: " << name << " decode failed: " << e.what()
                      << "; discarding this scoring pass and retrying from frame 0\n";
            // A decoder that fails after submitting pictures must restart with
            // software decode, rather than trying to continue a partial pass.
            if (e.decoded_frames > 0) {
                candidates.resize(i + 2);
                candidates[i + 1] = HwAccel::None;
            }
        }
    }
    throw std::runtime_error("no decode candidate was run");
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
                  << ",\"kind\":\"" << (vi.is_image ? "image" : "video") << "\""
                  << ",\"codec\":\"" << json_escape(vi.codec_name) << "\""
                  << ",\"format\":\"" << json_escape(vi.format_name) << "\""
                  << ",\"rgb\":" << (vi.is_rgb ? "true" : "false")
                  << ",\"animated\":" << (vi.animated ? "true" : "false")
                  << ",\"color_range\":\"" << json_escape(vi.color_range) << "\""
                  << ",\"color_primaries\":\"" << json_escape(vi.color_primaries) << "\""
                  << ",\"color_transfer\":\"" << json_escape(vi.color_transfer) << "\""
                  << ",\"color_space\":\"" << json_escape(vi.color_space) << "\""
                  << ",\"nb_frames\":" << vi.nb_frames;
        if (vi.is_image) {
            const ImageHdrMetadata hdr = probe_image_hdr_metadata(ffprobe, input);
            std::cout << ",\"hdr_metadata\":";
            write_image_hdr_raw_json(std::cout, hdr);
        } else {
            const DoviProbe dv = probe_dovi_profile(ffprobe, input);
            std::cout << ",\"dovi\":{\"present\":" << (dv.present ? "true" : "false")
                      << ",\"profile\":" << dv.profile
                      << ",\"level\":" << dv.level
                      << ",\"bl_present\":" << (dv.bl ? "true" : "false")
                      << ",\"el_present\":" << (dv.el ? "true" : "false") << "}";
        }
        std::cout << "}" << std::endl;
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
        else if (a == L"--image") opt.image = true;
        else if (a == L"--keep-dynamic-hdr") opt.keep_dynamic_hdr = true;
        else if (a == L"--hwaccel") opt.hwaccel = need_value(i, argc, argv);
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
        else if (a == L"--cuda-device") {
            opt.cuda_device = need_value(i, argc, argv);
            opt.cuda_device_explicit = true;
        }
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
