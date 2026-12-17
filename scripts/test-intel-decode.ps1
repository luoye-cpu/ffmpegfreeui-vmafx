#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Scorer,
    [Parameter(Mandatory)][string]$Ffmpeg,
    [Parameter(Mandatory)][string]$Ffprobe,
    [Parameter(Mandatory)][string]$Reference,
    [Parameter(Mandatory)][string]$Distorted,
    [Parameter(Mandatory)][string]$Model,
    [string]$ProxyProject = (Join-Path (Split-Path -Parent $PSScriptRoot) 'src\tests\VmafxScore.DecodeTests\VmafxScore.DecodeTests.csproj'),
    [string]$WorkDir = (Join-Path (Split-Path -Parent $PSScriptRoot) 'src\tests\VmafxScore.DecodeTests\.run'),
    [double]$Tolerance = 0.01,
    [int]$RunTimeoutSeconds = 180,
    [int]$HangTimeoutSeconds = 90,
    [int]$InjectedHangMilliseconds = 12000
)

$ErrorActionPreference = 'Stop'

function Assert-FileExists {
    param([string]$Path, [string]$Label)
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { throw "$Label not found: $Path" }
}

function Invoke-CapturedProcess {
    param(
        [Parameter(Mandatory)][string]$FilePath,
        [Parameter(Mandatory)][string[]]$ArgumentList,
        [int]$TimeoutSeconds = 60,
        [hashtable]$Environment = @{}
    )

    $start = [System.Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $FilePath
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($arg in $ArgumentList) { [void]$start.ArgumentList.Add($arg) }
    foreach ($key in $Environment.Keys) {
        if ($null -eq $Environment[$key]) { $start.Environment.Remove([string]$key) }
        else { $start.Environment[[string]$key] = [string]$Environment[$key] }
    }

    $process = [System.Diagnostics.Process]::new()
    $process.StartInfo = $start
    try {
        if (-not $process.Start()) { throw "failed to start $FilePath" }
        $stdoutTask = $process.StandardOutput.ReadToEndAsync()
        $stderrTask = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit($TimeoutSeconds * 1000)) {
            try { $process.Kill($true) } catch { }
            [void]$process.WaitForExit(10000)
            throw "process timed out after $TimeoutSeconds seconds: $FilePath $($ArgumentList -join ' ')"
        }
        $stdout = $stdoutTask.GetAwaiter().GetResult()
        $stderr = $stderrTask.GetAwaiter().GetResult()
        return [pscustomobject]@{ ExitCode = $process.ExitCode; Stdout = $stdout; Stderr = $stderr }
    }
    finally {
        $process.Dispose()
    }
}

function Get-VideoInfo {
    param([string]$Path)
    $probe = Invoke-CapturedProcess -FilePath $Ffprobe -ArgumentList @(
        '-v', 'error', '-select_streams', 'v:0', '-count_frames',
        '-show_entries', 'stream=width,height,pix_fmt,nb_read_frames', '-of', 'json', $Path
    )
    if ($probe.ExitCode -ne 0) { throw "ffprobe failed for '$Path': $($probe.Stderr)" }
    $data = $probe.Stdout | ConvertFrom-Json
    if (-not $data.streams -or $data.streams.Count -lt 1) { throw "ffprobe found no video stream: $Path" }
    return $data.streams[0]
}

function Get-ResultEvent {
    param([string]$Stdout, [string]$RunName)
    $events = foreach ($line in ($Stdout -split "`r?`n")) {
        if ([string]::IsNullOrWhiteSpace($line)) { continue }
        try { $line | ConvertFrom-Json -ErrorAction Stop } catch { continue }
    }
    $result = @($events | Where-Object { $_.event -eq 'result' } | Select-Object -Last 1)
    if ($result.Count -ne 1) { throw "$RunName produced no single result event. stdout:`n$Stdout" }
    return $result[0]
}

