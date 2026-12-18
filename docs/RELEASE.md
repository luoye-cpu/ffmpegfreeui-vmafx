# 0.3.0 — 复用 3FUI 质量评测页 + 后端/显卡选择

日期：2026-12-02

## 当前上游适配目标（2026-12-16）

- 目标宿主已切换到官方 FFmpegFreeUI 6.6.10 x64，源码 commit `9f3aa3489866d1357f7009976dd37b748b99c160`。
- 已同步 Auto 4K 分档阈值，并为最新宿主新增图表弹窗样式/DisplayRectangle/Padding 生命周期适配；插件通过反射连接宿主 `ThisIsYourWindow`，不依赖宿主 Friend 模块。
- 本节记录后续 6.6.10 宿主实测结果；下方 0.3.0 原始发布记录及其 6.6.5 成绩保持为历史事实，不视作 6.6.10 验收。

## 维护改进（2026-12-15，尚未单独发布）

- 发布包拆分为两个版本（`build.ps1 -Edition`）：**Standard** = CUDA（零拷贝 + 传统回退）+ Intel SYCL（约 11 MB）；**Full** = Standard + AMD HIP（约 39 MB）。未选中的后端目录不会进入内嵌运行时；Standard 用户界面中 HIP 显示为不可用。

- 插件项目启用 `Option Strict On`；运行时错误和评测失败使用中文友好提示，详细异常与外部进程错误写入插件日志。
- 新增便携数据模式：在插件 DLL 旁创建 `VmafxBridge-Portable\`，设置、日志与内嵌运行时均保存在该目录，不使用 `%LOCALAPPDATA%`。
- 补充构建、故障排查和 Authenticode 签名说明，见 [`BUILD.md`](BUILD.md)、[`TROUBLESHOOTING.md`](TROUBLESHOOTING.md) 和下文。
- 新增“核显低负载（Intel 硬解 + CPU 计算）”选项：自动尝试 QSV、D3D11VA、软件解码；结果提示显示实际解码路径及回退情况。评分器遇到硬解中断会重新启动软件解码，不会混合部分硬解帧与重跑帧。
- 插件和安装器程序集版本统一为 `0.3.0`；评分器 `--version` 也报告 `0.3.0`。
- Intel D3D11VA 与软件解码的帧哈希、8/10-bit 评分一致性已验证；自动解码与故障回退覆盖见 [`BUILD.md`](BUILD.md)。
- 此维护记录不代表已签署新的发布包。2026-12-19 已生成 Standard/Full 本地发布产物并在 FFmpegFreeUI 6.6.10 宿主目录完成插件替换；插件和安装器暂不签名，AMD HIP 因无硬件未做真实评分验收。

## Authenticode 签名

签名需要单独取得受信任的代码签名证书。证书及私钥不得提交到仓库或嵌入构建脚本；正式发布时可在安全的发布环境中运行：

```powershell
$plugin = (Resolve-Path ".\artifacts\plugin\VmafxBridge.3fui.dll").Path
$timestamp = "http://timestamp.digicert.com"
signtool sign /fd SHA256 /tr $timestamp /td SHA256 /a $plugin

# 安装器会把 DLL 作为资源内嵌；必须在 DLL 签名后重新发布安装器。
$signedInstallerDir = ".\artifacts\installer-signed"
dotnet publish .\src\installer\VmafxBridgeInstaller.csproj `
  -c Release -r win-x64 --self-contained false `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=false `
  "-p:PluginDllPath=$plugin" -o $signedInstallerDir
if ($LASTEXITCODE -ne 0) { throw "签名版安装器构建失败：$LASTEXITCODE" }

$installer = Join-Path $signedInstallerDir "VmafxBridge-Installer.exe"
signtool sign /fd SHA256 /tr $timestamp /td SHA256 /a $installer
signtool verify /pa /all /v $plugin
signtool verify /pa /all /v $installer
```

安装器发布并安装后，还应对安装出的 `Plugin\VmafxBridge.3fui.dll` 运行 `signtool verify /pa /all /v`，确认资源确为已签名的 DLL。签名后应重新计算发布校验和，并在干净机器验证签名链、时间戳和安装流程。如使用特定证书，可将 `/a` 替换为证书选择参数，并依据证书供应商提供的安全方式访问私钥。测试用自签名证书需在测试机显式信任，不能作为公开发行的可信签名。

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
  - 核显低负载（Intel QSV / D3D11VA 硬解，CPU 评分）
  - 具体显卡下拉框，显示索引、名称、显存
- 评分链路：
  - PSNR / SSIM / XPSNR 继续走宿主 FFmpeg。
  - VMAF 改走 `vmafx-score`，使用原 3FUI 的 JSON 解析和逐帧数据展示。
  - 模型列表改由 VMAFx 运行时 `models` 目录生成，不再生成 3FUI 的“· CUDA”重复项。
  - CUDA 锁定 `CUDA_VISIBLE_DEVICES` + `--cuda-device`；HIP / 新版 SYCL 传 `--device`；旧版 SYCL 仅兼容其验证过的默认设备。
  - 核显低负载使用 CPU 评分器，自动按 QSV → D3D11VA → 软件解码回退，并在结果中标出实际路径。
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
- Intel SYCL：2026-12-19 在 Intel(R) RaptorLake-S Mobile Graphics Controller 上成功枚举 Level Zero 设备，并完成 854x480、8-bit、4 帧 raw 同源评分；CPU/CUDA/SYCL 的均分均为 100.000。该结果验证 scorer 可运行及设备枚举，不替代完整宿主页面/真实媒体解码验收。Intel D3D11VA 硬解与软件解码的帧哈希、8/10-bit 评分一致性也已验证；QSV 是否可用取决于 FFmpeg 构建、驱动和设备。

## 限制

- HDR-VMAF 的 CUDA 路径仍是“主机 zimg 转换 → 设备上传”，不是零拷贝；`conversion_target` 模型仍拒绝设备帧直接转换。
- HDR-VMAF 在 HIP/SYCL 上仍回退主机评分；不解析 Dolby Vision RPU / HDR10+ 动态元数据，HDR/SDR 混合 transfer 会被拒绝。
- 评分器仍只接受 `yuv420p` / `yuv420p10le`；12-bit、4:2:2、4:4:4 输入会先降位/降采样。

## 产物

- `src/plugin/bin/Release/net11.0-windows10.0.17763.0/VmafxBridge.dll`
- `artifacts/plugin/VmafxBridge.3fui.dll`
- `Plugin/VmafxBridge/` 外部运行时目录（当前验证方式）
