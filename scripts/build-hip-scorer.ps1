#requires -Version 7.0
[CmdletBinding()]
param(
    [string]$HipSdk = $env:HIP_PATH,
    [string]$VmafxSource = 'C:\PLAN\VMAF\worktrees\VMAFx-anchor',
    [string]$VmafxBuildDir = 'C:\PLAN\VMAF\build\vmafx-hip',
    [string]$FfmpegLibDir = 'C:\PLAN\VMAF\cuda-test\ffmpeg-import',
    [string]$OutputDir = 'C:\PLAN\VMAF\ffmpegfreeui-vmafx-repo\artifacts\scorer-stage-zimg',
    [string]$Gxx = 'C:\msys64\mingw64\bin\g++.exe',
    [string]$HipTempDir = 'C:\PLAN\VMAF\tools\hip-temp',
    [string]$Meson = 'meson',
    [string]$Ninja = 'ninja',
    [switch]$RebuildVmaf,
    [switch]$SkipVmafBuild
)

# Build the real AMD HIP scorer. This intentionally fails instead of producing a
# "HIP" executable when no AMD HIP SDK is installed: a stub would make the
# plugin's gpu-info probe look like a driver failure, not a missing SDK.
#
# The resulting scorer uses host pictures (FFmpeg software/QSV/D3D11VA decode
# followed by a host->HIP upload). Direct D3D11VA -> HIP interop is not part of
# the first HIP release.

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$src = Join-Path $root 'src\vmafx-score\main.cpp'
$include = Join-Path $VmafxSource 'core\include'
$backendBuild = Join-Path $VmafxBuildDir 'src'

function Find-HipSdk {
    param([string]$Requested)
    if ($Requested -and (Test-Path -LiteralPath $Requested)) { return (Resolve-Path -LiteralPath $Requested).Path }
    $roots = @(
        'C:\Program Files\AMD\ROCm',
        'C:\Program Files\AMD\HIP',
        'C:\HIP'
    ) | Where-Object { Test-Path -LiteralPath $_ }
    foreach ($candidate in $roots) {
        $dirs = Get-ChildItem -LiteralPath $candidate -Directory -ErrorAction SilentlyContinue |
            Sort-Object Name -Descending
        foreach ($dir in $dirs) {
            if (Test-Path -LiteralPath (Join-Path $dir.FullName 'bin\hipcc.exe')) {
                return $dir.FullName
            }
        }
    }
    return $null
}

$resolvedSdk = Find-HipSdk -Requested $HipSdk
if (-not $resolvedSdk) {
    throw @'
AMD HIP SDK not found. Install the AMD HIP SDK for Windows (ROCm) and set HIP_PATH,
or pass -HipSdk. The plugin can select AMD HIP only after a real hip/vmafx-score-hip.exe
is staged; without the SDK this script refuses to create a fake stub.
'@
}
$hipcc = Get-ChildItem -LiteralPath $resolvedSdk -Recurse -Filter 'hipcc.exe' -File -ErrorAction SilentlyContinue |
    Select-Object -First 1
if (-not $hipcc) { throw "HIP SDK at $resolvedSdk has no hipcc.exe" }
$env:HIP_PATH = $resolvedSdk
$gxxPath = (Resolve-Path -LiteralPath $Gxx).Path
$gxxBin = Split-Path -Parent $gxxPath
$gccPath = Join-Path $gxxBin 'gcc.exe'
if (-not (Test-Path -LiteralPath $gccPath -PathType Leaf)) {
    throw "HIP build requires gcc.exe next to Gxx for the host compiler: $gccPath"
}
# Meson otherwise finds the SDK's clang first. The project host DLLs and scorer
# import libraries use the MinGW ABI, so pin both host compilers to this toolchain;
# HIP device compilation still uses the SDK's hipcc.
$env:CC = $gccPath
$env:CXX = $gxxPath
$tempRoot = if ($HipTempDir -and (Test-Path -LiteralPath $HipTempDir -PathType Container)) {
    (Resolve-Path -LiteralPath $HipTempDir).Path
} else {
    $HipTempDir
}
if ([string]::IsNullOrWhiteSpace($tempRoot)) {
    throw 'HIP build requires a writable temporary directory.'
}
New-Item -ItemType Directory -Path $tempRoot -Force | Out-Null
$env:TEMP = $tempRoot
$env:TMP = $tempRoot
$env:TMPDIR = $tempRoot
# ROCm 7.2 ships Clang 21. VS 18.0 ships an MSVC STL that rejects Clang <22
# unless this documented compatibility escape hatch is defined. The HIP device
# sources do not depend on the newer STL surface; without it hipcc fails before
# compiling any kernel with STL1000.
$compatFlag = '-D_ALLOW_COMPILER_AND_STL_VERSION_MISMATCH'
if ([string]::IsNullOrWhiteSpace($env:HIPCC_COMPILE_FLAGS_APPEND)) {
    $env:HIPCC_COMPILE_FLAGS_APPEND = $compatFlag
} elseif ($env:HIPCC_COMPILE_FLAGS_APPEND -notmatch [regex]::Escape($compatFlag)) {
    $env:HIPCC_COMPILE_FLAGS_APPEND = $env:HIPCC_COMPILE_FLAGS_APPEND + ' ' + $compatFlag
}
$shellCandidates = @(
    'C:\msys64\usr\bin\sh.exe',
    'C:\Program Files\Git\usr\bin\sh.exe',
    'C:\Program Files\Git\bin\sh.exe'
) | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf }
$shellBin = if ($shellCandidates) { Split-Path -Parent $shellCandidates[0] } else { $null }
if (-not $shellBin) {
    throw 'HIP build requires sh.exe for the Meson HIP checks; install MSYS2 or Git for Windows.'
}
$env:PATH = $shellBin + ';' + (Split-Path -Parent $hipcc.FullName) + ';' + $gxxBin + ';' + $env:PATH