function Compare-ScoringResults {
    param(
        [Parameter(Mandatory)]$Baseline,
        [Parameter(Mandatory)]$Candidate,
        [string]$Label
    )
    if ($Candidate.frames.Count -ne $Baseline.frames.Count) {
        throw "$Label frame count differs: $($Candidate.frames.Count) vs baseline $($Baseline.frames.Count)"
    }
    for ($i = 0; $i -lt $Baseline.frames.Count; $i++) {
        $expectedFrame = $Baseline.frames[$i]
        $actualFrame = $Candidate.frames[$i]
        if ([int]$actualFrame.frameNum -ne [int]$expectedFrame.frameNum) {
            throw "$Label frame index differs at offset ${i}: $($actualFrame.frameNum) vs $($expectedFrame.frameNum)"
        }
        $expectedScore = [double]$expectedFrame.metrics.vmaf
        $actualScore = [double]$actualFrame.metrics.vmaf
        if ([math]::Abs($actualScore - $expectedScore) -gt $Tolerance) {
            throw "$Label frame $($expectedFrame.frameNum) VMAF differs by $([math]::Abs($actualScore - $expectedScore)) (tolerance $Tolerance)"
        }
    }
    foreach ($metric in @('min', 'max', 'mean', 'harmonic_mean')) {
        $expectedScore = [double]$Baseline.pooled_metrics.vmaf.$metric
        $actualScore = [double]$Candidate.pooled_metrics.vmaf.$metric
        if ([math]::Abs($actualScore - $expectedScore) -gt $Tolerance) {
            throw "$Label pooled $metric differs by $([math]::Abs($actualScore - $expectedScore)) (tolerance $Tolerance)"
        }
    }
}

function Read-ProxyTrace {
    param([string]$Path)
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { return @() }
    $entries = foreach ($line in Get-Content -LiteralPath $Path) {
        if ([string]::IsNullOrWhiteSpace($line)) { continue }
        $line | ConvertFrom-Json
    }
    return @($entries)
}

function Invoke-Score {
    param(
        [string]$Name,
        [string]$Hwaccel,
        [string]$JsonPath,
        [string]$TracePath,
        [string]$Fault = '',
        [int]$FrameBytes,
        [int]$TimeoutSeconds
    )
    Remove-Item -LiteralPath $JsonPath, $TracePath -Force -ErrorAction SilentlyContinue
    $environment = @{
        VMAFX_PROXY_REAL_FFMPEG = $Ffmpeg
        VMAFX_PROXY_TRACE = $TracePath
        VMAFX_PROXY_FAULT = $Fault
        VMAFX_PROXY_FRAME_BYTES = [string]$FrameBytes
        VMAFX_PROXY_HANG_MS = [string]$InjectedHangMilliseconds
        VMAFX_PROXY_COMPLETE_FRAMES = '3'
        VMAFX_PROXY_STDERR_BYTES = [string](4 * 1024 * 1024)
    }
    $args = @(
        'score', '--ref', $Reference, '--dist', $Distorted, '--model', $Model,
        '--ffmpeg', $script:ProxyExe, '--ffprobe', $Ffprobe, '--json', $JsonPath,
        '--subsample', '2', '--hwaccel', $Hwaccel
    )
    $run = Invoke-CapturedProcess -FilePath $Scorer -ArgumentList $args `
        -TimeoutSeconds $TimeoutSeconds -Environment $environment
    if ($run.ExitCode -ne 0) {
        $hasResult = $run.Stdout -match '(?m)^\s*\{"event"\s*:\s*"result"'
        if ($hasResult -or (Test-Path -LiteralPath $JsonPath)) {
            throw "$Name exited $($run.ExitCode) but left result output behind. stderr:`n$($run.Stderr)`nstdout:`n$($run.Stdout)"
        }
        return [pscustomobject]@{ Succeeded = $false; Run = $run; Json = $null; Event = $null; Trace = (Read-ProxyTrace $TracePath) }
    }
    if (-not (Test-Path -LiteralPath $JsonPath -PathType Leaf)) {
        throw "$Name exited successfully without writing result JSON. stderr:`n$($run.Stderr)`nstdout:`n$($run.Stdout)"
    }
    $json = Get-Content -LiteralPath $JsonPath -Raw | ConvertFrom-Json
    $event = Get-ResultEvent -Stdout $run.Stdout -RunName $Name
    if ($json.decode -ne $event.decode) { throw "$Name result event decode '$($event.decode)' differs from JSON decode '$($json.decode)'" }
    if ([int]$event.frames -ne $json.frames.Count) { throw "$Name result event frame count differs from JSON" }
    return [pscustomobject]@{ Succeeded = $true; Run = $run; Json = $json; Event = $event; Trace = (Read-ProxyTrace $TracePath) }
}

