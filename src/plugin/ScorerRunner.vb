Imports System.Diagnostics
Imports System.Globalization
Imports System.IO
Imports System.IO.Compression
Imports System.Text
Imports System.Text.Json
Imports System.Text.RegularExpressions
Imports System.Threading.Tasks

Public Class ModelInfo
    Public Property Name As String
    Public Property Family As String
    Public Property Path As String
    Public Property Hdr As Boolean
    Public Property ScoreMin As Double
    Public Property ScoreMax As Double

    Public ReadOnly Property MajorVersion As Integer
        Get
            Dim match = Regex.Match(If(Name, ""), "(?:^|_)v(?<major>\d+)\.",
                                    RegexOptions.IgnoreCase Or RegexOptions.CultureInvariant)
            Dim value As Integer
            If match.Success AndAlso Integer.TryParse(match.Groups("major").Value, value) Then Return value
            Return -1
        End Get
    End Property

    Public ReadOnly Property ParsedVersion As Version
        Get
            Dim match = Regex.Match(If(Name, ""), "(?:^|_)v(?<version>\d+\.\d+\.\d+)",
                                    RegexOptions.IgnoreCase Or RegexOptions.CultureInvariant)
            Dim value As Version = Nothing
            If match.Success AndAlso Version.TryParse(match.Groups("version").Value, value) Then Return value
            Return New Version(0, 0, 0)
        End Get
    End Property

    Public ReadOnly Property Is4K As Boolean
        Get
            Dim modelName = If(Name, "")
            Return modelName.Contains("_4k_", StringComparison.OrdinalIgnoreCase) OrElse
                   modelName.Contains("_2160", StringComparison.OrdinalIgnoreCase)
        End Get
    End Property

    Public ReadOnly Property IsHfr As Boolean
        Get
            Return If(Name, "").Contains("_hfr_", StringComparison.OrdinalIgnoreCase)
        End Get
    End Property

    Public ReadOnly Property ViewingDistanceLabel As String
        Get
            Dim match = Regex.Match(If(Name, ""), "(?:^|_)(?<whole>\d+)d(?<fraction>\d+)h(?:_|$)",
                                    RegexOptions.IgnoreCase Or RegexOptions.CultureInvariant)
            If Not match.Success Then Return ""
            Dim whole = match.Groups("whole").Value
            Dim fraction = match.Groups("fraction").Value.TrimEnd("0"c)
            Return If(fraction = "", whole & "H", whole & "." & fraction & "H")
        End Get
    End Property

    Public Shared Function CompareForDisplay(left As ModelInfo, right As ModelInfo) As Integer
        Dim compare = right.MajorVersion.CompareTo(left.MajorVersion)
        If compare <> 0 Then Return compare

        compare = left.Hdr.CompareTo(right.Hdr)
        If compare <> 0 Then Return compare

        compare = left.IsHfr.CompareTo(right.IsHfr)
        If compare <> 0 Then Return compare

        compare = left.Is4K.CompareTo(right.Is4K)
        If compare <> 0 Then Return compare

        compare = StringComparer.OrdinalIgnoreCase.Compare(left.ViewingDistanceLabel, right.ViewingDistanceLabel)
        If compare <> 0 Then Return compare

        Return StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name)
    End Function

    Public ReadOnly Property DisplayName As String
        Get
            Dim familyText As String
            If Hdr Then
                familyText = "HDR-VMAF v1.1.8"
            Else
                familyText = "VMAF v1.0.16"
            End If

            Dim resText As String = If(Name.Contains("2160"), "4K ", "1080p ")
            Dim distText As String
            If Name.Contains("1d5h") Then
                distText = "1.5H"
            ElseIf Name.Contains("5d0h") Then
                distText = "5H"
            Else
                distText = "3H"
            End If
            Dim hfrText As String = If(Name.Contains("_hfr"), " · HFR", "")
            Return familyText & " · " & resText & distText & hfrText
        End Get
    End Property

    Public Overrides Function ToString() As String
        Return DisplayName
    End Function
End Class

Public Class ProbeInfo
    Public Property Width As Integer
    Public Property Height As Integer
    Public Property Fps As Double
    Public Property PixFmt As String
    Public Property BitDepth As Integer
    Public Property ColorRange As String
    Public Property ColorPrimaries As String
    Public Property ColorTransfer As String
    Public Property ColorSpace As String
    Public Property NbFrames As Long

    Public ReadOnly Property IsHdr As Boolean
        Get
            Dim trc = If(ColorTransfer, "").ToLowerInvariant()
            Return trc = "smpte2084" OrElse trc = "pq" OrElse trc = "arib-std-b67" OrElse trc = "hlg"
        End Get
    End Property

    Public ReadOnly Property IsHlg As Boolean
        Get
            Dim trc = If(ColorTransfer, "").ToLowerInvariant()
            Return trc = "arib-std-b67" OrElse trc = "hlg"
        End Get
    End Property

    Public ReadOnly Property Summary As String
        Get
            Return String.Format(CultureInfo.InvariantCulture,
                "{0}×{1}  {2:0.###} fps  {3}  {4}-bit  {5}/{6}/{7}/{8}",
                Width, Height, Fps, PixFmt, BitDepth,
                If(String.IsNullOrEmpty(ColorRange), "?", ColorRange),
                If(String.IsNullOrEmpty(ColorPrimaries), "?", ColorPrimaries),
                If(String.IsNullOrEmpty(ColorTransfer), "?", ColorTransfer),
                If(String.IsNullOrEmpty(ColorSpace), "?", ColorSpace))
        End Get
    End Property
End Class

Public Class FrameScore
    Public Property Frame As Integer
    Public Property Vmaf As Double
End Class

Public Class VmafxResult
    Public Property Mean As Double
    Public Property Min As Double
    Public Property Max As Double
    Public Property HarmonicMean As Double
    Public Property MetadataScore As Double = Double.NaN
    Public Property FrameCount As Integer
    Public Property Frames As New List(Of FrameScore)
End Class

