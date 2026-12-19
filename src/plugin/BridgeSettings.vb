Imports System.Drawing
Imports System.IO
Imports System.Reflection
Imports System.Text.Json
Imports System.Windows.Forms

''' <summary>
''' 插件内的最小设置宿主：沿用 3FUI 质量评测页的调用方式，
''' 页面状态写入插件自己的数据目录，不写宿主配置。
''' </summary>
Public Module BridgeSettings
    Private ReadOnly 状态锁 As New Object()
    Private _实例对象 As 页面设置

    Public ReadOnly Property 实例对象 As 页面设置
        Get
            If _实例对象 IsNot Nothing Then Return _实例对象
            SyncLock 状态锁
                If _实例对象 Is Nothing Then _实例对象 = 载入设置()
            End SyncLock
            Return _实例对象
        End Get
    End Property

    Public Function 获取FFmpeg进程文件名() As String
        Return ScorerRun.FfmpegPath
    End Function

    Public Function 获取FFprobe进程文件名() As String
        Return ScorerRun.FfprobePath
    End Function

    Public Function 获取宿主界面缩放() As Single
        ' UIScale was added after the legacy LakeUI version; reflection keeps 6.6.10 hosts working.
        Try
            Dim optionsType = GetType(LakeUI.ModernComboBox).Assembly.GetType("LakeUI.GlobalOptions", False)
            Dim scaleProperty = optionsType?.GetProperty("UIScale", BindingFlags.Public Or BindingFlags.Static)
            If scaleProperty IsNot Nothing Then
                Dim value = Convert.ToSingle(scaleProperty.GetValue(Nothing), System.Globalization.CultureInfo.InvariantCulture)
                If Single.IsFinite(value) AndAlso value > 0 Then Return value
            End If
        Catch ex As Exception
            ScorerLog.Write("DEBUG", "读取宿主全局界面倍率失败，使用 1.0", ex)
        End Try
        Return 1.0F
    End Function

    Public Function 获取有效工作目录() As String
        Try
            Dim ffmpeg = ScorerRun.FfmpegPath
            If Not String.IsNullOrWhiteSpace(ffmpeg) Then
                Dim folder = Path.GetDirectoryName(ffmpeg)
                If Not String.IsNullOrWhiteSpace(folder) AndAlso Directory.Exists(folder) Then Return folder
            End If
        Catch
        End Try
        Return AppContext.BaseDirectory
    End Function

    Public Sub 后台保存设置()
        Try
            Dim text = JsonSerializer.Serialize(实例对象, BridgeJson.Options)
            Dim statePath = 设置文件路径()
            Directory.CreateDirectory(Path.GetDirectoryName(statePath))
            File.WriteAllText(statePath, text, System.Text.Encoding.UTF8)
        Catch ex As Exception
            ScorerLog.Write("WARN", "后台保存设置失败", ex)
        End Try
    End Sub

    Private Function 载入设置() As 页面设置
        Try
            Dim statePath = 设置文件路径()
            If File.Exists(statePath) Then
                Dim text = File.ReadAllText(statePath, System.Text.Encoding.UTF8)
                Dim value = JsonSerializer.Deserialize(Of 页面设置)(text, BridgeJson.Options)
                If value IsNot Nothing Then Return value
            End If
        Catch ex As Exception
            ScorerLog.Write("WARN", "载入设置失败，将使用默认设置", ex)
        End Try
        Return New 页面设置()
    End Function

    Private Function 设置文件路径() As String
        Return Path.Combine(BridgePaths.DataDirectory, "quality-ui.json")
    End Function
End Module

''' <summary>
''' 统一管理插件设置、日志和内嵌运行时目录。
''' 在插件 DLL 旁创建 VmafxBridge-Portable 目录即可启用便携模式。
''' </summary>
Public Module BridgePaths
    Private ReadOnly 路径锁 As New Object()
    Private _dataDirectory As String
    Private _portableMode As Boolean
    Private _initialized As Boolean

    Public ReadOnly Property IsPortableMode As Boolean
        Get
            EnsureInitialized()
            Return _portableMode
        End Get
    End Property

    Public ReadOnly Property DataDirectory As String
        Get
            EnsureInitialized()
            Return _dataDirectory
        End Get
    End Property

    Private Sub EnsureInitialized()
        SyncLock 路径锁
            If _initialized Then Return

            Dim assemblyDirectory = AppContext.BaseDirectory
            Try
                Dim location = GetType(BridgePaths).Assembly.Location
                Dim directory = Path.GetDirectoryName(location)
                If Not String.IsNullOrWhiteSpace(directory) Then assemblyDirectory = directory
            Catch ex As Exception
                ' Dynamic/in-memory hosting may not expose an assembly path.
            End Try

            Dim portableDirectory = Path.Combine(assemblyDirectory, "VmafxBridge-Portable")
            If Directory.Exists(portableDirectory) Then
                _portableMode = True
                _dataDirectory = portableDirectory
            Else
                _portableMode = False
                _dataDirectory = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VmafxBridge")
            End If
            _initialized = True
        End SyncLock
    End Sub
End Module

Public Class 页面设置
    Public Property 质量评测页面状态 As String = ""
End Class

Public Module BridgeJson
    Public ReadOnly Options As New JsonSerializerOptions With {
        .WriteIndented = False,
        .Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    }
End Module