function Assert-FallbackTrace {
    param([object[]]$Trace, [string]$Label, [string]$ReferencePath, [string]$DistortedPath, [string]$Fault, [int]$FrameBytes)
    $starts = @($Trace | Where-Object { $_.event -eq 'start' })
    $hardware = @($starts | Where-Object { $_.hardware })
    if ($hardware.Count -eq 0) { throw "$Label did not exercise a hardware decode candidate" }
    if (@($hardware | Where-Object { -not $_.fault }).Count -gt 0) {
        throw "$Label proxy injected a fault outside a hardware path"
    }
    $unique = [System.Collections.Generic.List[string]]::new()
    foreach ($entry in $starts) {
        if (-not $unique.Contains([string]$entry.candidate)) { $unique.Add([string]$entry.candidate) }
    }
    $qsvIndex = $unique.IndexOf('qsv')
    $d3dIndex = $unique.IndexOf('d3d11va')
    $pipeIndex = $unique.IndexOf('pipe')
    if ($qsvIndex -lt 0 -or $d3dIndex -lt 0 -or $pipeIndex -lt 0 -or
        $qsvIndex -ge $d3dIndex -or $d3dIndex -ge $pipeIndex) {
        throw "$Label did not try qsv -> d3d11va -> software pipe in order; saw: $($unique -join ', ')"
    }
    $pipeStarts = @($starts | Where-Object { $_.candidate -eq 'pipe' })
    if ($pipeStarts.Count -lt 2) {
        throw "$Label software retry did not launch both reference and distorted FFmpeg pipes"
    }
    if (@($Trace | Where-Object { $_.event -eq 'exit' -and $_.hardware -and $_.exitCode -eq 0 }).Count -gt 0) {
        throw "$Label reports a successful exit from an injected hardware failure"
    }
    if (@($Trace | Where-Object { $_.event -eq 'exit' -and $_.candidate -eq 'pipe' -and $_.exitCode -ne 0 }).Count -gt 0) {
        throw "$Label software FFmpeg forwarding did not exit successfully"
    }
    foreach ($candidate in @('qsv', 'd3d11va')) {
        $candidateStarts = @($hardware | Where-Object { $_.candidate -eq $candidate })
        $inputs = @($candidateStarts | ForEach-Object { [string]$_.input } | Select-Object -Unique)
        $hasReference = @($inputs | Where-Object { [string]::Equals($_, $ReferencePath, [StringComparison]::OrdinalIgnoreCase) }).Count -gt 0
        $hasDistorted = @($inputs | Where-Object { [string]::Equals($_, $DistortedPath, [StringComparison]::OrdinalIgnoreCase) }).Count -gt 0
        if (-not $hasReference -or -not $hasDistorted) {
            throw "$Label $candidate did not exercise both reference and distorted inputs"
        }
        if ($Fault -eq 'paired-truncate') {
            $expectedBytes = [long]$FrameBytes * 3
            if (@($candidateStarts | Where-Object { [long]$_.injectedBytes -ne $expectedBytes }).Count -gt 0) {
                throw "$Label $candidate did not truncate both paths at the same $expectedBytes byte boundary"
            }
            $candidateExits = @($Trace | Where-Object { $_.event -eq 'exit' -and $_.candidate -eq $candidate })
            if (@($candidateExits | Where-Object { $_.exitCode -eq 0 }).Count -gt 0) {
                throw "$Label $candidate accepted the equal-length truncated streams"
            }
        }
    }
}

foreach ($path in @($Scorer, $Ffmpeg, $Ffprobe, $Reference, $Distorted, $Model, $ProxyProject)) {
    Assert-FileExists -Path $path -Label 'input'
}
if ($Tolerance -lt 0) { throw '-Tolerance must be non-negative' }