Public Class ScoreProgressEventArgs
    Inherits EventArgs
    Public Property Frame As Integer
    Public Property Fps As Double
End Class

Public Class ScoreCompletedEventArgs
    Inherits EventArgs
    Public Property ExitCode As Integer
    Public Property ResultLine As String
    Public Property JsonPath As String
    Public Property StdErr As String
    Public Property Cancelled As Boolean
End Class

Public Class GpuDeviceInfo
    Public Property Index As Integer
    Public Property Name As String
    Public Property MemoryBytes As Long
    Public Property Runtime As String

    Public ReadOnly Property DisplayText As String
        Get
            Dim memoryText = ""
            If MemoryBytes > 0 Then
                memoryText = " · " & Math.Round(MemoryBytes / 1024.0 / 1024.0 / 1024.0, 1).ToString("0.0", CultureInfo.InvariantCulture) & " GB"
            End If
            Return $"显卡 {Index} · {Name}{memoryText}"
        End Get
    End Property
End Class

Public Class ScorerModelInfo
    Public Property Name As String
    Public Property Family As String
    Public Property Path As String
    Public Property Hdr As Boolean
    Public Property ScoreMin As Double
    Public Property ScoreMax As Double
End Class

''' <summary>
''' 封装 vmafx-score.exe 的进程生命周期、JSONL 进度与结果解析。
''' </summary>
Public Class ScorerRun
    Implements IDisposable

    Public Event ProgressChanged As EventHandler(Of ScoreProgressEventArgs)
    Public Event LogLine As EventHandler(Of String)
    Public Event Completed As EventHandler(Of ScoreCompletedEventArgs)

    Private _process As Process
    Private _jsonPath As String
    Private _resultLine As String
    Private _stderr As New StringBuilder()
    Private _cancelled As Boolean
    Private _completedRaised As Boolean
    Private Shared ReadOnly _assetRootLock As New Object()
    Private Shared _assetRoot As String

    Public Shared ReadOnly Property AssetRoot As String
        Get
            If _assetRoot IsNot Nothing Then Return _assetRoot
            SyncLock _assetRootLock
                If _assetRoot Is Nothing Then _assetRoot = FindAssetRoot()
                Return _assetRoot
            End SyncLock
        End Get
    End Property

    Public Shared ReadOnly Property ScorerPath As String
        Get
            Return Path.Combine(AssetRoot, "vmafx-score.exe")
        End Get
    End Property

    Public Const BackendAuto As String = "auto"
    Public Const BackendCpu As String = "cpu"
    Public Const BackendCuda As String = "cuda"
    Public Const BackendSycl As String = "sycl"
    Public Const BackendHip As String = "hip"

    Public Shared ReadOnly Property ZeroCopyScorerPath As String
        Get
            Return Path.Combine(AssetRoot, "cuda", "vmafx-score-cuda-zc.exe")
        End Get
    End Property

    Public Shared ReadOnly Property LegacyCudaScorerPath As String
        Get
            Return Path.Combine(AssetRoot, "cuda", "vmafx-score-cuda.exe")
        End Get
    End Property

    Public Shared ReadOnly Property SyclScorerPath As String
        Get
            Return Path.Combine(AssetRoot, "sycl", "vmafx-score-sycl.exe")
        End Get
    End Property

    Public Shared ReadOnly Property SyclLsPath As String
        Get
            Return Path.Combine(AssetRoot, "sycl", "sycl-ls.exe")
        End Get
    End Property

    Public Shared ReadOnly Property HipScorerPath As String
        Get
            Return Path.Combine(AssetRoot, "hip", "vmafx-score-hip.exe")
        End Get
    End Property

    Public Shared ReadOnly Property CudaScorerPath As String
        Get
            If ZeroCopyScorerReady() Then Return ZeroCopyScorerPath
            Return LegacyCudaScorerPath
        End Get
    End Property

    Public Shared ReadOnly Property CudaScorerAvailable As Boolean
        Get
            Try
                Dim p = CudaScorerPath
                Dim dll = Path.Combine(Path.GetDirectoryName(p), "libvmafx-1.dll")
                Dim zimg = Path.Combine(Path.GetDirectoryName(p), "libzimg-2.dll")
                Return File.Exists(p) AndAlso File.Exists(dll) AndAlso File.Exists(zimg)
            Catch
                Return False
            End Try
        End Get
    End Property

    Public Shared ReadOnly Property SyclScorerAvailable As Boolean
        Get
            Return BackendFilesAvailable(SyclScorerPath)
        End Get
    End Property

    Public Shared ReadOnly Property HipScorerAvailable As Boolean
        Get
            Return BackendFilesAvailable(HipScorerPath)
        End Get
    End Property

    Private Shared Function BackendFilesAvailable(scorerPath As String) As Boolean
        Try
            ' SYCL/HIP builds may be statically linked to their vendor libvmafx;
            ' the only mandatory artifact is the scorer itself. The gpu-info
            ' probe below is authoritative for driver/device availability.
            Return File.Exists(scorerPath)
        Catch
            Return False
        End Try
    End Function

    Public Shared Function BackendScorerAvailable(backend As String) As Boolean
        Select Case If(backend, "").Trim().ToLowerInvariant()
            Case BackendCuda
                Return CudaScorerAvailable
            Case BackendSycl
                Return SyclScorerAvailable
            Case BackendHip
                Return HipScorerAvailable
            Case BackendCpu, BackendAuto
                Return True
            Case Else
                Return False
        End Select
    End Function

    Public Shared ReadOnly Property ZeroCopyScorerAvailable As Boolean
        Get
            Try
                Dim folder = Path.GetDirectoryName(ZeroCopyScorerPath)
                Return File.Exists(ZeroCopyScorerPath) AndAlso
                       File.Exists(Path.Combine(folder, "libvmafx-1.dll")) AndAlso
                       File.Exists(Path.Combine(folder, "libzimg-2.dll"))
            Catch
                Return False
            End Try
        End Get
    End Property

    Private Shared Function ZeroCopyScorerReady() As Boolean
        ' The scorer itself is the only reliable gate here.  The FFmpeg DLL
        ' folder may be resolved through the host, a PATH entry, or a custom
        ' VMAFX_FFMPEG path, so checking avcodec-63.dll here used to disable
        ' zero-copy even when the runtime could load it.  The cuda-info probe
        ' in CheckBackend() is authoritative: if the DLLs are missing the
        ' probe fails and the normal CUDA/CPU fallback takes over.
        Return ZeroCopyScorerAvailable
    End Function

    Public Shared Function ScorerPathFor(backend As String) As String
        Select Case If(backend, "").Trim().ToLowerInvariant()
            Case BackendCuda
                Return CudaScorerPath
            Case BackendSycl
                Return SyclScorerPath
            Case BackendHip
                Return HipScorerPath
            Case BackendCpu
                Return ScorerPath
            Case BackendAuto
                If CudaScorerAvailable Then Return CudaScorerPath
                If SyclScorerAvailable Then Return SyclScorerPath
                If HipScorerAvailable Then Return HipScorerPath
                Return ScorerPath
            Case Else
                Return ScorerPath
        End Select
    End Function

    ''' <summary>
    ''' 实际执行 VMAF 评分时优先使用零拷贝 CUDA 评分器；它同时支持 HDR/SDR，
    ''' 不支持的输入会在进程内回退 pipe。传统 CUDA 构建只在零拷贝不可用时兜底。
    ''' </summary>
    Public Shared Function ScoringScorerPathFor(backend As String) As String
        If String.Equals(If(backend, "").Trim(), BackendCuda, StringComparison.OrdinalIgnoreCase) Then
            If ZeroCopyScorerReady() Then Return ZeroCopyScorerPath
            If File.Exists(LegacyCudaScorerPath) Then Return LegacyCudaScorerPath
        End If
        Return ScorerPathFor(backend)
    End Function

    Public Shared Function DeviceProbeScorerPath(backend As String) As String
        If String.Equals(If(backend, "").Trim(), BackendCuda, StringComparison.OrdinalIgnoreCase) Then
            If ZeroCopyScorerReady() Then Return ZeroCopyScorerPath
            If File.Exists(LegacyCudaScorerPath) Then Return LegacyCudaScorerPath
        End If
        Return ScorerPathFor(backend)
    End Function

    Public Shared Function BackendDisplayName(backend As String) As String
        Select Case If(backend, "").Trim().ToLowerInvariant()
            Case BackendCuda
                Return "N卡（NVIDIA CUDA）"
            Case BackendHip
                Return "A卡（AMD HIP）"
            Case BackendSycl
                Return "I卡（Intel SYCL）"
            Case BackendCpu, BackendAuto, ""
                Return "无（CPU）"
            Case Else
                Return backend
        End Select
    End Function

    Public Shared Function ListDevices(backend As String, ByRef errorText As String) As List(Of GpuDeviceInfo)
        errorText = ""
        Dim kind = If(backend, "").Trim().ToLowerInvariant()
        Dim result As New List(Of GpuDeviceInfo)()
        If kind = BackendCpu OrElse kind = BackendAuto OrElse kind = "" Then
            result.Add(New GpuDeviceInfo With {.Index = 0, .Name = "CPU"})
            Return result
        End If
        If Not BackendScorerAvailable(kind) Then
            errorText = "未安装 " & BackendDisplayName(kind) & " 评分器"
            Return result
        End If
        Try
            Dim scorer = DeviceProbeScorerPath(kind)
            Dim stderrText As String = ""
            Dim json = RunCaptureAt(scorer, {"--list-devices"}, stderrText)
            If String.IsNullOrWhiteSpace(json) Then
                errorText = "评分器未返回设备列表；stderr=" & stderrText
                Return result
            End If
            Using doc = JsonDocument.Parse(json.Trim())
                Dim root = doc.RootElement
                Dim devices As JsonElement
                If root.TryGetProperty("devices", devices) AndAlso devices.ValueKind = JsonValueKind.Array Then
                    For Each item In devices.EnumerateArray()
                        Dim info As New GpuDeviceInfo()
                        Dim value As JsonElement
                        If item.TryGetProperty("index", value) AndAlso value.ValueKind = JsonValueKind.Number Then
                            info.Index = value.GetInt32()
                        End If
                        info.Name = GetString(item, "name")
                        info.Runtime = GetString(item, "runtime")
                        If item.TryGetProperty("memory", value) AndAlso value.ValueKind = JsonValueKind.Number Then
                            info.MemoryBytes = value.GetInt64()
                        End If
                        If String.IsNullOrWhiteSpace(info.Name) Then info.Name = "设备 " & info.Index.ToString(CultureInfo.InvariantCulture)
                        result.Add(info)
                    Next
                End If
                Dim err As JsonElement
                If root.TryGetProperty("error", err) AndAlso err.ValueKind = JsonValueKind.String Then
                    errorText = err.GetString()
                End If
            End Using
            result.Sort(Function(a, b) a.Index.CompareTo(b.Index))
            If result.Count = 0 AndAlso kind = BackendSycl AndAlso File.Exists(SyclLsPath) Then
                Dim fallback = ListSyclDevicesViaTool()
                If fallback.Count > 0 Then
                    result = fallback
                    errorText = ""
                End If
            End If
            If result.Count = 0 AndAlso String.IsNullOrWhiteSpace(errorText) Then
                errorText = BackendDisplayName(kind) & " 未检测到可用设备"
            End If
        Catch ex As Exception
            errorText = ex.Message
        End Try
        Return result
    End Function

    ''' <summary>
    ''' SYCL 评分器没有内置设备枚举时，用同目录的 sycl-ls 读取 Level Zero 设备。
    ''' </summary>
    Private Shared Function ListSyclDevicesViaTool() As List(Of GpuDeviceInfo)
        Dim result As New List(Of GpuDeviceInfo)()
        Try
            Dim psi As New ProcessStartInfo(SyclLsPath) With {
                .UseShellExecute = False,
                .RedirectStandardOutput = True,
                .RedirectStandardError = True,
                .CreateNoWindow = True,
                .StandardOutputEncoding = Text.Encoding.UTF8,
                .StandardErrorEncoding = Text.Encoding.UTF8
            }
            psi.ArgumentList.Add("--verbose")
            ConfigureScorerEnvironment(psi, SyclScorerPath)
            Using process As Process = Process.Start(psi)
                Dim stdout = process.StandardOutput.ReadToEnd()
                process.WaitForExit(15000)
                For Each line In stdout.Split({vbCrLf, vbLf}, StringSplitOptions.RemoveEmptyEntries)
                    Dim match = Regex.Match(line, "^\[level_zero:gpu\]\[level_zero:(?<index>\d+)\]\s*(?<name>.+)$")
                    If Not match.Success Then Continue For
                    Dim index As Integer
                    If Not Integer.TryParse(match.Groups("index").Value, index) Then Continue For
                    If result.Any(Function(d) d.Index = index) Then Continue For
                    result.Add(New GpuDeviceInfo With {
                        .Index = index,
                        .Name = match.Groups("name").Value.Trim(),
                        .Runtime = "level_zero"
                    })
                Next
            End Using
        Catch
        End Try
        result.Sort(Function(a, b) a.Index.CompareTo(b.Index))
        Return result
    End Function

    Public Shared Function ListModels(ByRef errorText As String) As List(Of ScorerModelInfo)
        errorText = ""
        Dim result As New List(Of ScorerModelInfo)()
        Try
            If Not Directory.Exists(ModelsDir) Then
                errorText = "VMAFx 运行时缺少 models 目录：" & ModelsDir
                Return result
            End If
            Dim stderrText As String = ""
            Dim json = RunCaptureAt(ScorerPath, {"--list-models", "--model-dir", ModelsDir}, stderrText)
            If String.IsNullOrWhiteSpace(json) Then
                errorText = "评分器未返回模型列表；stderr=" & stderrText
                Return result
            End If
            Using doc = JsonDocument.Parse(json.Trim())
                If doc.RootElement.ValueKind <> JsonValueKind.Array Then
                    errorText = "模型列表格式无效"
                    Return result
                End If
                For Each item In doc.RootElement.EnumerateArray()
                    Dim model As New ScorerModelInfo()
                    model.Name = GetString(item, "name")
                    model.Family = GetString(item, "family")
                    model.Path = GetString(item, "path")
                    Dim value As JsonElement
                    If item.TryGetProperty("hdr", value) AndAlso (value.ValueKind = JsonValueKind.True OrElse value.ValueKind = JsonValueKind.False) Then
                        model.Hdr = value.GetBoolean()
                    End If
                    If item.TryGetProperty("scoreMin", value) AndAlso value.ValueKind = JsonValueKind.Number Then
                        model.ScoreMin = value.GetDouble()
                    End If
                    If item.TryGetProperty("scoreMax", value) AndAlso value.ValueKind = JsonValueKind.Number Then
                        model.ScoreMax = value.GetDouble()
                    End If
                    If Not String.IsNullOrWhiteSpace(model.Name) AndAlso Not String.IsNullOrWhiteSpace(model.Path) Then
                        result.Add(model)
                    End If
                Next
            End Using
            result.Sort(Function(a, b) StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name))
        Catch ex As Exception
            errorText = ex.Message
        End Try
        Return result
    End Function

    ''' <summary>
    ''' 把 3FUI 模型下拉框中的模型名解析为 VMAFx 运行时中的 JSON 文件。
    ''' 本地模型直接使用原路径；内置模型按文件名在 models 目录中逐项匹配。
    ''' </summary>
    Public Shared Function ResolveModelPath(modelValue As String) As String
        Dim value = If(modelValue, "").Trim()
        If value = "" Then Throw New InvalidOperationException("未选择 VMAF 模型")
        If value.EndsWith(".json", StringComparison.OrdinalIgnoreCase) AndAlso File.Exists(value) Then
            Return Path.GetFullPath(value)
        End If
        If File.Exists(value) Then Return Path.GetFullPath(value)

        Dim err As String = ""
        Dim models = ListModels(err)
        Dim match = models.FirstOrDefault(Function(m) String.Equals(m.Name, value, StringComparison.OrdinalIgnoreCase))
        If match IsNot Nothing AndAlso File.Exists(match.Path) Then Return match.Path

        ' 兼容带 hdr_ 前缀的目录名差异。
        Dim shortName = If(value.StartsWith("hdr_", StringComparison.OrdinalIgnoreCase), value.Substring(4), value)
        match = models.FirstOrDefault(Function(m) String.Equals(m.Name, shortName, StringComparison.OrdinalIgnoreCase))
        If match IsNot Nothing AndAlso File.Exists(match.Path) Then Return match.Path

        Dim direct = Path.Combine(ModelsDir, value & ".json")
        If File.Exists(direct) Then Return direct
        Throw New InvalidOperationException($"VMAFx 运行时缺少模型 {value}；请刷新模型列表或浏览本地 JSON 模型。{If(err = "", "", " (" & err & ")")}")
    End Function

    Public Shared ReadOnly Property ModelsDir As String
        Get
            Return Path.Combine(AssetRoot, "models")
        End Get
    End Property

    Public Shared ReadOnly Property FfmpegPath As String
        Get
            Return FindFfmpeg()
        End Get
    End Property

    Public Shared ReadOnly Property FfprobePath As String
        Get
            Dim ff = FfmpegPath
            If Not String.IsNullOrEmpty(ff) Then
                Dim folder = Path.GetDirectoryName(ff)
                If Not String.IsNullOrEmpty(folder) Then
                    Dim probe = Path.Combine(folder, "ffprobe.exe")
                    If File.Exists(probe) Then Return probe
                End If
            End If
            Dim env = Environment.GetEnvironmentVariable("VMAFX_FFPROBE")
            If Not String.IsNullOrEmpty(env) AndAlso File.Exists(env) Then Return env
            Return "ffprobe.exe"
        End Get
    End Property

    Public ReadOnly Property IsRunning As Boolean
        Get
            Try
                Return _process IsNot Nothing AndAlso Not _process.HasExited
            Catch
                Return False
            End Try
        End Get
    End Property

    Private Shared Function FindAssetRoot() As String
        Dim candidates As New List(Of String)
        Dim baseDir = AppContext.BaseDirectory
        candidates.Add(Path.Combine(baseDir, "Plugin", "VmafxBridge"))
        candidates.Add(Path.Combine(baseDir, "VmafxBridge"))
        Try
            Dim asmDir = Path.GetDirectoryName(GetType(ScorerRun).Assembly.Location)
            If Not String.IsNullOrEmpty(asmDir) Then
                candidates.Add(Path.Combine(asmDir, "VmafxBridge"))
                candidates.Add(asmDir)
            End If
        Catch
        End Try
        For Each folder In candidates
            Try
                If File.Exists(Path.Combine(folder, "vmafx-score.exe")) Then Return folder
            Catch
            End Try
        Next

        ' 单文件分发：评分器、原生库和模型都嵌在插件 DLL 里，首次运行释放到 LocalAppData。
        Dim embedded = ExtractEmbeddedRuntime()
        If embedded <> "" Then Return embedded

        For Each folder In candidates
            Try
                If Directory.Exists(folder) Then Return folder
            Catch
            End Try
        Next
        Return candidates(0)
    End Function

    Private Shared Function ExtractEmbeddedRuntime() As String
        Dim asm = GetType(ScorerRun).Assembly

        ' 7z 极限压缩运行时：优先走 7zr，体积比 deflate 小一半以上。
        Using archiveStream = asm.GetManifestResourceStream("VmafxBridge.Runtime.7z")
            If archiveStream IsNot Nothing Then
                Using archiveMemory As New MemoryStream()
                    archiveStream.CopyTo(archiveMemory)
                    Return ExtractEmbeddedRuntime7z(asm, archiveMemory.ToArray())
                End Using
            End If
        End Using

        Const resourceName As String = "VmafxBridge.Runtime.zip"
        Using stream = asm.GetManifestResourceStream(resourceName)
            If stream Is Nothing Then Return ""

            Dim buildId = asm.ManifestModule.ModuleVersionId.ToString("N")
            Using memory As New MemoryStream()
                stream.CopyTo(memory)
                Dim bases As New List(Of String) From {
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VmafxBridge"),
                    Path.Combine(Path.GetTempPath(), "VmafxBridge")
                }
                Try
                    bases.Add(Path.Combine(AppContext.BaseDirectory, "VmafxBridge-runtime"))
                Catch
                End Try
                Try
                    Dim asmDir = Path.GetDirectoryName(asm.Location)
                    If Not String.IsNullOrEmpty(asmDir) Then
                        bases.Add(Path.Combine(asmDir, "VmafxBridge-runtime"))
                    End If
                Catch
                End Try

                For Each baseDir In bases
                    Dim extracted = TryExtractRuntime(memory, baseDir, buildId)
                    If extracted <> "" Then Return extracted
                Next
            End Using
        End Using
        Return ""
    End Function

    Private Shared Function ExtractEmbeddedRuntime7z(asm As Reflection.Assembly, archiveBytes As Byte()) As String
        Dim toolBytes As Byte()
        Using toolStream = asm.GetManifestResourceStream("VmafxBridge.7zr.exe")
            If toolStream Is Nothing Then Return ""
            Using toolMemory As New MemoryStream()
                toolStream.CopyTo(toolMemory)
                toolBytes = toolMemory.ToArray()
            End Using
        End Using

        Dim buildId = asm.ManifestModule.ModuleVersionId.ToString("N")
        Dim bases As New List(Of String) From {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VmafxBridge"),
            Path.Combine(Path.GetTempPath(), "VmafxBridge")
        }
        Try
            bases.Add(Path.Combine(AppContext.BaseDirectory, "VmafxBridge-runtime"))
        Catch
        End Try
        Try
            Dim asmDir = Path.GetDirectoryName(asm.Location)
            If Not String.IsNullOrEmpty(asmDir) Then
                bases.Add(Path.Combine(asmDir, "VmafxBridge-runtime"))
            End If
        Catch
        End Try

        For Each baseDir In bases
            Dim extracted = TryExtractRuntime7z(archiveBytes, toolBytes, baseDir, buildId)
            If extracted <> "" Then Return extracted
        Next
        Return ""
    End Function

    Private Shared Function TryExtractRuntime7z(archiveBytes As Byte(), toolBytes As Byte(),
                                                baseDir As String, buildId As String) As String
        Dim root = Path.Combine(baseDir, "runtime-" & buildId)
        Dim scorer = Path.Combine(root, "vmafx-score.exe")
        If File.Exists(scorer) Then Return root

        Dim temp = Path.Combine(baseDir, "extract-" & Guid.NewGuid().ToString("N"))
        Dim suffix = Guid.NewGuid().ToString("N")
        Dim toolPath = Path.Combine(baseDir, "7zr-" & suffix & ".exe")
        Dim archivePath = Path.Combine(baseDir, "runtime-" & buildId & "-" & suffix & ".7z")
        Try
            Directory.CreateDirectory(baseDir)
            Directory.CreateDirectory(temp)
            File.WriteAllBytes(toolPath, toolBytes)
            File.WriteAllBytes(archivePath, archiveBytes)

            Dim psi As New ProcessStartInfo(toolPath)
            psi.UseShellExecute = False
            psi.CreateNoWindow = True
            psi.WorkingDirectory = baseDir
            psi.ArgumentList.Add("x")
            psi.ArgumentList.Add(archivePath)
            psi.ArgumentList.Add("-o" & temp)
            psi.ArgumentList.Add("-y")
            psi.ArgumentList.Add("-mmt=1")
            psi.ArgumentList.Add("-bso0")
            psi.ArgumentList.Add("-bsp0")

            Dim process As Process = Process.Start(psi)
            If process Is Nothing Then Return ""
            Using process
                If Not process.WaitForExit(120000) Then
                    Try
                        process.Kill()
                    Catch
                    End Try
                    Try
                        process.WaitForExit(5000)
                    Catch
                    End Try
                    Return ""
                End If
                If process.ExitCode <> 0 Then Return ""
            End Using

            If Not File.Exists(Path.Combine(temp, "vmafx-score.exe")) Then Return ""

            If Directory.Exists(root) Then
                Try
                    Directory.Delete(root, True)
                Catch
                End Try
            End If
            Try
                Directory.Move(temp, root)
            Catch ex As IOException
                ' 另一个实例可能已经完成释放。
                If Not File.Exists(scorer) Then Return ""
            End Try
            Return root
        Catch
            Return ""
        Finally
            Try
                If Directory.Exists(temp) Then Directory.Delete(temp, True)
            Catch
            End Try
            Try
                If File.Exists(toolPath) Then File.Delete(toolPath)
            Catch
            End Try
            Try
                If File.Exists(archivePath) Then File.Delete(archivePath)
            Catch
            End Try
        End Try
    End Function

    Private Shared Function TryExtractRuntime(zipData As MemoryStream, baseDir As String, buildId As String) As String
        Dim root = Path.Combine(baseDir, "runtime-" & buildId)
        Dim scorer = Path.Combine(root, "vmafx-score.exe")
        If File.Exists(scorer) Then Return root

        Dim temp = Path.Combine(baseDir, "extract-" & Guid.NewGuid().ToString("N"))
        Try
            Directory.CreateDirectory(baseDir)
            Directory.CreateDirectory(temp)
            zipData.Position = 0
            Using archive As New ZipArchive(zipData, ZipArchiveMode.Read, True)
                archive.ExtractToDirectory(temp, True)
            End Using
            If Not File.Exists(Path.Combine(temp, "vmafx-score.exe")) Then Return ""

            If Directory.Exists(root) Then
                Try
                    Directory.Delete(root, True)
                Catch
                End Try
            End If
            Try
                Directory.Move(temp, root)
            Catch ex As IOException
                ' 另一个实例可能已经完成释放。
                If Not File.Exists(scorer) Then Return ""
            End Try
            Return root
        Catch
            Return ""
        Finally
            Try
                If Directory.Exists(temp) Then Directory.Delete(temp, True)
            Catch
            End Try
        End Try
    End Function

    Private Shared Function FindFfmpeg() As String
        Dim env = Environment.GetEnvironmentVariable("VMAFX_FFMPEG")
        If Not String.IsNullOrEmpty(env) AndAlso File.Exists(env) Then Return env

        Dim hostFfmpeg = FindHostFfmpeg()
        If hostFfmpeg <> "" Then Return hostFfmpeg

        Dim candidates As New List(Of String)
        candidates.Add(Path.Combine(AssetRoot, "ffmpeg.exe"))
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe"))
        For Each p In candidates
            If File.Exists(p) Then Return p
        Next
        Return "ffmpeg.exe"
    End Function


    Private Shared Function FindHostFfmpeg() As String
        Try
            Dim hostType As Type = Nothing
            For Each asm In AppDomain.CurrentDomain.GetAssemblies()
                Try
                    hostType = asm.GetType("FFmpegFreeUI.设置_v6")
                    If hostType IsNot Nothing Then Exit For
                Catch
                End Try
            Next
            If hostType Is Nothing Then Return ""

            Dim method = hostType.GetMethod("获取FFmpeg进程文件名",
                                            Reflection.BindingFlags.Public Or Reflection.BindingFlags.NonPublic Or Reflection.BindingFlags.Static)
            Dim value = TryCast(method?.Invoke(Nothing, Nothing), String)
            If String.IsNullOrWhiteSpace(value) Then Return ""
            value = value.Trim().Trim(""""c)
            If File.Exists(value) Then Return Path.GetFullPath(value)

            Dim relative = Path.Combine(AppContext.BaseDirectory, value)
            If File.Exists(relative) Then Return relative

            Dim pathText = Environment.GetEnvironmentVariable("PATH")
            If Not String.IsNullOrEmpty(pathText) Then
                For Each folder In pathText.Split(Path.PathSeparator)
                    Try
                        Dim candidate = Path.Combine(folder.Trim(), value)
                        If File.Exists(candidate) Then Return candidate
                    Catch
                    End Try
                Next
            End If
        Catch
        End Try
        Return ""
    End Function

    Public Shared Function RunCapture(args As IEnumerable(Of String), ByRef stderrText As String) As String
        Return RunCaptureAt(ScorerPath, args, stderrText)
    End Function

    Private Shared Sub AddPathFolder(parts As List(Of String), folder As String)
        If String.IsNullOrWhiteSpace(folder) Then Return
        Try
            Dim full = Path.GetFullPath(folder)
            If Directory.Exists(full) AndAlso Not parts.Any(Function(p) String.Equals(p, full, StringComparison.OrdinalIgnoreCase)) Then
                parts.Add(full)
            End If
        Catch
        End Try
    End Sub

    Public Shared Sub ConfigureScorerEnvironment(psi As ProcessStartInfo, scorerPath As String)
        Dim parts As New List(Of String)
        AddPathFolder(parts, Path.GetDirectoryName(scorerPath))
        AddPathFolder(parts, AssetRoot)
        AddPathFolder(parts, Path.GetDirectoryName(FfmpegPath))
        AddPathFolder(parts, AppContext.BaseDirectory)

        Dim existing = Environment.GetEnvironmentVariable("PATH")
        If Not String.IsNullOrWhiteSpace(existing) Then
            For Each folder In existing.Split(Path.PathSeparator)
                AddPathFolder(parts, folder)
            Next
        End If

        If parts.Count > 0 Then psi.EnvironmentVariables("PATH") = String.Join(Path.PathSeparator, parts)
    End Sub

    Public Shared Function RunCaptureAt(scorerPath As String, args As IEnumerable(Of String), ByRef stderrText As String) As String
        Dim psi As New ProcessStartInfo(scorerPath) With {
            .UseShellExecute = False,
            .RedirectStandardOutput = True,
            .RedirectStandardError = True,
            .CreateNoWindow = True,
            .WorkingDirectory = Path.GetDirectoryName(scorerPath),
            .StandardOutputEncoding = Encoding.UTF8,
            .StandardErrorEncoding = Encoding.UTF8
        }
        ConfigureScorerEnvironment(psi, scorerPath)
        For Each a In args
            psi.ArgumentList.Add(a)
        Next
        Using p = Process.Start(psi)
            Dim outTask = p.StandardOutput.ReadToEndAsync()
            Dim errTask = p.StandardError.ReadToEndAsync()
            If Not p.WaitForExit(120000) Then
                Try
                    p.Kill(True)
                Catch
                End Try
                Throw New TimeoutException("vmafx-score.exe 超过 120 秒未返回")
            End If
            Task.WaitAll(outTask, errTask)
            stderrText = errTask.Result
            Return outTask.Result
        End Using
    End Function

    Public Shared Function CheckCuda(ByRef errorText As String) As Boolean
        Dim device As String = ""
        Return CheckBackend(BackendCuda, device, errorText)
    End Function

    Public Shared Function CheckBackend(backend As String,
                                        ByRef deviceText As String,
                                        ByRef errorText As String) As Boolean
        deviceText = ""
        errorText = ""
        Dim kind = If(backend, "").Trim().ToLowerInvariant()
        If Not BackendScorerAvailable(kind) Then
            errorText = "未安装 " & kind.ToUpperInvariant() & " 评分器"
            Return False
        End If
        Try
            Dim scorer = ScorerPathFor(kind)
            Dim stderrText As String = ""
            Dim mode = If(kind = BackendCuda, "cuda-info", "gpu-info")
            Dim json = RunCaptureAt(scorer, {mode}, stderrText)
            If String.IsNullOrWhiteSpace(json) Then
                errorText = "评分器无输出；stderr=" & stderrText
                Return False
            End If
            Using doc = JsonDocument.Parse(json.Trim())
                Dim root = doc.RootElement
                Dim value As JsonElement
                Dim ok As Boolean
                If root.TryGetProperty("available", value) AndAlso value.ValueKind = JsonValueKind.True Then
                    ok = True
                ElseIf root.TryGetProperty("cuda", value) AndAlso value.ValueKind = JsonValueKind.True Then
                    ok = True
                End If
                If ok Then
                    If root.TryGetProperty("device", value) AndAlso value.ValueKind = JsonValueKind.String Then
                        deviceText = value.GetString()
                    End If
                    Return True
                End If
                If root.TryGetProperty("error", value) AndAlso value.ValueKind = JsonValueKind.String Then
                    errorText = value.GetString()
                End If
                If String.IsNullOrWhiteSpace(errorText) Then
                    errorText = If(stderrText.Trim() <> "", stderrText.Trim(), kind & " 初始化失败")
                End If
                Return False
            End Using
        Catch ex As Exception
            errorText = ex.Message
            Return False
        End Try
    End Function

    Public Shared Function Probe(inputPath As String) As ProbeInfo
        Dim err As String = ""
        Dim json = RunCapture({"probe", "--input", inputPath, "--ffprobe", FfprobePath}, err)
        Using doc = JsonDocument.Parse(json)
            Dim r = doc.RootElement
            Return New ProbeInfo With {
                .Width = CInt(GetDouble(r, "width", 0)),
                .Height = CInt(GetDouble(r, "height", 0)),
                .Fps = GetDouble(r, "fps", 0),
                .PixFmt = GetString(r, "pix_fmt"),
                .BitDepth = CInt(GetDouble(r, "bitdepth", 8)),
                .ColorRange = GetString(r, "color_range"),
                .ColorPrimaries = GetString(r, "color_primaries"),
                .ColorTransfer = GetString(r, "color_transfer"),
                .ColorSpace = GetString(r, "color_space"),
                .NbFrames = CLng(GetDouble(r, "nb_frames", 0))
            }
        End Using
    End Function

    Public Sub Start(arguments As IEnumerable(Of String), jsonPath As String, Optional scorerPath As String = Nothing)
        If IsRunning Then Throw New InvalidOperationException("已有评测在运行")
        If String.IsNullOrWhiteSpace(scorerPath) Then scorerPath = ScorerPath
        _jsonPath = jsonPath
        _resultLine = ""
        _stderr.Clear()
        _cancelled = False
        _completedRaised = False

        Dim psi As New ProcessStartInfo(scorerPath) With {
            .UseShellExecute = False,
            .RedirectStandardOutput = True,
            .RedirectStandardError = True,
            .CreateNoWindow = True,
            .WorkingDirectory = Path.GetDirectoryName(scorerPath),
            .StandardOutputEncoding = Encoding.UTF8,
            .StandardErrorEncoding = Encoding.UTF8
        }
        ConfigureScorerEnvironment(psi, scorerPath)
        For Each a In arguments
            psi.ArgumentList.Add(a)
        Next

        _process = New Process With {.StartInfo = psi, .EnableRaisingEvents = False}
        If Not _process.Start() Then Throw New InvalidOperationException("无法启动 vmafx-score.exe")
        Dim proc = _process

        Dim stdoutTask = Task.Run(Sub()
                                      Try
                                          Do
                                              Dim line = proc.StandardOutput.ReadLine()
                                              If line Is Nothing Then Exit Do
                                              HandleStdoutLine(line)
                                          Loop
                                      Catch ex As Exception
                                          RaiseEvent LogLine(Me, "读取 stdout 失败：" & ex.Message)
                                      End Try
                                  End Sub)

        Dim stderrTask = Task.Run(Sub()
                                      Try
                                          Do
                                              Dim line = proc.StandardError.ReadLine()
                                              If line Is Nothing Then Exit Do
                                              SyncLock _stderr
                                                  _stderr.AppendLine(line)
                                              End SyncLock
                                              RaiseEvent LogLine(Me, line)
                                          Loop
                                      Catch ex As Exception
                                          RaiseEvent LogLine(Me, "读取 stderr 失败：" & ex.Message)
                                      End Try
                                  End Sub)

        Task.Run(Sub()
                     Try
                         proc.WaitForExit()
                         stdoutTask.Wait()
                         stderrTask.Wait()
                         Dim code = proc.ExitCode
                         Dim errText As String
                         SyncLock _stderr
                             errText = _stderr.ToString()
                         End SyncLock
                         RaiseCompletedOnce(New ScoreCompletedEventArgs With {
                             .ExitCode = code,
                             .ResultLine = _resultLine,
                             .JsonPath = _jsonPath,
                             .StdErr = errText,
                             .Cancelled = _cancelled
                         })
                     Catch ex As Exception
                         RaiseCompletedOnce(New ScoreCompletedEventArgs With {
                             .ExitCode = -1,
                             .ResultLine = _resultLine,
                             .JsonPath = _jsonPath,
                             .StdErr = ex.ToString(),
                             .Cancelled = _cancelled
                         })
                     End Try
                 End Sub)
    End Sub

    Private Sub HandleStdoutLine(line As String)
        If String.IsNullOrWhiteSpace(line) Then Return
        Try
            Using doc = JsonDocument.Parse(line)
                Dim root = doc.RootElement
                Dim ev = GetString(root, "event")
                If ev = "progress" Then
                    Dim frame = CInt(GetDouble(root, "frame", 0))
                    Dim fps = GetDouble(root, "fps", 0)
                    RaiseEvent ProgressChanged(Me, New ScoreProgressEventArgs With {.Frame = frame, .Fps = fps})
                ElseIf ev = "result" Then
                    _resultLine = line
                    RaiseEvent LogLine(Me, "评分完成：" & line)
                ElseIf ev = "error" Then
                    RaiseEvent LogLine(Me, "错误：" & GetString(root, "message"))
                End If
            End Using
        Catch
            RaiseEvent LogLine(Me, line)
        End Try
    End Sub

    Private Sub RaiseCompletedOnce(e As ScoreCompletedEventArgs)
        If _completedRaised Then Return
        _completedRaised = True
        RaiseEvent Completed(Me, e)
    End Sub

    Public Sub Cancel()
        _cancelled = True
        Try
            If _process IsNot Nothing AndAlso Not _process.HasExited Then
                _process.Kill(True)
            End If
        Catch
        End Try
    End Sub

    Public Shared Function ReadResult(jsonPath As String) As VmafxResult
        Dim text = File.ReadAllText(jsonPath, Encoding.UTF8)
        Using doc = JsonDocument.Parse(text)
            Dim root = doc.RootElement
            Dim result As New VmafxResult()
            Dim pooledRoot As JsonElement
            Dim pooledVmaf As JsonElement
            If root.TryGetProperty("pooled_metrics", pooledRoot) AndAlso
               pooledRoot.TryGetProperty("vmaf", pooledVmaf) Then
                result.Mean = GetDouble(pooledVmaf, "mean", 0)
                result.Min = GetDouble(pooledVmaf, "min", 0)
                result.Max = GetDouble(pooledVmaf, "max", 0)
                result.HarmonicMean = GetDouble(pooledVmaf, "harmonic_mean", 0)
            End If
            Dim frames As JsonElement
            If root.TryGetProperty("metadata", frames) AndAlso frames.ValueKind = JsonValueKind.Object Then
                result.MetadataScore = GetDouble(frames, "mean_score", Double.NaN)
            End If
            If root.TryGetProperty("frames", frames) AndAlso frames.ValueKind = JsonValueKind.Array Then
                For Each f In frames.EnumerateArray()
                    Dim metrics As JsonElement
                    Dim vmafValue As JsonElement
                    Dim score As Double = 0
                    If f.TryGetProperty("metrics", metrics) AndAlso metrics.TryGetProperty("vmaf", vmafValue) Then
                        If vmafValue.ValueKind = JsonValueKind.Number Then
                            Dim d As Double
                            If vmafValue.TryGetDouble(d) Then score = d
                        ElseIf vmafValue.ValueKind = JsonValueKind.Object Then
                            score = GetDouble(vmafValue, "value", 0)
                        End If
                    End If
                    Dim frameNo As Integer = CInt(GetDouble(f, "frameNum", result.Frames.Count))
                    result.Frames.Add(New FrameScore With {.Frame = frameNo, .Vmaf = score})
                Next
            End If
            result.FrameCount = result.Frames.Count
            Return result
        End Using
    End Function

    Private Shared Function GetString(el As JsonElement, name As String) As String
        Dim v As JsonElement
        If el.TryGetProperty(name, v) AndAlso v.ValueKind = JsonValueKind.String Then
            Return v.GetString()
        End If
        Return ""
    End Function

    Private Shared Function GetBool(el As JsonElement, name As String) As Boolean
        Dim v As JsonElement
        If el.TryGetProperty(name, v) AndAlso (v.ValueKind = JsonValueKind.True OrElse v.ValueKind = JsonValueKind.False) Then
            Return v.GetBoolean()
        End If
        Return False
    End Function

    Private Shared Function GetDouble(el As JsonElement, name As String, fallback As Double) As Double
        Dim v As JsonElement
        If el.TryGetProperty(name, v) Then
            If v.ValueKind = JsonValueKind.Number Then
                Dim d As Double
                If v.TryGetDouble(d) Then Return d
            ElseIf v.ValueKind = JsonValueKind.String Then
                Dim d As Double
                If Double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, d) Then Return d
            End If
        End If
        Return fallback
    End Function

    Public Sub Dispose() Implements IDisposable.Dispose
        Cancel()
        If _process IsNot Nothing Then
            Try
                _process.Dispose()
            Catch
            End Try
            _process = Nothing
        End If
    End Sub
End Class