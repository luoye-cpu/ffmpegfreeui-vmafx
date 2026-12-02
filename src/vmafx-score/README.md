# vmafx-score 源码

`main.cpp` 是 FFmpegFreeUI 插件使用的媒体模式评分器。它不包装 `vmaf.exe` CLI，而是通过 ffmpeg 管道读取 `yuv420p` / `yuv420p10le`，直接调用 libvmaf/vmafx API，输出 JSONL 进度和汇总 JSON。

同一份源码有三种构建：

| 构建 | 宏 | 解码 | 用途 |
| --- | --- | --- | --- |
| CPU | 无 CUDA 宏 | FFmpeg 软解 → pipe | 兜底、HDR 主机评分 |
| 旧 CUDA | `-DVMAFX_ENABLE_CUDA` | FFmpeg 软解 → pipe，CUDA 预分配帧 | 零拷贝不可用时的 CUDA 回退；HDR 的 GPU 路径 |
| 零拷贝 CUDA | `-DVMAFX_ENABLE_CUDA -DVMAFX_ZEROCOPY_CUDA` | `h264_cuvid` / `hevc_cuvid` 硬解，设备帧直接导入 VMAFx | SDR 8/10-bit 主力路径 |

零拷贝构建额外支持 `--decode cuda`；其他构建会拒绝该参数。零拷贝的帧生命周期、回退矩阵和验证数据见 [`docs/zero-copy.md`](../../docs/zero-copy.md)。

HDR-VMAF 在 CUDA 构建下不再强制 CPU：10-bit 输入先在主机用 zimg 转成模型要求的 16-bit ICtCp，再上传到 CUDA 设备池，特征提取和 pooling 在 GPU 上执行。它不是零拷贝；HIP/SYCL 构建仍回退主机评分。

## 依赖

- VMAFx / libvmaf 头文件与静态库或导入库
- zimg（运行时 `libzimg-2.dll`；HDR 主机转换需要）
- CUDA Toolkit（仅 CUDA/零拷贝构建）
- Windows SDK（`windows.h`）
- MinGW-w64 g++ 或 MSVC（源码使用 C++20）

## 参考构建命令

以下命令是构建思路，路径按实际 VMAFx 构建产物调整：

```powershell
g++ -std=c++17 -O2 -DNDEBUG `
  src/vmafx-score/main.cpp `
  -I<vmafx>/core/include `
  -L<vmafx-build>/src `
  -lvmafx -lvmaf -lzimg `
  -o artifacts/vmafx-score.exe
```

旧 CUDA 构建追加：

```powershell
-DVMAFX_ENABLE_CUDA -municode -I<cuda>/include
-L<cuda>/lib/x64 -lcuda
```

零拷贝构建在旧 CUDA 基础上再追加 `-DVMAFX_ZEROCOPY_CUDA`。

运行时需要把 `libvmafx-1.dll`、`libvmaf-3.dll`、`libzimg-2.dll` 及 MinGW 运行库放在 `vmafx-score.exe` 同目录。实际发布包请附上 VMAFx 的版本、commit 和补丁，以满足 EUPL 的源码提供义务。

## 输出

- stdout：每行一个 JSON 对象，`event` 为 `progress` 或 `result`
- 退出码：0 成功；非 0 时 stderr 带错误信息
- 支持的输入：SDR/HDR、8/10-bit、yuv420p/yuv420p10le；具体选项见 `main.cpp` 的参数解析
- 结果字段：`backend`（`cuda` / `cpu`）、`decode`（`cuda` / `pipe`）、`device`、`pooled_metrics`
