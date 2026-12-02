# 图片评测

VMAFx 评分器现在把静态图片当作“单帧媒体”处理，不再要求输入必须是视频容器。图片和视频不能混评：两张图片走图片模式，两个视频走视频模式。

## 支持的输入

宿主 FFmpeg 能解码的静态图片都可以尝试，包括：

- AVIF / AVIF sequence（静态 AVIF；动画会明确拒绝）
- JPEG XL（`.jxl`，包括 libjxl 默认的 XYB 有损编码）
- JPEG（`.jpg` / `.jpeg` / `.jfif`）
- PNG / APNG（静态 PNG）
- WebP、BMP、TIFF、GIF（静态）、HEIC/HEIF、JP2/J2K、ICO、TGA、EXR、HDR、PFM、QOI

解码能力取决于当前 FFmpeg 构建。没有 `libjxl` 时 `.jxl` 会报解码器缺失；没有 AV1 解码器时 `.avif` 同样会失败。插件不捆绑 FFmpeg，也不把“文件扩展名能识别”当作“当前运行库能解码”。

## 颜色契约

图片路径不使用 swscale 的默认矩阵猜测，而是用 `zscale` 明确声明输入并写出模型需要的有限范围 Y'CbCr：

| 输入 | 处理 |
| --- | --- |
| RGB / RGBA / BGRA、全范围、sRGB | 以 RGB 输入，转到 limited BT.709 YUV 4:2:0 |
| 调色板 / 灰度 PNG（`pal8` / `gray` / `ya8`） | 按全范围 RGB 类输入处理，不把调色板索引当 YUV |
| YUV JPEG、全范围、BT.601 | 按 `bt470bg` 矩阵、full range 解码，转到 limited BT.709 |
| WebP（`yuv420p`、`bt470bg`） | 按容器标签的 BT.601 / limited 转换；WebP 的 YUV 不是 BT.709 |
| AVIF 8/10/12-bit、YUV 4:2:0/4:2:2/4:4:4 | 按容器色彩标签转换；4:2:2/4:4:4 转到 4:2:0 |
| AVIF RGB（`gbrp` / `gbrap`） | 按 RGB 输入，不做“把 RGB 当 YUV”的平面重解释 |
| HDR PQ（AVIF/JXL） | limited BT.2020 / PQ / BT.2020-NCL，10-bit 进入 HDR-VMAF |
| HLG | 与视频路径一致：HDR-VMAF v1.1.8 不支持，明确拒绝 |

参考图和对比图各自使用自己的探测标签转换到同一个模型输入色彩空间；如果两侧传递函数不同，HDR 模型会拒绝，不会做隐式 tone mapping。

## AVIF

AVIF 可以是 YUV，也可以是 RGB（identity matrix / `gbrp`）。两种都支持：

- YUV AVIF 使用容器里的 `color_range`、`color_space`、`color_primaries`、`color_transfer`。
- RGB AVIF 不设置 `matrixin`，由 zimg 按 RGB 处理；输出仍是 limited YUV。
- alpha 不参与 VMAF；`RGBA` / `gbrap` 的 alpha 会被丢弃。
- 12-bit 输入可以解码，但当前评分器输出 8-bit SDR 或 10-bit HDR 图片；不会把 12-bit 直接送进只接受 8/10-bit 的模型输入。
- 动画 AVIF 暂不支持，会提示先抽帧或按视频处理。

## JPEG XL 与 XYB

JPEG XL 的 XYB 是编码端的内部颜色变换，不是解码后的传输像素格式。libjxl 解码后给出的是 RGB（通常是 `rgba` / `gbrp` / `rgb48le`），XYB 已经在解码器里被反变换。

因此：

- 评分器比较的是**解码后的 RGB**，不是 XYB 三个通道。
- 任何把 `xyb` 当作 YUV 平面直接送入 VMAF 的做法都会被拒绝，并提示先解码成 RGB。
- XYB 有损编码的质量损失会体现在解码 RGB 的 VMAF 分数里；这与“XYB 数值本身是否接近”不是同一个指标。
- JPEG XL 的 HDR / 线性光图片按探测到的 transfer 转换到目标 PQ 或 SDR 色彩空间。

