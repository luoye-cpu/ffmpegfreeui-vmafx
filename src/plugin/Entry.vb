Imports System.Windows.Forms

''' <summary>
''' FFmpegFreeUI 插件入口。宿主按 "程序集名.Entry" 定位类型，并注入 SetHost_* 回调。
''' 注册一个自定义 WinForms 标签页：页面完全复用 3FUI 原生质量评测页（VmafxQualityForm），
''' 仅在页面顶部加入本插件的“加速后端 / 显卡”选择，评分走插件自带 VMAFx 后端。
''' </summary>
Public Class Entry
    Private Shared 注入面板 As Action(Of String, Control)
    Private Shared 宿主注册Vmaf请求 As Action(Of Func(Of String, String))

    Public Shared Sub SetHost_AddCustomWinformPanel(action As Object)
        注入面板 = TryCast(action, Action(Of String, Control))
    End Sub

    Public Shared Sub SetHost_RunVmafScore(action As Object)
        宿主注册Vmaf请求 = TryCast(action, Action(Of Func(Of String, String)))
    End Sub

    Public Shared Function HandleHostRequest(requestJson As String) As String
        Return VmafxHostApi.Handle(requestJson)
    End Function

    Public Shared Sub Entry()
        Try
            If 注入面板 IsNot Nothing Then
                注入面板("VMAFx 评测", New VmafxQualityPanel())
            End If
            ' 宿主若提供 VMAF 评分回调（扩展宿主），同时注册纯数据评分后端；官方宿主不会注入，保持兼容。
            宿主注册Vmaf请求?.Invoke(AddressOf VmafxHostApi.Handle)
        Catch ex As Exception
            ' 插件初始化异常不能抛回宿主加载循环，否则会弹模态框挡住启动。
            ScorerLog.Write("WARN", "VmafxBridge Entry 初始化异常", ex, "Entry")
        End Try
    End Sub
End Class
