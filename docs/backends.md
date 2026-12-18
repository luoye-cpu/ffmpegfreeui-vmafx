# Backends and device selection

The plugin page adapts the quality-evaluation controls from FFmpegFreeUI 6.6.10, with one added row at the top:

```text
加速后端：[无（CPU） / N卡（NVIDIA CUDA） / A卡（AMD HIP） / I卡（Intel SYCL） / 核显低负载（Intel 硬解 + CPU 计算）]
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
| I卡（Intel SYCL） | `sycl\vmafx-score-sycl.exe` | 新版 `--device <index>`；旧版仅默认设备 |
| 核显低负载（Intel 硬解 + CPU 计算） | `vmafx-score.exe` | `--gpu-off --hwaccel auto`，不枚举评分 GPU |

The CUDA zero-copy executable is preferred for scoring when it is packaged and its `libvmafx-1.dll` / `libzimg-2.dll` are present. It handles SDR and HDR; unsupported inputs fall back to the host pipe path inside the same executable. If the zero-copy process cannot start (for example, the host FFmpeg does not expose the matching FFmpeg 8 shared DLLs), device probing retries `vmafx-score-cuda.exe` and pins that scorer for the subsequent run. The legacy executable accepts `--decode cuda` as a no-op.

## Device enumeration

The plugin calls the selected scorer with `--list-devices`. The scorer returns JSON:

```json
{"backend":"cuda","devices":[{"index":0,"name":"NVIDIA GeForce RTX 4060 Laptop GPU","memory":8585216000,"runtime":"cuda driver 13.5"}]}
```

The GPU combo displays `显卡 <index> · <name> · <memory>`. CPU is represented by a synthetic device `显卡 0 · CPU（软件评分）`.

For SYCL, current scorers enumerate devices through `--list-devices` and select them with `--device`; the plugin clears remapping selectors and constrains enumeration to Level Zero. If an older scorer lacks device-list support, the plugin probes and labels its default device as legacy rather than pretending that arbitrary device selection is available. `sycl-ls.exe` is not required by the current plugin path.

The Intel low-load mode is separate from SYCL compute: VMAF always runs on the CPU scorer, while video decoding tries Intel QSV, then D3D11VA, then software decode. If a hardware process fails at startup or after producing frames, the scorer discards that run and restarts the complete comparison with the next decoder. JSON `decode` and the result hint report the path that actually completed. Still images use CPU decoding.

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
    libvmafx-1.dll / libvmaf-3.dll / libzimg-2.dll / MinGW runtimes
  hip\
    vmafx-score-hip.exe
  sycl\
    vmafx-score-sycl.exe
    oneAPI Level Zero / SYCL runtime DLLs
```

If the plugin DLL was built with an embedded runtime, the same tree is extracted under `%LOCALAPPDATA%\VmafxBridge\runtime-<build id>` and used instead of the external directory.

## Editions（发布版本）

The plugin ships in two packaging editions selected at build time via `build.ps1 -Edition`:

