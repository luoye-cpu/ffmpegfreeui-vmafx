#requires -Version 7.0
[CmdletBinding()]
param(
    [string]$Compiler = 'C:\msys64\mingw64\bin\g++.exe',
    [string]$OutputDir = (Join-Path $env:LOCALAPPDATA 'Temp\opencode\vmafx-hdr-sampling-tests')
)

$ErrorActionPreference = 'Stop'
if (-not (Test-Path -LiteralPath $Compiler -PathType Leaf)) {
    throw "C++ compiler not found: $Compiler"
}

$source = Join-Path $PSScriptRoot '..\src\tests\VmafxScore.HdrSamplingTests.cpp'
$source = (Resolve-Path -LiteralPath $source).Path
$OutputDir = [IO.Path]::GetFullPath($OutputDir)
New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
$executable = Join-Path $OutputDir 'VmafxScore.HdrSamplingTests.exe'
$env:PATH = (Split-Path -Parent $Compiler) + ';' + $env:PATH

& $Compiler -std=c++20 -O2 $source -o $executable
if ($LASTEXITCODE -ne 0) { throw "HDR sampling test build failed with exit code $LASTEXITCODE" }

& $executable
if ($LASTEXITCODE -ne 0) { throw "HDR sampling tests failed with exit code $LASTEXITCODE" }
