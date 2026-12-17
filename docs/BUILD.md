# 构建与测试

## 环境

- Windows x64
- CPU 需支持 x86-64-v3（AVX2，Intel Haswell 2013+ / AMD Zen 2017+）；评分器以 `-march=x86-64-v3` 编译
- .NET 11 SDK（项目目标框架为 `net11.0-windows10.0.17763.0`）
- 目标宿主的 `LakeUI.dll`，或 LakeUI 源码项目
- 仓库 CI 固定使用 `Directory.Build.props` 中记录的 LakeUI 版本和 commit；当前为 5.501，与 FFmpegFreeUI 6.6.11 源码声明的 NuGet fallback 同版（不是 LakeUI 上游最新版本）。若指定 `LakeUIAssembly`，应使用目标 FFmpegFreeUI 实际携带的 DLL 以匹配宿主 ABI。
- 可选：VMAFx 运行时目录及模型（用于打包运行时）
- 可选：7-Zip `7zr.exe`（用于生成体积较小的内嵌 7z）

## 构建插件

不嵌入评分运行时（开发验证方式）：

```powershell
dotnet build .\src\plugin\VmafxBridge.vbproj -c Release `
  -p:LakeUIProject="C:\path\to\LakeUI\LakeUI.vbproj" `
  -p:RuntimeZip= -p:RuntimeArchive= -p:SevenZiprPath=
```

也可以直接引用目标 FFmpegFreeUI 发行包中的 LakeUI 和随包依赖，以确保针对实际宿主 ABI 构建：

```powershell
dotnet build .\src\plugin\VmafxBridge.vbproj -c Release `
  -p:LakeUIAssembly="C:\path\to\FFmpegFreeUI\LakeUI.dll" `
  -p:RuntimeZip= -p:RuntimeArchive= -p:SevenZiprPath=
```

嵌入运行时并生成插件与安装器：

```powershell
.\build.ps1 `
  -LakeUIAssembly "C:\path\to\FFmpegFreeUI\LakeUI.dll" `
  -ScorerDir "C:\path\to\vmafx-runtime" `
  -FfmpegRuntimeDir "C:\path\to\FFmpeg8\bin"
```

若只需插件 DLL，可传 `-SkipInstaller`。`-ScorerDir` 必须包含 CPU 评分器和模型。发布版本由 `-Edition` 决定：`Standard`（默认）= CUDA（零拷贝 + 传统回退）+ Intel SYCL；`Full` = Standard + AMD HIP。未选中的后端目录会被排除出发布包。需要自定义后端集合时可显式传 `-RequiredBackends`（如 `-RequiredBackends @()` 只打 CPU 包）。选择 `hip` 时会校验 HIP 评分器及其运行库。

默认产物写入仓库的 `artifacts\`；验证或并行打包时可传 `-ArtifactsDir` 将全部归档/插件输出写到独立目录，避免覆盖已有产物。

CUDA 零拷贝 scorer 动态链接 FFmpeg 8 shared DLL（`avcodec-63.dll`、`avformat-63.dll`、`avutil-61.dll` 等）。`-FfmpegRuntimeDir` 会检查这些 FFmpeg DLL，并将该目录中匹配的 MinGW runtime 三件套（`libgcc_s_seh-1.dll`、`libstdc++-6.dll`、`libwinpthread-1.dll`）放入 CUDA scorer 目录；FFmpeg DLL 本身不会复制或分发，发布机仍由宿主提供匹配的 FFmpeg 目录。若省略该参数，构建会从 `-MingwRuntimeDir`（默认 `C:\msys64\mingw64\bin`）补齐 MinGW 运行库，并警告零拷贝可能回退。运行时如果零拷贝 scorer 因 DLL 缺失/版本不匹配而无法启动，插件会自动改用同包内的传统 CUDA scorer。NVIDIA / Intel 驱动仍由目标机提供。

打包时会在**输出 staging 目录**补齐 CPU、CUDA、HIP 所需的 MinGW runtime；不会改写 `ScorerDir` 输入。已有 staging 目录也可直接修复，例如：

```powershell
.\scripts\complete-native-runtime.ps1 `
  -RuntimeDir .\artifacts\release-build\full\runtime\VmafxBridge `
  -FfmpegRuntimeDir "C:\path\to\FFmpeg8\bin"
