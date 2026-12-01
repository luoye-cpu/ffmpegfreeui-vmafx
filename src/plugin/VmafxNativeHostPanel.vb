Imports System.Drawing
Imports System.Linq
Imports System.Reflection
Imports System.Threading.Tasks
Imports System.Windows.Forms
Imports LakeUI

''' <summary>
''' 直接嵌入 FFmpegFreeUI 原生“简易质量评测”页，并在上方增加一行 GPU 加速选择。
''' 原生页只负责界面；开始评测按钮已改接 VMAFx 评分器，GPU 走 vmafx-score-cuda.exe。
''' </summary>
Public Class VmafxNativeHostPanel
    Inherits UserControl

    Private Shared ReadOnly BgColor As Color = Color.FromArgb(24, 24, 24)
    Private Shared ReadOnly TextColor As Color = Color.FromArgb(220, 220, 220)
    Private Shared ReadOnly SilverColor As Color = Color.FromArgb(192, 192, 192)
    Private Shared ReadOnly MutedColor As Color = Color.FromArgb(145, 145, 145)
    Private Shared ReadOnly InputColor As Color = Color.FromArgb(40, 40, 40)
    Private Shared ReadOnly AccentColor As Color = Color.FromArgb(62, 148, 255)
    Private Shared ReadOnly GoodColor As Color = Color.FromArgb(154, 205, 50)

    Private _hostPanel As Panel
    Private _nativeForm As Form
    Private _nativeType As Type
    Private _runner As NativeQualityRunner
    Private _gpuCombo As ModernComboBox
    Private _gpuHint As Label
    Private _refreshButton As ModernButton
    Private _loaded As Boolean
    Private _refreshing As Boolean
    Private ReadOnly _backendChecked As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
    Private ReadOnly _backendReady As New Dictionary(Of String, Boolean)(StringComparer.OrdinalIgnoreCase)
    Private ReadOnly _backendErrors As New Dictionary(Of String, String)(StringComparer.OrdinalIgnoreCase)
    Private ReadOnly _backendDevices As New Dictionary(Of String, String)(StringComparer.OrdinalIgnoreCase)

    Public Sub New()
        InitializeUi()
    End Sub

    Private Sub InitializeUi()
        SuspendLayout()
        Dock = DockStyle.Fill
        BackColor = BgColor
        ForeColor = TextColor
        Font = New Font("Microsoft YaHei UI", 9.5F)
        AutoScaleMode = AutoScaleMode.None

        Dim root As New TableLayoutPanel With {
            .Dock = DockStyle.Fill,
            .ColumnCount = 1,
            .RowCount = 2,
            .BackColor = BgColor,
            .Padding = New Padding(0),
            .Margin = New Padding(0)
        }
        root.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 100))
        root.RowStyles.Add(New RowStyle(SizeType.Absolute, 52))
        root.RowStyles.Add(New RowStyle(SizeType.Percent, 100))

        Dim gpuRow As New TableLayoutPanel With {
            .Dock = DockStyle.Fill,
            .ColumnCount = 4,
            .RowCount = 1,
            .BackColor = BgColor,
            .Padding = New Padding(20, 8, 20, 8),
            .Margin = New Padding(0)
        }
        gpuRow.ColumnStyles.Add(New ColumnStyle(SizeType.Absolute, 132))
        gpuRow.ColumnStyles.Add(New ColumnStyle(SizeType.Absolute, 168))
        gpuRow.ColumnStyles.Add(New ColumnStyle(SizeType.Absolute, 92))
        gpuRow.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 100))

        Dim label As New Label With {
            .Text = "VMAFx GPU",
            .ForeColor = SilverColor,
            .BackColor = Color.Transparent,
            .TextAlign = ContentAlignment.MiddleRight,
            .Dock = DockStyle.Fill,
            .AutoSize = False,
            .Margin = New Padding(0, 0, 8, 0)
        }
        _gpuCombo = New ModernComboBox With {
            .Dock = DockStyle.Fill,
            .BackColor1 = InputColor,
            .BorderRadius = 10,
            .BorderSize = 0,
            .ForeColor = TextColor,
            .Font = New Font("Microsoft YaHei UI", 9.0F),
            .Margin = New Padding(0, 2, 8, 2),
            .Padding = New Padding(10, 0, 10, 0),
            .DropDownBackdropMode = LakeUI.PopupBackdropMode.Auto,
            .DropDownMode = ModernComboBox.DropDownDisplayMode.Overlay,
            .DropDownPadding = New Padding(10),
            .DropDownItemHeight = 32
        }
        _gpuCombo.Items.AddRange({"自动", "CPU", "NVIDIA CUDA", "Intel SYCL", "AMD HIP"})
        _gpuCombo.SelectedIndex = 0
        AddHandler _gpuCombo.SelectedIndexChanged, AddressOf GpuSelectionChanged

        _refreshButton = New ModernButton With {
            .Text = "检测",
            .Dock = DockStyle.Fill,
            .Height = 32,
            .BackColor1 = InputColor,
            .ForeColor = TextColor,
            .BorderSize = 0,
            .BorderRadius = 10,
            .Font = New Font("Microsoft YaHei UI", 9.0F),
            .Cursor = Cursors.Hand,
            .Margin = New Padding(0, 2, 8, 2)
        }
        _refreshButton.HoverBackColor1 = Color.FromArgb(60, 220, 220, 220)
        _refreshButton.PressedBackColor1 = Color.FromArgb(80, 220, 220, 220)
        AddHandler _refreshButton.Click, AddressOf RefreshCudaClicked

        _gpuHint = New Label With {
            .Text = "正在等待 VMAFx 评测页…",
            .ForeColor = MutedColor,
            .BackColor = Color.Transparent,
            .TextAlign = ContentAlignment.MiddleLeft,
            .Dock = DockStyle.Fill,
            .AutoEllipsis = True,
            .Margin = New Padding(0)
        }

        gpuRow.Controls.Add(label, 0, 0)
        gpuRow.Controls.Add(_gpuCombo, 1, 0)
        gpuRow.Controls.Add(_refreshButton, 2, 0)
        gpuRow.Controls.Add(_gpuHint, 3, 0)

        _hostPanel = New Panel With {
            .Dock = DockStyle.Fill,
            .BackColor = BgColor,
            .Margin = New Padding(0)
        }

        root.Controls.Add(gpuRow, 0, 0)
        root.Controls.Add(_hostPanel, 0, 1)
        Controls.Add(root)
        ResumeLayout(False)
    End Sub

    Protected Overrides Sub OnLoad(e As EventArgs)
        MyBase.OnLoad(e)
        If _loaded Then Return
        _loaded = True
        EmbedNativeForm()
    End Sub

    Private Sub EmbedNativeForm()
        _nativeType = FindNativeFormType()
        If _nativeType Is Nothing Then
            ShowEmbedError("当前 FFmpegFreeUI 中没有找到原生质量评测页。" & Environment.NewLine &
                           "请确认宿主版本包含 Form_v6_集成工具_质量评测。")
            Return
        End If

        Try
            Dim form = TryCast(Activator.CreateInstance(_nativeType), Form)
            If form Is Nothing Then
                ShowEmbedError("原生质量评测页构造失败：未返回 Form。")
                Return
            End If

            form.TopLevel = False
            form.FormBorderStyle = FormBorderStyle.None
            form.ShowInTaskbar = False
            form.StartPosition = FormStartPosition.Manual
            form.Dock = DockStyle.Fill
            form.MinimumSize = Size.Empty
            _nativeForm = form
            _hostPanel.Controls.Add(form)
            form.Show()

            _runner = New NativeQualityRunner(form, Function() _gpuCombo.SelectedIndex,
                                              Function(backend) BackendReady(backend),
                                              AddressOf SetHint)
            _runner.Attach()

            _gpuHint.Text = "VMAFx 评分器已接管原生评测入口；正在检测 GPU 后端…"
            _gpuHint.ForeColor = MutedColor
            BeginInvoke(New Action(AddressOf StartInitialBackendRefresh))
        Catch ex As Exception
            ShowEmbedError("原生质量评测页嵌入失败：" & ex.ToString())
        End Try
    End Sub

    Private Sub StartInitialBackendRefresh()
        Dim ignored = RefreshBackendStatusAsync()
    End Sub

    Private Sub SetHint(text As String, color As Color)
        If IsDisposed Then Return
        If InvokeRequired Then
            BeginInvoke(New Action(Sub() SetHint(text, color)))
            Return
        End If
        _gpuHint.Text = text
        _gpuHint.ForeColor = color
    End Sub

    Private Shared Function FindNativeFormType() As Type
        For Each assembly In AppDomain.CurrentDomain.GetAssemblies()
            Try
                For Each type In assembly.GetTypes()
                    If type IsNot Nothing AndAlso type.Name = "Form_v6_集成工具_质量评测" AndAlso
                       GetType(Form).IsAssignableFrom(type) Then
                        Return type
                    End If
                Next
            Catch ex As ReflectionTypeLoadException
                For Each type In ex.Types
                    If type IsNot Nothing AndAlso type.Name = "Form_v6_集成工具_质量评测" AndAlso
                       GetType(Form).IsAssignableFrom(type) Then
                        Return type
                    End If
                Next
            Catch
            End Try
        Next
        Return Nothing
    End Function

    Private Sub ShowEmbedError(message As String)
        _hostPanel.Controls.Clear()
        _hostPanel.Controls.Add(New Label With {
            .Dock = DockStyle.Fill,
            .Text = message,
            .ForeColor = Color.IndianRed,
            .BackColor = BgColor,
            .Padding = New Padding(20),
            .TextAlign = ContentAlignment.TopLeft
        })
        _gpuHint.Text = "原生评测页不可用"
        _gpuHint.ForeColor = Color.IndianRed
        _gpuCombo.Enabled = False
        _refreshButton.Enabled = False
    End Sub

    Private Sub RefreshCudaClicked(sender As Object, e As EventArgs)
        Dim ignored = RefreshBackendStatusAsync()
    End Sub

    Private Async Function RefreshBackendStatusAsync() As Task
        If _nativeForm Is Nothing OrElse _refreshing Then Return
        _refreshing = True
        _refreshButton.Enabled = False
        _gpuCombo.Enabled = False
        _gpuHint.Text = "正在检测 VMAFx GPU 评分器…"
        _gpuHint.ForeColor = MutedColor
        Try
            Await Task.Yield()
            _backendChecked.Clear()
            _backendReady.Clear()
            _backendErrors.Clear()
            _backendDevices.Clear()
            For Each backend In {ScorerRun.BackendCuda, ScorerRun.BackendSycl, ScorerRun.BackendHip}
                If Not ScorerRun.BackendScorerAvailable(backend) Then
                    _backendChecked.Add(backend)
                    _backendReady(backend) = False
                    _backendErrors(backend) = "未安装 " & BackendLabel(backend) & " 评分器"
                    Continue For
                End If
                Dim device As String = ""
                Dim err As String = ""
                Dim ok = ScorerRun.CheckBackend(backend, device, err)
                _backendChecked.Add(backend)
                _backendReady(backend) = ok
                _backendErrors(backend) = err
                _backendDevices(backend) = device
            Next
            UpdateBackendHint()
        Finally
            _refreshing = False
            _refreshButton.Enabled = True
            _gpuCombo.Enabled = True
        End Try
    End Function

    Private Sub UpdateBackendHint()
        Dim selected = SelectedGpuBackend()
        If selected = ScorerRun.BackendCpu Then
            _gpuHint.Text = "已选择 VMAFx CPU 评分器。"
            _gpuHint.ForeColor = MutedColor
            Return
        End If

        If selected <> "" Then
            If Not ScorerRun.BackendScorerAvailable(selected) Then
                _gpuHint.Text = "未安装 " & BackendLabel(selected) & " 评分器。"
                _gpuHint.ForeColor = Color.IndianRed
            ElseIf _backendChecked.Contains(selected) AndAlso Not _backendReady(selected) Then
                _gpuHint.Text = BackendLabel(selected) & " 初始化失败：" & FirstLine(_backendErrors(selected))
                _gpuHint.ForeColor = Color.IndianRed
            Else
                Dim detail = ""
                _backendDevices.TryGetValue(selected, detail)
                _gpuHint.Text = "已选择 VMAFx " & BackendStatusLabel(selected) & " 评分器" &
                                If(String.IsNullOrWhiteSpace(detail), "", " · " & detail)
                _gpuHint.ForeColor = GoodColor
            End If
            Return
        End If

        Dim readyBackend = FirstReadyBackend()
        If readyBackend = "" Then
            _gpuHint.Text = "未检测到可用的 VMAFx GPU 评分器，自动模式使用 CPU 评分器。"
            _gpuHint.ForeColor = MutedColor
        Else
            Dim device = ""
            _backendDevices.TryGetValue(readyBackend, device)
            _gpuHint.Text = "自动模式：" & BackendStatusLabel(readyBackend) &
                            If(String.IsNullOrWhiteSpace(device), "", " · " & device)
            _gpuHint.ForeColor = GoodColor
        End If
    End Sub

    Private Sub GpuSelectionChanged(sender As Object, e As EventArgs)
        If _nativeForm Is Nothing Then Return
        Dim selected = SelectedGpuBackend()
        If selected <> "" AndAlso _backendChecked.Contains(selected) AndAlso Not _backendReady(selected) Then
            If Not ScorerRun.BackendScorerAvailable(selected) Then
                ' Keep the requested backend visible so the missing runtime is
                ' not silently replaced by "自动"; scoring falls back to CPU.
                _gpuHint.Text = "未安装 " & BackendLabel(selected) & " 评分器；评测将回退 CPU。"
                _gpuHint.ForeColor = Color.IndianRed
                Return
            End If
            _gpuHint.Text = BackendLabel(selected) & " 初始化失败：" & FirstLine(_backendErrors(selected))
            _gpuHint.ForeColor = Color.IndianRed
            _gpuCombo.SelectedIndex = 0
            Return
        End If
        UpdateBackendHint()
    End Sub

    Private Function SelectedGpuBackend() As String
        Select Case _gpuCombo.SelectedIndex
            Case 1
                Return ScorerRun.BackendCpu
            Case 2
                Return ScorerRun.BackendCuda
            Case 3
                Return ScorerRun.BackendSycl
            Case 4
                Return ScorerRun.BackendHip
            Case Else
                Return ""
        End Select
    End Function

    Private Function BackendReady(backend As String) As Boolean
        If String.IsNullOrWhiteSpace(backend) Then Return False
        Return _backendChecked.Contains(backend) AndAlso _backendReady(backend)
    End Function

    Private Function FirstReadyBackend() As String
        For Each backend In {ScorerRun.BackendCuda, ScorerRun.BackendSycl, ScorerRun.BackendHip}
            If BackendReady(backend) Then Return backend
        Next
        Return ""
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

    Private Shared Function BackendStatusLabel(backend As String) As String
        If String.Equals(backend, ScorerRun.BackendCuda, StringComparison.OrdinalIgnoreCase) AndAlso
           String.Equals(ScorerRun.ScorerPathFor(backend), ScorerRun.ZeroCopyScorerPath,
                         StringComparison.OrdinalIgnoreCase) Then
            Return "零拷贝 CUDA"
        End If
        Return BackendLabel(backend)
    End Function

    Private Shared Function FirstLine(text As String) As String
        If String.IsNullOrWhiteSpace(text) Then Return "未知错误"
        Return text.Split({vbCrLf, vbLf}, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()
    End Function


    Protected Overrides Sub Dispose(disposing As Boolean)
        If disposing Then
            Try
                _runner?.Cancel()
            Catch
            End Try
            _runner = Nothing
            If _nativeForm IsNot Nothing AndAlso Not _nativeForm.IsDisposed Then
                Try
                    _nativeForm.Dispose()
                Catch
                End Try
                _nativeForm = Nothing
            End If
        End If
        MyBase.Dispose(disposing)
    End Sub
End Class
