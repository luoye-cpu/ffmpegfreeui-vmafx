Imports System.Diagnostics
Imports System.Globalization

''' <summary>后端选择、选卡参数和结果提示共用的策略；不读取用户设置或启动进程。</summary>
Public NotInheritable Class ScorerBackendPolicy
    Private Sub New()
    End Sub

    Public Shared Function NormalizeSelection(value As String) As String
        If String.Equals(If(value, "").Trim(), "核显低负载（Intel 硬解 + CPU 计算）", StringComparison.OrdinalIgnoreCase) Then
            Return ScorerRun.BackendIntelLowLoad
        End If
        Select Case If(value, "").Trim().ToLowerInvariant()
            Case ScorerRun.BackendCuda, "1"
                Return ScorerRun.BackendCuda
            Case ScorerRun.BackendHip, "2"
                Return ScorerRun.BackendHip
            Case ScorerRun.BackendSycl, "3"
                Return ScorerRun.BackendSycl
            Case ScorerRun.BackendIntelLowLoad, "intel-lowload", "intel_low_load", "intel-hwaccel", "intel_hwaccel", "cpu-qsv", "cpu-hwaccel", "cpu_hwaccel", "qsv", "4",
                 "核显低负载（intel 硬解 + cpu 计算）"
                Return ScorerRun.BackendIntelLowLoad
            Case Else
                Return ScorerRun.BackendCpu
        End Select
    End Function

    Public Shared Function SelectionBackend(index As Integer) As String
        Return NormalizeSelection(index.ToString(CultureInfo.InvariantCulture))
    End Function

    Public Shared Function SelectionIndex(backend As String) As Integer
        Select Case NormalizeSelection(backend)
            Case ScorerRun.BackendCuda : Return 1
            Case ScorerRun.BackendHip : Return 2
            Case ScorerRun.BackendSycl : Return 3
            Case ScorerRun.BackendIntelLowLoad : Return 4
            Case Else : Return 0
        End Select
    End Function

    Public Shared Function UsesCpuScoring(backend As String) As Boolean
        Dim kind = NormalizeSelection(backend)
        Return kind = ScorerRun.BackendCpu OrElse kind = ScorerRun.BackendIntelLowLoad
    End Function

    Public Shared Function BuildAccelerationArguments(backend As String, deviceIndex As Integer, imageMode As Boolean,
                                                      legacyDeviceSelection As Boolean) As List(Of String)
        Dim kind = NormalizeSelection(backend)
        Dim args As New List(Of String)
        If kind = ScorerRun.BackendCpu Then Return args
        If UsesCpuScoring(kind) Then
            args.Add("--gpu-off")
            If kind = ScorerRun.BackendIntelLowLoad AndAlso Not imageMode Then args.AddRange({"--hwaccel", "auto"})
            Return args
        End If
        If deviceIndex < 0 Then Throw New ArgumentOutOfRangeException(NameOf(deviceIndex), "请先检测并选择可用显卡")
        If Not legacyDeviceSelection Then
            args.AddRange({"--device", deviceIndex.ToString(CultureInfo.InvariantCulture)})
        End If
        If kind = ScorerRun.BackendCuda AndAlso Not imageMode AndAlso Not legacyDeviceSelection Then
            args.AddRange({"--decode", "cuda", "--cuda-device", deviceIndex.ToString(CultureInfo.InvariantCulture)})
        End If
        Return args
    End Function

    Public Shared Sub ConfigureDeviceEnvironment(psi As ProcessStartInfo, backend As String, deviceIndex As Integer,
                                                 legacyDeviceSelection As Boolean)
        Dim kind = NormalizeSelection(backend)
        If kind = ScorerRun.BackendSycl Then
            ' 枚举和评分必须看到同一份 Level Zero 设备列表。--device 是唯一索引来源；
            ' 旧评分器只支持经 gpu-info 验证的默认设备，也不再二次重映射。
            psi.Environment.Remove("ONEAPI_DEVICE_SELECTOR")
            psi.Environment.Remove("SYCL_DEVICE_FILTER")
            psi.Environment("SYCL_DEVICE_ALLOWLIST") = "BackendName:level_zero"
        ElseIf kind = ScorerRun.BackendCuda Then
            psi.Environment.Remove("CUDA_VISIBLE_DEVICES")
            If legacyDeviceSelection AndAlso deviceIndex >= 0 Then
                psi.Environment("CUDA_VISIBLE_DEVICES") = deviceIndex.ToString(CultureInfo.InvariantCulture)
            End If
        End If
    End Sub

    Public Shared Function IsScoringFallback(selectedBackend As String, actualBackend As String) As Boolean
        If String.IsNullOrWhiteSpace(actualBackend) Then Return False
        Dim expected = If(UsesCpuScoring(selectedBackend), ScorerRun.BackendCpu, NormalizeSelection(selectedBackend))
        Return Not String.Equals(expected, actualBackend.Trim(), StringComparison.OrdinalIgnoreCase)
    End Function

    Public Shared Function DecodeDisplayName(decode As String) As String
        Select Case If(decode, "").Trim().ToLowerInvariant()
            Case "qsv" : Return "Intel QSV 硬件解码"
            Case "d3d11va" : Return "D3D11VA 硬件解码"
            Case "pipe" : Return "软件解码（pipe）"
            Case "cuda" : Return "NVIDIA CUDA 硬件解码"
            Case "" : Return "未报告（请更新评分器）"
            Case Else : Return decode
        End Select
    End Function

    Public Shared Function ResultHint(selectedBackend As String, actualBackend As String, actualDecode As String,
                                      zeroCopyAvailable As Boolean) As String
        Dim actualName As String
        Select Case If(actualBackend, "").Trim().ToLowerInvariant()
            Case ScorerRun.BackendCpu : actualName = "CPU"
            Case ScorerRun.BackendCuda : actualName = "NVIDIA CUDA"
            Case ScorerRun.BackendHip : actualName = "AMD HIP"
            Case ScorerRun.BackendSycl : actualName = "Intel SYCL"
            Case "" : actualName = "未报告（请更新评分器）"
            Case Else : actualName = actualBackend
        End Select
        Dim text = "已选：" & ScorerRun.BackendDisplayName(NormalizeSelection(selectedBackend)) &
                   " · 实际评分：" & actualName & " · 实际解码：" & DecodeDisplayName(actualDecode)
        If NormalizeSelection(selectedBackend) = ScorerRun.BackendIntelLowLoad AndAlso
           String.Equals(actualDecode, "pipe", StringComparison.OrdinalIgnoreCase) Then
            text &= "（硬解不可用或不适用，已回退软件解码）"
        ElseIf NormalizeSelection(selectedBackend) = ScorerRun.BackendCuda AndAlso Not zeroCopyAvailable Then
            text &= "（CUDA 零拷贝不可用，已使用兼容路径）"
        ElseIf IsScoringFallback(selectedBackend, actualBackend) Then
            text &= "（评分后端已回退）"
        End If
        Return text
    End Function
End Class
