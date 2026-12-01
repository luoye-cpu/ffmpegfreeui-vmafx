# 0.2.0 — VMAFx 零拷贝 CUDA

日期：2026-12-01

## 新增

- `vmafx-score-cuda-zc.exe`：FFmpeg CUDA 硬解 → VMAFx 设备帧零拷贝导入，不再经 stdout 回传 CPU 帧。
- 有界 `max_in_flight` 帧保活：显存不随片长线性增长，VMAFx 仍能在多次 submit 之间安全读取 surface。
- 插件 `VMAFx GPU` 下拉框：自动 / CUDA / CPU；自动优先零拷贝，再回退旧 CUDA，最后 CPU。
- `cuda-info` 改为检测 VMAFx CUDA 设备，输出 `zerocopy` 与设备名。
- 10-bit SDR P010 零拷贝。
- HDR-VMAF 自动主机路径：HDR 的 `conversion_target` 需要主机帧，插件明确提示并使用 zimg 主机评分，不再尝试零拷贝。
- 运行时统一带 zimg + MinGW 运行库；HDR 8/10-bit、raw、trim、scale、尺寸不一致、奇数尺寸、位深不匹配均可回退 pipe。
- 奇数 4:2:0 的 chroma 按 ceil 计算，修复奇数尺寸回退时的越界崩溃。
- 一站式安装器重新构建，安装后 DLL 与 `artifacts/plugin` SHA256 一致。

## 移除

- 全帧 `keep_alive` 克隆。
- `vmafx_frame_release_fence` + 每次 submit 后等待（会死锁）。
- 插件临时诊断日志 `vmafx-entry.log` 写入；入口异常改走 `Debug.WriteLine`。

## 验证

- 30 帧 1080p V1 3H 零拷贝：`64.044062`，与 CPU/旧 CUDA 一致。
- 300 帧 1080p V1 3H 零拷贝：`64.043291`，与 CPU 一致；5.69 s vs CPU 13.54 s。
- 10-bit SDR V1 3H：零拷贝与 CPU 一致。
- HDR-VMAF 10-bit 主机 zimg：`12.84`，与 CPU 一致。
- 真实 FFmpegFreeUI 6.6.5 GUI：V1 3H、GPU 自动，提示“VMAFx 零拷贝 CUDA 评测完成”。

## 产物

- `artifacts/plugin/VmafxBridge.3fui.dll`
- `artifacts/installer/VmafxBridge-Installer.exe`
- `artifacts/VmafxBridge-runtime.7z`

运行时包含 17 个模型、三套评分器、`libvmafx-1.dll`、`libvmaf-3.dll`、`libzimg-2.dll`、MinGW 运行库。SYCL 运行时不再携带 `sycl-jit.dll`，Level Zero 路径由 Intel 驱动编译 SPIR-V。

## 7z 单文件包

- 压缩：7-Zip 26.04 `7zr.exe`，`-m0=lzma2 -mx=9 -mmt=1 -ms=on`。
- 默认含 AMD HIP：`artifacts/VmafxBridge-runtime.7z` 42,906,680 字节；`artifacts/plugin/VmafxBridge.3fui.dll` 43,641,856 字节；`artifacts/installer/VmafxBridge-Installer.exe` 43,734,261 字节。
- 不含 AMD HIP 的版本：安装器 10,892,021 字节。
- HIP 组件原始 142,372,857 字节，其中 `amd_comgr_3.dll` 占 113,899,792 字节。
- 旧完整 zip/插件/安装器约 87 MB；含 HIP 的 7z 安装器约为旧版的 50.1%。
