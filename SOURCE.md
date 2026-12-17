# 源码与构建来源

本文件记录发布二进制对应的上游版本，便于满足 GPL/EUPL 的源码提供义务。

## 本仓库

- 插件：`src/plugin`（VB.NET）
- 安装器：`src/installer`（C#）
- 评分器入口：`src/vmafx-score/main.cpp`
- 模型：`models/`

## 上游

| 组件 | 仓库/版本 |
| --- | --- |
| FFmpegFreeUI | https://github.com/Lake1059/FFmpegFreeUI ，tag `6.6.10` / commit `9f3aa3489866d1357f7009976dd37b748b99c160`；tag `6.6.11` / commit `5a9bdec39f01a467dbe801b75f043b744c1013c8` |
| LakeUI | https://github.com/Lake1059/LakeUI ，tag `5.501` / commit `3753802ddbfec5ae8b3c3ca3625ee93f75b5b886`；与 FFmpegFreeUI 6.6.11 源码声明的 LakeUI NuGet fallback 同版，commit 由 `Directory.Build.props` 固定 |
| VMAFx | https://github.com/VMAFx/vmafx ，具体 commit 以 Release 说明为准 |
| Netflix VMAF | https://github.com/Netflix/VMAF ，模型版本 v1.0.16 / HDR-VMAF v1.1.8 |
| zimg | https://github.com/sekrit-twc/zimg |
| MinGW-w64 | 以实际构建工具链版本为准；运行库许可见 `LICENSES/` |

## 二进制对应源码

如果发布 `vmafx-score.exe`、`libvmafx-1.dll`、`libvmaf-3.dll`、`libzimg-2.dll` 或内嵌运行时 7z，请在 Release Notes 中写明：

1. 使用的 VMAFx/VMAF commit 和补丁；
2. `vmafx-score.exe` 的完整源码位置（本仓库 `src/vmafx-score`）；
3. 运行时 DLL 的源码获取地址；
4. 所有许可证文本和 `THIRD-PARTY-NOTICES.md`。

本仓库不提交这些二进制，Release 资产单独上传。
