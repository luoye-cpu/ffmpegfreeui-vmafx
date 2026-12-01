#requires -Version 7.0
[CmdletBinding()]
param(
    [string]$HipSdk = $env:HIP_PATH,
    [string]$VmafxSource = 'C:\PLAN\VMAF\worktrees\VMAFx-anchor',
    [string]$VmafxBuildDir = 'C:\PLAN\VMAF\build\vmafx-hip',
    [string]$FfmpegLibDir = 'C:\PLAN\VMAF\cuda-test\ffmpeg-import',
    [string]$OutputDir = 'C:\PLAN\VMAF\ffmpegfreeui-vmafx-repo\artifacts\scorer-stage-zimg',
    [string]$Gxx = 'C:\msys64\mingw64\bin\g++.exe',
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
$env:PATH = (Split-Path -Parent $hipcc.FullName) + ';' + $env:PATH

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
            '-Denable_hip=true', '-Denable_hipcc=true'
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
$buildRoots = @($backendBuild, $VmafxBuildDir) | Where-Object { Test-Path -LiteralPath $_ }
foreach ($name in @('libvmafx-1.dll', 'libvmaf-3.dll', 'libzimg-2.dll')) {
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
Write-Host "staged: $stage"
Write-Host "probe: & '$exe' gpu-info"
Write-Host "note: run this probe on a machine with a real AMD GPU; a build host without one will report available:false."
