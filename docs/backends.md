# Backends and device selection

The plugin page uses the same quality-evaluation controls as FFmpegFreeUI 6.6.5, with one added row at the top:

```text
加速后端：[无（CPU） / N卡（NVIDIA CUDA） / A卡（AMD HIP） / I卡（Intel SYCL）]
显卡：    [具体设备]
检测：    [重新枚举]
```

PSNR, SSIM and XPSNR are executed by the host FFmpeg. VMAF is executed by the selected VMAFx scorer. The backend choice only affects VMAF; it does not change the host FFmpeg commands for the other metrics.

## Scorer selection

| UI choice | Scorer | Device lock |
| --- | --- | --- |
| 无（CPU） | `vmafx-score.exe` | none |
| N卡（NVIDIA CUDA） | `cuda\vmafx-score-cuda.exe`; if missing, `cuda\vmafx-score-cuda-zc.exe` | `CUDA_VISIBLE_DEVICES=<index>` + `--cuda-device <index>` |
| A卡（AMD HIP） | `hip\vmafx-score-hip.exe` | `--device <index>` |
| I卡（Intel SYCL） | `sycl\vmafx-score-sycl.exe` | `ONEAPI_DEVICE_SELECTOR=level_zero:<index>` |

The CUDA zero-copy executable is kept as a fallback. The normal CUDA build is preferred because it covers more models and avoids zero-copy-specific restrictions.

## Device enumeration

The plugin calls the selected scorer with `--list-devices`. The scorer returns JSON:

```json
{"backend":"cuda","devices":[{"index":0,"name":"NVIDIA GeForce RTX 4060 Laptop GPU","memory":8585216000,"runtime":"cuda driver 13.5"}]}
```

The GPU combo displays `显卡 <index> · <name> · <memory>`. CPU is represented by a synthetic device `显卡 0 · CPU（软件评分）`.

For SYCL, the current scorer binary does not implement `--device`, so the plugin runs `sycl\sycl-ls.exe --verbose` and parses `[level_zero:gpu][level_zero:N]`; the chosen index is passed through `ONEAPI_DEVICE_SELECTOR`. If `sycl-ls.exe` is unavailable, the UI reports the backend as unavailable instead of pretending a device exists.

## Persistence

The selected backend and device index are stored in `%LOCALAPPDATA%\VmafxBridge\quality-ui.json` together with the quality-page state. On the next open, the page restores the backend, refreshes its device list, and selects the saved device index when it still exists.

## Runtime layout

```text
Plugin\VmafxBridge\
  vmafx-score.exe
  models\
  cuda\
    vmafx-score-cuda.exe
    vmafx-score-cuda-zc.exe
  hip\
    vmafx-score-hip.exe
  sycl\
    vmafx-score-sycl.exe
    sycl-ls.exe
```

If the plugin DLL was built with an embedded runtime, the same tree is extracted under `%LOCALAPPDATA%\VmafxBridge\runtime-<build id>` and used instead of the external directory.

## Verification status

- CPU: 15-frame 854x480 raw YUV, V1 3H, `mean=90.932234`.
- CUDA: same input, `mean=90.932234`, identical to CPU.
- Host page, CPU: PSNR `39.059`, SSIM `0.978800`, VMAF `85.324`, XPSNR `32.649`.
- Host page, CUDA + RTX 4060: same four values; VMAFx reports `backend=cuda`.
- HDR-VMAF 3d0h, CUDA + RTX 4060: 320x180 10-bit PQ same-source `mean=100.000000`, blurred `0.000000`; 1920x1080 24 frames `mean=99.921276`; all report `backend=cuda`.
- HIP: no AMD GPU on the test machine; UI reports no device. Real HIP hardware is still unverified.
- SYCL: device selection is wired through `sycl-ls` + `ONEAPI_DEVICE_SELECTOR`; no Intel GPU test on this machine.

## Limits

- HDR-VMAF on CUDA still converts 10-bit input to the model's 16-bit ICtCp target with host zimg, then uploads the converted frame to the device. Feature extraction and pooling run on GPU; this is not zero-copy.
- HDR-VMAF on HIP/SYCL currently falls back to host scoring, because only the CUDA path has the separated input/pool format plumbing. The UI reports the actual `backend` returned by the scorer.
- HDR dynamic metadata (Dolby Vision RPU, HDR10+ SEI) is not parsed; HDR/SDR mixed-transfer comparisons are rejected instead of producing a meaningless score.
- The plugin does not bundle FFmpeg. PSNR/SSIM/XPSNR and video decoding require a working `ffmpeg.exe` / `ffprobe.exe`.
- AMD HIP and Intel SYCL binaries must be built with their vendor toolchains; the plugin only selects and launches them.