# Resolve all paths up front so child processes do not depend on their working directory.
$Scorer = (Resolve-Path -LiteralPath $Scorer).Path
$Ffmpeg = (Resolve-Path -LiteralPath $Ffmpeg).Path
$Ffprobe = (Resolve-Path -LiteralPath $Ffprobe).Path
$Reference = (Resolve-Path -LiteralPath $Reference).Path
$Distorted = (Resolve-Path -LiteralPath $Distorted).Path
$Model = (Resolve-Path -LiteralPath $Model).Path
$ProxyProject = (Resolve-Path -LiteralPath $ProxyProject).Path
$allowedTestDirectory = [System.IO.Path]::GetFullPath((Join-Path (Split-Path -Parent $PSScriptRoot) 'src\tests\VmafxScore.DecodeTests'))
$relativeProxyProject = [System.IO.Path]::GetRelativePath($allowedTestDirectory, $ProxyProject)
if ([System.IO.Path]::IsPathRooted($relativeProxyProject) -or $relativeProxyProject -eq '..' -or
    $relativeProxyProject.StartsWith("..$([System.IO.Path]::DirectorySeparatorChar)", [StringComparison]::OrdinalIgnoreCase)) {
    throw "-ProxyProject must remain inside the assigned test directory: $allowedTestDirectory"
}
$testDirectory = $allowedTestDirectory
$WorkDir = [System.IO.Path]::GetFullPath($WorkDir)
$relativeWorkDir = [System.IO.Path]::GetRelativePath($testDirectory, $WorkDir)
if ([System.IO.Path]::IsPathRooted($relativeWorkDir) -or $relativeWorkDir -eq '..' -or
    $relativeWorkDir.StartsWith("..$([System.IO.Path]::DirectorySeparatorChar)", [StringComparison]::OrdinalIgnoreCase)) {
    throw "-WorkDir must remain inside the fake FFmpeg test directory: $testDirectory"
}
New-Item -ItemType Directory -Path $WorkDir -Force | Out-Null

# VMAFx and FFmpeg's MinGW runtime DLLs are used by the real scorer/FFmpeg.
$mingwBin = 'C:\msys64\mingw64\bin'
if (Test-Path -LiteralPath $mingwBin) { $env:PATH = "$mingwBin;$env:PATH" }

$proxyOutput = Join-Path $WorkDir 'proxy'
$intermediateOutput = Join-Path $WorkDir 'obj'
$packageCache = Join-Path $WorkDir 'packages'
New-Item -ItemType Directory -Path $proxyOutput -Force | Out-Null
$dotnet = Get-Command dotnet -ErrorAction Stop
$build = Invoke-CapturedProcess -FilePath $dotnet.Source -ArgumentList @(
    'build', $ProxyProject, '--configuration', 'Release', '--runtime', 'win-x64',
    '--self-contained', 'false', '--output', $proxyOutput,
    "-p:BaseIntermediateOutputPath=$intermediateOutput$([System.IO.Path]::DirectorySeparatorChar)", "-p:RestorePackagesPath=$packageCache"
) -TimeoutSeconds 180
if ($build.ExitCode -ne 0) { throw "fake FFmpeg build failed:`n$($build.Stdout)`n$($build.Stderr)" }
$script:ProxyExe = Join-Path $proxyOutput 'VmafxScore.DecodeTests.exe'
Assert-FileExists -Path $script:ProxyExe -Label 'fake FFmpeg apphost'

$refInfo = Get-VideoInfo -Path $Reference
$distInfo = Get-VideoInfo -Path $Distorted
if ([int]$refInfo.width -ne [int]$distInfo.width -or [int]$refInfo.height -ne [int]$distInfo.height) {
    throw 'the deterministic proxy cases require matching input dimensions'
}
$modelJson = Get-Content -LiteralPath $Model -Raw | ConvertFrom-Json
$isHdrModel = $null -ne $modelJson.conversion_target
$isHighBitDepth = [string]$refInfo.pix_fmt -match '(10|12|14|16)' -or $isHdrModel
$bytesPerSample = if ($isHighBitDepth) { 2 } else { 1 }
$width = [int]$refInfo.width
$height = [int]$refInfo.height
$lumaSamples = [long]$width * $height
$chromaSamples = [long][math]::Ceiling($width / 2.0) * [long][math]::Ceiling($height / 2.0)
$frameBytes = [int](($lumaSamples + 2 * $chromaSamples) * $bytesPerSample)
$expectedFrames = 0
if ($refInfo.nb_read_frames -match '^\d+$') { $expectedFrames = [int]$refInfo.nb_read_frames }