''' <summary>
''' 主题桥：插件运行时直接调用 FFmpegFreeUI 宿主的 界面主题_v6，
''' 保证复制过来的质量评测页和 3FUI 使用同一套深/浅色规则。
''' 脱离宿主（测试宿主）时退化为 3FUI 深色常量。
''' </summary>
Public Module BridgeTheme
    Public Event 主题已更改 As EventHandler

    Private ReadOnly 锁 As New Object()
    Private _hostType As Type
    Private _hostChecked As Boolean
    Private _subscribed As Boolean
    Private _hostHandler As [Delegate]
    Private _hostHandlerTarget As Object

    Private Function 获取宿主主题类型() As Type
        If _hostChecked Then Return _hostType
        SyncLock 锁
            If _hostChecked Then Return _hostType
            For Each asm In AppDomain.CurrentDomain.GetAssemblies()
                Try
                    Dim t = asm.GetType("FFmpegFreeUI.界面主题_v6", False)
                    If t Is Nothing Then t = asm.GetType("界面主题_v6", False)
                    If t IsNot Nothing Then
                        _hostType = t
                        Exit For
                    End If
                Catch ex As Exception
                    ScorerLog.Write("DEBUG", "扫描宿主主题程序集跳过", ex)
                End Try
            Next
            _hostChecked = True
        End SyncLock
        Return _hostType
    End Function

    Public ReadOnly Property 当前为浅色模式 As Boolean
        Get
            Dim host = 获取宿主主题类型()
            If host IsNot Nothing Then
                Try
                    Dim prop = host.GetProperty("当前为浅色模式", BindingFlags.Public Or BindingFlags.Static)
                    If prop IsNot Nothing Then Return CBool(prop.GetValue(Nothing))
                Catch ex As Exception
                    ScorerLog.Write("WARN", "读取宿主当前为浅色模式失败", ex)
                End Try
            End If
            Return False
        End Get
    End Property

    Public Function 获取当前主题前景色(color As Color) As Color
        Dim host = 获取宿主主题类型()
        If host IsNot Nothing Then
            Try
                Dim method = host.GetMethod("获取当前主题前景色", BindingFlags.Public Or BindingFlags.Static)
                If method IsNot Nothing Then
                    Return DirectCast(method.Invoke(Nothing, {color}), Color)
                End If
            Catch
            End Try
        End If
        Return color
    End Function

    Public Sub 应用当前主题到窗体(form As Form)
        If form Is Nothing OrElse form.IsDisposed Then Exit Sub
        Dim host = 获取宿主主题类型()
        If host IsNot Nothing Then
            Try
                Dim method = host.GetMethod("应用当前主题到窗体", BindingFlags.Public Or BindingFlags.Static)
                If method IsNot Nothing Then
                    method.Invoke(Nothing, {form})
                    确保订阅宿主主题(host)
                    Return
                End If
            Catch ex As Exception
                    ScorerLog.Write("WARN", "调用宿主应用当前主题到窗体失败", ex)
            End Try
        End If
        form.BackColor = Color.FromArgb(24, 24, 24)
        form.ForeColor = Color.Silver
    End Sub

    Private Sub 宿主主题更改回调(sender As Object, e As EventArgs)
        RaiseEvent 主题已更改(sender, e)
    End Sub

    Private Sub 宿主主题更改回调无参()
        RaiseEvent 主题已更改(Nothing, EventArgs.Empty)
    End Sub

    Private Sub 确保订阅宿主主题(host As Type)
        If _subscribed OrElse host Is Nothing Then Exit Sub
        Try
            Dim ev = host.GetEvent("主题已更改", BindingFlags.Public Or BindingFlags.Static)
            If ev Is Nothing Then Exit Sub
            Dim handlerType = ev.EventHandlerType
            Dim invoke = handlerType?.GetMethod("Invoke")
            If invoke Is Nothing Then Exit Sub
            Dim callbackMethod As MethodInfo
            Select Case invoke.GetParameters().Length
                Case 0
                    callbackMethod = GetType(BridgeTheme).GetMethod(NameOf(宿主主题更改回调无参), BindingFlags.NonPublic Or BindingFlags.Static)
                Case 2
                    callbackMethod = GetType(BridgeTheme).GetMethod(NameOf(宿主主题更改回调), BindingFlags.NonPublic Or BindingFlags.Static)
                Case Else
                    ScorerLog.Write("WARN", $"订阅宿主主题已更改事件失败：不支持的委托签名 {handlerType.FullName}", Nothing)
                    Exit Sub
            End Select
            If callbackMethod Is Nothing Then Exit Sub
            ' 宿主的 VB 事件委托类型（界面主题_v6+主题已更改EventHandler）
            ' 与 System.EventHandler 不是同一类型，必须创建匹配委托类型的实例。
            _hostHandler = [Delegate].CreateDelegate(handlerType, callbackMethod)
            Dim target As Object = Nothing
            If Not ev.AddMethod.IsStatic Then
                Dim prop = host.GetProperty("实例对象", BindingFlags.Public Or BindingFlags.Static)
                If prop IsNot Nothing Then target = prop.GetValue(Nothing)
            End If
            ev.AddEventHandler(target, _hostHandler)
            _hostHandlerTarget = target
            _subscribed = True
        Catch ex As Exception
            ScorerLog.Write("WARN", "订阅宿主主题已更改事件失败", ex)
        End Try
    End Sub
End Module
