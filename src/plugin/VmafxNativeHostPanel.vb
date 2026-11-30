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
    Private _cudaChecked As Boolean
    Private _cudaOk As Boolean
    Private _cudaError As String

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
        _gpuCombo.Items.AddRange({"自动", "CPU", "CUDA"})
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
                                              Function() If(_cudaChecked, _cudaOk, ScorerRun.CudaScorerAvailable),
                                              AddressOf SetHint)
            _runner.Attach()

            _gpuHint.Text = "VMAFx 评分器已接管原生评测入口；正在检测 CUDA…"
            _gpuHint.ForeColor = MutedColor
            BeginInvoke(New Action(AddressOf StartInitialCudaRefresh))
        Catch ex As Exception
            ShowEmbedError("原生质量评测页嵌入失败：" & ex.ToString())
        End Try
    End Sub

    Private Sub StartInitialCudaRefresh()
        Dim ignored = RefreshCudaStatusAsync()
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
        Dim ignored = RefreshCudaStatusAsync()
    End Sub

    Private Async Function RefreshCudaStatusAsync() As Task
        If _nativeForm Is Nothing OrElse _refreshing Then Return
        _refreshing = True
        _refreshButton.Enabled = False
        _gpuHint.Text = "正在检测 VMAFx CUDA 评分器…"
        _gpuHint.ForeColor = MutedColor
        Try
            Await Task.Yield()
            Dim err As String = ""
            _cudaOk = ScorerRun.CheckCuda(err)
            _cudaError = err
            _cudaChecked = True
            UpdateCudaHint()
        Finally
            _refreshing = False
            _refreshButton.Enabled = True
        End Try
    End Function

    Private Sub UpdateCudaHint()
        Dim fileReady = ScorerRun.CudaScorerAvailable
        If _gpuCombo.SelectedIndex = 2 AndAlso Not _cudaOk Then
            _gpuHint.Text = If(fileReady,
                "VMAFx CUDA 评分器初始化失败：" & FirstLine(_cudaError),
                "VMAFx CUDA 评分器未安装：需要 runtime\cuda\vmafx-score-cuda-zc.exe。")
            _gpuHint.ForeColor = Color.IndianRed
        ElseIf _cudaOk Then
            _runner?.UpdateModelHint()
        ElseIf fileReady AndAlso Not _cudaChecked Then
            _runner?.UpdateModelHint()
        Else
            _gpuHint.Text = "未检测到可用的 VMAFx CUDA 评分器，自动模式使用 CPU 评分器。"
            _gpuHint.ForeColor = MutedColor
        End If
    End Sub

    Private Sub GpuSelectionChanged(sender As Object, e As EventArgs)
        If _nativeForm Is Nothing Then Return
        If _gpuCombo.SelectedIndex = 2 AndAlso (Not ScorerRun.CudaScorerAvailable OrElse (_cudaChecked AndAlso Not _cudaOk)) Then
            _gpuHint.Text = If(Not ScorerRun.CudaScorerAvailable,
                "VMAFx CUDA 评分器未安装：需要 runtime\cuda\vmafx-score-cuda-zc.exe；当前使用 CPU 评分器。",
                "VMAFx CUDA 初始化失败：" & FirstLine(_cudaError))
            _gpuHint.ForeColor = Color.IndianRed
            _gpuCombo.SelectedIndex = 0
            Return
        End If

        Select Case _gpuCombo.SelectedIndex
            Case 1
                _gpuHint.Text = "已选择 VMAFx CPU 评分器。"
                _gpuHint.ForeColor = MutedColor
            Case 2
                _gpuHint.Text = "已选择 VMAFx CUDA 评分器。"
                _gpuHint.ForeColor = GoodColor
            Case Else
                UpdateCudaHint()
        End Select
        _runner?.UpdateModelHint()
    End Sub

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
