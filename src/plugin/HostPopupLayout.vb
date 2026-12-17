Imports System.Reflection
Imports System.Windows.Forms

''' <summary>
''' Adapts the 3FUI 6.6.10 popup-window layout behavior without referencing
''' host Friend types at compile time. Falls back cleanly outside the host.
''' </summary>
Friend Module HostPopupLayout
    Private Const 主窗体类型名 As String = "FormMain_v6"
    Private Const 窗体样式成员名 As String = "ThisIsYourWindow1"
    Private ReadOnly 已绑定窗体 As New HashSet(Of Form)()
    Private Const 实例成员 As BindingFlags = BindingFlags.Instance Or BindingFlags.Public Or BindingFlags.NonPublic

    Friend Function 尝试附加宿主窗体样式(window As Form, contentPanel As Control) As Boolean
        If window Is Nothing OrElse contentPanel Is Nothing OrElse window.IsDisposed OrElse
           Not window.TopLevel OrElse contentPanel.Parent IsNot window OrElse 已绑定窗体.Contains(window) Then Return False

        Dim windowStyle = 查找宿主窗体样式()
        If windowStyle Is Nothing OrElse 获取附加窗体数量(windowStyle) <= 0 Then Return False

        Dim attach = windowStyle.GetType().GetMethods(实例成员).
            FirstOrDefault(Function(method)
                               If method.Name <> "Attach" Then Return False
                               Dim parameters = method.GetParameters()
                               Return parameters.Length = 1 AndAlso parameters(0).ParameterType.IsAssignableFrom(GetType(Form))
                           End Function)
        If attach Is Nothing Then Return False

        attach.Invoke(windowStyle, {window})
        已绑定窗体.Add(window)

        Dim originalPadding = contentPanel.Padding
        contentPanel.Dock = DockStyle.None
        contentPanel.Anchor = AnchorStyles.Top Or AnchorStyles.Left

        Dim syncContentArea As EventHandler =
            Sub(sender, e)
                If window.Disposing OrElse window.IsDisposed OrElse contentPanel.IsDisposed Then Return

                Dim roundedBottomInset = 获取圆角底部预留(windowStyle, window)
                contentPanel.Bounds = window.DisplayRectangle
                contentPanel.Padding = New Padding(
                    originalPadding.Left,
                    originalPadding.Top,
                    originalPadding.Right,
                    Math.Max(0, originalPadding.Bottom - roundedBottomInset))
            End Sub
        AddHandler window.Resize, syncContentArea
        AddHandler window.PaddingChanged, syncContentArea

        Dim cleanup As EventHandler = Nothing
        cleanup =
            Sub(sender, e)
                RemoveHandler window.Resize, syncContentArea
                RemoveHandler window.PaddingChanged, syncContentArea
                RemoveHandler window.Disposed, cleanup
                已绑定窗体.Remove(window)
            End Sub
        AddHandler window.Disposed, cleanup

        syncContentArea(window, EventArgs.Empty)
        Return True
    End Function

    Private Function 查找宿主窗体样式() As Object
        For Each hostWindow As Form In Application.OpenForms
            Dim hostType = hostWindow.GetType()
            If Not String.Equals(hostType.Name, 主窗体类型名, StringComparison.Ordinal) Then Continue For

            Try
                Dim styleField = hostType.GetField(窗体样式成员名, 实例成员)
                If styleField IsNot Nothing Then Return styleField.GetValue(hostWindow)

                Dim styleProperty = hostType.GetProperty(窗体样式成员名, 实例成员)
                If styleProperty IsNot Nothing Then Return styleProperty.GetValue(hostWindow)
            Catch ex As Exception
                ScorerLog.Write("DEBUG", "读取宿主弹窗样式失败", ex, "HostPopupLayout")
            End Try
        Next

        Return Nothing
    End Function

    Private Function 获取附加窗体数量(windowStyle As Object) As Integer
        Try
            Dim attachedForms = windowStyle.GetType().GetProperty("AttachedForms", 实例成员)?.GetValue(windowStyle)
            Dim count = attachedForms?.GetType().GetProperty("Count", 实例成员)?.GetValue(attachedForms)
            Return If(count Is Nothing, 0, Convert.ToInt32(count, Globalization.CultureInfo.InvariantCulture))
        Catch ex As Exception
            ScorerLog.Write("DEBUG", "读取宿主已附加窗体数量失败", ex, "HostPopupLayout")
            Return 0
        End Try
    End Function

    Private Function 获取圆角底部预留(windowStyle As Object, window As Form) As Integer
        Try
            Dim insetMethod = windowStyle.GetType().GetMethods(实例成员).
                FirstOrDefault(Function(method)
                                   If method.Name <> "GetRoundedBottomExtraInset" Then Return False
                                   Dim parameters = method.GetParameters()
                                   Return parameters.Length = 1 AndAlso parameters(0).ParameterType.IsAssignableFrom(GetType(Form))
                               End Function)
            If insetMethod Is Nothing Then Return 0
            Return Convert.ToInt32(insetMethod.Invoke(windowStyle, {window}), Globalization.CultureInfo.InvariantCulture)
        Catch ex As Exception
            ScorerLog.Write("DEBUG", "读取宿主圆角底部留白失败", ex, "HostPopupLayout")
            Return 0
        End Try
    End Function
End Module
