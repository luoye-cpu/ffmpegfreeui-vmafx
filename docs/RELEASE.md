# 0.3.0 — 复用 3FUI 质量评测页 + 后端/显卡选择

日期：2026-12-02

## 变更

- 弃用上一版的 `VmafxPanel` / `VmafxLakePanel` / `VmafxNativePanel`、宿主原生窗体反射嵌入和 `ffmpeg-shim` 方案；这些文件和工程已删除。
- 直接复制 FFmpegFreeUI 6.6.5 的“简易质量评测”页面：
  - `VmafxQualityForm.vb` / `.Designer.vb`
  - `VmafxQualityChartForm.vb` / `.Designer.vb`
  - `VmafModelComboBox.vb`
- 页面顶部新增“加速后端 / 显卡 / 检测”行：
  - 无（CPU）
  - N卡（NVIDIA CUDA）
  - A卡（AMD HIP）
  - I卡（Intel SYCL）
  - 具体显卡下拉框，显示索引、名称、显存
- 评分链路：
  - PSNR / SSIM / XPSNR 继续走宿主 FFmpeg。
  - VMAF 改走 `vmafx-score`，使用原 3FUI 的 JSON 解析和逐帧数据展示。
  - 模型列表改由 VMAFx 运行时 `models` 目录生成，不再生成 3FUI 的“· CUDA”重复项。
  - CUDA 锁定 `CUDA_VISIBLE_DEVICES` + `--cuda-device`；HIP 传 `--device`；SYCL 使用 `ONEAPI_DEVICE_SELECTOR` + `sycl-ls`。
- 评分器新增 `--device N` 和 `--list-devices`，设备枚举返回 JSON。
- HDR-VMAF 在 CUDA 后端不再强制 CPU：主机 zimg 将 10-bit 输入转换为模型的 16-bit ICtCp，再上传设备；特征与 pooling 在 GPU 执行。顶部页面在评分完成后显示 scorer 返回的“实际评分”后端；SYCL/HIP 仍回退 CPU 时会明确显示。
- 核心库新增输入格式与设备池格式分离：`pic_params` 可描述 16-bit 转换目标，同时用 `input_params` 校验 10-bit 主机输入；新增对应 CUDA 回归测试。
- 首次打开页面时主动刷新 VMAFx 模型列表，修复 AUTO 因模型列表只有 AUTO 而报“未找到非4K档适用的 V1 或 V0 NEG 模型”。
- 删除临时自动切页、布局日志、测试后端/测试运行等诊断代码。

## 验证

- 15 帧 854x480 raw YUV，CPU `mean=90.932234`；CUDA `mean=90.932234`，完全一致。
- 宿主页面 CPU：PSNR `39.059`、SSIM `0.978800`、VMAF `85.324`、XPSNR `32.649`。
- 宿主页面 N卡 + RTX 4060：同样四项成绩；VMAFx 输出 `backend=cuda`。
- 顶部显示 `N卡（NVIDIA CUDA）`、`显卡 0 · NVIDIA GeForce RTX 4060 Laptop GPU · 8.0 GB`，选择已持久化。
- HDR-VMAF 3d0h + CUDA：320x180 10-bit PQ 同源 `100.000000`、模糊 `0.000000`；1920x1080 24 帧同源 `99.921276`；均返回 `backend=cuda`，GPU 利用率 39–62%。
- HDR-VMAF 页面：显式选择 `hdr_vmaf_v1.1.8_3d0h` 后，VMAF 结果 `100.000`，日志显示“评分后端：N卡（NVIDIA CUDA）”，顶部标签变为“实际评分：N卡（NVIDIA CUDA）”。
- AMD HIP：本机无 AMD GPU，UI 正确提示未检测到设备。
- Intel SYCL：设备选择逻辑已接好，未在 Intel GPU 上实测。

## 限制

- HDR-VMAF 的 CUDA 路径仍是“主机 zimg 转换 → 设备上传”，不是零拷贝；`conversion_target` 模型仍拒绝设备帧直接转换。
- HDR-VMAF 在 HIP/SYCL 上仍回退主机评分；不解析 Dolby Vision RPU / HDR10+ 动态元数据，HDR/SDR 混合 transfer 会被拒绝。
- 评分器仍只接受 `yuv420p` / `yuv420p10le`；12-bit、4:2:2、4:4:4 输入会先降位/降采样。

## 产物

- `src/plugin/bin/Release/net11.0-windows10.0.17763.0/VmafxBridge.dll`
- `artifacts/plugin/VmafxBridge.3fui.dll`
- `Plugin/VmafxBridge/` 外部运行时目录（当前验证方式）
