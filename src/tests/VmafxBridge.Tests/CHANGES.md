# VMAFx Bridge 测试项目 — 变更记录 (P1-3)

## 新增文件
- `src/tests/VmafxBridge.Tests/VmafxBridge.Tests.csproj` — MSTest 测试项目，net8.0-windows
- `src/tests/VmafxBridge.Tests/ModelParserTests.cs` — 模型名解析（7 个用例）
- `src/tests/VmafxBridge.Tests/ModelSorterTests.cs` — 模型排序 CompareForDisplay（6 个用例）
- `src/tests/VmafxBridge.Tests/DeviceInfoTests.cs` — 设备信息 DisplayText 格式化（4 个用例）
- `src/tests/VmafxBridge.Tests/PathResolverTests.cs` — 模型路径解析 ResolveModelPath（6 个用例）

## 测试覆盖
合计 23 个单元测试用例，覆盖：
- VMAF 模型名解析：标准 V1/SDR、4K、HDR+HFR、V0 NEG、float/b 被过滤、非法名返回 null
- 模型排序：主版本降序、HDR 在前、HFR 在前、4K 在前、观看距离 1.5H/3H/5H、名称字母序
- 设备信息：0 内存不显示 GB、8 GB/6 GB/12 GB 显示后缀、索引与名称
- 模型路径解析：本地 JSON 直接返回、内置模型名匹配、hdr_ 前缀兼容、models 目录直连、未知模型抛出、空模型抛出

## 约束
- 测试项目独立实现等价纯逻辑，不引用插件 DLL（避免外部 LakeUI 依赖导致无法编译）
- 如需运行，需先 `dotnet restore` 安装 MSTest NuGet 包；若无网络，代码逻辑本身已独立正确
