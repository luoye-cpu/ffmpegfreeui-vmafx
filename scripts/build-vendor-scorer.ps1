#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('sycl', 'hip')][string]$Backend,
    [string]$VmafxBuildDir = 'C:\PLAN\VMAF\build\vmafx-cuda-zimg',
    [string]$VmafxSource = 'C:\PLAN\VMAF\worktrees\VMAFx-anchor',
    [string]$FfmpegLibDir = 'C:\PLAN\VMAF\cuda-test\ffmpeg-import',
    [string]$SyclRuntimeDir = '',
    [string]$SyclPrefix = 'C:\PLAN\VMAF\tools\sycl-env',
    [string]$OutputDir = 'C:\PLAN\VMAF\ffmpegfreeui-vmafx-repo\artifacts\scorer-stage-zimg',
    [string]$Gxx = 'C:\msys64\mingw64\bin\g++.exe',
    [string]$Compiler = ''
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$src = Join-Path $root 'src\vmafx-score\main.cpp'
$libDir = Join-Path $VmafxBuildDir 'src'
$include = Join-Path $VmafxSource 'core\include'
$backendUpper = $Backend.ToUpperInvariant()
$define = "-DVMAFX_ENABLE_$backendUpper"
$defineName = $define.Substring(2)
$exe = Join-Path (Join-Path $OutputDir $Backend) "vmafx-score-$Backend.exe"
$syclRoot = $SyclPrefix
if ($Backend -eq 'sycl' -and -not [string]::IsNullOrWhiteSpace($env:CONDA_PREFIX)) {
    $syclRoot = $env:CONDA_PREFIX
}

if ([string]::IsNullOrWhiteSpace($Compiler)) {
    $Compiler = if ($Backend -eq 'sycl') {
        Join-Path $syclRoot 'Library\bin\icx-cl.exe'
    } else {
        $Gxx
    }
}
if (-not (Test-Path -LiteralPath $Compiler)) { throw "找不到评分器编译器：$Compiler" }
foreach ($item in @($src, $include, $libDir) + @($FfmpegLibDir | Where-Object { $Backend -ne 'sycl' })) {
    if (-not (Test-Path -LiteralPath $item)) { throw "缺少构建输入：$item" }
}
$importNames = if ($Backend -eq 'sycl') {
    @(
        @{ Directory = $libDir; Name = 'vmafx.lib' },
        @{ Directory = $libDir; Name = 'vmaf.lib' }
    )
} else {
    @(
        @{ Directory = $libDir; Name = 'libvmafx.dll.a' },
        @{ Directory = $libDir; Name = 'libvmaf.dll.a' },
        @{ Directory = $FfmpegLibDir; Name = 'libavformat-63.dll.a' },
        @{ Directory = $FfmpegLibDir; Name = 'libavcodec-63.dll.a' },
        @{ Directory = $FfmpegLibDir; Name = 'libavutil-61.dll.a' }
    )
}
foreach ($lib in $importNames) {
    if (-not (Test-Path -LiteralPath (Join-Path $lib.Directory $lib.Name) -PathType Leaf)) {
        throw "缺少 import library：$($lib.Name)（目录：$($lib.Directory)）"
    }
}

