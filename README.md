# VMAFx Bridge for FFmpegFreeUI

把 **FFmpegFreeUI 6.6.5** 自带的“简易质量评测”页面完整复制为独立插件页，保留原页面的文件列表、拖入、PSNR/SSIM/VMAF/XPSNR、模型/池化/子采样、AUTO 模型、时长/起始时间、日志、JSON 解析、逐帧数据、图表、CSV/复制和页面状态保存。插件只替换 VMAF 的评分执行：不再调用 FFmpeg 的 `libvmaf` 滤镜，而是调用 VMAFx 的 `vmafx-score`；PSNR、SSIM、XPSNR 仍由宿主 FFmpeg 执行。

页面顶部新增一行“加速后端 / 显卡 / 检测”，用于选择 CPU 或具体 GPU。除此之外，页面布局和交互与 3FUI 的“简易质量评测”保持一致。

> 非官方社区项目，与 Netflix、VMAFx、FFmpegFreeUI 官方无隶属关系或背书。

## 兼容性

| 项目 | 要求 |
| --- | --- |
| 宿主 | FFmpegFreeUI 6.6.5（Windows x64，commit `904d26b`） |
| 运行时 | .NET 11 Desktop Runtime（宿主自身要求） |
| 插件位置 | `FFmpegFreeUI.exe` 同目录下的 `Plugin\VmafxBridge.3fui.dll` |
| 运行时目录 | `Plugin\VmafxBridge\`，或使用内嵌运行时的单文件 DLL |
| FFmpeg | 用户自备 `ffmpeg.exe` / `ffprobe.exe`；插件优先读取宿主设置，再查宿主目录和 `PATH` |
| 评分器 | `vmafx-score.exe`（CPU）、`cuda\vmafx-score-cuda.exe`（CUDA）、`cuda\vmafx-score-cuda-zc.exe`（零拷贝备用）、`hip\vmafx-score-hip.exe`（AMD HIP）、`sycl\vmafx-score-sycl.exe`（Intel SYCL） |
| 模型 | VMAFx 运行时 `models\` 目录中的 JSON 模型；插件通过 `vmafx-score --list-models` 生成下拉框 |

## 页面

顶部行：

- **加速后端**：`无（CPU）` / `N卡（NVIDIA CUDA）` / `A卡（AMD HIP）` / `I卡（Intel SYCL）`。
- **显卡**：按所选后端枚举设备，显示“显卡 N · 名称 · 显存”；CPU 显示“显卡 0 · CPU（软件评分）”。
- **检测**：重新枚举当前后端的设备。
- **状态提示**：显示当前选择、设备名称或后端不可用原因。

后端和显卡选择会写入 `%LOCALAPPDATA%\VmafxBridge\quality-ui.json`，下次打开页面自动恢复。

页面主体完全复用 3FUI 的质量评测控件：原视频路径、添加对比视频、评测时长、起始时间、指标勾选、VMAF 模型、SubSample、Pooling、对比文件列表、开始评测、清除记录、清除全部、移除文件、移除全部、导出记录、图表窗口。原视频位置现在同时接受静态图片，添加对比文件也接受图片；图片只能和图片对比。

## 图片评测

评分器新增单帧图片模式，支持宿主 FFmpeg 能解码的 AVIF、JPEG XL、JPEG、PNG、WebP、BMP、TIFF、HEIC/HEIF、JP2 等静态图片。关键点：

- RGB AVIF（`gbrp`/`gbrap`）和 YUV AVIF 分开处理，不把 RGB 平面当 YUV。
- JPEG XL 的 XYB 是编码端内部变换，解码后按 RGB 评分；拒绝把 XYB 当传输像素格式。
- JPEG 按 BT.601 全范围解码，再转到 limited BT.709。
- HDR PQ 图片（AVIF/JXL）走 limited BT.2020/PQ/10-bit；HLG 仍明确拒绝。
- 图片 HDR 静态元数据（mastering display、MaxCLL/MaxFALL、DoVi 配置）由 ffprobe side data 和 AVIF/PNG 的 `mDCv`/`cLLi` 容器字段读取，输出独立的 `metadata` 报告；不改变 VMAF。
- 奇数尺寸先补到偶数；单帧 VMAF 不要用“自评必须 100”验收。

细节和格式矩阵见 [`docs/images.md`](docs/images.md)。

## 评分流程

1. PSNR / SSIM / XPSNR 仍由宿主 FFmpeg 执行，命令和解析逻辑与 3FUI 一致。
2. VMAF 由 `vmafx-score` 执行。插件把参考片、对比片、模型、缩放尺寸、子采样和起始/时长参数传给评分器，并读取其 JSON 逐帧结果。
3. 模型下拉框来自 VMAFx 运行时 `models` 目录，不再扫描宿主 FFmpeg 的模型字符串，也不再生成 3FUI 的“· CUDA”重复模型项。GPU 由顶部后端选择统一控制。
4. AUTO 的选型逻辑沿用 3FUI：按参考片分辨率判断 4K、按帧率判断 HFR、按 HDR 标记优先 HDR 模型，同档优先 V1，缺少时回退 V0 NEG。
5. 选择具体显卡后：
   - CUDA：优先 `cuda\vmafx-score-cuda-zc.exe`（存在且依赖齐全时），否则用 `cuda\vmafx-score-cuda.exe`；通过 `CUDA_VISIBLE_DEVICES=<index>` 和 `--cuda-device <index>` 锁定显卡。零拷贝 exe 在不支持的情况下会自行回退 pipe。
   - HIP：`hip\vmafx-score-hip.exe`，传 `--device <index>`。
   - SYCL：`sycl\vmafx-score-sycl.exe`，通过 `ONEAPI_DEVICE_SELECTOR=level_zero:<index>` 选卡；设备列表由同目录 `sycl-ls.exe --verbose` 解析。
   - CPU：根目录 `vmafx-score.exe`。

## 安装

### 外部运行时目录

把 `VmafxBridge.3fui.dll` 放到：

```text
<FFmpegFreeUI 目录>\Plugin\VmafxBridge.3fui.dll
```

把运行时目录放到：

```text
<FFmpegFreeUI 目录>\Plugin\VmafxBridge\
```

运行时目录至少包含：

```text
VmafxBridge\
  vmafx-score.exe
  models\
  cuda\vmafx-score-cuda.exe
  cuda\vmafx-score-cuda-zc.exe
  hip\vmafx-score-hip.exe
  sycl\vmafx-score-sycl.exe
  sycl\sycl-ls.exe
