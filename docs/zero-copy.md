# 零拷贝 CUDA 评分路径

> Intel SYCL / AMD HIP 后端见 [`backends.md`](backends.md)。它们的 HDR 模型现在也走 GPU：主机 10-bit 帧由 VMAFx 转成模型的 16-bit ICtCp 后上传设备，不再强制 CPU 评分；但仍需要一次主机转换，不是 CUDA 设备帧零拷贝链路。

## 目标

`vmafx-score-cuda-zc.exe` 把 FFmpeg CUDA 解码得到的设备帧直接导入 VMAFx，避免：

```text
FFmpeg CUDA 解码 -> 下载到 CPU -> 写 stdout -> 评分器读回 CPU -> 再上传 GPU
```

最终链路（HDR 模型）：

```text
FFmpeg hevc_cuvid（P010，10-bit PQ/BT.2020）
        |
        v
VMAFx device import（10-bit P010 设备帧）
        |
        v
CUDA HDR kernel（PQ/BT.2020 YUV -> 16-bit ICtCp，含模型显示尺寸缩放）
        |
        v
VMAFx CUDA 特征提取与 VMAF 评分
```

## HDR 零拷贝

HDR-VMAF v1.1.8 的 `conversion_target` 是 `16-bit ICtCp / BT.2020 / PQ / limited / 4:2:0`。CUDA 路径不再把 10-bit P010 下载到主机交给 zimg，而是在设备上：

1. 由 `hdr_convert.cu` 的 `vmafx_hdr10_to_ictcp_444` 逐目标像素做 BT.2020 NCL YUV → RGB → PQ EOTF → LMS → PQ → ICtCp；
2. 目标尺寸由模型 `resolution.display` 和源尺寸按 `vmaf_conversion_policy_scale()` 计算，4K → 1080、320 → 1080 都在同一 kernel 内做中心对齐双线性缩放；
3. `vmafx_hdr10_ictcp_chroma_420` 用 zimg 的 3-tap `[1/4, 1/2, 1/4]` 相位把 4:4:4 scratch 降到 4:2:0；
4. 目标帧的颜色就是模型 conversion target，`vmaf_conversion_state_convert()` 看到颜色匹配后不再调用 zimg；
5. 转换 kernel 与 VMAFx 特征 kernel 共用同一个非阻塞 `CUstream`，因此顺序有保证。

限制：输入必须是 10-bit P010、limited range、BT.2020 / PQ / BT.2020-NCL、4:2:0。8-bit、HLG、4:2:2、4:4:4、12-bit 仍回退主机 pipe。缩放的 luma 滤波是双线性，而主机 zimg 下采样用 Lanczos、上采样用 bicubic，因此 4K→1080 自评会有约 0.2–0.3 分的数值差；同尺寸路径与主机 zimg 的差异约 0.05 分。

HDR 动态/静态元数据报告也在这个路径上读取 `AVFrame` side data，见 [`hdr-metadata.md`](hdr-metadata.md)。

## 帧生命周期

VMAFx 会在多次 `vmafx_submit` 之间继续持有输入帧，不能假设“submit 完就能释放”。此前两种做法都失败：

- 每帧克隆到 `keep_alive`，评分结束才释放：结果正确，但显存随帧数线性增长。
- 每次 submit 后等待 `vmafx_frame_release_fence`：第 0 帧就死锁，因为最后一帧引用尚未释放，fence 不会 signal。

当前实现使用 VMAFx 的 `max_in_flight` 语义：

```cpp
std::deque<PendingPair> pending;
// submit 后 push {ref, dist}
while (pending.size() > max_in_flight) {
    av_frame_free(&pending.front().ref);
    av_frame_free(&pending.front().dist);
    pending.pop_front();
}
// vmafx_flush 后释放剩余帧
```

这样生产者最多保留 `max_in_flight` 对输入帧，VMAFx 始终能读到有效 surface，显存占用有界。`fi.release` 和 `fi.user` 均为空，所有权由评分器自己管理。

## 支持的输入

| 输入 | 零拷贝 | 说明 |
| --- | --- | --- |
| H.264 8-bit NV12 | 是 | `h264_cuvid` |
| HEVC 8-bit NV12 | 是 | `hevc_cuvid` |
| HEVC 10-bit P010 | 是 | `hevc_cuvid`，P010 设备帧 |
| 10-bit SDR V1/V0 模型 | 是 | 已验证与 CPU 分值一致 |
| HDR-VMAF 模型（10-bit P010 PQ/BT.2020） | 是 | 设备侧转 16-bit ICtCp；支持模型显示尺寸缩放 |
| HDR-VMAF 模型 + 8-bit / HLG / 4:2:2 / 4:4:4 / 12-bit | 否 | 回退主机 zimg pipe |
| raw 输入 | 否 | 回退 pipe |
| trim / 尺寸不一致 / 奇数尺寸 | 否 | 回退 pipe |
| 请求位深与输入位深不一致 | 否 | 回退 pipe |