$syclRuntimeFiles = @(
    'sycl9.dll', 'ur_loader_shared.dll', 'ur_adapter_level_zero.dll', 'ur_adapter_level_zero_v2.dll',
    'ur_win_proxy_loader.dll', 'tbb12.dll', 'umf.dll', 'ze_loader.dll', 'libmmd.dll', 'libhwloc-15.dll',
    'MSVCP140.dll', 'VCRUNTIME140.dll', 'VCRUNTIME140_1.dll'
)
$compilerDir = Split-Path -Parent $Compiler
if ($Backend -eq 'sycl') {
    $compilerDir = Split-Path -Parent $Compiler
    $env:PATH = $compilerDir + ';' + (Join-Path $syclRoot 'Library\bin') + ';' + $env:PATH
}
$env:PATH = $compilerDir + ';' + (Split-Path -Parent $Gxx) + ';' + $env:PATH
if ($Backend -eq 'sycl') {
    if (-not (Test-Path -LiteralPath $syclRoot -PathType Container)) {
        throw "找不到 oneAPI 环境根目录：$syclRoot"
    }
    if ([string]::IsNullOrWhiteSpace($SyclRuntimeDir) -or -not (Test-Path -LiteralPath $SyclRuntimeDir -PathType Container)) {
        throw "构建 SYCL scorer 必须传 -SyclRuntimeDir，指向与当前 oneAPI 编译器匹配的 DLL 目录；评分器不会依赖目标机的全局 oneAPI PATH。"
    }
    $availableSyclDlls = @(Get-ChildItem -LiteralPath $SyclRuntimeDir -Recurse -File -Filter '*.dll' -ErrorAction SilentlyContinue)
    $availableSyclNames = @($availableSyclDlls | ForEach-Object { $_.Name })
    $missingSyclDlls = @($syclRuntimeFiles | Where-Object { $_ -notin $availableSyclNames })
    if ($missingSyclDlls.Count -gt 0) {
        throw "SyclRuntimeDir 缺少与该构建匹配的运行库：$($missingSyclDlls -join ', ')"
    }
}

New-Item -ItemType Directory -Path (Split-Path -Parent $exe) -Force | Out-Null
$compilerDir = Split-Path -Parent $Compiler
$env:PATH = $compilerDir + ';' + (Split-Path -Parent $Gxx) + ';' + $env:PATH

$compileArgs = @(
    '-std=c++20', '-O3', '-municode',
    # x86-64-v3 (AVX2/BMI2/FMA)：发布基线为 Haswell(2013)+，见 docs/BUILD.md
    '-march=x86-64-v3',
    '-DNDEBUG',
    '-ffunction-sections', '-fdata-sections',
    '-flto',
    '-D__STDC_CONSTANT_MACROS', $define,
    '-I', $include,
    $src,
    '-o', $exe,
    '-Wl,--gc-sections',
    '-L', $FfmpegLibDir, '-lavformat-63', '-lavcodec-63', '-lavutil-61',
    '-L', $libDir, '-lvmafx', '-lvmaf',
    '-static-libgcc', '-static-libstdc++'
)
if ($Backend -eq 'sycl') {
    $compileArgs = @(
        '/nologo', '/std:c++20', '/EHsc', '/O2', '/MD',
        '/D__STDC_CONSTANT_MACROS', '/D_CRT_SECURE_NO_WARNINGS', "/D$defineName",
        '/I', $include, '/I', (Join-Path $root 'src'), '/I', (Join-Path $syclRoot 'Library\include'),
        $src, "/Fe:$exe", '/link',
        "/LIBPATH:$libDir", "/LIBPATH:$syclRoot\Library\lib",
        '/LIBPATH:C:\PLAN\VMAF\tools\level-zero-prefix\lib',
        'vmaf.lib', 'vmafx.lib',
        'sycl.lib', 'ze_loader.lib', 'd3d11.lib', 'dxgi.lib'
    )
}
& $Compiler @compileArgs
if ($LASTEXITCODE -ne 0) { throw "评分器构建失败，退出码 $LASTEXITCODE" }

if ($Backend -eq 'sycl') {
    $stage = Split-Path -Parent $exe
    foreach ($name in $syclRuntimeFiles) {
        $found = $availableSyclDlls | Where-Object { $_.Name -ieq $name } | Select-Object -First 1
        if (-not $found) { throw "SYCL runtime 文件在预检后丢失：$name" }
        Copy-Item -LiteralPath $found.FullName -Destination (Join-Path $stage $name) -Force
    }
    $stageRequired = @('vmafx-score-sycl.exe') + $syclRuntimeFiles
    $missingStage = @($stageRequired | Where-Object { -not (Test-Path -LiteralPath (Join-Path $stage $_) -PathType Leaf) })
    if ($missingStage.Count -gt 0) { throw "SYCL staging 不完整：$($missingStage -join ', ')" }
    Write-Host "staged SYCL runtime: $stage"
}

Write-Host "built: $exe"
Write-Host "probe: & '$exe' gpu-info"
