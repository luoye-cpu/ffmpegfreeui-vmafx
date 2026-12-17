#requires -Version 7.0
# 构建 CPU / 传统 CUDA / 零拷贝 CUDA 评分器（-O3 + x86-64-v3 + LTO）
[CmdletBinding()]
param(
    [ValidateSet('cpu', 'cuda', 'cuda-zc', 'all')]
    [string[]]$Target = 'all',
    [string]$VmafxSource = 'C:\PLAN\VMAF\worktrees\VMAFx-anchor',
    [string]$VmafxBuildDir = 'C:\PLAN\VMAF\build\vmafx-cuda-zimg',
    [string]$FfmpegImportDir = 'C:\PLAN\VMAF\cuda-test\ffmpeg-import',
    [string]$FfmpegIncludeDir = '',
    [string]$CudaToolkit = 'C:\Program Files\NVIDIA GPU Computing Toolkit\CUDA\v13.5',
    [string]$OutputDir = 'C:\PLAN\VMAF\ffmpegfreeui-vmafx-repo\artifacts\scorer-stage'
)

$ErrorActionPreference = 'Stop'
$src = Join-Path $PSScriptRoot '..\src\vmafx-score\main.cpp'
$include = Join-Path $VmafxSource 'core\include'
$libDir = Join-Path $VmafxBuildDir 'src'
$gxx = 'C:\msys64\mingw64\bin\g++.exe'
if (-not (Test-Path -LiteralPath $gxx)) { throw "找不到 g++：$gxx" }
foreach ($item in @($src, $include, $libDir, $FfmpegImportDir)) {
    if (-not (Test-Path -LiteralPath $item)) { throw "缺少构建输入：$item" }
}
if (($Target -contains 'all' -or $Target -contains 'cuda-zc') -and
    ([string]::IsNullOrWhiteSpace($FfmpegIncludeDir) -or
     -not (Test-Path -LiteralPath $FfmpegIncludeDir -PathType Container))) {
    throw "构建 CUDA 零拷贝评分器必须传 -FfmpegIncludeDir，指向包含 libavformat、libavcodec、libavutil 的 FFmpeg 头文件目录。"
}
$env:PATH = (Split-Path -Parent $gxx) + ';' + $env:PATH

function Build-Scorer([string]$Name, [string[]]$Defines, [string[]]$ExtraLibs) {
    $exe = Join-Path (Join-Path $OutputDir $Name) "vmafx-score-$Name.exe"
    New-Item -ItemType Directory -Path (Split-Path -Parent $exe) -Force | Out-Null
    $args = @(
        '-std=c++20', '-O3', '-municode',
        '-march=x86-64-v3',
        '-DNDEBUG',
        '-ffunction-sections', '-fdata-sections',
        '-flto',
        '-D__STDC_CONSTANT_MACROS'
    ) + $Defines + @(
        '-I', $include,
        $src,
        '-o', $exe,
        '-L', $libDir, '-lvmafx', '-lvmaf',
        '-Wl,--gc-sections'
    ) + $ExtraLibs + @(
        '-static-libgcc', '-static-libstdc++'
    )
    & $gxx @args
    if ($LASTEXITCODE -ne 0) { throw "评分器 $Name 构建失败，退出码 $LASTEXITCODE" }
    Write-Host "built: $exe"
}

if ($Target -contains 'all' -or $Target -contains 'cpu') {
    Build-Scorer 'cpu' @() @()
}
if ($Target -contains 'all' -or $Target -contains 'cuda') {
    Build-Scorer 'cuda' @('-DVMAFX_ENABLE_CUDA') @(
        '-L', "$CudaToolkit\lib\x64", '-lcuda'
    )
}
if ($Target -contains 'all' -or $Target -contains 'cuda-zc') {
    Build-Scorer 'cuda-zc' @('-DVMAFX_ENABLE_CUDA', '-DVMAFX_ZEROCOPY_CUDA') @(
        '-I', $FfmpegIncludeDir,
        '-I', (Join-Path $CudaToolkit 'include'),
        '-L', "$CudaToolkit\lib\x64", '-lcuda',
        '-L', $FfmpegImportDir, '-lavformat-63', '-lavcodec-63', '-lavutil-61'
    )
}
