# HDR 动态元数据评分

## 结论

动态元数据本身不是 VMAF 的输入。HDR-VMAF v1.1.8 的输入是固定的 `16-bit ICtCp / BT.2020 / PQ / limited / 4:2:0` 像素，模型 JSON 里没有逐帧 metadata 参数。因此不能用“把 RPU/SEI 塞给模型”的方式评分。

当前实现采用两条明确的评分语义：

1. **VMAF 仍然只评像素**。同一像素、不同动态元数据，VMAF 仍是 100；这代表压缩/编码保真度，不代表播放端观感一致。
2. **新增独立的 `metadata` 保真报告**。逐帧解析 ref/dist 的 Dolby Vision RPU、HDR10+、mastering display、MaxCLL/MaxFALL，计算 0–100 的 `metadata_score`，默认不混入 VMAF。只有未来显式开启惩罚项时，才把它作为单独维度参与最终决策。

这样做避免了两种错误：把元数据差异直接乘进 VMAF 会污染“编码质量”指标；完全忽略元数据又会把“像素相同但播放观感不同”的两个版本判成完全一致。

## 解析来源

| 元数据 | FFmpeg side data | 用途 |
| --- | --- | --- |
| Mastering display | `AV_FRAME_DATA_MASTERING_DISPLAY_METADATA` | 母版最大/最小亮度、RGB 原色与白点 |
| MaxCLL / MaxFALL | `AV_FRAME_DATA_CONTENT_LIGHT_LEVEL` | 内容光级上限 |
| Dolby Vision RPU | `AV_FRAME_DATA_DOVI_METADATA` | RPU profile/level、L1 逐帧亮度、L2 trim、L5 有效区域、L6 静态光级 |
| HDR10+ | `AV_FRAME_DATA_DYNAMIC_HDR_PLUS` | 目标显示最大亮度、maxscl、平均 maxRGB、百分位、亮像素比例、tone mapping 曲线、饱和度权重 |

`AVDOVIMetadata` 的 L1/L2/L5/L6 由 FFmpeg 的 `libavutil/dovi_meta.h` 直接给出；HDR10+ 的 `AVDynamicHDRPlus` 由 `libavutil/hdr_dynamic_metadata.h` 给出。不解析裸 RPU/SEI 字节，避免重复实现 Dolby/HDR10+ 的位流解析。

## 逐帧误差

所有亮度先转到 PQ 域再比较，避免线性域里高光差异被过度放大：

\[
\mathrm{PQ}(L)=\left(\frac{0.8359375+18.8515625(L/10000)^{0.1593017578}}{1+18.6875(L/10000)^{0.1593017578}}\right)^{78.84375}
\]

DoVi L1 的 12-bit PQ 码值直接除以 4095；HDR10+ 的线性 maxRGB 先乘 10000 再转 PQ。

每个 family 的误差定义：

- **Dolby Vision**：header（profile/level/BL/EL）20%，L1（min/max/avg PQ）45%，L2（target_max_pq、slope、offset、power、chroma、saturation、ms_weight）25%，L5 有效区域 10%。任一侧有、另一侧没有该块，该子项记 1。
- **HDR10+**：目标显示最大亮度 15%，maxscl 20%，平均 maxRGB 15%，百分位分布 20%，亮像素比例 10%，tone mapping 曲线 10%，饱和度权重 10%。任一侧有、另一侧没有，family 误差记 1。
- **静态元数据**：mastering display 亮度/原色、MaxCLL/MaxFALL。原色用 CIE xy 最大分量差除以 0.2 截断；亮度用 PQ 差。presence 不一致时该子项记 1。

family 误差是各子项加权平均；总误差只对“至少一侧存在”的 family 加权：

\[
E = \frac{0.45E_{dovi}+0.40E_{hdr10+}+0.15E_{static}}{0.45+0.40+0.15}
\]

最终：

\[
metadata\_score = 100 \times (1 - \mathrm{clamp}(E,0,1))
\]

`metadata_score=100` 表示两边元数据一致或都没有元数据；`0` 表示存在严重不一致（例如一侧有 DoVi、另一侧没有）。它不是 VMAF 的替代品。

## JSON 输出

CUDA 零拷贝路径的 JSON 增加：

```json
"metadata": {
  "available": true,
  "frames_with_metadata": 24,
  "coverage": 1.0,
  "mean_score": 0.0,
  "min_score": 0.0,
  "max_score": 0.0,
  "mean_error": 1.0,
  "presence_mismatch_frames": 24,
  "dovi_frames": 0,
  "hdr10plus_frames": 0,
  "mastering_display_frames": 24,
  "content_light_frames": 24,
  "components": {
    "dovi": {"frames": 0, "mean_error": 0.0},
    "hdr10plus": {"frames": 0, "mean_error": 0.0},
    "static": {"frames": 24, "mean_error": 1.0}
  }
}
```

`mean_score/min_score/max_score` 只统计有元数据的帧；没有元数据时固定为 100。`presence_mismatch_frames` 统计 DoVi/HDR10+/mastering/CLL 任一类 presence 不一致的帧数。

pipe 路径（CPU、SYCL、HIP、CUDA 回退）输出：

```json
"metadata": {
  "available": false,
  "reason": "pipe decoding carries no frame side data; use CUDA zero-copy for the HDR metadata report"
}
```

这是因为 pipe 路径只把原始 YUV 通过 stdout 传给评分器，FFmpeg 解码后的 `AVFrame` side data 在进程边界丢失。后续若需要 Intel/AMD 的元数据报告，应增加独立的 `ffprobe -show_frames` 元数据探测，而不是把整帧下载到主机。

## 图片模式

静态图片走 rawvideo 管道，同样没有 `AVFrame` side data。评分器在图片模式下单独执行 `ffprobe -show_frames -show_streams -show_entries ...side_data_list`，并扫描 AVIF/HEIC/JXL 的 `mdcv` / `clli` / `dvcC` / `dvvC` box 与 PNG 的 `mDCv` / `cLLi` chunk；输出与视频零拷贝路径兼容的 `metadata` 报告，并附加 `reference` / `distorted` 两侧原始 mastering/CLL 明细。图片没有动态 HDR10+ 帧序列，`hdr10plus_frames` 只表示容器/解码器是否暴露了该 side data。细节见 [`images.md`](images.md)。

## 为什么不做“元数据感知色调映射”

真正让 VMAF 反映播放端观感，需要在进入模型前按 ref/dist 各自的元数据把两者渲染到同一目标显示（例如 1000-nit BT.2020 PQ），再做 VMAF。这需要完整的 Dolby Vision DM（L1/L2/L8 等）和 HDR10+ tone mapping 实现，且会改变“编码保真度”的语义；当前没有可靠的跨厂商实现，贸然近似会把调色差异误判成编码差异。

当前实现把这件事拆开：

- 需要“编码质量”时看 VMAF；
- 需要“HDR 交付一致性”时看 `metadata_score`；
- 需要“播放端观感”时，应在未来新增可选的 render-aware 预处理，并明确标注分数语义。

## 限制

- Dolby Vision L8、L9/L10 原色、L11 等扩展块尚未进入评分；L1/L2/L5/L6 已覆盖。
- HDR10+ 只取第一个 processing window；多窗口元数据尚未逐窗口比较。
- 元数据解析在 CUDA 零拷贝路径和图片模式可用；pipe 视频路径明确返回 `available=false`。
- `metadata_score` 默认不影响 VMAF；没有隐式惩罚。
