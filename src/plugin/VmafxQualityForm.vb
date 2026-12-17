Imports System.Drawing
Imports System.Globalization
Imports System.IO
Imports System.Reflection
Imports System.Text
Imports System.Text.Json
Imports System.Text.RegularExpressions
Imports System.Threading
Imports System.Diagnostics
Imports System.Windows.Forms
Imports LakeUI

Public Class VmafxQualityForm

    Private Const 文件列 As Integer = 0
    Private Const PSNR列 As Integer = 1
    Private Const SSIM列 As Integer = 2
    Private Const VMAF列 As Integer = 3
    Private Const XPSNR列 As Integer = 4
    Private Const Vmaf检查结果提示最大宽度 As Integer = 520
    Private Const Vmaf非Hdr源错误 As String = "HDR模型但是是非HDR源"
    Private Const Vmaf奇数边错误 As String = "存在奇数边，且原视频宽、高不是所有对比视频对应宽、高的整数倍"

    Private ReadOnly 进程锁 As New Object()
    Private 当前进程 As Process = Nothing
    Private 取消令牌源 As CancellationTokenSource = Nothing
    Private 正在评测 As Boolean = False
    Private 页面状态保存计时器 As System.Windows.Forms.Timer
    Private 页面宿主窗体 As Form
    Private 最后动态图表刷新Tick As Long = 0
    Private ReadOnly 评测记录锁 As New Object()
    Private 当前评测记录 As StringBuilder = Nothing
    Private 最后评测记录 As String = ""
    Private 正在选择本地模型 As Boolean = False
    Private 正在刷新Vmaf模型列表 As Boolean = False
    Private 可用Vmaf模型 As New List(Of VmafModelDisplayItem)()
    Private 本轮Vmaf模型 As VmafModelDisplayItem
    Private 本轮Vmaf说明 As String = ""
    Private 本轮Vmaf错误 As String = ""
    Private 加速后端 As String = ScorerRun.BackendCpu
    Private 加速设备 As Integer = 0
    Private 实际评分后端 As String = ""
    Private 正在检测后端 As Boolean = False
    Private 正在更新加速控件 As Boolean = False
    Private 待恢复设备 As Integer = -1
    Private _主题更改处理 As EventHandler
    Private ReadOnly 后端设备列表 As New Dictionary(Of String, List(Of GpuDeviceInfo))(StringComparer.OrdinalIgnoreCase)

    Private Enum 指标类型
        PSNR
        SSIM
        VMAF
        XPSNR
    End Enum

    Private Enum 覆盖已有成绩决策
        取消任务
        覆盖
        不覆盖
    End Enum

    Private Shared ReadOnly 全部指标 As 指标类型() = {指标类型.PSNR, 指标类型.SSIM, 指标类型.VMAF, 指标类型.XPSNR}
    Private Shared ReadOnly Vmaf术语说明 As String = $"{vbCrLf}{vbCrLf}术语解释：HFR = 高帧率，用于约 50/60 fps、约为常见 24/30 fps 两倍的内容。H = 观看距离，测量方法是画面高度的倍数，会随着实际设备的画面在真实世界的物理高度而变化，数字越大距离越远。"
    Private Shared ReadOnly Vmaf模型描述 As New Dictionary(Of String, String)(StringComparer.OrdinalIgnoreCase) From {
        {"vmaf_v1.0.16_3d0h", "标准 3H 观看距离，默认场景" & Vmaf术语说明},
        {"vmaf_v1.0.16_5d0h", "较远 5H 观看距离，适用于移动端场景" & Vmaf术语说明},
        {"vmaf_v1.0.16_1d5h_2160", "4K 分辨率 + 1.5H 盯帧级观看距离" & Vmaf术语说明},
        {"vmaf_v1.0.16_3d0h_2160", "4K 分辨率 + 3H 消费级观看距离" & Vmaf术语说明},
        {"vmaf_v1.0.16_hfr_3d0h", "高帧率 + 3H 观看距离" & Vmaf术语说明},
        {"vmaf_v1.0.16_hfr_5d0h", "高帧率 + 5H 观看距离，适用于移动端场景" & Vmaf术语说明},
        {"vmaf_v1.0.16_hfr_1d5h_2160", "4K 分辨率 + 高帧率 + 1.5H 盯帧级观看距离" & Vmaf术语说明},
        {"vmaf_v1.0.16_hfr_3d0h_2160", "4K 分辨率 + 高帧率 + 3H 消费级观看距离" & Vmaf术语说明}
    }
    Private Shared ReadOnly 官方HdrVmaf模型 As String() = {
        "hdr_vmaf_v1.1.8_3d0h",
        "hdr_vmaf_v1.1.8_5d0h",
        "hdr_vmaf_v1.1.8_1d5h_2160",
        "hdr_vmaf_v1.1.8_3d0h_2160",
        "hdr_vmaf_v1.1.8_hfr_3d0h",
        "hdr_vmaf_v1.1.8_hfr_5d0h",
        "hdr_vmaf_v1.1.8_hfr_1d5h_2160",
        "hdr_vmaf_v1.1.8_hfr_3d0h_2160"
    }
    Private Shared ReadOnly Vmaf简介白名单 As New HashSet(Of String)(
        Vmaf模型描述.Keys.Concat(官方HdrVmaf模型).
            Concat({"vmaf_v0.6.1neg", "vmaf_4k_v0.6.1neg"}), StringComparer.OrdinalIgnoreCase)
    ' 当两路像素格式不一致时，统一到常见且受全部四个滤镜支持的 10-bit 4:2:0 格式。
    ' 选择 4:2:0 而非 4:4:4 是为了让原始色度采样率不成为评分差异；同时保留 10-bit 精度。
    Private Const 统一评测像素格式 As String = "yuv420p10le"

    Private Class 评测文件数据
        Public Property 文件路径 As String = ""
        Public Property 状态 As String = "未评测"
        Public Property 指标结果 As New Dictionary(Of 指标类型, 指标结果数据)
        Public Property 最近错误 As String = ""
    End Class

    Private Class 指标结果数据
        Public Property 成功 As Boolean = False
        Public Property 汇总值 As Double = Double.NaN
        Public Property 每帧数据 As New List(Of Double)
        ' 帧号为评测片段内的零基索引；VMAF 子采样时不连续。
        Public Property 每帧帧号 As New List(Of Integer)
        Public Property 评测帧率 As Double = 0
        Public Property 评测起始秒数 As Double = 0
        Public Property 帧间隔 As Integer = 1
        Public Property 已处理帧数 As Integer = 0
        Public Property 错误信息 As String = ""
        Public ReadOnly Property 数据锁 As New Object()
        Public Property 实际模型 As String = ""
        Public Property 模型说明 As String = ""
    End Class

    Private Class 进程运行结果
        Public Property ExitCode As Integer = -1
        Public Property Output As String = ""
    End Class

    Private Class Vmaf模型查询结果
        Public Property 模型 As New List(Of String)()
        Public Property 支持Cuda As Boolean = False
        Public Property 错误信息 As String = ""
    End Class

    Private Class 视频流信息
        Public Property 宽度 As Integer = 0
        Public Property 高度 As Integer = 0
        Public Property 像素格式 As String = ""
        Public Property 帧率 As String = ""
        Public Property 色彩范围 As String = ""
        Public Property 色彩矩阵 As String = ""
        Public Property 色彩原色 As String = ""
        Public Property 色彩传递 As String = ""
        Public Property 色度位置 As String = ""
    End Class

    Private Class 图表条目
        Public Property 文件名 As String = ""
        Public Property 序列 As New VmafxQualityChartForm.图表序列数据
        Public Property 成功 As Boolean = False
        Public Property 汇总值 As Double = Double.NaN
    End Class

    Private Class 页面状态结果
        Public Property 成功 As Boolean
        Public Property 汇总值 As Double
        Public Property 每帧数据 As New List(Of Double)
        Public Property 每帧帧号 As New List(Of Integer)
        Public Property 评测帧率 As Double = 0
        Public Property 评测起始秒数 As Double = 0
        Public Property 帧间隔 As Integer = 0
        Public Property 已处理帧数 As Integer
        Public Property 错误信息 As String = ""
        Public Property 实际模型 As String = ""
        Public Property 模型说明 As String = ""
    End Class
    Private Class 页面状态文件
        Public Property 文件路径 As String = ""
        Public Property 状态 As String = "未评测"
        Public Property 最近错误 As String = ""
        Public Property 指标结果 As New Dictionary(Of String, 页面状态结果)
    End Class
    Private Class 页面状态
        Public Property 原视频 As String = ""
        Public Property Vmaf模型 As String = ""
        Public Property Pooling As String = ""
        Public Property SubSample As String = ""
        Public Property VmafCuda As Boolean
        Public Property 加速后端 As String = "cpu"
        Public Property 加速设备 As Integer = 0
        Public Property 指标 As New Dictionary(Of String, Boolean)
        Public Property 文件 As New List(Of 页面状态文件)
    End Class

    Private Sub VmafxQualityForm_Load(sender As Object, e As EventArgs) Handles MyBase.Load
        最后评测记录 = ""
        ' Keep the page root transparent.  The host theme owns the form
        ' background; a fixed dark root here would reintroduce the light-theme
        ' strip around the embedded page.
        ModernPanel1.BackColor = Color.Transparent
        ModernPanel1.BackColor1 = Color.Transparent
        ModernPanel1.OverlayColor = Color.Transparent
        初始化控件()
        Dim 首次模型刷新 = 刷新Vmaf模型列表Async(False)
        初始化加速后端()
        HtmlColorLabel_加速后端.BackColor1 = Color.Transparent
        HtmlColorLabel_加速后端.BorderSize = 0
        HtmlColorLabel_加速提示.ForeColor = Color.FromArgb(185, 185, 185)
        MB_检测后端.BackColor1 = Color.FromArgb(220, 58, 58, 58)
        MB_检测后端.HoverBackColor1 = Color.FromArgb(235, 78, 78, 78)
        MB_检测后端.PressedBackColor1 = Color.FromArgb(245, 96, 96, 96)
        MB_检测后端.ForeColor = Color.White
        MB_检测后端.BorderSize = 1
        MB_检测后端.BorderColor = Color.FromArgb(100, 100, 100)
        Dim 界面缩放 = CDbl(获取Dpi比例())
        MCB_模型选择.Dock = DockStyle.None
        MCB_模型选择.Location = New Point(CInt(130 * 界面缩放), CInt(10 * 界面缩放))
        MCB_模型选择.Size = New Size(CInt(350 * 界面缩放), CInt(32 * 界面缩放))
        绑定文件拖入(Me, False)
        绑定文件拖入(ModernPanel1, False)
        绑定文件拖入(Panel1, True)
        绑定文件拖入(MTB_原视频文件路径, True)
        绑定文件拖入(UltraDetailListView1, False)
        绑定文件拖入(Panel6, False)
        调整列宽()
        调整底部按钮布局()
        Dim parentControl = Parent
        While parentControl IsNot Nothing
            If TypeOf parentControl Is Form Then 页面宿主窗体 = DirectCast(parentControl, Form)
            parentControl = parentControl.Parent
        End While
        If 页面宿主窗体 IsNot Nothing Then
            AddHandler 页面宿主窗体.FormClosing, AddressOf 页面宿主窗体_FormClosing
        End If
        恢复页面状态()
        应用页面主题()
        _主题更改处理 = AddressOf 主题已更改
        AddHandler BridgeTheme.主题已更改, _主题更改处理
    End Sub

    Private Sub 应用页面主题()
        Try
            ModernPanel1.BackColor = Color.Transparent
            ModernPanel1.BackColor1 = Color.Transparent
            ModernPanel1.OverlayColor = Color.Transparent
            BridgeTheme.应用当前主题到窗体(Me)
            同步嵌入背景色()
            Invalidate(True)
        Catch ex As Exception
            ScorerLog.Write("WARN", "应用质量评测页主题失败", ex, "VmafxQualityForm")
        End Try
    End Sub

    Friend Sub 同步嵌入背景色()
        If TopLevel Then Return

        Dim parentControl = Parent
        While parentControl IsNot Nothing
            Dim parentBackColor = parentControl.BackColor
            If parentBackColor.A = Byte.MaxValue Then
                BackColor = parentBackColor
                Return
            End If
            parentControl = parentControl.Parent
        End While
    End Sub

    Private Sub 主题已更改(sender As Object, e As EventArgs)
        应用页面主题()
        刷新全部评分颜色()
    End Sub

    Private Sub 质量评测关闭(sender As Object, e As FormClosedEventArgs) Handles MyBase.FormClosed
        If _主题更改处理 IsNot Nothing Then RemoveHandler BridgeTheme.主题已更改, _主题更改处理
        If 页面宿主窗体 IsNot Nothing Then
            RemoveHandler 页面宿主窗体.FormClosing, AddressOf 页面宿主窗体_FormClosing
            页面宿主窗体 = Nothing
        End If
    End Sub

    <CodeAnalysis.SuppressMessage("Performance", "CA1861:不要将常量数组作为参数", Justification:="<挂起>")>
    Private Sub 初始化控件()
        UltraDetailListView1.MultiSelect = True
        UltraDetailListView1.AllowDragReorder = True
        For Each column In UltraDetailListView1.Columns
            column.WordWrapHeightFixed = True
        Next
        If UltraDetailListView1.Columns.Count > VMAF列 Then UltraDetailListView1.Columns(VMAF列).Text = "VMAF"
        HtmlColorLabel4.ToolTipText = String.Join(vbCrLf & vbCrLf, {
            "PSNR（峰值信噪比）：逐像素计算误差并以 dB 表示，数值越高越接近原视频，完全一致时为无穷大。经验参考：低于 30 dB 通常失真明显；30～35 dB 尚可；35～40 dB 良好；40～50 dB 优秀；高于 50 dB 接近无损。它对位移、亮度变化很敏感，也不能充分反映人眼感知，只有在分辨率、位深和色彩处理一致时才适合横向比较。",
            "SSIM（结构相似性）：从亮度、对比度和结构三方面比较画面，通常取值为 0～1，越接近 1 越好，1 表示完全一致。经验参考：低于 0.90 差异明显；0.90～0.95 尚可；0.95～0.98 良好；0.98～0.99 优秀；高于 0.99 接近无损。它比 PSNR 更贴近视觉感受，但仍可能忽略局部伪影，且不同分辨率或不同预处理结果不宜直接比较。",
            "VMAF（视频多方法评估融合）：通过模型融合多种画质特征来预测主观观感，通常为 0～100 分，越高越好。经验参考：低于 70 较差；70～80 一般；80～90 良好；90～95 高质量；95 分及以上通常接近视觉无损。分数会受模型、Pooling、抽样比例、内容类型和观看条件影响；比较多个文件时应使用相同模型与设置，100 分也不代表所有场景下绝对无差异。",
            "XPSNR（扩展感知峰值信噪比）：在 PSNR 基础上按局部纹理和人眼可见度对误差加权，以 dB 表示，数值越高越好，完全一致时为无穷大。经验参考：低于 30 dB 通常较差；30～35 dB 尚可；35～40 dB 良好；40～50 dB 优秀；高于 50 dB 接近无损。它通常比普通 PSNR 更符合感知质量，但没有跨内容通用的绝对门槛，应主要用于同一原片、相同处理条件下的方案对比。"
        })

        For Each metric In 全部指标
            Dim checkBox = 获取指标复选框(metric)
            If checkBox Is Nothing Then Continue For
            checkBox.Checked = True
            checkBox.ClickAnywhere = True
        Next

        可用Vmaf模型 = 构建Vmaf模型显示项(Nothing)
        MCB_模型选择.ReplaceDisplayItems(可用Vmaf模型)
        更新Vmaf模型提示()
        填充下拉框(MCB_Pooling, "mean", "harmonic_mean", "min")
        填充下拉框(MCB_SubSample, "1", "2", "3", "5", "10", "15")
        绑定模型下拉框拖拽()
    End Sub

    Private Sub 初始化加速后端()
        正在更新加速控件 = True
        Try
            MCB_加速后端.Items.Clear()
            MCB_加速后端.Items.Add(ScorerRun.BackendDisplayName(ScorerRun.BackendCpu))
            MCB_加速后端.Items.Add(ScorerRun.BackendDisplayName(ScorerRun.BackendCuda))
            MCB_加速后端.Items.Add(ScorerRun.BackendDisplayName(ScorerRun.BackendHip))
            MCB_加速后端.Items.Add(ScorerRun.BackendDisplayName(ScorerRun.BackendSycl))
            MCB_加速后端.Items.Add(ScorerRun.BackendDisplayName(ScorerRun.BackendIntelLowLoad))
            MCB_加速后端.SelectedIndex = 0
            MCB_显卡.Items.Clear()
            MCB_显卡.Items.Add("CPU")
            MCB_显卡.SelectedIndex = 0
        Finally
            正在更新加速控件 = False
        End Try
        AddHandler MCB_加速后端.SelectedIndexChanged, AddressOf 加速后端已更改
        AddHandler MCB_显卡.SelectedIndexChanged, AddressOf 加速设备已更改
        AddHandler MB_检测后端.Click, AddressOf 检测后端点击
        Dim ignored = 刷新加速设备列表Async(False)
    End Sub

    Private Sub 绑定模型下拉框拖拽()
        MCB_模型选择.AllowDrop = True
        AddHandler MCB_模型选择.DragEnter,
            Sub(sender As Object, e As DragEventArgs)
                If e.Data IsNot Nothing AndAlso e.Data.GetDataPresent(DataFormats.FileDrop) Then
                    e.Effect = DragDropEffects.Copy
                End If
            End Sub
        AddHandler MCB_模型选择.DragDrop,
            Sub(sender As Object, e As DragEventArgs)
                Dim files = TryCast(e.Data?.GetData(DataFormats.FileDrop), String())
                If files Is Nothing Then Exit Sub
                For Each file In files
                    If file.EndsWith(".json", StringComparison.OrdinalIgnoreCase) Then
                        添加本地Vmaf模型(file)
                        Exit For
                    End If
                Next
            End Sub
    End Sub

    Private Sub 界面线程执行(action As Action)
        If action Is Nothing Then Exit Sub
        If IsDisposed OrElse Disposing Then Exit Sub
        If InvokeRequired Then
            If IsHandleCreated Then BeginInvoke(action)
        Else
            action()
        End If
    End Sub

    Private Function 获取选择的后端() As String
        Return ScorerBackendPolicy.SelectionBackend(MCB_加速后端.SelectedIndex)
    End Function

    Private Async Sub 加速后端已更改(sender As Object, e As EventArgs)
        If 正在更新加速控件 Then Exit Sub
        加速后端 = 获取选择的后端()
        加速设备 = 0
        Await 刷新加速设备列表Async(True)
    End Sub

    Private Sub 加速设备已更改(sender As Object, e As EventArgs)
        If 正在更新加速控件 Then Exit Sub
        Dim devices As List(Of GpuDeviceInfo) = Nothing
        If 后端设备列表.TryGetValue(加速后端, devices) AndAlso devices IsNot Nothing Then
            If MCB_显卡.SelectedIndex >= 0 AndAlso MCB_显卡.SelectedIndex < devices.Count Then
                加速设备 = devices(MCB_显卡.SelectedIndex).Index
            End If
        End If
        更新加速提示()
    End Sub

    Private Async Sub 检测后端点击(sender As Object, e As EventArgs)
        Await 刷新加速设备列表Async(True)
    End Sub

    Private Async Function 刷新加速设备列表Async(showTip As Boolean) As Task
        If 正在检测后端 Then Return
        正在检测后端 = True
        MB_检测后端.Enabled = False
        MCB_加速后端.Enabled = False
        Dim backend As String = 加速后端
        Try
            backend = 获取选择的后端()
            加速后端 = backend
            Dim err As String = ""
            Dim devices As List(Of GpuDeviceInfo) = Nothing
            If ScorerBackendPolicy.UsesCpuScoring(backend) Then
                devices = New List(Of GpuDeviceInfo) From {
                    New GpuDeviceInfo With {.Index = 0,
                        .Name = If(backend = ScorerRun.BackendIntelLowLoad,
                                   "自动解码：Intel QSV → D3D11VA → 软件；CPU 评分",
                                   "CPU（软件评分）")}
                }
            Else
                ' 设备枚举会启动评分器进程，放到线程池，避免卡住页面。
                Dim probe = Await Task.Run(Function()
                                               Dim probeError As String = ""
                                               Dim list = ScorerRun.ListDevices(backend, probeError)
                                               Return (Items:=list, Message:=probeError)
                                           End Function)
                devices = probe.Items
                err = probe.Message
            End If
            后端设备列表(backend) = devices

            正在更新加速控件 = True
            Try
                MCB_显卡.Items.Clear()
                For Each device In devices
                    MCB_显卡.Items.Add(device.DisplayText)
                Next
                If MCB_显卡.Items.Count = 0 Then
                    MCB_显卡.Items.Add("未检测到设备")
                    MCB_显卡.SelectedIndex = 0
                    加速设备 = -1
                Else
                    Dim preferred = 待恢复设备
                    待恢复设备 = -1
                    Dim preferredIndex = devices.FindIndex(Function(d) d.Index = preferred)
                    MCB_显卡.SelectedIndex = If(preferredIndex >= 0, preferredIndex, 0)
                    加速设备 = devices(MCB_显卡.SelectedIndex).Index
                End If
            Finally
                正在更新加速控件 = False
            End Try

            If backend = ScorerRun.BackendCpu Then
                HtmlColorLabel_加速提示.ForeColor = Color.FromArgb(145, 145, 145)
                HtmlColorLabel_加速提示.Text = "无加速：VMAF 由 CPU 评分"
            ElseIf backend = ScorerRun.BackendIntelLowLoad Then
                HtmlColorLabel_加速提示.ForeColor = Color.YellowGreen
                HtmlColorLabel_加速提示.Text = "已选择核显低负载 · Intel 硬解自动回退；VMAF 始终由 CPU 评分"
            ElseIf devices.Count > 0 AndAlso String.IsNullOrWhiteSpace(err) Then
                HtmlColorLabel_加速提示.ForeColor = Color.YellowGreen
                HtmlColorLabel_加速提示.Text = "已选择 " & ScorerRun.BackendDisplayName(backend) & " · " & devices(0).DisplayText
            Else
                Dim userError = If(String.IsNullOrWhiteSpace(err), "未检测到设备", PluginErrorMessages.ToUserMessage(err, "GPU backend detection"))
                HtmlColorLabel_加速提示.ForeColor = Color.IndianRed
                HtmlColorLabel_加速提示.Text = ScorerRun.BackendDisplayName(backend) & " 不可用：" &
                    userError
                If Not String.IsNullOrWhiteSpace(err) Then
                    写插件日志("WARN", $"后端不可用 backend={backend} error={err}")
                End If
            End If

            If showTip AndAlso Not String.IsNullOrWhiteSpace(err) Then
                ExFloatingTip(MCB_加速后端, PluginErrorMessages.ToUserMessage(err, "GPU backend detection"), 3000)
            End If
        Catch ex As Exception
            HtmlColorLabel_加速提示.ForeColor = Color.IndianRed
            HtmlColorLabel_加速提示.Text = PluginErrorMessages.FromException(ex, "GPU backend detection")
            写插件日志("ERROR", $"后端检测失败 backend={backend} error={ex.Message}", ex)
        Finally
            正在检测后端 = False
            MB_检测后端.Enabled = True
            MCB_加速后端.Enabled = True
        End Try
    End Function

    Private Sub 更新加速提示()
        If 加速后端 = ScorerRun.BackendCpu Then
            HtmlColorLabel_加速提示.ForeColor = Color.FromArgb(145, 145, 145)
            HtmlColorLabel_加速提示.Text = "无加速：VMAF 由 CPU 评分"
            Return
        End If
        If 加速后端 = ScorerRun.BackendIntelLowLoad Then
            HtmlColorLabel_加速提示.ForeColor = Color.YellowGreen
            HtmlColorLabel_加速提示.Text = "已选择核显低负载 · Intel 硬解自动回退；VMAF 始终由 CPU 评分"
            Return
        End If
        Dim devices As List(Of GpuDeviceInfo) = Nothing
        If 后端设备列表.TryGetValue(加速后端, devices) AndAlso devices IsNot Nothing AndAlso devices.Count > 0 Then
            Dim selected = devices.FirstOrDefault(Function(d) d.Index = 加速设备)
            If selected Is Nothing Then selected = devices(0)
            HtmlColorLabel_加速提示.ForeColor = Color.YellowGreen
            HtmlColorLabel_加速提示.Text = "已选择 " & ScorerRun.BackendDisplayName(加速后端) & " · " & selected.DisplayText
        End If
    End Sub

    Public Async Function 刷新Vmaf模型列表Async(Optional 检查其他模型 As Boolean = False) As Task
        If 正在刷新Vmaf模型列表 OrElse 正在评测 OrElse IsDisposed Then Return
        正在刷新Vmaf模型列表 = True
        MCB_模型选择.Enabled = False
        MB_刷新VMAF模型.Enabled = False
        Try
            Dim previousModel = MCB_模型选择.SelectedModelValue
            Dim previousCuda = MCB_模型选择.SelectedUsesCuda
            Dim query = Await 获取FFmpegVmaf模型列表Async()
            If IsDisposed Then Return
            If 检查其他模型 AndAlso query.错误信息 <> "" Then
                ExFloatingTip(MCB_模型选择, "检查其他 VMAF 模型失败：" & PluginErrorMessages.ToUserMessage(query.错误信息, "VMAF model discovery"), 3000)
                Return
            End If

            Dim displayItems = 构建Vmaf模型显示项(query.模型)
            可用Vmaf模型 = displayItems.ToList()
            Dim otherCount = 0
            If 检查其他模型 Then
                For Each model In 获取其他Vmaf候选模型(query.模型, displayItems)
                    If IsDisposed Then Return
                    If Not Await 验证其他Vmaf模型Async(model) Then Continue For
                    displayItems.Add(New VmafModelDisplayItem With {
                        .ModelValue = model,
                        .IsOtherModel = True,
                        .IsHdr = model.StartsWith("hdr_", StringComparison.OrdinalIgnoreCase)
                    })
                    otherCount += 1
                Next
                If IsDisposed Then Return
            End If

            保留本地Vmaf模型(displayItems, MCB_模型选择.SelectedModel)
            MCB_模型选择.ReplaceDisplayItems(displayItems)
            更新Vmaf模型提示()
            Dim previousIndex = MCB_模型选择.FindModelIndex(previousModel, previousCuda)
            MCB_模型选择.SelectedIndex = If(previousIndex >= 0, previousIndex, MCB_模型选择.FirstModelIndex)
            If 检查其他模型 Then
                显示Vmaf模型检查结果提示(If(otherCount > 0,
                                  $"已找到 {otherCount} 个其他 VMAF 模型，已添加到检查入口下方",
                                  "未检测到可用的其他 VMAF 模型"))
            End If
        Catch ex As Exception When 检查其他模型
            If Not IsDisposed Then ExFloatingTip(MCB_模型选择, "检查其他 VMAF 模型失败：" & PluginErrorMessages.FromException(ex, "VMAF model discovery"), 3000)
        Finally
            正在刷新Vmaf模型列表 = False
            If Not IsDisposed Then
                MCB_模型选择.Enabled = Not 正在评测
                MB_刷新VMAF模型.Enabled = Not 正在评测
            End If
        End Try
    End Function

    Private Sub 显示Vmaf模型检查结果提示(message As String)
        Dim tip As Form = Nothing
        Try
            Dim flags = BindingFlags.Instance Or BindingFlags.Public Or BindingFlags.NonPublic
            Dim theme = DirectCast(GetType(Object).GetMethod("MemberwiseClone", BindingFlags.Instance Or BindingFlags.NonPublic).
                                  Invoke(ExFloatingTipTheme.Current, Nothing), ExFloatingTipTheme)
            theme.MaxWidth = Math.Max(theme.MaxWidth, Vmaf检查结果提示最大宽度)

            ' LakeUI 5.117 的快捷函数仅支持全局主题，单独创建实例以保持其他提示不变。
            Dim tipType = GetType(ExFloatingTipTheme).Assembly.GetType("LakeUI.ExFloatingTipForm", True)
            tip = DirectCast(Activator.CreateInstance(tipType, flags, Nothing,
                             New Object() {message, theme, MCB_模型选择, 3000}, CultureInfo.InvariantCulture), Form)
            tipType.GetMethod("ShowFloating", flags).Invoke(tip, Nothing)
        Catch
            tip?.Dispose()
            ExFloatingTip(MCB_模型选择, message, 3000)
        End Try
    End Sub

    Private Shared Function 获取其他Vmaf候选模型(models As IEnumerable(Of String), listedItems As IEnumerable(Of VmafModelDisplayItem)) As List(Of String)
        Dim listed = New HashSet(Of String)(If(listedItems, Enumerable.Empty(Of VmafModelDisplayItem)()).
                                           Where(Function(item) item IsNot Nothing).
                                           Select(Function(item) item.ModelValue), StringComparer.OrdinalIgnoreCase)
        Return If(models, Enumerable.Empty(Of String)()).Select(Function(model) If(model, "").Trim()).
            Where(Function(model) model <> "" AndAlso Not listed.Contains(model)).
            Distinct(StringComparer.OrdinalIgnoreCase).
            OrderBy(Function(model) model, StringComparer.OrdinalIgnoreCase).ToList()
    End Function

    Private Shared Async Function 验证其他Vmaf模型Async(model As String) As Task(Of Boolean)
        ' 二进制中的名称可能只是残留字符串；用合成画面确认普通 libvmaf 能实际加载，不读取用户视频。
        Dim arguments = $"-nostdin -hide_banner -v error -f lavfi -i color=c=gray:s=192x192:r=1:d=1 -filter_complex ""[0:v]split=2[dist][ref];[dist][ref]libvmaf=model=version={model}:n_threads=1"" -frames:v 1 -f null -"
        Try
            Dim result = Await 运行FFmpeg模型查询Async(获取FFmpeg文件名(), arguments, TimeSpan.FromSeconds(10))
            Return result.ExitCode = 0
        Catch
            Return False
        End Try
    End Function

    Private Shared Sub 保留本地Vmaf模型(items As List(Of VmafModelDisplayItem), previousItem As VmafModelDisplayItem)
        ' 仅本地文件不依赖本轮运行库扫描；已消失的内置模型或 CUDA 项不能沿用旧检测状态。
        If previousItem Is Nothing OrElse Not previousItem.IsLocal Then Return
        If Not items.Any(Function(x) String.Equals(x.ModelValue, previousItem.ModelValue, StringComparison.OrdinalIgnoreCase) AndAlso
                         x.UseCuda = previousItem.UseCuda) Then items.Add(previousItem)
    End Sub

    Private Sub 更新Vmaf模型提示()
        MCB_模型选择.ItemToolTips.Clear()
        For Each group In MCB_模型选择.Models.GroupBy(Function(model) model.DisplayText)
            Dim descriptions = group.Select(AddressOf 获取Vmaf模型说明).ToList()
            ' 提示按显示文本索引；混有非白名单的同名项时不共用简介。
            If descriptions.Any(Function(value) String.IsNullOrWhiteSpace(value)) Then Continue For
            MCB_模型选择.ItemToolTips.Add(group.Key, String.Join(vbCrLf, descriptions.Distinct()))
        Next
    End Sub

    Private Shared Function 获取Vmaf模型说明(model As VmafModelDisplayItem) As String
        If model Is Nothing OrElse model.IsCheckOtherModels OrElse model.IsOtherModel OrElse model.IsLocal Then Return ""
        If model.IsAuto Then Return "按原视频 PQ/HLG 标记优先选择运行库已检测到的 HDR 模型，缺少时回退 SDR 并警告；按分辨率选择 V1，≥48 fps 优先 HFR，同档没有 V1 时回退 V0 NEG。"
        If Not Vmaf简介白名单.Contains(model.ModelValue) Then Return ""
        If 获取Vmaf主版本(model.ModelValue) = 0 Then Return "旧模型，不推荐"
        Dim description = ""
        If model.IsHdr Then
            ' 仅复用相同分类的 SDR 提示文案，不改变实际评测模型。
            Dim descriptionKey = Regex.Replace(model.ModelValue.Substring(4), "^vmaf_v\d+\.\d+\.\d+", "vmaf_v1.0.16", RegexOptions.IgnoreCase Or RegexOptions.CultureInvariant)
            If Vmaf模型描述.TryGetValue(descriptionKey, description) Then Return description.Replace(Vmaf术语说明, "，支持 HDR" & Vmaf术语说明, StringComparison.Ordinal)
            Return "支持 HDR" & Vmaf术语说明
        End If
        Vmaf模型描述.TryGetValue(model.ModelValue, description)
        Return description
    End Function

    Private Shared Sub 检查Vmaf模型可用性(model As VmafModelDisplayItem)
        If model Is Nothing OrElse model.IsAuto OrElse model.IsLocal Then Return
        If model.IsRuntimeDetected Then Return
        If model.IsHdr Then Throw New InvalidOperationException($"当前 FFmpeg 运行库未检测到模型 {model.ModelValue}。此选项来自官方 HDR 模型目录，不代表当前引擎已经支持。请更新具备新 HDR 模型及完整颜色信息传递能力的 FFmpeg/libvmaf 后刷新，或浏览兼容的本地 JSON 模型。")
        Throw New InvalidOperationException($"当前 FFmpeg 运行库未检测到模型 {model.ModelValue}。请刷新模型列表或浏览兼容的本地 JSON 模型；目录可见不代表当前引擎已经支持。")
    End Sub

    Private Async Sub MB_刷新VMAF模型_Click(sender As Object, e As EventArgs) Handles MB_刷新VMAF模型.Click
        Await 刷新Vmaf模型列表Async(True)
    End Sub

    Private Shared Async Function 获取FFmpegVmaf模型列表Async() As Task(Of Vmaf模型查询结果)
        Dim result As New Vmaf模型查询结果()
        Try
            ' VMAFx 的模型列表来自随附运行时，和 3FUI 的 FFmpeg 二进制扫描不同：
            ' 评分器实际读取的是 models 目录中的 JSON，必须用同一份目录生成下拉框。
            Dim err As String = ""
            Dim models = Await Task.Run(Function()
                                            Dim modelError As String = ""
                                            Dim list = ScorerRun.ListModels(modelError)
                                            Return (Items:=list, Message:=modelError)
                                        End Function)
            If models.Items Is Nothing OrElse models.Items.Count = 0 Then
                result.错误信息 = If(String.IsNullOrWhiteSpace(models.Message), "VMAFx 运行时没有可用模型", models.Message)
                Return result
            End If
            result.模型 = models.Items.Select(Function(m) m.Name).
                Distinct(StringComparer.OrdinalIgnoreCase).
                OrderBy(Function(name) name, StringComparer.OrdinalIgnoreCase).ToList()
            ' GPU 由顶部的加速后端选择，不再生成 3FUI 的“CUDA 胶囊”重复模型项。
            result.支持Cuda = False
            Return result
        Catch ex As Exception
            PluginLog.Write("ERROR", "VMAF 模型列表读取失败: " & ex.Message, ex, "VmafxQualityForm")
            result.错误信息 = PluginErrorMessages.ToUserMessage(ex.Message, "VMAF model discovery")
            Return result
        End Try
    End Function

    Private Shared Function FFmpeg滤镜列表包含(output As String, filterName As String) As Boolean
        If String.IsNullOrWhiteSpace(output) OrElse String.IsNullOrWhiteSpace(filterName) Then Return False
        Return Regex.IsMatch(output,
                             $"^\s*\S+\s+{Regex.Escape(filterName)}\s+",
                             RegexOptions.IgnoreCase Or RegexOptions.Multiline Or RegexOptions.CultureInvariant)
    End Function

    Private Shared Function 构建Vmaf模型显示项(models As IEnumerable(Of String)) As List(Of VmafModelDisplayItem)
        Dim baseItems As New List(Of VmafModelDisplayItem)()
        Dim seen As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
        If models IsNot Nothing Then
            For Each model In models
                Dim raw = If(model, "").Trim()
                If raw = "" OrElse Not seen.Add(raw) Then Continue For
                Dim item = 解析Vmaf模型显示项(raw)
                ' 非 NEG 模型仅在手动检查通过后，作为其他模型按原名显示。
                If item IsNot Nothing AndAlso Not item.IsNonNeg Then baseItems.Add(item)
            Next
        End If

        ' 官方目录与运行库扫描分开：旧 FFmpeg 也显示 HDR 胶囊，但不能把目录项当成已安装模型。
        For Each model In 官方HdrVmaf模型
            If Not seen.Add(model) Then Continue For
            Dim item = 解析Vmaf模型显示项(model)
            item.IsRuntimeDetected = False
            baseItems.Add(item)
        Next
        baseItems.Sort(AddressOf 比较Vmaf模型显示顺序)
        ' 后端统一由顶部“加速后端”选择，模型列表不再生成 CUDA 重复项。
        Return baseItems
    End Function

    Private Shared Function 解析Vmaf模型显示项(model As String) As VmafModelDisplayItem
        Dim raw = If(model, "").Trim()
        If raw = "" Then Return Nothing
        Dim lower = raw.ToLowerInvariant()

        ' float 与 bootstrap(b) 模型属于兼容/研究分支，不进入面向普通用户的模型列表。
        Dim modelName = If(lower.StartsWith("hdr_", StringComparison.Ordinal), lower.Substring(4), lower)
        If modelName.StartsWith("vmaf_float_", StringComparison.Ordinal) OrElse
           Regex.IsMatch(modelName, "^vmaf_(?:float_)?b_", RegexOptions.CultureInvariant) Then Return Nothing

        Dim versionMatch = Regex.Match(lower,
                                       "(?:^|_)v(?<major>\d+)\.(?<minor>\d+)\.(?<patch>\d+)(?<neg>neg)?(?:_|$)",
                                       RegexOptions.CultureInvariant)
        If Not versionMatch.Success Then Return Nothing

        Dim major As Integer
        If Not Integer.TryParse(versionMatch.Groups("major").Value, NumberStyles.None, CultureInfo.InvariantCulture, major) Then Return Nothing
        Dim distanceMatch = Regex.Match(lower,
                                        "(?:^|_)(?<whole>\d+)d(?<fraction>\d+)h(?:_|$)",
                                        RegexOptions.CultureInvariant)

        Return New VmafModelDisplayItem With {
            .ModelValue = raw,
            .VersionLabel = $"V{major.ToString(CultureInfo.InvariantCulture)}",
            .Is4K = lower.Contains("_4k_", StringComparison.Ordinal) OrElse
                    lower.Contains("_2160", StringComparison.Ordinal),
            .ViewingDistanceLabel = If(distanceMatch.Success, 格式化Vmaf观看距离(distanceMatch), ""),
            .IsHfr = lower.Contains("_hfr_", StringComparison.Ordinal),
            .IsHdr = lower.StartsWith("hdr_vmaf_", StringComparison.Ordinal),
            .IsNonNeg = major = 0 AndAlso Not versionMatch.Groups("neg").Success
        }
    End Function

    Private Shared Function 格式化Vmaf观看距离(distanceMatch As Match) As String
        Dim whole = distanceMatch.Groups("whole").Value
        Dim fraction = distanceMatch.Groups("fraction").Value.TrimEnd("0"c)
        If fraction = "" Then Return whole & "H"
        Return whole & "." & fraction & "H"
    End Function

    Private Shared Function 获取Vmaf主版本(model As String) As Integer
        Dim match = Regex.Match(If(model, ""), "(?:^|_)v(?<major>\d+)\.", RegexOptions.IgnoreCase Or RegexOptions.CultureInvariant)
        Dim value As Integer
        If match.Success AndAlso Integer.TryParse(match.Groups("major").Value, NumberStyles.None, CultureInfo.InvariantCulture, value) Then Return value
        Return -1
    End Function

    Private Shared Function 比较Vmaf模型显示顺序(left As VmafModelDisplayItem, right As VmafModelDisplayItem) As Integer
        Dim versionCompare = 获取Vmaf主版本(right.ModelValue).CompareTo(获取Vmaf主版本(left.ModelValue))
        If versionCompare <> 0 Then Return versionCompare

        Dim hdrCompare = left.IsHdr.CompareTo(right.IsHdr)
        If hdrCompare <> 0 Then Return hdrCompare

        Dim hfrCompare = left.IsHfr.CompareTo(right.IsHfr)
        If hfrCompare <> 0 Then Return hfrCompare

        Dim resolutionCompare = left.Is4K.CompareTo(right.Is4K)
        If resolutionCompare <> 0 Then Return resolutionCompare

        Dim distanceCompare = StringComparer.OrdinalIgnoreCase.Compare(left.ViewingDistanceLabel, right.ViewingDistanceLabel)
        If distanceCompare <> 0 Then Return distanceCompare

        Return StringComparer.OrdinalIgnoreCase.Compare(left.ModelValue, right.ModelValue)
    End Function

    Private Shared Function 解析AutoVmaf模型(items As IEnumerable(Of VmafModelDisplayItem), width As Integer, height As Integer, fps As Double, ByRef note As String, Optional isHdr As Boolean = False) As VmafModelDisplayItem
        If width <= 0 OrElse height <= 0 Then Throw New InvalidOperationException("无法读取原视频尺寸，不能自动选择 VMAF 模型。请检查原视频或手动选择模型。")
        Dim is4K = Math.Max(width, height) > 2560 OrElse Math.Min(width, height) > 1440
        Dim highFrameRate = Double.IsFinite(fps) AndAlso fps >= 48
        Dim candidates = If(items, Enumerable.Empty(Of VmafModelDisplayItem)()).
            Where(Function(x) Not x.IsAuto AndAlso Not x.IsLocal AndAlso Not x.IsCheckOtherModels AndAlso Not x.IsOtherModel AndAlso Not x.IsNonNeg AndAlso Not x.UseCuda AndAlso x.IsRuntimeDetected AndAlso x.Is4K = is4K).ToList()
        Dim selected As VmafModelDisplayItem = Nothing
        If isHdr Then selected = 选择同档Vmaf模型(candidates.Where(Function(x) x.IsHdr), is4K, highFrameRate)
        If selected Is Nothing Then selected = 选择同档Vmaf模型(candidates.Where(Function(x) Not x.IsHdr), is4K, highFrameRate)
        If selected Is Nothing Then Throw New InvalidOperationException($"未找到{If(is4K, "4K", "非4K")}档适用的 V1 或 V0 NEG 模型。请刷新模型列表、更新 FFmpeg 或手动选择模型。")
        note = $"AUTO → {selected.DisplayText}（{selected.ModelValue}）"
        If isHdr AndAlso Not selected.IsHdr Then note &= "；警告：原视频为 HDR，但缺少同档 HDR 模型，已回退 SDR；分数不代表经过 HDR 校准的感知质量，建议更新 FFmpeg 后使用 HDR 模型"
        If 获取Vmaf主版本(selected.ModelValue) = 0 Then note &= "；同分辨率缺少适用 V1，已回退 V0 NEG"
        If highFrameRate AndAlso Not selected.IsHfr Then note &= "；缺少匹配的 HFR 模型，使用普通模型"
        If Not Double.IsFinite(fps) OrElse fps <= 0 Then note &= "；无法读取帧率，使用普通模型"
        If Double.IsFinite(fps) AndAlso fps > 60 Then note &= "；HFR 比普通版更合理，但已超出其明确的约 50/60 fps 校准区间，结果仅供参考。"
        Return selected
    End Function

    Private Shared Function 选择同档Vmaf模型(candidates As IEnumerable(Of VmafModelDisplayItem), is4K As Boolean, highFrameRate As Boolean) As VmafModelDisplayItem
        Dim selected = candidates.Where(Function(x) 获取Vmaf主版本(x.ModelValue) = 1 AndAlso (highFrameRate OrElse Not x.IsHfr)).
            OrderByDescending(Function(x) highFrameRate AndAlso x.IsHfr).
            ThenBy(Function(x) If(x.ViewingDistanceLabel = If(is4K, "1.5H", "3H"), 0, 1)).
            ThenByDescending(Function(x) Version.Parse(Regex.Match(x.ModelValue, "\d+\.\d+\.\d+").Value)).
            ThenBy(Function(x) x.ModelValue, StringComparer.OrdinalIgnoreCase).FirstOrDefault()
        If selected IsNot Nothing Then Return selected
        Return candidates.Where(Function(x) 获取Vmaf主版本(x.ModelValue) = 0 AndAlso x.ModelValue.Contains("neg", StringComparison.OrdinalIgnoreCase)).
            OrderByDescending(Function(x) Version.Parse(Regex.Match(x.ModelValue, "\d+\.\d+\.\d+").Value)).FirstOrDefault()
    End Function

    Private Shared Function 是Hdr视频(info As 视频流信息) As Boolean
        Select Case 清理色彩值(info?.色彩传递)
            Case "smpte2084", "arib-std-b67", "pq", "hlg"
                Return True
            Case Else
                Return False
        End Select
    End Function

    Private Shared Function 有视频尺寸(info As 视频流信息) As Boolean
        Return info IsNot Nothing AndAlso info.宽度 > 0 AndAlso info.高度 > 0
    End Function

    Private Shared Function 有奇数边(info As 视频流信息) As Boolean
        Return info.宽度 Mod 2 <> 0 OrElse info.高度 Mod 2 <> 0
    End Function

    Private Shared Function 是已探测非Hdr源(info As 视频流信息) As Boolean
        Return 有视频尺寸(info) AndAlso Not 是Hdr视频(info)
    End Function

    Private Shared Function 从FFmpeg运行库提取Vmaf模型列表(ffmpegPath As String) As List(Of String)
        Dim result As New List(Of String)()
        If String.IsNullOrWhiteSpace(ffmpegPath) OrElse Not File.Exists(ffmpegPath) Then Return result

        Dim files As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase) From {ffmpegPath}
        Try
            Dim directory = Path.GetDirectoryName(ffmpegPath)
            If String.IsNullOrWhiteSpace(directory) Then Return result
            For Each pattern In {"avfilter*.dll", "libavfilter*.dll", "libvmaf*.dll"}
                For Each file In System.IO.Directory.EnumerateFiles(directory, pattern, SearchOption.TopDirectoryOnly)
                    files.Add(file)
                Next
            Next
        Catch
        End Try

        For Each file In files
            Try
                Dim info As New FileInfo(file)
                If info.Length <= 0 OrElse info.Length > 256L * 1024L * 1024L Then Continue For
                Dim content = Encoding.ASCII.GetString(System.IO.File.ReadAllBytes(file))
                For Each modelMatch As Match In Regex.Matches(
                    content,
                    "(?<![A-Za-z0-9_])(?<value>(?:hdr_)?vmaf_[A-Za-z0-9_]*v\d+\.\d+\.\d+[A-Za-z0-9]*(?:_[A-Za-z0-9]+)*)",
                    RegexOptions.IgnoreCase Or RegexOptions.CultureInvariant)
                    Dim model = modelMatch.Groups("value").Value
                    If Not result.Contains(model, StringComparer.OrdinalIgnoreCase) Then result.Add(model)
                Next
            Catch
            End Try
        Next

        result.Sort(StringComparer.OrdinalIgnoreCase)
        Return result
    End Function

    Private Shared Async Function 运行FFmpeg模型查询Async(ffmpeg As String, arguments As String, timeoutValue As TimeSpan) As Task(Of 进程运行结果)
        Using process As New Process(), timeout As New CancellationTokenSource(timeoutValue)
            process.StartInfo.FileName = ffmpeg
            process.StartInfo.WorkingDirectory = BridgeSettings.获取有效工作目录()
            process.StartInfo.Arguments = arguments
            process.StartInfo.UseShellExecute = False
            process.StartInfo.RedirectStandardOutput = True
            process.StartInfo.RedirectStandardError = True
            process.StartInfo.StandardOutputEncoding = Encoding.UTF8
            process.StartInfo.StandardErrorEncoding = Encoding.UTF8
            process.StartInfo.CreateNoWindow = True

            Using registration = timeout.Token.Register(Sub()
                                                            Try
                                                                If Not process.HasExited Then process.Kill()
                                                            Catch
                                                            End Try
                                                        End Sub)
                process.Start()
                Dim stdoutTask = process.StandardOutput.ReadToEndAsync(timeout.Token)
                Dim stderrTask = process.StandardError.ReadToEndAsync(timeout.Token)
                Await process.WaitForExitAsync(timeout.Token)
                Dim stdout = Await stdoutTask
                Dim stderr = Await stderrTask
                Return New 进程运行结果 With {.ExitCode = process.ExitCode, .Output = stdout & vbCrLf & stderr}
            End Using
        End Using
    End Function

    Private Shared Function 解析FFmpegVmaf模型列表(output As String) As List(Of String)
        Dim result As New List(Of String)()
        Dim optionMatch = Regex.Match(
            If(output, ""),
            "^\s*model\s+<string>.*?\(default\s+""(?<value>[^""]+)""\)",
            RegexOptions.IgnoreCase Or RegexOptions.Multiline Or RegexOptions.CultureInvariant)
        If Not optionMatch.Success Then Return result

        For Each versionMatch As Match In Regex.Matches(
            optionMatch.Groups("value").Value,
            "(?:^|\|)version=(?<value>[^:|]+)",
            RegexOptions.IgnoreCase Or RegexOptions.CultureInvariant)
            Dim model = versionMatch.Groups("value").Value.Trim()
            If model <> "" AndAlso Not result.Contains(model, StringComparer.OrdinalIgnoreCase) Then result.Add(model)
        Next
        Return result
    End Function

    Private Shared Sub 填充下拉框(combo As ModernComboBox, ParamArray values() As String)
        If combo Is Nothing OrElse values Is Nothing Then Exit Sub
        combo.Items.Clear()
        For Each value In values
            combo.Items.Add(value)
        Next
        If combo.Items.Count > 0 Then combo.SelectedIndex = 0
    End Sub

    Private Async Sub MCB_模型选择_CheckOtherModelsRequested(sender As Object, e As EventArgs) Handles MCB_模型选择.CheckOtherModelsRequested
        If 正在选择本地模型 Then Return
        Await 刷新Vmaf模型列表Async(True)
    End Sub

    Private Sub MCB_模型选择_BrowseRequested(sender As Object, e As EventArgs) Handles MCB_模型选择.BrowseRequested
        If 正在选择本地模型 OrElse 正在刷新Vmaf模型列表 Then Exit Sub
        选择本地Vmaf模型()
    End Sub

    Private Sub 选择本地Vmaf模型()
        正在选择本地模型 = True
        Try
            Using dialog As New OpenFileDialog With {.Multiselect = False, .Filter = "VMAF 模型 JSON 文件|*.json|所有文件|*.*"}
                If dialog.ShowDialog(Me) = DialogResult.OK Then
                    添加本地Vmaf模型(dialog.FileName)
                End If
            End Using
        Finally
            正在选择本地模型 = False
        End Try
    End Sub

    Private Sub 添加本地Vmaf模型(path As String)
        Dim modelPath = If(path, "").Trim()
        If Not 是否有效本地Vmaf模型(modelPath) Then
            选中首个Vmaf模型()
            ExFloatingTip(MCB_模型选择, "请选择 VMAF 模型 JSON 文件", 1800)
            Exit Sub
        End If

        MCB_模型选择.AddDisplayItem(New VmafModelDisplayItem With {
            .ModelValue = modelPath,
            .IsLocal = True,
            .IsHdr = System.IO.Path.GetFileName(modelPath).StartsWith("hdr_vmaf_", StringComparison.OrdinalIgnoreCase)
        })
    End Sub

    Private Sub 选中首个Vmaf模型()
        If MCB_模型选择.FirstModelIndex >= 0 Then
            MCB_模型选择.SelectedIndex = MCB_模型选择.FirstModelIndex
        Else
            MCB_模型选择.SelectedIndex = -1
            MCB_模型选择.Text = ""
            清空Vmaf附加选项()
        End If
    End Sub

    Private Shared Function 是否有效本地Vmaf模型(path As String) As Boolean
        Return Not String.IsNullOrWhiteSpace(path) AndAlso
               String.Equals(System.IO.Path.GetExtension(path), ".json", StringComparison.OrdinalIgnoreCase) AndAlso
               File.Exists(path)
    End Function

    Private Sub 清空Vmaf附加选项()
        MCB_Pooling.SelectedIndex = If(MCB_Pooling.Items.Count > 0, 0, -1)
        MCB_SubSample.SelectedIndex = If(MCB_SubSample.Items.Count > 0, 0, -1)
    End Sub

    Private Sub 绑定文件拖入(target As Control, 写入原视频 As Boolean)
        If target Is Nothing Then Exit Sub
        target.AllowDrop = True
        RemoveHandler target.DragEnter, AddressOf 文件拖入事件
        RemoveHandler target.DragDrop, AddressOf 文件放下事件
        target.Tag = 写入原视频
        AddHandler target.DragEnter, AddressOf 文件拖入事件
        AddHandler target.DragDrop, AddressOf 文件放下事件
    End Sub

    Private Sub 文件拖入事件(sender As Object, e As DragEventArgs)
        e.Effect = If(获取拖入文件(e).Count > 0, DragDropEffects.Copy, DragDropEffects.None)
    End Sub

    Private Sub 文件放下事件(sender As Object, e As DragEventArgs)
        Dim files = 获取拖入文件(e)
        If files.Count = 0 Then Exit Sub
        Dim target = TryCast(sender, Control)
        If target IsNot Nothing AndAlso TypeOf target.Tag Is Boolean AndAlso CBool(target.Tag) Then
            MTB_原视频文件路径.Text = files(0)
        Else
            添加文件(files)
        End If
    End Sub

    Private Function 获取拖入文件(e As DragEventArgs) As List(Of String)
        If e Is Nothing OrElse e.Data Is Nothing OrElse Not e.Data.GetDataPresent(DataFormats.FileDrop) Then Return New List(Of String)
        Dim paths = TryCast(e.Data.GetData(DataFormats.FileDrop), String())
        If paths Is Nothing Then Return New List(Of String)
        Return 展开文件路径(paths)
    End Function

    Private Function 展开文件路径(paths As IEnumerable(Of String)) As List(Of String)
        Dim result As New List(Of String)
        If paths Is Nothing Then Return result

        For Each raw In paths
            If String.IsNullOrWhiteSpace(raw) Then Continue For
            Try
                If Directory.Exists(raw) Then
                    result.AddRange(Directory.GetFiles(raw, "*", SearchOption.TopDirectoryOnly).OrderBy(Function(x) x, StringComparer.CurrentCultureIgnoreCase))
                ElseIf File.Exists(raw) Then
                    result.Add(raw)
                End If
            Catch ex As Exception
                ExFloatingTip(UltraDetailListView1, "读取路径失败：" & PluginErrorMessages.FromException(ex, "file list path"), 2200)
            End Try
        Next

        Return result
    End Function

    Private Sub 添加文件(files As IEnumerable(Of String))
        If files Is Nothing Then Exit Sub
        Dim fileList = files.Where(Function(x) Not String.IsNullOrWhiteSpace(x) AndAlso File.Exists(x)).ToList()
        If fileList.Count = 0 Then Exit Sub

        Dim existingPaths = New HashSet(Of String)(
            UltraDetailListView1.Items.Select(Function(item) 获取项数据(item).文件路径),
            StringComparer.OrdinalIgnoreCase)
        UltraDetailListView1.BeginUpdate()
        Try
            For Each file In fileList
                If Not existingPaths.Add(file) Then Continue For
                UltraDetailListView1.Items.Add(创建文件项(file))
            Next
        Finally
            UltraDetailListView1.EndUpdate()
        End Try

        If UltraDetailListView1.Items.Count > 0 Then UltraDetailListView1.SelectedIndex = UltraDetailListView1.Items.Count - 1
        调整列宽()
        刷新图表()
    End Sub

    Private Function 创建文件项(file As String) As UltraDetailListView.ListItem
        Dim data As New 评测文件数据 With {.文件路径 = file}
        Return New UltraDetailListView.ListItem(
            New UltraDetailListView.ListSubItem(Path.GetFileName(file)),
            New UltraDetailListView.ListSubItem("未评测"),
            New UltraDetailListView.ListSubItem("未评测"),
            New UltraDetailListView.ListSubItem("未评测"),
            New UltraDetailListView.ListSubItem("未评测")
        ) With {.Tag = data}
    End Function

    Private Function 获取项数据(item As UltraDetailListView.ListItem) As 评测文件数据
        If item Is Nothing Then Return New 评测文件数据()
        Dim data = TryCast(item.Tag, 评测文件数据)
        If data IsNot Nothing Then Return data
        data = New 评测文件数据 With {.文件路径 = If(item.SubItems.Count > 文件列, item.SubItems(文件列).Text, "")}
        item.Tag = data
        Return data
    End Function

    Private Sub MB_选择原视频_Click(sender As Object, e As EventArgs) Handles MB_选择原视频.Click
        Using d As New OpenFileDialog With {.Multiselect = False, .Filter = "视频或图片|*.mp4;*.mkv;*.mov;*.webm;*.avi;*.ts;*.m2ts;*.avif;*.avifs;*.jxl;*.jpg;*.jpeg;*.jpe;*.jfif;*.png;*.apng;*.webp;*.bmp;*.dib;*.tif;*.tiff;*.gif;*.heic;*.heif;*.hif;*.jp2;*.j2k;*.j2c;*.jpx;*.jpf;*.ico;*.tga;*.exr;*.hdr;*.pfm;*.qoi|所有文件|*.*"}
            If d.ShowDialog(Me) = DialogResult.OK Then MTB_原视频文件路径.Text = d.FileName
        End Using
    End Sub

    Private Sub MB_添加对比视频_Click(sender As Object, e As EventArgs) Handles MB_添加对比视频.Click
        Using d As New OpenFileDialog With {.Multiselect = True, .Filter = "视频或图片|*.mp4;*.mkv;*.mov;*.webm;*.avi;*.ts;*.m2ts;*.avif;*.avifs;*.jxl;*.jpg;*.jpeg;*.jpe;*.jfif;*.png;*.apng;*.webp;*.bmp;*.dib;*.tif;*.tiff;*.gif;*.heic;*.heif;*.hif;*.jp2;*.j2k;*.j2c;*.jpx;*.jpf;*.ico;*.tga;*.exr;*.hdr;*.pfm;*.qoi|所有文件|*.*"}
            If d.ShowDialog(Me) = DialogResult.OK Then 添加文件(d.FileNames)
        End Using
    End Sub

    Private Async Sub MB_开始评测_Click(sender As Object, e As EventArgs) Handles MB_开始评测.Click
        If 正在评测 Then
            取消当前评测()
            Exit Sub
        End If
        If Not 验证评测参数() Then
            Exit Sub
        End If
        If 正在刷新Vmaf模型列表 Then Return

        Dim metrics = 获取选中指标()
        Dim itemsToRun = 获取待评测项()
        Dim overwriteDecision = 获取覆盖已有成绩决策(itemsToRun, metrics)
        If overwriteDecision = 覆盖已有成绩决策.取消任务 Then Exit Sub

        Dim 总耗时 = Stopwatch.StartNew()
        写插件日志("INFO", $"评测开始 原视频={引用值(MTB_原视频文件路径.Text)} 文件={String.Join(" | ", itemsToRun.Select(Function(item) 引用值(获取项数据(item).文件路径)))} 指标={String.Join(",", metrics.Select(Function(m) m.ToString()))} 模型={引用值(If(MCB_模型选择.SelectedModelValue, ""))} 后端={加速后端} 设备={加速设备}")
        开始新的评测记录(metrics, itemsToRun)
        正在评测 = True
        取消令牌源 = New CancellationTokenSource()
        设置运行状态(True)
        Dim runStatus = "完成"
        Try
            Await 开始评测Async(取消令牌源.Token, metrics, itemsToRun, overwriteDecision)
            runStatus = 获取本轮评测状态(metrics, itemsToRun)
        Catch ex As OperationCanceledException
            runStatus = "已取消"
            追加评测记录("评测已取消")
            标记未完成项为已取消(metrics)
        Catch ex As Exception
            runStatus = "失败"
            写插件日志("ERROR", "评测主流程失败: " & ex.Message, ex)
            Dim userMessage = PluginErrorMessages.ToUserMessage(ex.Message, "quality evaluation")
            追加评测记录("评测未能完成：" & userMessage)
            ExFloatingTip(MB_开始评测, userMessage, 4000)
        Finally
            结束当前评测记录(runStatus, metrics, itemsToRun)
            总耗时.Stop()
            写插件日志("INFO", $"评测结束 状态={runStatus} 耗时={总耗时.ElapsedMilliseconds}ms")
            清理当前进程()
            取消令牌源?.Dispose()
            取消令牌源 = Nothing
            正在评测 = False
            设置运行状态(False)
            调整列宽()
            刷新图表()
        End Try
    End Sub

    Private Function 获取本轮评测状态(metrics As IEnumerable(Of 指标类型), items As IEnumerable(Of UltraDetailListView.ListItem)) As String
        Dim hasSuccess = False
        Dim hasFailure = False
        For Each item In items
            Dim data = 获取项数据(item)
            For Each metric In metrics
                Dim result As 指标结果数据 = Nothing
                If Not data.指标结果.TryGetValue(metric, result) OrElse result Is Nothing Then
                    hasFailure = True
                ElseIf result.成功 Then
                    hasSuccess = True
                Else
                    hasFailure = True
                End If
            Next
        Next
        If hasFailure Then Return If(hasSuccess, "部分失败", "失败")
        Return "完成"
    End Function

    Private Function 验证评测参数() As Boolean
        If String.IsNullOrWhiteSpace(MTB_原视频文件路径.Text) Then
            ExFloatingTip(MTB_原视频文件路径, "请先选择原视频", 1800)
            Return False
        End If
        If Not File.Exists(MTB_原视频文件路径.Text.Trim()) Then
            ExFloatingTip(MTB_原视频文件路径, "原视频文件不存在", 1800)
            Return False
        End If
        If UltraDetailListView1.Items.Count = 0 Then
            ExFloatingTip(UltraDetailListView1, "请先添加对比文件", 1800)
            Return False
        End If
        If 获取选中指标().Count = 0 Then
            ExFloatingTip(Panel3, "请至少选择一个评测项目", 1800)
            Return False
        End If
        If 获取选中指标().Contains(指标类型.VMAF) Then
            Dim selectedModel = MCB_模型选择.SelectedModelValue
            If selectedModel.EndsWith(".json", StringComparison.OrdinalIgnoreCase) AndAlso Not 是否有效本地Vmaf模型(selectedModel) Then
                ExFloatingTip(MCB_模型选择, "本地 VMAF 模型文件不存在或不是 JSON 文件", 2200)
                Return False
            End If
            If Not ScorerBackendPolicy.UsesCpuScoring(加速后端) AndAlso 加速设备 < 0 Then
                ExFloatingTip(MCB_显卡, $"{ScorerRun.BackendDisplayName(加速后端)} 未检测到可用显卡，请重新检测或切回 CPU", 2600)
                Return False
            End If
        End If
        For Each item In UltraDetailListView1.Items
            Dim pathValue = 获取项数据(item).文件路径
            If Not File.Exists(pathValue) Then
                ExFloatingTip(UltraDetailListView1, $"文件不存在：{pathValue}", 2600)
                Return False
            End If
        Next
        Dim referenceIsImage = 是图片文件(MTB_原视频文件路径.Text.Trim())
        For Each item In UltraDetailListView1.Items
            If 是图片文件(获取项数据(item).文件路径) <> referenceIsImage Then
                ExFloatingTip(UltraDetailListView1, "图片只能和图片对比，不能和视频混评", 2600)
                Return False
            End If
        Next
        If Not 验证时间文本(MTB_评测时长.Text, "评测长度", MTB_评测时长) Then Return False
        If Not 验证时间文本(MTB_从头开始.Text, "开始时间", MTB_从头开始) Then Return False
        Return True
    End Function

    Private Function 验证时间文本(value As String, label As String, target As Control) As Boolean
        Dim text = If(value, "").Trim()
        If text = "" Then Return True
        Dim seconds As Decimal
        If 尝试解析时间秒数(text, seconds) Then Return True
        ExFloatingTip(target, $"{label}格式无效，可填写秒数、分:秒 或 时:分:秒", 2200)
        Return False
    End Function

    Private Function 获取选中指标() As List(Of 指标类型)
        Return 全部指标.
            Where(Function(metric)
                      Dim checkBox = 获取指标复选框(metric)
                      Return checkBox IsNot Nothing AndAlso checkBox.Checked
                  End Function).
            ToList()
    End Function

    Private Function 获取评测起始索引() As Integer
        If UltraDetailListView1.SelectedItems.Count = 0 Then Return 0

        For i = 0 To UltraDetailListView1.Items.Count - 1
            For Each selectedItem In UltraDetailListView1.SelectedItems
                If Object.ReferenceEquals(selectedItem, UltraDetailListView1.Items(i)) Then Return i
            Next
        Next
        Return 0
    End Function

    Private Function 获取待评测项() As List(Of UltraDetailListView.ListItem)
        Dim result As New List(Of UltraDetailListView.ListItem)
        If UltraDetailListView1.Items.Count = 0 Then Return result

        For i = 获取评测起始索引() To UltraDetailListView1.Items.Count - 1
            result.Add(UltraDetailListView1.Items(i))
        Next
        Return result
    End Function

    Private Shared Function 指标已有成绩(data As 评测文件数据, metric As 指标类型) As Boolean
        If data Is Nothing Then Return False
        Dim result As 指标结果数据 = Nothing
        Return data.指标结果.TryGetValue(metric, result) AndAlso result IsNot Nothing AndAlso result.成功
    End Function

    <CodeAnalysis.SuppressMessage("Performance", "CA1861:不要将常量数组作为参数", Justification:="<挂起>")>
    Private Function 获取覆盖已有成绩决策(items As List(Of UltraDetailListView.ListItem), metrics As List(Of 指标类型)) As 覆盖已有成绩决策
        Dim overwriteCount As Integer = 0
        获取即将覆盖成绩签名(items, metrics, overwriteCount)
        If overwriteCount = 0 Then Return 覆盖已有成绩决策.覆盖

        Dim result = ExFloatingBox(
            MB_开始评测,
            $"检测到 {overwriteCount} 个已勾选项目已经有成绩。请选择是否覆盖已有对应成绩；点其他地方将取消本次任务。",
            {"确认覆盖", "不覆盖"},
            Nothing,
            MsgBoxStyle.Question,
            1)
        Select Case result
            Case 0
                Return 覆盖已有成绩决策.覆盖
            Case 1
                Return 覆盖已有成绩决策.不覆盖
            Case Else
                Return 覆盖已有成绩决策.取消任务
        End Select
    End Function

    Private Function 获取即将覆盖成绩签名(items As IEnumerable(Of UltraDetailListView.ListItem), metrics As IEnumerable(Of 指标类型), ByRef overwriteCount As Integer) As String
        overwriteCount = 0
        Dim result As New List(Of String)
        If items Is Nothing OrElse metrics Is Nothing Then Return ""

        Dim metricList = metrics.ToList()
        For Each item In items
            Dim data = 获取项数据(item)
            For Each metric In metricList
                If Not 指标已有成绩(data, metric) Then Continue For
                result.Add($"{data.文件路径}{vbTab}{metric}")
                overwriteCount += 1
            Next
        Next

        Return String.Join(vbLf, result)
    End Function

    Private Sub 开始新的评测记录(metrics As IEnumerable(Of 指标类型), items As IEnumerable(Of UltraDetailListView.ListItem))
        Dim sb As New StringBuilder()
        sb.AppendLine("3FUI 质量评测记录")
        sb.AppendLine($"开始时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}")
        sb.AppendLine($"原视频：{MTB_原视频文件路径.Text.Trim()}")
        sb.AppendLine($"评测项目：{String.Join(", ", metrics.Select(Function(metric) 获取指标名称(metric)))}")
        sb.AppendLine("待评测文件：")
        For Each item In items
            sb.AppendLine($"  {获取项数据(item).文件路径}")
        Next
        sb.AppendLine()

        SyncLock 评测记录锁
            当前评测记录 = sb
            最后评测记录 = ""
        End SyncLock
    End Sub

    Private Sub 追加评测记录(text As String)
        SyncLock 评测记录锁
            If 当前评测记录 Is Nothing Then Exit Sub
            当前评测记录.AppendLine(text)
        End SyncLock
    End Sub

    Private Sub 追加FFmpeg输出记录(line As String)
        If line Is Nothing Then Exit Sub
        追加评测记录(line)
    End Sub

    ' 向 plugin.log 写入一条带级别和模块名的结构化日志。
    Private Sub 写插件日志(level As String, message As String, Optional ex As Exception = Nothing)
        PluginLog.Write(level, message, ex, "VmafxQualityForm")
    End Sub

    ' 日志键值中出现的路径若包含空格，用双引号包裹，便于日志解析。
    Private Shared Function 引用值(value As String) As String
        Dim v = If(value, "")
        If v.Contains(" ") Then Return """" & v & """"
        Return v
    End Function

    Private Sub 追加最终成绩记录(metrics As IEnumerable(Of 指标类型), items As IEnumerable(Of UltraDetailListView.ListItem))
        追加评测记录("")
        追加评测记录("最终成绩")
        For Each item In items
            Dim data = 获取项数据(item)
            追加评测记录($"文件：{data.文件路径}")
            追加评测记录($"状态：{data.状态}")
            For Each metric In metrics
                Dim result As 指标结果数据 = Nothing
                data.指标结果.TryGetValue(metric, result)
                追加评测记录($"  {获取指标名称(metric)}：{格式化指标记录(metric, result)}")
            Next
        Next
    End Sub

    Private Sub 结束当前评测记录(status As String, metrics As IEnumerable(Of 指标类型), items As IEnumerable(Of UltraDetailListView.ListItem))
        If 当前评测记录 Is Nothing Then Exit Sub
        追加评测记录("")
        追加评测记录($"结束时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}")
        追加评测记录($"结束状态：{status}")
        追加最终成绩记录(metrics, items)
        SyncLock 评测记录锁
            最后评测记录 = 当前评测记录.ToString()
            当前评测记录 = Nothing
        End SyncLock
        ' 每轮评测结束即保存当前列表状态，与是否手动导出无关。
        保存页面状态()
    End Sub

    Private Sub 原视频路径已更改(sender As Object, e As EventArgs) Handles MTB_原视频文件路径.TextChanged
        If 页面状态保存计时器 Is Nothing Then
            页面状态保存计时器 = New System.Windows.Forms.Timer With {.Interval = 600}
            AddHandler 页面状态保存计时器.Tick, AddressOf 页面状态保存计时器_Tick
        End If

        页面状态保存计时器.Stop()
        页面状态保存计时器.Start()
    End Sub

    Private Sub 页面状态保存计时器_Tick(sender As Object, e As EventArgs)
        页面状态保存计时器.Stop()
        保存页面状态()
    End Sub

    Private Sub 页面宿主窗体_FormClosing(sender As Object, e As FormClosingEventArgs)
        保存待处理页面状态()
    End Sub

    Private Sub 保存待处理页面状态()
        If 页面状态保存计时器 Is Nothing OrElse Not 页面状态保存计时器.Enabled Then Return
        页面状态保存计时器.Stop()
        保存页面状态()
    End Sub

    Private Sub 保存页面状态()
        Try
            Dim state As New 页面状态 With {
                .原视频 = MTB_原视频文件路径.Text,
                .Vmaf模型 = MCB_模型选择.SelectedModelValue,
                .Pooling = MCB_Pooling.Text,
                .SubSample = MCB_SubSample.Text,
                .VmafCuda = MCB_模型选择.SelectedUsesCuda,
                .加速后端 = 加速后端,
                .加速设备 = 加速设备
            }

            For Each metric In 全部指标
                state.指标(获取指标名称(metric)) = 获取指标复选框(metric).Checked
            Next

            For Each item In UltraDetailListView1.Items
                Dim data = 获取项数据(item)
                Dim savedFile As New 页面状态文件 With {
                    .文件路径 = data.文件路径,
                    .状态 = data.状态,
                    .最近错误 = data.最近错误
                }

                For Each entry In data.指标结果
                    Dim result = entry.Value
                    If result Is Nothing Then Continue For

                    ' 未成功的结果没有可保存的分数，避免 NaN 阻断错误记录的序列化。
                    Dim savedResult As New 页面状态结果 With {
                        .成功 = result.成功,
                        .汇总值 = If(result.成功, result.汇总值, 0.0),
                        .已处理帧数 = result.已处理帧数,
                        .错误信息 = result.错误信息,
                        .实际模型 = result.实际模型,
                        .模型说明 = result.模型说明
                    }

                    SyncLock result.数据锁
                        savedResult.每帧数据 = If(result.每帧数据 Is Nothing, New List(Of Double), New List(Of Double)(result.每帧数据))
                        savedResult.每帧帧号 = If(result.每帧帧号 Is Nothing, New List(Of Integer), New List(Of Integer)(result.每帧帧号))
                        savedResult.评测帧率 = result.评测帧率
                        savedResult.评测起始秒数 = result.评测起始秒数
                        savedResult.帧间隔 = result.帧间隔
                    End SyncLock

                    savedFile.指标结果(获取指标名称(entry.Key)) = savedResult
                Next

                state.文件.Add(savedFile)
            Next

            BridgeSettings.实例对象.质量评测页面状态 = JsonSerializer.Serialize(state, BridgeJson.Options)
            BridgeSettings.后台保存设置()
        Catch
        End Try
    End Sub

    Private Sub 恢复页面状态()
        Try
            Dim raw = BridgeSettings.实例对象?.质量评测页面状态
            If String.IsNullOrWhiteSpace(raw) Then Exit Sub
            Dim state = JsonSerializer.Deserialize(Of 页面状态)(raw, BridgeJson.Options)
            If state Is Nothing Then Exit Sub
            MTB_原视频文件路径.Text = state.原视频
            ' 每次打开页面均使用 AUTO；旧设置中的具体模型不能覆盖默认值。
            MCB_模型选择.SelectedIndex = MCB_模型选择.FirstModelIndex
            MCB_Pooling.Text = state.Pooling
            MCB_SubSample.Text = state.SubSample
            Dim restoredIndex = ScorerBackendPolicy.SelectionIndex(state.加速后端)
            待恢复设备 = state.加速设备
            MCB_加速后端.SelectedIndex = restoredIndex
            For Each metric In 全部指标
                Dim isChecked As Boolean
                If state.指标 IsNot Nothing AndAlso state.指标.TryGetValue(获取指标名称(metric), isChecked) Then
                    获取指标复选框(metric).Checked = isChecked
                End If
            Next
            For Each savedFile In If(state.文件, New List(Of 页面状态文件))
                If savedFile Is Nothing OrElse Not File.Exists(savedFile.文件路径) Then Continue For

                Dim item = 创建文件项(savedFile.文件路径)
                Dim data = 获取项数据(item)
                data.状态 = savedFile.状态
                data.最近错误 = savedFile.最近错误

                For Each entry In If(savedFile.指标结果, New Dictionary(Of String, 页面状态结果))
                    Dim metric As 指标类型
                    If entry.Value Is Nothing OrElse Not [Enum].TryParse(entry.Key, metric) Then Continue For

                    Dim savedResult = entry.Value
                    Dim result As New 指标结果数据 With {
                        .成功 = savedResult.成功,
                        .汇总值 = If(savedResult.成功, savedResult.汇总值, Double.NaN),
                        .已处理帧数 = savedResult.已处理帧数,
                        .错误信息 = savedResult.错误信息,
                        .每帧数据 = If(savedResult.每帧数据, New List(Of Double)),
                        .实际模型 = savedResult.实际模型,
                        .模型说明 = savedResult.模型说明,
                        .每帧帧号 = If(savedResult.每帧帧号, New List(Of Integer)),
                        .评测帧率 = savedResult.评测帧率,
                        .评测起始秒数 = savedResult.评测起始秒数,
                        .帧间隔 = If(savedResult.帧间隔 > 0,
                                     savedResult.帧间隔,
                                     If(metric = 指标类型.VMAF, 获取Vmaf帧间隔(state.SubSample), 1))
                    }

                    data.指标结果(metric) = result
                    设置指标文本(item, metric, 获取指标文本(metric, result, "未评测"))
                Next

                UltraDetailListView1.Items.Add(item)
            Next
            刷新列表布局和图表()
        Catch
        End Try
    End Sub

    Private Async Function 开始评测Async(token As CancellationToken, metrics As List(Of 指标类型), itemsToRun As List(Of UltraDetailListView.ListItem), overwriteDecision As 覆盖已有成绩决策) As Task
        Dim reference = MTB_原视频文件路径.Text.Trim()
        Dim startTime = MTB_从头开始.Text.Trim()
        Dim duration = MTB_评测时长.Text.Trim()
        Dim referenceInfo = Await 获取视频流信息Async(reference, token)
        本轮Vmaf模型 = Nothing
        本轮Vmaf说明 = ""
        本轮Vmaf错误 = ""
        If metrics.Contains(指标类型.VMAF) Then
            Try
                token.ThrowIfCancellationRequested()
                本轮Vmaf模型 = MCB_模型选择.SelectedModel
                If 本轮Vmaf模型 Is Nothing Then Throw New InvalidOperationException("请选择 VMAF 模型。")
                If 本轮Vmaf模型.IsAuto Then
                    本轮Vmaf模型 = 解析AutoVmaf模型(可用Vmaf模型, referenceInfo.宽度, referenceInfo.高度, 解析帧率值(referenceInfo.帧率), 本轮Vmaf说明, 是Hdr视频(referenceInfo))
                Else
                    本轮Vmaf说明 = $"手动模型：{本轮Vmaf模型.ModelValue}{If(本轮Vmaf模型.UseCuda, " · CUDA", "") }"
                    If 解析帧率值(referenceInfo.帧率) > 60 Then 本轮Vmaf说明 &= "；HFR 比普通版更合理，但已超出其明确的约 50/60 fps 校准区间，结果仅供参考。"
                End If
                检查Vmaf模型可用性(本轮Vmaf模型)
            Catch ex As OperationCanceledException When token.IsCancellationRequested
                Throw
            Catch ex As Exception
                写插件日志("ERROR", "VMAF 模型准备失败: " & ex.Message, ex)
                本轮Vmaf错误 = "VMAF 模型准备失败：" & PluginErrorMessages.ToUserMessage(ex.Message, "VMAF model preparation")
                本轮Vmaf说明 = 本轮Vmaf错误
                写插件日志("WARN", $"模型解析失败 model={引用值(If(本轮Vmaf模型?.ModelValue, ""))} error={ex.Message}")
            End Try
            追加评测记录(本轮Vmaf说明)
        End If
        Dim overwriteExisting = overwriteDecision = 覆盖已有成绩决策.覆盖

        For Each item In itemsToRun
            Dim data = 获取项数据(item)
            data.状态 = "等待"
            data.最近错误 = ""
            For Each metric In metrics
                If overwriteExisting OrElse Not 指标已有成绩(data, metric) Then 设置指标文本(item, metric, "等待")
            Next
        Next
        刷新全部评分颜色()

        Dim 对比视频流 As New Dictionary(Of UltraDetailListView.ListItem, 视频流信息)()
        Dim 允许奇数边 = False
        If metrics.Contains(指标类型.VMAF) Then
            For Each item In itemsToRun
                token.ThrowIfCancellationRequested()
                对比视频流(item) = Await 获取视频流信息Async(获取项数据(item).文件路径, token)
            Next
            允许奇数边 = 有视频尺寸(referenceInfo) AndAlso
                对比视频流.Values.All(Function(info) 有视频尺寸(info) AndAlso
                    referenceInfo.宽度 Mod info.宽度 = 0 AndAlso referenceInfo.高度 Mod info.高度 = 0)
        End If

        For Each item In itemsToRun
            token.ThrowIfCancellationRequested()
            Dim data = 获取项数据(item)
            data.状态 = "处理中"
            data.最近错误 = ""
            刷新列表项显示()
            Dim distortedInfo As 视频流信息 = Nothing
            If Not 对比视频流.TryGetValue(item, distortedInfo) Then
                distortedInfo = Await 获取视频流信息Async(data.文件路径, token)
            End If

            For Each metric In metrics
                token.ThrowIfCancellationRequested()
                If Not overwriteExisting AndAlso 指标已有成绩(data, metric) Then
                    恢复指标文本(item, metric)
                    追加评测记录("")
                    追加评测记录($"文件：{data.文件路径}")
                    追加评测记录($"项目：{获取指标名称(metric)}")
                    追加评测记录("跳过：已有成绩，用户选择不覆盖")
                    Continue For
                End If

                设置指标文本(item, metric, "处理中")
                刷新列表项显示()
                Dim result As New 指标结果数据()
                data.指标结果(metric) = result
                刷新图表()
                Await 运行单项指标Async(reference, data.文件路径, metric, startTime, duration, referenceInfo, distortedInfo, token, item, result, 允许奇数边)
                If Not result.成功 Then data.最近错误 = result.错误信息
                设置指标文本(item, metric, 获取指标文本(metric, result, "失败"))
                刷新评分颜色(metric)
                调整列宽()
                刷新图表()
            Next

            For Each metric In 全部指标
                If metrics.Contains(metric) Then Continue For
                Dim retained As 指标结果数据 = Nothing
                If data.指标结果.TryGetValue(metric, retained) AndAlso retained.成功 Then
                    设置指标文本(item, metric, 格式化分数(retained.汇总值, metric))
                ElseIf Not data.指标结果.ContainsKey(metric) Then
                    设置指标文本(item, metric, "未评测")
                End If
            Next
            data.状态 = If(data.指标结果.Values.Any(Function(x) x.成功), "完成", "失败")
            刷新列表项显示()
        Next
        刷新全部评分颜色()
    End Function

    Private Async Function 运行单项指标Async(reference As String, distorted As String, metric As 指标类型, startTime As String, duration As String, referenceInfo As 视频流信息, distortedInfo As 视频流信息, token As CancellationToken, item As UltraDetailListView.ListItem, result As 指标结果数据, 允许奇数边 As Boolean) As Task(Of 指标结果数据)
        追加评测记录("")
        追加评测记录($"文件：{distorted}")
        追加评测记录($"项目：{获取指标名称(metric)}")
        Dim 项耗时 = Stopwatch.StartNew()
        Try
            token.ThrowIfCancellationRequested()
            Dim primaryInfo = If(metric = 指标类型.XPSNR, referenceInfo, distortedInfo)
            result.评测帧率 = 解析帧率值(获取FFMetrics帧率参数(primaryInfo))
            result.评测起始秒数 = 获取评测起始秒数(startTime, result.评测帧率)
            result.帧间隔 = If(metric = 指标类型.VMAF, 获取Vmaf帧间隔(获取下拉框文本(MCB_SubSample, "0")), 1)
            If metric = 指标类型.VMAF Then
                result.实际模型 = If(本轮Vmaf模型?.IsAuto = False, 本轮Vmaf模型.ModelValue, "")
                result.模型说明 = 本轮Vmaf说明
                If Not 有视频尺寸(referenceInfo) OrElse Not 有视频尺寸(distortedInfo) Then
                    result.错误信息 = "无法读取原视频或对比视频的尺寸，不能进行 VMAF 对齐"
                ElseIf Not 允许奇数边 AndAlso (有奇数边(referenceInfo) OrElse 有奇数边(distortedInfo)) Then
                    result.错误信息 = Vmaf奇数边错误
                Else
                    result.错误信息 = If(本轮Vmaf模型?.IsHdr = True AndAlso
                                         (是已探测非Hdr源(referenceInfo) OrElse 是已探测非Hdr源(distortedInfo)),
                                         Vmaf非Hdr源错误, 本轮Vmaf错误)
                End If
                If result.错误信息 <> "" Then
                    追加评测记录($"本项结果：{格式化指标记录(metric, result, "失败")}")
                    写插件日志("WARN", $"指标完成 file={引用值(distorted)} metric={metric} success=false elapsedMs={项耗时.ElapsedMilliseconds} error={引用值(result.错误信息)}")
                    Return result
                End If
            End If

            Dim vmafPool = If(metric = 指标类型.VMAF, 获取下拉框文本(MCB_Pooling, "mean"), "")
            If metric = 指标类型.VMAF Then
                Dim tempPath = Path.Combine(Path.GetTempPath(), $"vmafx_quality_{Guid.NewGuid():N}_vmaf.log")
                Try
                    Dim scorerPath = ScorerRun.ScoringScorerPathFor(加速后端)
                    If String.IsNullOrWhiteSpace(scorerPath) OrElse Not File.Exists(scorerPath) Then
                        Throw New InvalidOperationException("未安装 " & ScorerRun.BackendDisplayName(加速后端) & " 评分器")
                    End If
                    Dim arguments = 构建Vmaf评分参数(reference, distorted, startTime, duration, tempPath, referenceInfo, distortedInfo)
                    追加评测记录($"命令行：{scorerPath} {String.Join(" ", arguments.Select(AddressOf 引用参数))}")
                    追加评测记录("VMAFx 输出：")
                    Dim processResult = Await 运行Vmaf评分进程Async(scorerPath, arguments, tempPath, item, result, token)
                    token.ThrowIfCancellationRequested()
                    If processResult.ExitCode <> 0 Then
                        Dim technicalError = 提取Vmafx错误(processResult.Output)
                        写插件日志("WARN", $"VMAFx 评分器失败 file={引用值(distorted)} error={technicalError}")
                        Dim context = "VMAF " & ScorerRun.BackendDisplayName(加速后端)
                        If 加速后端 = ScorerRun.BackendIntelLowLoad Then context &= "（CPU评分，Intel QSV/D3D11VA 自动硬解并回退）"
                        result.错误信息 = PluginErrorMessages.ToUserMessage(technicalError, context)
                    Else
                        Dim parsed = 解析指标结果(metric, tempPath, processResult.Output, vmafPool, result.帧间隔)
                        If Not parsed.成功 AndAlso String.IsNullOrWhiteSpace(parsed.错误信息) Then parsed.错误信息 = "未能解析评测结果"
                        覆盖指标结果(result, parsed)
                    End If
                Finally
                    Try
                        File.Delete(tempPath)
                    Catch ex As Exception
                        ScorerLog.Write("DEBUG", "删除 VMAF 临时文件失败: " & tempPath, ex, "ScorerRunner")
                    End Try
                End Try
                追加评测记录($"本项结果：{格式化指标记录(metric, result, "失败")}")
                写插件日志(If(result.成功, "INFO", "WARN"), $"指标完成 file={引用值(distorted)} metric={metric} success={result.成功.ToString().ToLowerInvariant()} mean={If(result.成功, result.汇总值.ToString("F4", CultureInfo.InvariantCulture), "NA")} elapsedMs={项耗时.ElapsedMilliseconds} error={If(result.错误信息, "")}")
                Return result
            End If

            For Each 优先硬解 In {True, False}
                token.ThrowIfCancellationRequested()
                Dim tempPath = Path.Combine(Path.GetTempPath(), $"vmafx_quality_{Guid.NewGuid():N}_{metric.ToString().ToLowerInvariant()}.log")
                Try
                    Dim arguments = 构建指标命令(reference, distorted, metric, startTime, duration, tempPath, referenceInfo, distortedInfo, 优先硬解)
                    If startTime = "" AndAlso duration = "" Then
                        追加评测记录($"命令行：{获取FFmpeg文件名()} {arguments}")
                    End If
                    追加评测记录("FFmpeg 输出：")
                    Dim processResult = Await 运行指标进程Async(arguments, tempPath, metric, item, result, token)
                    token.ThrowIfCancellationRequested()
                    If processResult.ExitCode <> 0 Then
                        If 优先硬解 Then
                            追加评测记录("优先硬解的尝试失败，使用软件解码重试本项")
                            SyncLock result.数据锁
                                result.每帧数据.Clear()
                                result.每帧帧号.Clear()
                                result.已处理帧数 = 0
                            End SyncLock
                            Continue For
                        End If
                        Dim technicalError = 提取错误信息(processResult.Output)
                        写插件日志("WARN", $"FFmpeg 指标进程失败 file={引用值(distorted)} metric={metric} error={technicalError}")
                        result.错误信息 = PluginErrorMessages.ToUserMessage(technicalError, metric.ToString())
                    Else
                        Dim parsed = 解析指标结果(metric, tempPath, processResult.Output, vmafPool, result.帧间隔)
                        If Not parsed.成功 AndAlso String.IsNullOrWhiteSpace(parsed.错误信息) Then parsed.错误信息 = "未能解析评测结果"
                        覆盖指标结果(result, parsed)
                    End If
                    Exit For
                Finally
                    Try
                        File.Delete(tempPath)
                    Catch ex As Exception
                        ScorerLog.Write("DEBUG", "删除指标临时文件失败: " & tempPath, ex, "ScorerRunner")
                    End Try
                End Try
            Next
            追加评测记录($"本项结果：{格式化指标记录(metric, result, "失败")}")
            写插件日志(If(result.成功, "INFO", "WARN"), $"指标完成 file={引用值(distorted)} metric={metric} success={result.成功.ToString().ToLowerInvariant()} mean={If(result.成功, result.汇总值.ToString("F4", CultureInfo.InvariantCulture), "NA")} elapsedMs={项耗时.ElapsedMilliseconds} error={If(result.错误信息, "")}")
        Catch ex As OperationCanceledException When token.IsCancellationRequested
            result.错误信息 = "已取消"
            追加评测记录("本项结果：已取消")
            Throw
        Catch ex As Exception
            result.错误信息 = PluginErrorMessages.FromException(ex, "metric " & metric.ToString())
            追加评测记录($"本项结果：失败，{result.错误信息}")
        End Try
        Return result
    End Function

    Private Shared Function 是图片文件(path As String) As Boolean
        If String.IsNullOrWhiteSpace(path) Then Return False
        Select Case IO.Path.GetExtension(path).ToLowerInvariant()
            Case ".avif", ".avifs", ".jxl", ".jpg", ".jpeg", ".jpe", ".jfif",
                 ".png", ".apng", ".webp", ".bmp", ".dib", ".tif", ".tiff",
                 ".gif", ".heic", ".heif", ".hif", ".jp2", ".j2k", ".j2c",
                 ".jpx", ".jpf", ".ico", ".tga", ".exr", ".hdr", ".pfm", ".qoi"
                Return True
            Case Else
                Return False
        End Select
    End Function

    Private Function 构建Vmaf评分参数(reference As String, distorted As String, startTime As String, duration As String,
                                      tempPath As String, referenceInfo As 视频流信息, distortedInfo As 视频流信息) As List(Of String)
        Dim imageMode = 是图片文件(reference) AndAlso 是图片文件(distorted)
        If 是图片文件(reference) <> 是图片文件(distorted) Then
            Throw New InvalidOperationException("图片只能和图片对比，不能和视频混评")
        End If
        Dim modelPath = ScorerRun.ResolveModelPath(本轮Vmaf模型?.ModelValue)
        Dim args As New List(Of String) From {
            "score", "--ref", reference, "--dist", distorted,
            "--model", modelPath, "--json", tempPath,
            "--ffmpeg", 获取FFmpeg文件名(), "--ffprobe", ScorerRun.FfprobePath
        }
        If imageMode Then args.Add("--image")

        Dim legacyDeviceSelection = ScorerRun.UsesLegacyDeviceSelection(加速后端)
        args.AddRange(ScorerBackendPolicy.BuildAccelerationArguments(加速后端, 加速设备, imageMode, legacyDeviceSelection))

        Dim polygonRate = 解析帧率值(获取FFMetrics帧率参数(distortedInfo))
        Dim startSeconds = 解析秒数(startTime)
        If Not imageMode AndAlso startSeconds > 0 Then
            args.Add("--trim-start")
            args.Add(startSeconds.ToString("0.######", CultureInfo.InvariantCulture))
        End If
        Dim durationSeconds = 解析秒数(duration)
        If Not imageMode AndAlso durationSeconds > 0 Then
            args.Add("--trim-duration")
            args.Add(durationSeconds.ToString("0.######", CultureInfo.InvariantCulture))
        End If

        Dim subsample = 获取Vmaf帧间隔(获取下拉框文本(MCB_SubSample, "1"))
        If Not imageMode AndAlso subsample > 1 Then
            args.Add("--subsample")
            args.Add(subsample.ToString(CultureInfo.InvariantCulture))
        End If

        Dim threads = If(ScorerBackendPolicy.UsesCpuScoring(加速后端),
                         Math.Max(1, Environment.ProcessorCount - 1),
                         0)
        args.Add("--threads")
        args.Add(threads.ToString(CultureInfo.InvariantCulture))

        ' 与 3FUI 一样按原视频尺寸对齐；VMAFx 内部用 bicubic 缩放 + yuv420p(10le)。
        If referenceInfo IsNot Nothing AndAlso referenceInfo.宽度 > 0 AndAlso referenceInfo.高度 > 0 Then
            args.Add("--scale")
            args.Add($"{referenceInfo.宽度}x{referenceInfo.高度}")
        End If
        Return args
    End Function

    Private Async Function 运行Vmaf评分进程Async(scorerPath As String, arguments As List(Of String), tempPath As String,
                                                item As UltraDetailListView.ListItem, result As 指标结果数据,
                                                token As CancellationToken) As Task(Of 进程运行结果)
        Dim output As New StringBuilder()
        Dim process As New Process()
        process.StartInfo.FileName = scorerPath
        process.StartInfo.WorkingDirectory = Path.GetDirectoryName(scorerPath)
        process.StartInfo.UseShellExecute = False
        process.StartInfo.RedirectStandardOutput = True
        process.StartInfo.RedirectStandardError = True
        process.StartInfo.StandardOutputEncoding = Encoding.UTF8
        process.StartInfo.StandardErrorEncoding = Encoding.UTF8
        process.StartInfo.CreateNoWindow = True
        ScorerRun.ConfigureScorerEnvironment(process.StartInfo, scorerPath)
        ScorerBackendPolicy.ConfigureDeviceEnvironment(process.StartInfo, 加速后端, 加速设备,
                                                       ScorerRun.UsesLegacyDeviceSelection(加速后端))
        For Each argument In arguments
            process.StartInfo.ArgumentList.Add(argument)
        Next

        Using registration = token.Register(Sub()
                                                Try
                                                    If Not process.HasExited Then process.Kill(True)
                                                Catch
                                                End Try
                                            End Sub)
            process.Start()
            Dim stdoutTask = Task.Run(Async Function()
                                          Dim line As String
                                          Do
                                              line = Await process.StandardOutput.ReadLineAsync()
                                              If line Is Nothing Then Exit Do
                                              SyncLock output
                                                  output.AppendLine(line)
                                              End SyncLock
                                              处理Vmafx输出行(line, item, result)
                                          Loop
                                      End Function)
            Dim stderrTask = Task.Run(Async Function()
                                          Dim line As String
                                          Do
                                              line = Await process.StandardError.ReadLineAsync()
                                              If line Is Nothing Then Exit Do
                                              SyncLock output
                                                  output.AppendLine(line)
                                              End SyncLock
                                              追加FFmpeg输出记录(line)
                                          Loop
                                      End Function)
            Await process.WaitForExitAsync(token)
            Await Task.WhenAll(stdoutTask, stderrTask)
            Dim text As String
            SyncLock output
                text = output.ToString()
            End SyncLock
            Return New 进程运行结果 With {.ExitCode = process.ExitCode, .Output = text}
        End Using
    End Function

    Private Sub 处理Vmafx输出行(line As String, item As UltraDetailListView.ListItem, result As 指标结果数据)
        If String.IsNullOrWhiteSpace(line) Then Exit Sub
        Try
            Using doc = JsonDocument.Parse(line)
                Dim root = doc.RootElement
                Dim eventName = 获取Json字符串(root, "event")
                If eventName = "progress" Then
                    Dim frameValue = 获取Json数字(root, "frame")
                    If Double.IsNaN(frameValue) Then Return
                    Dim frame = CInt(frameValue)
                    If frame > 0 Then
                        SyncLock result.数据锁
                            If frame > result.已处理帧数 Then result.已处理帧数 = frame
                        End SyncLock
                        更新运行中显示(item, 指标类型.VMAF, result)
                    End If
                    Return
                ElseIf eventName = "result" Then
                    Dim actualBackend = 获取Json字符串(root, "backend")
                    If Not String.IsNullOrWhiteSpace(actualBackend) Then
                        实际评分后端 = actualBackend
                    End If
                    Dim actualDecode = 获取Json字符串(root, "decode")
                    If Not String.IsNullOrWhiteSpace(actualBackend) Then
                        Dim hint = ScorerBackendPolicy.ResultHint(加速后端, actualBackend, actualDecode,
                                                                 If(加速后端 = ScorerRun.BackendCuda,
                                                                    ScorerRun.ZeroCopyScorerAvailable, True))
                        HtmlColorLabel_加速提示.ForeColor = If(ScorerBackendPolicy.IsScoringFallback(加速后端, actualBackend),
                                                              Color.Orange, Color.YellowGreen)
                        HtmlColorLabel_加速提示.Text = hint
                        追加FFmpeg输出记录("评分/解码实际路径：" & hint)
                    End If
                    追加FFmpeg输出记录("评分完成：" & line)
                    Dim metadataScore = 获取Json数字(root, "metadata_score")
                    If Not Double.IsNaN(metadataScore) AndAlso metadataScore < 99.999 Then
                        追加FFmpeg输出记录("HDR 元数据保真：" & metadataScore.ToString("F3", CultureInfo.InvariantCulture))
                    End If
                    Return
                ElseIf eventName = "error" Then
                    追加FFmpeg输出记录("VMAFx 错误：" & 获取Json字符串(root, "message"))
                    Return
                End If
            End Using
        Catch
        End Try
        追加FFmpeg输出记录(line)
    End Sub

    Private Shared Function 获取Json字符串(element As JsonElement, propertyName As String) As String
        Dim value As JsonElement
        If element.TryGetProperty(propertyName, value) AndAlso value.ValueKind = JsonValueKind.String Then
            Return value.GetString()
        End If
        Return ""
    End Function

    Private Shared Function 提取Vmafx错误(output As String) As String
        If String.IsNullOrWhiteSpace(output) Then Return "VMAFx 评分失败"
        Dim lines = output.Split({vbCrLf, vbLf}, StringSplitOptions.RemoveEmptyEntries)
        For i = lines.Length - 1 To 0 Step -1
            Dim line = lines(i).Trim()
            If line.StartsWith("vmafx-score:", StringComparison.OrdinalIgnoreCase) Then Return line
            Try
                Using doc = JsonDocument.Parse(line)
                    Dim message = 获取Json字符串(doc.RootElement, "message")
                    If Not String.IsNullOrWhiteSpace(message) Then Return message
                End Using
            Catch
            End Try
        Next
        Return lines.LastOrDefault()?.Trim()
    End Function

    Private Async Function 运行指标进程Async(arguments As String, tempPath As String, metric As 指标类型, item As UltraDetailListView.ListItem, result As 指标结果数据, token As CancellationToken) As Task(Of 进程运行结果)
        Using pollCts = If(metric = 指标类型.VMAF, Nothing, CancellationTokenSource.CreateLinkedTokenSource(token))
            Dim pollTask = If(pollCts Is Nothing, Task.CompletedTask, 轮询Stats文件Async(tempPath, metric, item, result, pollCts.Token))
            Dim processTask = 运行FFmpegAsync(arguments, token,
                Sub(line)
                    追加FFmpeg输出记录(line)
                    处理FFmpeg实时输出(line, metric, item, result)
                End Sub)
            ' 即使进程失败或取消，也要等统计轮询停止后才清理文件或开始下一次。
            Await Task.WhenAny(processTask)
            pollCts?.Cancel()
            Try
                Await pollTask
            Catch ex As OperationCanceledException
            End Try
            Return Await processTask
        End Using
    End Function

    Private Sub 覆盖指标结果(target As 指标结果数据, source As 指标结果数据)
        If target Is Nothing OrElse source Is Nothing Then Exit Sub
        SyncLock target.数据锁
            target.成功 = source.成功
            target.汇总值 = source.汇总值
            target.每帧数据 = New List(Of Double)(source.每帧数据)
            target.每帧帧号 = New List(Of Integer)(source.每帧帧号)
            Dim lastFrameCount = If(target.每帧帧号.Count = 0, target.每帧数据.Count, target.每帧帧号.Max() + 1)
            target.已处理帧数 = Math.Max(target.已处理帧数, Math.Max(source.已处理帧数, lastFrameCount))
            target.错误信息 = source.错误信息
        End SyncLock
    End Sub

    Private Async Function 轮询Stats文件Async(statsPath As String, metric As 指标类型, item As UltraDetailListView.ListItem, result As 指标结果数据, token As CancellationToken) As Task
        Do While Not token.IsCancellationRequested
            Try
                If File.Exists(statsPath) Then
                    Dim parsed = 解析运行中Stats(metric, statsPath)
                    If parsed.每帧数据.Count > 0 Then
                        SyncLock result.数据锁
                            result.每帧数据 = New List(Of Double)(parsed.每帧数据)
                            result.每帧帧号 = New List(Of Integer)(parsed.每帧帧号)
                            result.已处理帧数 = Math.Max(result.已处理帧数, result.每帧数据.Count)
                        End SyncLock
                        更新运行中显示(item, metric, result)
                    End If
                End If
            Catch
            End Try
            Await Task.Delay(500, token)
        Loop
    End Function

    Private Function 解析运行中Stats(metric As 指标类型, path As String) As 指标结果数据
        Select Case metric
            Case 指标类型.PSNR
                Return 解析键值Stats(指标类型.PSNR, path, "", "psnr_avg", "average:")
            Case 指标类型.SSIM
                Return 解析键值Stats(指标类型.SSIM, path, "", "All", "All:")
            Case 指标类型.XPSNR
                Return 解析XpsnrStats(path, "")
            Case Else
                Return New 指标结果数据()
        End Select
    End Function

    Private Sub 处理FFmpeg实时输出(line As String, metric As 指标类型, item As UltraDetailListView.ListItem, result As 指标结果数据)
        If String.IsNullOrWhiteSpace(line) Then Exit Sub
        Dim frame = 提取进度帧数(line)
        If frame <= 0 Then Exit Sub
        SyncLock result.数据锁
            If frame > result.已处理帧数 Then result.已处理帧数 = frame
        End SyncLock
        更新运行中显示(item, metric, result)
    End Sub

    Private Sub 更新运行中显示(item As UltraDetailListView.ListItem, metric As 指标类型, result As 指标结果数据)
        Dim frameCount As Integer
        SyncLock result.数据锁
            frameCount = Math.Max(result.已处理帧数, result.每帧数据.Count)
        End SyncLock

        界面线程执行(Sub()
                   If item IsNot Nothing AndAlso UltraDetailListView1.Items.Contains(item) Then
                       设置指标文本(item, metric, $"帧 {frameCount}")
                       刷新列表项显示()
                   End If
                   请求动态图表刷新()
               End Sub)
    End Sub

    Private Sub 请求动态图表刷新()
        Dim nowTicks = Environment.TickCount64
        If nowTicks - 最后动态图表刷新Tick < 700 Then Exit Sub
        最后动态图表刷新Tick = nowTicks
        刷新图表()
    End Sub

    Private Shared Function 提取进度帧数(line As String) As Integer
        Dim m = Regex.Match(line, "^\s*frame\s*=\s*(?<value>\d+)", RegexOptions.IgnoreCase Or RegexOptions.CultureInvariant)
        If Not m.Success Then Return 0
        Dim value As Integer
        If Integer.TryParse(m.Groups("value").Value, NumberStyles.Integer, CultureInfo.InvariantCulture, value) Then Return value
        Return 0
    End Function

    Private Function 构建指标命令(reference As String, distorted As String, metric As 指标类型, startTime As String, duration As String, tempPath As String, referenceInfo As 视频流信息, distortedInfo As 视频流信息, 优先硬解 As Boolean) As String
        Dim imageMode = 是图片文件(reference) OrElse 是图片文件(distorted)
        Dim distortedFrameRate = 获取FFMetrics帧率参数(distortedInfo)
        Dim referenceFrameRate = 获取FFMetrics帧率参数(referenceInfo)
        Dim durationFrameRate = If(String.IsNullOrWhiteSpace(distortedFrameRate), referenceFrameRate, distortedFrameRate)
        Dim 使用VmafCuda = metric = 指标类型.VMAF AndAlso 本轮Vmaf模型 IsNot Nothing AndAlso 本轮Vmaf模型.UseCuda
        Dim startPts = CLng(Decimal.Ceiling(解析秒数(startTime) * 1000000D))
        Dim seekTime = If(startPts > 0, (CDec(startPts) / 1000000D).ToString("0.######", CultureInfo.InvariantCulture), "")
        Dim arg As New StringBuilder("-hide_banner -nostdin -probesize 50M ")
        If seekTime <> "" Then arg.Append("-copyts -start_at_zero ")
        If 使用VmafCuda Then arg.Append("-init_hw_device cuda=vmaf:0 -filter_hw_device vmaf ")
        追加FFMetrics输入参数(arg, distorted, distortedFrameRate, seekTime, 优先硬解)
        追加FFMetrics输入参数(arg, reference, referenceFrameRate, seekTime, 优先硬解)

        Dim frameLimit = 获取FFMetrics帧数限制(duration, durationFrameRate)
        If imageMode Then
            arg.Append("-frames:v 1 ")
        ElseIf frameLimit > 0 Then
            arg.Append("-frames:v ").Append(frameLimit.ToString(CultureInfo.InvariantCulture)).Append(" "c)
        End If

        Dim filter As String
        Dim finalPixelFormat = If(使用VmafCuda,
                                  获取VmafCuda像素格式(referenceInfo, distortedInfo),
                                  获取指标像素格式(referenceInfo, distortedInfo))
        Dim model = If(metric = 指标类型.VMAF, 本轮Vmaf模型.ModelValue, "")
        Dim scaleDistorted As String
        Dim scaleReference As String
        If metric = 指标类型.VMAF Then
            Dim preprocessing = 构建Vmaf预处理滤镜(referenceInfo, distortedInfo, finalPixelFormat, 使用VmafCuda)
            scaleDistorted = preprocessing.Distorted
            scaleReference = preprocessing.Reference
            If 本轮Vmaf模型.IsHdr Then
                scaleDistorted &= 构建Hdr色彩标记(distortedInfo)
                scaleReference &= 构建Hdr色彩标记(referenceInfo)
            End If
            If 使用VmafCuda Then
                scaleDistorted &= ",hwupload"
                scaleReference &= ",hwupload"
            End If
        Else
            scaleDistorted = 构建视频预处理滤镜(distortedInfo, referenceInfo.宽度, referenceInfo.高度, finalPixelFormat)
            scaleReference = 构建像素格式滤镜(finalPixelFormat)
        End If
        ' 在原始相对 PTS 上裁掉关键帧预滚，首帧可以恰好等于所选时间。
        Dim trim = If(Not imageMode AndAlso startPts > 0, $"trim=start_pts={startPts.ToString(CultureInfo.InvariantCulture)},", "")
        Dim dist = $"[0:v]settb=AVTB,{trim}setpts=PTS-STARTPTS{scaleDistorted}[dist];"
        Dim ref = $"[1:v]settb=AVTB,{trim}setpts=PTS-STARTPTS{scaleReference}[ref];"
        Select Case metric
            Case 指标类型.PSNR
                filter = $"{dist}{ref}[dist][ref]psnr=eof_action=endall:stats_file={引用过滤器参数(tempPath)}"
            Case 指标类型.SSIM
                filter = $"{dist}{ref}[dist][ref]ssim=eof_action=endall:stats_file={引用过滤器参数(tempPath)}"
            Case 指标类型.XPSNR
                filter = $"{dist}{ref}[ref][dist]xpsnr=eof_action=endall:stats_file={引用过滤器参数(tempPath)}"
            Case 指标类型.VMAF
                Dim pool = 获取下拉框文本(MCB_Pooling, "mean")
                Dim subsample = 获取下拉框文本(MCB_SubSample, "0")
                ' libvmaf_cuda currently crashes when n_threads is greater than zero.
                Dim threads = If(使用VmafCuda, 0, Math.Max(1, Environment.ProcessorCount - 1))
                Dim subsampleOption = 构建Vmaf子采样参数(subsample)
                Dim modelOption = 构建Vmaf模型参数(model)
                Dim modelArgument = If(modelOption = "", "", $":model={转义过滤器值(modelOption)}")
                Dim vmafFilter = If(使用VmafCuda, "libvmaf_cuda", "libvmaf")
                filter = $"{dist}{ref}[dist][ref]{vmafFilter}=eof_action=endall:ts_sync_mode=nearest:log_fmt=json:log_path={引用过滤器参数(tempPath)}:n_threads={threads.ToString(CultureInfo.InvariantCulture)}{subsampleOption}:pool={转义过滤器值(pool)}{modelArgument}"
            Case Else
                Throw New InvalidOperationException("未知评测项目")
        End Select

        arg.Append("-lavfi ").Append(引用参数(filter)).Append(" -f null -")
        Return arg.ToString()
    End Function

    Private Shared Sub 追加FFMetrics输入参数(arg As StringBuilder, file As String, inputFrameRate As String, seekTime As String, 优先硬解 As Boolean)
        arg.Append(If(优先硬解, "-hwaccel auto ", "-hwaccel none "))
        If Not 是图片文件(file) Then
            If seekTime <> "" Then
                arg.Append("-ss ").Append(seekTime).Append(" -noaccurate_seek ")
            ElseIf Not String.IsNullOrWhiteSpace(inputFrameRate) Then
                arg.Append("-r ").Append(引用参数(inputFrameRate.Trim())).Append(" "c)
            End If
        End If
        arg.Append("-i ").Append(引用参数(file)).Append(" "c)
    End Sub

    Private Shared Function 构建Vmaf子采样参数(subsample As String) As String
        Dim value As Integer
        If Not Integer.TryParse(If(subsample, "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, value) OrElse value <= 0 Then Return ""
        Return $":n_subsample={value.ToString(CultureInfo.InvariantCulture)}"
    End Function

    Private Shared Function 获取Vmaf帧间隔(subsample As String) As Integer
        Dim value As Integer
        If Integer.TryParse(If(subsample, "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, value) AndAlso value > 0 Then Return value
        Return 1
    End Function

    Private Shared Function 构建Vmaf模型参数(model As String) As String
        Dim value = If(model, "").Trim()
        If value = "" Then Return ""
        If value.EndsWith(".json", StringComparison.OrdinalIgnoreCase) Then Return "path=" & value
        Return "version=" & value
    End Function

    Private Async Function 获取视频流信息Async(file As String, token As CancellationToken) As Task(Of 视频流信息)
        Dim result As New 视频流信息()
        If String.IsNullOrWhiteSpace(file) Then Return result
        Try
            Dim args = $"-v error -select_streams v:0 -show_entries stream=width,height,pix_fmt,avg_frame_rate,r_frame_rate,color_range,color_space,color_primaries,color_transfer,chroma_location -of json {引用参数(file)}"
            Dim probeResult = Await 运行FFprobeAsync(args, token)
            If probeResult.ExitCode <> 0 OrElse String.IsNullOrWhiteSpace(probeResult.Output) Then
                写插件日志("WARN", $"FFprobe 未返回视频流信息 file={引用值(file)} exitCode={probeResult.ExitCode} output={引用值(probeResult.Output)}")
                Return result
            End If

            Using doc = JsonDocument.Parse(probeResult.Output)
                Dim streams As JsonElement
                If Not doc.RootElement.TryGetProperty("streams", streams) OrElse streams.ValueKind <> JsonValueKind.Array OrElse streams.GetArrayLength() = 0 Then Return result

                Dim stream = streams.EnumerateArray().First()
                Dim width As JsonElement
                If stream.TryGetProperty("width", width) AndAlso width.ValueKind = JsonValueKind.Number Then width.TryGetInt32(result.宽度)
                Dim height As JsonElement
                If stream.TryGetProperty("height", height) AndAlso height.ValueKind = JsonValueKind.Number Then height.TryGetInt32(result.高度)
                Dim pixFmt As JsonElement
                If stream.TryGetProperty("pix_fmt", pixFmt) AndAlso pixFmt.ValueKind = JsonValueKind.String Then result.像素格式 = 清理像素格式(pixFmt.GetString())
                Dim avgFrameRate As JsonElement
                If stream.TryGetProperty("avg_frame_rate", avgFrameRate) AndAlso avgFrameRate.ValueKind = JsonValueKind.String Then result.帧率 = 清理帧率(avgFrameRate.GetString())
                If String.IsNullOrWhiteSpace(result.帧率) Then
                    Dim rFrameRate As JsonElement
                    If stream.TryGetProperty("r_frame_rate", rFrameRate) AndAlso rFrameRate.ValueKind = JsonValueKind.String Then result.帧率 = 清理帧率(rFrameRate.GetString())
                End If
                Dim colorRange As JsonElement
                If stream.TryGetProperty("color_range", colorRange) AndAlso colorRange.ValueKind = JsonValueKind.String Then result.色彩范围 = 清理色彩值(colorRange.GetString())
                Dim colorSpace As JsonElement
                If stream.TryGetProperty("color_space", colorSpace) AndAlso colorSpace.ValueKind = JsonValueKind.String Then result.色彩矩阵 = 清理色彩值(colorSpace.GetString())
                Dim colorPrimaries As JsonElement
                If stream.TryGetProperty("color_primaries", colorPrimaries) AndAlso colorPrimaries.ValueKind = JsonValueKind.String Then result.色彩原色 = 清理色彩值(colorPrimaries.GetString())
                Dim colorTransfer As JsonElement
                If stream.TryGetProperty("color_transfer", colorTransfer) AndAlso colorTransfer.ValueKind = JsonValueKind.String Then result.色彩传递 = 清理色彩值(colorTransfer.GetString())
                Dim chromaLocation As JsonElement
                If stream.TryGetProperty("chroma_location", chromaLocation) AndAlso chromaLocation.ValueKind = JsonValueKind.String Then result.色度位置 = 清理色彩值(chromaLocation.GetString())
            End Using
        Catch ex As OperationCanceledException
            Throw
        Catch ex As Exception
            写插件日志("WARN", $"FFprobe 信息读取异常 file={引用值(file)} error={ex.Message}", ex)
        End Try
        Return result
    End Function

    Private Async Function 运行FFprobeAsync(arguments As String, token As CancellationToken) As Task(Of 进程运行结果)
        Using process As New Process()
            process.StartInfo.FileName = 获取FFprobe文件名()
            process.StartInfo.WorkingDirectory = BridgeSettings.获取有效工作目录()
            process.StartInfo.Arguments = arguments
            process.StartInfo.UseShellExecute = False
            process.StartInfo.RedirectStandardOutput = True
            process.StartInfo.RedirectStandardError = True
            process.StartInfo.StandardOutputEncoding = Encoding.UTF8
            process.StartInfo.StandardErrorEncoding = Encoding.UTF8
            process.StartInfo.CreateNoWindow = True

            Using registration = token.Register(Sub()
                                                    Try
                                                        If Not process.HasExited Then process.Kill()
                                                    Catch
                                                    End Try
                                                End Sub)
                process.Start()
                Dim stdoutTask = process.StandardOutput.ReadToEndAsync(token)
                Dim stderrTask = process.StandardError.ReadToEndAsync(token)
                Await process.WaitForExitAsync(token)
                Dim stdout = Await stdoutTask
                Dim stderr = Await stderrTask
                Return New 进程运行结果 With {.ExitCode = process.ExitCode, .Output = stdout & vbCrLf & stderr}
            End Using
        End Using
    End Function

    Private Shared Function 获取FFprobe文件名() As String
        Return BridgeSettings.获取FFprobe进程文件名()
    End Function

    Private Shared Function 查找可执行文件(fileName As String) As String
        Dim name = If(fileName, "").Trim()
        If name = "" Then Return ""

        Dim searchDirs As New List(Of String)
        If Not String.IsNullOrWhiteSpace(Application.StartupPath) Then searchDirs.Add(Application.StartupPath)
        searchDirs.Add(Environment.CurrentDirectory)

        Dim pathValue = Environment.GetEnvironmentVariable("PATH")
        If Not String.IsNullOrWhiteSpace(pathValue) Then
            searchDirs.AddRange(pathValue.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        End If

        For Each rawDir In searchDirs
            Dim dir = If(rawDir, "").Trim().Trim(""""c)
            If dir = "" Then Continue For
            Try
                Dim candidate = Path.Combine(dir, name)
                If File.Exists(candidate) Then Return candidate
            Catch
            End Try
        Next

        Return ""
    End Function

    Private Shared Function 获取指标像素格式(referenceInfo As 视频流信息, distortedInfo As 视频流信息) As String
        Dim referenceFormat = 清理像素格式(If(referenceInfo?.像素格式, ""))
        Dim distortedFormat = 清理像素格式(If(distortedInfo?.像素格式, ""))

        ' 无需转换时不插入 format 滤镜，保留 FFMetrics 在同格式素材上的原始计分结果。
        If referenceFormat <> "" AndAlso String.Equals(referenceFormat, distortedFormat, StringComparison.OrdinalIgnoreCase) Then Return ""
        Return 统一评测像素格式
    End Function

    Private Shared Function 获取VmafCuda像素格式(referenceInfo As 视频流信息, distortedInfo As 视频流信息) As String
        Dim formats = {清理像素格式(If(referenceInfo?.像素格式, "")), 清理像素格式(If(distortedInfo?.像素格式, ""))}
        For Each pixelFormatValue In formats
            If pixelFormatValue.Contains("10", StringComparison.OrdinalIgnoreCase) OrElse
               pixelFormatValue.Contains("12", StringComparison.OrdinalIgnoreCase) OrElse
               pixelFormatValue.Contains("16", StringComparison.OrdinalIgnoreCase) OrElse
               pixelFormatValue.Contains("p010", StringComparison.OrdinalIgnoreCase) OrElse
               pixelFormatValue.Contains("p016", StringComparison.OrdinalIgnoreCase) Then
                Return "yuv444p16le"
            End If
        Next

        ' libvmaf_cuda 只接受 yuv420p 或 yuv444p16 的 CUDA 帧。
        Return "yuv420p"
    End Function

    Private Shared Function 获取FFMetrics帧率参数(info As 视频流信息) As String
        Dim rate = 解析帧率值(If(info?.帧率, ""))
        If rate <= 0 Then Return ""
        Return rate.ToString("0.##", CultureInfo.InvariantCulture)
    End Function

    Private Shared Function 获取FFMetrics帧数限制(duration As String, frameRateText As String) As Integer
        Dim seconds = 解析秒数(duration)
        Dim frameRate = 解析帧率值(frameRateText)
        If seconds <= 0 OrElse frameRate <= 0 Then Return 0
        Return Math.Max(1, CInt(Math.Ceiling(seconds * frameRate)))
    End Function

    Private Shared Function 获取评测起始秒数(startTime As String, frameRate As Double) As Double
        Dim seconds = 解析秒数(startTime)
        If Not Double.IsFinite(frameRate) OrElse frameRate <= 0 Then Return seconds
        ' trim 保留时间戳不小于开始时间的首帧；开始时间落在两帧之间时向后一帧对齐。
        Return Math.Ceiling(seconds * frameRate - 0.000000001) / frameRate
    End Function

    Private Shared Function 解析秒数(value As String) As Decimal
        Dim seconds As Decimal
        Return If(尝试解析时间秒数(value, seconds), seconds, 0D)
    End Function

    Private Shared Function 尝试解析时间秒数(text As String, ByRef seconds As Decimal) As Boolean
        Dim maxSeconds = Long.MaxValue / 1000000D
        seconds = 0D
        text = If(text, "").Trim()
        If text = "" Then Return False

        Dim parts = text.Split(":"c)
        If parts.Length > 3 Then Return False
        ' 直接解析十进制秒数，避免二进制浮点误差使取整后的截止点跳过边界帧。
        For Each part In parts
            Dim value As Decimal
            If Not Decimal.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, value) OrElse value < 0 OrElse value > maxSeconds Then Return False
            seconds = seconds * 60D + value
            If seconds > maxSeconds Then Return False
        Next
        Return True
    End Function

    Private Shared Function 解析帧率值(value As String) As Double
        Dim text = If(value, "").Trim()
        If text = "" OrElse text = "0/0" OrElse text.Equals("N/A", StringComparison.OrdinalIgnoreCase) Then Return 0
        Dim m = Regex.Match(text, "^(?<num>\d+(?:\.\d+)?)/(?<den>\d+(?:\.\d+)?)$", RegexOptions.CultureInvariant)
        If m.Success Then
            Dim num As Double
            Dim den As Double
            If Double.TryParse(m.Groups("num").Value, NumberStyles.Float, CultureInfo.InvariantCulture, num) AndAlso
               Double.TryParse(m.Groups("den").Value, NumberStyles.Float, CultureInfo.InvariantCulture, den) AndAlso den <> 0 Then
                Return num / den
            End If
        End If
        Dim result As Double
        If Double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, result) Then Return result
        Return 0
    End Function

    Private Shared Function 清理像素格式(value As String) As String
        Dim text = If(value, "").Trim()
        If text = "" OrElse text.Equals("unknown", StringComparison.OrdinalIgnoreCase) Then Return ""
        If Not Regex.IsMatch(text, "^[A-Za-z0-9_]+$", RegexOptions.CultureInvariant) Then Return ""
        Return text
    End Function

    Private Shared Function 清理帧率(value As String) As String
        Dim text = If(value, "").Trim()
        If text = "" OrElse text = "0/0" OrElse text = "N/A" Then Return ""
        If Regex.IsMatch(text, "^\d+/\d+$", RegexOptions.CultureInvariant) Then Return text
        If Regex.IsMatch(text, "^\d+(?:\.\d+)?$", RegexOptions.CultureInvariant) Then Return text
        Return ""
    End Function

    Private Shared Function 清理色彩值(value As String) As String
        Dim text = If(value, "").Trim().ToLowerInvariant()
        If text = "" OrElse text = "unknown" OrElse text = "unspecified" OrElse text = "reserved" Then Return ""
        If Not Regex.IsMatch(text, "^[a-z0-9_\-]+$", RegexOptions.CultureInvariant) Then Return ""
        Return text
    End Function

    Private Shared Function 构建Vmaf预处理滤镜(referenceInfo As 视频流信息, distortedInfo As 视频流信息, pixelFormat As String, 使用Cuda As Boolean) As (Distorted As String, Reference As String)
        Dim distortedWidth = distortedInfo.宽度
        Dim distortedHeight = distortedInfo.高度
        If distortedWidth <> referenceInfo.宽度 AndAlso distortedHeight <> referenceInfo.高度 Then
            distortedHeight = Math.Max(1, CInt(Math.Round(CDbl(distortedHeight) * referenceInfo.宽度 / distortedWidth, MidpointRounding.AwayFromZero)))
            distortedWidth = referenceInfo.宽度
        End If

        Dim width = Math.Max(referenceInfo.宽度, distortedWidth)
        Dim height = Math.Max(referenceInfo.高度, distortedHeight)
        ' 奇数尺寸或奇数补边偏移不能让 4:2:0 的色度对齐改写位置或画布。
        If 有奇数边(referenceInfo) OrElse distortedWidth Mod 2 <> 0 OrElse distortedHeight Mod 2 <> 0 OrElse
            Math.Abs(referenceInfo.宽度 - distortedWidth) Mod 4 <> 0 OrElse Math.Abs(referenceInfo.高度 - distortedHeight) Mod 4 <> 0 Then
            Dim depthMatch = Regex.Match(If(pixelFormat = "", referenceInfo.像素格式, pixelFormat), "(?:p|gray)(9|10|12|14|16)(?:le|be)$", RegexOptions.CultureInvariant)
            Dim depth As Integer
            Integer.TryParse(depthMatch.Groups(1).Value, depth)
            pixelFormat = If(使用Cuda OrElse depth > 12, "yuv444p16le", If(depth > 10, "yuv444p12le", If(depth > 8, "yuv444p10le", "yuv444p")))
        End If

        Dim distorted = 构建视频预处理滤镜(distortedInfo, distortedWidth, distortedHeight, pixelFormat) & 构建补边滤镜(distortedWidth, distortedHeight, width, height)
        Dim reference = 构建像素格式滤镜(pixelFormat) & 构建补边滤镜(referenceInfo.宽度, referenceInfo.高度, width, height)
        Return (distorted, reference)
    End Function

    Private Shared Function 构建补边滤镜(sourceWidth As Integer, sourceHeight As Integer, width As Integer, height As Integer) As String
        If sourceWidth = width AndAlso sourceHeight = height Then Return ""
        Return $",pad={width}:{height}:{(width - sourceWidth) \ 2}:{(height - sourceHeight) \ 2}:color=black"
    End Function

    Private Shared Function 构建视频预处理滤镜(sourceInfo As 视频流信息, targetWidth As Integer, targetHeight As Integer, pixelFormat As String) As String
        Dim hasScale = targetWidth > 0 AndAlso targetHeight > 0 AndAlso
                       (sourceInfo Is Nothing OrElse sourceInfo.宽度 <> targetWidth OrElse sourceInfo.高度 <> targetHeight)
        Return If(hasScale, $",scale={targetWidth}:{targetHeight}:flags=bicubic", "") & 构建像素格式滤镜(pixelFormat)
    End Function

    Private Shared Function 构建Hdr色彩标记(info As 视频流信息) As String
        If info Is Nothing OrElse String.IsNullOrWhiteSpace(info.色彩范围) OrElse
           String.IsNullOrWhiteSpace(info.色彩原色) OrElse String.IsNullOrWhiteSpace(info.色彩传递) OrElse
           String.IsNullOrWhiteSpace(info.色彩矩阵) Then
            Throw New InvalidOperationException("HDR VMAF 需要两路视频完整的色彩范围、原色、传递函数和矩阵信息；当前输入缺少标记，不能猜测。请检查源文件和 FFmpeg/libvmaf 的 HDR 支持。")
        End If
        Dim range = If(info.色彩范围 = "pc", "full", If(info.色彩范围 = "tv", "limited", info.色彩范围))
        Return $",setparams=range={range}:color_primaries={info.色彩原色}:color_trc={info.色彩传递}:colorspace={info.色彩矩阵}"
    End Function

    Private Shared Function 构建像素格式滤镜(pixelFormat As String) As String
        Dim text = 清理像素格式(pixelFormat)
        If text = "" Then Return ""
        Return $",format={text}"
    End Function

    Private Function 获取下拉框文本(combo As ModernComboBox, fallback As String) As String
        If combo Is Nothing Then Return fallback
        If Not String.IsNullOrWhiteSpace(combo.Text) Then Return combo.Text.Trim()
        If combo.SelectedItem IsNot Nothing Then Return combo.SelectedItem
        Return fallback
    End Function

    Private Shared Function 获取FFmpeg文件名() As String
        Return BridgeSettings.获取FFmpeg进程文件名()
    End Function

    Private Shared Function 解析可执行文件实际路径(fileName As String) As String
        Dim value = If(fileName, "").Trim().Trim(ChrW(34))
        If value = "" Then Return ""

        Try
            Dim hasDirectoryPart = value.IndexOf(Path.DirectorySeparatorChar) >= 0 OrElse
                                   value.IndexOf(Path.AltDirectorySeparatorChar) >= 0
            If Path.IsPathRooted(value) OrElse hasDirectoryPart Then
                Dim fullPath = Path.GetFullPath(value)
                If File.Exists(fullPath) Then Return fullPath
                If Path.GetExtension(fullPath) = "" AndAlso File.Exists(fullPath & ".exe") Then Return fullPath & ".exe"
                Return ""
            End If

            Return 查找可执行文件(If(Path.GetExtension(value) = "", value & ".exe", value))
        Catch
        End Try

        Return ""
    End Function

    Private Async Function 运行FFmpegAsync(arguments As String, token As CancellationToken, onLine As Action(Of String)) As Task(Of 进程运行结果)
        Dim tcs As New TaskCompletionSource(Of Integer)(TaskCreationOptions.RunContinuationsAsynchronously)
        Dim stdoutClosed As New TaskCompletionSource(Of Boolean)(TaskCreationOptions.RunContinuationsAsynchronously)
        Dim stderrClosed As New TaskCompletionSource(Of Boolean)(TaskCreationOptions.RunContinuationsAsynchronously)
        Dim output As New StringBuilder()
        Dim process As New Process()
        process.StartInfo.FileName = 获取FFmpeg文件名()
        process.StartInfo.WorkingDirectory = BridgeSettings.获取有效工作目录()
        process.StartInfo.Arguments = arguments
        process.StartInfo.UseShellExecute = False
        process.StartInfo.RedirectStandardOutput = True
        process.StartInfo.RedirectStandardError = True
        process.StartInfo.StandardOutputEncoding = Encoding.UTF8
        process.StartInfo.StandardErrorEncoding = Encoding.UTF8
        process.StartInfo.CreateNoWindow = True
        process.EnableRaisingEvents = True
        AddHandler process.OutputDataReceived, Sub(sender, e)
                                                   If e.Data Is Nothing Then
                                                       stdoutClosed.TrySetResult(True)
                                                       Return
                                                   End If
                                                   SyncLock output
                                                       output.AppendLine(e.Data)
                                                   End SyncLock
                                                   onLine?.Invoke(e.Data)
                                               End Sub
        AddHandler process.ErrorDataReceived, Sub(sender, e)
                                                  If e.Data Is Nothing Then
                                                      stderrClosed.TrySetResult(True)
                                                      Return
                                                  End If
                                                  SyncLock output
                                                      output.AppendLine(e.Data)
                                                  End SyncLock
                                                  onLine?.Invoke(e.Data)
                                              End Sub
        AddHandler process.Exited, Sub()
                                       Dim code = -1
                                       Try
                                           code = process.ExitCode
                                       Catch
                                       End Try
                                       tcs.TrySetResult(code)
                                   End Sub

        SyncLock 进程锁
            当前进程 = process
        End SyncLock

        Using registration = token.Register(Sub()
                                                Try
                                                    If Not process.HasExited Then process.Kill()
                                                Catch
                                                End Try
                                                tcs.TrySetCanceled(token)
                                            End Sub)
            Try
                process.Start()
                process.BeginOutputReadLine()
                process.BeginErrorReadLine()
                Dim exitCode = Await tcs.Task
                Await Task.WhenAll(stdoutClosed.Task, stderrClosed.Task)
                Return New 进程运行结果 With {.ExitCode = exitCode, .Output = output.ToString()}
            Finally
                SyncLock 进程锁
                    If Object.ReferenceEquals(当前进程, process) Then 当前进程 = Nothing
                End SyncLock
                Try
                    process.Dispose()
                Catch
                End Try
            End Try
        End Using
    End Function

    Private Function 解析指标结果(metric As 指标类型, tempPath As String, output As String, vmafPool As String, Optional frameStep As Integer = 1) As 指标结果数据
        Select Case metric
            Case 指标类型.PSNR
                Return 解析键值Stats(指标类型.PSNR, tempPath, output, "psnr_avg", "average:")
            Case 指标类型.SSIM
                Return 解析键值Stats(指标类型.SSIM, tempPath, output, "All", "All:")
            Case 指标类型.XPSNR
                Return 解析XpsnrStats(tempPath, output)
            Case 指标类型.VMAF
                Return 解析VMAFJson(tempPath, vmafPool, frameStep)
            Case Else
                Return New 指标结果数据 With {.错误信息 = "未知评测项目"}
        End Select
    End Function

    Private Function 解析键值Stats(metric As 指标类型, path As String, output As String, frameKey As String, summaryKey As String) As 指标结果数据
        Dim result As New 指标结果数据()
        If File.Exists(path) Then
            For Each line In File.ReadLines(path)
                Dim value = 提取键值(line, frameKey)
                If Double.IsNaN(value) Then Continue For
                result.每帧帧号.Add(获取Stats帧号(line, result.每帧数据.Count))
                添加规范化帧值(result.每帧数据, metric, value)
            Next
        End If

        result.汇总值 = 获取汇总值或帧平均值(提取摘要值(output, summaryKey), result.每帧数据, True, False)
        result.成功 = Not Double.IsNaN(result.汇总值)
        Return result
    End Function

    Private Function 解析XpsnrStats(path As String, output As String) As 指标结果数据
        Dim result As New 指标结果数据()
        If File.Exists(path) Then
            For Each line In File.ReadLines(path)
                Dim value = 提取Xpsnr帧值(line)
                If Double.IsNaN(value) Then Continue For
                result.每帧帧号.Add(获取Stats帧号(line, result.每帧数据.Count))
                添加规范化帧值(result.每帧数据, 指标类型.XPSNR, value)
            Next
        End If

        result.汇总值 = 获取汇总值或帧平均值(提取Xpsnr摘要值(output), result.每帧数据, True, True)
        result.成功 = Not Double.IsNaN(result.汇总值)
        Return result
    End Function

    Private Shared Function 获取Stats帧号(line As String, fallback As Integer) As Integer
        Dim match = Regex.Match(line, "\bn\s*:\s*(\d+)", RegexOptions.CultureInvariant)
        Dim number As Integer
        If match.Success AndAlso Integer.TryParse(match.Groups(1).Value, NumberStyles.Integer, CultureInfo.InvariantCulture, number) AndAlso number > 0 Then Return number - 1
        Return fallback
    End Function

    Private Function 解析VMAFJson(path As String, pool As String, Optional frameStep As Integer = 1) As 指标结果数据
        Dim result As New 指标结果数据()
        If Not File.Exists(path) Then
            result.错误信息 = "VMAF 日志文件不存在"
            Return result
        End If

        Using doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8))
            Dim root = doc.RootElement
            Dim frames As JsonElement
            If root.TryGetProperty("frames", frames) Then
                Dim sampleIndex = 0
                For Each frame In frames.EnumerateArray()
                    Dim metrics As JsonElement
                    If frame.TryGetProperty("metrics", metrics) Then
                        Dim value = 获取Json数字(metrics, "vmaf")
                        If Not Double.IsNaN(value) Then
                            Dim frameNumber = sampleIndex * Math.Max(1, frameStep)
                            Dim frameNum As JsonElement
                            Dim loggedFrameNumber As Integer
                            If frame.TryGetProperty("frameNum", frameNum) AndAlso frameNum.ValueKind = JsonValueKind.Number AndAlso frameNum.TryGetInt32(loggedFrameNumber) AndAlso loggedFrameNumber >= 0 Then frameNumber = loggedFrameNumber
                            result.每帧帧号.Add(frameNumber)
                            添加规范化帧值(result.每帧数据, 指标类型.VMAF, value)
                        End If
                    End If
                    sampleIndex += 1
                Next
            End If

            Dim pooled As JsonElement
            If root.TryGetProperty("pooled_metrics", pooled) Then
                Dim vmaf As JsonElement
                If pooled.TryGetProperty("vmaf", vmaf) Then
                    Dim poolKeys = If(String.IsNullOrWhiteSpace(pool),
                                      {"mean", "harmonic_mean", "min"},
                                      {pool.Trim(), "mean", "harmonic_mean", "min"})
                    For Each key In poolKeys.Distinct(StringComparer.OrdinalIgnoreCase)
                        Dim value = 获取Json数字(vmaf, key)
                        If Not Double.IsNaN(value) Then
                            result.汇总值 = value
                            Exit For
                        End If
                    Next
                End If
            End If
        End Using

        result.汇总值 = 获取汇总值或帧平均值(result.汇总值, result.每帧数据, False, False)
        result.成功 = Not Double.IsNaN(result.汇总值)
        Return result
    End Function

    Private Shared Function 获取汇总值或帧平均值(summary As Double, frameValues As List(Of Double), fallbackWhenInfinite As Boolean, allowPositiveInfinityFallback As Boolean) As Double
        If frameValues Is Nothing OrElse frameValues.Count = 0 Then Return summary
        If Not Double.IsNaN(summary) AndAlso (Not fallbackWhenInfinite OrElse Not Double.IsInfinity(summary)) Then Return summary

        Dim finite = frameValues.Where(Function(v) Not Double.IsNaN(v) AndAlso Not Double.IsInfinity(v)).ToList()
        If finite.Count > 0 Then Return finite.Average()
        If allowPositiveInfinityFallback AndAlso frameValues.Any(Function(v) Double.IsPositiveInfinity(v)) Then Return Double.PositiveInfinity
        Return summary
    End Function

    Private Shared Function 获取Json数字(element As JsonElement, propertyName As String) As Double
        Dim value As JsonElement
        If element.TryGetProperty(propertyName, value) AndAlso value.ValueKind = JsonValueKind.Number Then
            Dim number As Double
            If value.TryGetDouble(number) Then Return number
        End If
        Return Double.NaN
    End Function

    Private Shared Function 提取键值(line As String, key As String) As Double
        If String.IsNullOrWhiteSpace(line) Then Return Double.NaN
        Dim pattern = Regex.Escape(key) & "[:=](?<value>[+\-]?(?:Infinity|inf|nan|\d+(?:\.\d+)?))"
        Dim match = Regex.Match(line, pattern, RegexOptions.IgnoreCase Or RegexOptions.CultureInvariant)
        If Not match.Success Then Return Double.NaN
        Return 解析浮点(match.Groups("value").Value)
    End Function

    Private Shared Function 提取摘要值(text As String, key As String) As Double
        If String.IsNullOrWhiteSpace(text) Then Return Double.NaN
        Dim pattern = Regex.Escape(key) & "\s*(?<value>[+\-]?(?:Infinity|inf|nan|\d+(?:\.\d+)?))"
        Dim matches = Regex.Matches(text, pattern, RegexOptions.IgnoreCase Or RegexOptions.CultureInvariant)
        If matches.Count = 0 Then Return Double.NaN
        Return 解析浮点(matches(matches.Count - 1).Groups("value").Value)
    End Function

    Private Shared Function 提取Xpsnr帧值(line As String) As Double
        If String.IsNullOrWhiteSpace(line) Then Return Double.NaN
        Return 计算Xpsnr加权值(提取Xpsnr通道值(line))
    End Function

    Private Shared Function 提取Xpsnr摘要值(output As String) As Double
        If String.IsNullOrWhiteSpace(output) Then Return Double.NaN
        Dim lines = output.Split({vbCrLf, vbLf}, StringSplitOptions.RemoveEmptyEntries)
        For i = lines.Length - 1 To 0 Step -1
            Dim value = 计算Xpsnr加权值(提取Xpsnr通道值(lines(i)))
            If Not Double.IsNaN(value) Then Return value
        Next
        Return Double.NaN
    End Function

    Private Shared Function 提取Xpsnr通道值(line As String) As Dictionary(Of String, Double)
        Dim result As New Dictionary(Of String, Double)(StringComparer.OrdinalIgnoreCase)
        If String.IsNullOrWhiteSpace(line) Then Return result

        For Each match As Match In Regex.Matches(line, "XPSNR\s+(?<channel>[a-z0-9]+):\s*(?<value>[+\-]?(?:Infinity|inf|nan|\d+(?:\.\d+)?))", RegexOptions.IgnoreCase Or RegexOptions.CultureInvariant)
            Dim channel = match.Groups("channel").Value
            Dim value = 解析浮点(match.Groups("value").Value)
            If Not Double.IsNaN(value) Then result(channel) = value
        Next

        ' FFmpeg 的最终汇总行只有首个通道带有 "XPSNR" 前缀，例如：
        ' "XPSNR y: 43.5788  u: 47.0558  v: 46.2689"。必须在该行中继续解析无前缀通道。
        If result.Count < 3 AndAlso Regex.IsMatch(line, "\bXPSNR\b", RegexOptions.IgnoreCase Or RegexOptions.CultureInvariant) Then
            For Each match As Match In Regex.Matches(line, "(?<channel>[yuvrgb])\s*:\s*(?<value>[+\-]?(?:Infinity|inf|nan|\d+(?:\.\d+)?))", RegexOptions.IgnoreCase Or RegexOptions.CultureInvariant)
                Dim channel = match.Groups("channel").Value
                Dim value = 解析浮点(match.Groups("value").Value)
                If Not Double.IsNaN(value) Then result(channel) = value
            Next
        End If
        Return result
    End Function

    Private Shared Function 计算Xpsnr加权值(values As Dictionary(Of String, Double)) As Double
        If values Is Nothing OrElse values.Count = 0 Then Return Double.NaN
        Dim y As Double
        If values.TryGetValue("y", y) Then
            Dim u As Double
            Dim v As Double
            If values.TryGetValue("u", u) AndAlso values.TryGetValue("v", v) Then Return (4 * y + u + v) / 6
            Return y
        End If

        Dim finite = values.Values.Where(Function(v) Not Double.IsNaN(v) AndAlso Not Double.IsInfinity(v)).ToList()
        If finite.Count > 0 Then Return finite.Average()
        If values.Values.Any(Function(v) Double.IsPositiveInfinity(v)) Then Return Double.PositiveInfinity
        Return Double.NaN
    End Function

    Private Shared Function 解析浮点(value As String) As Double
        If String.IsNullOrWhiteSpace(value) Then Return Double.NaN
        If value.Equals("inf", StringComparison.OrdinalIgnoreCase) OrElse value.Equals("infinity", StringComparison.OrdinalIgnoreCase) Then Return Double.PositiveInfinity
        If value.Equals("nan", StringComparison.OrdinalIgnoreCase) Then Return Double.NaN
        Dim result As Double
        If Double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, result) Then Return result
        Return Double.NaN
    End Function

    Private Shared Sub 添加规范化帧值(values As List(Of Double), metric As 指标类型, value As Double)
        If values Is Nothing OrElse Double.IsNaN(value) Then Exit Sub
        values.Add(规范化FFMetrics帧值(metric, value))
    End Sub

    Private Shared Function 规范化FFMetrics帧值(metric As 指标类型, value As Double) As Double
        Dim minimum = 0.0
        Dim maximum = If(metric = 指标类型.SSIM, 1.0, 100.0)
        If Double.IsPositiveInfinity(value) Then Return maximum
        If Double.IsNegativeInfinity(value) Then Return minimum
        Return Math.Max(minimum, Math.Min(maximum, value))
    End Function

    Private Shared Function 提取错误信息(output As String) As String
        If String.IsNullOrWhiteSpace(output) Then Return "FFmpeg 执行失败"
        Dim lines = output.Split({vbCrLf, vbLf}, StringSplitOptions.RemoveEmptyEntries).
            Select(Function(x) x.Trim()).
            Where(Function(x) x <> "").
            ToList()
        If lines.Count = 0 Then Return "FFmpeg 执行失败"
        Return lines(Math.Max(0, lines.Count - 1))
    End Function

    Private Shared Function 格式化分数(value As Double, metric As 指标类型) As String
        If Double.IsPositiveInfinity(value) Then Return "∞"
        If Double.IsNaN(value) Then Return "失败"
        Select Case metric
            Case 指标类型.SSIM
                Return value.ToString("0.000000", CultureInfo.InvariantCulture)
            Case Else
                Return value.ToString("0.000", CultureInfo.InvariantCulture)
        End Select
    End Function

    Private Sub 设置运行状态(running As Boolean)
        MCB_模型选择.Enabled = Not running AndAlso Not 正在刷新Vmaf模型列表
        MB_刷新VMAF模型.Enabled = Not running AndAlso Not 正在刷新Vmaf模型列表
        MB_开始评测.Text = If(running, "取消评测", "开始评测")
        MB_开始评测.ForeColor = If(running, Color.IndianRed, BridgeTheme.获取当前主题前景色(Color.YellowGreen))
        MB_选择原视频.Enabled = Not running
        MB_移除选中文件.Enabled = Not running
        MB_移除全部文件.Enabled = Not running
        MB_清除选中记录.Enabled = Not running
        MB_清除全部记录.Enabled = Not running
        MB_导出记录.Enabled = Not running
        UltraDetailListView1.AllowDragReorder = Not running
    End Sub

    Private Sub 取消当前评测()
        Try
            取消令牌源?.Cancel()
            SyncLock 进程锁
                If 当前进程 IsNot Nothing AndAlso Not 当前进程.HasExited Then 当前进程.Kill()
            End SyncLock
        Catch
        End Try
    End Sub

    Private Sub 清理当前进程()
        SyncLock 进程锁
            Try
                If 当前进程 IsNot Nothing AndAlso Not 当前进程.HasExited Then 当前进程.Kill()
                当前进程?.Dispose()
            Catch
            Finally
                当前进程 = Nothing
            End Try
        End SyncLock
    End Sub

    Private Sub 标记未完成项为已取消(metrics As IEnumerable(Of 指标类型))
        Dim metricList = If(metrics, Enumerable.Empty(Of 指标类型)()).ToList()
        For Each item In UltraDetailListView1.Items
            Dim data = 获取项数据(item)
            If data.状态 = "处理中" Then
                data.状态 = "已取消"
                data.最近错误 = "已取消"
                For Each metric In metricList
                    Dim result As 指标结果数据 = Nothing
                    If Not data.指标结果.TryGetValue(metric, result) OrElse result Is Nothing OrElse (Not result.成功 AndAlso String.IsNullOrWhiteSpace(result.错误信息)) OrElse String.Equals(result.错误信息, "已取消", StringComparison.Ordinal) Then
                        设置指标文本(item, metric, "已取消")
                    End If
                Next
            ElseIf data.状态 = "等待" Then
                data.状态 = If(data.指标结果.Values.Any(Function(x) x.成功), "完成", "未评测")
                For Each metric In metricList
                    恢复指标文本(item, metric)
                Next
            End If
        Next
    End Sub

    Private Sub 设置指标文本(item As UltraDetailListView.ListItem, metric As 指标类型, text As String)
        If item Is Nothing Then Exit Sub
        Dim index = 获取指标列(metric)
        If item.SubItems.Count > index Then
            item.SubItems(index).Text = text
            item.SubItems(index).ForeColor = Color.Empty
        End If
    End Sub

    Private Sub 恢复指标文本(item As UltraDetailListView.ListItem, metric As 指标类型)
        Dim data = 获取项数据(item)
        Dim result As 指标结果数据 = Nothing
        data.指标结果.TryGetValue(metric, result)
        设置指标文本(item, metric, 获取指标文本(metric, result, "未评测"))
    End Sub

    Private Shared Function 获取指标文本(metric As 指标类型, result As 指标结果数据, fallback As String, Optional 用于日志 As Boolean = False) As String
        If result Is Nothing Then Return fallback
        If result.成功 Then Return 格式化分数(result.汇总值, metric)
        If metric = 指标类型.VMAF Then
            If String.Equals(result.错误信息, Vmaf非Hdr源错误, StringComparison.Ordinal) Then Return "非HDR"
            If Not 用于日志 AndAlso String.Equals(result.错误信息, Vmaf奇数边错误, StringComparison.Ordinal) Then Return "ERROR"
        End If
        Return fallback
    End Function

    Private Shared Function 格式化指标记录(metric As 指标类型, result As 指标结果数据, Optional fallback As String = "未评测") As String
        If result IsNot Nothing AndAlso Not result.成功 AndAlso Not String.IsNullOrWhiteSpace(result.错误信息) Then
            Return $"{获取指标文本(metric, result, "失败", 用于日志:=True)}，{result.错误信息}"
        End If
        Return 获取指标文本(metric, result, fallback, 用于日志:=True)
    End Function

    Private Sub 刷新全部评分颜色()
        For Each metric In 全部指标
            刷新评分颜色(metric, False)
        Next
        刷新列表项显示()
    End Sub

    Private Sub 刷新评分颜色(metric As 指标类型, Optional refreshList As Boolean = True)
        Dim index = 获取指标列(metric)
        Dim scoredItems As New List(Of (Item As UltraDetailListView.ListItem, Value As Double))

        For Each item In UltraDetailListView1.Items
            If item.SubItems.Count <= index Then Continue For
            item.SubItems(index).ForeColor = Color.Empty

            Dim data = 获取项数据(item)
            Dim result As 指标结果数据 = Nothing
            If Not data.指标结果.TryGetValue(metric, result) OrElse Not result.成功 Then Continue For

            Dim value As Double
            SyncLock result.数据锁
                value = result.汇总值
            End SyncLock
            If Double.IsNaN(value) Then Continue For
            scoredItems.Add((item, value))
        Next

        If scoredItems.Count = 1 Then
            scoredItems(0).Item.SubItems(index).ForeColor = BridgeTheme.获取当前主题前景色(Color.YellowGreen)
        ElseIf scoredItems.Count > 1 Then
            Dim minValue = scoredItems.Min(Function(x) x.Value)
            Dim maxValue = scoredItems.Max(Function(x) x.Value)

            For Each entry In scoredItems
                Dim color As Color
                If entry.Value.Equals(maxValue) Then
                    color = BridgeTheme.获取当前主题前景色(Color.YellowGreen)
                ElseIf entry.Value.Equals(minValue) Then
                    color = Color.IndianRed
                Else
                    color = 获取评分渐变颜色(entry.Value, minValue, maxValue)
                End If
                entry.Item.SubItems(index).ForeColor = color
            Next
        End If

        If refreshList Then 刷新列表项显示()
    End Sub

    Private Shared Function 获取评分渐变颜色(value As Double, minValue As Double, maxValue As Double) As Color
        If Double.IsInfinity(value) Then Return BridgeTheme.获取当前主题前景色(Color.YellowGreen)
        If Double.IsInfinity(minValue) OrElse Double.IsInfinity(maxValue) OrElse maxValue <= minValue Then Return Color.Silver
        Dim ratio = Math.Max(0.0, Math.Min(1.0, (value - minValue) / (maxValue - minValue)))
        Dim best = BridgeTheme.获取当前主题前景色(Color.YellowGreen)
        Dim r = CInt(205 + (best.R - 205) * ratio)
        Dim g = CInt(92 + (best.G - 92) * ratio)
        Dim b = CInt(92 + (best.B - 92) * ratio)
        Return Color.FromArgb(r, g, b)
    End Function

    Private Shared Function 获取指标列(metric As 指标类型) As Integer
        Select Case metric
            Case 指标类型.PSNR
                Return PSNR列
            Case 指标类型.SSIM
                Return SSIM列
            Case 指标类型.VMAF
                Return VMAF列
            Case 指标类型.XPSNR
                Return XPSNR列
            Case Else
                Return PSNR列
        End Select
    End Function

    Private Function 获取指标复选框(metric As 指标类型) As ModernCheckBox
        Select Case metric
            Case 指标类型.PSNR
                Return MCB_PSNR
            Case 指标类型.SSIM
                Return MCB_SSIM
            Case 指标类型.VMAF
                Return MCB_VMAF
            Case 指标类型.XPSNR
                Return MCB_XPSNR
            Case Else
                Return Nothing
        End Select
    End Function

    Private Shared Function 获取指标名称(metric As 指标类型) As String
        Return metric.ToString()
    End Function

    Private Sub 刷新列表项显示()
        Try
            UltraDetailListView1.RefreshItems()
        Catch
            UltraDetailListView1.Invalidate()
        End Try
    End Sub

    Private Sub 刷新列表布局和图表()
        刷新全部评分颜色()
        调整列宽()
        刷新图表()
    End Sub

    Private Sub MB_导出记录_Click(sender As Object, e As EventArgs) Handles MB_导出记录.Click
        If 正在评测 Then
            ExFloatingTip(MB_导出记录, "评测结束后才能导出记录", 1800)
            Exit Sub
        End If
        Dim report = 生成当前列表导出记录()
        If String.IsNullOrWhiteSpace(report) Then report = 最后评测记录
        If String.IsNullOrWhiteSpace(report) Then
            ExFloatingTip(MB_导出记录, "当前文件列表没有可导出的记录", 1800)
            Exit Sub
        End If

        Using d As New SaveFileDialog With {
            .Filter = "文本文档|*.txt|所有文件|*.*",
            .FileName = $"quality_report_{DateTime.Now:yyyyMMdd_HHmmss}.txt"
        }
            If d.ShowDialog(Me) <> DialogResult.OK Then Exit Sub
            File.WriteAllText(d.FileName, report, New UTF8Encoding(False))
            最后评测记录 = report
            保存页面状态()
            ExFloatingTip(MB_导出记录, "已导出记录", 1200)
        End Using
    End Sub

    Private Function 生成当前列表导出记录() As String
        If UltraDetailListView1 Is Nothing OrElse UltraDetailListView1.Items.Count = 0 Then Return ""
        Dim sb As New StringBuilder()
        sb.AppendLine("3FUI 质量评测记录")
        sb.AppendLine($"导出时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}")
        sb.AppendLine($"原视频：{MTB_原视频文件路径.Text.Trim()}")
        sb.AppendLine("当前文件列表：")
        For Each item In UltraDetailListView1.Items
            Dim data = 获取项数据(item)
            sb.AppendLine($"文件：{data.文件路径}")
            sb.AppendLine($"状态：{data.状态}")
            For Each metric In 全部指标
                Dim result As 指标结果数据 = Nothing
                data.指标结果.TryGetValue(metric, result)
                sb.AppendLine($"  {获取指标名称(metric)}：{格式化指标记录(metric, result)}")
                If result IsNot Nothing AndAlso metric = 指标类型.VMAF Then
                    If result.实际模型 <> "" Then sb.AppendLine($"  实际模型：{result.实际模型}")
                    If result.模型说明 <> "" Then sb.AppendLine($"  模型说明：{result.模型说明}")
                End If
            Next
            sb.AppendLine()
        Next
        Return sb.ToString()
    End Function

    Private Sub MB_清除选中记录_Click(sender As Object, e As EventArgs) Handles MB_清除选中记录.Click
        For Each item In UltraDetailListView1.SelectedItems
            清除记录(item)
        Next
        刷新列表布局和图表()
    End Sub

    Private Sub MB_清除全部记录_Click(sender As Object, e As EventArgs) Handles MB_清除全部记录.Click
        For Each item In UltraDetailListView1.Items
            清除记录(item)
        Next
        刷新列表布局和图表()
    End Sub

    Private Sub 清除记录(item As UltraDetailListView.ListItem)
        Dim data = 获取项数据(item)
        data.状态 = "未评测"
        data.最近错误 = ""
        data.指标结果.Clear()
        For Each metric In 全部指标
            设置指标文本(item, metric, "未评测")
        Next
    End Sub

    Private Sub MB_移除选中文件_Click(sender As Object, e As EventArgs) Handles MB_移除选中文件.Click
        移除选中项()
    End Sub

    Private Sub MB_移除全部文件_Click(sender As Object, e As EventArgs) Handles MB_移除全部文件.Click
        If UltraDetailListView1.Items.Count = 0 Then Exit Sub
        UltraDetailListView1.Items.Clear()
        刷新列表布局和图表()
    End Sub

    Private Sub 移除选中项()
        Dim selected = UltraDetailListView1.SelectedItems
        If selected.Count = 0 Then Exit Sub
        UltraDetailListView1.BeginUpdate()
        Try
            For Each item In selected.ToArray()
                UltraDetailListView1.Items.Remove(item)
            Next
        Finally
            UltraDetailListView1.EndUpdate()
        End Try
        刷新列表布局和图表()
    End Sub

    Private Sub UltraDetailListView1_KeyDown(sender As Object, e As KeyEventArgs) Handles UltraDetailListView1.KeyDown
        If e.KeyCode = Keys.Delete AndAlso Not 正在评测 Then
            移除选中项()
            e.Handled = True
        End If
    End Sub

    Private Sub UltraDetailListView1_ItemDoubleClick(sender As Object, e As UltraDetailListView.ListItemEventArgs) Handles UltraDetailListView1.ItemDoubleClick
        复制鼠标位置分数(e)
    End Sub

    Private Sub 复制鼠标位置分数(e As UltraDetailListView.ListItemEventArgs)
        Dim item = If(e?.Item, UltraDetailListView1.SelectedItem)
        If item Is Nothing Then Exit Sub

        Dim metric As 指标类型
        If Not 尝试获取指标列类型(e.ColumnIndex, metric) Then Exit Sub

        Dim result As 指标结果数据 = Nothing
        If Not 获取项数据(item).指标结果.TryGetValue(metric, result) OrElse result Is Nothing OrElse Not result.成功 Then
            ExFloatingTip(UltraDetailListView1, "此位置没有可复制的分数", 1200)
            Exit Sub
        End If

        Dim scoreText = 格式化分数(result.汇总值, metric)
        If String.IsNullOrWhiteSpace(scoreText) Then
            ExFloatingTip(UltraDetailListView1, "此位置没有可复制的分数", 1200)
            Exit Sub
        End If

        Try
            Clipboard.SetText(scoreText)
            ExFloatingTip(UltraDetailListView1, $"已复制{获取指标名称(metric)}分数：{scoreText}", 1200)
        Catch ex As Exception
            ExFloatingTip(UltraDetailListView1, "复制失败：" & PluginErrorMessages.FromException(ex, "copy score"), 1800)
        End Try
    End Sub

    Private Shared Function 尝试获取指标列类型(columnIndex As Integer, ByRef metric As 指标类型) As Boolean
        Select Case columnIndex
            Case PSNR列
                metric = 指标类型.PSNR
            Case SSIM列
                metric = 指标类型.SSIM
            Case VMAF列
                metric = 指标类型.VMAF
            Case XPSNR列
                metric = 指标类型.XPSNR
            Case Else
                Return False
        End Select
        Return True
    End Function

    Private Sub UltraDetailListView1_ItemOrderChanged(sender As Object, e As EventArgs) Handles UltraDetailListView1.ItemOrderChanged
        调整列宽()
        刷新图表()
    End Sub

    Private Sub UltraDetailListView1_SelectedIndexChanged(sender As Object, e As EventArgs) Handles UltraDetailListView1.SelectedIndexChanged
        刷新图表()
    End Sub

    Private Sub UltraDetailListView1_SizeChanged(sender As Object, e As EventArgs) Handles UltraDetailListView1.SizeChanged
        调整列宽()
    End Sub

    Private Sub Panel6_SizeChanged(sender As Object, e As EventArgs) Handles Panel6.SizeChanged
        调整底部按钮布局()
    End Sub

    Private Sub 调整底部按钮布局()
        If Panel6 Is Nothing Then Exit Sub

        Dim buttons As Control() = {
            MB_开始评测,
            MB_清除选中记录,
            MB_清除全部记录,
            MB_移除选中文件,
            MB_移除全部文件,
            MB_导出记录,
            MB_图表窗口
        }
        Dim gaps As Control() = {
            JustEmptyControl6,
            JustEmptyControl3,
            JustEmptyControl4,
            JustEmptyControl7,
            JustEmptyControl8,
            JustEmptyControl9
        }
        If buttons.Any(Function(button) button Is Nothing) Then Exit Sub

        Panel6.SuspendLayout()
        Try
            Dim layoutOrder As Control() = {
                MB_开始评测,
                JustEmptyControl6,
                MB_清除选中记录,
                JustEmptyControl3,
                MB_清除全部记录,
                JustEmptyControl4,
                MB_移除选中文件,
                JustEmptyControl7,
                MB_移除全部文件,
                JustEmptyControl8,
                MB_导出记录,
                JustEmptyControl9,
                MB_图表窗口
            }
            For i = 0 To layoutOrder.Length - 1
                If layoutOrder(i) IsNot Nothing Then Panel6.Controls.SetChildIndex(layoutOrder(i), layoutOrder.Length - 1 - i)
            Next

            For Each button In buttons
                button.Dock = DockStyle.Left
            Next
            For Each gap In gaps
                If gap Is Nothing Then Continue For
                gap.Dock = DockStyle.Left
                gap.Width = CInt(10 * 获取Dpi比例())
            Next

            Dim gapWidth = gaps.Where(Function(gap) gap IsNot Nothing AndAlso gap.Visible).Sum(Function(gap) gap.Width)
            Dim available = Math.Max(0, Panel6.ClientSize.Width - Panel6.Padding.Left - Panel6.Padding.Right - gapWidth)
            Dim baseWidth = If(buttons.Length = 0, 0, available \ buttons.Length)
            Dim remainder = If(buttons.Length = 0, 0, available Mod buttons.Length)

            For i = 0 To buttons.Length - 1
                buttons(i).Width = baseWidth + If(i < remainder, 1, 0)
            Next
        Finally
            Panel6.ResumeLayout()
        End Try
    End Sub

    Private Sub 调整列宽()
        If UltraDetailListView1.Columns.Count < 5 OrElse UltraDetailListView1.ClientSize.Width <= 0 Then Exit Sub
        Dim scale = 获取Dpi比例()
        Dim available = UltraDetailListView1.ClientSize.Width - UltraDetailListView1.Padding.Left - UltraDetailListView1.Padding.Right - CInt(30 * scale)
        If available <= 280 Then Exit Sub

        Dim scoreMin = CInt(80 * scale)
        Dim scoreMax = CInt(150 * scale)
        Dim scoreWidths = 全部指标.ToDictionary(
            Function(metric) metric,
            Function(metric) 限制宽度(测量列宽(获取指标列(metric)), scoreMin, scoreMax))
        Dim fileWidth = Math.Max(CInt(180 * scale), available - scoreWidths.Values.Sum())

        UltraDetailListView1.Columns(文件列).Width = fileWidth
        For Each metric In 全部指标
            UltraDetailListView1.Columns(获取指标列(metric)).Width = scoreWidths(metric)
        Next
    End Sub

    Private Function 测量列宽(columnIndex As Integer) As Integer
        Dim maxWidth = TextRenderer.MeasureText(UltraDetailListView1.Columns(columnIndex).Text, UltraDetailListView1.Font).Width + CInt(36 * 获取Dpi比例())
        For Each item In UltraDetailListView1.Items
            If item.SubItems.Count <= columnIndex Then Continue For
            Dim width = TextRenderer.MeasureText(item.SubItems(columnIndex).Text, UltraDetailListView1.Font).Width + CInt(36 * 获取Dpi比例())
            If width > maxWidth Then maxWidth = width
        Next
        Return maxWidth
    End Function

    Private Shared Function 限制宽度(value As Integer, min As Integer, max As Integer) As Integer
        Return Math.Max(min, Math.Min(max, value))
    End Function

    Private Function 获取Dpi比例() As Single
        Return CSng(DeviceDpi) / 96.0F * BridgeSettings.获取宿主界面缩放()
    End Function

    Private Sub MB_图表窗口_Click(sender As Object, e As EventArgs) Handles MB_图表窗口.Click
        显示图表窗口()
    End Sub

    Private Sub 显示图表窗口()
        VmafxQualityChartForm.显示(Me, AddressOf 获取图表序列, AddressOf 获取图表分数文本)
    End Sub

    Private Sub 刷新图表()
        VmafxQualityChartForm.刷新当前图表()
    End Sub

    Private Function 获取图表序列(metricName As String) As Dictionary(Of String, VmafxQualityChartForm.图表序列数据)
        Dim result As New Dictionary(Of String, VmafxQualityChartForm.图表序列数据)(StringComparer.CurrentCultureIgnoreCase)
        For Each entry In 获取图表条目(解析图表指标(metricName))
            If entry.序列.每帧数据.Count = 0 Then Continue For
            result(entry.文件名) = entry.序列
        Next
        Return result
    End Function

    Private Function 获取图表分数文本(metricName As String) As Dictionary(Of String, String)
        Dim metric = 解析图表指标(metricName)
        Dim result As New Dictionary(Of String, String)(StringComparer.CurrentCultureIgnoreCase)
        For Each entry In 获取图表条目(metric)
            If Not entry.成功 Then Continue For
            result(entry.文件名) = 格式化分数(entry.汇总值, metric)
        Next
        Return result
    End Function

    Private Function 获取图表条目(metric As 指标类型) As List(Of 图表条目)
        Dim result As New List(Of 图表条目)
        Dim nameCounts As New Dictionary(Of String, Integer)(StringComparer.CurrentCultureIgnoreCase)
        For Each item In UltraDetailListView1.Items
            Dim data = 获取项数据(item)
            Dim metricResult As 指标结果数据 = Nothing
            If Not data.指标结果.TryGetValue(metric, metricResult) Then Continue For
            Dim entry As New 图表条目 With {.文件名 = 获取唯一图表文件名(data.文件路径, nameCounts)}
            SyncLock metricResult.数据锁
                entry.序列.每帧数据 = New List(Of Double)(metricResult.每帧数据)
                entry.序列.每帧帧号 = If(metricResult.每帧帧号.Count = metricResult.每帧数据.Count,
                                      New List(Of Integer)(metricResult.每帧帧号),
                                      Enumerable.Range(0, metricResult.每帧数据.Count).Select(Function(i) i * metricResult.帧间隔).ToList())
                entry.序列.评测帧率 = metricResult.评测帧率
                entry.序列.评测起始秒数 = metricResult.评测起始秒数
                entry.成功 = metricResult.成功
                entry.汇总值 = metricResult.汇总值
            End SyncLock
            result.Add(entry)
        Next
        Return result
    End Function

    Private Shared Function 获取唯一图表文件名(filePath As String, nameCounts As Dictionary(Of String, Integer)) As String
        Dim name = Path.GetFileName(filePath)
        If String.IsNullOrWhiteSpace(name) Then name = If(filePath, "")
        If String.IsNullOrWhiteSpace(name) Then name = "未命名文件"

        Dim count As Integer
        nameCounts.TryGetValue(name, count)
        count += 1
        nameCounts(name) = count
        If count = 1 Then Return name
        Return $"{name} #{count}"
    End Function

    Private Shared Function 解析图表指标(metricName As String) As 指标类型
        Dim name = If(metricName, "").Trim()
        For Each metric In 全部指标
            If String.Equals(name, 获取指标名称(metric), StringComparison.OrdinalIgnoreCase) Then Return metric
        Next
        Return 指标类型.PSNR
    End Function

    Private Shared Function 引用参数(value As String) As String
        Return $"""{If(value, "").Replace("""", "\""")}"""
    End Function

    Private Shared Function 引用过滤器参数(value As String) As String
        Return "'" & 转义过滤器值(value) & "'"
    End Function

    Private Shared Function 转义过滤器值(value As String) As String
        Return If(value, "").Replace("\", "\\").Replace(":", "\:").Replace("'", "\'")
    End Function

    Private Sub VmafxQualityForm_FormClosing(sender As Object, e As FormClosingEventArgs) Handles Me.FormClosing
        If 页面状态保存计时器 IsNot Nothing Then
            保存待处理页面状态()
            页面状态保存计时器.Dispose()
            页面状态保存计时器 = Nothing
        End If
        取消当前评测()
        VmafxQualityChartForm.关闭当前图表()
    End Sub

End Class





