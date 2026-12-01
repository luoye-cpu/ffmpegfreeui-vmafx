# 第三方组件与许可证

本文件只做信息记录，不构成法律意见。发布二进制前请重新核对上游许可证与源码获取方式。

## 本仓库原创代码

`src/plugin`、`src/installer` 及仓库中的构建脚本，除非文件头另有说明，按 **GPL-3.0-only** 发布，见根目录 `LICENSE`。

## 运行时/构建依赖

| 组件 | 用途 | 许可证 | 是否随 Release 分发 |
| --- | --- | --- | --- |
| FFmpegFreeUI 6.6.5 | 宿主；插件只通过公开注入回调接入 | MIT | 否；用户自行安装 |
| LakeUI 5.506 | 插件页控件库 | GPL-3.0 | 不单独分发；由宿主/构建环境提供 |
| VMAFx (`VMAFx/vmafx`) | `libvmafx`、评分器上游 | EUPL-1.2 | 可能随运行时包分发 |
| Netflix VMAF | `libvmaf`、VMAF/HDR-VMAF 模型 | BSD-2-Clause-Patent | 可能随运行时包/模型分发 |
| zimg | 缩放/色彩转换 | WTFPL | 可能随运行时包分发 |
| MinGW-w64 GCC 运行库 (`libgcc_s_seh-1.dll`, `libstdc++-6.dll`) | 评分器运行库 | GPL-3.0 + GCC Runtime Library Exception 3.1 | 可能随运行时包分发 |
| MinGW-w64 `libwinpthread-1.dll` | 线程运行库 | MinGW-w64 许可证（以随附文本为准） | 可能随运行时包分发 |
| FFmpeg | 解码/探测 | 用户提供的构建决定（可能是 LGPL/GPL） | 否；不随仓库分发 |
| 7-Zip `7zr.exe` 26.04 | 解压内嵌运行时 | LGPL-2.1-or-later（7-Zip） | 是；随插件嵌入 |
| AMD HIP SDK runtime (`amdhip64_7.dll`, `amd_comgr_3.dll`) | AMD HIP 评分器运行库 | AMD HIP SDK License | 是；随可选 HIP 后端分发 |

## VMAFx / EUPL 说明

VMAFx 上游 `LICENSE` 为 **EUPL-1.2**。EUPL 1.2 的兼容许可证列表包含 GPL v2、GPL v3；如果发布包把 VMAFx 代码与 GPL 代码组合成衍生作品，可按 EUPL 的兼容条款以 GPLv3 作为整体分发，但必须保留 EUPL 的版权/许可声明，并按 EUPL 提供对应源码或源码获取地址。不要把 VMAFx 原始代码本身改写成 GPL；它仍受 EUPL 约束。

本仓库的 `src/vmafx-score/main.cpp` 是针对 VMAFx/libvmaf 的独立评分器源码；发布 `vmafx-score.exe` 时应同时提供其完整源码、构建脚本和所使用的 VMAFx 版本/补丁。

## 模型

模型来源与版本见 `MODELS.md`。VMAF 官方模型按 BSD-2-Clause-Patent 分发；HDR-VMAF 模型在发布前应再次核对上游仓库的许可证和版权声明。

## 许可证文本

- `LICENSES/GPL-3.0-only.txt`
- `LICENSES/EUPL-1.2.txt`
- `LICENSES/BSD-2-Clause-Patent.txt`
- `LICENSES/GCC-Runtime-Library-Exception-3.1.txt`
- `LICENSES/WTFPL.txt`
