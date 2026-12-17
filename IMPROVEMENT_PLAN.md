# VMAFx Bridge 全面改进方案

源自对 v0.2.6 发布版的综合可用性审查（2026-12-15）。本文件作为所有改进子任务的参考基线。

## 一、现状摘要

- 插件：VB.NET WinForms 类库（`net11.0-windows10.0.17763.0`），面向 FFmpegFreeUI 宿主，`Option Strict Off`，嵌入运行时（7z/zip）到 DLL。
- 评分器：C++ `vmafx-score.exe`，直接链接 libvmaf，支持 CPU/CUDA/SYCL/HIP 及 CUDA 零拷贝。
- 安装器：C# 单文件（非自包含），`asInvoker`，自删除，不写注册表。
- 构建：PowerShell `build.ps1` 编排 dotnet build/publish + 7z 运行时打包。

## 二、问题清单与优先级

### P0 — 必须修复（直接影响可用性/安全性）

| ID | 问题 | 文件 | 建议修复 | 验收标准 |
|----|------|------|----------|----------|
| P0-1 | 安装器 `asInvoker` 无法写入 Program Files；自删除依赖 PS/cmd 不可靠 | `src/installer/Program.cs` | 清单改为 `requireAdministrator`（或文档强制用户目录）；自删除改为延迟任务/移至 Temp 后静默删除，失败不影响安装结果 | 安装器可在 Program Files 运行；安装完成后安装器文件不残留或残留可接受；无注册表写入 |
| P0-2 | 大量空 `Catch` 吞异常，故障静默 | `ScorerRunner.vb`、`VmafxQualityForm.vb` | 关键 Catch 块至少写入结构化日志；用户可见错误提示友好化 | 所有主流程异常均有日志轨迹；用户界面不出现原始堆栈 |
| P0-3 | ffmpeg 路径依赖宿主反射 `FFmpegFreeUI.设置_v6`，脆弱 | `ScorerRunner.vb` FindHostFfmpeg | 增加多级回退：环境变量 VMAFX_FFMPEG > 运行时目录 ffmpeg.exe > 插件目录 ffmpeg.exe > PATH > 宿主反射 | 脱离宿主/测试宿主时仍能定位 ffmpeg；反射失败不致命 |
| P0-4 | 临时文件（vmafx_quality_*.log、stats、评分 JSON）清理不完善 | `VmafxQualityForm.vb` | 所有 `tempPath` 在 `Finally` 中 `Delete`；评分 JSON 使用 `using`/临时目录并自动清理 | 评测结束后 Temp 目录无残留 vmafx_quality_* 文件 |
| P0-5 | `vmafx-score.exe` 版本硬编码 `0.2.3`，与插件 `0.2.6` 不一致 | `main.cpp` | 版本号统一为 `0.2.6`，并通过 `--version` 输出；构建脚本注入版本 | `vmafx-score.exe --version` 输出 0.2.6；插件与评分器版本一致 |
| P0-6 | CUDA 零拷贝 DLL 依赖硬编码路径，缺少降级保护 | `ScorerRunner.vb`、`main.cpp` | 零拷贝不可用时自动降级传统 CUDA/CPU，并向用户提示 | 缺少 libvmafx-1.dll 时不崩溃，自动回退并提示 |

### P1 — 重要（稳定性/可维护性）

| ID | 问题 | 文件 | 建议修复 |
|----|------|------|----------|
| P1-1 | `Option Strict Off`，类型不安全 | `VmafxBridge.vbproj` + 全部 .vb | 逐文件迁移到 `Option Strict On`，修复隐式转换 |
| P1-2 | 缺乏结构化日志和日志轮转 | 全项目 | 引入简单文本结构化日志（时间戳+级别+模块），支持日志文件轮转（最大大小/天数） |
| P1-3 | 缺少单元测试/集成测试 | 无 | 新增测试项目：模型解析、ScorerRun 路径解析、VmafModelDisplayItem 排序、安装器参数解析 |
| P1-4 | 错误信息中英文混杂、技术术语直出 | UI 层 | 建立用户友好错误消息字典；关键错误保留英文技术细节在日志中 |

### P2 — 体验提升

| ID | 问题 | 建议修复 |
|----|------|----------|
| P2-1 | 缺少码签，SmartScreen 可能拦截 | 对安装器和插件 DLL 进行 Authenticode 码签；文档说明自签/正式签名流程 |
| P2-2 | 无便携/可移植模式 | 增加 `VmafxBridge-Portable` 模式：配置与运行时均放在插件目录旁，不写 LocalAppData |
| P2-3 | 高 DPI / 无障碍支持有限 | WPF/WinForms DPI 感知已部分处理，需补充 UIA 支持和键盘导航 |
| P2-4 | 文档不完整 | 补全 `BUILD.md`、`RELEASE.md`、`TROUBLESHOOTING.md` |

## 三、执行进度（2026-12-15）

### ✅ 第一轮（已完成，P0 代码修复 + P1-2 + P1-3）

