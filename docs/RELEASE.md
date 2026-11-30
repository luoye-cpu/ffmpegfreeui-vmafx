# 发布检查清单

公开发布前逐项确认；不要把发布二进制提交进 Git。

## 1. 版本和兼容性

- [ ] 插件版本独立于宿主版本，例如 `v0.1.0`，兼容性写 `FFmpegFreeUI 6.6.5`。
- [ ] README 写明 Windows x64、.NET 11、`Plugin\VmafxBridge.3fui.dll` 路径。
- [ ] 记录 LakeUI commit（本仓库使用 `6a1d806a1bcb5cfd99ace5b8450b42cf077b7823`）。
- [ ] 记录 VMAFx 和 VMAF 的精确 commit / tag。

## 2. 构建

```powershell
# 先用实际评分器目录生成运行时 zip
./build.ps1 -LakeUIProject "C:\path\to\LakeUI\LakeUI\LakeUI.vbproj" `
  -ScorerDir "C:\path\to\vmafx-runtime"

# 再生成插件和安装器
./build.ps1 -LakeUIProject "C:\path\to\LakeUI\LakeUI\LakeUI.vbproj"
```

确认：

- [ ] `artifacts/plugin/VmafxBridge.3fui.dll` 可加载；
- [ ] 安装器能写入 `Plugin\VmafxBridge.3fui.dll`；
- [ ] 旧 `Plugin\VmafxBridge` 目录改名逻辑正常；
- [ ] 安装器退出后原路径消失，且没有写 `HKCU\...\RunOnce`；
- [ ] 临时文件被占用时只剩隐藏 `.old`，可手动删除。

## 3. 实机验收

- [ ] 干净的 Windows 10/11 x64，未安装 VMAFx 开发环境。
- [ ] FFmpegFreeUI 6.6.5 正常启动并出现“VMAFx 评测”标签。
- [ ] SDR 30 帧评分与基准一致（记录参考/压缩片和 mean）。
- [ ] HDR 模型 + PQ 预设能出分；记录容器 transfer 标记。
- [ ] ffmpeg 路径由宿主设置提供，或放在插件/宿主目录；不依赖开发机路径。
- [ ] 无管理员权限运行安装器。

## 4. 发布资产

建议 Release 附件：

```text
VmafxBridge-Installer-<version>.exe
VmafxBridge-<version>-single.zip
VmafxBridge-<version>-full.zip
VmafxBridge-runtime-<version>.zip
SHA256SUMS.txt
THIRD-PARTY-NOTICES.md
LICENSES/（或打包进 single/full zip）
SOURCE.md
```

- [ ] `SHA256SUMS.txt` 覆盖全部附件。
- [ ] Release Notes 写明 VMAFx/VMAF/LakeUI commit 和源码地址。
- [ ] 如果发布 EUPL 二进制，附上对应源码获取方式。
- [ ] 安装器未签名时明确提示 SmartScreen，不声称“官方签名”。

## 5. Git

```powershell
git tag v0.1.0
git push origin main
git push origin v0.1.0
```

- [ ] `git status` 干净。
- [ ] 没有 `artifacts/`、`bin/`、`obj/`、`dist/`、exe/DLL 被提交。
- [ ] `LICENSES/` 和 `THIRD-PARTY-NOTICES.md` 与 Release 资产一致。
- [ ] GitHub Actions 构建通过。
