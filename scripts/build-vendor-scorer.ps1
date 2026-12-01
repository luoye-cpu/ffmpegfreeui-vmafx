#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('sycl', 'hip')][string]$Backend,
    [string]$VmafxBuildDir = 'C:\PLAN\VMAF\build\vmafx-cuda-zimg',
    [string]$VmafxSource = 'C:\PLAN\VMAF\worktrees\VMAFx-anchor',
    [string]$FfmpegLibDir = 'C:\PLAN\VMAF\cuda-test\ffmpeg-import',
    [string]$OutputDir = 'C:\PLAN\VMAF\ffmpegfreeui-vmafx-repo\artifacts\scorer-stage-zimg',
    [string]$Gxx = 'C:\msys64\mingw64\bin\g++.exe'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$src = Join-Path $root 'src\vmafx-score\main.cpp'
$libDir = Join-Path $VmafxBuildDir 'src'
$include = Join-Path $VmafxSource 'core\include'
$backendUpper = $Backend.ToUpperInvariant()
$define = "-DVMAFX_ENABLE_$backendUpper"
$exe = Join-Path (Join-Path $OutputDir $Backend) "vmafx-score-$Backend.exe"

if (-not (Test-Path -LiteralPath $Gxx)) { throw "找不到 g++：$Gxx" }
foreach ($item in @($src, $include, $libDir, $FfmpegLibDir)) {
    if (-not (Test-Path -LiteralPath $item)) { throw "缺少构建输入：$item" }
}
foreach ($lib in @('libvmafx.dll.a', 'libvmaf.dll.a', 'libavformat-63.a', 'libavcodec-63.a', 'libavutil-61.a')) {
    $candidate = Get-ChildItem -LiteralPath $libDir, $FfmpegLibDir -Filter $lib -File -ErrorAction SilentlyContinue |
        Select-Object -First 1
    if (-not $candidate) { throw "缺少 import library：$lib（动态 VMAFx 构建需要 $libDir；FFmpeg import lib 需要 $FfmpegLibDir）" }
}

New-Item -ItemType Directory -Path (Split-Path -Parent $exe) -Force | Out-Null
$env:PATH = (Split-Path -Parent $Gxx) + ';' + $env:PATH

$compileArgs = @(
    '-std=c++20', '-O2', '-municode',
    '-D__STDC_CONSTANT_MACROS', $define,
    '-I', $include,
    $src,
    '-o', $exe,
    '-L', $FfmpegLibDir, '-lavformat-63', '-lavcodec-63', '-lavutil-61',
    '-L', $libDir, '-lvmafx', '-lvmaf',
    '-static-libgcc', '-static-libstdc++'
)
& $Gxx @compileArgs
if ($LASTEXITCODE -ne 0) { throw "评分器构建失败，退出码 $LASTEXITCODE" }

Write-Host "built: $exe"
Write-Host "probe: & '$exe' gpu-info"
