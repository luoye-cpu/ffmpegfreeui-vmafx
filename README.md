# VMAFx Bridge for FFmpegFreeUI

把 VMAFx/VMAF 评分能力以独立标签页接入 **FFmpegFreeUI 6.6.5**。插件复用宿主原生“简易质量评测”整页，只负责界面、参数和进程调度；评分器是独立的 `vmafx-score.exe` / `vmafx-score-cuda-zc.exe` / `vmafx-score-sycl.exe` / `vmafx-score-hip.exe`，不修改宿主内置 VMAF 表单。

> 非官方社区项目，与 Netflix、VMAFx、FFmpegFreeUI 官方无隶属关系或背书。

![VMAFx 评测页](docs/summary.png)

## 兼容性

| 项目 | 要求 |
| --- | --- |
| 宿主 | FFmpegFreeUI 6.6.5（Windows x64） |
| 运行时 | .NET 11 Desktop Runtime（宿主自身要求） |
| 插件位置 | `FFmpegFreeUI.exe` 同目录下的 `Plugin\VmafxBridge.3fui.dll` |
| 评分器 | `vmafx-score.exe`（CPU）、`cuda\vmafx-score-cuda.exe`（旧 CUDA）、`cuda\vmafx-score-cuda-zc.exe`（零拷贝）、`sycl\vmafx-score-sycl.exe`（Intel SYCL）、`hip\vmafx-score-hip.exe`（AMD HIP）；可内嵌在插件 DLL 中，也可放在 `Plugin\VmafxBridge\` |
| FFmpeg | 用户自备 `ffmpeg.exe` / `ffprobe.exe`；插件优先读取宿主设置，再查插件目录、宿主目录、`PATH` |
| 零拷贝 CUDA | NVIDIA GPU、FFmpeg 8（`avcodec-63.dll`，含 CUDA 解码器）、VMAFx CUDA 构建的 `libvmafx-1.dll` |
| Intel / AMD GPU | 需要对应后端编译的 `vmafx-score-sycl.exe` / `vmafx-score-hip.exe`；当前版本是主机解码 + GPU 上传，不是零拷贝 |

插件按 6.6.5 的 `解析AutoVmaf模型` / `选择同档Vmaf模型` 逻辑选择模型。宿主升级后如果内部接口变化，插件可能需要重新适配。

## 评分后端

页面顶部 `VMAFx GPU` 下拉框：

- **自动**：按 NVIDIA CUDA → Intel SYCL → AMD HIP → CPU 的顺序，选择第一个通过 `gpu-info` 探测的后端。
- **NVIDIA CUDA**：优先零拷贝 `vmafx-score-cuda-zc.exe`；不可用时回退旧 CUDA。
- **Intel SYCL**：`sycl\vmafx-score-sycl.exe`，主机帧上传到 SYCL 设备评分；Windows 上不是零拷贝。
- **AMD HIP**：`hip\vmafx-score-hip.exe`，主机帧上传到 HIP 设备评分；Windows 上不是零拷贝。
- **CPU**：使用 CPU zimg 评分器。

SYCL/HIP 评分器缺失时，组合框保留用户选择并提示“未安装 … 评分器；评测将回退 CPU”，不会伪装成功；驱动初始化失败或设备不可见时才回到“自动”。自动模式最终落到 CPU，不会崩溃。HDR 模型始终走主机 zimg 路径。

零拷贝路径仅适用于 CUDA，过程是：

1. FFmpeg 用 `h264_cuvid` / `hevc_cuvid` 硬解，输出 `AVFrame`（NV12/P010，带设备帧）；
2. 直接把 `AVFrame` 的 surface 导入 VMAFx CUDA 上下文，不经过 `ffmpeg stdout`，不做 CPU 帧回读；
3. VMAFx 在 GPU 上完成特征提取与评分；
4. 生产者只按 `vmafx_context_max_in_flight()` 保留有限数量的输入帧，超过后释放最老的一对，显存有界。

详见 [`docs/zero-copy.md`](docs/zero-copy.md) 与 [`docs/backends.md`](docs/backends.md)。

## 安装

### 一键安装器（实验性）

把 `VmafxBridge-Installer-*.exe` 放到 `FFmpegFreeUI.exe` 同目录，退出 FFmpegFreeUI 后双击。安装器会：

1. 写入 `Plugin\VmafxBridge.3fui.dll`；
2. 如存在旧的 `Plugin\VmafxBridge` 目录，改名为 `VmafxBridge.legacy-时间` 保留；
3. 尝试清理自身。它会启动一次性临时 PowerShell 清理脚本重试删除；不写注册表。Windows 仍占用文件时保留隐藏临时文件，可手动删除，不影响插件。

安装器是未签名 exe，Windows SmartScreen 可能提示；不放心可以直接用单文件 DLL 手动安装。

### 手动安装

把 `VmafxBridge.3fui.dll` 放到：

```text
<FFmpegFreeUI 目录>\Plugin\VmafxBridge.3fui.dll
```

单文件 DLL 首次运行会用内嵌的 `7zr.exe` 解压 `VmafxBridge.Runtime.7z` 到 `%LOCALAPPDATA%\VmafxBridge\runtime-<构建ID>`；不可写时依次回退到 `%TEMP%`、宿主目录的 `VmafxBridge-runtime`、插件目录的 `VmafxBridge-runtime`。运行时使用 7z LZMA2 极限压缩（`-mx=9 -mmt=1`），包含 CPU/CUDA 零拷贝/Intel SYCL/AMD HIP 四套评分器、17 个模型、zimg、MinGW 运行库和 CUDA 库；AMD HIP 目录同时带 `amdhip64_7.dll` 与 `amd_comgr_3.dll`。Intel SYCL 走 Level Zero，不加载 `sycl-jit.dll`。AMD HIP 未在 AMD 真机上验证，未检测到设备时回退 CPU；自建 HIP 可替换 `hip\`。

## 构建

前置条件：.NET 11 SDK、Windows x64、LakeUI 源码、MinGW-w64、CUDA Toolkit（零拷贝评分器），以及可用的 VMAFx 评分器/运行库。

```powershell
# 1. 准备 LakeUI 5.506
git clone https://github.com/Lake1059/LakeUI.git external/LakeUI
git -C external/LakeUI checkout 6a1d806a1bcb5cfd99ace5b8450b42cf077b7823

