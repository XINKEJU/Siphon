param(
    [Parameter(Mandatory = $true)]
    [string]$ExtensionId,

    [ValidateSet('all', 'chrome', 'edge')]
    [string]$Browser = 'all',

    [string]$GatewayPath = '',

    [switch]$Unregister
)

$ErrorActionPreference = 'Stop'
$hostName = 'com.xinkeju.siphon'
$supportDir = Join-Path $env:LOCALAPPDATA 'Siphon\native-messaging'
$manifestPath = Join-Path $supportDir "$hostName.json"

if ($Unregister) {
    foreach ($root in @(
            'HKCU:\Software\Google\Chrome\NativeMessagingHosts',
            'HKCU:\Software\Microsoft\Edge\NativeMessagingHosts')) {
        $key = Join-Path $root $hostName
        if (Test-Path $key) {
            Remove-Item $key -Recurse -Force
            Write-Host "Removed $key"
        }
    }

    if (Test-Path $manifestPath) {
        Remove-Item $manifestPath -Force
        Write-Host "Removed $manifestPath"
    }

    exit 0
}

if ([string]::IsNullOrWhiteSpace($GatewayPath)) {
    $candidates = @(
        (Join-Path $PSScriptRoot '..\src\Siphon.BrowserHost\bin\Debug\net8.0\Siphon.BrowserHost.exe'),
        (Join-Path $PSScriptRoot '..\src\Siphon.BrowserHost\bin\x64\Debug\net8.0\Siphon.BrowserHost.exe')
    )
    $GatewayPath = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
}

if ([string]::IsNullOrWhiteSpace($GatewayPath) -or -not (Test-Path $GatewayPath)) {
    throw "找不到 Siphon.BrowserHost.exe；请先编译，或用 -GatewayPath 指定路径。"
}

$GatewayPath = (Resolve-Path $GatewayPath).Path
New-Item -ItemType Directory -Force $supportDir | Out-Null

$manifest = [ordered]@{
    name            = $hostName
    description     = 'Siphon browser download gateway'
    path            = $GatewayPath
    type            = 'stdio'
    allowed_origins = @("chrome-extension://$ExtensionId/")
}

$manifest | ConvertTo-Json -Depth 4 | Set-Content -Path $manifestPath -Encoding UTF8
Write-Host "Wrote $manifestPath"

$roots = @()
if ($Browser -in @('all', 'chrome')) {
    $roots += 'HKCU:\Software\Google\Chrome\NativeMessagingHosts'
}
if ($Browser -in @('all', 'edge')) {
    $roots += 'HKCU:\Software\Microsoft\Edge\NativeMessagingHosts'
}

foreach ($root in $roots) {
    New-Item -Path $root -Force | Out-Null
    $key = Join-Path $root $hostName
    New-Item -Path $key -Force | Out-Null
    Set-Item -Path $key -Value $manifestPath
    Write-Host "Registered $key -> $manifestPath"
}

Write-Host "完成。重启浏览器后，扩展即可通过 $hostName 调用 Siphon。"