- **Standard**（默认）: bundles the CPU scorer, `cuda\`（零拷贝 + 传统回退）and `sycl\`（Intel oneAPI runtime）. About 11 MB compressed.
- **Full**: Standard plus `hip\`（`vmafx-score-hip.exe`、`amdhip64_7.dll`、`amd_comgr_3.dll`）. About 39 MB compressed.

Both editions embed the same VMAF model set; the plugin and installer binaries are identical. Backends not in the edition are excluded from the archive, and the UI reports them as unavailable.

## Historical verification status (FFmpegFreeUI 6.6.5)

The results below were measured on the earlier 6.6.5 host and are not evidence of successful loading on 6.6.10.

- CPU: 15-frame 854x480 raw YUV, V1 3H, `mean=90.932234`.
- CUDA: same input, `mean=90.932234`, identical to CPU.
- Host page, CPU: PSNR `39.059`, SSIM `0.978800`, VMAF `85.324`, XPSNR `32.649`.
- Host page, CUDA + RTX 4060: same four values; VMAFx reports `backend=cuda`.
- HDR-VMAF 3d0h, CUDA + RTX 4060: 320x180 10-bit PQ same-source `mean=100.000000`, blurred `0.000000`; 1920x1080 24 frames `mean=99.921276`; all report `backend=cuda`.
- HDR-VMAF zero-copy, CUDA + RTX 4060: 1920x1080 10-bit PQ same-source `mean=99.999460`; blurred pair `mean=19.062837` vs host pipe `19.105843` (Δ0.043); 320x180 -> 1920x1080 and 3840x2160 -> 1920x1080 both stay on `decode=cuda`.
- HIP: no AMD GPU on the test machine; UI reports no device. Real HIP hardware is still unverified.
- SYCL: `--list-devices` / `--device` selection is wired. On 2026-12-19 the rebuilt 0.3.0 scorer enumerated an Intel RaptorLake-S integrated GPU and completed a 4-frame 854x480 8-bit raw same-source score (`backend=sycl`, `mean=100.000000`). This verifies the scorer launch and device path, not the complete 3FUI page/real-media acceptance.
- Intel low-load mode: Intel D3D11VA and software frame hashes and 8/10-bit scores match; QSV availability depends on FFmpeg build, driver and hardware.

## Current scorer hardware verification (2026-12-17)

Using the staged runtime built on 2026-12-03 08:30 (CUDA zero-copy) / 08:58 (SYCL), with an RTX 4060 Laptop GPU and Intel RaptorLake-S integrated GPU. The 0.3.0 rebuilt scorer was also checked on 2026-12-19:

- CUDA: `--list-devices` found the RTX 4060; HDR two-frame `--decode cuda` score completed with `backend=cuda`, `decode=cuda`, `mean=100.000000`.
- SYCL: `--list-devices` found the Intel GPU; `--device 0` scored a 15-frame VMAF sample with `backend=sycl`, `mean=85.323817`.
- SYCL (0.3.0 rebuild): `--list-devices` found the same Intel GPU; a 4-frame raw same-source sample scored `backend=sycl`, `mean=100.000000`.
- The zero-copy executable imports `avcodec-63.dll`, `avformat-63.dll` and `avutil-61.dll`; these FFmpeg 8 shared DLLs are not bundled. The plugin prepends the directory of its resolved `ffmpeg.exe` to the scorer's `PATH`. The host's FFmpeg 8 shared DLLs (FFmpegFreeUI 6.6.10, `C:\图吧工具箱\ffmpeg`) are MinGW builds whose own `libstdc++-6.dll` / `libgcc_s_seh-1.dll` / `libwinpthread-1.dll` dependencies resolve from the scorer's application directory first; a bundled runtime from an older toolchain caused Windows status `0xC0000139` (entry point not found) and a silent fallback to the legacy CUDA scorer. `build.ps1 -FfmpegRuntimeDir` now stages the host's own MinGW runtime trio over the bundled one; with that, the packaged zero-copy scorer enumerated the RTX 4060 and completed a two-frame HDR self-score (`decode=cuda`, `mean=100.000000`) against the host's `ffmpeg.exe`/`ffprobe.exe`.

## Limits

- HDR-VMAF on CUDA zero-copy converts 10-bit P010 to the model's 16-bit ICtCp on the device. The scaled path uses a bilinear luma filter; the host zimg path uses Lanczos (downscale) / bicubic (upscale), so 4K -> 1080 self-scores around 99.75 rather than 100. Same-size HDR and all SDR paths match the host path closely.
- HDR-VMAF on HIP/SYCL now enables the GPU feature path (`use_gpu = !gpu_off`); the 10-bit host picture is converted to the model target by VMAFx and uploaded to the backend's device pool. The SDR SYCL device path was verified with the rebuilt scorer; real AMD HIP and Intel SYCL HDR/real-media acceptance remain pending.
- HDR dynamic metadata (Dolby Vision RPU, HDR10+, mastering display, MaxCLL/MaxFALL) is reported by the CUDA zero-copy build as a separate metadata-fidelity score; it does not change the VMAF score unless a future explicit penalty option is enabled. The pipe path cannot see frame side data.
- HDR/SDR mixed-transfer comparisons are rejected instead of producing a meaningless score. HLG is rejected for HDR-VMAF v1.1.8.
- The plugin does not bundle FFmpeg. PSNR/SSIM/XPSNR and video decoding require a working `ffmpeg.exe` / `ffprobe.exe`.
- AMD HIP and Intel SYCL binaries must be built with their vendor toolchains; the plugin only selects and launches them.
