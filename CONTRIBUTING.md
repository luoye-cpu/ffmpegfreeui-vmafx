# VMAFx Bridge 贡献说明

- 适配范围为 FFmpegFreeUI 6.6.10（commit `9f3aa3489866d1357f7009976dd37b748b99c160`）和 6.6.11（commit `5a9bdec39f01a467dbe801b75f043b744c1013c8`）；修改宿主接口相关代码前同时考虑旧版零参数方法与新版带可选参数的方法签名。
- 插件源码是 VB.NET，安装器是 C#；不要提交 `bin/`、`obj/`、`artifacts/`、`dist/`。
- 不要提交 `vmafx-score.exe`、运行库 DLL、ffmpeg 或测试媒体；二进制走 Release。
- 提交前至少运行：

```powershell
./build.ps1 -LakeUIProject "C:\path\to\LakeUI\LakeUI\LakeUI.vbproj" -SkipInstaller
```

- 涉及第三方代码或许可证时，同步更新 `THIRD-PARTY-NOTICES.md` 和 `LICENSES/`。
