param(
    [Parameter(Mandatory = $true)]
    [string]$ExtensionId,

    [ValidateSet('all', 'chrome', 'edge', 'brave', 'chromium', 'vivaldi', 'opera',
        'firefox', 'zen', 'librewolf', 'waterfox')]
    [string]$Browser = 'all',

    [string]$GatewayPath = '',

    # Gecko-based browsers use an extension ID, not a chrome-extension:// origin.
    [string]$FirefoxExtensionId = 'siphon-connector@inkeju.com',

    [switch]$Unregister
)

$ErrorActionPreference = 'Stop'
$hostName = 'com.xinkeju.siphon'
$supportDir = Join-Path $env:LOCALAPPDATA 'Siphon\native-messaging'
$manifestPath = Join-Path $supportDir "$hostName.json"
$firefoxManifestPath = Join-Path $supportDir "$hostName.firefox.json"

# D4: HKCU native messaging host keys for 10 browsers. Brave shares the Chrome key;
# Gecko forks get their own key plus the Mozilla key (some forks only read Mozilla).
$allRoots = [ordered]@{
    chrome    = @('HKCU:\Software\Google\Chrome\NativeMessagingHosts')
    brave     = @('HKCU:\Software\Google\Chrome\NativeMessagingHosts')
    edge      = @('HKCU:\Software\Microsoft\Edge\NativeMessagingHosts')
    chromium  = @('HKCU:\Software\Chromium\NativeMessagingHosts')
    vivaldi   = @('HKCU:\Software\Vivaldi\NativeMessagingHosts')
    opera     = @('HKCU:\Software\Opera Software\NativeMessagingHosts')
    firefox   = @('HKCU:\Software\Mozilla\NativeMessagingHosts')
    zen       = @('HKCU:\Software\Zen\NativeMessagingHosts', 'HKCU:\Software\Mozilla\NativeMessagingHosts')
    librewolf = @('HKCU:\Software\LibreWolf\NativeMessagingHosts', 'HKCU:\Software\Mozilla\NativeMessagingHosts')
    waterfox  = @('HKCU:\Software\Waterfox\NativeMessagingHosts', 'HKCU:\Software\Mozilla\NativeMessagingHosts')
}

$selected = if ($Browser -eq 'all') { @($allRoots.Keys) } else { @($Browser) }

if ($Unregister) {
    foreach ($browser in $selected) {
        foreach ($root in $allRoots[$browser]) {
            $key = Join-Path $root $hostName
            if (Test-Path $key) {
                Remove-Item -LiteralPath $key -Recurse -Force
                Write-Host "Removed $key"
            }
        }
    }

    foreach ($path in @($manifestPath, $firefoxManifestPath)) {
        if (Test-Path $path) {
            Remove-Item -LiteralPath $path -Force
            Write-Host "Removed $path"
        }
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
    throw "Siphon.BrowserHost.exe not found. Build first or pass -GatewayPath."
}

$GatewayPath = (Resolve-Path $GatewayPath).Path
New-Item -ItemType Directory -Force $supportDir | Out-Null

$common = [ordered]@{
    name        = $hostName
    description = 'Siphon browser download gateway'
    path        = $GatewayPath
    type        = 'stdio'
}

$chromiumManifest = [ordered]@{}
foreach ($entry in $common.GetEnumerator()) { $chromiumManifest[$entry.Key] = $entry.Value }
$chromiumManifest['allowed_origins'] = @("chrome-extension://$ExtensionId/")
$chromiumManifest | ConvertTo-Json -Depth 4 | Set-Content -Path $manifestPath -Encoding UTF8
Write-Host "Wrote $manifestPath"

$firefoxManifest = [ordered]@{}
foreach ($entry in $common.GetEnumerator()) { $firefoxManifest[$entry.Key] = $entry.Value }
$firefoxManifest['allowed_extensions'] = @($FirefoxExtensionId)
$firefoxManifest | ConvertTo-Json -Depth 4 | Set-Content -Path $firefoxManifestPath -Encoding UTF8
Write-Host "Wrote $firefoxManifestPath"

foreach ($browser in $selected) {
    foreach ($root in $allRoots[$browser]) {
        New-Item -Path $root -Force | Out-Null
        $key = Join-Path $root $hostName
        New-Item -Path $key -Force | Out-Null
        $isGecko = $browser -in @('firefox', 'zen', 'librewolf', 'waterfox')
        $value = if ($isGecko) { $firefoxManifestPath } else { $manifestPath }
        Set-Item -Path $key -Value $value
        Write-Host "Registered $browser -> $key"
    }
}

Write-Host "Done. Restart browsers to pick up the native messaging host."
