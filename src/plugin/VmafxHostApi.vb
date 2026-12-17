Imports System.Diagnostics
Imports System.IO
Imports System.Text.Json
Imports System.Text.Json.Serialization

''' <summary>
''' 只提供给 3FUI 宿主的无 UI 评分接口。
''' 宿主通过 JSON 请求调用，页面和交互仍完全由 3FUI 自己负责。
''' </summary>
Public Module VmafxHostApi
    Private ReadOnly JsonOptions As New JsonSerializerOptions With {
        .PropertyNameCaseInsensitive = True,
        .PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        .DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    }

    Private Class HostRequest
        Public Property Operation As String = ""
        Public Property Reference As String = ""
        Public Property Distorted As String = ""
        Public Property Model As String = ""
        Public Property JsonPath As String = ""
        Public Property Ffmpeg As String = ""
        Public Property Ffprobe As String = ""
        Public Property Backend As String = ScorerRun.BackendCpu
        Public Property Device As Integer = 0
        Public Property StartSeconds As Double = 0
        Public Property DurationSeconds As Double = 0
        Public Property Subsample As Integer = 1
        Public Property Threads As Integer = 0
        Public Property ScaleWidth As Integer = 0
        Public Property ScaleHeight As Integer = 0
    End Class

    Public Function Handle(requestJson As String) As String
        Try
            Dim request = JsonSerializer.Deserialize(Of HostRequest)(If(requestJson, ""), JsonOptions)
            If request Is Nothing Then Throw New InvalidOperationException("VMAFx 宿主请求为空")

            Select Case If(request.Operation, "").Trim().ToLowerInvariant()
                Case "list-models"
                    Return 列出模型()
                Case "score"
                    Return 评分(request)
                Case Else
                    Throw New InvalidOperationException("未知的 VMAFx 宿主请求")
            End Select
        Catch ex As Exception
            ScorerLog.Write("WARN", "处理 3FUI VMAF 请求失败", ex, "VmafxHostApi")
            Return JsonSerializer.Serialize(New With {
                .ok = False,
                .error = ex.Message
            }, JsonOptions)
        End Try
    End Function

    Private Function 列出模型() As String
        Dim errorText = ""
        Dim models = ScorerRun.ListModels(errorText)
        Return JsonSerializer.Serialize(New With {
            .ok = models.Count > 0,
            .error = If(models.Count = 0, errorText, Nothing),
            .models = models.Select(Function(model) New With {
                .name = model.Name,
                .path = model.Path,
                .hdr = model.Hdr,
                .scoreMin = model.ScoreMin,
                .scoreMax = model.ScoreMax
            }).ToArray()
        }, JsonOptions)
    End Function

    Private Function 评分(request As HostRequest) As String
        If String.IsNullOrWhiteSpace(request.Reference) OrElse
           String.IsNullOrWhiteSpace(request.Distorted) Then
            Throw New InvalidOperationException("原视频和对比视频不能为空")
        End If
        If String.IsNullOrWhiteSpace(request.JsonPath) Then
            Throw New InvalidOperationException("VMAF 结果路径不能为空")
        End If

        Dim backend = ScorerBackendPolicy.NormalizeSelection(request.Backend)
        Dim scorerPath = ScorerRun.ScoringScorerPathFor(backend)
        If String.IsNullOrWhiteSpace(scorerPath) OrElse Not File.Exists(scorerPath) Then
            Throw New InvalidOperationException("未安装 " & ScorerRun.BackendDisplayName(backend) & " 评分器")
        End If

        Dim modelPath = ScorerRun.ResolveModelPath(request.Model)
        Dim ffmpeg = If(String.IsNullOrWhiteSpace(request.Ffmpeg), ScorerRun.FfmpegPath, request.Ffmpeg)
        Dim ffprobe = If(String.IsNullOrWhiteSpace(request.Ffprobe), ScorerRun.FfprobePath, request.Ffprobe)
        Dim args As New List(Of String) From {
            "score", "--ref", request.Reference, "--dist", request.Distorted,
            "--model", modelPath, "--json", request.JsonPath,
            "--ffmpeg", ffmpeg, "--ffprobe", ffprobe
        }

        Dim legacyDeviceSelection = ScorerRun.UsesLegacyDeviceSelection(backend)
        args.AddRange(ScorerBackendPolicy.BuildAccelerationArguments(backend, request.Device, False, legacyDeviceSelection))

        If request.StartSeconds > 0 Then
            args.Add("--trim-start")
            args.Add(request.StartSeconds.ToString("0.######", Globalization.CultureInfo.InvariantCulture))
        End If
        If request.DurationSeconds > 0 Then
            args.Add("--trim-duration")
            args.Add(request.DurationSeconds.ToString("0.######", Globalization.CultureInfo.InvariantCulture))
        End If
        If request.Subsample > 1 Then
            args.Add("--subsample")
            args.Add(request.Subsample.ToString(Globalization.CultureInfo.InvariantCulture))
        End If

        Dim threads = If(request.Threads > 0, request.Threads, Math.Max(1, Environment.ProcessorCount - 1))
        args.Add("--threads")
        args.Add(threads.ToString(Globalization.CultureInfo.InvariantCulture))
        If request.ScaleWidth > 0 AndAlso request.ScaleHeight > 0 Then
            args.Add("--scale")
            args.Add(request.ScaleWidth.ToString(Globalization.CultureInfo.InvariantCulture) & "x" &
                     request.ScaleHeight.ToString(Globalization.CultureInfo.InvariantCulture))
        End If

        Dim output = ""
        Dim errorOutput = ""
        Dim exitCode = 0
        Using process As New Process()
            process.StartInfo = New ProcessStartInfo(scorerPath) With {
                .UseShellExecute = False,
                .RedirectStandardOutput = True,
                .RedirectStandardError = True,
                .CreateNoWindow = True,
                .WorkingDirectory = Path.GetDirectoryName(scorerPath),
                .StandardOutputEncoding = Text.Encoding.UTF8,
                .StandardErrorEncoding = Text.Encoding.UTF8
            }
            ScorerRun.ConfigureScorerEnvironment(process.StartInfo, scorerPath)
            ScorerBackendPolicy.ConfigureDeviceEnvironment(process.StartInfo, backend, request.Device, legacyDeviceSelection)
            For Each argument In args
                process.StartInfo.ArgumentList.Add(argument)
            Next

            If Not process.Start() Then Throw New InvalidOperationException("无法启动 VMAFx 评分器")
            Dim stdoutTask = process.StandardOutput.ReadToEndAsync()
            Dim stderrTask = process.StandardError.ReadToEndAsync()
            If Not process.WaitForExit(120000) Then
                Try
                    process.Kill(True)
                Catch
                End Try
                Throw New TimeoutException("VMAFx 评分器超过 120 秒未返回")
            End If
            Task.WaitAll(stdoutTask, stderrTask)
            output = stdoutTask.Result
            errorOutput = stderrTask.Result
            exitCode = process.ExitCode
        End Using

        Return JsonSerializer.Serialize(New With {
            .ok = exitCode = 0,
            .exitCode = exitCode,
            .output = output & If(String.IsNullOrWhiteSpace(errorOutput), "", Environment.NewLine & errorOutput),
            .error = If(exitCode = 0, Nothing, If(String.IsNullOrWhiteSpace(errorOutput), output.Trim(), errorOutput.Trim()))
        }, JsonOptions)
    End Function
End Module
