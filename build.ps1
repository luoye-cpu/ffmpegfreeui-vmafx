#requires -Version 7.0
[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [string]$LakeUIProject = '',
    [string]$RuntimeZip = '',
    [string]$RuntimeArchive = '',
    [string]$SevenZiprPath = '',
    [string]$ScorerDir = '',
    [switch]$SkipInstaller
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$artifacts = Join-Path $root 'artifacts'
$runtimeDir = Join-Path $artifacts 'runtime\VmafxBridge'
$pluginProject = Join-Path $root 'src\plugin\VmafxBridge.vbproj'
$installerProject = Join-Path $root 'src\installer\VmafxBridgeInstaller.csproj'

if ([string]::IsNullOrWhiteSpace($LakeUIProject)) {
    $LakeUIProject = Join-Path $root 'external\LakeUI\LakeUI\LakeUI.vbproj'
}
if (-not (Test-Path -LiteralPath $LakeUIProject)) {
    throw "找不到 LakeUI 项目：$LakeUIProject。请先克隆 LakeUI，或传 -LakeUIProject。"
}

New-Item -ItemType Directory -Path $artifacts -Force | Out-Null

if ([string]::IsNullOrWhiteSpace($SevenZiprPath)) {
    $candidates = @(
        (Join-Path $root 'tools\7zr.exe'),
        'C:\Program Files\7-Zip\7zr.exe'
    )
    $SevenZiprPath = $candidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
}

# 可选：把评分器目录和模型装配成插件内嵌的 7z（极限压缩、单线程）或 zip。
if (-not [string]::IsNullOrWhiteSpace($ScorerDir)) {
    if (-not (Test-Path -LiteralPath (Join-Path $ScorerDir 'vmafx-score.exe'))) {
        throw "ScorerDir 中缺少 vmafx-score.exe：$ScorerDir"
    }
    if (Test-Path -LiteralPath $runtimeDir) {
        Remove-Item -LiteralPath $runtimeDir -Recurse -Force
    }
    New-Item -ItemType Directory -Path $runtimeDir -Force | Out-Null
    Copy-Item -Path (Join-Path $ScorerDir '*') -Destination $runtimeDir -Recurse -Force
    Copy-Item -Path (Join-Path $root 'models\*') -Destination $runtimeDir -Recurse -Force

    if ([string]::IsNullOrWhiteSpace($RuntimeArchive) -and [string]::IsNullOrWhiteSpace($RuntimeZip)) {
        $RuntimeArchive = Join-Path $artifacts 'VmafxBridge-runtime.7z'
    }
    if (-not [string]::IsNullOrWhiteSpace($RuntimeArchive)) {
        if ([string]::IsNullOrWhiteSpace($SevenZiprPath)) {
            $candidates = @(
                (Join-Path $root 'tools\7zr.exe'),
                'C:\Program Files\7-Zip\7zr.exe'
            )
            $SevenZiprPath = $candidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
        }
        if ([string]::IsNullOrWhiteSpace($SevenZiprPath) -or -not (Test-Path -LiteralPath $SevenZiprPath)) {
            throw "找不到 7zr.exe。请把 7zr.exe 放到 tools\7zr.exe，或传入 -SevenZiprPath。"
        }
        if (Test-Path -LiteralPath $RuntimeArchive) {
            Remove-Item -LiteralPath $RuntimeArchive -Force
        }
        & $SevenZiprPath a -t7z $RuntimeArchive "$runtimeDir\*" -m0=lzma2 -mx=9 -mmt=1 -ms=on | Out-Host
        if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $RuntimeArchive)) {
            throw "7z 极限压缩失败，退出码 $LASTEXITCODE"
        }
        Write-Host "runtime archive: $RuntimeArchive"
    }
    else {
        if ([string]::IsNullOrWhiteSpace($RuntimeZip)) {
            $RuntimeZip = Join-Path $artifacts 'VmafxBridge-runtime.zip'
        }
        if (Test-Path -LiteralPath $RuntimeZip) {
            Remove-Item -LiteralPath $RuntimeZip -Force
        }
        Compress-Archive -Path (Join-Path $runtimeDir '*') -DestinationPath $RuntimeZip -Force
        Write-Host "runtime zip: $RuntimeZip"
    }
}

$pluginArgs = @(
    'build', $pluginProject,
    '-c', $Configuration,
    "-p:LakeUIProject=$LakeUIProject"
)
if (-not [string]::IsNullOrWhiteSpace($RuntimeZip)) {
    if (-not (Test-Path -LiteralPath $RuntimeZip)) {
        throw "找不到 RuntimeZip：$RuntimeZip"
    }
    $pluginArgs += "-p:RuntimeZip=$RuntimeZip"
}
if (-not [string]::IsNullOrWhiteSpace($RuntimeArchive)) {
    if (-not (Test-Path -LiteralPath $RuntimeArchive)) {
        throw "找不到 RuntimeArchive：$RuntimeArchive"
    }
    $pluginArgs += "-p:RuntimeArchive=$RuntimeArchive"
    $pluginArgs += "-p:SevenZiprPath=$SevenZiprPath"
}
if ([string]::IsNullOrWhiteSpace($RuntimeZip) -and [string]::IsNullOrWhiteSpace($RuntimeArchive)) {
    Write-Warning "未提供 -RuntimeZip/-RuntimeArchive 或 -ScorerDir：插件将不内嵌运行时，安装后需要外部 Plugin\VmafxBridge 目录。"
}
& dotnet @pluginArgs
if ($LASTEXITCODE -ne 0) { throw "插件构建失败，退出码 $LASTEXITCODE" }

$pluginOutputRoot = Join-Path $root "src\plugin\bin\$Configuration"
$pluginDll = Get-ChildItem -LiteralPath $pluginOutputRoot -Recurse -File -Filter 'VmafxBridge.dll' |
    Where-Object { $_.FullName -match 'net11\.0-windows' } |
    Select-Object -First 1
if ($null -eq $pluginDll) { throw "找不到插件输出 VmafxBridge.dll" }

$pluginArtifactDir = Join-Path $artifacts 'plugin'
New-Item -ItemType Directory -Path $pluginArtifactDir -Force | Out-Null
$pluginArtifact = Join-Path $pluginArtifactDir 'VmafxBridge.3fui.dll'
Copy-Item -LiteralPath $pluginDll.FullName -Destination $pluginArtifact -Force
Write-Host "plugin: $pluginArtifact"

if (-not $SkipInstaller) {
    $installerOut = Join-Path $artifacts 'installer'
    if (Test-Path -LiteralPath $installerOut) {
        Remove-Item -LiteralPath $installerOut -Recurse -Force
    }
    & dotnet publish $installerProject `
        -c $Configuration `
        -r win-x64 `
        --self-contained false `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=false `
        "-p:PluginDllPath=$pluginArtifact" `
        -o $installerOut
    if ($LASTEXITCODE -ne 0) { throw "安装器构建失败，退出码 $LASTEXITCODE" }
    Write-Host "installer: $(Join-Path $installerOut 'VmafxBridge-Installer.exe')"
}
