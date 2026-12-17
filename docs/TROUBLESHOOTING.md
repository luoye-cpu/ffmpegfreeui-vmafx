# 故障排查

## 日志位置

默认模式下，插件日志、评分器日志、设置和内嵌运行时位于：

```text
%LOCALAPPDATA%\VmafxBridge\
```

创建插件 DLL 旁的 `VmafxBridge-Portable\` 目录后，便携模式会把这些数据放在该目录，不使用 `%LOCALAPPDATA%`。主要日志为 `plugin.log` 和 `scorer.log`；可用环境变量 `VMAFX_LOG_LEVEL=DEBUG` 临时提高日志详细程度。日志可能包含本地文件路径，分享前请检查并脱敏。

界面提示会隐藏底层异常和进程堆栈，详细技术信息写入日志。便携模式下请检查插件旁的目录；默认模式下请检查上面的 LocalAppData 目录。

## 找不到 FFmpeg / FFprobe

插件依次尝试 `VMAFX_FFMPEG`、宿主当前选中的 FFmpeg、评分运行时目录、插件目录和 `PATH`。检查 `scorer.log` 中的 `FindFfmpeg` 记录。也可以设置 `VMAFX_FFMPEG` 为 `ffmpeg.exe` 的完整路径；`ffprobe.exe` 默认优先从同目录配对，也可用 `VMAFX_FFPROBE` 显式指定。

## VMAF 模型无法使用

刷新模型列表，确认评分运行时的 `models\` 下有 JSON 模型，并检查 `scorer.log` 中的模型路径与错误。HDR 模型需要 HDR 输入；本地模型须为评分器兼容的 JSON 文件。错误提示若要求 CPU/GPU 回退，请先切换到 CPU 确认模型和输入可用。

## GPU 后端不可用或回退

重新检测设备，确认系统驱动和相应运行库已安装，并在 `scorer.log` 查看后端检测详情。CUDA 零拷贝依赖缺失时会回退到普通 CUDA/CPU 路径；HIP/SYCL 也要求对应硬件、驱动和评分器变体。若只需完成评测，可先切换至 CPU。

## 输入媒体解码失败

确认两路文件可由当前 FFmpeg 解码，并使用相同媒体类型（静态图片只能与静态图片比较）。不同格式、色彩空间或损坏文件可能导致评分器拒绝输入；检查插件评测记录及 `plugin.log`，并用同一套 FFmpeg 单独验证文件。

## 设置没有保存，或便携模式启动失败

确认 `%LOCALAPPDATA%\VmafxBridge\` 或插件旁 `VmafxBridge-Portable\` 可写。便携模式目录必须在首次启动前创建；如果插件安装在受保护目录（例如 `Program Files`），Windows 可能禁止写入，请把 FFmpegFreeUI 安装到用户可写位置，或使用默认模式。

## 报告问题

请附上复现步骤、FFmpegFreeUI 版本、选用的指标/模型/后端，以及相关日志中已脱敏的错误片段。不要上传媒体文件、访问令牌、个人目录名或未脱敏的路径。
