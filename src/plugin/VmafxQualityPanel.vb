Imports System.Drawing
Imports System.Windows.Forms

''' <summary>
''' 插件标签页容器：承载完整复制的 3FUI 质量评测窗体。
''' 顶部“加速后端 / 显卡”行位于复制页内部，和原页面共用同一套布局与逻辑。
''' </summary>
Public Class VmafxQualityPanel
    Inherits UserControl

    Private ReadOnly _qualityForm As VmafxQualityForm
    Private _shown As Boolean

    Public Sub New()
        SuspendLayout()
        Dock = DockStyle.Fill
        BackColor = Color.Transparent
        ' Resolve the host theme at load time; the host assembly may not yet
        ' be visible while the plugin control is being constructed.
        ForeColor = Color.Silver
        Margin = New Padding(0)
        Padding = New Padding(0)
        AutoScaleMode = AutoScaleMode.None

        _qualityForm = New VmafxQualityForm With {
            .TopLevel = False,
            .FormBorderStyle = FormBorderStyle.None,
            .ShowInTaskbar = False,
            .StartPosition = FormStartPosition.Manual,
            .Dock = DockStyle.Fill,
            .Margin = New Padding(0)
        }
        Controls.Add(_qualityForm)
        ResumeLayout(False)
    End Sub

    Protected Overrides Sub OnLoad(e As EventArgs)
        MyBase.OnLoad(e)
        If _shown Then Return
        Try
            _qualityForm.Location = Point.Empty
            _qualityForm.Dock = DockStyle.Fill
            _qualityForm.Show()
            ' Apply once more after the child form has loaded so the host theme
            ' can also update controls created during VmafxQualityForm_Load.
            BridgeTheme.应用当前主题到窗体(_qualityForm)
            _qualityForm.同步嵌入背景色()
            ForeColor = BridgeTheme.获取当前主题前景色(Color.Silver)
            Invalidate()
            _shown = True
        Catch ex As Exception
            ScorerLog.Write("ERROR", "显示质量评测嵌入窗体失败", ex, "VmafxQualityPanel")
        End Try
    End Sub

    Protected Overrides Sub Dispose(disposing As Boolean)
        If disposing AndAlso _qualityForm IsNot Nothing AndAlso Not _qualityForm.IsDisposed Then
            Try
                _qualityForm.Close()
            Catch
            End Try
            Try
                _qualityForm.Dispose()
            Catch
            End Try
        End If
        MyBase.Dispose(disposing)
    End Sub
End Class