```

### 单文件 DLL

如果构建时传入 `-RuntimeArchive`，运行时会被压缩进插件 DLL。首次运行解压到 `%LOCALAPPDATA%\VmafxBridge\runtime-<构建ID>`，不需要外部 `Plugin\VmafxBridge` 目录。

### 安装器

把 `VmafxBridge-Installer-*.exe` 放到 `FFmpegFreeUI.exe` 同目录，退出 FFmpegFreeUI 后双击。安装器只写 `Plugin\VmafxBridge.3fui.dll`，不写注册表；如果存在旧的 `Plugin\VmafxBridge` 目录，会改名为 `VmafxBridge.legacy-时间` 保留。安装器未签名，SmartScreen 可能提示。

## 构建

前置条件：.NET 11 SDK、Windows x64、LakeUI 源码、可用的 VMAFx 评分器与模型。

```powershell
# 外部运行时目录模式（当前开发验证使用）
dotnet build .\src\plugin\VmafxBridge.vbproj -c Release `
  -p:LakeUIProject="C:\PLAN\3FUI\workspace\LakeUI-latest\LakeUI\LakeUI.vbproj" `
  -p:RuntimeZip= -p:RuntimeArchive= -p:SevenZiprPath=

# 带运行时 7z 和安装器
.\build.ps1 -LakeUIProject "C:\PLAN\3FUI\workspace\LakeUI-latest\LakeUI\LakeUI.vbproj" `
  -ScorerDir "C:\path\to\vmafx-runtime"
```

产物：

- `src\plugin\bin\Release\net11.0-windows10.0.17763.0\VmafxBridge.dll`
- `artifacts\plugin\VmafxBridge.3fui.dll`
- `artifacts\installer\VmafxBridge-Installer.exe`（未传 `-SkipInstaller` 时）
- `artifacts\VmafxBridge-runtime.7z`（传入 `-ScorerDir` 时）

`src\vmafx-score\main.cpp` 是评分器源码；新增了 `--device N` 与 `--list-devices`，用于 UI 枚举和锁定设备。具体评分器构建说明见 `src\vmafx-score\README.md`。

## 验收结果

2026-12-02，RTX 4060 Laptop，FFmpegFreeUI 6.6.5，VMAFx 运行时 `vmaf_v1.0.16_3d0h`：

