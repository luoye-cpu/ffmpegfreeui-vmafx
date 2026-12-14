# VMAFx Bridge 0.2.6（FFmpegFreeUI 插件）

把 VMAFx 评分器接到 FFmpegFreeUI 6.6.5 的独立插件页。插件只新增“VMAFx 评测”标签，不替换宿主内置 VMAF。

## 两个发布包

| 包 | 适用 | 内置后端 | 大小 |
| --- | --- | --- | --- |
| `VmafxBridge-Installer-7z.exe` | N 卡用户 / 只用 CPU | CPU、NVIDIA CUDA | 约 8.5 MB |
| `VmafxBridge-Installer-7z-Full.exe` | 需要 I 卡 SYCL 或 A 卡 HIP | CPU、NVIDIA CUDA、Intel SYCL、AMD HIP | 约 70.6 MB |

两个安装器二选一即可。完整包已包含基础包的全部内容，额外带 `sycl\` 和 `hip\` 运行库。

## 安装

1. 退出 FFmpegFreeUI。
2. 选择上面其中一个安装器，放到 `FFmpegFreeUI.exe` 同目录。
3. 双击运行；静默安装用 `/quiet`。

安装器只写 `Plugin\VmafxBridge.3fui.dll`。已存在的 `Plugin\VmafxBridge` 目录会改名为 `VmafxBridge.legacy-时间` 保留。安装器未签名，SmartScreen 可能提示。

## 功能

- 加速后端：无（CPU）、N卡（NVIDIA CUDA）、I卡（Intel SYCL）、A卡（AMD HIP）、核显低负载（Intel 硬解 + CPU 计算）。
- HDR：默认读取容器元数据；剥离 Dolby Vision RPU 和 HDR10+ 动态元数据后评基础 HDR10；允许 DoVi profile 5；支持 PQ / HLG / SDR 预设。
- AUTO 模型选择与 3FUI 6.6.5 一致：按参考片 `max(宽,高) >= 3840` 判 4K，`fps >= 48` 判 HFR；4K 优先 1.5H，非 4K 优先 3H；HDR 优先同档 HDR 模型；同档优先 V1，缺失时回退 V0 NEG。
- 支持裁剪开始/时长、缩放、线程数、子采样；逐帧曲线、帧表、日志、CSV 导出。
- 单文件 DLL 内嵌 runtime；首次评分释放到 `%LOCALAPPDATA%\VmafxBridge\runtime-<构建ID>`，不可写时回退 `%TEMP%` 或宿主目录。

## 目标机依赖

- .NET 11 Desktop Runtime：与 FFmpegFreeUI 6.6.5 相同，能运行宿主即可运行安装器和插件。
- `ffmpeg.exe` / `ffprobe.exe`：用户自备；优先读取宿主设置，其次插件目录、宿主目录和 `PATH`。
- NVIDIA 驱动：仅 N 卡 CUDA 需要，需支持 scorer 使用的 CUDA driver API。
- Intel 显卡驱动：I 卡 SYCL 需要 Level Zero 驱动；完整包已带 oneAPI 运行库。
- AMD 显卡驱动：A 卡 HIP 需要支持 HIP 7 的驱动；完整包已带 HIP SDK runtime。
- 不需要 CUDA Toolkit、MinGW、VC++ Redistributable 或 oneAPI Toolkit；评分器运行库已随包分发。

## 构建

前置条件：.NET 11 SDK、Windows x64、LakeUI 源码。

```powershell
# 1. 构建插件（RuntimeZip 指向基础或完整 runtime zip）
dotnet build .\src\plugin\VmafxBridge.vbproj -c Release `
  -p:LakeUIProject="C:\path\to\LakeUI\LakeUI\LakeUI.vbproj" `
  -p:RuntimeZip="C:\path\to\VmafxBridge-runtime.zip"

# 2. 构建单文件安装器
dotnet publish .\src\installer\VmafxBridgeInstaller.csproj -c Release -r win-x64 `
  --self-contained false -p:PublishSingleFile=true `
  -p:PluginDllPath="C:\path\to\VmafxBridge.3fui.dll"
```

## 验证（2026-12-15）

- 基础包：隔离目录 `/quiet` 安装成功；DLL 8,378,368 字节，SHA256 `FF7CDE1277DFCF6D2201742AF677210738DB367EC7064149C28329F1DD0EFE28`。
- 完整包：隔离目录 `/quiet` 安装成功；DLL 70,521,344 字节，SHA256 `8A51AD582730DE2CC8D619D8A3946133CE6EF3A1C0AE0AC8BFE5FAB4B08A3660`。
- CPU / CUDA SDR 30 帧 `mean=62.471751`；CUDA `--list-devices` 枚举 RTX 4060 Laptop GPU。
- SYCL 同一素材 `mean=62.471751`，在 Intel RaptorLake-S 核显（`level_zero:0`）实测。
- HIP 评分器 `--version` / `--list-devices` 可运行；本机无 AMD GPU，未做 A 卡实机评分验证。
- `PATH` 仅 `C:\Windows\System32;C:\Windows` 时 CPU/CUDA/SYCL 仍可运行，确认不依赖 CUDA Toolkit、MinGW 或 VC++ 运行库。

## 许可证

本目录原创代码按仓库根目录 `LICENSE`（GPL-3.0-only）发布。第三方组件见仓库根目录 `THIRD-PARTY-NOTICES.md` 和 `LICENSES/`。

