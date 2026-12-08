param(
    # 扩展源码与 macOS 共用同一份（macos/Resources/BrowserExtension）：它带 manifest.json 的 key
    # （固定 Chromium 扩展 ID）、downloads 接管与 nativeMessaging 权限。
    # 旧的 windows/browser-extension 分支缺这三样，装上也无法接管下载，已移除。
    [string]$ExtensionDir = (Join-Path $PSScriptRoot '..\..\macos\Resources\BrowserExtension'),
    [string]$OutputDir = (Join-Path $env:LOCALAPPDATA 'Siphon\BrowserExtensions'),
    [switch]$NoXpi
)

# 应用启动时会自动做同样的同步（BrowserExtensionInstaller.Prepare），本脚本用于手动重做。

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

if (-not (Test-Path $ExtensionDir)) {
    throw "Extension source not found: $ExtensionDir"
}

$extensionDir = (Resolve-Path $ExtensionDir).Path
$chromiumDir = Join-Path $OutputDir 'Chromium'
$firefoxDir = Join-Path $OutputDir 'Firefox'
$xpiPath = Join-Path $OutputDir 'SiphonExtension.xpi'

# Copy over an existing install in place. Because locale files outnumber the safe
# bulk-delete threshold, stale files are left untouched instead of wiping the tree.
foreach ($target in @($chromiumDir, $firefoxDir)) {
    New-Item -ItemType Directory -Force $target | Out-Null
}

$chromiumFiles = Get-ChildItem -Path $extensionDir -Force | Where-Object { $_.Name -ne 'manifest-firefox.json' }
foreach ($file in $chromiumFiles) {
    Copy-Item -LiteralPath $file.FullName -Destination $chromiumDir -Recurse -Force
}

$firefoxFiles = Get-ChildItem -Path $extensionDir -Force | Where-Object {
    $_.Name -notin @('manifest.json', 'manifest-firefox.json')
}
foreach ($file in $firefoxFiles) {
    Copy-Item -LiteralPath $file.FullName -Destination $firefoxDir -Recurse -Force
}
Copy-Item -LiteralPath (Join-Path $extensionDir 'manifest-firefox.json') `
    -Destination (Join-Path $firefoxDir 'manifest.json') -Force
Copy-Item -LiteralPath (Join-Path $extensionDir 'manifest-firefox.json') `
    -Destination (Join-Path $firefoxDir 'manifest-firefox.json') -Force

$chromiumCount = @(Get-ChildItem $chromiumDir -File -Recurse).Count
$firefoxCount = @(Get-ChildItem $firefoxDir -File -Recurse).Count
$localeCount = @(Get-ChildItem (Join-Path $firefoxDir '_locales') -Directory).Count

Write-Host "Chromium extension: $chromiumDir ($chromiumCount files)"
Write-Host "Firefox extension: $firefoxDir ($firefoxCount files, $localeCount locales)"

if (-not $NoXpi) {
    if (Test-Path $xpiPath) {
        Remove-Item $xpiPath -Force
    }
    $zipPath = Join-Path $OutputDir 'SiphonExtension.zip'
    if (Test-Path $zipPath) {
        Remove-Item -LiteralPath $zipPath -Force
    }

    Compress-Archive -Path (Join-Path $firefoxDir '*') -DestinationPath $zipPath -Force
    Move-Item -LiteralPath $zipPath -Destination $xpiPath -Force
    Write-Host "Firefox XPI: $xpiPath"
}