| 序号 | 任务 | 文件 | 状态 |
|------|------|------|------|
| 1 | 安装器权限提升为 `requireAdministrator` | `src/installer/app.manifest` | ✅ 完成 |
| 2 | 安装器结构化日志 + 自删除退役机制 + `/nodel` | `src/installer/Program.cs` | ✅ 完成 |
| 3 | 空 `Catch` 补 `ScorerLog.Write` 日志（设置读写、主题反射、路径解析、运行时释放、进程 Kill） | `BridgeSettings.vb`、`ScorerRunner.vb` | ✅ 完成 |
| 4 | `ScorerLog` 模块新增：日志轮转（5MB/保留3个）、级别控制（VMAFX_LOG_LEVEL）、OutputDebugString | `ScorerRunner.vb` | ✅ 完成 |
| 5 | VMAF/非 VMAF 评分 `tempPath` 在 `Finally` 中记录删除失败日志 | `VmafxQualityForm.vb` | ✅ 完成 |
| 6 | ffmpeg 路径多级回退：环境变量 > 运行时目录 > 插件目录 > PATH > 宿主反射 > 退回 | `ScorerRunner.vb` FindFfmpeg | ✅ 完成 |
| 7 | CUDA 零拷贝 DLL 缺失时记详细日志并回退；UI 显示黄色降级提示 | `ScorerRunner.vb`、`VmafxQualityForm.vb` | ✅ 完成 |
| 8 | `vmafx-score.exe` 版本 `0.2.3` → `0.2.6` | `src/vmafx-score/main.cpp` | ✅ 完成 |
| 9 | VmafxQualityForm 关键流程添加结构化日志（评测开始/完成/错误、模型解析、后端检测） | `VmafxQualityForm.vb` | ✅ 完成 |
| 10 | 新增单元测试项目 `src/tests/VmafxBridge.Tests`，24 个用例全部通过 | `src/tests/VmafxBridge.Tests/*` | ✅ 完成 |

### ✅ 第二轮（P1 稳定性）

| 序号 | 任务 | 文件 | 状态 |
|------|------|------|------|
| 11 | `Option Strict On` 类型安全迁移 | `VmafxBridge.vbproj` + VB 源码 | ✅ 完成（项目级启用并修复编译错误） |
| 12 | 用户友好错误消息字典（P1-4） | `PluginErrorMessages.vb`、UI 层 | ✅ 完成（界面显示友好提示，技术细节写日志） |

### 🔄 第三轮（P2 体验；真实签名与无障碍验收尚未完成）

| 序号 | 任务 | 文件 | 状态 |
|------|------|------|------|
| 13 | 便携/可移植模式（设置、日志和内嵌运行时写入插件旁目录） | `BridgePaths`、`ScorerRunner.vb` | ✅ 完成 |
| 14 | Authenticode 流程文档；真实签名需发布证书 | `docs/RELEASE.md` | 🟡 命令与验证流程已补全，未签名（无证书） |
| 15 | 文档补全（BUILD.md、RELEASE.md、TROUBLESHOOTING.md） | `docs/`、`README.md` | ✅ 完成 |
| 16 | 高 DPI / UIA / 键盘导航（P2-3） | UI 层 | ⏳ 尚未完成整体验收，不计入本轮完成项 |

### 验收补强（2026-12-15）

- 插件与 `SmokeTests`：Release 编译 0 警告、0 错误；原有 MSTest 24/24 通过。
- 新增 `src/tests/VmafxBridge.SmokeTests`：直接加载真实插件 DLL；隔离进程验证默认/便携目录、并发初始化、设置/日志写入、日志轮转、ZIP 清理、错误归类、FFmpeg 优先级；有内嵌运行时时验证其释放路径。
- 修复审查发现的 GPU/模型/HDR 错误类别误判、VMAF 完成日志漏记、FFprobe 静默失败、整轮失败仍标为完成、签名未进入安装器资源等问题。
- 当前源码的 CPU 与普通 CUDA 评分器均编译通过，`--version` 为 `0.2.6`；本机 RTX 4060 样片评分均返回 `mean=61.260144`、4 帧，CPU/CUDA 结果一致。
- CUDA 零拷贝变体亦编译并真实评分成功：`zerocopy=true`、`backend=cuda`、`decode=cuda`，2 帧、`mean=62.591412`。它与管道路径的帧数不同，本次不以分数跨路径一致性作为验收结论；链接 CUDA 导入库有 `.drectve` 警告。
- 安装器单文件 publish 成功（仅本地临时产物；未执行安装、签名或发布）。
- 干净 Windows / Program Files 安装、实际签名、AMD/Intel 设备和完整 UI/DPI 验收仍是发布门槛；不以本次冒烟测试替代。

## 四、验收与发布

- 每轮修复后须通过本地编译（`dotnet build`）及评分器 C++ 编译。
- 发布前须在干净 Windows 环境（无 CUDA/仅 CPU）与有 CUDA 环境分别验证安装、评测、卸载残留。
- 完成后对比 `SHA256SUMS` 并重新发布 GitHub Release。

---
