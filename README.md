# VMAFx Bridge 0.3.0 for FFmpegFreeUI

把 **FFmpegFreeUI 6.6.10 / 6.6.11** 自带的“简易质量评测”页面适配为独立插件页，保留质量评测控件和流程，并适配宿主的 Auto 分档、全局界面缩放及图表弹窗布局。插件只替换 VMAF 的评分执行：不再调用 FFmpeg 的 `libvmaf` 滤镜，而是调用 VMAFx 的 `vmafx-score`；PSNR、SSIM、XPSNR 仍由宿主 FFmpeg 执行。

页面顶部新增一行“加速后端 / 显卡 / 检测”，用于选择 CPU、具体 GPU，或“Intel 硬件解码 + CPU 评分”的低负载模式。质量评测表单以 3FUI 的“简易质量评测”为基线；插件另有图片输入、插件页生命周期/状态保存、错误日志和弹窗适配，因此不宣称与宿主页面逐项完全相同。PSNR、SSIM、XPSNR 仍走 FFmpeg 路径，主要评测流程沿用宿主实现。

> 非官方社区项目，与 Netflix、VMAFx、FFmpegFreeUI 官方无隶属关系或背书。

## 兼容性

| 项目 | 要求 |
| --- | --- |
| 目标宿主 | FFmpegFreeUI 6.6.10（commit `9f3aa3489866d1357f7009976dd37b748b99c160`）及 6.6.11（commit `5a9bdec39f01a467dbe801b75f043b744c1013c8`），Windows x64 |
| 运行时 | .NET 11 Desktop Runtime（宿主自身要求） |
| 插件位置 | `FFmpegFreeUI.exe` 同目录下的 `Plugin\VmafxBridge.3fui.dll` |
| 运行时目录 | `Plugin\VmafxBridge\`，或使用内嵌运行时的单文件 DLL |
| FFmpeg | 用户自备 `ffmpeg.exe` / `ffprobe.exe`；查找顺序为 `VMAFX_FFMPEG`、宿主当前选中版本/替代进程、评分运行时目录、插件目录、`PATH`。ffprobe 优先配对已选 FFmpeg，并兼容 `VMAFX_FFPROBE` |
| 评分器 | `vmafx-score.exe`（CPU）、`cuda\vmafx-score-cuda.exe`（CUDA）、`cuda\vmafx-score-cuda-zc.exe`（零拷贝备用）、`hip\vmafx-score-hip.exe`（AMD HIP）、`sycl\vmafx-score-sycl.exe`（Intel SYCL） |
| 模型 | VMAFx 运行时 `models\` 目录中的 JSON 模型；插件通过 `vmafx-score --list-models` 生成下拉框 |

## 页面

顶部行：

- **加速后端**：`无（CPU）` / `N卡（NVIDIA CUDA）` / `A卡（AMD HIP）` / `I卡（Intel SYCL）` / `核显低负载（Intel 硬解 + CPU 计算）`。最后一项与 SYCL GPU 评分不同：VMAF 始终在 CPU 计算，仅尝试 Intel QSV/D3D11VA 视频解码。
- **显卡**：按所选后端枚举设备，显示“显卡 N · 名称 · 显存”；CPU 显示“显卡 0 · CPU（软件评分）”。
- **检测**：重新枚举当前后端的设备。
- **状态提示**：显示当前选择、设备名称或后端不可用原因。

后端、显卡选择和页面状态会写入 `quality-ui.json`，下次打开页面自动恢复。默认位置为 `%LOCALAPPDATA%\VmafxBridge\`；启用便携模式时写入插件旁的 `VmafxBridge-Portable\`。

页面保留 3FUI 质量评测的主要控件与流程：原视频路径、添加对比文件、评测时长、起始时间、指标勾选、模型、SubSample、Pooling、文件列表、评测/清理/导出和图表。插件增加静态图片输入（图片只能与图片对比）、独立 VMAFx 后端，以及插件数据目录中的页面状态和日志；这些插件适配意味着它并非原版页面的逐项相同副本。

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
   - SYCL：`sycl\vmafx-score-sycl.exe`，新版通过 `--device <index>` 选卡；旧版仅兼容已验证的默认设备。
   - CPU：根目录 `vmafx-score.exe`。
   - 核显低负载：根目录 CPU 评分器加 `--gpu-off --hwaccel auto`，依次尝试 QSV、D3D11VA，再回退软件解码；结果显示实际解码路径。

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
```

