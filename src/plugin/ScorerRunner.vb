Imports System.Diagnostics
Imports System.Globalization
Imports System.IO
Imports System.IO.Compression
Imports System.Text
Imports System.Text.Json
Imports System.Text.RegularExpressions
Imports System.Threading.Tasks
Imports System.Runtime.InteropServices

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

    Private Shared ReadOnly EmptyVersion As New Version(0, 0, 0)

    Public ReadOnly Property ParsedVersion As Version
        Get
            Dim match = Regex.Match(If(Name, ""), "(?:^|_)v(?<version>\d+\.\d+\.\d+)",
                                    RegexOptions.IgnoreCase Or RegexOptions.CultureInvariant)
            Dim value As Version = Nothing
            If match.Success AndAlso Version.TryParse(match.Groups("version").Value, value) Then Return value
            Return EmptyVersion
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
    Public Property IsLegacyDefault As Boolean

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
    Private Shared ReadOnly _cudaScorerSelectionLock As New Object()
    Private Shared _assetRoot As String
    Private Shared _cudaScorerSelection As String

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
    Public Const BackendIntelLowLoad As String = "intel-low-load"
    Private Shared ReadOnly LegacyDeviceScorers As New System.Collections.Concurrent.ConcurrentDictionary(Of String, Boolean)(StringComparer.OrdinalIgnoreCase)

    Private Shared Function SelectedCudaScorerPath() As String
        SyncLock _cudaScorerSelectionLock
            If Not String.IsNullOrWhiteSpace(_cudaScorerSelection) AndAlso File.Exists(_cudaScorerSelection) Then
                Return _cudaScorerSelection
            End If
            _cudaScorerSelection = Nothing
        End SyncLock
        Return ""
    End Function

    Private Shared Sub SelectCudaScorer(scorerPath As String)
        SyncLock _cudaScorerSelectionLock
            _cudaScorerSelection = If(String.IsNullOrWhiteSpace(scorerPath), Nothing, scorerPath)
        End SyncLock
    End Sub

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

    Public Shared ReadOnly Property HipScorerPath As String
        Get
            Return Path.Combine(AssetRoot, "hip", "vmafx-score-hip.exe")
        End Get
    End Property

    Public Shared ReadOnly Property CudaScorerPath As String
        Get
            Dim selected = SelectedCudaScorerPath()
            If selected <> "" Then Return selected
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
                Dim ok = File.Exists(p) AndAlso File.Exists(dll) AndAlso File.Exists(zimg)
                If Not ok Then
                    Dim missing As New List(Of String)()
                    If Not File.Exists(p) Then missing.Add("vmafx-score-cuda.exe(零拷贝/传统 CUDA 评分器)")
                    If Not File.Exists(dll) Then missing.Add("libvmafx-1.dll")
                    If Not File.Exists(zimg) Then missing.Add("libzimg-2.dll")
                    WriteScorerLog("WARN", "CUDA 评分器不可用，缺少: " & String.Join("; ", missing) & " (路径=" & p & ")")
                End If
                Return ok
            Catch ex As Exception
                WriteScorerLog("WARN", "CudaScorerAvailable 检查失败", ex)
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
            Case BackendIntelLowLoad
                Return File.Exists(ScorerPath)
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
                Dim ok = File.Exists(ZeroCopyScorerPath) AndAlso
                       File.Exists(Path.Combine(folder, "libvmafx-1.dll")) AndAlso
                       File.Exists(Path.Combine(folder, "libzimg-2.dll"))
                If Not ok Then
                    Dim missing As New List(Of String)()
                    If Not File.Exists(ZeroCopyScorerPath) Then missing.Add("cuda\vmafx-score-cuda-zc.exe(零拷贝评分器)")
                    If Not File.Exists(Path.Combine(folder, "libvmafx-1.dll")) Then missing.Add("libvmafx-1.dll")
                    If Not File.Exists(Path.Combine(folder, "libzimg-2.dll")) Then missing.Add("libzimg-2.dll")
                    WriteScorerLog("WARN", "CUDA 零拷贝评分器不可用，缺少: " & String.Join("; ", missing) & " (目录=" & folder & ")，将回退传统 CUDA/CPU 评分")
                End If
                Return ok
            Catch ex As Exception
                WriteScorerLog("WARN", "ZeroCopyScorerAvailable 检查失败", ex)
                Return False
            End Try
        End Get
    End Property

    Private Shared Function ZeroCopyScorerReady() As Boolean
        ' The scorer itself is the only reliable gate here.  The FFmpeg DLL
        ' folder may be resolved through the host, a PATH entry, or a custom
        ' VMAFX_FFMPEG path, so checking avcodec-63.dll here can disable
        ' zero-copy even when the runtime can load it. The CUDA device probe is
        ' authoritative; if the zero-copy scorer cannot start, device probing
        ' retries the legacy CUDA scorer instead of leaving CUDA unusable.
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
            Case BackendCpu, BackendIntelLowLoad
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
            Return CudaScorerPath
        End If
        Return ScorerPathFor(backend)
    End Function

    Public Shared Function DeviceProbeScorerPath(backend As String) As String
        If String.Equals(If(backend, "").Trim(), BackendCuda, StringComparison.OrdinalIgnoreCase) Then
            Return CudaScorerPath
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
            Case BackendIntelLowLoad
                Return "核显低负载（Intel 硬解 + CPU 计算）"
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
        If kind = BackendCpu OrElse kind = BackendAuto OrElse kind = BackendIntelLowLoad OrElse kind = "" Then
            result.Add(New GpuDeviceInfo With {.Index = 0, .Name = If(kind = BackendIntelLowLoad, "自动解码：QSV → D3D11VA → 软件；CPU 评分", "CPU")})
            Return result
        End If
        If kind = BackendCuda Then Return ListCudaDevices(errorText)
        If Not BackendScorerAvailable(kind) Then
            errorText = "未安装 " & BackendDisplayName(kind) & " 评分器"
            Return result
        End If
        Try
            Dim scorer = DeviceProbeScorerPath(kind)
            LegacyDeviceScorers(scorer) = False
            Dim stderrText As String = ""
            Dim json = RunCaptureAt(scorer, {"--list-devices"}, stderrText)
            If kind = BackendSycl AndAlso IsLegacyDeviceListUnsupported(json, stderrText) Then
                Dim device As String = ""
                If CheckLegacyDefaultDevice(scorer, kind, device, errorText) Then
                    LegacyDeviceScorers(scorer) = True
                    result.Add(New GpuDeviceInfo With {
                        .Index = 0, .Name = device & "（旧版兼容：仅默认设备，请更新评分器以选卡）",
                        .Runtime = "legacy-default", .IsLegacyDefault = True
                    })
                End If
                Return result
            End If
            result = ParseDeviceList(json, errorText)
            If result.Count = 0 AndAlso String.IsNullOrWhiteSpace(errorText) Then
                errorText = BackendDisplayName(kind) & " 未检测到可用设备"
            End If
        Catch ex As Exception
            errorText = ex.Message
        End Try
        Return result
    End Function

    Private Shared Function CudaScorerCandidates() As List(Of String)
        Dim result As New List(Of String)()
        If ZeroCopyScorerReady() Then result.Add(ZeroCopyScorerPath)
        If File.Exists(LegacyCudaScorerPath) AndAlso
           Not result.Any(Function(path) String.Equals(path, LegacyCudaScorerPath, StringComparison.OrdinalIgnoreCase)) Then
            result.Add(LegacyCudaScorerPath)
        End If
        Return result
    End Function

    Private Shared Function ListCudaDevices(ByRef errorText As String) As List(Of GpuDeviceInfo)
        errorText = ""
        Dim result As New List(Of GpuDeviceInfo)()
        Dim candidates = CudaScorerCandidates()
        If candidates.Count = 0 Then
            errorText = "未安装 N卡（NVIDIA CUDA）评分器"
            Return result
        End If

        Dim lastError = ""
        For Each scorer In candidates
            Try
                Dim stderrText As String = ""
                Dim json = RunCaptureAt(scorer, {"--list-devices"}, stderrText)
                If IsLegacyDeviceListUnsupported(json, stderrText) Then
                    Dim device As String = ""
                    If CheckLegacyDefaultDevice(scorer, BackendCuda, device, lastError) Then
                        SelectCudaScorer(scorer)
                        result.Add(New GpuDeviceInfo With {
                            .Index = 0, .Name = device & "（旧版兼容：仅默认设备）",
                            .Runtime = "legacy-default", .IsLegacyDefault = True
                        })
                        Return result
                    End If
                    Continue For
                End If

                Dim parseError = ""
                Dim devices = ParseDeviceList(json.Trim(), parseError)
                If devices.Count > 0 Then
                    SelectCudaScorer(scorer)
                    If String.Equals(scorer, LegacyCudaScorerPath, StringComparison.OrdinalIgnoreCase) AndAlso
                       candidates.Any(Function(path) String.Equals(path, ZeroCopyScorerPath, StringComparison.OrdinalIgnoreCase)) Then
                        WriteScorerLog("WARN", "CUDA 零拷贝评分器探测失败，改用传统 CUDA 评分器：" & scorer)
                    End If
                    Return devices
                End If
                lastError = If(parseError <> "", parseError, If(String.IsNullOrWhiteSpace(stderrText), "CUDA 未检测到可用设备", stderrText.Trim()))
            Catch ex As Exception
                lastError = ex.Message
                WriteScorerLog("WARN", "CUDA 评分器设备探测失败：" & scorer, ex)
            End Try
        Next

        errorText = If(String.IsNullOrWhiteSpace(lastError), "NVIDIA CUDA 未检测到可用设备", lastError)
        Return result
    End Function

    Public Shared Function ParseDeviceList(json As String, ByRef errorText As String) As List(Of GpuDeviceInfo)
        Dim result As New List(Of GpuDeviceInfo)()
        errorText = ""
        Using doc = JsonDocument.Parse(json)
            Dim root = doc.RootElement
            errorText = GetString(root, "error")
            If errorText = "" Then errorText = GetString(root, "message")
            Dim devices As JsonElement
            If root.TryGetProperty("devices", devices) AndAlso devices.ValueKind = JsonValueKind.Array Then
                For Each item In devices.EnumerateArray()
                    Dim value As JsonElement
                    Dim index As Integer
                    If Not item.TryGetProperty("index", value) OrElse value.ValueKind <> JsonValueKind.Number OrElse
                       Not value.TryGetInt32(index) OrElse index < 0 Then Continue For
                    If result.Any(Function(d) d.Index = index) Then Continue For
                    Dim info As New GpuDeviceInfo With {.Index = index, .Name = GetString(item, "name"), .Runtime = GetString(item, "runtime")}
                    If item.TryGetProperty("memory", value) AndAlso value.ValueKind = JsonValueKind.Number Then
                        Dim memory As Long
                        If value.TryGetInt64(memory) Then info.MemoryBytes = Math.Max(0L, memory)
                    End If
                    If String.IsNullOrWhiteSpace(info.Name) Then info.Name = "设备 " & index.ToString(CultureInfo.InvariantCulture)
                    result.Add(info)
                Next
            ElseIf errorText = "" Then
                errorText = "评分器未返回有效设备列表，请更新评分运行库。"
            End If
        End Using
        result.Sort(Function(a, b) a.Index.CompareTo(b.Index))
        Return result
    End Function

    Public Shared Function IsLegacyDeviceListUnsupported(stdout As String, stderr As String) As Boolean
        Dim text = (If(stdout, "") & vbLf & If(stderr, "")).ToLowerInvariant()
        Return text.Contains("unknown mode") OrElse
               (text.Contains("--list-devices") AndAlso (text.Contains("unknown option") OrElse text.Contains("unrecognized")))
    End Function

    Public Shared Function UsesLegacyDeviceSelection(backend As String) As Boolean
        Dim scorer = ScoringScorerPathFor(backend)
        If backend = BackendCuda Then Return Not String.Equals(scorer, ZeroCopyScorerPath, StringComparison.OrdinalIgnoreCase)
        Dim legacy As Boolean
        Return LegacyDeviceScorers.TryGetValue(scorer, legacy) AndAlso legacy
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
            Dim env = Environment.GetEnvironmentVariable("VMAFX_FFPROBE")
            If Not String.IsNullOrWhiteSpace(env) Then
                Dim overridePath = ResolveExecutablePath(env)
                If overridePath <> "" Then Return overridePath
            End If

            Dim ff = FfmpegPath
            If Not String.IsNullOrEmpty(ff) Then
                Dim folder = Path.GetDirectoryName(ff)
                If Not String.IsNullOrEmpty(folder) Then
                    Dim probe = Path.Combine(folder, "ffprobe.exe")
                    If File.Exists(probe) Then Return probe
                End If
            End If

            ' If the selected host FFmpeg does not have a sibling probe, ask the same host API.
            Dim hostProbe = FindHostFfprobe()
            If hostProbe <> "" Then Return hostProbe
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
        Catch ex As Exception
            WriteScorerLog("WARN", "FindAssetRoot 读取程序集目录失败", ex)
        End Try
        For Each folder In candidates
            Try
                If File.Exists(Path.Combine(folder, "vmafx-score.exe")) Then Return folder
            Catch ex As Exception
                WriteScorerLog("DEBUG", "FindAssetRoot 检查候选文件夹跳过: " & folder, ex)
            End Try
        Next

        ' 单文件分发：评分器、原生库和模型都嵌在插件 DLL 里，首次运行释放到 LocalAppData。
        Dim embedded = ExtractEmbeddedRuntime()
        If embedded <> "" Then Return embedded

        For Each folder In candidates
            Try
                If Directory.Exists(folder) Then Return folder
            Catch ex As Exception
                WriteScorerLog("DEBUG", "FindAssetRoot 检查目录存在跳过: " & folder, ex)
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
                Dim bases As New List(Of String) From {BridgePaths.DataDirectory}
                If Not BridgePaths.IsPortableMode Then bases.Add(Path.Combine(Path.GetTempPath(), "VmafxBridge"))
                If Not BridgePaths.IsPortableMode Then
                    Try
                        bases.Add(Path.Combine(AppContext.BaseDirectory, "VmafxBridge-runtime"))
                    Catch ex As Exception
                        WriteScorerLog("DEBUG", "ExtractEmbeddedRuntime 添加 AppContext 基目录失败", ex)
                    End Try
                    Try
                        Dim asmDir = Path.GetDirectoryName(asm.Location)
                        If Not String.IsNullOrEmpty(asmDir) Then
                            bases.Add(Path.Combine(asmDir, "VmafxBridge-runtime"))
                        End If
                    Catch ex As Exception
                        WriteScorerLog("DEBUG", "ExtractEmbeddedRuntime 添加程序集目录失败", ex)
                    End Try
                End If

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
        Dim bases As New List(Of String) From {BridgePaths.DataDirectory}
        If Not BridgePaths.IsPortableMode Then
            bases.Add(Path.Combine(Path.GetTempPath(), "VmafxBridge"))
            Try
                bases.Add(Path.Combine(AppContext.BaseDirectory, "VmafxBridge-runtime"))
            Catch ex As Exception
                WriteScorerLog("DEBUG", "ExtractEmbeddedRuntime7z 添加 AppContext 基目录失败", ex)
            End Try
            Try
                Dim asmDir = Path.GetDirectoryName(asm.Location)
                If Not String.IsNullOrEmpty(asmDir) Then
                    bases.Add(Path.Combine(asmDir, "VmafxBridge-runtime"))
                End If
            Catch ex As Exception
                WriteScorerLog("DEBUG", "ExtractEmbeddedRuntime7z 添加程序集目录失败", ex)
            End Try
        End If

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
                    Catch ex As Exception
                        WriteScorerLog("DEBUG", "TryExtractRuntime7z 杀掉超时 7zr 进程失败", ex)
                    End Try
                    Try
                        process.WaitForExit(5000)
                    Catch ex As Exception
                        WriteScorerLog("DEBUG", "TryExtractRuntime7z 等待 7zr 退出失败", ex)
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
                Catch ex As Exception
                    WriteScorerLog("DEBUG", "TryExtractRuntime 删除旧根目录失败", ex)
                End Try
            End If
            Try
                Directory.Move(temp, root)
            Catch ex As IOException
                ' 另一个实例可能已经完成释放。
                If Not File.Exists(scorer) Then Return ""
            End Try
            Return root
        Catch ex As Exception
            WriteScorerLog("WARN", "TryExtractRuntime 提取失败: " & baseDir, ex)
            Return ""
        Finally
            Try
                If Directory.Exists(temp) Then Directory.Delete(temp, True)
            Catch ex As Exception
                WriteScorerLog("DEBUG", "TryExtractRuntime 清理 temp 目录失败: " & temp, ex)
            End Try
        End Try
    End Function

    Private Shared Function FindFfmpeg() As String
        ' 级别 1: 环境变量 VMAFX_FFMPEG
        Dim env = Environment.GetEnvironmentVariable("VMAFX_FFMPEG")
        If Not String.IsNullOrEmpty(env) AndAlso File.Exists(env) Then
            WriteScorerLog("INFO", "FindFfmpeg 级别1 环境变量: " & env & " 结果=找到")
            Return env
        ElseIf Not String.IsNullOrEmpty(env) Then
            WriteScorerLog("INFO", "FindFfmpeg 级别1 环境变量: " & env & " 结果=未找到(文件不存在)")
        End If

        ' 级别 2: 宿主版本管理/替代进程配置。6.6.11 exposes this API on 设置_v6.
        Dim hostFfmpeg = FindHostFfmpeg()
        If hostFfmpeg <> "" Then
            WriteScorerLog("INFO", "FindFfmpeg 级别2 宿主配置: " & hostFfmpeg & " 结果=找到")
            Return hostFfmpeg
        Else
            WriteScorerLog("INFO", "FindFfmpeg 级别2 宿主配置: 结果=未找到")
        End If

        ' 级别 3: 运行时目录 ffmpeg.exe
        Dim runtimeFfmpeg = Path.Combine(AssetRoot, "ffmpeg.exe")
        If File.Exists(runtimeFfmpeg) Then
            WriteScorerLog("INFO", "FindFfmpeg 级别3 运行时目录: " & runtimeFfmpeg & " 结果=找到")
            Return runtimeFfmpeg
        Else
            WriteScorerLog("INFO", "FindFfmpeg 级别3 运行时目录: " & runtimeFfmpeg & " 结果=未找到")
        End If

        ' 级别 4: 插件目录 ffmpeg.exe
        Dim pluginDirectory = Path.GetDirectoryName(GetType(ScorerRun).Assembly.Location)
        If String.IsNullOrWhiteSpace(pluginDirectory) Then pluginDirectory = AppContext.BaseDirectory
        Dim pluginFfmpeg = Path.Combine(pluginDirectory, "ffmpeg.exe")
        If File.Exists(pluginFfmpeg) Then
            WriteScorerLog("INFO", "FindFfmpeg 级别4 插件目录: " & pluginFfmpeg & " 结果=找到")
            Return pluginFfmpeg
        Else
            WriteScorerLog("INFO", "FindFfmpeg 级别4 插件目录: " & pluginFfmpeg & " 结果=未找到")
        End If

        ' 级别 5: PATH 环境变量逐目录查找 ffmpeg.exe
        Dim pathText = Environment.GetEnvironmentVariable("PATH")
        If Not String.IsNullOrEmpty(pathText) Then
            For Each folder In pathText.Split(Path.PathSeparator)
                Try
                    Dim candidate = Path.Combine(folder.Trim(), "ffmpeg.exe")
                    If File.Exists(candidate) Then
                        WriteScorerLog("INFO", "FindFfmpeg 级别5 PATH: " & candidate & " 结果=找到")
                        Return candidate
                    End If
                Catch ex As Exception
                    WriteScorerLog("DEBUG", "FindFfmpeg PATH 检查跳过: " & folder, ex)
                End Try
            Next
        End If

        ' 级别 6: 退回 "ffmpeg.exe"（依赖 PATH）
        WriteScorerLog("INFO", "FindFfmpeg 级别6 退回: ffmpeg.exe (依赖 PATH)")
        Return "ffmpeg.exe"
    End Function


    Private Shared Function FindHostFfmpeg() As String
        Try
            Dim hostType As Type = Nothing
            For Each asm In AppDomain.CurrentDomain.GetAssemblies()
                Try
                    hostType = asm.GetType("FFmpegFreeUI.设置_v6")
                    If hostType IsNot Nothing Then Exit For
                Catch ex As Exception
                    WriteScorerLog("DEBUG", "FindHostFfmpeg 扫描程序集跳过", ex)
                End Try
            Next
            If hostType Is Nothing Then Return ""

            Dim method = hostType.GetMethod("获取FFmpeg进程文件名",
                                            Reflection.BindingFlags.Public Or Reflection.BindingFlags.NonPublic Or Reflection.BindingFlags.Static)
            Dim value As String = Nothing
            If method IsNot Nothing Then
                value = TryCast(InvokeHostMethod(method), String)
            Else
                ' Compatibility with host revisions where the setting instance is the only entry point.
                Dim instanceProperty = hostType.GetProperty("实例对象",
                    Reflection.BindingFlags.Public Or Reflection.BindingFlags.NonPublic Or Reflection.BindingFlags.Static)
                Dim instance = instanceProperty?.GetValue(Nothing)
                Dim processProperty = hostType.GetProperty("替代进程文件名",
                    Reflection.BindingFlags.Public Or Reflection.BindingFlags.NonPublic Or Reflection.BindingFlags.Instance)
                value = TryCast(processProperty?.GetValue(instance), String)
            End If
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
                    Catch ex As Exception
                        WriteScorerLog("DEBUG", "FindHostFfmpeg PATH 检查跳过: " & folder, ex)
                    End Try
                Next
            End If
        Catch ex As Exception
            WriteScorerLog("WARN", "FindHostFfmpeg 宿主反射失败", ex)
        End Try
        Return ""
    End Function

    Private Shared Function FindHostFfprobe() As String
        Try
            Dim hostType As Type = Nothing
            For Each asm In AppDomain.CurrentDomain.GetAssemblies()
                Try
                    hostType = asm.GetType("FFmpegFreeUI.设置_v6")
                    If hostType IsNot Nothing Then Exit For
                Catch ex As Exception
                    WriteScorerLog("DEBUG", "FindHostFfprobe 扫描程序集跳过", ex)
                End Try
            Next
            If hostType Is Nothing Then Return ""

            Dim method = hostType.GetMethod("获取FFprobe进程文件名",
                Reflection.BindingFlags.Public Or Reflection.BindingFlags.NonPublic Or Reflection.BindingFlags.Static)
            Dim value As String = Nothing
            If method IsNot Nothing Then value = TryCast(InvokeHostMethod(method), String)

            If String.IsNullOrWhiteSpace(value) Then
                Dim ffmpeg = FindHostFfmpeg()
                If Not String.IsNullOrWhiteSpace(ffmpeg) Then
                    Dim folder = Path.GetDirectoryName(ffmpeg)
                    If Not String.IsNullOrWhiteSpace(folder) Then
                        Dim pairedProbe = Path.Combine(folder, "ffprobe.exe")
                        If File.Exists(pairedProbe) Then Return pairedProbe
                    End If
                End If
                Return ""
            End If

            Return ResolveExecutablePath(value)
        Catch ex As Exception
            WriteScorerLog("WARN", "FindHostFfprobe 宿主反射失败", ex)
            Return ""
        End Try
    End Function

    Private Shared Function InvokeHostMethod(method As Reflection.MethodInfo) As Object
        Dim parameters = method.GetParameters()
        If parameters.Length = 0 Then Return method.Invoke(Nothing, Nothing)

        Dim arguments(parameters.Length - 1) As Object
        For i = 0 To parameters.Length - 1
            Dim parameter = parameters(i)
            If Not parameter.IsOptional AndAlso Not parameter.HasDefaultValue Then Return Nothing
            arguments(i) = If(parameter.HasDefaultValue, parameter.DefaultValue, Type.Missing)
        Next
        Return method.Invoke(Nothing, arguments)
    End Function

    Private Shared Function ResolveExecutablePath(value As String) As String
        If String.IsNullOrWhiteSpace(value) Then Return ""
        Dim candidate = value.Trim().Trim(""""c)
        Try
            If File.Exists(candidate) Then Return Path.GetFullPath(candidate)
            Dim baseRelative = Path.Combine(AppContext.BaseDirectory, candidate)
            If File.Exists(baseRelative) Then Return Path.GetFullPath(baseRelative)
            If Not String.IsNullOrWhiteSpace(Path.GetDirectoryName(candidate)) Then Return ""
            Dim pathText = Environment.GetEnvironmentVariable("PATH")
            If Not String.IsNullOrEmpty(pathText) Then
                For Each folder In pathText.Split(Path.PathSeparator)
                    Try
                        Dim pathCandidate = Path.Combine(folder.Trim(), candidate)
                        If File.Exists(pathCandidate) Then Return Path.GetFullPath(pathCandidate)
                    Catch ex As Exception
                        WriteScorerLog("DEBUG", "ResolveExecutablePath PATH 检查跳过: " & folder, ex)
                    End Try
                Next
            End If
        Catch ex As Exception
            WriteScorerLog("DEBUG", "ResolveExecutablePath 路径解析失败: " & candidate, ex)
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
        Catch ex As Exception
            WriteScorerLog("DEBUG", "AddPathFolder 跳过: " & folder, ex)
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
        ' Never inherit a selector that silently changes the scorer's --device index.
        psi.EnvironmentVariables.Remove("ONEAPI_DEVICE_SELECTOR")
        psi.EnvironmentVariables.Remove("SYCL_DEVICE_FILTER")
        If String.Equals(Path.GetFullPath(scorerPath), Path.GetFullPath(SyclScorerPath), StringComparison.OrdinalIgnoreCase) Then
            psi.EnvironmentVariables("SYCL_DEVICE_ALLOWLIST") = "BackendName:level_zero"
        End If
    End Sub

    Private Shared Function CheckLegacyDefaultDevice(scorer As String, backend As String,
                                                     ByRef deviceText As String, ByRef errorText As String) As Boolean
        deviceText = ""
        errorText = ""
        Try
            Dim stderrText = ""
            Dim json = RunCaptureAt(scorer, {"gpu-info"}, stderrText)
            Using doc = JsonDocument.Parse(json.Trim())
                Dim root = doc.RootElement
                Dim value As JsonElement
                If root.TryGetProperty("available", value) AndAlso value.ValueKind = JsonValueKind.True Then
                    deviceText = GetString(root, "device")
                    Return True
                End If
                errorText = GetString(root, "error")
                If errorText = "" Then errorText = If(String.IsNullOrWhiteSpace(stderrText), backend & " 默认设备初始化失败", stderrText.Trim())
            End Using
        Catch ex As Exception
            errorText = ex.Message
        End Try
        Return False
    End Function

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
                Catch ex As Exception
                    WriteScorerLog("WARN", "杀掉超时评分器进程失败", ex)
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
        If kind = BackendCuda Then
            Dim lastError = ""
            Dim candidates = CudaScorerCandidates()
            For Each scorer In candidates
                Dim candidateDevice = ""
                Dim candidateError = ""
                If CheckBackendAt(scorer, kind, candidateDevice, candidateError) Then
                    SelectCudaScorer(scorer)
                    deviceText = candidateDevice
                    If String.Equals(scorer, LegacyCudaScorerPath, StringComparison.OrdinalIgnoreCase) AndAlso
                       candidates.Any(Function(path) String.Equals(path, ZeroCopyScorerPath, StringComparison.OrdinalIgnoreCase)) Then
                        WriteScorerLog("WARN", "CUDA 零拷贝评分器不可启动，改用传统 CUDA 评分器：" & scorer)
                    End If
                    Return True
                End If
                lastError = candidateError
            Next
            errorText = If(String.IsNullOrWhiteSpace(lastError), "CUDA 初始化失败", lastError)
            Return False
        End If
        Return CheckBackendAt(ScorerPathFor(kind), kind, deviceText, errorText)
    End Function

    Private Shared Function CheckBackendAt(scorer As String, kind As String,
                                           ByRef deviceText As String, ByRef errorText As String) As Boolean
        deviceText = ""
        errorText = ""
        Try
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
        Catch ex As Exception
            RaiseEvent LogLine(Me, line)
            WriteScorerLog("DEBUG", "HandleStdoutLine 解析失败", ex)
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

    ' 兼容现有调用：统一通过 ScorerLog 输出，并附带模块名，避免日志来源不明。
    Private Shared Sub WriteScorerLog(level As String, message As String, Optional ex As Exception = Nothing)
        ScorerLog.Write(level, message, ex, "ScorerRunner")
    End Sub

    Public Sub Dispose() Implements IDisposable.Dispose
        Cancel()
        If _process IsNot Nothing Then
            Try
                _process.Dispose()
            Catch ex As Exception
                WriteScorerLog("WARN", "dispose process failed", ex)
            End Try
            _process = Nothing
        End If
    End Sub
End Class

''' <summary>
''' 评分器运行时轻量级日志：写入 LocalAppData\VmafxBridge\scorer.log，
''' 用于诊断空捕获异常、路径解析失败和运行时释放问题。
''' 支持按 VMAFX_LOG_LEVEL 控制最低输出级别（默认 INFO）、超过 5MB 时的日志轮转（最多保留 .1~.3 三个历史文件），
''' 并在 VMAFX_LOG_DEBUG_OUTPUT=1/true/on 时同时输出到 OutputDebugString，便于调试查看。
''' </summary>
Friend Module ScorerLog
    Private ReadOnly LogLock As New Object()
    Private ReadOnly LogPath As String

    Public Enum LogLevel
        DEBUG = 0
        INFO = 1
        WARN = 2
        [Error] = 3
    End Enum

    Private Const MaxLogSize As Long = 5L * 1024L * 1024L
    Private Const MaxHistoryFiles As Integer = 3

    Private MinLevel As LogLevel = LogLevel.INFO
    Private WriteToDebugger As Boolean = False

    Sub New()
        Try
            Dim dir = BridgePaths.DataDirectory
            Directory.CreateDirectory(dir)
            LogPath = Path.Combine(dir, "scorer.log")
            MinLevel = ParseLogLevel(Environment.GetEnvironmentVariable("VMAFX_LOG_LEVEL"), LogLevel.INFO)
            WriteToDebugger = ParseOnOff(Environment.GetEnvironmentVariable("VMAFX_LOG_DEBUG_OUTPUT"))
        Catch
            LogPath = ""
        End Try
    End Sub

    Public Sub Write(level As String, message As String, Optional ex As Exception = Nothing, Optional moduleName As String = "")
        WriteCore(LogPath, LogLock, level, message, ex, moduleName)
    End Sub

    ''' <summary>
    ''' 共用写入核心：按最低级别过滤、超过阈值时轮转、追加写入日志文件，并可选输出到调试器。
    ''' </summary>
    Friend Sub WriteCore(logPath As String, lockObj As Object, level As String, message As String, Optional ex As Exception = Nothing, Optional moduleName As String = "")
        If String.IsNullOrEmpty(logPath) Then Return
        Dim lvl = ParseLogLevel(level, LogLevel.INFO)
        If lvl < MinLevel Then Return
        SyncLock lockObj
            Try
                RotateIfNeeded(logPath)
                Dim line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) &
                           " [" & If(level, "INFO").ToUpperInvariant() & "] " &
                           If(moduleName, "").Trim() & " :: " & message
                If ex IsNot Nothing Then line &= " :: " & ex.ToString()
                File.AppendAllText(logPath, line & Environment.NewLine)
                If WriteToDebugger Then
                    Try
                        OutputDebugString(line)
                    Catch
                    End Try
                End If
            Catch
            End Try
        End SyncLock
    End Sub

    Private Sub RotateIfNeeded(logPath As String)
        Try
            Dim info As New FileInfo(logPath)
            If Not info.Exists OrElse info.Length <= MaxLogSize Then Return
            Dim dir = Path.GetDirectoryName(logPath)
            Dim name = Path.GetFileName(logPath)
            ' 先移除最旧的历史文件，保证最多只保留 MaxHistoryFiles 个历史副本且不丢弃当前日志。
            Dim oldest = Path.Combine(dir, name & "." & MaxHistoryFiles)
            If File.Exists(oldest) Then File.Delete(oldest)
            ' 现有历史文件后移一位（.2 -> .3，.1 -> .2），再把当前日志重命名为 .1。
            For i = MaxHistoryFiles - 1 To 1 Step -1
                Dim src = Path.Combine(dir, name & "." & i)
                If File.Exists(src) Then File.Move(src, Path.Combine(dir, name & "." & (i + 1)))
            Next
            File.Move(logPath, Path.Combine(dir, name & ".1"))
        Catch
        End Try
    End Sub

    Private Function ParseLogLevel(text As String, fallback As LogLevel) As LogLevel
        If String.IsNullOrWhiteSpace(text) Then Return fallback
        Select Case text.Trim().ToUpperInvariant()
            Case "DEBUG" : Return LogLevel.DEBUG
            Case "INFO" : Return LogLevel.INFO
            Case "WARN", "WARNING" : Return LogLevel.WARN
            Case "ERROR", "ERR" : Return LogLevel.[Error]
            Case Else : Return fallback
        End Select
    End Function

    Private Function ParseOnOff(text As String) As Boolean
        Dim t = If(text, "").Trim().ToLowerInvariant()
        Return t = "1" OrElse t = "true" OrElse t = "on" OrElse t = "yes"
    End Function

    <DllImport("kernel32.dll", CharSet:=CharSet.Unicode)>
    Private Sub OutputDebugString(ByVal message As String)
    End Sub
End Module

''' <summary>
''' 插件主流程轻量级日志：写入插件数据目录\plugin.log，与 scorer.log 分离，
''' 用于记录评测启动/结束、每项指标完成、模型解析和后端检测等关键节点，便于故障诊断。
''' 级别、轮转和调试输出与 ScorerLog 共用同一套环境变量控制。
''' </summary>
Friend Module PluginLog
    Private ReadOnly LogLock As New Object()
    Private ReadOnly LogPath As String

    Sub New()
        Try
            Dim dir = BridgePaths.DataDirectory
            Directory.CreateDirectory(dir)
            LogPath = Path.Combine(dir, "plugin.log")
        Catch
            LogPath = ""
        End Try
    End Sub

    Public Sub Write(level As String, message As String, Optional ex As Exception = Nothing, Optional moduleName As String = "")
        WriteCore(LogPath, LogLock, level, message, ex, moduleName)
    End Sub
End Module
