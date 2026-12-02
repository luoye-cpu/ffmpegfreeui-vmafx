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
| N卡（NVIDIA CUDA） | `cuda\vmafx-score-cuda-zc.exe`; if unavailable, `cuda\vmafx-score-cuda.exe` | `CUDA_VISIBLE_DEVICES=<index>` + `--cuda-device <index>` |
| A卡（AMD HIP） | `hip\vmafx-score-hip.exe` | `--device <index>` |
| I卡（Intel SYCL） | `sycl\vmafx-score-sycl.exe` | `ONEAPI_DEVICE_SELECTOR=level_zero:<index>` |

The CUDA zero-copy executable is preferred for scoring when it is packaged and its `libvmafx-1.dll` / `libzimg-2.dll` are present. It handles SDR and HDR; unsupported inputs fall back to the host pipe path inside the same executable, so the UI still gets a score. The legacy `vmafx-score-cuda.exe` is only a fallback and accepts `--decode cuda` as a no-op.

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
- HDR-VMAF zero-copy, CUDA + RTX 4060: 1920x1080 10-bit PQ same-source `mean=99.999460`; blurred pair `mean=19.062837` vs host pipe `19.105843` (Δ0.043); 320x180 -> 1920x1080 and 3840x2160 -> 1920x1080 both stay on `decode=cuda`.
- HIP: no AMD GPU on the test machine; UI reports no device. Real HIP hardware is still unverified.
- SYCL: device selection is wired through `sycl-ls` + `ONEAPI_DEVICE_SELECTOR`; no Intel GPU test on this machine.

## Limits

- HDR-VMAF on CUDA zero-copy converts 10-bit P010 to the model's 16-bit ICtCp on the device. The scaled path uses a bilinear luma filter; the host zimg path uses Lanczos (downscale) / bicubic (upscale), so 4K -> 1080 self-scores around 99.75 rather than 100. Same-size HDR and all SDR paths match the host path closely.
- HDR-VMAF on HIP/SYCL now enables the GPU feature path (`use_gpu = !gpu_off`); the 10-bit host picture is converted to the model target by VMAFx and uploaded to the backend's device pool. Real AMD/Intel hardware validation is still pending.
- HDR dynamic metadata (Dolby Vision RPU, HDR10+, mastering display, MaxCLL/MaxFALL) is reported by the CUDA zero-copy build as a separate metadata-fidelity score; it does not change the VMAF score unless a future explicit penalty option is enabled. The pipe path cannot see frame side data.
- HDR/SDR mixed-transfer comparisons are rejected instead of producing a meaningless score. HLG is rejected for HDR-VMAF v1.1.8.
- The plugin does not bundle FFmpeg. PSNR/SSIM/XPSNR and video decoding require a working `ffmpeg.exe` / `ffprobe.exe`.
- AMD HIP and Intel SYCL binaries must be built with their vendor toolchains; the plugin only selects and launches them.
