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
        If Not ZeroCopyScorerAvailable Then Return False
        ' The zero-copy scorer links against the host's FFmpeg 8 import libraries.
        ' Without the matching avcodec DLL it cannot even start, so keep the
        ' legacy CUDA scorer available as a safe fallback.
        Dim ffmpegDir = Path.GetDirectoryName(FfmpegPath)
        If Not String.IsNullOrEmpty(ffmpegDir) AndAlso
           File.Exists(Path.Combine(ffmpegDir, "avcodec-63.dll")) Then Return True
        Dim pathText = Environment.GetEnvironmentVariable("PATH")
        If Not String.IsNullOrEmpty(pathText) Then
            For Each folder In pathText.Split(Path.PathSeparator)
                Try
                    If File.Exists(Path.Combine(folder.Trim(), "avcodec-63.dll")) Then Return True
                Catch
                End Try
            Next
        End If
        Return False
    End Function

    Public Shared Function ScorerPathFor(backend As String) As String
        Select Case If(backend, "").Trim().ToLowerInvariant()
            Case BackendCuda
                Return CudaScorerPath
            Case BackendAuto
                Return If(CudaScorerAvailable, CudaScorerPath, ScorerPath)
            Case Else
                Return ScorerPath
        End Select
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
        Const resourceName As String = "VmafxBridge.Runtime.zip"
        Dim asm = GetType(ScorerRun).Assembly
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

    Private Shared Sub ConfigureScorerEnvironment(psi As ProcessStartInfo, scorerPath As String)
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
        errorText = ""
        If Not CudaScorerAvailable Then
            errorText = "未安装 CUDA 评分器"
            Return False
        End If
        Try
            Dim stderrText As String = ""
            Dim json = RunCaptureAt(CudaScorerPath, {"cuda-info"}, stderrText)
            If String.IsNullOrWhiteSpace(json) Then
                errorText = "评分器无输出；stderr=" & stderrText
                Return False
            End If
            Using doc = JsonDocument.Parse(json.Trim())
                Dim value As JsonElement
                If doc.RootElement.TryGetProperty("cuda", value) AndAlso value.ValueKind = JsonValueKind.True Then
                    Return True
                End If
                errorText = If(stderrText.Trim() <> "", stderrText.Trim(), "CUDA 初始化失败")
                Return False
            End Using
        Catch ex As Exception
            errorText = ex.Message
            Return False
        End Try
    End Function

    Public Shared Function ListModels() As List(Of ModelInfo)
        Dim err As String = ""
        Dim json = RunCapture({"--list-models", "--model-dir", ModelsDir}, err)
        Dim list As New List(Of ModelInfo)
        Using doc = JsonDocument.Parse(json)
            For Each el In doc.RootElement.EnumerateArray()
                list.Add(New ModelInfo With {
                    .Name = GetString(el, "name"),
                    .Family = GetString(el, "family"),
                    .Path = GetString(el, "path"),
                    .Hdr = GetBool(el, "hdr"),
                    .ScoreMin = GetDouble(el, "scoreMin", 0),
                    .ScoreMax = GetDouble(el, "scoreMax", 100)
                })
            Next
        End Using
        list.Sort(AddressOf ModelInfo.CompareForDisplay)
        Return list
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
