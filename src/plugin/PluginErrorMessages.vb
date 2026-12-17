Imports System
Imports System.IO

''' <summary>
''' 把外部进程和运行环境错误转换为简短中文提示；详细原文只写诊断日志。
''' </summary>
Friend Module PluginErrorMessages
    Public Function ToUserMessage(rawMessage As String, Optional context As String = "") As String
        Dim raw = If(rawMessage, "").Trim()
        Dim text = raw.ToLowerInvariant()

        If raw = "" Then Return "操作未能完成，请检查输入和运行环境。详细信息请查看插件日志。"

        If text.Contains("cancel") OrElse raw.Contains("已取消") Then Return "评测已取消。"
        If text.Contains("timeout") OrElse raw.Contains("超时") Then Return "处理时间过长，已停止本次操作。请缩短评测片段后重试。"

        If text.Contains("permission") OrElse text.Contains("access denied") OrElse
           text.Contains("unauthorizedaccess") OrElse raw.Contains("拒绝访问") Then
            Return "没有访问所需文件或目录的权限。请检查文件权限，并确认临时目录可写。"
        End If

        If text.Contains("model") OrElse text.Contains("模型") OrElse
           text.Contains("libvmaf") OrElse text.Contains("conversion_target") Then
            Return "所选 VMAF 模型无法使用。请刷新模型列表、更新评分运行库，或选择兼容的本地 JSON 模型。"
        End If

        If text.Contains("hdr") OrElse text.Contains("pq") OrElse text.Contains("hlg") OrElse
           text.Contains("色彩") OrElse text.Contains("colorimetry") Then
            Return "HDR 输入或颜色标记不兼容。请检查两路视频的 HDR/色彩信息，并选择匹配的 HDR 模型。"
        End If

        If context.Contains("Intel QSV/D3D11VA", StringComparison.OrdinalIgnoreCase) AndAlso
           (text.Contains("qsv") OrElse text.Contains("d3d11va") OrElse text.Contains("hwaccel") OrElse text.Contains("hardware device")) Then
            Return "Intel 硬件解码不可用，自动软件解码也未能完成。请检查 FFmpeg 的 QSV/D3D11VA 支持和媒体格式；VMAF 评分仍使用 CPU。"
        End If

        If text.Contains("cuda") OrElse text.Contains("gpu") OrElse text.Contains("hip") OrElse
           text.Contains("sycl") OrElse text.Contains("driver") OrElse text.Contains("device") OrElse
           text.Contains("显卡") OrElse text.Contains("驱动") Then
            Return "所选 GPU 后端或设备不可用。请重新检测显卡、更新驱动，或切换到 CPU 评分。"
        End If

        If text.Contains("invalid data") OrElse text.Contains("decode") OrElse
           text.Contains("corrupt") OrElse text.Contains("unsupported pixel") OrElse
           raw.Contains("损坏") OrElse raw.Contains("解码") Then
            Return "无法读取或解码输入媒体。请确认文件完整，并检查 FFmpeg 是否支持该格式。"
        End If

        If text.Contains("ffprobe") OrElse text.Contains("ffmpeg") OrElse
           text.Contains("no such file") OrElse text.Contains("cannot find the file") OrElse
           text.Contains("system cannot find") Then
            Return "无法启动 FFmpeg/FFprobe。请在 FFmpegFreeUI 中配置可用的 FFmpeg，或设置 VMAFX_FFMPEG。"
        End If

        ' 保留插件自己生成的、已面向用户的中文诊断；未知英文/系统错误不直接暴露。
        If raw.Contains("请") OrElse raw.Contains("无法读取") OrElse raw.Contains("不能进行") OrElse
           raw.Contains("未找到") OrElse raw.Contains("未安装") OrElse raw.Contains("不支持") Then
            Return raw
        End If

        Return "操作未能完成，请检查输入文件和运行环境。详细技术信息已写入插件日志。"
    End Function

    Public Function FromException(ex As Exception, Optional context As String = "") As String
        If ex Is Nothing Then Return ToUserMessage("", context)
        PluginLog.Write("ERROR", "用户操作异常 context=" & context & " detail=" & ex.Message, ex, "PluginErrorMessages")
        Return ToUserMessage(ex.Message, context)
    End Function
End Module
