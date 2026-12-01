# Intel SYCL and AMD HIP backends

The plugin now has first-class backend slots for Intel and AMD. They are
**GPU-compute backends with host decode + upload**, not CUDA-style zero-copy:

| Backend | Decoder | Transfer | V1 3H | Zero-copy |
| --- | --- | --- | --- | --- |
| NVIDIA CUDA | `h264_cuvid` / `hevc_cuvid` | device frame import | verified | yes |
| Intel SYCL | FFmpeg QSV/D3D11VA or software decode | host picture → SYCL device | verified on RaptorLake iGPU | no (Windows) |
| AMD HIP | FFmpeg D3D11VA or software decode | host picture → HIP device | implementation ready, needs AMD GPU | no (Windows) |
| CPU | software | none | verified | n/a |

The scorer accepts `--backend sycl` or `--backend hip`; the plugin selects
the matching executable and passes the flag. On Windows the plugin is a
single process launched by FFmpegFreeUI, so host decode is used deliberately:
FFmpeg's Windows D3D11VA frames cannot be imported by libvmaf's HIP API, and
the Intel SYCL Windows path stages through D3D11 shared surfaces rather than
binding a decoder surface directly. Both paths therefore perform one host
picture upload per frame, then run the feature extractors on the GPU.

## Runtime layout

The runtime is optional per backend; the plugin probes it at startup:

```text
VmafxBridge/
  vmafx-score.exe                 CPU
  cuda/
    vmafx-score-cuda-zc.exe       CUDA zero-copy
    vmafx-score-cuda.exe          CUDA legacy fallback
    libvmafx-1.dll
    libvmaf-3.dll
    libzimg-2.dll
  sycl/
    vmafx-score-sycl.exe
    libvmafx-1.dll                 if dynamically linked
    libvmaf-3.dll
    libzimg-2.dll
  hip/
    vmafx-score-hip.exe
    libvmafx-1.dll                 if dynamically linked
    libvmaf-3.dll
    libzimg-2.dll
  models/
```

`sycl/vmafx-score-sycl.exe` and `hip/vmafx-score-hip.exe` may be statically
linked; the plugin only requires the executable and treats `gpu-info` as the
authority for driver/device availability. If the executable is dynamically
linked, keep its DLLs in the same folder.

## Probe contract

Every GPU scorer supports `gpu-info`:

```json
{"backend":"sycl","available":true,"device":"Intel SYCL device"}
{"backend":"hip","available":false,"error":"HIP state init failed: -40"}
```

`cuda-info` remains supported and returns `cuda:true` / `cuda:false` for
backward compatibility. The plugin checks available backends in this order:

1. NVIDIA CUDA
2. Intel SYCL
3. AMD HIP
4. CPU

Explicit selection is respected. If the selected scorer is not installed, the
combo keeps the choice visible and shows `未安装 … 评分器；评测将回退 CPU。`
rather than silently switching back to `自动`. If the executable exists but
the driver/device probe fails, the UI reports the probe error and resets to
`自动`. HDR models always use the host/CPU path because their
`conversion_target` needs host pictures.

## Building the vendor runtime

Build libvmaf with the vendor backend first, using the upstream VMAFx
instructions:

```powershell
# Intel Windows (MSVC + oneAPI; see upstream docs/backends/sycl/windows.md)
meson setup build-sycl core --buildtype release --default-library=static `
  -Denable_float=true -Dcpp_std=c++latest -Denable_cuda=false -Denable_sycl=true
ninja -C build-sycl

# AMD (ROCm; see upstream docs/backends/hip/overview.md)
meson setup build-hip core -Denable_cuda=false -Denable_sycl=false `
  -Denable_hip=true -Denable_hipcc=true
ninja -C build-hip
```

Then compile the scorer against that `libvmaf` (and, for a dynamic VMAFx
build, its `libvmafx`):

```powershell
# Example with a MinGW-compatible dynamic VMAFx build. The Intel Windows
# static MSVC build needs the same MSVC ABI/link line instead.
g++ -std=c++20 -O2 -municode -D__STDC_CONSTANT_MACROS -DVMAFX_ENABLE_SYCL `
  -I<VMAFx>/core/include -I<FFmpeg>/include `
  src/vmafx-score/main.cpp `
  -o artifacts/scorer-stage-zimg/sycl/vmafx-score-sycl.exe `
  -L<FFmpegImportLibs> -lavformat-63 -lavcodec-63 -lavutil-61 `
  -L<VMAFxBuild>/src -lvmafx -lvmaf `
  -static-libgcc -static-libstdc++
```

For HIP use `-DVMAFX_ENABLE_HIP` and the HIP build directory. Do not define
`VMAFX_ZEROCOPY_CUDA` for either; that flag is CUDA-only.

The checked-in helper does the HIP verification and staging end to end:

```powershell
# Fails with an actionable message when HIP SDK / hipcc is absent.
# Never creates a fake "HIP" executable.
.\scripts\build-hip-scorer.ps1 -HipSdk 'C:\Program Files\AMD\ROCm\7.0'

# If libvmafx was already built with -Denable_hip=true:
.\scripts\build-hip-scorer.ps1 -SkipVmafBuild
```

The SYCL side uses the MSVC/`icx-cl` flow documented in
`tools/build-sycl-vmaf.bat` and `tools/build-sycl-scorer.bat`; do not mix the
MinGW HIP import libraries with the MSVC SYCL `vmafx.lib`.

## Current verification status

- **Intel SYCL is verified on real hardware**: Intel RaptorLake-S Mobile
  Graphics Controller (UHD-class iGPU), Level Zero backend, SPIR-V JIT.
  30 frames, 1080p, V1 3H: `mean=64.044062`, `min=60.710099`,
  `max=65.494659`, `harmonic_mean=64.031947`, about 3.7 fps. The score is
  frame-for-frame identical to CUDA.
- **CUDA zero-copy remains the default CUDA path** and was rebuilt/rechecked
  after the backend work: 30 frames, V1 3H, `64.044062`. The GUI launches
  `cuda\vmafx-score-cuda-zc.exe` and reports “零拷贝 CUDA 评测完成”.
  The legacy `cuda\vmafx-score-cuda.exe` also returns `64.044062` as a
  fallback.
- **AMD HIP is implemented and now shipped in the default runtime**, but is
  **not hardware-verified here**: this machine has no AMD GPU. The bundled
  `hip\vmafx-score-hip.exe`, `amdhip64_7.dll` and `amd_comgr_3.dll` produce
  `{"backend":"hip","available":false,"error":"HIP state init failed: -19"}` on
  this host; a real AMD GPU is required for a result. `scripts/build-hip-scorer.ps1`
  rebuilds the same binary when a HIP SDK is available.
- Plugin GUI acceptance: the five-slot combo (自动 / CPU / NVIDIA CUDA /
  Intel SYCL / AMD HIP), per-backend detection, device label, SYCL score and
  CUDA zero-copy score were exercised in the FFmpegFreeUI host.

## Limits

- **Intel Windows**: no true zero-copy. A D3D11 shared surface can be imported
  by SYCL but the Windows path in libvmaf copies through staging. True
  zero-copy for Intel currently requires Linux VA-API dmabuf.
- **AMD Windows**: `vmaf_hip_state_init` + host pictures works, but FFmpeg's
  D3D11VA frames are not HIP device frames; importing them would need a
  D3D11→HIP interop bridge, which this plugin does not implement.
- **NPU**: VMAFx's OpenVINO NPU path is for tiny-AI/DNN models only. VMAF's
  ADM/VIF/motion feature pipeline has no NPU twin; NPU cannot accelerate this
  page.
