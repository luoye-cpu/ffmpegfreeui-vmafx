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
''' FFmpegFreeUI 的 VMAFx 评测页：只通过命令行调用 vmafx-score.exe，不引用宿主内部类型。
''' </summary>
Public Class VmafxPanel
    Inherits UserControl

    Private Shared ReadOnly BgColor As Color = Color.FromArgb(28, 28, 28)
    Private Shared ReadOnly PanelColor As Color = Color.FromArgb(38, 38, 38)
    Private Shared ReadOnly InputColor As Color = Color.FromArgb(48, 48, 48)
    Private Shared ReadOnly TextColor As Color = Color.FromArgb(235, 235, 235)
    Private Shared ReadOnly MutedColor As Color = Color.FromArgb(168, 168, 168)
    Private Shared ReadOnly AccentColor As Color = Color.FromArgb(62, 148, 255)
    Private Shared ReadOnly GridColor As Color = Color.FromArgb(58, 58, 58)

    Private _models As New List(Of ModelInfo)
    Private _run As ScorerRun
    Private _result As VmafxResult
    Private _usedModel As ModelInfo
    Private _refProbe As ProbeInfo
    Private _distProbe As ProbeInfo
    Private _outputJson As String
    Private _lastResultDir As String
    Private _running As Boolean
    Private _loaded As Boolean
    Private _fillingModels As Boolean
    Private _probeVersion As Integer

    Private grpInput As GroupBox
    Private grpOptions As GroupBox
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

    Private btnRun As Button
    Private btnCancel As Button
    Private btnOpen As Button
    Private progress As ProgressBar
    Private lblStatus As Label

    Private tabs As TabControl
    Private lblMean As Label
    Private lblMin As Label
    Private lblMax As Label
    Private lblFrames As Label
    Private chart As PictureBox
    Private grid As DataGridView
    Private btnExport As Button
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
            .Padding = New Padding(12)
        }
        root.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 100))
        root.RowStyles.Add(New RowStyle(SizeType.AutoSize))
        root.RowStyles.Add(New RowStyle(SizeType.AutoSize))
        root.RowStyles.Add(New RowStyle(SizeType.Absolute, 70))
        root.RowStyles.Add(New RowStyle(SizeType.Percent, 100))

        grpInput = BuildInputGroup()
        grpOptions = BuildOptionsGroup()
        root.Controls.Add(grpInput, 0, 0)
        root.Controls.Add(grpOptions, 0, 1)
        root.Controls.Add(BuildActionPanel(), 0, 2)
        root.Controls.Add(BuildResultsTabs(), 0, 3)

        Controls.Add(root)
        ResumeLayout(True)
    End Sub

    Private Function BuildInputGroup() As GroupBox
        Dim g As New GroupBox With {
            .Text = " 输入与模型 ",
            .Dock = DockStyle.Top,
            .Height = 146,
            .ForeColor = TextColor,
            .BackColor = PanelColor,
            .Padding = New Padding(10, 8, 10, 8),
            .Margin = New Padding(0, 0, 0, 8)
        }

        Dim t As New TableLayoutPanel With {
            .Dock = DockStyle.Fill,
            .ColumnCount = 3,
            .RowCount = 4,
            .BackColor = PanelColor,
            .Padding = New Padding(2, 6, 2, 0)
        }
        t.ColumnStyles.Add(New ColumnStyle(SizeType.Absolute, 100))
        t.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 100))
        t.ColumnStyles.Add(New ColumnStyle(SizeType.Absolute, 104))
        t.RowStyles.Add(New RowStyle(SizeType.Absolute, 30))
        t.RowStyles.Add(New RowStyle(SizeType.Absolute, 30))
        t.RowStyles.Add(New RowStyle(SizeType.Absolute, 30))
        t.RowStyles.Add(New RowStyle(SizeType.Percent, 100))

        txtRef = MakeTextBox()
        txtDist = MakeTextBox()
        btnRef = MakeButton("浏览…", False)
        btnDist = MakeButton("浏览…", False)
        cboModel = New ComboBox With {
            .Dock = DockStyle.Fill,
            .DropDownStyle = ComboBoxStyle.DropDownList,
            .BackColor = InputColor,
            .ForeColor = TextColor,
            .FlatStyle = FlatStyle.Flat,
            .Margin = New Padding(0, 3, 8, 3)
        }
        btnRefresh = MakeButton("刷新模型", False)
        btnRefresh.Width = 96
        lblProbe = MakeLabel("尚未读取媒体信息", MutedColor)
        lblProbe.AutoEllipsis = True

        t.Controls.Add(MakeLabel("参考视频"), 0, 0)
        t.Controls.Add(txtRef, 1, 0)
        t.Controls.Add(btnRef, 2, 0)
        t.Controls.Add(MakeLabel("失真视频"), 0, 1)
        t.Controls.Add(txtDist, 1, 1)
        t.Controls.Add(btnDist, 2, 1)
        t.Controls.Add(MakeLabel("评分模型"), 0, 2)
        t.Controls.Add(cboModel, 1, 2)
        t.Controls.Add(btnRefresh, 2, 2)
        t.Controls.Add(lblProbe, 0, 3)
        t.SetColumnSpan(lblProbe, 3)

        AddHandler btnRef.Click, AddressOf BrowseRef
        AddHandler btnDist.Click, AddressOf BrowseDist
        AddHandler txtRef.Leave, AddressOf ProbeInputs
        AddHandler txtDist.Leave, AddressOf ProbeInputs
        AddHandler btnRefresh.Click, AddressOf RefreshModels
        AddHandler cboModel.SelectedIndexChanged, AddressOf ModelChanged

        g.Controls.Add(t)
        Return g
    End Function

    Private Function BuildOptionsGroup() As GroupBox
        Dim g As New GroupBox With {
            .Text = " 评测参数 ",
            .Dock = DockStyle.Top,
            .Height = 116,
            .ForeColor = TextColor,
            .BackColor = PanelColor,
            .Padding = New Padding(10, 8, 10, 8),
            .Margin = New Padding(0, 0, 0, 8)
        }

        Dim t As New TableLayoutPanel With {
            .Dock = DockStyle.Fill,
            .ColumnCount = 8,
            .RowCount = 3,
            .BackColor = PanelColor,
            .Padding = New Padding(2, 6, 2, 0)
        }
        For Each w In {90, 0, 90, 0, 90, 0, 90, 0}
            If w = 0 Then
                t.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 25))
            Else
                t.ColumnStyles.Add(New ColumnStyle(SizeType.Absolute, w))
            End If
        Next
        t.RowStyles.Add(New RowStyle(SizeType.Absolute, 28))
        t.RowStyles.Add(New RowStyle(SizeType.Absolute, 28))
        t.RowStyles.Add(New RowStyle(SizeType.Percent, 100))

        txtTrimStart = MakeTextBox()
        txtTrimStart.Text = "0"
        txtTrimDuration = MakeTextBox()
        txtScale = MakeTextBox()
        numThreads = MakeNumeric(0, 128, 0)
        numSubsample = MakeNumeric(0, 16, 0)
        cboHdr = New ComboBox With {
            .Dock = DockStyle.Fill,
            .DropDownStyle = ComboBoxStyle.DropDownList,
            .BackColor = InputColor,
            .ForeColor = TextColor,
            .FlatStyle = FlatStyle.Flat,
            .Margin = New Padding(0, 3, 8, 3)
        }
        cboHdr.Items.Add(New HdrPreset With {.Display = "自动（读取容器元数据）"})
        cboHdr.Items.Add(New HdrPreset With {
            .Display = "PQ / BT.2020 / TV / BT.2020nc",
            .Range = "limited", .Primaries = "bt2020", .Trc = "pq", .Matrix = "bt2020nc"
        })
        cboHdr.Items.Add(New HdrPreset With {
            .Display = "HLG / BT.2020 / TV / BT.2020nc（无 HDR 模型）",
            .Range = "limited", .Primaries = "bt2020", .Trc = "arib-std-b67", .Matrix = "bt2020nc"
        })
        cboHdr.Items.Add(New HdrPreset With {
            .Display = "SDR / BT.709 / TV / BT.709",
            .Range = "limited", .Primaries = "bt709", .Trc = "bt709", .Matrix = "bt709"
        })
        cboHdr.SelectedIndex = 0

        lblHint = MakeLabel("线程 0=自动；子采样 0=逐帧；缩放留空=保持原分辨率；HDR 色彩自动时优先用容器标记。", MutedColor)
        lblHint.AutoEllipsis = True

        t.Controls.Add(MakeLabel("裁剪开始"), 0, 0)
        t.Controls.Add(txtTrimStart, 1, 0)
        t.Controls.Add(MakeLabel("裁剪时长"), 2, 0)
        t.Controls.Add(txtTrimDuration, 3, 0)
        t.Controls.Add(MakeLabel("缩放"), 4, 0)
        t.Controls.Add(txtScale, 5, 0)
        t.Controls.Add(MakeLabel("HDR 色彩"), 6, 0)
        t.Controls.Add(cboHdr, 7, 0)
        t.Controls.Add(MakeLabel("线程"), 0, 1)
        t.Controls.Add(numThreads, 1, 1)
        t.Controls.Add(MakeLabel("子采样"), 2, 1)
        t.Controls.Add(numSubsample, 3, 1)
        t.Controls.Add(MakeLabel("说明"), 4, 1)
        t.Controls.Add(lblHint, 5, 1)
        t.SetColumnSpan(lblHint, 3)

        g.Controls.Add(t)
        Return g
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
            .BackColor = BgColor,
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

        progress = New ProgressBar With {
            .Dock = DockStyle.Fill,
            .Style = ProgressBarStyle.Continuous,
            .Minimum = 0,
            .Maximum = 100,
            .Value = 0,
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

    Private Function BuildResultsTabs() As TabControl
        tabs = New TabControl With {
            .Dock = DockStyle.Fill,
            .Appearance = TabAppearance.Normal,
            .Font = New Font("Microsoft YaHei UI", 9.0F)
        }

        ' 汇总页
        Dim summaryTab As New TabPage("汇总") With {.BackColor = BgColor}
        Dim summaryLayout As New TableLayoutPanel With {
            .Dock = DockStyle.Fill,
            .ColumnCount = 1,
            .RowCount = 2,
            .BackColor = BgColor,
            .Padding = New Padding(6)
        }
        summaryLayout.RowStyles.Add(New RowStyle(SizeType.Absolute, 54))
        summaryLayout.RowStyles.Add(New RowStyle(SizeType.Percent, 100))

        Dim summaryRow As New TableLayoutPanel With {
            .Dock = DockStyle.Fill,
            .ColumnCount = 8,
            .RowCount = 1,
            .BackColor = BgColor
        }
        For Each w In {86, 92, 60, 76, 60, 76, 60, 76}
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

        chart = New PictureBox With {
            .Dock = DockStyle.Fill,
            .BackColor = Color.FromArgb(22, 22, 22),
            .Margin = New Padding(0, 4, 0, 0)
        }
        AddHandler chart.Paint, AddressOf ChartPaint
        AddHandler chart.Resize, Sub() chart.Invalidate()

        summaryLayout.Controls.Add(summaryRow, 0, 0)
        summaryLayout.Controls.Add(chart, 0, 1)
        summaryTab.Controls.Add(summaryLayout)

        ' 逐帧页
        Dim frameTab As New TabPage("逐帧") With {.BackColor = BgColor}
        Dim frameLayout As New TableLayoutPanel With {
            .Dock = DockStyle.Fill,
            .ColumnCount = 1,
            .RowCount = 2,
            .BackColor = BgColor,
            .Padding = New Padding(6)
        }
        frameLayout.RowStyles.Add(New RowStyle(SizeType.Absolute, 34))
        frameLayout.RowStyles.Add(New RowStyle(SizeType.Percent, 100))

        Dim frameTop As New FlowLayoutPanel With {
            .Dock = DockStyle.Fill,
            .FlowDirection = FlowDirection.LeftToRight,
            .WrapContents = False,
            .BackColor = BgColor
        }
        btnExport = MakeButton("导出 CSV", False)
        btnExport.Width = 100
        btnExport.Enabled = False
        Dim frameHint As Label = MakeLabel("逐帧分数；CSV 为 UTF-8。", MutedColor)
        frameHint.Width = 300
        frameTop.Controls.Add(btnExport)
        frameTop.Controls.Add(frameHint)

        grid = New DataGridView With {
            .Dock = DockStyle.Fill,
            .BackgroundColor = Color.FromArgb(24, 24, 24),
            .BorderStyle = BorderStyle.None,
            .ReadOnly = True,
            .AllowUserToAddRows = False,
            .AllowUserToDeleteRows = False,
            .AllowUserToResizeRows = False,
            .RowHeadersVisible = False,
            .AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            .SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            .MultiSelect = False,
            .EnableHeadersVisualStyles = False,
            .ColumnHeadersHeight = 28
        }
        grid.ColumnHeadersDefaultCellStyle.BackColor = Color.FromArgb(48, 48, 48)
        grid.ColumnHeadersDefaultCellStyle.ForeColor = TextColor
        grid.ColumnHeadersDefaultCellStyle.SelectionBackColor = Color.FromArgb(48, 48, 48)
        grid.DefaultCellStyle.BackColor = Color.FromArgb(30, 30, 30)
        grid.DefaultCellStyle.ForeColor = TextColor
        grid.DefaultCellStyle.SelectionBackColor = Color.FromArgb(55, 90, 140)
        grid.DefaultCellStyle.SelectionForeColor = Color.White
        grid.GridColor = GridColor
        grid.Columns.Add(New DataGridViewTextBoxColumn With {
            .Name = "Frame", .HeaderText = "帧", .FillWeight = 30
        })
        grid.Columns.Add(New DataGridViewTextBoxColumn With {
            .Name = "Vmaf", .HeaderText = "VMAF", .FillWeight = 70,
            .DefaultCellStyle = New DataGridViewCellStyle With {.Format = "F3"}
        })
        grid.RowTemplate.Height = 24
        AddHandler btnExport.Click, AddressOf ExportCsv

        frameLayout.Controls.Add(frameTop, 0, 0)
        frameLayout.Controls.Add(grid, 0, 1)
        frameTab.Controls.Add(frameLayout)

        ' 日志页
        Dim logTab As New TabPage("日志") With {.BackColor = BgColor}
        logBox = New TextBox With {
            .Dock = DockStyle.Fill,
            .Multiline = True,
            .ReadOnly = True,
            .ScrollBars = ScrollBars.Both,
            .WordWrap = False,
            .BackColor = Color.FromArgb(20, 20, 20),
            .ForeColor = Color.FromArgb(210, 210, 210),
            .Font = New Font("Consolas", 9.0F),
            .BorderStyle = BorderStyle.None
        }
        logTab.Controls.Add(logBox)

        tabs.TabPages.Add(summaryTab)
        tabs.TabPages.Add(frameTab)
        tabs.TabPages.Add(logTab)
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
            .Dock = DockStyle.Fill,
            .BackColor = InputColor,
            .ForeColor = TextColor,
            .BorderStyle = BorderStyle.FixedSingle,
            .Margin = New Padding(0, 3, 8, 3)
        }
    End Function

    Private Shared Function MakeNumeric(min As Integer, max As Integer, value As Integer) As NumericUpDown
        Return New NumericUpDown With {
            .Dock = DockStyle.Fill,
            .Minimum = min,
            .Maximum = max,
            .Value = value,
            .BackColor = InputColor,
            .ForeColor = TextColor,
            .BorderStyle = BorderStyle.FixedSingle,
            .Margin = New Padding(0, 3, 8, 3)
        }
    End Function

    Private Shared Function MakeButton(text As String, accent As Boolean) As Button
        Dim b As New Button With {
            .Text = text,
            .Height = 30,
            .Width = 100,
            .FlatStyle = FlatStyle.Flat,
            .BackColor = If(accent, AccentColor, InputColor),
            .ForeColor = Color.White,
            .Cursor = Cursors.Hand,
            .Margin = New Padding(0, 0, 8, 0),
            .UseVisualStyleBackColor = False
        }
        b.FlatAppearance.BorderColor = If(accent, AccentColor, Color.FromArgb(82, 82, 82))
        b.FlatAppearance.MouseOverBackColor = If(accent, Color.FromArgb(82, 168, 255), Color.FromArgb(62, 62, 62))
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
                                FillModels(list)
                                btnRefresh.Enabled = True
                                SetStatus("模型已加载：" & list.Count & " 个")
                            End Sub)
                     Catch ex As Exception
                         UI(Sub()
                                btnRefresh.Enabled = True
                                SetStatus("模型列表读取失败")
                                AppendLog("模型列表读取失败：" & ex.ToString())
                                MessageBox.Show(Me, "无法读取模型列表。" & Environment.NewLine & ex.Message,
                                                "VMAFx 评测", MessageBoxButtons.OK, MessageBoxIcon.Warning)
                            End Sub)
                     End Try
                 End Sub)
    End Sub

    Private Sub FillModels(list As List(Of ModelInfo))
        Dim previousName As String = ""
        Dim previous = TryCast(cboModel.SelectedItem, ModelInfo)
        If previous IsNot Nothing Then previousName = previous.Name

        list.Sort(Function(a, b)
                      Dim ha = If(a.Hdr, 1, 0)
                      Dim hb = If(b.Hdr, 1, 0)
                      If ha <> hb Then Return ha.CompareTo(hb)
                      Dim fa = If(a.Name.Contains("_hfr"), 1, 0)
                      Dim fb = If(b.Name.Contains("_hfr"), 1, 0)
                      If fa <> fb Then Return fa.CompareTo(fb)
                      Return String.CompareOrdinal(a.Name, b.Name)
                  End Function)

        _models = list
        _fillingModels = True
        Try
            cboModel.BeginUpdate()
            cboModel.Items.Clear()
            cboModel.Items.Add("自动（按分辨率 / 帧率 / HDR 选择）")
            For Each m In list
                cboModel.Items.Add(m)
            Next
            Dim selectedIndex = 0
            If previousName <> "" Then
                For i = 1 To cboModel.Items.Count - 1
                    Dim item = TryCast(cboModel.Items(i), ModelInfo)
                    If item IsNot Nothing AndAlso item.Name = previousName Then
                        selectedIndex = i
                        Exit For
                    End If
                Next
            End If
            cboModel.SelectedIndex = selectedIndex
        Finally
            cboModel.EndUpdate()
            _fillingModels = False
        End Try
    End Sub

    Private Sub ModelChanged(sender As Object, e As EventArgs)
        If _fillingModels Then Return
        Dim m = TryCast(cboModel.SelectedItem, ModelInfo)
        If m IsNot Nothing Then
            If m.Hdr AndAlso cboHdr.SelectedIndex = 0 Then
                cboHdr.SelectedIndex = 1
            ElseIf Not m.Hdr AndAlso cboHdr.SelectedIndex = 1 Then
                cboHdr.SelectedIndex = 0
            End If
        End If
    End Sub

    Private Function SelectedModel() As ModelInfo
        Return TryCast(cboModel.SelectedItem, ModelInfo)
    End Function

    Private Function AutoSelectModel() As ModelInfo
        Dim r = _refProbe
        Dim d = _distProbe
        If r Is Nothing OrElse r.Width <= 0 Then r = ScorerRun.Probe(txtRef.Text.Trim())
        If d Is Nothing OrElse d.Width <= 0 Then d = ScorerRun.Probe(txtDist.Text.Trim())
        _refProbe = r
        _distProbe = d
        lblProbe.Text = "参考 " & r.Summary & "    失真 " & d.Summary

        If r.IsHlg OrElse d.IsHlg Then
            Throw New InvalidOperationException(
                "HDR-VMAF v1.1.8 没有 HLG 训练模型。请改用 SDR 模型，并把结果视为 lower bound。")
        End If

        Dim hdr = r.IsHdr OrElse d.IsHdr
        Dim is4k = r.Width >= 3000 OrElse r.Height >= 1700
        Dim hfr = r.Fps >= 48.0
        Dim family = If(hdr, "hdr_vmaf_v1.1.8", "vmaf_v1.0.16")
        Dim suffix As String
        If is4k Then
            suffix = If(hfr, "_hfr_3d0h_2160", "_3d0h_2160")
        Else
            suffix = If(hfr, "_hfr_3d0h", "_3d0h")
        End If
        Dim wanted = family & suffix
        Dim found = _models.FirstOrDefault(Function(m) String.Equals(m.Name, wanted, StringComparison.OrdinalIgnoreCase))
        If found Is Nothing Then
            Throw New InvalidOperationException("模型目录中找不到自动选择的模型：" & wanted)
        End If
        AppendLog("自动选择模型：" & found.DisplayName & "  (" & found.Name & ")")
        Return found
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
            If model Is Nothing Then
                model = AutoSelectModel()
            End If
            _usedModel = model

            Dim args = BuildArguments(refPath, distPath, model)
            AppendLog("命令：" & QuoteArgs(args))
            SetStatus("正在启动评分器…")

            _run = New ScorerRun()
            AddHandler _run.ProgressChanged, AddressOf OnProgress
            AddHandler _run.LogLine, AddressOf OnLogLine
            AddHandler _run.Completed, AddressOf OnCompleted
            _run.Start(args, _outputJson)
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

        Dim preset = TryCast(cboHdr.SelectedItem, HdrPreset)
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

    Private Sub OnProgress(sender As Object, e As ScoreProgressEventArgs)
        UI(Sub()
               Dim total As Long = If(_refProbe IsNot Nothing, _refProbe.NbFrames, 0)
               If total > 0 Then
                   progress.Style = ProgressBarStyle.Continuous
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
        grid.Rows.Clear()
        chart.Invalidate()
        btnExport.Enabled = False
        logBox.Clear()
    End Sub

    Private Sub ShowResult(result As VmafxResult)
        lblMean.Text = result.Mean.ToString("F3", CultureInfo.InvariantCulture)
        lblMin.Text = result.Min.ToString("F3", CultureInfo.InvariantCulture)
        lblMax.Text = result.Max.ToString("F3", CultureInfo.InvariantCulture)
        lblFrames.Text = result.FrameCount.ToString(CultureInfo.InvariantCulture)

        grid.SuspendLayout()
        Try
            grid.Rows.Clear()
            For Each f In result.Frames
                grid.Rows.Add(f.Frame, f.Vmaf)
            Next
        Finally
            grid.ResumeLayout()
        End Try
        chart.Invalidate()
        btnExport.Enabled = result.Frames.Count > 0
    End Sub

    Private Sub ChartPaint(sender As Object, e As PaintEventArgs)
        Dim g = e.Graphics
        g.SmoothingMode = SmoothingMode.AntiAlias
        g.Clear(Color.FromArgb(22, 22, 22))

        Dim area = chart.ClientRectangle
        Dim leftMargin = 46
        Dim topMargin = 18
        Dim rightMargin = 14
        Dim bottomMargin = 28
        Dim plot As New Rectangle(leftMargin, topMargin,
                                  Math.Max(1, area.Width - leftMargin - rightMargin),
                                  Math.Max(1, area.Height - topMargin - bottomMargin))

        Dim maxScore As Double = 100.0
        If _usedModel IsNot Nothing AndAlso _usedModel.ScoreMax > 0 Then maxScore = _usedModel.ScoreMax
        If _result IsNot Nothing AndAlso _result.Frames.Count > 0 Then
            maxScore = Math.Max(maxScore, _result.Frames.Max(Function(f) f.Vmaf))
        End If
        If maxScore <= 0 Then maxScore = 100.0

        Using gridPen As New Pen(Color.FromArgb(48, 48, 48), 1)
            For i = 0 To 5
                Dim y = plot.Top + plot.Height * i / 5.0F
                g.DrawLine(gridPen, plot.Left, y, plot.Right, y)
                Dim value = maxScore * (5 - i) / 5.0
                Using f As New Font("Microsoft YaHei UI", 7.5F)
                    g.DrawString(value.ToString("0", CultureInfo.InvariantCulture), f,
                                 New SolidBrush(Color.FromArgb(150, 150, 150)),
                                 New PointF(4, y - 8))
                End Using
            Next
        End Using

        Using axisPen As New Pen(Color.FromArgb(90, 90, 90), 1)
            g.DrawLine(axisPen, plot.Left, plot.Top, plot.Left, plot.Bottom)
            g.DrawLine(axisPen, plot.Left, plot.Bottom, plot.Right, plot.Bottom)
        End Using

        If _result Is Nothing OrElse _result.Frames.Count = 0 Then
            Using f As New Font("Microsoft YaHei UI", 9.0F)
                Dim text = "运行评测后显示逐帧 VMAF 曲线"
                Dim size = g.MeasureString(text, f)
                g.DrawString(text, f, New SolidBrush(Color.FromArgb(140, 140, 140)),
                             plot.Left + (plot.Width - size.Width) / 2,
                             plot.Top + (plot.Height - size.Height) / 2)
            End Using
            Return
        End If

        Dim count = _result.Frames.Count
        Dim points(count - 1) As PointF
        For i = 0 To count - 1
            Dim x = If(count = 1, plot.Left + plot.Width / 2.0F,
                        plot.Left + plot.Width * i / CSng(count - 1))
            Dim value = Math.Max(0.0, Math.Min(maxScore, _result.Frames(i).Vmaf))
            Dim y = plot.Bottom - plot.Height * CSng(value / maxScore)
            points(i) = New PointF(x, y)
        Next

        Using linePen As New Pen(AccentColor, 1.6F)
            If points.Length = 1 Then
                g.FillEllipse(New SolidBrush(AccentColor), points(0).X - 3, points(0).Y - 3, 6, 6)
            Else
                g.DrawLines(linePen, points)
            End If
        End Using

        If _result.Mean > 0 Then
            Dim meanY = plot.Bottom - plot.Height * CSng(Math.Max(0.0, Math.Min(maxScore, _result.Mean)) / maxScore)
            Using meanPen As New Pen(Color.FromArgb(210, 180, 70), 1) With {.DashStyle = DashStyle.Dash}
                g.DrawLine(meanPen, plot.Left, meanY, plot.Right, meanY)
            End Using
            Using f As New Font("Microsoft YaHei UI", 7.5F)
                g.DrawString("mean " & _result.Mean.ToString("F2", CultureInfo.InvariantCulture), f,
                             New SolidBrush(Color.FromArgb(220, 190, 90)),
                             New PointF(plot.Left + 4, meanY - 14))
            End Using
        End If

        Using f As New Font("Microsoft YaHei UI", 7.5F)
            g.DrawString("帧", f, New SolidBrush(Color.FromArgb(160, 160, 160)),
                         New PointF(plot.Right - 12, plot.Bottom + 6))
            g.DrawString("VMAF", f, New SolidBrush(Color.FromArgb(160, 160, 160)),
                         New PointF(4, 2))
        End Using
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
        SetStatus("正在取消…")
        btnCancel.Enabled = False
        _run.Cancel()
    End Sub

    Private Sub SetRunning(running As Boolean)
        _running = running
        btnRun.Enabled = Not running
        btnCancel.Enabled = running
        btnRefresh.Enabled = Not running
        grpInput.Enabled = Not running
        grpOptions.Enabled = Not running
        If running Then
            progress.Style = ProgressBarStyle.Marquee
            progress.Value = 0
        Else
            progress.Style = ProgressBarStyle.Continuous
            If progress.Value >= progress.Maximum Then progress.Value = 0
        End If
    End Sub

    Private Sub SetStatus(text As String)
        UI(Sub() lblStatus.Text = text)
    End Sub

    Private Sub AppendLog(text As String)
        If String.IsNullOrEmpty(text) Then Return
        UI(Sub()
               If logBox Is Nothing Then Return
               logBox.AppendText(DateTime.Now.ToString("HH:mm:ss.fff") & "  " & text & Environment.NewLine)
               logBox.SelectionStart = logBox.TextLength
               logBox.ScrollToCaret()
           End Sub)
    End Sub

    Private Sub UI(action As Action)
        If action Is Nothing Then Return
        If IsHandleCreated AndAlso InvokeRequired Then
            BeginInvoke(action)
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
                Try
                    _run.Cancel()
                    _run.Dispose()
                Catch
                End Try
                _run = Nothing
            End If
        End If
        MyBase.Dispose(disposing)
    End Sub
End Class