回退不是错误：`ZeroCopyUnavailable` 会被 `do_score` 捕获，改走 FFmpeg 管道并继续输出结果。回退时 JSON 的 `decode` 为 `pipe`；零拷贝成功时为 `cuda`。如果显式传入 `--cuda-device`，评分器会先验证该设备；无效设备是硬错误，不会被 pipe 回退掩盖。设备有效但编解码器/格式不支持零拷贝时，仍按原策略回退。

## 前置条件

- NVIDIA GPU，驱动支持 CUDA 13。
- FFmpeg 8，且 `avcodec-63.dll` 带 `h264_cuvid` / `hevc_cuvid`。
- VMAFx 使用 `VMAFX_ENABLE_CUDA` + `VMAFX_ZEROCOPY_CUDA` 构建。
- 评分器目录包含：
  - `vmafx-score-cuda-zc.exe`
  - `libvmafx-1.dll`（CUDA + zimg）
  - `libvmaf-3.dll`
  - `libzimg-2.dll`
  - `libgcc_s_seh-1.dll`、`libstdc++-6.dll`、`libwinpthread-1.dll`
  - `avcodec-63.dll` 等 FFmpeg 8 运行库（可在 FFmpeg 目录或 PATH 中）

`ScorerRunner.ZeroCopyScorerReady` 检查 zc exe、`libvmafx-1.dll` 和 `libzimg-2.dll`。`avcodec-63.dll` 等 FFmpeg shared DLL 由宿主 FFmpeg 目录提供，不随插件分发；如果零拷贝 scorer 因缺少或版本不匹配而无法启动，插件在设备探测时会尝试 `vmafx-score-cuda.exe` 并将后续评分固定到该传统 CUDA scorer。

## 构建

```powershell
g++ -std=c++20 -O2 -municode `
  -D__STDC_CONSTANT_MACROS -DVMAFX_ENABLE_CUDA -DVMAFX_ZEROCOPY_CUDA `
  -I<ffmpeg>/include -I<vmafx>/core/include -I<cuda>/include `
  src/vmafx-score/main.cpp `
  -o artifacts/scorer-stage/cuda/vmafx-score-cuda-zc.exe `
  -L<ffmpeg>/lib/x64 -lavformat-63 -lavcodec-63 -lavutil-61 `
  -L<vmafx-cuda-build>/src -lvmafx -lvmaf `
  -L<cuda>/lib/x64 -lcuda `
  -static-libgcc -static-libstdc++
```

`libvmafx-1.dll` 仍需 `libzimg-2.dll` 和 MinGW 运行库；即使 exe 静态链接 libgcc/libstdc++，运行时目录也必须带这三个 DLL。

## CLI 验证

```powershell
vmafx-score-cuda-zc.exe score `
  --ref ui-ref.mp4 --dist ui-dist.mp4 `
  --model models/vmaf_v1.0.16/vmaf_v1.0.16_3d0h.json `
  --json out.json --decode cuda `
  --ffmpeg ffmpeg.exe --ffprobe ffprobe.exe
```

结果中的关键字段：

```json
{
  "backend": "cuda",
  "decode": "cuda",
  "device": "NVIDIA GeForce RTX 4060 Laptop GPU",
  "pooled_metrics": { "vmaf": { "mean": 64.044062 } }
}
```

回退时 `decode` 为 `pipe`，`backend` 可能是 `cuda`（主机帧 + CUDA 预分配不可用时）或 `cpu`（HDR 主机路径）。

## 已验证数据

- 30 帧 1080p V1 3H：`64.044062`，与 CPU/旧 CUDA 完全一致。
- 300 帧 1080p V1 3H：`64.043291`，与 CPU 一致；零拷贝 5.69 s，CPU 13.54 s。
- 10-bit SDR V1 3H：零拷贝与 CPU 完全一致。
- HDR-VMAF 10-bit：主机 zimg 路径 `12.84`，与 CPU 一致。
- HDR-VMAF 1080p 同源：零拷贝 `99.999460`，主机 pipe `99.921276`；零拷贝更接近 100。
- HDR-VMAF 1080p 模糊对：零拷贝 `19.062837`，主机 pipe `19.105843`，差 `0.043`。
- HDR-VMAF 4K 同源：零拷贝 `99.754357`，主机 pipe `99.475529`；零拷贝的缩放一致性反而更好。
- HDR-VMAF 4K 24 帧：零拷贝进度约 `58–71 fps`，主机 pipe 约 `9 fps`；1080p 同源约 `74 fps` vs `28 fps`。这是本机 RTX 4060 Laptop 的观测值，不是硬性指标。
- HDR 模型 + 8-bit 输入：主机 zimg 路径成功，分数与 10-bit HDR 输入不同（输入色彩转换不同，属预期）。
- 奇数尺寸 1919x1079 4:4:4 输入：pipe 4:2:0 转换按 ceil 计算 chroma，不再越界崩溃。
- raw / trim / scale / 720p 与 1080p 混用 / 请求 10-bit：均成功完成并标记 `decode:"pipe"`。