### 单文件 DLL

如果构建时传入 `-RuntimeArchive`，运行时会被压缩进插件 DLL。首次运行解压到数据目录下的 `runtime-<构建ID>`，不需要外部 `Plugin\VmafxBridge` 目录。默认数据目录是 `%LOCALAPPDATA%\VmafxBridge\`。

### 便携模式

在 `VmafxBridge.3fui.dll` 旁创建空目录 `VmafxBridge-Portable\`，再启动宿主。设置、日志和内嵌运行时将全部保存在该目录（包括 `quality-ui.json`、`plugin.log`、`scorer.log` 和 `runtime-*`）；插件不会把这些数据写入 `%LOCALAPPDATA%`。目录必须可写。关闭宿主后可将插件目录整体移动到另一台电脑；FFmpegFreeUI、FFmpeg 和 GPU 驱动仍需分别满足运行要求。

### 安装器

把 `VmafxBridge-Installer-*.exe` 放到 `FFmpegFreeUI.exe` 同目录，退出 FFmpegFreeUI 后双击。安装器只写 `Plugin\VmafxBridge.3fui.dll`，不写注册表；如果存在旧的 `Plugin\VmafxBridge` 目录，会改名为 `VmafxBridge.legacy-时间` 保留。安装器未签名，SmartScreen 可能提示。

## 构建

前置条件：.NET 11 SDK、Windows x64、目标宿主的 `LakeUI.dll`（或 LakeUI 源码）、可用的 VMAFx 评分器与模型。

完整的构建、测试和发布检查见 [`docs/BUILD.md`](docs/BUILD.md) 与 [`docs/RELEASE.md`](docs/RELEASE.md)；常见运行问题见 [`docs/TROUBLESHOOTING.md`](docs/TROUBLESHOOTING.md)。

```powershell
# 外部运行时目录模式（当前开发验证使用）
dotnet build .\src\plugin\VmafxBridge.vbproj -c Release `
  -p:LakeUIAssembly="C:\path\to\FFmpegFreeUI\LakeUI.dll" `
  -p:RuntimeZip= -p:RuntimeArchive= -p:SevenZiprPath=

# 带运行时 7z 和安装器（Standard = CUDA + SYCL；Full 追加 AMD HIP）
.\build.ps1 -LakeUIAssembly "C:\path\to\FFmpegFreeUI\LakeUI.dll" `
  -ScorerDir "C:\path\to\vmafx-runtime" `
  -FfmpegRuntimeDir "C:\path\to\FFmpeg8\bin" `
  -Edition Standard   # 或 Full
```

传入 `-ScorerDir` 时按版本（`-Edition`）校验并打包：**Standard**（默认）要求 CUDA（零拷贝 + 传统回退）与 Intel SYCL 的 scorer 和运行库齐全；**Full** 在此基础上追加 AMD HIP 评分器与 HIP 运行库。未选中的后端目录不会进入发布包（Standard 约 11 MB，Full 约 39 MB，差异主要来自 HIP 的 `amd_comgr_3.dll`）。`-FfmpegRuntimeDir` 仅预检零拷贝 CUDA 所需的 FFmpeg 8 DLL，并校准 cuda 目录捆绑的 MinGW 运行库与宿主工具链一致，不会将 FFmpeg 打入插件。若目标宿主缺少匹配 DLL，CUDA 会回退到传统 CUDA scorer。

产物：

- `src\plugin\bin\Release\net11.0-windows10.0.17763.0\VmafxBridge.dll`
- `artifacts\plugin\VmafxBridge.3fui.dll`
- `artifacts\installer\VmafxBridge-Installer.exe`（未传 `-SkipInstaller` 时）
- `artifacts\VmafxBridge-runtime-standard.7z`（`-Edition Standard`，默认：CUDA + SYCL）
- `artifacts\VmafxBridge-runtime-full.7z`（`-Edition Full`：再加 AMD HIP）

