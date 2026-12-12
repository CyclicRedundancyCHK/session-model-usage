# Shared by the installer and the launch command in source-only checkouts.
function Assert-SessionUsagePackage {
    param([string]$Root, [string]$Version)
    $manifest = Get-Content -LiteralPath (Join-Path $Root '.codex-plugin\plugin.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($manifest.name -ne 'session-model-usage' -or $manifest.version -ne $Version) {
        throw '安装包与当前插件版本不匹配。'
    }
    foreach ($name in 'session-usage.exe', 'CodexSessionUsage.exe', 'CodexUsageTray.exe', '_internal\python313.dll') {
        $file = Join-Path $Root "runtime\$name"
        if (-not (Test-Path -LiteralPath $file -PathType Leaf) -or (Get-Item -LiteralPath $file).Length -eq 0) {
            throw "缺少运行组件 $name。请重新完整解压 Windows x64 安装包。"
        }
    }
    $tray = Get-Item -LiteralPath (Join-Path $Root 'runtime\CodexUsageTray.exe')
    if ($tray.VersionInfo.FileVersion -ne "$Version.0") {
        throw "任务栏额度组件与插件版本不一致，请使用 v$Version 完整安装包。"
    }
}

function Resolve-SessionUsagePackage {
    param([string]$Root, [switch]$PreferInstalled, [switch]$AllowDownload)
    $manifest = Get-Content -LiteralPath (Join-Path $Root '.codex-plugin\plugin.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    $version = $manifest.version
    if ($manifest.name -ne 'session-model-usage' -or $version -notmatch '^\d+\.\d+\.\d+$') {
        throw '无法识别插件清单或版本。'
    }
    if (Test-Path -LiteralPath (Join-Path $Root 'runtime')) {
        Assert-SessionUsagePackage $Root $version
        return $Root
    }

    # Git clones, GitHub Source code ZIPs and marketplace copies omit runtime/.
    $installed = Join-Path $env:USERPROFILE 'plugins\session-model-usage'
    $cache = Join-Path $env:LOCALAPPDATA 'CodexSessionUsage\packages'
    $package = Join-Path $cache "v$version"
    if ($PreferInstalled) {
        foreach ($candidate in $installed, $package) {
            if (Test-Path -LiteralPath (Join-Path $candidate 'runtime')) {
                try { Assert-SessionUsagePackage $candidate $version; return $candidate } catch { continue }
            }
        }
    }
    if (-not $AllowDownload) {
        throw '当前是源码版。请先双击“安装插件.cmd”安装完整的任务栏额度组件与会话用量工具。'
    }
    $name = "session-model-usage-v$version-windows-x64.zip"
    $local = Join-Path $Root "dist\$name"
    $release = "https://github.com/CyclicRedundancyCHK/session-model-usage/releases/download/v$version"
    $stage = Join-Path $cache ([guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $stage -Force | Out-Null
    $keepStage = $false
    try {
        $zip = $local
        if (-not (Test-Path -LiteralPath $local -PathType Leaf)) {
            Write-Host "正在从 GitHub 获取 v$version 完整安装包（含任务栏额度组件）…"
            $zip = Join-Path $stage $name
            $ProgressPreference = 'SilentlyContinue'
            [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
            try {
                Invoke-WebRequest -UseBasicParsing -Uri "$release/$name.sha256" -OutFile "$zip.sha256" -TimeoutSec 30
                Invoke-WebRequest -UseBasicParsing -Uri "$release/$name" -OutFile $zip -TimeoutSec 300
            } catch {
                throw "无法获取同版本安装包。请从 $release/$name 下载并完整解压后安装。"
            }
        }
        $checksum = (Get-Content -LiteralPath "$zip.sha256" -Raw -Encoding ASCII).Trim() -split '\s+', 2
        # Windows PowerShell launched by a newer host may inherit a module
        # path where Get-FileHash and Expand-Archive cannot be imported.
        $sha = [Security.Cryptography.SHA256]::Create()
        $stream = [IO.File]::OpenRead($zip)
        try { $actual = [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '') }
        finally { $stream.Dispose(); $sha.Dispose() }
        if ($checksum.Count -ne 2 -or $checksum[1] -ne $name -or $checksum[0] -notmatch '^[a-f0-9]{64}$' -or
            $actual -ne $checksum[0]) {
            throw '安装包 SHA-256 校验失败，已停止安装。'
        }
        $expanded = Join-Path $stage 'expanded'
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [IO.Compression.ZipFile]::ExtractToDirectory($zip, $expanded)
        $source = Join-Path $expanded 'session-model-usage'
        Assert-SessionUsagePackage $source $version
        if (-not $PreferInstalled) {
            # Install from the verified tree. The caller removes this staging
            # directory after the installer has copied and registered it.
            $keepStage = $true
            return $source
        }
        if (Test-Path -LiteralPath $package) {
            throw '已有不完整的启动缓存，请使用“安装插件.cmd”修复安装。'
        }
        [IO.Directory]::Move($source, $package)
        return $package
    } finally {
        if (-not $keepStage) {
            Remove-SessionUsageStage $stage
        }
    }
}

function Remove-SessionUsageStage {
    param([string]$Stage)
    $cache = [IO.Path]::GetFullPath((Join-Path $env:LOCALAPPDATA 'CodexSessionUsage\packages'))
    $target = [IO.Path]::GetFullPath($Stage)
    if ([IO.Path]::GetDirectoryName($target) -eq $cache -and [IO.Path]::GetFileName($target) -match '^[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $target -Force -Recurse -ErrorAction SilentlyContinue
    }
}
