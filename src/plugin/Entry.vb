Imports System.Diagnostics
Imports System.Windows.Forms

''' <summary>
''' FFmpegFreeUI 插件入口。宿主按 "程序集名.Entry" 定位类型，并注入 SetHost_* 回调。
''' 本插件只注册一个自定义 WinForms 标签页，不改宿主任何内部表单。
''' </summary>
Public Class Entry
    Private Shared 注入面板 As Action(Of String, Control)

    Public Shared Sub SetHost_AddCustomWinformPanel(action As Object)
        注入面板 = TryCast(action, Action(Of String, Control))
    End Sub

    Public Shared Sub Entry()
        Try
            If 注入面板 Is Nothing Then Return
            注入面板("VMAFx 评测", New VmafxNativeHostPanel())
        Catch ex As Exception
            ' 插件初始化异常不能抛回宿主加载循环，否则会弹模态框挡住启动。
            Debug.WriteLine("VmafxBridge Entry failed: " & ex.ToString())
        End Try
    End Sub
End Class
