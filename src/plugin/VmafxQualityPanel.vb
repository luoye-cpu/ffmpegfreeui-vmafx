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
        BackColor = Color.FromArgb(24, 24, 24)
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
        _shown = True
        Try
            Dim scale = DeviceDpi / 96.0R
            _qualityForm.Dock = DockStyle.None
            _qualityForm.Location = Point.Empty
            _qualityForm.Size = New Size(CInt(817 * scale), CInt(661 * scale))
            _qualityForm.Show()
        Catch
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
