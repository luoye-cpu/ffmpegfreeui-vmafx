#requires -Version 7.0
[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [string]$LakeUIProject = '',
    [string]$LakeUIAssembly = '',
    [string]$ArtifactsDir = '',
    [string]$RuntimeZip = '',
    [string]$RuntimeArchive = '',
    [string]$SevenZiprPath = '',
    [string]$ScorerDir = '',
    [string]$FfmpegRuntimeDir = '',
    [string]$MingwRuntimeDir = 'C:\msys64\mingw64\bin',
    # 发布版本：Standard = CUDA（含零拷贝）+ Intel SYCL；Full = Standard + AMD HIP。
    [ValidateSet('Standard', 'Full')]
    [string]$Edition = 'Standard',
    # 空值时按 Edition 推导；显式传入可自定义后端集合。
    [string[]]$RequiredBackends = @(),
    [switch]$SkipInstaller
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($ArtifactsDir)) {
    $ArtifactsDir = Join-Path $root 'artifacts'
}
else {
    $ArtifactsDir = [System.IO.Path]::GetFullPath($ArtifactsDir)
}
$artifacts = $ArtifactsDir
$runtimeDir = Join-Path $artifacts 'runtime\VmafxBridge'
$pluginProject = Join-Path $root 'src\plugin\VmafxBridge.vbproj'
$installerProject = Join-Path $root 'src\installer\VmafxBridgeInstaller.csproj'
if ($RequiredBackends.Count -eq 0) {
    $RequiredBackends = if ($Edition -eq 'Full') { @('cuda', 'sycl', 'hip') } else { @('cuda', 'sycl') }
}
$syclRuntimeFiles = @(
    'sycl\sycl9.dll', 'sycl\ur_loader_shared.dll', 'sycl\ur_adapter_level_zero.dll',
    'sycl\ur_adapter_level_zero_v2.dll', 'sycl\ur_win_proxy_loader.dll',
    'sycl\tbb12.dll', 'sycl\umf.dll', 'sycl\ze_loader.dll', 'sycl\libmmd.dll',
    'sycl\libhwloc-15.dll', 'sycl\MSVCP140.dll', 'sycl\VCRUNTIME140.dll', 'sycl\VCRUNTIME140_1.dll'
)
$syclScorerFiles = @('sycl\vmafx-score-sycl.exe') + $syclRuntimeFiles
$mingwRuntimeFiles = @('libgcc_s_seh-1.dll', 'libstdc++-6.dll', 'libwinpthread-1.dll')

if (-not [string]::IsNullOrWhiteSpace($LakeUIAssembly)) {
    if (-not (Test-Path -LiteralPath $LakeUIAssembly -PathType Leaf)) {
        throw "找不到宿主 LakeUI 程序集：$LakeUIAssembly。"
    }
}
else {
    if ([string]::IsNullOrWhiteSpace($LakeUIProject)) {
        $LakeUIProject = Join-Path $root 'external\LakeUI\LakeUI\LakeUI.vbproj'
    }
    if (-not (Test-Path -LiteralPath $LakeUIProject)) {
        throw "找不到 LakeUI 项目：$LakeUIProject。请传 -LakeUIAssembly 使用宿主发行包中的 LakeUI.dll，或传 -LakeUIProject。"
    }
}

New-Item -ItemType Directory -Path $artifacts -Force | Out-Null

if ([string]::IsNullOrWhiteSpace($SevenZiprPath)) {
    $candidates = @(
        (Join-Path $root 'tools\7zr.exe'),
        'C:\Program Files\7-Zip\7zr.exe'
    )
    $SevenZiprPath = $candidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
}

function Assert-RuntimeFiles {
    param(
        [Parameter(Mandatory)][string]$Directory,
        [Parameter(Mandatory)][string[]]$Files,
        [Parameter(Mandatory)][string]$Description
    )
    $missing = @($Files | Where-Object { -not (Test-Path -LiteralPath (Join-Path $Directory $_) -PathType Leaf) })
    if ($missing.Count -gt 0) {
        throw "$Description 缺少运行时文件：$($missing -join ', ')（目录：$Directory）"
    }
}

