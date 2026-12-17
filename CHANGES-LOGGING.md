# VMAFx Bridge 插件 — P1-2 结构化日志扩改动摘要

工作目录：C:\PLAN\VMAF\_wt_improvement_logging（仅修改本目录下 src/plugin 下的两个文件，并新增本说明）

## 1. src/plugin/ScorerRunner.vb

- 扩展 `ScorerLog`（`Friend Module ScorerLog`，写入 `LocalAppData\VmafxBridge\scorer.log`）：
  - 新增 `LogLevel` 枚举（DEBUG/INFO/WARN/ERROR）与 `VMAFX_LOG_LEVEL` 环境变量控制最低输出级别，默认 INFO（DEBUG 默认不输出）。
  - 新增日志轮转：日志文件超过 5MB 时，将当前日志重命名为 `.1`，历史文件依次后移（`.1`→`.2`、`.2`→`.3`），最多保留 3 个历史文件，超出部分删除；当前日志内容不丢弃，随后新建日志文件继续写入。
  - 新增可选调试输出：`VMAFX_LOG_DEBUG_OUTPUT=1/true/on` 时，每条日志同时通过 `OutputDebugString`（kernel32 P/Invoke）写入调试器。
  - `Write` 签名增加可选 `moduleName` 参数，统一输出格式 `yyyy-MM-dd HH:mm:ss.fff [LEVEL] Module :: message`，异常以 ` :: ` 追加；全部写入在 `LogLock` 同步锁下，保持线程安全。
  - 级别解析与开关解析提取为 `ParseLogLevel` / `ParseOnOff`，并以 `Friend Shared WriteCore` 对外供 `PluginLog` 复用（同一套环境变量控制）。
- 新增 `PluginLog`（`Friend Module PluginLog`，写入 `LocalAppData\VmafxBridge\plugin.log`，与 scorer.log 分离）：级别、轮转、调试输出均复用 ScorerLog 的核心逻辑。
- 补齐此前缺失的 `WriteScorerLog` 定义（17 处调用均因此无法编译）：改为委托 `ScorerLog.Write(..., "ScorerRunner")`，所有调用自动携带级别与模块名。
- 添加 `Imports System.Runtime.InteropServices`（用于 OutputDebugString P/Invoke）。

## 2. src/plugin/VmafxQualityForm.vb

- 新增私有帮助方法 `写插件日志(level, message, Optional ex)`（向 PluginLog 写入，模块名 `VmafxQualityForm`）和 `引用值(value)`（日志键值中含空格的路径自动加双引号，便于解析）。
- 添加 `Imports System.Diagnostics`（用于 Stopwatch 计时）。
- 关键节点结构化日志（全部键值对形式，带级别与模块名）：
  - 评测开始：`原视频=、文件=（对比文件列表）、指标=、模型=、后端=、设备=`，并启动总耗时计时器。
  - 每项指标完成：`file= metric=VMAF|PSNR|SSIM|XPSNR success= mean= elapsedMs= error=`（VMAF 前置校验失败与最终完成/失败均记录；汇总值在失败时记为 NA）。
  - 评测结束：`状态=完成|已取消|失败 耗时=ms`。
  - 模型解析失败：`model= error=`（WARN）。
  - 后端检测失败：`backend= error=`（ERROR，异常路径）；后端不可用：`backend= error=`（WARN，无设备路径）。
  - 临时文件清理失败：已有基线记录，统一补齐模块名 `ScorerRunner`。
- 所有 `ScorerLog.Write` 调用均已带级别和模块名。

## 验收说明

- 未修改 C:\PLAN\VMAF\ffmpegfreeui-vmafx-repo 主工作区外的任何文件；未删除或重命名现有文件，仅在现有文件基础上追加/修改代码。
- 保持 VB.NET、中文注释、4 空格缩进的现有代码风格。
- 因本机无 VB.NET 编译器且主分支缺 LakeUI 依赖，未执行完整编译；语法上仅使用已引入或已存在的命名空间成员。

## 后续更新（2026-12-15）

- 日志目录不再固定为 `LocalAppData\VmafxBridge`：新增 `BridgePaths.DataDirectory` 统一管理。默认仍为 `LocalAppData\VmafxBridge`；在插件 DLL 旁创建 `VmafxBridge-Portable` 目录后，`scorer.log`、`plugin.log` 及内嵌运行时改写入该目录。
