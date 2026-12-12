param(
    [ValidateSet('query','launch','status','stop','diagnose')]
    [string]$Action = 'query',
    [string]$ThreadId = $env:CODEX_THREAD_ID,
    [switch]$MainOnly
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'resolve-package.ps1')
$taskPluginRoot = Resolve-SessionUsagePackage -Root (Split-Path -Parent $PSScriptRoot) -PreferInstalled -AllowDownload:($Action -eq 'launch')
$taskExecutable = Join-Path $taskPluginRoot 'runtime\session-usage.exe'
if (-not (Test-Path -LiteralPath $taskExecutable -PathType Leaf)) {
    throw "未找到插件运行程序：$taskExecutable"
}
$taskArguments = @($Action)
if ($Action -eq 'query') {
    if ($ThreadId) { $taskArguments += @('--thread-id', $ThreadId) }
    if ($MainOnly) { $taskArguments += '--no-descendants' }
}
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
& $taskExecutable @taskArguments
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