# 可选：把评分器目录和模型装配成插件内嵌的 7z（极限压缩、单线程）或 zip。
if (-not [string]::IsNullOrWhiteSpace($ScorerDir)) {
    if (-not (Test-Path -LiteralPath $ScorerDir -PathType Container)) {
        throw "找不到 ScorerDir：$ScorerDir"
    }
    Assert-RuntimeFiles -Directory $ScorerDir -Files @(
        'vmafx-score.exe', 'libvmafx-1.dll', 'libvmaf-3.dll', 'libzimg-2.dll'
    ) -Description 'CPU 评分器'
    # zimg is a MinGW shared library and retains a libstdc++ import. Keep the
    # matching runtime beside the bundled zimg DLL for clean-host startup.

    $validBackends = @('cuda', 'sycl', 'hip')
    $requiredBackendNames = @($RequiredBackends | ForEach-Object { $_.Trim().ToLowerInvariant() } | Select-Object -Unique)
    $unknownBackends = @($requiredBackendNames | Where-Object { $_ -notin $validBackends })
    if ($unknownBackends.Count -gt 0) {
        throw "RequiredBackends 只支持：$($validBackends -join ', ')；无效值：$($unknownBackends -join ', ')"
    }

    $hasCudaScorer = (Test-Path -LiteralPath (Join-Path $ScorerDir 'cuda\vmafx-score-cuda-zc.exe')) -or
                     (Test-Path -LiteralPath (Join-Path $ScorerDir 'cuda\vmafx-score-cuda.exe'))
    if (($requiredBackendNames -contains 'cuda') -or $hasCudaScorer) {
        Assert-RuntimeFiles -Directory $ScorerDir -Files @(
            'cuda\vmafx-score-cuda-zc.exe', 'cuda\vmafx-score-cuda.exe',
            'cuda\libvmafx-1.dll', 'cuda\libvmaf-3.dll', 'cuda\libzimg-2.dll'
        ) -Description 'CUDA（零拷贝主评分器及传统 CUDA 回退）'

        if (-not [string]::IsNullOrWhiteSpace($FfmpegRuntimeDir)) {
            if (-not (Test-Path -LiteralPath $FfmpegRuntimeDir -PathType Container)) {
                throw "找不到 FfmpegRuntimeDir：$FfmpegRuntimeDir"
            }
            Assert-RuntimeFiles -Directory $FfmpegRuntimeDir -Files @(
                'avcodec-63.dll', 'avformat-63.dll', 'avutil-61.dll',
                'swresample-7.dll', 'libc++.dll', 'libunwind.dll'
            ) -Description 'CUDA 零拷贝所需的匹配 FFmpeg 8 shared runtime'
            Write-Host "validated FFmpeg 8 shared runtime (not bundled): $FfmpegRuntimeDir"
        }
        else {
            Write-Warning 'CUDA 零拷贝需要匹配的 FFmpeg 8 shared DLL；它们不会随插件分发。运行时若无法从宿主 FFmpeg 目录加载，将自动改用传统 CUDA scorer。可传 -FfmpegRuntimeDir 在构建时预检。'
        }
    }

    $hasSyclScorer = Test-Path -LiteralPath (Join-Path $ScorerDir 'sycl\vmafx-score-sycl.exe')
    if (($requiredBackendNames -contains 'sycl') -or $hasSyclScorer) {
        Assert-RuntimeFiles -Directory $ScorerDir -Files $syclScorerFiles `
            -Description 'Intel SYCL scorer / oneAPI runtime'
    }

    $hasHipScorer = Test-Path -LiteralPath (Join-Path $ScorerDir 'hip\vmafx-score-hip.exe')
    if (($requiredBackendNames -contains 'hip') -or $hasHipScorer) {
        Assert-RuntimeFiles -Directory $ScorerDir -Files @(
            'hip\vmafx-score-hip.exe', 'hip\libvmafx-1.dll', 'hip\libvmaf-3.dll', 'hip\libzimg-2.dll',
            'hip\amdhip64_7.dll', 'hip\amd_comgr_3.dll'
        ) -Description 'AMD HIP scorer / runtime'
    }

    $modelSource = Join-Path $root 'models'
    if (-not (Test-Path -LiteralPath $modelSource -PathType Container) -or
        -not (Get-ChildItem -LiteralPath $modelSource -Recurse -File -Filter '*.json' | Select-Object -First 1)) {
        throw "models 目录缺少 JSON 模型：$modelSource"
    }

    if (Test-Path -LiteralPath $runtimeDir) {
        Remove-Item -LiteralPath $runtimeDir -Recurse -Force
    }
    New-Item -ItemType Directory -Path $runtimeDir -Force | Out-Null
    Copy-Item -Path (Join-Path $ScorerDir '*') -Destination $runtimeDir -Recurse -Force
    # 版本差异在这里落地：Standard 不打包 hip，归档体积因此显著缩小。
    foreach ($backend in @('cuda', 'sycl', 'hip')) {
        if ($requiredBackendNames -notcontains $backend) {
            $backendDir = Join-Path $runtimeDir $backend
            if (Test-Path -LiteralPath $backendDir -PathType Container) {
                Remove-Item -LiteralPath $backendDir -Recurse -Force
                Write-Host "edition $Edition excluded backend: $backend"
            }
        }
    }
    $stagedModels = Join-Path $runtimeDir 'models'
    New-Item -ItemType Directory -Path $stagedModels -Force | Out-Null
    Copy-Item -Path (Join-Path $modelSource '*') -Destination $stagedModels -Recurse -Force

    # Complete only the output tree, never mutate ScorerDir. Static linking of
    # the scorer does not remove the shared zimg DLL's MinGW dependencies.
    $runtimeCompletionArgs = @{ RuntimeDir = $runtimeDir; MingwRuntimeDir = $MingwRuntimeDir }
    if (-not [string]::IsNullOrWhiteSpace($FfmpegRuntimeDir)) {
        $runtimeCompletionArgs.FfmpegRuntimeDir = $FfmpegRuntimeDir
    }
    & (Join-Path $PSScriptRoot 'scripts\complete-native-runtime.ps1') @runtimeCompletionArgs

    # 检查最终 staging 目录，避免把不完整的评分器目录嵌入插件。
    Assert-RuntimeFiles -Directory $runtimeDir -Files @(
        'vmafx-score.exe', 'libvmafx-1.dll', 'libvmaf-3.dll', 'libzimg-2.dll',
        'libgcc_s_seh-1.dll', 'libstdc++-6.dll', 'libwinpthread-1.dll'
    ) -Description 'staged CPU 评分器'
    if ($requiredBackendNames -contains 'cuda') {
        Assert-RuntimeFiles -Directory $runtimeDir -Files @(
            'cuda\vmafx-score-cuda-zc.exe', 'cuda\vmafx-score-cuda.exe',
            'cuda\libvmafx-1.dll', 'cuda\libvmaf-3.dll', 'cuda\libzimg-2.dll',
            'cuda\libgcc_s_seh-1.dll', 'cuda\libstdc++-6.dll', 'cuda\libwinpthread-1.dll'
        ) -Description 'staged CUDA runtime'
    }
    if ($requiredBackendNames -contains 'sycl') {
        Assert-RuntimeFiles -Directory $runtimeDir -Files $syclScorerFiles `
            -Description 'staged Intel SYCL runtime'
    }
    if ($requiredBackendNames -contains 'hip') {
        Assert-RuntimeFiles -Directory $runtimeDir -Files @(
            'hip\vmafx-score-hip.exe', 'hip\libvmafx-1.dll', 'hip\libvmaf-3.dll', 'hip\libzimg-2.dll',
            'hip\libgcc_s_seh-1.dll', 'hip\libstdc++-6.dll', 'hip\libwinpthread-1.dll',
            'hip\amdhip64_7.dll', 'hip\amd_comgr_3.dll'
        ) -Description 'staged AMD HIP runtime'
    }

    if ([string]::IsNullOrWhiteSpace($RuntimeArchive) -and [string]::IsNullOrWhiteSpace($RuntimeZip)) {
        $RuntimeArchive = Join-Path $artifacts ("VmafxBridge-runtime-{0}.7z" -f $Edition.ToLowerInvariant())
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
    '-c', $Configuration
)
if (-not [string]::IsNullOrWhiteSpace($LakeUIAssembly)) {
    $pluginArgs += "-p:LakeUIAssembly=$LakeUIAssembly"
}
else {
    $pluginArgs += "-p:LakeUIProject=$LakeUIProject"
}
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