Write-Host "fake FFmpeg: $script:ProxyExe"
Write-Host "proxy frame bytes: $frameBytes; expected source frames: $expectedFrames; VMAF tolerance: $Tolerance"
Write-Host 'Running software baseline (subsample=2)...'
$baselinePath = Join-Path $WorkDir 'none.json'
$baseline = Invoke-Score -Name 'none' -Hwaccel 'none' -JsonPath $baselinePath `
    -TracePath (Join-Path $WorkDir 'none.trace.jsonl') -FrameBytes $frameBytes -TimeoutSeconds $RunTimeoutSeconds
if (-not $baseline.Succeeded) { throw "software baseline failed with exit code $($baseline.Run.ExitCode): $($baseline.Run.Stderr)" }
if ($baseline.Json.decode -ne 'pipe') { throw "none baseline must report decode=pipe, got '$($baseline.Json.decode)'" }
if ($expectedFrames -gt 0 -and $baseline.Json.frames.Count -ne $expectedFrames) {
    throw "software baseline decoded $($baseline.Json.frames.Count) frames; ffprobe counted $expectedFrames"
}
if (@($baseline.Trace | Where-Object { $_.candidate -eq 'pipe' }).Count -lt 2) {
    throw 'software baseline did not forward both streams through real FFmpeg'
}
Write-Host ("  PASS none/pipe: {0} frames" -f $baseline.Json.frames.Count)

foreach ($mode in @('qsv', 'd3d11va', 'auto')) {
    $name = "hardware-$mode"
    $run = Invoke-Score -Name $name -Hwaccel $mode -JsonPath (Join-Path $WorkDir "$name.json") `
        -TracePath (Join-Path $WorkDir "$name.trace.jsonl") -FrameBytes $frameBytes -TimeoutSeconds $RunTimeoutSeconds
    if (-not $run.Succeeded) {
        throw "$name failed with exit code $($run.Run.ExitCode) and no result JSON. stderr:`n$($run.Run.Stderr)"
    }
    Compare-ScoringResults -Baseline $baseline.Json -Candidate $run.Json -Label $name
    if ($run.Json.decode -notin @('qsv', 'd3d11va', 'pipe')) {
        throw "$mode reported unknown actual decode '$($run.Json.decode)'"
    }
    if ($run.Json.decode -eq 'pipe' -or ($mode -ne 'auto' -and $run.Json.decode -ne $mode)) {
        Write-Host ("  FALLBACK {0} -> {1}: {2} frames and all scores match baseline" -f $mode, $run.Json.decode, $run.Json.frames.Count)
        continue
    }
    $allowedDecode = switch ($mode) {
        'qsv' { @('qsv') }
        'd3d11va' { @('d3d11va') }
        'auto' { @('qsv', 'd3d11va') }
    }
    if ($run.Json.decode -notin $allowedDecode) {
        throw "$mode reported unexpected actual decode '$($run.Json.decode)'"
    }
    Write-Host ("  PASS hardware {0}/{1}: {2} frames and all scores match baseline" -f $mode, $run.Json.decode, $run.Json.frames.Count)
}

$faults = @('first-frame', 'mid-frames', 'partial-frame', 'paired-truncate', 'stderr-flood', 'hang')
foreach ($fault in $faults) {
    $name = "fault-$fault"
    $timeout = if ($fault -eq 'hang') { $HangTimeoutSeconds } else { $RunTimeoutSeconds }
    $run = Invoke-Score -Name $name -Hwaccel 'auto' -Fault $fault `
        -JsonPath (Join-Path $WorkDir "$name.json") -TracePath (Join-Path $WorkDir "$name.trace.jsonl") `
        -FrameBytes $frameBytes -TimeoutSeconds $timeout
    if (-not $run.Succeeded) {
        if ($run.Run.ExitCode -eq 0) { throw "$name returned no result without a failing exit code" }
        Write-Host ("  SAFE FAILURE {0}: scorer exited {1} and emitted no result JSON" -f $fault, $run.Run.ExitCode)
        continue
    }
    if ($run.Json.decode -ne 'pipe') { throw "$name did not report the software retry as decode=pipe" }
    Compare-ScoringResults -Baseline $baseline.Json -Candidate $run.Json -Label $name
    Assert-FallbackTrace -Trace $run.Trace -Label $name -ReferencePath $Reference -DistortedPath $Distorted `
        -Fault $fault -FrameBytes $frameBytes
    Write-Host ("  PASS injected {0}: restarted scoring from frame zero; all {1} frames/scores match baseline" -f $fault, $run.Json.frames.Count)
}

Write-Host "Decode regression complete. Artifacts and traces: $WorkDir"
