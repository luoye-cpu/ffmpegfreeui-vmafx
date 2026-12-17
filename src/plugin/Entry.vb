Imports System.Diagnostics

''' <summary>
''' FFmpegFreeUI 插件入口。宿主按 "程序集名.Entry" 定位类型，并注入 SetHost_* 回调。
''' 本插件不注册自定义页面，只向 3FUI 原生质量评测提供 VMAFx 评分后端。
''' </summary>
Public Class Entry
    Private Shared 宿主注册Vmaf请求 As Action(Of Func(Of String, String))

    Public Shared Sub SetHost_RunVmafScore(action As Object)
        宿主注册Vmaf请求 = TryCast(action, Action(Of Func(Of String, String)))
    End Sub

    Public Shared Function HandleHostRequest(requestJson As String) As String
        Return VmafxHostApi.Handle(requestJson)
    End Function

    Public Shared Sub Entry()
        Try
            ' 仅保留后端接口。宿主原生“集成工具 → 质量评测”负责所有 UI。
            If 宿主注册Vmaf请求 Is Nothing Then
                Debug.WriteLine("VmafxBridge: host VMAF callback was not provided")
            Else
                宿主注册Vmaf请求(AddressOf VmafxHostApi.Handle)
            End If
        Catch ex As Exception
            ' 插件初始化异常不能抛回宿主加载循环，否则会弹模态框挡住启动。
            Debug.WriteLine("VmafxBridge Entry failed: " & ex.ToString())
        End Try
    End Sub
End Class
