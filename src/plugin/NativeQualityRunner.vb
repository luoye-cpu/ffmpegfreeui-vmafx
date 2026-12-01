Imports System.Collections
Imports System.ComponentModel
Imports System.Drawing
Imports System.Globalization
Imports System.IO
Imports System.Linq
Imports System.Reflection
Imports System.Text
Imports System.Threading.Tasks
Imports System.Windows.Forms

''' <summary>
''' 接管 FFmpegFreeUI 原生“简易质量评测”页的开始按钮：
''' 列表、参数和外观全部沿用原生窗体，评分改用 VMAFx 的 vmafx-score / vmafx-score-cuda。
''' </summary>
Public Class NativeQualityRunner

    Private ReadOnly _form As Form
    Private ReadOnly _backendIndex As Func(Of Integer)
    Private ReadOnly _gpuReady As Func(Of String, Boolean)
    Private ReadOnly _hint As Action(Of String, Color)

    Private _list As Object
    Private _listControl As Control
    Private _startButton As Control
    Private _modelCombo As Object
    Private _refBox As Control
    Private _startTimeBox As Control
    Private _durationBox As Control
    Private _running As Boolean
    Private _cancelRequested As Boolean
    Private _currentRun As ScorerRun
    Private _models As List(Of ModelInfo)
    Private _lastError As String

    Public Sub New(form As Form, backendIndex As Func(Of Integer), gpuReady As Func(Of String, Boolean), hint As Action(Of String, Color))
        _form = form
        _backendIndex = backendIndex
        _gpuReady = gpuReady
        _hint = hint
    End Sub

    Public ReadOnly Property IsRunning As Boolean
        Get
            Return _running
        End Get
    End Property

    Public Sub Attach()
        _list = GetNativeObject("UltraDetailListView1")
        _listControl = TryCast(_list, Control)
        _startButton = TryCast(GetNativeObject("MB_开始评测"), Control)
        _modelCombo = GetNativeObject("MCB_模型选择")
        _refBox = TryCast(GetNativeObject("MTB_原视频文件路径"), Control)
        _startTimeBox = TryCast(GetNativeObject("MTB_从头开始"), Control)
        _durationBox = TryCast(GetNativeObject("MTB_评测时长"), Control)

        If _startButton Is Nothing OrElse _list Is Nothing OrElse _listControl Is Nothing Then
            Throw New InvalidOperationException("原生质量评测页缺少开始按钮或文件列表")
        End If

        ReplaceStartClick()
        DisableUnsupportedMetrics()
        DisableNativeModelRefresh()
        ReloadModels()

        If _modelCombo IsNot Nothing Then
            Dim changed = _modelCombo.GetType().GetEvent("SelectedIndexChanged",
                BindingFlags.Instance Or BindingFlags.Public)
            If changed IsNot Nothing Then
                Dim handler = [Delegate].CreateDelegate(changed.EventHandlerType, Me, "ModelSelectionChanged")
                changed.AddEventHandler(_modelCombo, handler)
            End If
        End If
    End Sub

    Public Sub UpdateModelHint()
        If _running Then Return
        Dim modelPath = SelectedModelPath()
        If String.IsNullOrWhiteSpace(modelPath) Then
            _hint("VMAFx 评分器已接管原生评测入口。", Color.Gray)
            Return
        End If

        Dim modelInfo = FindModel(modelPath)
        If modelInfo IsNot Nothing AndAlso modelInfo.Hdr Then
            _hint("HDR-VMAF 需要主机帧转换，将使用 VMAFx 主机评测路径（GPU 零拷贝不适用于 HDR）。", Color.Gray)
            Return
        End If

        Dim backend = ResolveBackend(modelInfo)
        If backend = ScorerRun.BackendCpu Then
            _hint("VMAFx CPU 评分器已接管原生评测入口。", Color.Gray)
        Else
            Dim zeroCopy = String.Equals(ScorerRun.ScorerPathFor(backend), ScorerRun.ZeroCopyScorerPath,
                                         StringComparison.OrdinalIgnoreCase)
            Dim mode = If(backend = ScorerRun.BackendCuda,
                          If(zeroCopy, "零拷贝 CUDA", "CUDA"),
                          BackendLabel(backend))
            _hint("VMAFx " & mode & " 已接管 SDR 评测入口（V0/V1）；HDR 模型自动走主机路径。", Color.YellowGreen)
        End If
    End Sub

    Public Sub Cancel()
        _cancelRequested = True
        Try
            _currentRun?.Cancel()
        Catch
        End Try
    End Sub

    Private Sub ReplaceStartClick()
        Dim events = GetControlEvents(_startButton)
        If events Is Nothing Then
            Throw New InvalidOperationException("无法定位 WinForms Click 事件表")
        End If
        RemoveClickHandlers(events)
        AddHandler _startButton.Click, AddressOf StartClicked
    End Sub

    Private Shared Function GetControlEvents(control As Control) As EventHandlerList
        Try
            Dim prop = GetType(Component).GetProperty("Events", BindingFlags.Instance Or BindingFlags.NonPublic)
            Return TryCast(prop?.GetValue(control), EventHandlerList)
        Catch
            Return Nothing
        End Try
    End Function

    Private Shared Sub RemoveClickHandlers(events As EventHandlerList)
        Try
            Dim headField = GetType(EventHandlerList).GetField("head", BindingFlags.Instance Or BindingFlags.NonPublic)
            Dim entry = headField?.GetValue(events)
            While entry IsNot Nothing
                Dim entryType = entry.GetType()
                Dim key = entryType.GetField("key", BindingFlags.Instance Or BindingFlags.NonPublic)?.GetValue(entry)
                Dim handler = TryCast(entryType.GetField("handler", BindingFlags.Instance Or BindingFlags.NonPublic)?.GetValue(entry), [Delegate])
                Dim nextEntry = entryType.GetField("next", BindingFlags.Instance Or BindingFlags.NonPublic)?.GetValue(entry)
                If key IsNot Nothing AndAlso handler IsNot Nothing AndAlso
                   String.Equals(handler.Method.Name, "MB_开始评测_Click", StringComparison.Ordinal) Then
                    events.RemoveHandler(key, handler)
                End If
                entry = nextEntry
            End While
        Catch
        End Try
    End Sub

    Private Sub DisableUnsupportedMetrics()
        For Each name In {"MCB_PSNR", "MCB_SSIM", "MCB_XPSNR"}
            Dim box = GetNativeObject(name)
            If box IsNot Nothing Then
                SetProperty(box, "Checked", False)
                SetProperty(box, "Enabled", False)
            End If
        Next
        Dim vmaf = GetNativeObject("MCB_VMAF")
        If vmaf IsNot Nothing Then
            SetProperty(vmaf, "Checked", True)
            SetProperty(vmaf, "Enabled", False)
        End If
    End Sub

    Private Sub DisableNativeModelRefresh()
        Dim refresh = TryCast(GetNativeObject("MB_刷新VMAF模型"), Control)
        If refresh IsNot Nothing Then refresh.Enabled = False
    End Sub

    Public Sub ReloadModels()
        If _modelCombo Is Nothing Then Return
        Try
            _models = ScorerRun.ListModels()
            Dim modelsProp = _modelCombo.GetType().GetProperty("Models", BindingFlags.Instance Or BindingFlags.Public)
            Dim itemType = modelsProp?.PropertyType.GetGenericArguments().FirstOrDefault()
            If itemType Is Nothing Then Throw New InvalidOperationException("原生模型下拉框没有 Models 属性")

            Dim listType = GetType(List(Of )).MakeGenericType(itemType)
            Dim items = DirectCast(Activator.CreateInstance(listType), IList)
            For Each model In _models
                Dim item = Activator.CreateInstance(itemType)
                SetProperty(item, "ModelValue", model.Path)
                SetProperty(item, "VersionLabel", ModelVersionLabel(model))
                SetProperty(item, "Is4K", model.Is4K)
                SetProperty(item, "ViewingDistanceLabel", model.ViewingDistanceLabel)
                SetProperty(item, "IsHfr", model.IsHfr)
                SetProperty(item, "IsHdr", model.Hdr)
                SetProperty(item, "UseCuda", False)
                SetProperty(item, "IsLocal", False)
                SetProperty(item, "IsAuto", False)
                SetProperty(item, "IsNonNeg", False)
                SetProperty(item, "IsCheckOtherModels", False)
                SetProperty(item, "IsOtherModel", False)
                SetProperty(item, "IsRuntimeDetected", True)
                items.Add(item)
            Next

            _modelCombo.GetType().GetMethod("ReplaceDisplayItems",
                BindingFlags.Instance Or BindingFlags.Public).Invoke(_modelCombo, {items})
            Dim preferred = SelectAutoModel()
            If Not String.IsNullOrWhiteSpace(preferred) Then
                Dim find = _modelCombo.GetType().GetMethod("FindModelIndex",
                    BindingFlags.Instance Or BindingFlags.Public)
                If find IsNot Nothing Then
                    Dim idx = Convert.ToInt32(find.Invoke(_modelCombo, {preferred, False}))
                    If idx >= 0 Then SetProperty(_modelCombo, "SelectedIndex", idx)
                End If
            End If
            TryInvoke("更新Vmaf模型提示")
            UpdateModelHint()
        Catch ex As Exception
            _hint("加载 VMAFx 模型失败：" & ex.Message, Color.IndianRed)
        End Try
    End Sub

    Private Shared Function ModelVersionLabel(model As ModelInfo) As String
        If model.Hdr Then Return "V1"
        Select Case model.MajorVersion
            Case 0
                Return "V0"
            Case 1
                Return "V1"
            Case Else
                Return "VMAF"
        End Select
    End Function

    Private Sub ModelSelectionChanged(sender As Object, e As EventArgs)
        UpdateModelHint()
    End Sub

    Private Async Sub StartClicked(sender As Object, e As EventArgs)
        If _running Then
            Cancel()
            Return
        End If
        Dim items = ListItems()
        If items Is Nothing OrElse items.Count = 0 Then
            _hint("请先添加需要评测的对比视频。", Color.IndianRed)
            Return
        End If

        Dim reference = If(_refBox?.Text, "").Trim()
        If reference = "" OrElse Not File.Exists(reference) Then
            _hint("请选择存在的原视频文件。", Color.IndianRed)
            Return
        End If

        Dim modelPath = SelectedModelPath()
        If String.IsNullOrWhiteSpace(modelPath) Then
            _hint("请选择 VMAFx 模型。", Color.IndianRed)
            Return
        End If
        If Not File.Exists(modelPath) Then
            _hint("模型文件不存在：" & modelPath, Color.IndianRed)
            Return
        End If

        Dim modelInfo = FindModel(modelPath)
        Dim backend = ResolveBackend(modelInfo)
        If backend <> ScorerRun.BackendCpu AndAlso Not GpuUsable(backend) Then
            _hint("VMAFx " & BackendLabel(backend) & " 评分器不可用：请检查 runtime 后端目录、驱动与设备。",
                  Color.IndianRed)
            Return
        End If

        Dim scorer = ScorerRun.ScorerPathFor(backend)
        If Not File.Exists(scorer) Then
            _hint("VMAFx 评分器不存在：" & scorer, Color.IndianRed)
            Return
        End If
        Dim zeroCopy = String.Equals(scorer, ScorerRun.ZeroCopyScorerPath, StringComparison.OrdinalIgnoreCase)

        _running = True
        _cancelRequested = False
        _lastError = ""
        TryInvoke("设置运行状态", True)
        _hint("VMAFx " & BackendModeLabel(backend, zeroCopy) & " 评分中…", Color.YellowGreen)

        Dim startText = If(_startTimeBox?.Text, "").Trim()
        Dim durationText = If(_durationBox?.Text, "").Trim()

        Try
            For Each item In ListItems().Cast(Of Object)().ToList()
                If _cancelRequested Then Exit For
                Await ScoreOneAsync(item, reference, modelPath, scorer, backend, zeroCopy, startText, durationText)
            Next
        Finally
            _running = False
            _currentRun = Nothing
            TryInvoke("设置运行状态", False)
            If _cancelRequested Then
                _hint("评测已取消。", Color.Gray)
            ElseIf Not String.IsNullOrWhiteSpace(_lastError) Then
                _hint("VMAFx 评测失败：" & _lastError, Color.IndianRed)
            Else
                _hint("VMAFx " & BackendModeLabel(backend, zeroCopy) & " 评测完成。", Color.YellowGreen)
            End If
        End Try
    End Sub

    Private Async Function ScoreOneAsync(item As Object,
                                         reference As String,
                                         modelPath As String,
                                         scorer As String,
                                         backend As String,
                                         zeroCopy As Boolean,
                                         startText As String,
                                         durationText As String) As Task
        Dim distorted = ItemText(item, 0)
        ' 原生列表首列默认只存文件名；能直接打开就按原样用，否则按原视频目录解析。
        If Not File.Exists(distorted) Then
            Dim besideRef = Path.Combine(Path.GetDirectoryName(reference), distorted)
            If File.Exists(besideRef) Then distorted = besideRef
        End If
        If Not File.Exists(distorted) Then
            SetVmafText(item, "文件不存在")
            Return
        End If

        SetVmafText(item, "评分中…")
        Dim workDir = Path.Combine(ScorerRun.AssetRoot, "work")
        Try
            Directory.CreateDirectory(workDir)
        Catch
        End Try
        Dim json = Path.Combine(workDir, "vmafx-" & Guid.NewGuid().ToString("N") & ".json")
        Dim args As New List(Of String) From {
            "score", "--ref", reference, "--dist", distorted, "--model", modelPath,
            "--json", json, "--ffmpeg", ScorerRun.FfmpegPath, "--ffprobe", ScorerRun.FfprobePath
        }
        If zeroCopy Then
            args.Add("--decode")
            args.Add("cuda")
        ElseIf backend = ScorerRun.BackendSycl OrElse backend = ScorerRun.BackendHip Then
            args.Add("--backend")
            args.Add(backend)
        End If
        If Not String.IsNullOrWhiteSpace(startText) AndAlso startText <> "0" Then
            args.Add("--trim-start")
            args.Add(startText)
        End If
        If Not String.IsNullOrWhiteSpace(durationText) Then
            args.Add("--trim-duration")
            args.Add(durationText)
        End If

        Dim run As New ScorerRun()
        _currentRun = run
        Dim completion As New TaskCompletionSource(Of ScoreCompletedEventArgs)(TaskCreationOptions.RunContinuationsAsynchronously)
        AddHandler run.Completed, Sub(s, e) completion.TrySetResult(e)
        AddHandler run.ProgressChanged, Sub(s, e)
                                             If _form.IsDisposed Then Return
                                             _form.BeginInvoke(New Action(Sub()
                                                                              If Not _form.IsDisposed Then SetVmafText(item, "帧 " & e.Frame.ToString(CultureInfo.InvariantCulture))
                                                                          End Sub))
                                         End Sub
        AddHandler run.LogLine, Sub(s, line)
                                    If line.StartsWith("错误", StringComparison.Ordinal) Then
                                        _form.BeginInvoke(New Action(Sub()
                                                                         If Not _form.IsDisposed Then _hint(line, Color.IndianRed)
                                                                     End Sub))
                                    End If
                                End Sub
        Try
            run.Start(args, json, scorer)
            Dim completed = Await completion.Task
            If completed.Cancelled Then
                SetVmafText(item, "已取消")
            ElseIf completed.ExitCode = 0 AndAlso File.Exists(json) Then
                Dim result = ScorerRun.ReadResult(json)
                SetVmafText(item, result.Mean.ToString("0.00", CultureInfo.InvariantCulture))
            Else
                SetVmafText(item, "失败")
                Dim reason = If(String.IsNullOrWhiteSpace(completed.StdErr), "评分器退出码 " & completed.ExitCode, completed.StdErr.Trim())
                _lastError = FirstLine(reason)
                _hint("评分失败：" & _lastError, Color.IndianRed)
            End If
        Catch ex As Exception
            SetVmafText(item, "失败")
            _lastError = FirstLine(ex.Message)
            _hint("评分失败：" & ex.Message, Color.IndianRed)
        Finally
            _currentRun = Nothing
            run.Dispose()
            Try
                If File.Exists(json) Then File.Delete(json)
            Catch
            End Try
        End Try
    End Function

    Private Sub SetVmafText(item As Object, text As String)
        If _form.IsDisposed Then Return
        If _form.InvokeRequired Then
            _form.BeginInvoke(New Action(Sub() SetVmafText(item, text)))
            Return
        End If
        If item Is Nothing OrElse _list Is Nothing OrElse Not ListContains(item) Then Return
        SetItemText(item, 3, text)
        _listControl?.Invalidate()
    End Sub

    Private Function ResolveBackend(info As ModelInfo) As String
        ' HDR-VMAF's conversion_target is host-only; its CPU fallback is the
        ' correct path even when a GPU scorer is installed.
        If info IsNot Nothing AndAlso info.Hdr Then Return ScorerRun.BackendCpu
        Select Case _backendIndex()
            Case 1
                Return ScorerRun.BackendCpu
            Case 2
                Return If(GpuUsable(ScorerRun.BackendCuda), ScorerRun.BackendCuda, ScorerRun.BackendCpu)
            Case 3
                Return If(GpuUsable(ScorerRun.BackendSycl), ScorerRun.BackendSycl, ScorerRun.BackendCpu)
            Case 4
                Return If(GpuUsable(ScorerRun.BackendHip), ScorerRun.BackendHip, ScorerRun.BackendCpu)
            Case Else
                For Each backend In {ScorerRun.BackendCuda, ScorerRun.BackendSycl, ScorerRun.BackendHip}
                    If GpuUsable(backend) Then Return backend
                Next
                Return ScorerRun.BackendCpu
        End Select
    End Function

    Private Shared Function BackendLabel(backend As String) As String
        Select Case If(backend, "").Trim().ToLowerInvariant()
            Case ScorerRun.BackendCuda
                Return "NVIDIA CUDA"
            Case ScorerRun.BackendSycl
                Return "Intel SYCL"
            Case ScorerRun.BackendHip
                Return "AMD HIP"
            Case ScorerRun.BackendCpu
                Return "CPU"
            Case Else
                Return "自动"
        End Select
    End Function

    Private Shared Function BackendModeLabel(backend As String, zeroCopy As Boolean) As String
        If backend = ScorerRun.BackendCuda Then Return If(zeroCopy, "零拷贝 CUDA", "CUDA")
        Return BackendLabel(backend)
    End Function

    Private Function SelectedModelPath() As String
        If _modelCombo Is Nothing Then Return ""
        Dim value = TryCast(_modelCombo.GetType().GetProperty("SelectedModelValue",
            BindingFlags.Instance Or BindingFlags.Public)?.GetValue(_modelCombo), String)
        If String.IsNullOrWhiteSpace(value) OrElse value = "AUTO" Then
            Return SelectAutoModel()
        End If
        If File.Exists(value) Then Return value
        Dim byName = Path.Combine(ScorerRun.ModelsDir, value & ".json")
        If File.Exists(byName) Then Return byName
        Return value
    End Function

    Private Function SelectAutoModel() As String
        If _models Is Nothing OrElse _models.Count = 0 Then Return ""
        Dim preferred = _models.FirstOrDefault(Function(m) Not m.Hdr AndAlso
                                                         m.Name.Contains("v1.0.16_3d0h", StringComparison.OrdinalIgnoreCase))
        If preferred Is Nothing Then
            preferred = _models.FirstOrDefault(Function(m) Not m.Hdr AndAlso
                                                              m.Name.Contains("v0.6.1neg", StringComparison.OrdinalIgnoreCase))
        End If
        If preferred Is Nothing Then
            preferred = _models.FirstOrDefault(Function(m) Not m.Hdr)
        End If
        Return If(preferred, _models.FirstOrDefault(Function(m) m.Hdr))?.Path
    End Function

    Private Function FindModel(path As String) As ModelInfo
        If _models Is Nothing Then Return Nothing
        Return _models.FirstOrDefault(Function(m) String.Equals(m.Path, path, StringComparison.OrdinalIgnoreCase))
    End Function

    Private Function GpuUsable(backend As String) As Boolean
        Return ScorerRun.BackendScorerAvailable(backend) AndAlso
               (_gpuReady Is Nothing OrElse _gpuReady(backend))
    End Function

    Private Function ListItems() As IList
        If _list Is Nothing Then Return Nothing
        Try
            Return TryCast(_list.GetType().GetProperty("Items",
                BindingFlags.Instance Or BindingFlags.Public)?.GetValue(_list), IList)
        Catch
            Return Nothing
        End Try
    End Function

    Private Function ListContains(item As Object) As Boolean
        Dim items = ListItems()
        Return items IsNot Nothing AndAlso items.Contains(item)
    End Function

    Private Function ItemSubItems(item As Object) As IList
        If item Is Nothing Then Return Nothing
        Try
            Return TryCast(item.GetType().GetProperty("SubItems",
                BindingFlags.Instance Or BindingFlags.Public)?.GetValue(item), IList)
        Catch
            Return Nothing
        End Try
    End Function

    Private Function ItemText(item As Object, index As Integer) As String
        Dim subItems = ItemSubItems(item)
        If subItems Is Nothing OrElse index < 0 OrElse index >= subItems.Count Then Return ""
        Dim subItem = subItems(index)
        Return Convert.ToString(subItem?.GetType().GetProperty("Text")?.GetValue(subItem))
    End Function

    Private Sub SetItemText(item As Object, index As Integer, text As String)
        Dim subItems = ItemSubItems(item)
        If subItems Is Nothing OrElse index < 0 OrElse index >= subItems.Count Then Return
        Dim subItem = subItems(index)
        subItem?.GetType().GetProperty("Text")?.SetValue(subItem, text)
    End Sub

    Private Function GetField(name As String) As Object
        Return _form.GetType().GetField(name, BindingFlags.Instance Or BindingFlags.Public Or BindingFlags.NonPublic)?.GetValue(_form)
    End Function

    Private Function GetNativeObject(name As String) As Object
        Dim value = GetField(name)
        If value IsNot Nothing Then Return value
        Try
            Return _form.Controls.Find(name, True).FirstOrDefault()
        Catch
            Return Nothing
        End Try
    End Function

    Private Sub TryInvoke(name As String, Optional arg As Object = Nothing)
        Try
            Dim method = _form.GetType().GetMethod(name, BindingFlags.Instance Or BindingFlags.Public Or BindingFlags.NonPublic)
            If method Is Nothing Then Return
            If arg Is Nothing Then
                method.Invoke(_form, Nothing)
            Else
                method.Invoke(_form, {arg})
            End If
        Catch
        End Try
    End Sub

    Private Shared Sub SetProperty(target As Object, name As String, value As Object)
        target.GetType().GetProperty(name, BindingFlags.Instance Or BindingFlags.Public)?.SetValue(target, value)
    End Sub

    Private Shared Function FirstLine(text As String) As String
        If String.IsNullOrWhiteSpace(text) Then Return ""
        Return text.Split({vbCrLf, vbLf}, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()
    End Function
End Class
