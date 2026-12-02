# 零拷贝 CUDA 评分路径

> Intel SYCL / AMD HIP 后端见 [`backends.md`](backends.md)。它们当前是主机解码 + GPU 上传，不复用本文的 CUDA 设备帧零拷贝链路。

## 目标

`vmafx-score-cuda-zc.exe` 把 FFmpeg CUDA 解码得到的设备帧直接导入 VMAFx，避免：

```text
FFmpeg CUDA 解码 -> 下载到 CPU -> 写 stdout -> 评分器读回 CPU -> 再上传 GPU
```

最终链路：

```text
FFmpeg h264_cuvid / hevc_cuvid
        |
        v
AVFrame（NV12 / P010，AV_PIX_FMT_CUDA）
        |
        v
VMAFx device import（vmafx_import_avframe / device frame）
        |
        v
VMAFx CUDA 特征提取与 VMAF 评分
```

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
| HDR-VMAF 模型 | 否 | `conversion_target` 需要主机 zimg 先转 16-bit ICtCp；CUDA 走 legacy 路径（主机转换→上传），不是零拷贝 |
| raw 输入 | 否 | 回退 pipe |
| trim / scale / 尺寸不一致 / 奇数尺寸 | 否 | 回退 pipe |
| 请求位深与输入位深不一致 | 否 | 回退 pipe |

回退不是错误：`ZeroCopyUnavailable` 会被 `do_score` 捕获，改走 FFmpeg 管道并继续输出结果。回退时 JSON 的 `decode` 为 `pipe`；零拷贝成功时为 `cuda`。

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

`ScorerRunner.ZeroCopyScorerReady` 会检查 zc exe、`libvmafx-1.dll`、`libzimg-2.dll`，以及 `avcodec-63.dll` 是否可找到；缺一就回退旧 CUDA / CPU，避免子进程启动即失败。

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
- HDR 模型 + 8-bit 输入：主机 zimg 路径成功，分数与 10-bit HDR 输入不同（输入色彩转换不同，属预期）。
- 奇数尺寸 1919x1079 4:4:4 输入：pipe 4:2:0 转换按 ceil 计算 chroma，不再越界崩溃。
- raw / trim / scale / 720p 与 1080p 混用 / 请求 10-bit：均成功完成并标记 `decode:"pipe"`。
