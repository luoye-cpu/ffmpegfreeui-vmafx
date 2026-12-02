# HDR 动态元数据：base-HDR 策略与诊断报告

## 结论

HDR-VMAF 是 format-agnostic 的信号质量指标：模型只接收固定颜色空间的像素，不消费 Dolby Vision RPU 或 HDR10+ 元数据，也不做 display mapping。Netflix 的 HDR-VMAF 说明同样指出，Dolby Vision 与 HDR10 的差异里，preprocessing 会被 VMAF 捕捉，metadata 导致的 display mapping 不会被计入。

因此本项目的 HDR 模型默认采用 **base-HDR** 评分语义：

1. 只评基础 HDR10 像素。动态元数据在进入 VMAFx 前被移除，不参与 VMAF，也不参与默认的元数据保真报告。
2. 静态 mastering display / MaxCLL/MaxFALL 保留。它们不改变像素，但仍是诊断 HDR 交付信息的有用字段。
3. 不再把 DoVi/HDR10+ 动态元数据差异折算成评分维度。需要旧行为时用 `--keep-dynamic-hdr` 显式打开诊断模式。

这避免把“播放端 tone mapping 差异”误算成“编码质量差异”，也让 HDR10 与 Dolby Vision 的 base layer 可以在同一像素语义下比较。

## 默认 base-HDR 策略

`vmafx-score 0.2.3` 起，HDR 模型默认进入 `base-hdr`：

- `ScoreOptions.keep_dynamic_hdr` 默认 `false`。
- 零拷贝 CUDA 路径在 `hdr_model && !keep_dynamic_hdr` 时启用剥离。
- 图片模式没有动态帧序列；静态元数据报告不受影响。

剥离发生在三个位置，避免动态元数据从不同入口重新进入解码器或评分器：

| 位置 | 移除的 side data |
| --- | --- |
| decoded `AVFrame` | `AV_FRAME_DATA_DOVI_METADATA`、`AV_FRAME_DATA_DOVI_RPU_BUFFER`、`AV_FRAME_DATA_DYNAMIC_HDR_PLUS`、`AV_FRAME_DATA_DYNAMIC_HDR_VIVID`、`AV_FRAME_DATA_DYNAMIC_HDR_SMPTE_2094_APP5` |
| `AVPacket` | `AV_PKT_DATA_DOVI_CONF`、`AV_PKT_DATA_DYNAMIC_HDR10_PLUS`、`AV_PKT_DATA_DYNAMIC_HDR_SMPTE_2094_APP5` |
| `AVCodecContext.coded_side_data` | 同上三类 packet side data |

`AV_FRAME_DATA_MASTERING_DISPLAY_METADATA` 和 `AV_FRAME_DATA_CONTENT_LIGHT_LEVEL` 不在移除列表内。

### Dolby Vision profile 5

Profile 5 没有 HDR10 base layer，剥离 RPU 后不能当作基础 HDR10 流评分。评分器会明确拒绝：

```text
Dolby Vision profile 5 has no HDR10 base layer; reference cannot be tested as a basic
HDR10 stream. Use a profile 7/8 HDR10-compatible source or a plain HDR10 encode.
```

Profile 7/8 有 HDR10 兼容 base layer，允许剥离动态元数据后按 base HDR10 评分。Profile 5 的拒绝发生在解码前；如果容器只在首帧 side data 暴露 profile，零拷贝路径会在首帧解码后再检查一次 decoder 读到的 `vdr_rpu_profile`。

## 探测与定位

`probe_dovi_profile()` 先读 stream side data，再回退到首帧：

```text
ffprobe -v error -select_streams v:0 \
  -show_streams -show_entries stream=side_data_list -of flat <input>

ffprobe -v error -select_streams v:0 -read_intervals %+#1 \
  -show_frames -show_entries frame=side_data_list -of flat <input>
```

解析字段：`dv_profile`、`dv_level`、`bl_present_flag`、`el_present_flag`。`probe` 模式对视频额外输出：

```json
"dovi": {
  "present": true,
  "profile": 8,
  "level": 6,
  "bl_present": true,
  "el_present": false
}
```

这让“为什么被拒绝/为什么没有动态报告”可以直接在探测阶段定位，而不必先跑完整评分。

## pipe 路径

pipe 路径只把 YUV 通过 stdout 传给评分器，`AVFrame` side data 在进程边界丢失，因此没有可剥离的动态元数据。它仍然执行 DoVi profile 探测，防止 profile 5 被误当作 HDR10：

