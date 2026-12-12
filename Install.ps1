[CmdletBinding()]
param([switch]$NoLaunch)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new()
. (Join-Path $PSScriptRoot 'scripts\resolve-package.ps1')
$packageRoot = Resolve-SessionUsagePackage -Root $PSScriptRoot -AllowDownload
$installedRoot = Join-Path $env:USERPROFILE 'plugins\session-model-usage'
try {
    $taskExecutable = Join-Path $packageRoot 'runtime\session-usage.exe'
    $taskInstalled = Join-Path $installedRoot '.codex-plugin\plugin.json'
    $taskAction = if ($packageRoot -ne $installedRoot -and (Test-Path -LiteralPath $taskInstalled)) { 'upgrade' } else { 'install' }
    & $taskExecutable $taskAction --source-root $packageRoot
    if ($LASTEXITCODE -ne 0) { throw '安装没有完成，请查看上面的具体原因。' }
} finally {
    if ($packageRoot -ne $PSScriptRoot) {
        Remove-SessionUsageStage (Split-Path -Parent (Split-Path -Parent $packageRoot))
    }
}
if (-not $NoLaunch) {
    $helper = Join-Path $installedRoot 'runtime\session-usage.exe'
    $state = & $helper launch | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0) { throw "安装已完成，启动失败。$($state.message)" }
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    while ([DateTime]::UtcNow -lt $deadline) {
        if ($state.frontend.healthy -and ($state.frontend.widget_visible -or $state.frontend.widget_display.reason -eq 'disabled')) { break }
        Start-Sleep -Milliseconds 500
        $state = & $helper status | ConvertFrom-Json
    }
    if (-not $state.frontend.healthy) {
        throw "已安装，但未确认额度组件启动。请检查 runtime\CodexUsageTray.exe 并运行 $helper diagnose。"
    }
    Write-Host '账号额度和会话用量已启动。点击系统托盘中的数字图标可打开额度概览。'
    if ($state.frontend.widget_visible) {
        Write-Host '任务栏额度条已显示。'
    } else {
        $reason = $state.frontend.widget_display.reason
        $hint = switch ($reason) {
            'disabled' { '可在额度概览的设置中开启任务栏数字条。' }
            'fullscreen' { '退出全屏后会自动恢复。' }
            'no_free_space' { '任务栏空间不足，可减少固定图标或调小数字条。' }
            'taskbar_hidden' { '请检查任务栏是否自动隐藏。' }
            default { '正在重试任务栏定位，可先使用系统托盘图标。' }
        }
        Write-Warning "任务栏数字条暂时隐藏（$reason）。$hint"
    }
}
