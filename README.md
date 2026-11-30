# VMAFx Bridge for FFmpegFreeUI

把 VMAFx/VMAF 评分能力以独立标签页接入 **FFmpegFreeUI 6.6.5**。评分器是独立的 `vmafx-score.exe`，插件只负责界面、参数和进程调度，不修改宿主内置 VMAF 表单。

> 非官方社区项目，与 Netflix、VMAFx、FFmpegFreeUI 官方无隶属关系或背书。

![VMAFx 评测页](docs/summary.png)

## 兼容性

| 项目 | 要求 |
| --- | --- |
| 宿主 | FFmpegFreeUI 6.6.5（Windows x64） |
| 运行时 | .NET 11 Desktop Runtime（宿主自身要求） |
| 插件位置 | `FFmpegFreeUI.exe` 同目录下的 `Plugin\VmafxBridge.3fui.dll` |
| 评分器 | `vmafx-score.exe` + 运行库 + 模型；可内嵌在插件 DLL 中，也可放在 `Plugin\VmafxBridge\` |
| FFmpeg | 用户自备 `ffmpeg.exe` / `ffprobe.exe`；插件优先读取宿主设置，再查插件目录、宿主目录、`PATH` |

插件按 6.6.5 的 `解析AutoVmaf模型` / `选择同档Vmaf模型` 逻辑选择模型。宿主升级后如果内部接口变化，插件可能需要重新适配。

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

单文件 DLL 首次运行会把内嵌运行时释放到 `%LOCALAPPDATA%\VmafxBridge\runtime-<构建ID>`；不可写时依次回退到 `%TEMP%`、宿主目录的 `VmafxBridge-runtime`、插件目录的 `VmafxBridge-runtime`。

## 构建

前置条件：.NET 11 SDK、Windows x64、LakeUI 源码，以及可用的 VMAFx 评分器/运行库。

```powershell
# 1. 准备 LakeUI 5.506
git clone https://github.com/Lake1059/LakeUI.git external/LakeUI
git -C external/LakeUI checkout 6a1d806a1bcb5cfd99ace5b8450b42cf077b7823

# 2. 可选：用已有评分器目录生成运行时 zip
./build.ps1 -LakeUIProject "$PWD/external/LakeUI/LakeUI/LakeUI.vbproj" `
  -ScorerDir "C:\path\to\vmafx-runtime"

# 3. 构建插件 + 安装器
./build.ps1 -LakeUIProject "$PWD/external/LakeUI/LakeUI/LakeUI.vbproj"
```

产物在 `artifacts/`：

- `artifacts/plugin/VmafxBridge.3fui.dll`
- `artifacts/installer/VmafxBridge-Installer.exe`
- `artifacts/VmafxBridge-runtime.zip`（提供 `-ScorerDir` 时）

`src/vmafx-score/main.cpp` 是评分器源码；它需要 VMAFx/libvmaf 的头文件和库，具体构建说明见 `src/vmafx-score/README.md`。仓库不提交 `vmafx-score.exe` 和运行库二进制。

## 功能与限制

- 汇总 / 逐帧 / 日志三页；逐帧曲线、明细表、CSV 导出。
- 模型覆盖 VMAF v1.0.16 与 HDR-VMAF v1.1.8 的 3H/5H/1.5H/4K/HFR 组合。
- AUTO 以参考片分辨率、帧率和容器 HDR 标记为依据；显式 HDR 预设只影响输入色彩标记，不强制改变 AUTO 模型族。
- 当前评分器是 CPU-only zimg 构建，不含 CUDA 后端。
- 不打包 ffmpeg；没有可用 `ffmpeg.exe`/`ffprobe.exe` 时无法评分。
- HDR 测试 MKV 若容器未写 transfer 标记，AUTO 会按 SDR 处理；需要手动选 HDR 模型 + PQ 预设。

## 许可证

本仓库原创代码按 **GPL-3.0-only** 发布，见 `LICENSE`。第三方组件保留各自许可证，详见 `THIRD-PARTY-NOTICES.md` 与 `LICENSES/`。

特别是：LakeUI 为 GPL-3.0；VMAFx 上游为 EUPL-1.2；Netflix VMAF 为 BSD-2-Clause-Patent；MinGW 运行库带 GCC Runtime Library Exception。发布二进制前请确认对应源码获取方式和全部 notices。
