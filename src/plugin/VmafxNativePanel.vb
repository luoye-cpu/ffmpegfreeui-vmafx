Imports System.Diagnostics
Imports System.Drawing
Imports System.Globalization
Imports System.IO
Imports System.Linq
Imports System.Text
Imports System.Text.RegularExpressions
Imports System.Threading.Tasks
Imports System.Windows.Forms
Imports LakeUI

''' <summary>
''' 原生质量评测页布局的 VMAFx 版本。
''' 布局、控件顺序和按钮组织参照 FFmpegFreeUI 6.6.5 的“简易质量评测”，
''' 评分仍由外部 vmafx-score.exe 完成；新增计算后端选择。
''' </summary>
Public Class VmafxNativePanel
    Inherits UserControl

    Private Const BgColorValue As Integer = 24
    Private Const PanelColorValue As Integer = 40
    Private Const TextColorValue As Integer = 220
    Private Const SilverColorValue As Integer = 192
    Private Const MutedColorValue As Integer = 145

    Private Shared ReadOnly BgColor As Color = Color.FromArgb(BgColorValue, BgColorValue, BgColorValue)
    Private Shared ReadOnly TextColor As Color = Color.FromArgb(TextColorValue, TextColorValue, TextColorValue)
    Private Shared ReadOnly SilverColor As Color = Color.FromArgb(SilverColorValue, SilverColorValue, SilverColorValue)
    Private Shared ReadOnly MutedColor As Color = Color.FromArgb(MutedColorValue, MutedColorValue, MutedColorValue)
    Private Shared ReadOnly InputColor As Color = Color.FromArgb(PanelColorValue, PanelColorValue, PanelColorValue)
    Private Shared ReadOnly AccentColor As Color = Color.FromArgb(62, 148, 255)
    Private Shared ReadOnly GoodColor As Color = Color.FromArgb(154, 205, 50)

    Private Enum ScoreBackend
        Auto
        Cpu
        Cuda
    End Enum

    Private Class CompareItem
        Public Property Path As String = ""
        Public Property Status As String = "未评测"
        Public Property Result As VmafxResult
        Public Property ErrorText As String = ""
        Public Property JsonPath As String = ""
        Public ReadOnly Property FileName As String
            Get
                Try
                    Return IO.Path.GetFileName(Path)
                Catch
                    Return Path
                End Try
            End Get
        End Property
    End Class

    Private ReadOnly _items As New List(Of CompareItem)
    Private ReadOnly _models As New List(Of ModelInfo)
    Private ReadOnly _hdrPresets As New List(Of HdrPreset)
    Private _run As ScorerRun
    Private _running As Boolean
    Private _loaded As Boolean
    Private _probeVersion As Integer
    Private _refProbe As ProbeInfo
    Private _usedModel As ModelInfo
    Private _lastResultDir As String
    Private _log As New StringBuilder()
    Private _chartForm As VmafxChartForm

    Private txtRef As ModernTextBox
    Private btnRef As ModernButton
    Private btnAdd As ModernButton
    Private txtDuration As ModernTextBox
    Private txtStart As ModernTextBox
    Private chkPsnr As ModernCheckBox
    Private chkSsim As ModernCheckBox
    Private chkVmaf As ModernCheckBox
    Private chkXpsnr As ModernCheckBox
    Private btnRefresh As ModernButton
    Private cboModel As ModernComboBox
    Private cboSubsample As ModernComboBox
    Private cboPooling As ModernComboBox
    Private cboBackend As ModernComboBox
    Private cboHdr As ModernComboBox
    Private lblBackendHint As Label
    Private lblMedia As Label
    Private list As UltraDetailListView
    Private btnRun As ModernButton
    Private btnRemove As ModernButton
    Private btnRemoveAll As ModernButton
    Private btnClear As ModernButton
    Private btnClearAll As ModernButton
    Private btnExport As ModernButton
    Private btnChart As ModernButton
    Private progress As ExcellentProgressBar
    Private lblStatus As Label
    Private tip As ToolTip

    Public Sub New()
        InitializeUi()
    End Sub

    Private Sub InitializeUi()
        SuspendLayout()
        Dock = DockStyle.Fill
        BackColor = BgColor
        ForeColor = TextColor
        Font = New Font("Microsoft YaHei UI", 9.5F, FontStyle.Regular, GraphicsUnit.Point)
        AutoScaleMode = AutoScaleMode.None

        tip = New ToolTip With {.AutoPopDelay = 15000, .InitialDelay = 400, .ReshowDelay = 100}

        Dim root As New TableLayoutPanel With {
            .Dock = DockStyle.Fill,
            .ColumnCount = 1,
            .RowCount = 8,
            .BackColor = BgColor,
            .Padding = New Padding(20),
            .Margin = New Padding(0)
        }
        root.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 100))
        root.RowStyles.Add(New RowStyle(SizeType.Absolute, 30))
        root.RowStyles.Add(New RowStyle(SizeType.Absolute, 44))
        root.RowStyles.Add(New RowStyle(SizeType.Absolute, 44))
        root.RowStyles.Add(New RowStyle(SizeType.Absolute, 44))
        root.RowStyles.Add(New RowStyle(SizeType.Absolute, 44))
        root.RowStyles.Add(New RowStyle(SizeType.Absolute, 44))
        root.RowStyles.Add(New RowStyle(SizeType.Absolute, 28))
        root.RowStyles.Add(New RowStyle(SizeType.Percent, 100))

        root.Controls.Add(BuildHeader(), 0, 0)
        root.Controls.Add(BuildSourceRow(), 0, 1)
        root.Controls.Add(BuildRangeRow(), 0, 2)
        root.Controls.Add(BuildMetricRow(), 0, 3)
        root.Controls.Add(BuildModelRow(), 0, 4)
        root.Controls.Add(BuildBackendRow(), 0, 5)
        root.Controls.Add(BuildListHeader(), 0, 6)
        root.Controls.Add(BuildResultList(), 0, 7)

        Dim bottom = BuildBottomBar()
        bottom.Dock = DockStyle.Fill

        Dim shell As New TableLayoutPanel With {
            .Dock = DockStyle.Fill,
            .ColumnCount = 1,
            .RowCount = 2,
            .BackColor = BgColor,
            .Margin = New Padding(0)
        }
        shell.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 100))
        shell.RowStyles.Add(New RowStyle(SizeType.Percent, 100))
        shell.RowStyles.Add(New RowStyle(SizeType.Absolute, 64))
        shell.Controls.Add(root, 0, 0)
        shell.Controls.Add(bottom, 0, 1)
        Controls.Add(shell)
        ResumeLayout(False)
    End Sub

    Private Function BuildHeader() As Control
        Dim host As New TableLayoutPanel With {
            .Dock = DockStyle.Fill,
            .ColumnCount = 1,
            .RowCount = 2,
            .BackColor = Color.Transparent,
            .Margin = New Padding(0)
        }
        host.RowStyles.Add(New RowStyle(SizeType.Absolute, 24))
        host.RowStyles.Add(New RowStyle(SizeType.Absolute, 6))
        Dim title As New Label With {
            .Text = "简易质量评测    界面与 FFmpegFreeUI 原生质量评测一致，评分由 VMAFx 后端完成",
            .Dock = DockStyle.Fill,
            .ForeColor = SilverColor,
            .BackColor = Color.Transparent,
            .Font = New Font("Microsoft YaHei UI", 10.0F, FontStyle.Bold),
            .TextAlign = ContentAlignment.MiddleLeft,
            .AutoEllipsis = True,
            .Margin = New Padding(0)
        }
        host.Controls.Add(title, 0, 0)
        Return host
    End Function

    Private Function BuildSourceRow() As Control
        Dim row As New TableLayoutPanel With {
            .Dock = DockStyle.Fill,
            .ColumnCount = 5,
            .RowCount = 1,
            .BackColor = Color.Transparent,
            .Margin = New Padding(0),
            .Padding = New Padding(0, 6, 0, 6)
        }
        row.ColumnStyles.Add(New ColumnStyle(SizeType.Absolute, 140))
        row.ColumnStyles.Add(New ColumnStyle(SizeType.Absolute, 10))
        row.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 100))
        row.ColumnStyles.Add(New ColumnStyle(SizeType.Absolute, 10))
        row.ColumnStyles.Add(New ColumnStyle(SizeType.Absolute, 140))

        btnRef = MakeButton("选择原视频", False)
        btnRef.Dock = DockStyle.Fill
        txtRef = MakeTextBox("原视频文件路径")
        txtRef.Dock = DockStyle.Fill
        btnAdd = MakeButton("添加对比视频", False)
        btnAdd.Dock = DockStyle.Fill

        row.Controls.Add(btnRef, 0, 0)
        row.Controls.Add(txtRef, 2, 0)
        row.Controls.Add(btnAdd, 4, 0)
        AddHandler btnRef.Click, AddressOf BrowseReference
        AddHandler btnAdd.Click, AddressOf BrowseComparisons
        AddHandler txtRef.Leave, AddressOf ProbeReference
        Return row
    End Function

    Private Function BuildRangeRow() As Control
        Dim row As New TableLayoutPanel With {
            .Dock = DockStyle.Fill,
            .ColumnCount = 5,
            .RowCount = 1,
            .BackColor = Color.Transparent,
            .Margin = New Padding(0),
            .Padding = New Padding(0, 6, 0, 6)
        }
        row.ColumnStyles.Add(New ColumnStyle(SizeType.Absolute, 220))
        row.ColumnStyles.Add(New ColumnStyle(SizeType.Absolute, 160))
        row.ColumnStyles.Add(New ColumnStyle(SizeType.Absolute, 230))
        row.ColumnStyles.Add(New ColumnStyle(SizeType.Absolute, 160))
        row.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 100))

        Dim l1 = MakeLabel("进行评测的长度：")
        l1.TextAlign = ContentAlignment.MiddleRight
        txtDuration = MakeTextBox("不写 = 完整全片")
        txtDuration.Dock = DockStyle.Fill
        Dim l2 = MakeLabel("从指定时间开始评测：")
        l2.TextAlign = ContentAlignment.MiddleRight
        txtStart = MakeTextBox("不写 = 从头开始")
        txtStart.Dock = DockStyle.Fill

        row.Controls.Add(l1, 0, 0)
        row.Controls.Add(txtDuration, 1, 0)
        row.Controls.Add(l2, 2, 0)
        row.Controls.Add(txtStart, 3, 0)
        Return row
    End Function

    Private Function BuildMetricRow() As Control
        Dim row As New FlowLayoutPanel With {
            .Dock = DockStyle.Fill,
            .FlowDirection = FlowDirection.LeftToRight,
            .WrapContents = False,
            .BackColor = Color.Transparent,
            .Margin = New Padding(0),
            .Padding = New Padding(0, 6, 0, 6)
        }
        Dim label = MakeLabel("要评测的项目")
        label.Width = 110
        label.TextAlign = ContentAlignment.MiddleLeft
        chkPsnr = MakeCheck("PSNR", False)
        chkSsim = MakeCheck("SSIM", False)
        chkVmaf = MakeCheck("VMAF", True)
        chkXpsnr = MakeCheck("XPSNR", False)
        chkPsnr.Enabled = False
        chkSsim.Enabled = False
        chkXpsnr.Enabled = False
        tip.SetToolTip(chkPsnr, "当前 VMAFx 后端只输出 VMAF；此项保留原布局，暂不计算。")
        tip.SetToolTip(chkSsim, "当前 VMAFx 后端只输出 VMAF；此项保留原布局，暂不计算。")
        tip.SetToolTip(chkXpsnr, "当前 VMAFx 后端只输出 VMAF；此项保留原布局，暂不计算。")
        row.Controls.Add(label)
        row.Controls.Add(chkPsnr)
        row.Controls.Add(chkSsim)
        row.Controls.Add(chkVmaf)
        row.Controls.Add(chkXpsnr)
        Dim hint As New Label With {
            .Text = "当前后端仅 VMAF；另三项保留原生布局",
            .ForeColor = MutedColor,
            .BackColor = Color.Transparent,
            .AutoSize = False,
            .Width = 340,
            .Height = 28,
            .TextAlign = ContentAlignment.MiddleLeft,
            .Margin = New Padding(12, 2, 0, 0)
        }
        row.Controls.Add(hint)
        Return row
    End Function

    Private Function BuildModelRow() As Control
        Dim row As New TableLayoutPanel With {
            .Dock = DockStyle.Fill,
            .ColumnCount = 7,
            .RowCount = 1,
            .BackColor = Color.Transparent,
            .Margin = New Padding(0),
            .Padding = New Padding(0, 6, 0, 6)
        }
        row.ColumnStyles.Add(New ColumnStyle(SizeType.Absolute, 60))
        row.ColumnStyles.Add(New ColumnStyle(SizeType.Absolute, 10))
        row.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 100))
        row.ColumnStyles.Add(New ColumnStyle(SizeType.Absolute, 10))
        row.ColumnStyles.Add(New ColumnStyle(SizeType.Absolute, 170))
        row.ColumnStyles.Add(New ColumnStyle(SizeType.Absolute, 10))
        row.ColumnStyles.Add(New ColumnStyle(SizeType.Absolute, 190))

        btnRefresh = MakeButton("刷新", False)
        btnRefresh.Dock = DockStyle.Fill
        cboModel = MakeCombo()
        cboModel.Dock = DockStyle.Fill
        cboSubsample = MakeCombo()
        cboSubsample.Dock = DockStyle.Fill
        cboSubsample.Items.AddRange({"SubSample 1", "SubSample 2", "SubSample 3", "SubSample 5", "SubSample 10", "SubSample 15"})
        cboSubsample.SelectedIndex = 0
        cboPooling = MakeCombo()
        cboPooling.Dock = DockStyle.Fill
        cboPooling.Items.AddRange({"Pooling: mean", "Pooling: harmonic_mean", "Pooling: min"})
        cboPooling.SelectedIndex = 0

        row.Controls.Add(btnRefresh, 0, 0)
        row.Controls.Add(cboModel, 2, 0)
        row.Controls.Add(cboSubsample, 4, 0)
        row.Controls.Add(cboPooling, 6, 0)
        AddHandler btnRefresh.Click, AddressOf RefreshModels
        Return row
    End Function

    Private Function BuildBackendRow() As Control
        Dim row As New TableLayoutPanel With {
            .Dock = DockStyle.Fill,
            .ColumnCount = 7,
            .RowCount = 1,
            .BackColor = Color.Transparent,
            .Margin = New Padding(0),
            .Padding = New Padding(0, 6, 0, 6)
        }
        row.ColumnStyles.Add(New ColumnStyle(SizeType.Absolute, 120))
        row.ColumnStyles.Add(New ColumnStyle(SizeType.Absolute, 220))
        row.ColumnStyles.Add(New ColumnStyle(SizeType.Absolute, 10))
        row.ColumnStyles.Add(New ColumnStyle(SizeType.Absolute, 140))
        row.ColumnStyles.Add(New ColumnStyle(SizeType.Absolute, 260))
        row.ColumnStyles.Add(New ColumnStyle(SizeType.Absolute, 10))
        row.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 100))

        Dim label = MakeLabel("评分后端：")
        label.TextAlign = ContentAlignment.MiddleRight
        cboBackend = MakeCombo()
        cboBackend.Dock = DockStyle.Fill
        cboBackend.Items.AddRange({"自动（优先 CUDA）", "CPU（兼容）", "GPU（CUDA）"})
        cboBackend.SelectedIndex = 0
        AddHandler cboBackend.SelectedIndexChanged, AddressOf BackendChanged

        Dim hdrLabel = MakeLabel("HDR 色彩：")
        hdrLabel.TextAlign = ContentAlignment.MiddleRight
        cboHdr = MakeCombo()
        cboHdr.Dock = DockStyle.Fill
        _hdrPresets.Add(New HdrPreset With {.Display = "自动（读取容器元数据）"})
        _hdrPresets.Add(New HdrPreset With {
            .Display = "PQ / BT.2020 / TV",
            .Range = "limited", .Primaries = "bt2020", .Trc = "pq", .Matrix = "bt2020nc"
        })
        _hdrPresets.Add(New HdrPreset With {
            .Display = "HLG / BT.2020 / TV（HDR-VMAF 不支持）",
            .Range = "limited", .Primaries = "bt2020", .Trc = "arib-std-b67", .Matrix = "bt2020nc"
        })
        _hdrPresets.Add(New HdrPreset With {
            .Display = "SDR / BT.709 / TV",
            .Range = "limited", .Primaries = "bt709", .Trc = "bt709", .Matrix = "bt709"
        })
        For Each preset In _hdrPresets
            cboHdr.Items.Add(preset.Display)
        Next
        cboHdr.SelectedIndex = 0

        lblBackendHint = New Label With {
            .Text = "",
            .ForeColor = MutedColor,
            .BackColor = Color.Transparent,
            .AutoSize = False,
            .Dock = DockStyle.Fill,
            .TextAlign = ContentAlignment.MiddleLeft,
            .AutoEllipsis = True,
            .Margin = New Padding(0)
        }
        row.Controls.Add(label, 0, 0)
        row.Controls.Add(cboBackend, 1, 0)
        row.Controls.Add(hdrLabel, 3, 0)
        row.Controls.Add(cboHdr, 4, 0)
        row.Controls.Add(lblBackendHint, 6, 0)
        Return row
    End Function

    Private Function BuildListHeader() As Control
        Dim host As New TableLayoutPanel With {
            .Dock = DockStyle.Fill,
            .ColumnCount = 1,
            .RowCount = 1,
            .BackColor = Color.Transparent,
            .Margin = New Padding(0)
        }
        lblMedia = New Label With {
            .Text = "对比文件列表    这里放编码之后的文件；原文件放最上面的文本框。",
            .Dock = DockStyle.Fill,
            .ForeColor = SilverColor,
            .BackColor = Color.Transparent,
            .TextAlign = ContentAlignment.BottomLeft,
            .AutoEllipsis = True,
            .Margin = New Padding(0, 0, 0, 2)
        }
        host.Controls.Add(lblMedia, 0, 0)
        Return host
    End Function

    Private Function BuildResultList() As Control
        list = New UltraDetailListView With {
            .Dock = DockStyle.Fill,
            .BorderColor = Color.FromArgb(80, 220, 220, 220),
            .BorderSize = 0,
            .BorderRadius = 10,
            .BackgroundColor = Color.FromArgb(PanelColorValue, PanelColorValue, PanelColorValue),
            .HeaderBackColor = Color.Transparent,
            .HeaderForeColor = TextColor,
            .HeaderBorderColor = Color.FromArgb(80, 220, 220, 220),
            .HeaderHeight = 40,
            .ItemForeColor = TextColor,
            .ItemHoverBackColor = Color.FromArgb(52, 52, 52),
            .ItemSelectedBackColor = Color.FromArgb(70, 70, 70),
            .ItemCornerRadius = 10,
            .ItemPadding = New Padding(10, 5, 10, 5),
            .AllowDragReorder = True,
            .MultiSelect = True,
            .Margin = New Padding(0)
        }
        list.Columns.Add(New UltraDetailListView.ListColumn("文件", 350))
        list.Columns.Add(New UltraDetailListView.ListColumn("PSNR", 80))
        list.Columns.Add(New UltraDetailListView.ListColumn("SSIM", 80))
        list.Columns.Add(New UltraDetailListView.ListColumn("VMAF", 80))
        list.Columns.Add(New UltraDetailListView.ListColumn("XPSNR", 80))
        list.Columns.Add(New UltraDetailListView.ListColumn("状态", 220))
        Return list
    End Function

    Private Function BuildBottomBar() As Control
        Dim host As New TableLayoutPanel With {
            .Dock = DockStyle.Fill,
            .ColumnCount = 1,
            .RowCount = 3,
            .BackColor = Color.Transparent,
            .Margin = New Padding(0)
        }
        host.RowStyles.Add(New RowStyle(SizeType.Absolute, 4))
        host.RowStyles.Add(New RowStyle(SizeType.Absolute, 22))
        host.RowStyles.Add(New RowStyle(SizeType.Absolute, 36))
        host.Height = 64
        host.MinimumSize = New Size(0, 64)
        host.MaximumSize = New Size(0, 64)

        progress = New ExcellentProgressBar With {
            .Dock = DockStyle.Fill,
            .Minimum = 0,
            .Maximum = 100,
            .Value = 0,
            .TrackColor = Color.FromArgb(48, 48, 48),
            .FillColor = AccentColor,
            .FillGradientColor = Color.FromArgb(100, 180, 255),
            .BorderRadius = 2,
            .Margin = New Padding(0, 0, 0, 2)
        }
        host.Controls.Add(progress, 0, 0)

        lblStatus = New Label With {
            .Text = "就绪",
            .Dock = DockStyle.Fill,
            .ForeColor = MutedColor,
            .BackColor = Color.Transparent,
            .TextAlign = ContentAlignment.MiddleLeft,
            .AutoEllipsis = True,
            .Margin = New Padding(0)
        }
        host.Controls.Add(lblStatus, 0, 1)

        Dim bar As New TableLayoutPanel With {
            .Dock = DockStyle.Fill,
            .ColumnCount = 13,
            .RowCount = 1,
            .BackColor = Color.Transparent,
            .Margin = New Padding(0)
        }
        For Each w As Integer In New Integer() {100, 10, 100, 10, 100, 10, 100, 10, 100}
            bar.ColumnStyles.Add(New ColumnStyle(SizeType.Absolute, w))
        Next
        bar.ColumnStyles.Add(New ColumnStyle(SizeType.Percent, 100))
        bar.ColumnStyles.Add(New ColumnStyle(SizeType.Absolute, 117))
        bar.ColumnStyles.Add(New ColumnStyle(SizeType.Absolute, 10))
        bar.ColumnStyles.Add(New ColumnStyle(SizeType.Absolute, 100))

        btnRun = MakeButton("开始评测", True)
        btnRun.ForeColor = GoodColor
        btnRun.Dock = DockStyle.Fill
        btnRemove = MakeButton("移除文件", False)
        btnRemove.ForeColor = Color.IndianRed
        btnRemove.Dock = DockStyle.Fill
        btnRemoveAll = MakeButton("移除全部", False)
        btnRemoveAll.ForeColor = Color.IndianRed
        btnRemoveAll.Dock = DockStyle.Fill
        btnClear = MakeButton("清除记录", False)
        btnClear.Dock = DockStyle.Fill
        btnClearAll = MakeButton("清除全部", False)
        btnClearAll.Dock = DockStyle.Fill
        btnExport = MakeButton("导出记录", False)
        btnExport.Dock = DockStyle.Fill
        btnChart = MakeButton("图表窗口", False)
        btnChart.Dock = DockStyle.Fill

        bar.Controls.Add(btnRun, 0, 0)
        bar.Controls.Add(btnClear, 2, 0)
        bar.Controls.Add(btnClearAll, 4, 0)
        bar.Controls.Add(btnRemove, 6, 0)
        bar.Controls.Add(btnRemoveAll, 8, 0)
        bar.Controls.Add(btnExport, 10, 0)
        bar.Controls.Add(btnChart, 12, 0)

        AddHandler btnRun.Click, AddressOf RunOrCancel
        AddHandler btnRemove.Click, AddressOf RemoveSelected
        AddHandler btnRemoveAll.Click, AddressOf RemoveAll
        AddHandler btnClear.Click, AddressOf ClearSelectedRecords
        AddHandler btnClearAll.Click, AddressOf ClearAllRecords
        AddHandler btnExport.Click, AddressOf ExportRecords
        AddHandler btnChart.Click, AddressOf OpenChart

        host.Controls.Add(bar, 0, 2)
        Return host
    End Function

    Private Shared Function MakeLabel(text As String) As Label
        Return New Label With {
            .Text = text,
            .ForeColor = SilverColor,
            .BackColor = Color.Transparent,
            .AutoSize = False,
            .Dock = DockStyle.Fill,
            .TextAlign = ContentAlignment.MiddleLeft,
            .Margin = New Padding(0),
            .AutoEllipsis = True
        }
    End Function

    Private Shared Function MakeTextBox(waterText As String) As ModernTextBox
        Return New ModernTextBox With {
            .BackColor1 = Color.FromArgb(PanelColorValue, PanelColorValue, PanelColorValue),
            .BorderColor = Color.Transparent,
            .BorderColorFocus = Color.FromArgb(80, 220, 220, 220),
            .BorderRadius = 10,
            .CaretColor = Color.FromArgb(220, 220, 220),
            .ForeColor = TextColor,
            .Font = New Font("Microsoft YaHei UI", 9.5F),
            .Margin = New Padding(0),
            .Padding = New Padding(10, 0, 10, 0),
            .SelectionColor = Color.FromArgb(PanelColorValue, PanelColorValue, PanelColorValue),
            .WaterText = waterText,
            .WaterTextForeColor = Color.FromArgb(120, 255, 255, 255)
        }
    End Function

    Private Shared Function MakeCombo() As ModernComboBox
        Return New ModernComboBox With {
            .BackColor1 = Color.FromArgb(PanelColorValue, PanelColorValue, PanelColorValue),
            .BorderRadius = 10,
            .BorderSize = 0,
            .ForeColor = TextColor,
            .Font = New Font("Microsoft YaHei UI", 9.5F),
            .Margin = New Padding(0),
            .Padding = New Padding(10, 0, 10, 0),
            .DropDownBackdropMode = LakeUI.PopupBackdropMode.Auto,
            .DropDownMode = ModernComboBox.DropDownDisplayMode.Overlay,
            .DropDownPadding = New Padding(10),
            .DropDownItemHeight = 32,
            .WaterTextForeColor = Color.FromArgb(120, 255, 255, 255)
        }
    End Function

    Private Shared Function MakeCheck(text As String, checked As Boolean) As ModernCheckBox
        Return New ModernCheckBox With {
            .Text = text,
            .Checked = checked,
            .AutoSize = True,
            .BoxBorderRadius = 5,
            .BoxBorderSize = 0,
            .BoxCheckedBackColor = Color.OliveDrab,
            .BoxInnerPadding = 6,
            .BoxSize = 22,
            .BoxTextSpacing = 10,
            .BoxUncheckedBackColor = Color.FromArgb(40, 220, 220, 220),
            .ForeColor = TextColor,
            .Padding = New Padding(0, 0, 25, 0),
            .Margin = New Padding(0, 2, 0, 0)
        }
    End Function

    Private Shared Function MakeButton(text As String, accent As Boolean) As ModernButton
        Dim b As New ModernButton With {
            .Text = text,
            .Height = 32,
            .Width = 100,
            .BackColor1 = If(accent, Color.FromArgb(40, 220, 220, 220), Color.FromArgb(40, 220, 220, 220)),
            .ForeColor = TextColor,
            .BorderSize = 0,
            .BorderRadius = 10,
            .Font = New Font("Microsoft YaHei UI", 9.0F),
            .Cursor = Cursors.Hand,
            .Margin = New Padding(0)
        }
        b.HoverBackColor1 = Color.FromArgb(60, 220, 220, 220)
        b.PressedBackColor1 = Color.FromArgb(80, 220, 220, 220)
        b.HoverBackColor2 = b.HoverBackColor1
        b.PressedBackColor2 = b.PressedBackColor1
        Return b
    End Function

    Protected Overrides Sub OnLoad(e As EventArgs)
        MyBase.OnLoad(e)
        If _loaded Then Return
        _loaded = True
        UpdateBackendHint()
        RefreshModels(Nothing, EventArgs.Empty)
        ProbeReference(Nothing, EventArgs.Empty)
    End Sub

    Private Sub BrowseReference(sender As Object, e As EventArgs)
        Using dlg As New OpenFileDialog With {
            .Title = "选择原视频",
            .Filter = VideoFilter()
        }
            If dlg.ShowDialog(Me) = DialogResult.OK Then
                txtRef.Text = dlg.FileName
                ProbeReference(Nothing, EventArgs.Empty)
            End If
        End Using
    End Sub

    Private Sub BrowseComparisons(sender As Object, e As EventArgs)
        Using dlg As New OpenFileDialog With {
            .Title = "添加对比视频",
            .Filter = VideoFilter(),
            .Multiselect = True
        }
            If dlg.ShowDialog(Me) <> DialogResult.OK Then Return
            For Each file In dlg.FileNames
                AddComparison(file)
            Next
            SetStatus("已添加 " & dlg.FileNames.Length & " 个对比视频")
        End Using
    End Sub

    Private Shared Function VideoFilter() As String
        Return "视频文件|*.mp4;*.mkv;*.mov;*.y4m;*.webm;*.avi;*.ts;*.m2ts;*.mxf|所有文件|*.*"
    End Function

    Private Sub AddComparison(path As String)
        If String.IsNullOrWhiteSpace(path) Then Return
        If _items.Any(Function(x) String.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase)) Then Return
        Dim item As New CompareItem With {.Path = path}
        _items.Add(item)
        Dim row As New UltraDetailListView.ListItem(
            New UltraDetailListView.ListSubItem(item.FileName),
            New UltraDetailListView.ListSubItem("—"),
            New UltraDetailListView.ListSubItem("—"),
            New UltraDetailListView.ListSubItem("—"),
            New UltraDetailListView.ListSubItem("—"),
            New UltraDetailListView.ListSubItem("未评测"))
        row.Tag = item
        list.Items.Add(row)
    End Sub

    Private Sub ProbeReference(sender As Object, e As EventArgs)
        Dim path = txtRef.Text.Trim()
        If Not File.Exists(path) Then
            lblMedia.Text = "对比文件列表    这里放编码之后的文件；原文件放最上面的文本框。"
            Return
        End If

        Dim version = Threading.Interlocked.Increment(_probeVersion)
        lblMedia.Text = "正在读取原视频媒体信息…"
        Task.Run(Sub()
                     Try
                         Dim probe = ScorerRun.Probe(path)
                         UI(Sub()
                                If version <> _probeVersion Then Return
                                _refProbe = probe
                                lblMedia.Text = "原视频：" & probe.Summary & "    对比文件列表如下"
                             End Sub)
                     Catch ex As Exception
                         UI(Sub()
                                If version <> _probeVersion Then Return
                                lblMedia.Text = "媒体信息读取失败：" & ex.Message
                            End Sub)
                     End Try
                 End Sub)
    End Sub

    Private Sub RefreshModels(sender As Object, e As EventArgs)
        If _running Then Return
        btnRefresh.Enabled = False
        SetStatus("正在读取模型列表…")
        Task.Run(Sub()
                     Try
                         Dim models = ScorerRun.ListModels()
                         UI(Sub()
                                FillModels(models)
                                SetStatus("就绪")
                             End Sub)
                     Catch ex As Exception
                         UI(Sub()
                                AppendLog("模型列表读取失败：" & ex.Message)
                                SetStatus("模型列表读取失败")
                             End Sub)
                     End Try
                 End Sub)
    End Sub

    Private Sub FillModels(models As List(Of ModelInfo))
        Dim previous = SelectedModel()
        Dim previousName = If(previous Is Nothing, "", previous.Name)
        _models.Clear()
        _models.AddRange(models)
        cboModel.Items.Clear()
        cboModel.Items.Add("AUTO（按原视频自动选择）")
        For Each model In _models
            cboModel.Items.Add(model.DisplayName)
        Next

        Dim index = 0
        If previousName <> "" Then
            For i = 0 To _models.Count - 1
                If String.Equals(_models(i).Name, previousName, StringComparison.OrdinalIgnoreCase) Then
                    index = i + 1
                    Exit For
                End If
            Next
        End If
        If cboModel.Items.Count > 0 Then cboModel.SelectedIndex = index
    End Sub

    Private Function SelectedModel() As ModelInfo
        Dim index = cboModel.SelectedIndex
        If index <= 0 OrElse index > _models.Count Then Return Nothing
        Return _models(index - 1)
    End Function

    Private Function PickModel() As ModelInfo
        Dim selected = SelectedModel()
        If selected IsNot Nothing Then Return selected

        Dim probe = _refProbe
        If probe Is Nothing OrElse probe.Width <= 0 Then
            probe = ScorerRun.Probe(txtRef.Text.Trim())
            _refProbe = probe
        End If

        Dim is4k = Math.Max(probe.Width, probe.Height) >= 3840
        Dim fpsKnown = Double.IsFinite(probe.Fps) AndAlso probe.Fps > 0
        Dim hfr = fpsKnown AndAlso probe.Fps >= 48
        Dim candidates = _models.Where(Function(m) m IsNot Nothing AndAlso m.Is4K = is4k).ToList()
        Dim chosen As ModelInfo = Nothing
        If probe.IsHdr Then chosen = SelectTierModel(candidates.Where(Function(m) m.Hdr), is4k, hfr)
        If chosen Is Nothing Then chosen = SelectTierModel(candidates.Where(Function(m) Not m.Hdr), is4k, hfr)
        If chosen Is Nothing Then
            Throw New InvalidOperationException("没有找到适用的 V1/V0 模型，请刷新模型列表或手动选择。")
        End If
        AppendLog("AUTO → " & chosen.DisplayName & "（" & chosen.Name & "）")
        Return chosen
    End Function

    Private Shared Function SelectTierModel(candidates As IEnumerable(Of ModelInfo), is4k As Boolean, hfr As Boolean) As ModelInfo
        Dim result = candidates.
            Where(Function(m) m.MajorVersion = 1 AndAlso (hfr OrElse Not m.IsHfr)).
            OrderByDescending(Function(m) hfr AndAlso m.IsHfr).
            ThenBy(Function(m) If(m.ViewingDistanceLabel = If(is4k, "1.5H", "3H"), 0, 1)).
            ThenByDescending(Function(m) m.ParsedVersion).
            ThenBy(Function(m) m.Name, StringComparer.OrdinalIgnoreCase).
            FirstOrDefault()
        If result IsNot Nothing Then Return result
        Return candidates.
            Where(Function(m) m.MajorVersion = 0 AndAlso
                              If(m.Name, "").Contains("neg", StringComparison.OrdinalIgnoreCase)).
            OrderByDescending(Function(m) m.ParsedVersion).
            FirstOrDefault()
    End Function

    Private Function SelectedBackend() As ScoreBackend
        Select Case cboBackend.SelectedIndex
            Case 1 : Return ScoreBackend.Cpu
            Case 2 : Return ScoreBackend.Cuda
            Case Else : Return ScoreBackend.Auto
        End Select
    End Function

    Private Shared Function BackendKey(backend As ScoreBackend) As String
        Select Case backend
            Case ScoreBackend.Cpu : Return ScorerRun.BackendCpu
            Case ScoreBackend.Cuda : Return ScorerRun.BackendCuda
            Case Else : Return ScorerRun.BackendAuto
        End Select
    End Function

    Private Sub BackendChanged(sender As Object, e As EventArgs)
        UpdateBackendHint()
    End Sub

    Private Sub UpdateBackendHint()
        If lblBackendHint Is Nothing Then Return
        Dim cudaAvailable = ScorerRun.CudaScorerAvailable
        Select Case SelectedBackend()
            Case ScoreBackend.Cpu
                lblBackendHint.Text = "CPU 后端：使用 vmafx-score.exe"
                lblBackendHint.ForeColor = MutedColor
            Case ScoreBackend.Cuda
                If cudaAvailable Then
                    lblBackendHint.Text = "CUDA 后端：使用 vmafx-score-cuda.exe"
                    lblBackendHint.ForeColor = GoodColor
                Else
                    lblBackendHint.Text = "CUDA 后端未安装：需要 vmafx-score-cuda.exe"
                    lblBackendHint.ForeColor = Color.IndianRed
                End If
            Case Else
                lblBackendHint.Text = If(cudaAvailable,
                    "自动：已检测到 CUDA 后端",
                    "自动：未检测到 CUDA，使用 CPU 后端")
                lblBackendHint.ForeColor = If(cudaAvailable, GoodColor, MutedColor)
        End Select
    End Sub

    Private Async Sub RunOrCancel(sender As Object, e As EventArgs)
        If _running Then
            CancelRun()
            Return
        End If

        Dim refPath = txtRef.Text.Trim()
        If Not File.Exists(refPath) Then
            MessageBox.Show(Me, "请选择存在的原视频。", "VMAFx 质量评测", MessageBoxButtons.OK, MessageBoxIcon.Warning)
            Return
        End If
        If _items.Count = 0 Then
            MessageBox.Show(Me, "请先添加至少一个对比视频。", "VMAFx 质量评测", MessageBoxButtons.OK, MessageBoxIcon.Warning)
            Return
        End If

        Dim backend = SelectedBackend()
        Dim scorer = ScorerRun.ScorerPathFor(BackendKey(backend))
        If backend = ScoreBackend.Cuda AndAlso Not File.Exists(scorer) Then
            Dim message = String.Join(Environment.NewLine, New String() {
                "当前包没有 CUDA 评分器：",
                scorer,
                "",
                "请安装 CUDA 后端，或把「评分后端」改为「自动/CPU」。"
            })
            MessageBox.Show(Me, message, "VMAFx 质量评测", MessageBoxButtons.OK, MessageBoxIcon.Warning)
            Return
        End If
        If Not File.Exists(scorer) Then
            MessageBox.Show(Me, "找不到评分器：" & Environment.NewLine & scorer, "VMAFx 质量评测",
                            MessageBoxButtons.OK, MessageBoxIcon.Error)
            Return
        End If

        Dim model As ModelInfo
        Try
            model = PickModel()
        Catch ex As Exception
            MessageBox.Show(Me, ex.Message, "VMAFx 质量评测", MessageBoxButtons.OK, MessageBoxIcon.Warning)
            Return
        End Try

        _usedModel = model
        SetRunning(True)
        _log.Clear()
        AppendLog("开始批量评测")
        AppendLog("原视频：" & refPath)
        AppendLog("后端：" & cboBackend.Text & " → " & scorer)
        AppendLog("模型：" & model.DisplayName & "（" & model.Name & "）")

        For Each item In _items.ToList()
            If Not _running Then Exit For
            item.Status = "等待"
            UpdateRow(item)
        Next

        Dim total = _items.Count
        Dim completedCount = 0
        For Each item In _items.ToList()
            If Not _running Then Exit For
            item.Status = "评测中…"
            item.ErrorText = ""
            UpdateRow(item)
            SetStatus("(" & (completedCount + 1) & "/" & total & ") " & item.FileName)

            Dim jsonPath = NewResultPath()
            item.JsonPath = jsonPath
            Dim args As List(Of String)
            Try
                args = BuildArguments(refPath, item.Path, model, backend, jsonPath)
            Catch ex As Exception
                item.Status = "参数错误"
                item.ErrorText = ex.Message
                UpdateRow(item)
                completedCount += 1
                Continue For
            End Try

            Dim run As New ScorerRun()
            _run = run
            Dim completion As New TaskCompletionSource(Of ScoreCompletedEventArgs)()
            AddHandler run.ProgressChanged, Sub(s, args2)
                                                  UI(Sub()
                                                         progress.Maximum = Math.Max(1, total)
                                                         progress.Value = Math.Min(progress.Maximum, completedCount)
                                                         SetStatus("(" & (completedCount + 1) & "/" & total & ") " &
                                                                   item.FileName & " · 帧 " & args2.Frame &
                                                                   " · " & args2.Fps.ToString("F2", CultureInfo.InvariantCulture) & " fps")
                                                     End Sub)
                                             End Sub
            AddHandler run.LogLine, Sub(s, line) AppendLog(line)
            AddHandler run.Completed, Sub(s, args2) completion.TrySetResult(args2)

            Try
                run.Start(args, jsonPath, scorer)
                Dim completed = Await completion.Task
                run.Dispose()
                _run = Nothing

                If completed.Cancelled Then
                    item.Status = "已取消"
                    UpdateRow(item)
                    Exit For
                End If
                If completed.ExitCode <> 0 Then
                    item.Status = "失败"
                    item.ErrorText = ExplainFailure(completed.StdErr)
                    UpdateRow(item)
                    AppendLog(item.FileName & " 失败：" & item.ErrorText)
                Else
                    Dim result = ScorerRun.ReadResult(completed.JsonPath)
                    item.Result = result
                    item.Status = "完成"
                    item.ErrorText = ""
                    UpdateRow(item)
                    AppendLog(item.FileName & "：mean=" & result.Mean.ToString("F6", CultureInfo.InvariantCulture) &
                              " · " & result.FrameCount & " 帧")
                End If
            Catch ex As Exception
                item.Status = "失败"
                item.ErrorText = ex.Message
                UpdateRow(item)
                AppendLog(item.FileName & " 异常：" & ex.ToString())
                Try
                    If _run IsNot Nothing Then _run.Dispose()
                Catch
                End Try
                _run = Nothing
            End Try
            completedCount += 1
        Next

        SetRunning(False)
        Dim success = _items.Where(Function(x) x.Result IsNot Nothing).Count()
        SetStatus("完成：成功 " & success & " / " & _items.Count & " 个对比视频")
        progress.Value = progress.Maximum
    End Sub

    Private Sub CancelRun()
        If _run Is Nothing Then Return
        SetStatus("正在取消…")
        Try
            _run.Cancel()
        Catch
        End Try
        _running = False
        btnRun.Text = "开始评测"
        btnRun.ForeColor = GoodColor
    End Sub

    Private Function BuildArguments(refPath As String, distPath As String, model As ModelInfo,
                                    backend As ScoreBackend, jsonPath As String) As List(Of String)
        Dim args As New List(Of String) From {
            "score", "--ref", refPath, "--dist", distPath,
            "--model", model.Path, "--json", jsonPath,
            "--ffmpeg", ScorerRun.FfmpegPath, "--ffprobe", ScorerRun.FfprobePath
        }

        Dim duration = txtDuration.Text.Trim()
        If duration <> "" AndAlso duration <> "0" Then
            If Not Regex.IsMatch(duration, "^\d+(\.\d+)?$") Then
                Throw New InvalidOperationException("评测长度必须是秒数，留空表示全片。")
            End If
            args.Add("--trim-duration") : args.Add(duration)
        End If

        Dim start = txtStart.Text.Trim()
        If start <> "" AndAlso start <> "0" Then
            If Not Regex.IsMatch(start, "^\d+(\.\d+)?$") Then
                Throw New InvalidOperationException("开始时间必须是秒数，留空表示从头开始。")
            End If
            args.Add("--trim-start") : args.Add(start)
        End If

        Dim subsample = 1
        If cboSubsample.SelectedIndex > 0 Then
            Dim text = cboSubsample.Text
            Dim match = Regex.Match(text, "(\d+)")
            If match.Success Then Integer.TryParse(match.Groups(1).Value, subsample)
        End If
        If subsample > 1 Then
            args.Add("--subsample") : args.Add(subsample.ToString(CultureInfo.InvariantCulture))
        End If

        If cboPooling.SelectedIndex = 1 Then
            ' vmafx-score 当前直接输出 mean/min/max/harmonic_mean；此处保留原生 Pooling 控件，
            ' 仅把 harmonic_mean 作为显式选项时写入未来的兼容参数，不改变默认输出。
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

        If backend = ScoreBackend.Cpu Then args.Add("--gpu-off")
        Return args
    End Function

    Private Function SelectedHdrPreset() As HdrPreset
        Dim index = cboHdr.SelectedIndex
        If index < 0 OrElse index >= _hdrPresets.Count Then Return Nothing
        Return _hdrPresets(index)
    End Function

    Private Sub UpdateRow(item As CompareItem)
        If list Is Nothing Then Return
        Dim index = _items.IndexOf(item)
        If index < 0 OrElse index >= list.Items.Count Then Return
        Dim row = list.Items(index)
        If row.SubItems.Count < 6 Then Return
        row.SubItems(0).Text = item.FileName
        row.SubItems(1).Text = "—"
        row.SubItems(2).Text = "—"
        If item.Result IsNot Nothing Then
            row.SubItems(3).Text = item.Result.Mean.ToString("F3", CultureInfo.InvariantCulture)
            row.SubItems(4).Text = "—"
            row.SubItems(5).Text = item.Status & " · " & item.Result.FrameCount & " 帧"
        Else
            row.SubItems(3).Text = "—"
            row.SubItems(4).Text = "—"
            row.SubItems(5).Text = If(String.IsNullOrEmpty(item.ErrorText), item.Status, item.ErrorText)
        End If
    End Sub

    Private Sub RemoveSelected(sender As Object, e As EventArgs)
        If _running OrElse list.SelectedItems Is Nothing OrElse list.SelectedItems.Count = 0 Then Return
        Dim selected = list.SelectedItems.Cast(Of UltraDetailListView.ListItem)().
            Select(Function(row) TryCast(row.Tag, CompareItem)).
            Where(Function(x) x IsNot Nothing).ToList()
        For Each item In selected
            Dim index = _items.IndexOf(item)
            If index >= 0 Then
                _items.RemoveAt(index)
                list.Items.RemoveAt(index)
            End If
        Next
        SetStatus("已移除 " & selected.Count & " 个对比视频")
    End Sub

    Private Sub RemoveAll(sender As Object, e As EventArgs)
        If _running Then Return
        _items.Clear()
        list.Items.Clear()
        SetStatus("对比列表已清空")
    End Sub

    Private Sub ClearSelectedRecords(sender As Object, e As EventArgs)
        If _running OrElse list.SelectedItems Is Nothing Then Return
        For Each row In list.SelectedItems.Cast(Of UltraDetailListView.ListItem)()
            Dim item = TryCast(row.Tag, CompareItem)
            If item Is Nothing Then Continue For
            item.Result = Nothing
            item.Status = "未评测"
            item.ErrorText = ""
            item.JsonPath = ""
            UpdateRow(item)
        Next
    End Sub

    Private Sub ClearAllRecords(sender As Object, e As EventArgs)
        If _running Then Return
        For Each item In _items
            item.Result = Nothing
            item.Status = "未评测"
            item.ErrorText = ""
            item.JsonPath = ""
            UpdateRow(item)
        Next
        progress.Value = 0
        SetStatus("记录已清除")
    End Sub

    Private Sub ExportRecords(sender As Object, e As EventArgs)
        Dim done = _items.Where(Function(x) x.Result IsNot Nothing).ToList()
        If done.Count = 0 Then
            MessageBox.Show(Me, "还没有可导出的评测结果。", "导出记录", MessageBoxButtons.OK, MessageBoxIcon.Information)
            Return
        End If
        Using dlg As New SaveFileDialog With {
            .Title = "导出 VMAFx 评测记录",
            .Filter = "CSV 文件|*.csv",
            .FileName = "vmafx_" & DateTime.Now.ToString("yyyyMMdd_HHmmss") & ".csv",
            .InitialDirectory = If(Directory.Exists(_lastResultDir), _lastResultDir,
                                   Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments))
        }
            If dlg.ShowDialog(Me) <> DialogResult.OK Then Return
            Try
                Using writer As New StreamWriter(dlg.FileName, False, New UTF8Encoding(True))
                    writer.WriteLine("file,status,vmaf_mean,vmaf_min,vmaf_max,frames,error")
                    For Each item In _items
                        Dim mean = "", mn = "", mx = "", frames = ""
                        If item.Result IsNot Nothing Then
                            mean = item.Result.Mean.ToString("F6", CultureInfo.InvariantCulture)
                            mn = item.Result.Min.ToString("F6", CultureInfo.InvariantCulture)
                            mx = item.Result.Max.ToString("F6", CultureInfo.InvariantCulture)
                            frames = item.Result.FrameCount.ToString(CultureInfo.InvariantCulture)
                        End If
                        writer.WriteLine(String.Join(",", Csv(item.Path), Csv(item.Status), mean, mn, mx, frames,
                                                          Csv(item.ErrorText)))
                    Next
                End Using
                MessageBox.Show(Me, "已导出：" & Environment.NewLine & dlg.FileName, "导出记录",
                                MessageBoxButtons.OK, MessageBoxIcon.Information)
            Catch ex As Exception
                MessageBox.Show(Me, "导出失败：" & ex.Message, "导出记录", MessageBoxButtons.OK, MessageBoxIcon.Error)
            End Try
        End Using
    End Sub

    Private Shared Function Csv(value As String) As String
        value = If(value, "")
        Return """" & value.Replace("""", """""") & """"
    End Function

    Private Sub OpenChart(sender As Object, e As EventArgs)
        Dim item As CompareItem = Nothing
        If list.SelectedItems IsNot Nothing AndAlso list.SelectedItems.Count > 0 Then
            item = TryCast(list.SelectedItems(0).Tag, CompareItem)
        End If
        If item Is Nothing Then item = _items.LastOrDefault(Function(x) x.Result IsNot Nothing)
        If item Is Nothing OrElse item.Result Is Nothing Then
            MessageBox.Show(Me, "请先完成至少一个评测。", "图表窗口", MessageBoxButtons.OK, MessageBoxIcon.Information)
            Return
        End If

        If _chartForm Is Nothing OrElse _chartForm.IsDisposed Then
            _chartForm = New VmafxChartForm()
            AddHandler _chartForm.FormClosed, Sub() _chartForm = Nothing
        End If
        _chartForm.ShowResult(item.FileName, item.Result)
        _chartForm.Show(Me)
        _chartForm.BringToFront()
    End Sub

    Private Sub SetRunning(running As Boolean)
        _running = running
        btnRun.Text = If(running, "停止评测", "开始评测")
        btnRun.ForeColor = If(running, Color.IndianRed, GoodColor)
        btnRef.Enabled = Not running
        btnAdd.Enabled = Not running
        txtRef.Enabled = Not running
        txtDuration.Enabled = Not running
        txtStart.Enabled = Not running
        btnRefresh.Enabled = Not running
        cboModel.Enabled = Not running
        cboSubsample.Enabled = Not running
        cboPooling.Enabled = Not running
        cboBackend.Enabled = Not running
        cboHdr.Enabled = Not running
        btnRemove.Enabled = Not running
        btnRemoveAll.Enabled = Not running
        btnClear.Enabled = Not running
        btnClearAll.Enabled = Not running
        btnExport.Enabled = Not running
        If Not running Then progress.Value = 0
    End Sub

    Private Sub SetStatus(text As String)
        If lblStatus Is Nothing Then Return
        If lblStatus.InvokeRequired Then
            lblStatus.BeginInvoke(Sub() SetStatus(text))
            Return
        End If
        lblStatus.Text = text
    End Sub

    Private Sub AppendLog(text As String)
        If String.IsNullOrEmpty(text) Then Return
        SyncLock _log
            _log.AppendLine(DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) & "  " & text)
        End SyncLock
    End Sub

    Private Shared Function ExplainFailure(stderrText As String) As String
        If String.IsNullOrEmpty(stderrText) Then Return "评分器没有返回错误详情。"
        If stderrText.Contains("zimg") Then Return "当前 libvmaf 缺少 zimg 支持，HDR 转换不可用。"
        If stderrText.Contains("HLG") OrElse stderrText.Contains("hlg") Then Return "HDR-VMAF 不支持 HLG，请改用 SDR 模型。"
        If stderrText.Contains("colorimetry") OrElse stderrText.Contains("color") Then Return "HDR 模型需要完整的色彩标记；请手动选择 HDR 色彩预设。"
        If stderrText.Contains("cuda", StringComparison.OrdinalIgnoreCase) Then Return "CUDA 后端不可用或初始化失败：" & Tail(stderrText, 500)
        Return Tail(stderrText, 800)
    End Function

    Private Shared Function Tail(text As String, maxChars As Integer) As String
        If String.IsNullOrEmpty(text) Then Return ""
        If text.Length <= maxChars Then Return text
        Return "…" & text.Substring(text.Length - maxChars)
    End Function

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
        Return Path.Combine(folder, "vmaf_" & DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") & "_" &
                            Guid.NewGuid().ToString("N").Substring(0, 6) & ".json")
    End Function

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

    Protected Overrides Sub Dispose(disposing As Boolean)
        If disposing Then
            If _run IsNot Nothing Then
                Try : _run.Dispose() : Catch : End Try
                _run = Nothing
            End If
            If _chartForm IsNot Nothing AndAlso Not _chartForm.IsDisposed Then
                Try : _chartForm.Dispose() : Catch : End Try
            End If
        End If
        MyBase.Dispose(disposing)
    End Sub
End Class

''' <summary>原生质量评测风格的图表窗口；显示单个对比文件的逐帧 VMAF。</summary>
Friend Class VmafxChartForm
    Inherits Form

    Private ReadOnly chart As Ultra2DChart
    Private ReadOnly title As Label

    Public Sub New()
        Text = "VMAF 图表"
        StartPosition = FormStartPosition.CenterParent
        Size = New Size(920, 540)
        MinimumSize = New Size(640, 360)
        BackColor = Color.FromArgb(24, 24, 24)
        ForeColor = Color.FromArgb(220, 220, 220)
        Font = New Font("Microsoft YaHei UI", 9.5F)

        title = New Label With {
            .Dock = DockStyle.Top,
            .Height = 42,
            .Text = "VMAF 逐帧分数",
            .ForeColor = Color.FromArgb(192, 192, 192),
            .BackColor = Color.FromArgb(24, 24, 24),
            .TextAlign = ContentAlignment.MiddleLeft,
            .Padding = New Padding(18, 0, 0, 0)
        }
        chart = New Ultra2DChart With {
            .Dock = DockStyle.Fill,
            .BackColor = Color.FromArgb(20, 20, 20),
            .Margin = New Padding(16),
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
        Controls.Add(chart)
        Controls.Add(title)
    End Sub

    Public Sub ShowResult(fileName As String, result As VmafxResult)
        Text = "VMAF 图表 · " & fileName
        title.Text = fileName & "    平均 " & result.Mean.ToString("F3", CultureInfo.InvariantCulture) &
                     "    最低 " & result.Min.ToString("F3", CultureInfo.InvariantCulture) &
                     "    最高 " & result.Max.ToString("F3", CultureInfo.InvariantCulture) &
                     "    " & result.FrameCount & " 帧"
        chart.BeginUpdate()
        Try
            chart.ClearData()
            If result.Frames.Count = 0 Then
                chart.RefreshChart()
                Return
            End If
            Dim maxScore = Math.Max(100.0, result.Frames.Max(Function(f) f.Vmaf))
            chart.YAxisMinimum = 0
            chart.YAxisMaximum = maxScore
            chart.SetCategories(result.Frames.Select(Function(f) f.Frame.ToString(CultureInfo.InvariantCulture)).ToArray())
            Dim series = chart.AddSeries("VMAF", Ultra2DChart.ChartSeriesTypeEnum.Line,
                                         result.Frames.Select(Function(f) f.Vmaf).ToArray())
            series.Color = Color.FromArgb(62, 148, 255)
            series.LineThickness = 1.8F
            series.MarkerShape = Ultra2DChart.MarkerShapeEnum.None
            chart.RefreshChart()
        Finally
            chart.EndUpdate()
        End Try
    End Sub
End Class