foreach ($item in @($src, $include, $FfmpegLibDir, $Gxx)) {
    if (-not (Test-Path -LiteralPath $item)) { throw "missing build input: $item" }
}

if (-not $SkipVmafBuild) {
    $configured = Test-Path -LiteralPath (Join-Path $VmafxBuildDir 'build.ninja')
    if ($RebuildVmaf -or -not $configured) {
        $setupArgs = @(
            'setup', $VmafxBuildDir, (Join-Path $VmafxSource 'core'),
            '--buildtype', 'release', '--default-library=shared',
            '-Denable_float=true', '-Dcpp_std=c++latest',
            '-Denable_cuda=false', '-Denable_sycl=false',
            '-Denable_hip=true', '-Denable_hipcc=true', '-Dcpp_std=c++23'
        )
        & $Meson @setupArgs
        if ($LASTEXITCODE -ne 0) { throw "meson setup failed ($LASTEXITCODE)" }
    }
    & $Ninja -C $VmafxBuildDir
    if ($LASTEXITCODE -ne 0) { throw "ninja failed ($LASTEXITCODE)" }
}

$stage = Join-Path $OutputDir 'hip'
New-Item -ItemType Directory -Path $stage -Force | Out-Null
& (Join-Path $PSScriptRoot 'build-vendor-scorer.ps1') `
    -Backend hip `
    -VmafxBuildDir $VmafxBuildDir `
    -VmafxSource $VmafxSource `
    -FfmpegLibDir $FfmpegLibDir `
    -OutputDir $OutputDir `
    -Gxx $Gxx
if ($LASTEXITCODE -ne 0) { throw "HIP scorer build failed ($LASTEXITCODE)" }

# The scorer imports VMAFx, which imports the HIP runtime. Keep the matching
# runtime DLLs beside the scorer so gpu-info can be launched by the plugin
# without a system-wide ROCm PATH entry.
$buildRoots = @($backendBuild, $VmafxBuildDir, (Split-Path -Parent $Gxx)) | Where-Object { Test-Path -LiteralPath $_ }
foreach ($name in @(
    'libvmafx-1.dll', 'libvmaf-3.dll', 'libzimg-2.dll',
    'libgcc_s_seh-1.dll', 'libstdc++-6.dll', 'libwinpthread-1.dll'
)) {
    $found = Get-ChildItem -LiteralPath $buildRoots -Filter $name -File -Recurse -ErrorAction SilentlyContinue |
        Select-Object -First 1
    if ($found) { Copy-Item -LiteralPath $found.FullName -Destination $stage -Force }
}
$hipBin = Split-Path -Parent $hipcc.FullName
foreach ($pattern in @('amdhip64*.dll', 'hiprtc*.dll', 'amd_comgr*.dll', 'hsa-runtime64.dll')) {
    Get-ChildItem -LiteralPath $hipBin -Filter $pattern -File -ErrorAction SilentlyContinue |
        ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination $stage -Force }
}

$exe = Join-Path $stage 'vmafx-score-hip.exe'
if (-not (Test-Path -LiteralPath $exe)) { throw "HIP scorer was not produced at $exe" }
$requiredStageFiles = @(
    'vmafx-score-hip.exe', 'libvmafx-1.dll', 'libvmaf-3.dll', 'libzimg-2.dll',
    'libgcc_s_seh-1.dll', 'libstdc++-6.dll', 'libwinpthread-1.dll',
    'amdhip64_7.dll', 'amd_comgr_3.dll'
)
$missingStageFiles = @($requiredStageFiles | Where-Object { -not (Test-Path -LiteralPath (Join-Path $stage $_) -PathType Leaf) })
if ($missingStageFiles.Count -gt 0) {
    throw "HIP staging is incomplete: $($missingStageFiles -join ', ')"
}
& $exe --version
if ($LASTEXITCODE -ne 0) { throw "HIP scorer --version probe failed ($LASTEXITCODE)" }
Write-Host "staged: $stage"
Write-Host "version probe passed: $exe --version"
Write-Host "gpu probe: & '$exe' gpu-info"
Write-Host "note: run this probe on a machine with a real AMD GPU; a build host without one will report available:false."