```json
"hdr_base": true,
"metadata": {
  "available": false,
  "dynamic_stripped": true,
  "policy": "base-hdr",
  "reason": "base HDR mode: dynamic metadata is stripped; pipe decoding carries no frame side data"
}
```

`hdr_base` 表示评分策略，不表示 pipe 真的逐帧移除了 side data；pipe 本身不携带这些 side data。

## 诊断模式：`--keep-dynamic-hdr`

`--keep-dynamic-hdr` 只用于诊断，恢复旧的完整元数据报告：

- 零拷贝 CUDA 路径不剥离 frame/packet/coded side data。
- `metadata.policy` 输出 `full`，`metadata.dynamic_stripped` 输出 `false`。
- 顶层 `hdr_base` 输出 `false`。
- 元数据保真分数仍不混入 VMAF。

该开关不改变 pipe 路径的能力边界；pipe 仍然没有 frame side data。

## JSON 输出

零拷贝 CUDA 路径顶层增加：

```json
"hdr_base": true
```

`metadata` 增加策略字段：

```json
"metadata": {
  "available": true,
  "dynamic_stripped": true,
  "policy": "base-hdr",
  "frames_with_metadata": 0,
  "coverage": 0.0,
  "mean_score": 100.0,
  "min_score": 100.0,
  "max_score": 100.0,
  "mean_error": 0.0,
  "presence_mismatch_frames": 0,
  "dovi_frames": 0,
  "hdr10plus_frames": 0,
  "mastering_display_frames": 0,
  "content_light_frames": 0,
  "components": {
    "dovi": {"frames": 0, "mean_error": 0.0},
    "hdr10plus": {"frames": 0, "mean_error": 0.0},
    "static": {"frames": 0, "mean_error": 0.0}
  }
}
```

base-HDR 模式下 `dovi_frames` / `hdr10plus_frames` 应为 0；如果它们非 0，说明剥离没有覆盖该输入路径。`mean_score` 只统计仍有静态元数据的帧；没有元数据时固定为 100。

## 诊断模式的元数据误差

以下公式只在 `--keep-dynamic-hdr` 或图片静态报告中使用，不是默认 HDR-VMAF 的一部分。

所有亮度先转到 PQ 域再比较：

\[
\mathrm{PQ}(L)=\left(\frac{0.8359375+18.8515625(L/10000)^{0.1593017578}}{1+18.6875(L/10000)^{0.1593017578}}\right)^{78.84375}
\]

DoVi L1 的 12-bit PQ 码值除以 4095；HDR10+ 的线性 maxRGB 先乘 10000 再转 PQ。

- **Dolby Vision**：header（profile/level/BL/EL）20%，L1（min/max/avg PQ）45%，L2 25%，L5 有效区域 10%。任一侧有、另一侧没有该块，该子项记 1。
- **HDR10+**：目标显示最大亮度 15%，maxscl 20%，平均 maxRGB 15%，百分位分布 20%，亮像素比例 10%，tone mapping 曲线 10%，饱和度权重 10%。
- **静态元数据**：mastering display 亮度/原色、MaxCLL/MaxFALL；presence 不一致时该子项记 1。

总误差只对“至少一侧存在”的 family 加权：

\[
E = \frac{0.45E_{dovi}+0.40E_{hdr10+}+0.15E_{static}}{0.45+0.40+0.15}
\]

\[
metadata\_score = 100 \times (1 - \mathrm{clamp}(E,0,1))
\]

`metadata_score=100` 表示两边元数据一致或都没有元数据；`0` 表示存在严重不一致。它不改变 VMAF。

## 限制

- 真实 DoVi profile 5/7/8 与 HDR10+ 样本仍需要硬件/片源验证；当前用构造的 ffprobe side data 验证了 profile 5 拒绝和首帧回退解析，普通 HDR10 回归确认 base 模式不改变现有分数。
- `AV_PKT_DATA_DOVI_CONF` 移除针对的是 base layer 解码；如果某个 decoder 依赖该配置做非 base layer 处理，需要单独验证。profile 5 已在进入该路径前拒绝。
- 图片模式没有动态帧序列；图片的 `mdcv` / `clli` / `dvcC` 解析仍按 [`images.md`](images.md) 的静态报告处理。
- 不做“元数据感知色调映射”。需要播放端观感时，应在未来增加可选的 render-aware 预处理，并明确标注分数语义。
