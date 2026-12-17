#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$RuntimeDir,
    [string]$MingwRuntimeDir = 'C:\msys64\mingw64\bin',
    [string]$FfmpegRuntimeDir = ''
)

$ErrorActionPreference = 'Stop'
$runtimeFiles = @('libgcc_s_seh-1.dll', 'libstdc++-6.dll', 'libwinpthread-1.dll')
$zimgSource = Join-Path $MingwRuntimeDir 'libzimg-2.dll'

if (-not (Test-Path -LiteralPath $RuntimeDir -PathType Container)) {
    throw "找不到待补全的运行时目录：$RuntimeDir"
}

function Complete-MinGWClosure {
    param(
        [Parameter(Mandatory)][string]$Destination,
        [Parameter(Mandatory)][string]$Source,
        [switch]$ReplaceExisting
    )

    $missing = @($runtimeFiles | Where-Object {
        $ReplaceExisting -or -not (Test-Path -LiteralPath (Join-Path $Destination $_) -PathType Leaf)
    })
    if ($missing.Count -eq 0) { return }
    if (-not (Test-Path -LiteralPath $Source -PathType Container)) {
        throw "找不到 MinGW 运行库目录：$Source"
    }
    $missingSource = @($runtimeFiles | Where-Object {
        -not (Test-Path -LiteralPath (Join-Path $Source $_) -PathType Leaf)
    })
    if ($missingSource.Count -gt 0) {
        throw "MinGW 运行库目录缺少文件：$($missingSource -join ', ')（目录：$Source）"
    }

    New-Item -ItemType Directory -Path $Destination -Force | Out-Null
    foreach ($name in $runtimeFiles) {
        $target = Join-Path $Destination $name
        if ($ReplaceExisting -or -not (Test-Path -LiteralPath $target -PathType Leaf)) {
            Copy-Item -LiteralPath (Join-Path $Source $name) -Destination $target -Force
            Write-Host "completed MinGW runtime: $target"
        }
    }
}

function Complete-ZimgRuntime {
    param([Parameter(Mandatory)][string]$Destination)
    $target = Join-Path $Destination 'libzimg-2.dll'
    if (Test-Path -LiteralPath $target -PathType Leaf) { return }
    if (-not (Test-Path -LiteralPath $zimgSource -PathType Leaf)) {
        throw "缺少 libzimg-2.dll，且 MinGW zimg 不存在：$zimgSource"
    }
    Copy-Item -LiteralPath $zimgSource -Destination $target -Force
    Write-Host "completed zimg runtime: $target"
}

# The CPU scorer and shared zimg live at the runtime root. Refresh the whole
# trio together so a partially populated directory cannot mix toolchain builds.
Complete-MinGWClosure -Destination $RuntimeDir -Source $MingwRuntimeDir -ReplaceExisting
Complete-ZimgRuntime -Destination $RuntimeDir

foreach ($backend in @('cuda', 'hip')) {
    $backendDir = Join-Path $RuntimeDir $backend
    if (-not (Test-Path -LiteralPath $backendDir -PathType Container)) { continue }
    Complete-ZimgRuntime -Destination $backendDir

    if ($backend -eq 'cuda' -and -not [string]::IsNullOrWhiteSpace($FfmpegRuntimeDir)) {
        # FFmpeg 8's MinGW DLLs must use their own matching runtime; do not let
        # the build machine's potentially different libstdc++ shadow it.
        Complete-MinGWClosure -Destination $backendDir -Source $FfmpegRuntimeDir -ReplaceExisting
    }
    else {
        Complete-MinGWClosure -Destination $backendDir -Source $MingwRuntimeDir -ReplaceExisting
    }
}