```

传 `-FfmpegRuntimeDir` 时会用 FFmpeg 目录里的 runtime 覆盖 CUDA scorer 旁的三件套，避免不匹配的 `libstdc++` 抢先被 Windows 加载；CPU/HIP 目录仍从 MinGW 工具链补缺。

Intel SYCL 运行库（`sycl9.dll`、Level Zero Unified Runtime、`tbb12.dll`、`umf.dll`、`ze_loader.dll`、Intel/Microsoft runtime 等）须与 `vmafx-score-sycl.exe` 放在 `ScorerDir\sycl`；归档前会逐项检查，不能只提供 EXE。SYCL GPU 设备枚举/评分仍需目标机安装兼容的 Intel 驱动。

从源码构建 SYCL scorer 时，`scripts\build-vendor-scorer.ps1 -Backend sycl` 还必须传 `-SyclRuntimeDir`（指向同一 oneAPI 版本的运行时 DLL 目录）；脚本会把 Intel DLL 和 VMAFx/Mingw 运行库收集到输出的 `sycl\` 子目录。不要仅把生成的 EXE 复制进最终 `ScorerDir`。

## 测试

```powershell
dotnet test .\src\tests\VmafxBridge.Tests\VmafxBridge.Tests.csproj -c Release
dotnet build .\src\plugin\VmafxBridge.vbproj -c Release `
  -p:LakeUIProject="C:\path\to\LakeUI\LakeUI.vbproj"
dotnet run --project .\src\tests\VmafxBridge.SmokeTests\VmafxBridge.SmokeTests.csproj -c Release -- `
  .\src\plugin\bin\Release\net11.0-windows10.0.17763.0\VmafxBridge.dll `
  .\src\plugin\bin\Release\net11.0-windows10.0.17763.0
```

MSTest 项目覆盖模型名称解析/排序、设备信息和模型路径解析。SmokeTests 会直接加载构建产物 DLL，验证默认/便携路径及并发初始化、设置和日志落点、日志轮转、ZIP 运行时临时文件清理、错误分类和 FFmpeg 查找优先级；测试目录在自身输出目录下按唯一名称创建，结束后清理，不覆盖用户设置。评分器 C++ 源码及 CUDA、HIP、SYCL 变体有独立的构建依赖，参见 [`../src/vmafx-score/README.md`](../src/vmafx-score/README.md)。提交发布前应在 CPU-only 环境验证 CPU 评测，并在有对应设备及驱动的机器上验证 GPU 后端。

Intel 硬解回归脚本 `scripts/test-intel-decode.ps1` 对比真实 FFmpeg 软件解码与 `qsv`、`d3d11va`、`auto` 的逐帧及汇总分数，并注入首帧失败、中途失败、截断帧、stderr 洪泛和挂起，确认失败后从头重跑软件路径或安全失败。需要传入可用的评分器、FFmpeg/ffprobe、同尺寸参考与失真视频、模型 JSON；测试产物保存在 `src/tests/VmafxScore.DecodeTests/.run`。例：

```powershell
.\scripts\test-intel-decode.ps1 `
  -Scorer C:\path\to\vmafx-score.exe `
  -Ffmpeg C:\path\to\ffmpeg.exe `
  -Ffprobe C:\path\to\ffprobe.exe `
  -Reference C:\path\to\reference.mp4 `
  -Distorted C:\path\to\distorted.mp4 `
  -Model C:\path\to\models\vmaf_v1.0.16.json
```

在没有 Intel 硬件或驱动的机器上，硬解候选可能回退至 `pipe`；脚本仍会检查实际报告路径和评分一致性。

## 产物

- `src\plugin\bin\Release\net11.0-windows10.0.17763.0\VmafxBridge.dll`
- `artifacts\plugin\VmafxBridge.3fui.dll`
- `artifacts\installer\VmafxBridge-Installer.exe`（没有 `-SkipInstaller` 时）
- `artifacts\VmafxBridge-runtime-standard.7z`（`-Edition Standard`，默认）
- `artifacts\VmafxBridge-runtime-full.7z`（`-Edition Full`）

## 代码签名

当前构建脚本不自动签名，也不应把私钥或 PFX 密码提交到仓库。正式发布应使用受信任的 Authenticode 证书，在完成构建与测试后对最终 DLL 和安装器签名；签名命令、时间戳和验证方式见 [`RELEASE.md`](RELEASE.md) 的“Authenticode 签名”一节。自签名证书仅适合隔离测试，不能消除其他用户的 SmartScreen 警告。