`src\vmafx-score\main.cpp` 是评分器源码；支持 `--device N`、`--list-devices` 及 Intel 解码选项 `--hwaccel auto|qsv|d3d11va`。自动模式依次尝试 Intel QSV、D3D11VA 和软件解码，失败后从头重跑评分。具体构建说明见 `src\vmafx-score\README.md`。

## 历史验收结果（FFmpegFreeUI 6.6.5）

以下历史记录不能代替 6.6.10 宿主验收。2026-12-02，RTX 4060 Laptop，FFmpegFreeUI 6.6.5，VMAFx 运行时 `vmaf_v1.0.16_3d0h`；Intel 解码一致性于 2026-12-15 验证：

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
| Intel D3D11VA 硬解与软件解码 | 帧哈希一致；8-bit 与 10-bit 评分一致 |

## 限制

- AMD HIP 当前机器没有 AMD GPU，UI 会提示未检测到设备；真实 HIP 评分器待 AMD 机器验证。
- 新版 SYCL 评分器通过 `--list-devices` / `--device` 枚举和选卡；旧版评分器仅兼容默认设备。新版 SYCL 评分器已在 Intel RaptorLake-S 核显上完成设备枚举及 raw 同源评分，3FUI 页面内的真实媒体与 HDR-VMAF 验收仍待实测。另有独立的“核显低负载”选项使用 QSV/D3D11VA 解码、CPU 评分，不依赖 SYCL 评分器。
- HDR-VMAF 在 CUDA 零拷贝路径上已改为设备侧 10-bit P010 → 16-bit ICtCp，并按模型显示尺寸做 GPU 缩放；缩放 luma 用双线性，主机 zimg 下采样用 Lanczos、上采样用 bicubic，因此 4K→1080 自评约 99.75，同尺寸路径约 99.9995。
- HDR-VMAF 在 HIP/SYCL 上已启用 GPU 特征路径；10-bit 主机帧由 VMAFx 转成模型 target 后上传设备。AMD HIP 无硬件未验证；Intel SYCL 已验证评分器启动、设备枚举和 SDR raw 同源评分，真实媒体及 HDR-VMAF 验收仍待实测；Intel D3D11VA 视频解码已单独验证。
- HDR 视频默认按 Netflix HDR-VMAF 的 format-agnostic 语义走 base-HDR：CUDA 零拷贝路径在 frame / packet / coded side data 三处移除 Dolby Vision RPU 和 HDR10+ 动态元数据；静态 mastering display / MaxCLL/MaxFALL 保留用于诊断。DoVi profile 5 不再被拒绝，按解码出的像素评分（其分数不代表 HDR10 兼容交付质量）；profile 7/8 按 base-HDR 评分。`--keep-dynamic-hdr` 可恢复旧的完整动态报告。图片模式仍从 ffprobe 和 AVIF/PNG 容器字段生成静态元数据报告；pipe 视频没有 frame side data，返回 `metadata.available=false`。
- HDR/SDR 混合 transfer 会被拒绝；HLG 明确拒绝（HDR-VMAF v1.1.8 不支持）。
- 图片模式暂时只评静态图；动画 AVIF/WebP/GIF/JXL 会提示抽帧或按视频处理。图片解码依赖宿主 FFmpeg 的 AV1/JXL/HEIF 等解码器，插件不捆绑这些解码器。
- 不打包 FFmpeg；没有可用的 `ffmpeg.exe` / `ffprobe.exe` 时无法执行 PSNR/SSIM/XPSNR，也无法解码视频或图片供 VMAFx 评分。

## 许可证

本仓库原创代码按 **GPL-3.0-only** 发布，见 `LICENSE`。第三方组件保留各自许可证，详见 `THIRD-PARTY-NOTICES.md` 与 `LICENSES/`。

特别是：LakeUI 为 GPL-3.0；VMAFx 上游为 EUPL-1.2；Netflix VMAF 为 BSD-2-Clause-Patent；MinGW 运行库带 GCC Runtime Library Exception。发布二进制前请确认对应源码获取方式和全部 notices。