# 2. 用已有评分器目录生成运行时 7z（默认 -mx=9 -mmt=1）
./build.ps1 -LakeUIProject "$PWD/external/LakeUI/LakeUI/LakeUI.vbproj" `
  -ScorerDir "C:\path\to\vmafx-runtime"

# 3. 构建插件 + 安装器
./build.ps1 -LakeUIProject "$PWD/external/LakeUI/LakeUI/LakeUI.vbproj" `
  -ScorerDir "C:\path\to\vmafx-runtime"
```

产物在 `artifacts/`：

- `artifacts/plugin/VmafxBridge.3fui.dll`
- `artifacts/installer/VmafxBridge-Installer.exe`
- `artifacts/VmafxBridge-runtime.7z`（提供 `-ScorerDir` 时；如需旧 zip 可显式传 `-RuntimeZip`）

`src/vmafx-score/main.cpp` 是评分器源码；它需要 VMAFx/libvmaf 的头文件和库，具体构建说明见 `src/vmafx-score/README.md`。仓库不提交 `vmafx-score.exe` 和运行库二进制。

## 功能与限制

- 汇总 / 逐帧 / 日志三页；逐帧曲线、明细表、CSV 导出。
- 模型覆盖 VMAF v1.0.16 与 HDR-VMAF v1.1.8 的 3H/5H/1.5H/4K/HFR 组合，另含 `vmaf_v0.6.1neg`。
- AUTO 以参考片分辨率、帧率和容器 HDR 标记为依据；显式 HDR 预设只影响输入色彩标记，不强制改变 AUTO 模型族。
- SDR 8-bit 与 10-bit 走零拷贝 CUDA；10-bit SDR 用 P010 设备帧。
- HDR-VMAF 的 `conversion_target` 需要主机帧，零拷贝不适用；插件自动改用主机 zimg 路径，仍然调用 VMAFx，但不是 GPU 零拷贝。
- raw 输入、trim、输出缩放、参考/对比尺寸不一致、奇数尺寸、请求位深与输入位深不一致会自动回退到 FFmpeg 管道路径；奇数尺寸的 4:2:0 帧按 ceil 计算 chroma，不会越界。
- 不打包 ffmpeg；没有可用 `ffmpeg.exe`/`ffprobe.exe` 时无法评分。
- HDR 测试 MKV 若容器未写 transfer 标记，AUTO 会按 SDR 处理；需要手动选 HDR 模型 + PQ 预设。

## 验收结果

2026-12-01，RTX 4060 Laptop + Intel RaptorLake-S iGPU、FFmpeg 8、VMAFx CUDA/SYCL+zimg：

| 用例 | 结果 |
| --- | --- |
| 30 帧 1080p V1 3H，零拷贝 CUDA | `64.044062`，与 CPU/旧 CUDA 一致 |
| 300 帧 1080p V1 3H，零拷贝 CUDA | `64.043291`，与 CPU 一致；5.69 s vs CPU 13.54 s |
| 30 帧 1080p V1 3H，Intel SYCL | `64.044062`，与 CUDA 完全一致；约 3.7 fps |
| 10-bit SDR V1 3H，零拷贝 CUDA | 与 CPU 完全一致 |
| HDR-VMAF 10-bit，主机 zimg | `12.84`，与 CPU 一致 |
| raw / trim / scale / 尺寸不一致 / 奇数尺寸 / 位深不匹配 | 均成功回退到 pipe，无崩溃 |
| AMD HIP | 本机无 AMD GPU/ROCm；UI 正确提示未安装并回退 CPU，真实二进制待有 HIP SDK 的 AMD 机器构建 |

## 许可证

本仓库原创代码按 **GPL-3.0-only** 发布，见 `LICENSE`。第三方组件保留各自许可证，详见 `THIRD-PARTY-NOTICES.md` 与 `LICENSES/`。

特别是：LakeUI 为 GPL-3.0；VMAFx 上游为 EUPL-1.2；Netflix VMAF 为 BSD-2-Clause-Patent；MinGW 运行库带 GCC Runtime Library Exception。发布二进制前请确认对应源码获取方式和全部 notices。
