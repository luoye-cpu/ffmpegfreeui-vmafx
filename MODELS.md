# 模型来源

本目录收录 17 个 JSON 模型，按 FFmpegFreeUI 6.6.10 的模型档位组织：

| 目录 | 模型 |
| --- | --- |
| `vmaf_v0.6.1` | `vmaf_v0.6.1neg.json`（AUTO 的 V0 回退） |
| `vmaf_v1.0.16` | `vmaf_v1.0.16_3d0h.json`、`_5d0h.json`、`_1d5h_2160.json`、`_3d0h_2160.json` |
| `vmaf_v1.0.16_hfr` | `vmaf_v1.0.16_hfr_3d0h.json`、`_5d0h.json`、`_1d5h_2160.json`、`_3d0h_2160.json` |
| `hdr_vmaf_v1.1.8` | `hdr_vmaf_v1.1.8_3d0h.json`、`_5d0h.json`、`_1d5h_2160.json`、`_3d0h_2160.json` |
| `hdr_vmaf_v1.1.8_hfr` | `hdr_vmaf_v1.1.8_hfr_3d0h.json`、`_5d0h.json`、`_1d5h_2160.json`、`_3d0h_2160.json` |

## 来源与许可

- VMAF v1.0.16 模型来自 Netflix VMAF 模型目录，按 **BSD-2-Clause-Patent** 分发；版权归 Netflix, Inc.。
- HDR-VMAF v1.1.8 模型来自 HDR-VMAF/VMAFx 相关上游；发布前请核对对应仓库的 LICENSE 和版权声明，并在 `THIRD-PARTY-NOTICES.md` 中补充具体 commit。
- 模型 JSON 不包含可执行代码；如果上游对模型权重有额外限制，以 upstream 为准。

## 选择规则

插件 AUTO 逻辑与 FFmpegFreeUI 6.6.10 对齐：

- `max(宽, 高) > 2560 或 min(宽, 高) > 1440` 判 4K，优先 1.5H；否则优先 3H。
- `fps >= 48` 判 HFR，选 `_hfr` 目录。
- 容器 HDR 标记优先同档 HDR 模型，缺失时回退 SDR。
- 同档优先 V1，缺少 V1 才回退 V0 NEG。
- 显式选择 PQ/HLG 预设只影响输入色彩标记，不强制改变 AUTO 模型族。
