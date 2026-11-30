# VMAFx Bridge 贡献说明

- 目标宿主是 FFmpegFreeUI 6.6.5；修改宿主接口相关代码前请先说明兼容范围。
- 插件源码是 VB.NET，安装器是 C#；不要提交 `bin/`、`obj/`、`artifacts/`、`dist/`。
- 不要提交 `vmafx-score.exe`、运行库 DLL、ffmpeg 或测试媒体；二进制走 Release。
- 提交前至少运行：

```powershell
./build.ps1 -LakeUIProject "C:\path\to\LakeUI\LakeUI\LakeUI.vbproj" -SkipInstaller
```

- 涉及第三方代码或许可证时，同步更新 `THIRD-PARTY-NOTICES.md` 和 `LICENSES/`。
