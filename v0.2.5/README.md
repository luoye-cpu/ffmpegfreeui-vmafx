# VMAFx Bridge 0.2.5（FFmpegFreeUI 插件）

把 VMAFx 评分器接到 FFmpegFreeUI 6.6.5 的独立插件页。插件只新增“VMAFx 评测”标签，不替换宿主内置 VMAF。

## 安装

推荐用发布页的 `VmafxBridge-Installer-7z-0.2.5.7z`：

1. 解压得到 `VmafxBridge-Installer-7z.exe`。
2. 退出 FFmpegFreeUI。
3. 把安装器放到 `FFmpegFreeUI.exe` 同目录，双击运行；静默安装用 `/quiet`。

安装器只写 `Plugin\VmafxBridge.3fui.dll`。已存在的 `Plugin\VmafxBridge` 目录会改名为 `VmafxBridge.legacy-时间` 保留。安装器未签名，SmartScreen 可能提示。

## 功能

- 加速后端：无（CPU）、N卡（NVIDIA CUDA）、A卡（AMD HIP）、I卡（Intel SYCL）、核显低负载（Intel 硬解 + CPU 计算）。
- HDR：默认读取容器元数据；剥离 Dolby Vision RPU 和 HDR10+ 动态元数据后评基础 HDR10；允许 DoVi profile 5；支持 PQ / HLG / SDR 预设。
- AUTO 模型选择与 3FUI 6.6.5 一致：按参考片 `max(宽,高) >= 3840` 判 4K，`fps >= 48` 判 HFR；4K 优先 1.5H，非 4K 优先 3H；HDR 优先同档 HDR 模型；同档优先 V1，缺失时回退 V0 NEG。
- 支持裁剪开始/时长、缩放、线程数、子采样；逐帧曲线、帧表、日志、CSV 导出。
- 单文件 DLL 内嵌精简 runtime（CPU + CUDA 评分器、16 个模型）。首次评分释放到 `%LOCALAPPDATA%\VmafxBridge\runtime-<构建ID>`，不可写时回退 `%TEMP%` 或宿主目录。
- 仍需用户自备可用的 `ffmpeg.exe` / `ffprobe.exe`；优先读取宿主设置，其次插件目录、宿主目录、`C:\PLAN\FFmpeg` 和 `PATH`。

## 本包范围

本发布包含 CPU 与 NVIDIA CUDA 评分器。AMD HIP、Intel SYCL 评分器不在包内，UI 选择时会提示未安装；需要时把对应运行时目录放进 `Plugin\VmafxBridge\` 或重新制作内嵌 runtime。

## 构建

前置条件：.NET 11 SDK、Windows x64、LakeUI 源码。

```powershell
# 1. 构建插件（RuntimeZip 为空时生成不带内嵌运行时的 DLL）
dotnet build .\src\plugin\VmafxBridge.vbproj -c Release `
  -p:LakeUIProject="C:\path\to\LakeUI\LakeUI\LakeUI.vbproj" `
  -p:RuntimeZip="C:\path\to\VmafxBridge-runtime.zip"

# 2. 构建单文件安装器
dotnet publish .\src\installer\VmafxBridgeInstaller.csproj -c Release -r win-x64 `
  --self-contained false -p:PublishSingleFile=true `
  -p:PluginDllPath="C:\path\to\VmafxBridge.3fui.dll"
```

## 验证（2026-12-15）

- 隔离目录 `/quiet` 安装成功，安装出的 DLL 为 8,378,368 字节，SHA256 `A1EA6CF8A1A6AA039410A9D126845E65AFD4276CDFEB6211CAA156F87225044A`。
- CPU SDR 30 帧 `mean=62.471751`；CUDA 同一素材 `mean=62.471751`。
- CUDA `--list-devices` 枚举 `NVIDIA GeForce RTX 4060 Laptop GPU`（CUDA driver 13.5）。
- HDR 30 帧 `mean=60.674668`；10-bit 素材 `mean=79.357316`。
- `--hwaccel auto` 在无 qsv/d3d11va 环境下回退软解，分数与 CPU 一致。

## 许可证

本目录原创代码按仓库根目录 `LICENSE`（GPL-3.0-only）发布。LakeUI 为 GPL-3.0；VMAFx 上游为 EUPL-1.2；Netflix VMAF 为 BSD-2-Clause-Patent；MinGW 运行库带 GCC Runtime Library Exception。第三方 notices 见仓库根目录。
