Imports System.Diagnostics
Imports System.Drawing
Imports System.Drawing.Drawing2D
Imports System.Globalization
Imports System.IO
Imports System.Linq
Imports System.Text
Imports System.Text.RegularExpressions
Imports System.Threading
Imports System.Threading.Tasks
Imports System.Windows.Forms
Imports LakeUI

Public Class HdrPreset
    Public Property Display As String
    Public Property Range As String
    Public Property Primaries As String
    Public Property Trc As String
    Public Property Matrix As String

    Public ReadOnly Property IsAuto As Boolean
        Get
            Return String.IsNullOrEmpty(Trc)
        End Get
    End Property

    Public Overrides Function ToString() As String
        Return Display
    End Function
End Class

''' <summary>
''' FFmpegFreeUI 的 VMAFx 评测页，控件全部复用 LakeUI，评分仍由外部 vmafx-score.exe 完成。
''' </summary>
Public Class VmafxLakePanel
    Inherits UserControl

    Private Shared ReadOnly BgColor As Color = Color.FromArgb(24, 24, 24)
    Private Shared ReadOnly PanelColor As Color = Color.FromArgb(36, 36, 36)
    Private Shared ReadOnly InputColor As Color = Color.FromArgb(46, 46, 46)
    Private Shared ReadOnly TextColor As Color = Color.FromArgb(235, 235, 235)
    Private Shared ReadOnly MutedColor As Color = Color.FromArgb(168, 168, 168)
    Private Shared ReadOnly AccentColor As Color = Color.FromArgb(62, 148, 255)
    Private Shared ReadOnly GridColor As Color = Color.FromArgb(60, 60, 60)

    Private _models As New List(Of ModelInfo)
    Private ReadOnly _hdrPresets As New List(Of HdrPreset)
    Private _run As ScorerRun
    Private _result As VmafxResult
    Private _usedModel As ModelInfo
    Private _refProbe As ProbeInfo
    Private _distProbe As ProbeInfo
    Private _outputJson As String
    Private _lastResultDir As String
    Private _running As Boolean
    Private _loaded As Boolean
    Private _probeVersion As Integer

    Private txtRef As TextBox
    Private txtDist As TextBox
    Private btnRef As Button
    Private btnDist As Button
    Private cboModel As ComboBox
    Private btnRefresh As Button
    Private lblProbe As Label

    Private txtTrimStart As TextBox
    Private txtTrimDuration As TextBox
    Private txtScale As TextBox
    Private numThreads As NumericUpDown
    Private numSubsample As NumericUpDown
    Private cboHdr As ComboBox
    Private lblHint As Label

    ' 加速后端选择
    Private cboBackend As ComboBox
    Private cboDevice As ComboBox
    Private btnDetect As Button
    Private _selectedBackend As String = ScorerRun.BackendCpu
    Private _selectedDeviceIndex As Integer = 0
    Private _hwaccelAuto As Boolean = False   ' 核显低负载模式：--hwaccel auto（qsv→d3d11va→软解 自动回退）

    Private btnRun As ModernButton
    Private btnCancel As ModernButton
    Private btnOpen As ModernButton
    Private progress As ExcellentProgressBar
    Private lblStatus As Label

    Private tabs As ModernTabControl
    Private lblMean As Label
    Private lblMin As Label
    Private lblMax As Label
    Private lblFrames As Label
    Private chart As Ultra2DChart
    Private grid As UltraDetailListView
    Private btnExport As ModernButton
    Private logBox As TextBox

    Public Sub New()
        InitializeUi()
    End Sub

    Private Sub InitializeUi()
        SuspendLayout()
        Dock = DockStyle.Fill
        BackColor = BgColor
        ForeColor = TextColor
        Font = New Font("Microsoft YaHei UI", 9.0F, FontStyle.Regular, GraphicsUnit.Point)
        AutoScaleMode = AutoScaleMode.None

        Dim root As New TableLayoutPanel With {
            .Dock = DockStyle.Fill,
            .ColumnCount = 1,
            .RowCount = 4,
            .BackColor = BgColor,
            .Padding = New Padding(12, 10, 130, 10)
        }
        root.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 100))
        root.RowStyles.Add(New RowStyle(SizeType.Absolute, 166))
        root.RowStyles.Add(New RowStyle(SizeType.Absolute, 122))
        root.RowStyles.Add(New RowStyle(SizeType.Absolute, 72))
        root.RowStyles.Add(New RowStyle(SizeType.Percent, 100))

        root.Controls.Add(BuildInputSection(), 0, 0)
        root.Controls.Add(BuildOptionsSection(), 0, 1)
        root.Controls.Add(BuildActionPanel(), 0, 2)
        root.Controls.Add(BuildResultsTabs(), 0, 3)
        Controls.Add(root)
        ResumeLayout(False)
    End Sub

    Private Function MakeSection(height As Integer) As Panel
        Dim p As New Panel With {
            .Dock = DockStyle.Fill,
            .BackColor = PanelColor,
            .Padding = New Padding(12, 6, 12, 8),
            .Margin = New Padding(0, 0, 0, 8)
        }
        AddHandler p.Paint, Sub(s, e)
                                Dim g = e.Graphics
                                g.SmoothingMode = SmoothingMode.AntiAlias
                                Dim r As New Rectangle(0, 0, p.Width - 1, p.Height - 1)
                                Using path As New GraphicsPath()
                                    Dim d As Integer = 12
                                    path.AddArc(r.X, r.Y, d, d, 180, 90)
                                    path.AddArc(r.Right - d, r.Y, d, d, 270, 90)
                                    path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90)
                                    path.AddArc(r.X, r.Bottom - d, d, d, 90, 90)
                                    path.CloseFigure()
                                    Using pen As New Pen(GridColor, 1)
                                        g.DrawPath(pen, path)
                                    End Using
                                End Using
                            End Sub
        Return p
    End Function

    Private Shared Function MakeSectionTitle(text As String, columns As Integer) As Label
        Dim l As New Label With {
            .Text = text,
            .Dock = DockStyle.None,
            .ForeColor = TextColor,
            .BackColor = Color.Transparent,
            .Font = New Font("Microsoft YaHei UI", 9.5F, FontStyle.Bold),
            .TextAlign = ContentAlignment.MiddleLeft,
            .Margin = New Padding(0, 0, 0, 2)
        }
        Return l
    End Function

    Private Shared Function MakeAbsLabel(text As String, Optional color As Color = Nothing) As Label
        Dim l = MakeLabel(text, color)
        l.Dock = DockStyle.None
        l.AutoEllipsis = True
        Return l
    End Function

    Private Function BuildInputSection() As Panel
        Dim p = MakeSection(200)
        p.Size = New Size(1000, 200)

        ' 加速后端选择行
        cboBackend = MakeCombo()
        cboBackend.Items.Add("无（CPU）")
        cboBackend.Items.Add("N卡（NVIDIA CUDA）")
        cboBackend.Items.Add("A卡（AMD HIP）")
        cboBackend.Items.Add("I卡（Intel SYCL）")
        cboBackend.Items.Add("核显低负载（Intel 硬解 + CPU 计算）")
        cboBackend.SelectedIndex = 0

        cboDevice = MakeCombo()
        cboDevice.Enabled = False

        btnDetect = MakeFlatButton("检测")
        btnDetect.Width = 96

        Dim lBackend = MakeAbsLabel("加速后端")
        lBackend.SetBounds(12, 36, 90, 26)
        p.Controls.Add(lBackend)
        cboBackend.SetBounds(110, 32, 200, 28)
        p.Controls.Add(cboBackend)

        Dim lDevice = MakeAbsLabel("显卡")
        lDevice.SetBounds(320, 36, 60, 26)
        p.Controls.Add(lDevice)
        cboDevice.SetBounds(390, 32, 260, 28)
        p.Controls.Add(cboDevice)

        btnDetect.SetBounds(760, 32, 96, 28)
        p.Controls.Add(btnDetect)

        AddHandler cboBackend.SelectedIndexChanged, AddressOf BackendChanged
        AddHandler btnDetect.Click, AddressOf DetectDevices

        txtRef = MakeTextBox()
        txtDist = MakeTextBox()
        btnRef = MakeFlatButton("浏览…")
        btnDist = MakeFlatButton("浏览…")
        cboModel = MakeCombo()
        btnRefresh = MakeFlatButton("刷新模型")
        btnRefresh.Width = 100
        lblProbe = MakeAbsLabel("尚未读取媒体信息", MutedColor)
        lblProbe.AutoEllipsis = True

        Dim inputTitle = MakeSectionTitle(" 输入与模型 ", 3)
        inputTitle.SetBounds(12, 70, 320, 22)
        p.Controls.Add(inputTitle)

        Dim lRef = MakeAbsLabel("参考视频")
        lRef.SetBounds(12, 72, 90, 26)
        p.Controls.Add(lRef)
        txtRef.SetBounds(110, 68, 640, 28)
        p.Controls.Add(txtRef)
        btnRef.SetBounds(760, 68, 96, 28)
        p.Controls.Add(btnRef)
        btnRef.BringToFront()

        Dim lDist = MakeAbsLabel("失真视频")
        lDist.SetBounds(12, 102, 90, 26)
        p.Controls.Add(lDist)
        txtDist.SetBounds(110, 98, 640, 28)
        p.Controls.Add(txtDist)
        btnDist.SetBounds(760, 98, 96, 28)
        p.Controls.Add(btnDist)
        btnDist.BringToFront()

        Dim lModel = MakeAbsLabel("评分模型")
        lModel.SetBounds(12, 132, 90, 26)
        p.Controls.Add(lModel)
        cboModel.SetBounds(110, 128, 640, 28)
        p.Controls.Add(cboModel)
        btnRefresh.SetBounds(760, 128, 96, 28)
        p.Controls.Add(btnRefresh)
        btnRefresh.BringToFront()

        lblProbe.SetBounds(12, 162, 820, 28)
        lblProbe.Anchor = AnchorStyles.Top Or AnchorStyles.Left Or AnchorStyles.Right
        p.Controls.Add(lblProbe)

        AddHandler btnRef.Click, AddressOf BrowseRef
        AddHandler btnDist.Click, AddressOf BrowseDist
        AddHandler txtRef.Leave, AddressOf ProbeInputs
        AddHandler txtDist.Leave, AddressOf ProbeInputs
        AddHandler btnRefresh.Click, AddressOf RefreshModels
        AddHandler cboModel.SelectedIndexChanged, AddressOf ModelChanged

        Return p
    End Function

    Private Function BuildOptionsSection() As Panel
        Dim p = MakeSection(122)
        p.Size = New Size(1000, 122)

        txtTrimStart = MakeTextBox()
        txtTrimStart.Text = "0"
        txtTrimDuration = MakeTextBox()
        txtScale = MakeTextBox()
        numThreads = MakeNumeric(0, 128, 0)
        numSubsample = MakeNumeric(0, 16, 0)
        cboHdr = MakeCombo()

        _hdrPresets.Add(New HdrPreset With {.Display = "自动（读取容器元数据）"})
        _hdrPresets.Add(New HdrPreset With {
            .Display = "PQ / BT.2020 / TV / BT.2020nc",
            .Range = "limited", .Primaries = "bt2020", .Trc = "pq", .Matrix = "bt2020nc"
        })
        _hdrPresets.Add(New HdrPreset With {
            .Display = "HLG / BT.2020 / TV / BT.2020nc（无 HDR 模型）",
            .Range = "limited", .Primaries = "bt2020", .Trc = "arib-std-b67", .Matrix = "bt2020nc"
        })
        _hdrPresets.Add(New HdrPreset With {
            .Display = "SDR / BT.709 / TV / BT.709",
            .Range = "limited", .Primaries = "bt709", .Trc = "bt709", .Matrix = "bt709"
        })
        For Each preset In _hdrPresets
            cboHdr.Items.Add(preset.Display)
        Next
        cboHdr.SelectedIndex = 0

        lblHint = MakeAbsLabel("AUTO 同 3FUI 6.6.5：≥3840 为 4K，≥48fps 优先 HFR；4K 优先 1.5H，非4K 3H；只看容器 HDR 标记。", MutedColor)
        lblHint.AutoEllipsis = False

        Dim optionsTitle = MakeSectionTitle(" 评测参数 ", 8)
        optionsTitle.SetBounds(12, 8, 320, 22)
        p.Controls.Add(optionsTitle)

        Dim lTrimStart = MakeAbsLabel("裁剪开始")
        lTrimStart.SetBounds(12, 36, 90, 26)
        p.Controls.Add(lTrimStart)
        txtTrimStart.SetBounds(106, 32, 100, 28)
        p.Controls.Add(txtTrimStart)

        Dim lTrimDuration = MakeAbsLabel("裁剪时长")
        lTrimDuration.SetBounds(220, 36, 90, 26)
        p.Controls.Add(lTrimDuration)
        txtTrimDuration.SetBounds(314, 32, 100, 28)
        p.Controls.Add(txtTrimDuration)

        Dim lScale = MakeAbsLabel("缩放")
        lScale.SetBounds(400, 36, 60, 26)
        p.Controls.Add(lScale)
        txtScale.SetBounds(460, 32, 90, 28)
        p.Controls.Add(txtScale)

        Dim lHdr = MakeAbsLabel("HDR")
        lHdr.SetBounds(585, 36, 60, 26)
        p.Controls.Add(lHdr)
        cboHdr.SetBounds(650, 32, 200, 28)
        p.Controls.Add(cboHdr)

        Dim lThreads = MakeAbsLabel("线程")
        lThreads.SetBounds(12, 72, 90, 26)
        p.Controls.Add(lThreads)
        numThreads.SetBounds(106, 68, 100, 28)
        p.Controls.Add(numThreads)

        Dim lSubsample = MakeAbsLabel("子采样")
        lSubsample.SetBounds(220, 72, 90, 26)
        p.Controls.Add(lSubsample)
        numSubsample.SetBounds(314, 68, 100, 28)
        p.Controls.Add(numSubsample)

        Dim lHint = MakeAbsLabel("说明")
        lHint.SetBounds(428, 72, 60, 26)
        p.Controls.Add(lHint)
        lblHint.SetBounds(492, 62, 470, 50)
        p.Controls.Add(lblHint)

        Return p
    End Function

    Private Function BuildActionPanel() As TableLayoutPanel
        Dim p As New TableLayoutPanel With {
            .Dock = DockStyle.Fill,
            .ColumnCount = 2,
            .RowCount = 2,
            .BackColor = BgColor,
            .Margin = New Padding(0, 0, 0, 8)
        }
        p.ColumnStyles.Add(New ColumnStyle(SizeType.Absolute, 430))
        p.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 100))
        p.RowStyles.Add(New RowStyle(SizeType.Absolute, 36))
        p.RowStyles.Add(New RowStyle(SizeType.Absolute, 26))

        Dim flow As New FlowLayoutPanel With {
            .Dock = DockStyle.Fill,
            .FlowDirection = FlowDirection.LeftToRight,
            .WrapContents = False,
            .BackColor = Color.Transparent,
            .Margin = New Padding(0)
        }
        btnRun = MakeButton("开始评测", True)
        btnRun.Width = 120
        btnCancel = MakeButton("取消", False)
        btnCancel.Width = 88
        btnCancel.Enabled = False
        btnOpen = MakeButton("打开结果目录", False)
        btnOpen.Width = 120
        flow.Controls.Add(btnRun)
        flow.Controls.Add(btnCancel)
        flow.Controls.Add(btnOpen)

        progress = New ExcellentProgressBar With {
            .Dock = DockStyle.Fill,
            .Minimum = 0,
            .Maximum = 100,
            .Value = 0,
            .TrackColor = Color.FromArgb(48, 48, 48),
            .FillColor = AccentColor,
            .FillGradientColor = Color.FromArgb(100, 180, 255),
            .BorderRadius = 4,
            .Margin = New Padding(0, 4, 10, 4)
        }
        lblStatus = MakeLabel("就绪", MutedColor)
        lblStatus.Dock = DockStyle.Fill

        p.Controls.Add(flow, 0, 0)
        p.SetColumnSpan(flow, 2)
        p.Controls.Add(progress, 0, 1)
        p.Controls.Add(lblStatus, 1, 1)

        AddHandler btnRun.Click, AddressOf RunScore
        AddHandler btnCancel.Click, AddressOf CancelScore
        AddHandler btnOpen.Click, AddressOf OpenResultDir
        Return p
    End Function

    Private Function BuildResultsTabs() As ModernTabControl
        tabs = New ModernTabControl With {
            .Dock = DockStyle.Fill,
            .TabStripHeight = 38,
            .TabStripBackColor = PanelColor,
            .ContentBackColor = BgColor,
            .TabItemSelectedBackColor = InputColor,
            .TabItemHoverBackColor = Color.FromArgb(52, 52, 52),
            .TabItemForeColor = MutedColor,
            .TabItemSelectedForeColor = TextColor,
            .IndicatorColor = AccentColor,
            .TabItemBorderRadius = 6,
            .TabItemTextPadding = 16,
            .TabSizingMode = ModernTabControl.TabSizingEnum.AutoWidth,
            .TabAlignment = ModernTabControl.TabAlignmentEnum.Left
        }

        Dim summaryPanel As New TableLayoutPanel With {
            .Dock = DockStyle.Fill,
            .ColumnCount = 1,
            .RowCount = 2,
            .BackColor = BgColor,
            .Padding = New Padding(8)
        }
        summaryPanel.RowStyles.Add(New RowStyle(SizeType.Absolute, 54))
        summaryPanel.RowStyles.Add(New RowStyle(SizeType.Percent, 100))

        Dim summaryRow As New TableLayoutPanel With {
            .Dock = DockStyle.Fill,
            .ColumnCount = 8,
            .RowCount = 1,
            .BackColor = Color.Transparent
        }
        For Each w In {70, 140, 70, 90, 70, 90, 70, 70}
            summaryRow.ColumnStyles.Add(New ColumnStyle(SizeType.Absolute, w))
        Next
        lblMean = MakeValueLabel("—", 18.0F, AccentColor)
        lblMin = MakeValueLabel("—", 11.0F, TextColor)
        lblMax = MakeValueLabel("—", 11.0F, TextColor)
        lblFrames = MakeValueLabel("—", 11.0F, TextColor)
        summaryRow.Controls.Add(MakeLabel("平均分"), 0, 0)
        summaryRow.Controls.Add(lblMean, 1, 0)
        summaryRow.Controls.Add(MakeLabel("最低"), 2, 0)
        summaryRow.Controls.Add(lblMin, 3, 0)
        summaryRow.Controls.Add(MakeLabel("最高"), 4, 0)
        summaryRow.Controls.Add(lblMax, 5, 0)
        summaryRow.Controls.Add(MakeLabel("帧数"), 6, 0)
        summaryRow.Controls.Add(lblFrames, 7, 0)

        chart = New Ultra2DChart With {
            .Dock = DockStyle.Fill,
            .BackColor = Color.FromArgb(22, 22, 22),
            .Margin = New Padding(0, 4, 0, 0),
            .ShowTitle = False,
            .LegendPosition = Ultra2DChart.LegendPositionEnum.None,
            .GridLineColor = Color.FromArgb(48, 48, 48),
            .AxisLineColor = Color.FromArgb(90, 90, 90),
            .AxisLabelColor = Color.FromArgb(150, 150, 150),
            .YAxisLabelFormat = "0",
            .YAxisRangeMode = Ultra2DChart.AxisRangeModeEnum.Fixed,
            .YAxisMinimum = 0,
            .YAxisMaximum = 100
        }

        summaryPanel.Controls.Add(summaryRow, 0, 0)
        summaryPanel.Controls.Add(chart, 0, 1)

        Dim framesPanel As New TableLayoutPanel With {
            .Dock = DockStyle.Fill,
            .ColumnCount = 1,
            .RowCount = 2,
            .BackColor = BgColor,
            .Padding = New Padding(8)
        }
        framesPanel.RowStyles.Add(New RowStyle(SizeType.Absolute, 34))
        framesPanel.RowStyles.Add(New RowStyle(SizeType.Percent, 100))

        Dim frameTop As New FlowLayoutPanel With {
            .Dock = DockStyle.Fill,
            .FlowDirection = FlowDirection.LeftToRight,
            .WrapContents = False,
            .BackColor = Color.Transparent
        }
        btnExport = MakeButton("导出 CSV", False)
        btnExport.Width = 100
        btnExport.Enabled = False
        Dim frameHint As New Label With {
            .Text = "逐帧分数；CSV 为 UTF-8。",
            .ForeColor = MutedColor,
            .BackColor = Color.Transparent,
            .AutoSize = False,
            .Width = 300,
            .TextAlign = ContentAlignment.MiddleLeft
        }
        frameTop.Controls.Add(btnExport)
        frameTop.Controls.Add(frameHint)

        grid = New UltraDetailListView With {
            .Dock = DockStyle.Fill,
            .BorderColor = GridColor,
            .BorderSize = 1,
            .BorderRadius = 6,
            .BackgroundColor = Color.FromArgb(24, 24, 24),
            .HeaderBackColor = PanelColor,
            .HeaderForeColor = TextColor,
            .HeaderBorderColor = GridColor,
            .ItemForeColor = TextColor,
            .ItemHoverBackColor = Color.FromArgb(42, 42, 42),
            .ItemSelectedBackColor = Color.FromArgb(58, 58, 58),
            .HeaderHeight = 30
        }
        grid.Columns.Add(New UltraDetailListView.ListColumn("帧", 100))
        grid.Columns.Add(New UltraDetailListView.ListColumn("VMAF", 140))

        framesPanel.Controls.Add(frameTop, 0, 0)
        framesPanel.Controls.Add(grid, 0, 1)

        Dim logPanel As New TableLayoutPanel With {
            .Dock = DockStyle.Fill,
            .ColumnCount = 1,
            .RowCount = 1,
            .BackColor = BgColor,
            .Padding = New Padding(8)
        }
        logBox = MakeTextBox()
        logBox.MultiLine = True
        logBox.ReadOnly = True
        logBox.Dock = DockStyle.Fill
        logBox.ScrollBars = ScrollBars.Vertical
        logBox.Font = New Font("Consolas", 9.0F)
        logPanel.Controls.Add(logBox, 0, 0)

        Dim tabSummary As New ModernTabControl.ModernTab("汇总")
        Dim tabFrames As New ModernTabControl.ModernTab("逐帧")
        Dim tabLog As New ModernTabControl.ModernTab("日志")
        tabs.Items.Add(tabSummary)
        tabs.Items.Add(tabFrames)
        tabs.Items.Add(tabLog)
        tabSummary.BoundControl = summaryPanel
        tabFrames.BoundControl = framesPanel
        tabLog.BoundControl = logPanel
        tabs.SelectedIndex = 0

        AddHandler btnExport.Click, AddressOf ExportCsv
        Return tabs
    End Function

    Private Shared Function MakeLabel(text As String, Optional color As Color = Nothing) As Label
        Return New Label With {
            .Text = text,
            .ForeColor = If(color = Color.Empty, TextColor, color),
            .BackColor = Color.Transparent,
            .AutoSize = False,
            .Dock = DockStyle.Fill,
            .TextAlign = ContentAlignment.MiddleLeft,
            .Margin = New Padding(0, 0, 6, 0)
        }
    End Function

    Private Shared Function MakeValueLabel(text As String, size As Single, color As Color) As Label
        Return New Label With {
            .Text = text,
            .ForeColor = color,
            .BackColor = Color.Transparent,
            .AutoSize = False,
            .Dock = DockStyle.Fill,
            .TextAlign = ContentAlignment.MiddleLeft,
            .Font = New Font("Microsoft YaHei UI", size, FontStyle.Bold),
            .Margin = New Padding(0)
        }
    End Function

    Private Shared Function MakeTextBox() As TextBox
        Return New TextBox With {
            .Dock = DockStyle.None,
            .BackColor = InputColor,
            .ForeColor = TextColor,
            .BorderStyle = BorderStyle.FixedSingle,
            .Font = New Font("Microsoft YaHei UI", 9.0F),
            .Margin = New Padding(0, 3, 8, 3)
        }
    End Function

    Private Shared Function MakeCombo() As ComboBox
        Return New ComboBox With {
            .Dock = DockStyle.None,
            .BackColor = InputColor,
            .ForeColor = TextColor,
            .FlatStyle = FlatStyle.Flat,
            .DropDownStyle = ComboBoxStyle.DropDownList,
            .Font = New Font("Microsoft YaHei UI", 9.0F),
            .Margin = New Padding(0, 3, 8, 3)
        }
    End Function

    Private Shared Function MakeNumeric(min As Integer, max As Integer, value As Integer) As NumericUpDown
        Return New NumericUpDown With {
            .Dock = DockStyle.None,
            .Minimum = min,
            .Maximum = max,
            .Value = value,
            .BorderStyle = BorderStyle.FixedSingle,
            .BackColor = InputColor,
            .ForeColor = TextColor,
            .Font = New Font("Microsoft YaHei UI", 9.0F),
            .Margin = New Padding(0, 3, 8, 3)
        }
    End Function

    Private Shared Function MakeFlatButton(text As String) As Button
        Return New Button With {
            .Text = text,
            .Height = 28,
            .Width = 96,
            .BackColor = InputColor,
            .ForeColor = TextColor,
            .FlatStyle = FlatStyle.Flat,
            .UseVisualStyleBackColor = False,
            .Font = New Font("Microsoft YaHei UI", 9.0F),
            .Cursor = Cursors.Hand,
            .Margin = New Padding(0)
        }
    End Function

    Private Shared Function MakeButton(text As String, accent As Boolean) As ModernButton
        Dim b As New ModernButton With {
            .Text = text,
            .Height = 30,
            .Width = 100,
            .BackColor1 = If(accent, AccentColor, InputColor),
            .BackColor2 = If(accent, AccentColor, InputColor),
            .ForeColor = Color.White,
            .BorderColor = If(accent, AccentColor, Color.FromArgb(82, 82, 82)),
            .BorderSize = 1,
            .BorderRadius = 5,
            .Font = New Font("Microsoft YaHei UI", 9.0F),
            .Cursor = Cursors.Hand,
            .Margin = New Padding(0, 0, 8, 0)
        }
        b.HoverBackColor1 = If(accent, Color.FromArgb(82, 168, 255), Color.FromArgb(58, 58, 58))
        b.HoverBackColor2 = b.HoverBackColor1
        Return b
    End Function

    Protected Overrides Sub OnLoad(e As EventArgs)
        MyBase.OnLoad(e)
        If _loaded Then Return
        _loaded = True
        RefreshModels()
        ProbeInputs(Nothing, EventArgs.Empty)
    End Sub

    Private Sub BrowseRef(sender As Object, e As EventArgs)
        Using dlg As New OpenFileDialog With {
            .Title = "选择参考视频",
            .Filter = "视频文件|*.mp4;*.mkv;*.mov;*.y4m;*.webm;*.avi;*.ts;*.m2ts;*.mxf|所有文件|*.*"
        }
            If dlg.ShowDialog(Me) = DialogResult.OK Then
                txtRef.Text = dlg.FileName
                ProbeInputs(Nothing, EventArgs.Empty)
            End If
        End Using
    End Sub

    Private Sub BrowseDist(sender As Object, e As EventArgs)
        Using dlg As New OpenFileDialog With {
            .Title = "选择失真视频",
            .Filter = "视频文件|*.mp4;*.mkv;*.mov;*.y4m;*.webm;*.avi;*.ts;*.m2ts;*.mxf|所有文件|*.*"
        }
            If dlg.ShowDialog(Me) = DialogResult.OK Then
                txtDist.Text = dlg.FileName
                ProbeInputs(Nothing, EventArgs.Empty)
            End If
        End Using
    End Sub

    Private Sub ProbeInputs(sender As Object, e As EventArgs)
        Dim refPath = txtRef.Text.Trim()
        Dim distPath = txtDist.Text.Trim()
        If Not File.Exists(refPath) OrElse Not File.Exists(distPath) Then
            lblProbe.Text = "选择参考视频和失真视频后自动读取分辨率/帧率/色彩。"
            Return
        End If

        Dim version = Interlocked.Increment(_probeVersion)
        lblProbe.Text = "正在读取媒体信息…"
        Task.Run(Sub()
                     Try
                         Dim r = ScorerRun.Probe(refPath)
                         Dim d = ScorerRun.Probe(distPath)
                         UI(Sub()
                                If version <> _probeVersion Then Return
                                _refProbe = r
                                _distProbe = d
                                lblProbe.Text = "参考 " & r.Summary & "    失真 " & d.Summary
                                If (r.IsHdr OrElse d.IsHdr) AndAlso cboHdr.SelectedIndex = 0 Then
                                    cboHdr.SelectedIndex = 1
                                End If
                            End Sub)
                     Catch ex As Exception
                         UI(Sub()
                                If version <> _probeVersion Then Return
                                lblProbe.Text = "媒体信息读取失败：" & ex.Message
                            End Sub)
                     End Try
                 End Sub)
    End Sub

    Private Sub RefreshModels()
        If _running Then Return
        btnRefresh.Enabled = False
        SetStatus("正在读取模型列表…")
        Task.Run(Sub()
                     Try
                         Dim list = ScorerRun.ListModels()
                         UI(Sub()
                                SetStatus("就绪")
                                FillModels(list)
                            End Sub)
                     Catch ex As Exception
                         UI(Sub()
                                SetStatus("模型列表读取失败")
                                AppendLog("模型列表读取失败：" & ex.ToString())
                            End Sub)
                     End Try
                 End Sub)
    End Sub

    Private Sub FillModels(list As List(Of ModelInfo))
        Dim previousName = ""
        Dim selected = SelectedModel()
        If selected IsNot Nothing Then previousName = selected.Name

        _models = list
        cboModel.Items.Clear()
        cboModel.Items.Add("AUTO")
        For Each m In list
            cboModel.Items.Add(m.DisplayName)
        Next

        Dim selectedIndex = 0
        If previousName <> "" Then
            For i = 0 To list.Count - 1
                If list(i).Name = previousName Then
                    selectedIndex = i + 1
                    Exit For
                End If
            Next
        End If
        cboModel.SelectedIndex = selectedIndex
    End Sub

    Private Sub ModelChanged(sender As Object, e As EventArgs)
        Dim m = SelectedModel()
        If m IsNot Nothing Then
            If m.Hdr AndAlso cboHdr.SelectedIndex = 0 Then
                cboHdr.SelectedIndex = 1
            ElseIf Not m.Hdr AndAlso cboHdr.SelectedIndex = 1 Then
                cboHdr.SelectedIndex = 0
            End If
        End If
    End Sub

    Private Sub BackendChanged(sender As Object, e As EventArgs)
        Dim idx = cboBackend.SelectedIndex
        _hwaccelAuto = False
        Select Case idx
            Case 0
                _selectedBackend = ScorerRun.BackendCpu
            Case 1
                _selectedBackend = ScorerRun.BackendCuda
            Case 2
                _selectedBackend = ScorerRun.BackendHip
            Case 3
                _selectedBackend = ScorerRun.BackendSycl
            Case 4
                ' 核显低负载：解码走 Intel 媒体引擎（qsv/d3d11va，自动回退软解），计算仍在 CPU。
                ' 全程不占用核显 EU、不占解码线程，整体负载最低。
                _selectedBackend = ScorerRun.BackendCpu
                _hwaccelAuto = True
            Case Else
                _selectedBackend = ScorerRun.BackendCpu
        End Select

        ' 重新枚举设备
        cboDevice.Items.Clear()
        cboDevice.Enabled = False
        _selectedDeviceIndex = 0

        ' 核显低负载模式无需选择设备
        If _hwaccelAuto Then
            lblProbe.Text = "核显低负载：解码走核显媒体引擎，评分在 CPU；宿主 ffmpeg 需带 qsv/d3d11va，自动回退软解。"
            Return
        End If

        Dim err As String = ""
        Dim devs = ScorerRun.ListDevices(_selectedBackend, err)
        If devs.Count > 0 Then
            For Each d In devs
                cboDevice.Items.Add(d.Index & " · " & d.Name & " · " & d.Runtime)
            Next
            cboDevice.Enabled = True
            cboDevice.SelectedIndex = 0
            _selectedDeviceIndex = devs(0).Index
        Else
            lblProbe.Text = If(err <> "", err, "未检测到可用设备")
        End If
    End Sub

    Private Sub DetectDevices(sender As Object, e As EventArgs)
        BackendChanged(sender, e)
    End Sub

    Private Function SelectedModel() As ModelInfo
        Dim index = cboModel.SelectedIndex
        If index <= 0 OrElse index > _models.Count Then Return Nothing
        Return _models(index - 1)
    End Function

    Private Function AutoSelectModel() As ModelInfo
        Dim r = _refProbe
        Dim d = _distProbe
        If r Is Nothing OrElse r.Width <= 0 Then r = ScorerRun.Probe(txtRef.Text.Trim())
        If d Is Nothing OrElse d.Width <= 0 Then d = ScorerRun.Probe(txtDist.Text.Trim())
        _refProbe = r
        _distProbe = d
        lblProbe.Text = "参考 " & r.Summary & "    失真 " & d.Summary

        ' 与 FFmpegFreeUI 6.6.5 的 解析AutoVmaf模型 保持一致：
        ' 以参考片尺寸判断 4K，以参考片帧率判断 HFR，以参考片 HDR 标记优先 HDR 模型。
        Dim is4k = Math.Max(r.Width, r.Height) >= 3840
        Dim frameRateKnown = Double.IsFinite(r.Fps) AndAlso r.Fps > 0
        Dim highFrameRate = frameRateKnown AndAlso r.Fps >= 48
        Dim candidates = _models.
            Where(Function(m) m IsNot Nothing AndAlso m.Is4K = is4k).ToList()

        Dim selected As ModelInfo = Nothing
        If r.IsHdr Then
            selected = SelectTierVmafModel(candidates.Where(Function(m) m.Hdr), is4k, highFrameRate)
        End If
        If selected Is Nothing Then
            selected = SelectTierVmafModel(candidates.Where(Function(m) Not m.Hdr), is4k, highFrameRate)
        End If
        If selected Is Nothing Then
            Throw New InvalidOperationException(
                $"未找到{If(is4k, "4K", "非4K")}档适用的 V1 或 V0 NEG 模型。请刷新模型列表、更新 FFmpeg 或手动选择模型。")
        End If

        Dim note = $"AUTO → {selected.DisplayName}（{selected.Name}）"
        If r.IsHdr AndAlso Not selected.Hdr Then
            note &= "；警告：原视频为 HDR，但缺少同档 HDR 模型，已回退 SDR；分数不代表经过 HDR 校准的感知质量，建议更新 FFmpeg 后使用 HDR 模型"
        End If
        If selected.MajorVersion = 0 Then note &= "；同分辨率缺少适用 V1，已回退 V0 NEG"
        If highFrameRate AndAlso Not selected.IsHfr Then note &= "；缺少匹配的 HFR 模型，使用普通模型"
        If Not frameRateKnown Then note &= "；无法读取帧率，使用普通模型"
        If frameRateKnown AndAlso r.Fps > 60 Then
            note &= "；HFR 比普通版更合理，但已超出其明确的约 50/60 fps 校准区间，结果仅供参考。"
        End If
        AppendLog(note)
        Return selected
    End Function

    Private Shared Function SelectTierVmafModel(candidates As IEnumerable(Of ModelInfo),
                                                is4k As Boolean,
                                                highFrameRate As Boolean) As ModelInfo
        Dim selected = candidates.
            Where(Function(m) m.MajorVersion = 1 AndAlso (highFrameRate OrElse Not m.IsHfr)).
            OrderByDescending(Function(m) highFrameRate AndAlso m.IsHfr).
            ThenBy(Function(m) If(m.ViewingDistanceLabel = If(is4k, "1.5H", "3H"), 0, 1)).
            ThenByDescending(Function(m) m.ParsedVersion).
            ThenBy(Function(m) m.Name, StringComparer.OrdinalIgnoreCase).
            FirstOrDefault()
        If selected IsNot Nothing Then Return selected

        Return candidates.
            Where(Function(m) m.MajorVersion = 0 AndAlso
                              If(m.Name, "").Contains("neg", StringComparison.OrdinalIgnoreCase)).
            OrderByDescending(Function(m) m.ParsedVersion).
            FirstOrDefault()
    End Function

    Private Sub RunScore(sender As Object, e As EventArgs)
        If _running Then Return

        Dim refPath = txtRef.Text.Trim()
        Dim distPath = txtDist.Text.Trim()
        If Not File.Exists(refPath) Then
            MessageBox.Show(Me, "请选择存在的参考视频。", "VMAFx 评测", MessageBoxButtons.OK, MessageBoxIcon.Warning)
            Return
        End If
        If Not File.Exists(distPath) Then
            MessageBox.Show(Me, "请选择存在的失真视频。", "VMAFx 评测", MessageBoxButtons.OK, MessageBoxIcon.Warning)
            Return
        End If
        If Not File.Exists(ScorerRun.ScorerPath) Then
            MessageBox.Show(Me, "找不到 vmafx-score.exe：" & Environment.NewLine & ScorerRun.ScorerPath &
                            Environment.NewLine & Environment.NewLine & "请确认插件资源目录完整。",
                            "VMAFx 评测", MessageBoxButtons.OK, MessageBoxIcon.Error)
            Return
        End If

        Try
            ClearResults()
            _outputJson = NewResultPath()
            SetRunning(True)
            AppendLog("开始评测")
            AppendLog("参考：" & refPath)
            AppendLog("失真：" & distPath)

            SetStatus("正在探测媒体…")
            Dim model = SelectedModel()
            If model Is Nothing Then model = AutoSelectModel()
            _usedModel = model

            Dim args = BuildArguments(refPath, distPath, model)
            AppendLog("命令：" & QuoteArgs(args))
            SetStatus("正在启动评分器…")

            _run = New ScorerRun()
            AddHandler _run.ProgressChanged, AddressOf OnProgress
            AddHandler _run.LogLine, AddressOf OnLogLine
            AddHandler _run.Completed, AddressOf OnCompleted
            _run.Start(args, _outputJson, _selectedBackend, _selectedDeviceIndex)
        Catch ex As Exception
            SetRunning(False)
            AppendLog("启动失败：" & ex.ToString())
            SetStatus("启动失败")
            MessageBox.Show(Me, ex.Message, "VMAFx 评测", MessageBoxButtons.OK, MessageBoxIcon.Error)
        End Try
    End Sub

    Private Function BuildArguments(refPath As String, distPath As String, model As ModelInfo) As List(Of String)
        Dim args As New List(Of String) From {
            "score", "--ref", refPath, "--dist", distPath,
            "--model", model.Path,
            "--json", _outputJson,
            "--ffmpeg", ScorerRun.FfmpegPath,
            "--ffprobe", ScorerRun.FfprobePath
        }

        ' 非 CPU 后端：传递设备索引（SYCL 通过 ONEAPI_DEVICE_SELECTOR 环境变量传递，不走命令行参数）
        If _selectedBackend = ScorerRun.BackendCuda OrElse _selectedBackend = ScorerRun.BackendHip Then
            ' 仅 zero-copy 版评分器支持 --device/--decode；旧版评分器仅靠环境变量（CUDA_VISIBLE_DEVICES/HIP_VISIBLE_DEVICES）选卡。
            Dim zeroCopy As Boolean = _selectedBackend = ScorerRun.BackendCuda AndAlso File.Exists(ScorerRun.ZeroCopyScorerPath)
            Dim hipScorer As Boolean = _selectedBackend = ScorerRun.BackendHip AndAlso File.Exists(ScorerRun.HipScorerPath)
            If zeroCopy OrElse hipScorer Then
                args.Add("--device")
                args.Add(_selectedDeviceIndex.ToString(CultureInfo.InvariantCulture))
                If _selectedBackend = ScorerRun.BackendCuda Then
                    args.Add("--decode")
                    args.Add("cuda")
                    args.Add("--cuda-device")
                    args.Add(_selectedDeviceIndex.ToString(CultureInfo.InvariantCulture))
                Else
                    args.Add("--decode")
                    args.Add("hip")
                    args.Add("--hip-device")
                    args.Add(_selectedDeviceIndex.ToString(CultureInfo.InvariantCulture))
                End If
            End If
        End If

        ' 核显低负载模式：评分器按 qsv → d3d11va → 软解顺序自动尝试，失败必回退软解
        If _hwaccelAuto Then
            args.Add("--hwaccel")
            args.Add("auto")
        End If

        Dim trimStart = txtTrimStart.Text.Trim()
        If trimStart <> "" AndAlso trimStart <> "0" Then
            If Not Regex.IsMatch(trimStart, "^\d+(\.\d+)?$") Then
                Throw New InvalidOperationException("裁剪开始必须是秒数，例如 0 或 12.5。")
            End If
            args.Add("--trim-start")
            args.Add(trimStart)
        End If

        Dim trimDuration = txtTrimDuration.Text.Trim()
        If trimDuration <> "" Then
            If Not Regex.IsMatch(trimDuration, "^\d+(\.\d+)?$") Then
                Throw New InvalidOperationException("裁剪时长必须是秒数，留空表示全片。")
            End If
            args.Add("--trim-duration")
            args.Add(trimDuration)
        End If

        Dim scale = txtScale.Text.Trim()
        If scale <> "" Then
            If Not Regex.IsMatch(scale, "^\d+[xX]\d+$") Then
                Throw New InvalidOperationException("缩放格式必须是 宽x高，例如 1920x1080；留空表示原分辨率。")
            End If
            args.Add("--scale")
            args.Add(scale.ToLowerInvariant())
        End If

        If numThreads.Value > 0 Then
            args.Add("--threads")
            args.Add(CInt(numThreads.Value).ToString(CultureInfo.InvariantCulture))
        End If
        If numSubsample.Value > 0 Then
            args.Add("--subsample")
            args.Add(CInt(numSubsample.Value).ToString(CultureInfo.InvariantCulture))
        End If

        Dim preset = SelectedHdrPreset()
        If preset IsNot Nothing AndAlso Not preset.IsAuto Then
            args.Add("--color-range-ref") : args.Add(preset.Range)
            args.Add("--color-primaries-ref") : args.Add(preset.Primaries)
            args.Add("--color-trc-ref") : args.Add(preset.Trc)
            args.Add("--color-matrix-ref") : args.Add(preset.Matrix)
            args.Add("--color-range-dist") : args.Add(preset.Range)
            args.Add("--color-primaries-dist") : args.Add(preset.Primaries)
            args.Add("--color-trc-dist") : args.Add(preset.Trc)
            args.Add("--color-matrix-dist") : args.Add(preset.Matrix)
        End If

        Return args
    End Function

    Private Function SelectedHdrPreset() As HdrPreset
        Dim index = cboHdr.SelectedIndex
        If index < 0 OrElse index >= _hdrPresets.Count Then Return Nothing
        Return _hdrPresets(index)
    End Function

    Private Sub OnProgress(sender As Object, e As ScoreProgressEventArgs)
        UI(Sub()
               Dim total As Long = If(_refProbe IsNot Nothing, _refProbe.NbFrames, 0)
               If total > 0 Then
                   progress.Maximum = CInt(Math.Min(total, Integer.MaxValue))
                   progress.Value = Math.Min(progress.Maximum, Math.Max(0, e.Frame))
                   lblStatus.Text = "帧 " & e.Frame & " / " & total & " · " & e.Fps.ToString("F2", CultureInfo.InvariantCulture) & " fps"
               Else
                   lblStatus.Text = "帧 " & e.Frame & " · " & e.Fps.ToString("F2", CultureInfo.InvariantCulture) & " fps"
               End If
           End Sub)
    End Sub

    Private Sub OnLogLine(sender As Object, line As String)
        AppendLog(line)
    End Sub

    Private Sub OnCompleted(sender As Object, e As ScoreCompletedEventArgs)
        Dim finishedRun = _run
        _run = Nothing
        UI(Sub()
               If finishedRun IsNot Nothing Then finishedRun.Dispose()
               SetRunning(False)
               If e.Cancelled Then
                   SetStatus("已取消")
                   AppendLog("用户取消评测。")
                   Return
               End If
               If e.ExitCode <> 0 Then
                   SetStatus("评测失败（退出码 " & e.ExitCode & "）")
                   AppendLog("退出码：" & e.ExitCode)
                   If Not String.IsNullOrWhiteSpace(e.StdErr) Then
                       AppendLog("stderr：" & Environment.NewLine & Tail(e.StdErr, 3000))
                   End If
                   Dim hint = ExplainFailure(e.StdErr)
                   MessageBox.Show(Me, "评测失败。" & Environment.NewLine & hint,
                                   "VMAFx 评测", MessageBoxButtons.OK, MessageBoxIcon.Error)
                   Return
               End If

               Try
                   Dim result = ScorerRun.ReadResult(e.JsonPath)
                   _result = result
                   _lastResultDir = Path.GetDirectoryName(e.JsonPath)
                   ShowResult(result)
                   SetStatus("完成：平均 " & result.Mean.ToString("F3", CultureInfo.InvariantCulture) &
                             " · " & result.FrameCount & " 帧")
                   AppendLog("完成：mean=" & result.Mean.ToString("F6", CultureInfo.InvariantCulture) &
                             " min=" & result.Min.ToString("F6", CultureInfo.InvariantCulture) &
                             " max=" & result.Max.ToString("F6", CultureInfo.InvariantCulture))
               Catch ex As Exception
                   SetStatus("结果解析失败")
                   AppendLog("结果解析失败：" & ex.ToString())
                   MessageBox.Show(Me, "评分器返回成功，但结果 JSON 解析失败。" & Environment.NewLine & ex.Message,
                                   "VMAFx 评测", MessageBoxButtons.OK, MessageBoxIcon.Error)
               End Try
           End Sub)
    End Sub

    Private Shared Function ExplainFailure(stderrText As String) As String
        If String.IsNullOrEmpty(stderrText) Then Return "请查看日志页。"
        If stderrText.Contains("zimg") Then
            Return "当前 libvmaf 构建缺少 zimg 支持，HDR 模型无法转换输入。" & Environment.NewLine &
                   "请使用随插件打包的 zimg 版 libvmaf，或重新以 -Denable_zimg=true 构建。"
        End If
        If stderrText.Contains("HLG") OrElse stderrText.Contains("hlg") Then
            Return "HDR-VMAF v1.1.8 不支持 HLG。请改用 SDR 模型，并把结果视为 lower bound。"
        End If
        If stderrText.Contains("colorimetry") OrElse stderrText.Contains("color") Then
            Return "HDR 模型需要完整的 range/primaries/trc/matrix。请在 [HDR 色彩] 里选 PQ 预设，或给文件写入正确的色彩标记。"
        End If
        Return Tail(stderrText, 1200)
    End Function

    Private Shared Function Tail(text As String, maxChars As Integer) As String
        If String.IsNullOrEmpty(text) Then Return ""
        If text.Length <= maxChars Then Return text
        Return "…" & text.Substring(text.Length - maxChars)
    End Function

    Private Sub ClearResults()
        _result = Nothing
        _usedModel = Nothing
        lblMean.Text = "—"
        lblMin.Text = "—"
        lblMax.Text = "—"
        lblFrames.Text = "—"
        grid.Items.Clear()
        chart.ClearData()
        chart.RefreshChart()
        btnExport.Enabled = False
        logBox.Clear()
    End Sub

    Private Sub ShowResult(result As VmafxResult)
        lblMean.Text = result.Mean.ToString("F3", CultureInfo.InvariantCulture)
        lblMin.Text = result.Min.ToString("F3", CultureInfo.InvariantCulture)
        lblMax.Text = result.Max.ToString("F3", CultureInfo.InvariantCulture)
        lblFrames.Text = result.FrameCount.ToString(CultureInfo.InvariantCulture)

        grid.BeginUpdate()
        Try
            grid.Items.Clear()
            For Each f In result.Frames
                grid.Items.Add(New UltraDetailListView.ListItem(
                    New UltraDetailListView.ListSubItem(f.Frame.ToString(CultureInfo.InvariantCulture)),
                    New UltraDetailListView.ListSubItem(f.Vmaf.ToString("F6", CultureInfo.InvariantCulture))))
            Next
        Finally
            grid.EndUpdate()
        End Try

        UpdateChart(result)
        btnExport.Enabled = result.Frames.Count > 0
    End Sub

    Private Sub UpdateChart(result As VmafxResult)
        chart.BeginUpdate()
        Try
            chart.ClearData()
            If result Is Nothing OrElse result.Frames.Count = 0 Then
                chart.RefreshChart()
                Return
            End If

            Dim maxScore As Double = 100.0
            If _usedModel IsNot Nothing AndAlso _usedModel.ScoreMax > 0 Then maxScore = _usedModel.ScoreMax
            maxScore = Math.Max(maxScore, result.Frames.Max(Function(f) f.Vmaf))
            chart.YAxisRangeMode = Ultra2DChart.AxisRangeModeEnum.Fixed
            chart.YAxisMinimum = 0
            chart.YAxisMaximum = maxScore

            Dim categories = result.Frames.Select(Function(f) f.Frame.ToString(CultureInfo.InvariantCulture)).ToArray()
            Dim values = result.Frames.Select(Function(f) f.Vmaf).ToArray()
            chart.SetCategories(categories)
            Dim series = chart.AddSeries("VMAF", Ultra2DChart.ChartSeriesTypeEnum.Line, values)
            series.Color = AccentColor
            series.LineThickness = 1.6F
            series.MarkerShape = Ultra2DChart.MarkerShapeEnum.None
            chart.RefreshChart()
        Finally
            chart.EndUpdate()
        End Try
    End Sub

    Private Sub ExportCsv(sender As Object, e As EventArgs)
        If _result Is Nothing OrElse _result.Frames.Count = 0 Then Return
        Using dlg As New SaveFileDialog With {
            .Title = "导出逐帧 VMAF",
            .Filter = "CSV 文件|*.csv",
            .FileName = "vmaf_" & DateTime.Now.ToString("yyyyMMdd_HHmmss") & ".csv",
            .InitialDirectory = If(Directory.Exists(_lastResultDir), _lastResultDir,
                                   Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments))
        }
            If dlg.ShowDialog(Me) <> DialogResult.OK Then Return
            Try
                Using sw As New StreamWriter(dlg.FileName, False, New UTF8Encoding(True))
                    sw.WriteLine("frame,vmaf")
                    For Each f In _result.Frames
                        sw.WriteLine(f.Frame.ToString(CultureInfo.InvariantCulture) & "," &
                                     f.Vmaf.ToString("F6", CultureInfo.InvariantCulture))
                    Next
                End Using
                MessageBox.Show(Me, "已导出：" & Environment.NewLine & dlg.FileName,
                                "VMAFx 评测", MessageBoxButtons.OK, MessageBoxIcon.Information)
            Catch ex As Exception
                MessageBox.Show(Me, "导出失败：" & ex.Message, "VMAFx 评测",
                                MessageBoxButtons.OK, MessageBoxIcon.Error)
            End Try
        End Using
    End Sub

    Private Sub OpenResultDir(sender As Object, e As EventArgs)
        Dim folder = _lastResultDir
        If String.IsNullOrEmpty(folder) OrElse Not Directory.Exists(folder) Then
            folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                  "VmafxBridge", "results")
        End If
        Try
            Directory.CreateDirectory(folder)
            Process.Start(New ProcessStartInfo("explorer.exe", """" & folder & """") With {.UseShellExecute = True})
        Catch ex As Exception
            MessageBox.Show(Me, "无法打开结果目录：" & ex.Message, "VMAFx 评测",
                            MessageBoxButtons.OK, MessageBoxIcon.Warning)
        End Try
    End Sub

    Private Sub CancelScore(sender As Object, e As EventArgs)
        If _run Is Nothing Then Return
        btnCancel.Enabled = False
        SetStatus("正在取消…")
        _run.Cancel()
    End Sub

    Private Sub SetRunning(running As Boolean)
        _running = running
        btnRun.Enabled = Not running
        btnCancel.Enabled = running
        btnRef.Enabled = Not running
        btnDist.Enabled = Not running
        cboModel.Enabled = Not running
        btnRefresh.Enabled = Not running
        cboHdr.Enabled = Not running
        If Not running Then
            progress.Value = 0
        End If
    End Sub

    Private Sub SetStatus(text As String)
        lblStatus.Text = text
    End Sub

    Private Sub AppendLog(text As String)
        If logBox Is Nothing Then Return
        If logBox.InvokeRequired Then
            logBox.BeginInvoke(Sub() AppendLog(text))
            Return
        End If
        logBox.AppendText(DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) & "  " & text & Environment.NewLine)
        logBox.SelectionStart = logBox.Text.Length
        logBox.ScrollToCaret()
    End Sub

    Private Sub UI(action As Action)
        If IsDisposed OrElse Disposing Then Return
        If InvokeRequired Then
            Try
                BeginInvoke(action)
            Catch
            End Try
        Else
            action()
        End If
    End Sub

    Private Function NewResultPath() As String
        Dim folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                  "VmafxBridge", "results")
        Try
            Directory.CreateDirectory(folder)
        Catch
            folder = Path.Combine(ScorerRun.AssetRoot, "results")
            Directory.CreateDirectory(folder)
        End Try
        _lastResultDir = folder
        Return Path.Combine(folder, "vmaf_" & DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") & ".json")
    End Function

    Private Shared Function QuoteArgs(args As IEnumerable(Of String)) As String
        Return String.Join(" ", args.Select(Function(a)
                                               If a Is Nothing Then Return ""
                                               If a.Contains(" ") OrElse a.Contains("""") Then
                                                   Return """" & a.Replace("""", """""") & """"
                                               End If
                                               Return a
                                           End Function))
    End Function

    Protected Overrides Sub Dispose(disposing As Boolean)
        If disposing Then
            If _run IsNot Nothing Then
                Try : _run.Dispose() : Catch : End Try
                _run = Nothing
            End If
        End If
        MyBase.Dispose(disposing)
    End Sub
End Class
