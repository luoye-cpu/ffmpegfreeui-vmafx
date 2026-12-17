# 第三方组件与许可证

本文件只做信息记录，不构成法律意见。发布二进制前请重新核对上游许可证与源码获取方式。

## 本仓库原创代码

`src/plugin`、`src/installer` 及仓库中的构建脚本，除非文件头另有说明，按 **GPL-3.0-only** 发布，见根目录 `LICENSE`。

## 运行时/构建依赖

| 组件 | 用途 | 许可证 | 是否随 Release 分发 |
| --- | --- | --- | --- |
| FFmpegFreeUI 6.6.10 / 6.6.11 | 宿主；插件只通过公开注入回调接入 | MIT | 否；用户自行安装 |
| LakeUI 5.501 | 插件页控件库；构建依赖与 FFmpegFreeUI 6.6.11 源码声明的 NuGet fallback 同步 | GPL-3.0 | 不单独分发；由宿主/构建环境提供 |
| VMAFx (`VMAFx/vmafx`) | `libvmafx`、评分器上游 | EUPL-1.2 | 可能随运行时包分发 |
| Netflix VMAF | `libvmaf`、VMAF/HDR-VMAF 模型 | BSD-2-Clause-Patent | 可能随运行时包/模型分发 |
| zimg | 缩放/色彩转换 | WTFPL | 可能随运行时包分发 |
| MinGW-w64 GCC 运行库 (`libgcc_s_seh-1.dll`, `libstdc++-6.dll`) | 评分器运行库 | GPL-3.0 + GCC Runtime Library Exception 3.1 | 可能随运行时包分发 |
| MinGW-w64 `libwinpthread-1.dll` | 线程运行库 | MinGW-w64 许可证（以随附文本为准） | 可能随运行时包分发 |
| FFmpeg | 解码/探测 | 用户提供的构建决定（可能是 LGPL/GPL） | 否；不随仓库分发 |
| 7-Zip `7zr.exe` 26.04 | 解压内嵌运行时（0.2.5 及更早的 7z runtime） | LGPL-2.1-or-later（7-Zip） | 是；随旧版插件嵌入；0.2.6 的 zip runtime 不使用 |
| AMD HIP SDK runtime (`amdhip64_7.dll`, `amd_comgr_3.dll`) | AMD HIP 评分器运行库 | AMD HIP SDK License | 是；随完整包的 `hip\` 分发 |
| Intel oneAPI DPC++ runtime (`sycl9.dll`, `sycl-ls.exe`, `ur_*.dll`, `tbb12.dll`, `umf.dll`, `ze_loader.dll`) | Intel SYCL 评分器运行库 | Apache-2.0 WITH LLVM-exception | 是；随完整包的 `sycl\` 分发 |
| Intel Compiler Runtime (`libmmd.dll`) | SYCL 运行库依赖 | Intel Simplified Software License | 是；随完整包的 `sycl\` 分发 |
| Microsoft Visual C++ Runtime (`MSVCP140.dll`, `VCRUNTIME140.dll`, `VCRUNTIME140_1.dll`) | SYCL 运行库依赖 | Microsoft Visual C++ Redistributable 许可 | 是；随完整包的 `sycl\` 分发 |
| hwloc (`libhwloc-15.dll`) | UMF 拓扑/内存库 | BSD-3-Clause | 是；随完整包的 `sycl\` 分发 |

## VMAFx / EUPL 说明

VMAFx 上游 `LICENSE` 为 **EUPL-1.2**。EUPL 1.2 的兼容许可证列表包含 GPL v2、GPL v3；如果发布包把 VMAFx 代码与 GPL 代码组合成衍生作品，可按 EUPL 的兼容条款以 GPLv3 作为整体分发，但必须保留 EUPL 的版权/许可声明，并按 EUPL 提供对应源码或源码获取地址。不要把 VMAFx 原始代码本身改写成 GPL；它仍受 EUPL 约束。

本仓库的 `src/vmafx-score/main.cpp` 是针对 VMAFx/libvmaf 的独立评分器源码；发布 `vmafx-score.exe` 时应同时提供其完整源码、构建脚本和所使用的 VMAFx 版本/补丁。

## 模型

模型来源与版本见 `MODELS.md`。VMAF 官方模型按 BSD-2-Clause-Patent 分发；HDR-VMAF 模型在发布前应再次核对上游仓库的许可证和版权声明。

## 许可证文本

- `LICENSES/GPL-3.0-only.txt`
- `LICENSES/EUPL-1.2.txt`
- `LICENSES/BSD-2-Clause-Patent.txt`
- `LICENSES/BSD-3-Clause.txt`
- `LICENSES/GCC-Runtime-Library-Exception-3.1.txt`
- `LICENSES/WTFPL.txt`
- `LICENSES/Apache-2.0.txt`
- `LICENSES/LLVM-exception.txt`
- `LICENSES/Intel-Simplified-Software-License.txt`

Microsoft Visual C++ Runtime 按 Microsoft Visual C++ Redistributable 许可随完整包分发；对应许可文本见 <https://visualstudio.microsoft.com/license-terms/>。