| 用例 | 结果 |
| --- | --- |
| 15 帧 854x480 raw YUV，CPU 评分器 | `mean=90.932234` |
| 15 帧 854x480 raw YUV，CUDA 评分器 | `mean=90.932234`，与 CPU 一致 |
| 宿主页面，CPU 后端，PSNR/SSIM/VMAF/XPSNR | PSNR `39.059`、SSIM `0.978800`、VMAF `85.324`、XPSNR `32.649` |
| 宿主页面，N卡后端 + RTX 4060，PSNR/SSIM/VMAF/XPSNR | PSNR `39.059`、SSIM `0.978800`、VMAF `85.324`、XPSNR `32.649`；VMAFx 输出 `backend=cuda` |
| 后端切换 | 顶部显示 `N卡（NVIDIA CUDA）` 与 `显卡 0 · NVIDIA GeForce RTX 4060 Laptop GPU · 8.0 GB`，选择持久化 |
| HDR-VMAF 3d0h，320x180 10-bit PQ，CUDA 同源 | `mean=100.000000`，`backend=cuda` |
| HDR-VMAF 3d0h，320x180 10-bit PQ，CUDA + 模糊 | `mean=0.000000`，`backend=cuda`，与 CPU 一致 |
| HDR-VMAF 3d0h，1920x1080 10-bit PQ，CUDA 24 帧 | `mean=99.921276`，`backend=cuda`，GPU 利用率 39–62% |
| HDR-VMAF 零拷贝，1920x1080 10-bit PQ，CUDA 同源 | `mean=99.999460`，`decode=cuda` |
| HDR-VMAF 零拷贝，1920x1080 10-bit PQ，CUDA + 模糊 | `mean=19.062837`；主机 pipe 为 `19.105843`（Δ0.043） |
| HDR-VMAF 零拷贝，320x180 → 1920x1080 与 3840x2160 → 1920x1080 | 均在 `decode=cuda` 完成设备侧缩放与 ICtCp 转换 |
| HDR 元数据保真，mastering/CLL 只在一侧 | `metadata_score=0`、`presence_mismatch_frames=24`，VMAF 仍按像素给出 91.887170 |

## 限制

- AMD HIP 当前机器没有 AMD GPU，UI 会提示未检测到设备；真实 HIP 评分器待 AMD 机器验证。
- 当前 SYCL 评分器二进制不认识 `--device`，因此选卡靠 `ONEAPI_DEVICE_SELECTOR` 和 `sycl-ls`；未在 Intel GPU 上实测。
- HDR-VMAF 在 CUDA 零拷贝路径上已改为设备侧 10-bit P010 → 16-bit ICtCp，并按模型显示尺寸做 GPU 缩放；缩放 luma 用双线性，主机 zimg 下采样用 Lanczos、上采样用 bicubic，因此 4K→1080 自评约 99.75，同尺寸路径约 99.9995。
- HDR-VMAF 在 HIP/SYCL 上已启用 GPU 特征路径；10-bit 主机帧由 VMAFx 转成模型 target 后上传设备。真实 AMD/Intel 硬件尚未验收。
- HDR 视频默认按 Netflix HDR-VMAF 的 format-agnostic 语义走 base-HDR：CUDA 零拷贝路径在 frame / packet / coded side data 三处移除 Dolby Vision RPU 和 HDR10+ 动态元数据，只评基础 HDR10 像素；静态 mastering display / MaxCLL/MaxFALL 保留用于诊断。DoVi profile 5 没有 HDR10 base layer，会被拒绝；profile 7/8 允许剥离后评分。`--keep-dynamic-hdr` 可恢复旧的完整动态报告。图片模式仍从 ffprobe 和 AVIF/PNG 容器字段生成静态元数据报告；pipe 视频没有 frame side data，返回 `metadata.available=false`。
- HDR/SDR 混合 transfer 会被拒绝；HLG 明确拒绝（HDR-VMAF v1.1.8 不支持）。
- 图片模式暂时只评静态图；动画 AVIF/WebP/GIF/JXL 会提示抽帧或按视频处理。图片解码依赖宿主 FFmpeg 的 AV1/JXL/HEIF 等解码器，插件不捆绑这些解码器。
- 不打包 FFmpeg；没有可用的 `ffmpeg.exe` / `ffprobe.exe` 时无法执行 PSNR/SSIM/XPSNR，也无法解码视频或图片供 VMAFx 评分。

## 许可证

本仓库原创代码按 **GPL-3.0-only** 发布，见 `LICENSE`。第三方组件保留各自许可证，详见 `THIRD-PARTY-NOTICES.md` 与 `LICENSES/`。

特别是：LakeUI 为 GPL-3.0；VMAFx 上游为 EUPL-1.2；Netflix VMAF 为 BSD-2-Clause-Patent；MinGW 运行库带 GCC Runtime Library Exception。发布二进制前请确认对应源码获取方式和全部 notices。