传统 JPEG 不使用 XYB；`.jpg` 走 BT.601/全范围 JPEG 解码路径，然后转到 limited BT.709。

## HDR 元数据报告

图片转成 rawvideo 管道后不再携带 frame side data，因此评分器单独探测元数据，不把它混入 VMAF 像素分数：

- 图片没有动态帧序列，视频的 base-HDR 动态剥离不适用于图片；这里的报告只覆盖静态 mastering display / MaxCLL/MaxFALL 和容器里的 DoVi 配置。

- 先用 `ffprobe -show_frames -show_streams -show_entries ...side_data_list` 读取 demuxer/decoder 暴露的 mastering display、content light level、DoVi 配置和 HDR10+ side data。
- 再扫描 AVIF/HEIC/JXL 等 ISOBMFF 容器的 `mdcv` / `clli` / `dvcC` / `dvvC` box，以及 PNG 的 `mDCv` / `cLLi` chunk；即使 FFmpeg 没有把静态 HDR 元数据暴露成 side data，也能报告容器里实际写入的值。
- JSON 的 `metadata` 复用视频零拷贝报告的核心字段：`available`、`frames_with_metadata`、`coverage`、`mean_score`、`mean_error`、`presence_mismatch_frames`、`mastering_display_frames`、`content_light_frames`、`dovi_frames`、`hdr10plus_frames` 和 `components`，并附加 `reference` / `distorted` 两侧的原始 mastering/CLL 明细。
- `metadata.available=true` 表示探测完成；`frames_with_metadata=0` 表示图片没有带静态 HDR 元数据，不是“未报告”。`metadata_score` 默认不改变 VMAF。
- PNG 的 `mDCv` / `cLLi` 和 AVIF 的 `mdcv` / `clli` 只在文件实际包含这些字段时才有值；仅有 PQ transfer 标签的 AVIF 不会被当成带 mastering display 的图片。

## 尺寸与单帧语义

- 图片按一帧评分；`frames=1`，`kind=image`，`decode=image`。
- 奇数宽高会先补一行/一列黑边到偶数，再做 4:2:0 转换；结果 JSON 的 `width` / `height` 是补齐后的尺寸。
- 不同尺寸的图片按参考图尺寸做 Lanczos 缩放；缩放后的 VMAF 与逐像素比较不是同一个指标。
- 单帧 VMAF 没有时间方向的 motion 历史，同源图片常见结果不是 100（当前 V0 NEG 约 97.4），不能用“自评必须 100”判断图片路径是否正确。
- 插件里的 PSNR / SSIM / XPSNR 仍走 FFmpeg 的 `ffmetrics` 滤镜（图片会加 `-frames:v 1`），没有和 VMAF 路径同等的逐图 `zscale` 色彩声明；需要严格颜色一致的结论时以 VMAF 结果为准。

## 命令示例

```text
vmafx-score score --image ^
  --ref reference.png --dist encoded.avif ^
  --model models\vmaf_v0.6.1neg.json ^
  --ffmpeg ffmpeg.exe --ffprobe ffprobe.exe ^
  --json result.json
```

省略 `--image` 时，评分器会根据两个扩展名自动进入图片模式；只要一侧是图片、另一侧是视频就会直接拒绝。`--decode cuda` 对图片无效：图片没有视频解码器，统一走主机解码后上传；CUDA 仍可用于特征计算。

## 回归样本

以下结果来自宿主的 1200×700 测试图（CPU 与 CUDA 特征路径使用同一组输入）：

| 对比 | CPU | CUDA |
| --- | --- | --- |
| PNG → RGB AVIF | 95.796937 | 95.796937 |
| PNG → JPEG XL（XYB 有损） | 94.549675 | 94.549675 |
| PNG → JPEG（BT.601 全范围） | 94.439847 | 未单独跑 |
| HDR PQ AVIF 自评 | 98.852348 | 98.852348 |
| RGB HDR PQ AVIF 自评 | 98.725567 | 98.725567 |
| 1201×701 奇数 PNG 自评 | 97.425815 | 未单独跑 |

奇数样本的结果 JSON 报告 `width=1202`、`height=702`；自评不是 100 是单帧缺少 motion 历史的正常结果。
