# vmafx-score 源码

`main.cpp` 是 FFmpegFreeUI 插件使用的媒体模式评分器。它不包装 `vmaf.exe` CLI，而是通过 ffmpeg 管道读取 `yuv420p` / `yuv420p10le`，直接调用 libvmaf/vmafx API，输出 JSONL 进度和汇总 JSON。

从 0.2.1 起还支持静态图片：`--image` 强制图片模式；省略时两路扩展名都是图片会自动进入图片模式。图片不会走视频解码器，也不允许和视频混评。AVIF 的 RGB/YUV、JPEG 的 BT.601 全范围、JPEG XL 的 XYB→RGB 都用显式 `zscale` 色彩链处理，细节见 [`docs/images.md`](../../docs/images.md)。0.2.2 起图片模式会额外输出 HDR 静态元数据报告；0.2.3 起 HDR 视频默认使用 base-HDR 动态元数据剥离。

同一份源码有三种构建：

| 构建 | 宏 | 解码 | 用途 |
| --- | --- | --- | --- |
| CPU | 无 CUDA 宏 | FFmpeg 软解 → pipe | 兜底 |
| 旧 CUDA | `-DVMAFX_ENABLE_CUDA` | FFmpeg 软解 → pipe，CUDA 预分配帧 | 零拷贝不可用时的 CUDA 回退 |
| 零拷贝 CUDA | `-DVMAFX_ENABLE_CUDA -DVMAFX_ZEROCOPY_CUDA` | `h264_cuvid` / `hevc_cuvid` 硬解，设备帧直接导入 VMAFx | SDR + HDR 主力路径；HDR 设备侧转 ICtCp，并输出元数据报告 |

普通 CPU 评分器另外支持 Intel 视频硬解：视频评分可传 `--hwaccel auto`（依次尝试 QSV、D3D11VA、软件解码），也可指定 `qsv` 或 `d3d11va`。此选项只改变 FFmpeg 解码方式，VMAF 计算仍在 CPU；自动模式遇到启动、读帧、非完整帧或退出错误时会从头重试下一条路径。结果的 `decode` 字段报告实际成功路径（`qsv`、`d3d11va` 或 `pipe`）。静态图片不使用此选项。

零拷贝构建额外支持 `--decode cuda`；其他构建会拒绝该参数。零拷贝的帧生命周期、回退矩阵和验证数据见 [`docs/zero-copy.md`](../../docs/zero-copy.md)。

HDR-VMAF 在 CUDA 构建下不再强制 CPU。CUDA 零拷贝路径在设备侧把 10-bit P010 PQ/BT.2020 转成模型要求的 16-bit ICtCp，并按模型显示尺寸缩放（4K → 1080 也在 GPU）；普通 CUDA 构建仍走“主机 zimg 转换 → 上传设备池”。HIP/SYCL 构建现在也启用 GPU 特征路径（`use_gpu = !gpu_off`），输入 10-bit 主机帧由 VMAFx 转成模型 target 后上传设备。

CUDA 零拷贝路径默认按 Netflix HDR-VMAF 的 format-agnostic 语义走 base-HDR：在 decoded frame、packet 和 coded side data 三处移除 Dolby Vision RPU / HDR10+ 动态元数据；静态 mastering display / MaxCLL/MaxFALL 保留用于诊断。DoVi profile 5 不再被拒绝，按解码出的像素评分（其分数不代表 HDR10 兼容交付质量）；profile 7/8 按 base-HDR 评分。需要旧的完整动态报告时加 `--keep-dynamic-hdr`。设计见 [`docs/hdr-metadata.md`](../../docs/hdr-metadata.md)。

## 依赖

- VMAFx / libvmaf 头文件与静态库或导入库
- zimg（运行时 `libzimg-2.dll`；HDR 主机转换需要）
- CUDA Toolkit（仅 CUDA/零拷贝构建）
- Windows SDK（`windows.h`）
- MinGW-w64 g++ 或 MSVC（源码使用 C++20）

## 参考构建命令

以下命令是构建思路，路径按实际 VMAFx 构建产物调整：

```powershell
g++ -std=c++20 -O3 -DNDEBUG -municode -march=x86-64-v3 `
  -ffunction-sections -fdata-sections -flto -Wl,--gc-sections `
  src/vmafx-score/main.cpp `
  -I<vmafx>/core/include `
  -L<vmafx-build>/src `
  -lvmafx -lvmaf -lzimg `
  -o artifacts/vmafx-score.exe
```

`-march=x86-64-v3` 是发布基线（AVX2/BMI2/FMA，对应 Intel Haswell 2013+ / AMD Zen 2017+）；如需兼容更老的 CPU，去掉该 flag 回到 generic x86-64。`scripts/build-vendor-scorer.ps1`（SYCL/HIP）已默认启用同一组优化。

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
- 支持的输入：SDR/HDR、8/10-bit、yuv420p/yuv420p10le；静态图片格式见 `docs/images.md`
- 结果字段：`backend`（`cuda` / `hip` / `sycl` / `cpu`）、`kind`（`video` / `image`）、`decode`（`cuda` / `pipe` / `image`）、`device`、`pooled_metrics`、`metadata`（CUDA 零拷贝和图片模式有 `available=true`，pipe 视频为 `available=false`）
