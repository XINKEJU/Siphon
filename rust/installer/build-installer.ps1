<#
.SYNOPSIS
    构建 Siphon Rust 的 MSI 安装包（per-user）。

.DESCRIPTION
    从本 workspace 编译真正的 Rust 二进制（siphon GUI / siphon-cli / siphon-nm），
    staging 后由 WiX 5 打包成 MSI。与 C# 版（windows/installer）完全隔离：
    独立 UpgradeCode、安装目录 SiphonRust、注册表键与快捷方式。

    更新公钥由 siphon-update/build.rs 自动从 keys/update-public-key.txt 烘焙。

    依赖：Rust 1.95+（siphon-ui 的 MSRV）、WiX 5 全局工具及 UI 扩展。

.PARAMETER Arch
    目标架构，默认 x64（对应 x86_64-pc-windows-msvc）。

.PARAMETER Version
    产品版本号，默认读 workspace Cargo.toml 的 version。

.PARAMETER SkipBuild
    跳过 cargo build，复用 build/rust-installer/app 中已就绪的二进制。

.EXAMPLE
    .\rust\installer\build-installer.ps1

.EXAMPLE
    .\rust\installer\build-installer.ps1 -Arch x64 -Version 0.1.0
#>
[CmdletBinding()]
param(
    [ValidateSet('x64', 'x86', 'arm64')]
    [string]$Arch = 'x64',

    [string]$Version = '',

    [switch]$SkipBuild
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$installerDir = $PSScriptRoot
$rustDir = Split-Path $installerDir -Parent
$repoRoot = Split-Path $rustDir -Parent

$targetTriple = switch ($Arch) {
    'x64'   { 'x86_64-pc-windows-msvc' }
    'x86'   { 'i686-pc-windows-msvc' }
    'arm64' { 'aarch64-pc-windows-msvc' }
}

# workspace 版本是唯一真源；命令行 -Version 可覆盖。
if ([string]::IsNullOrWhiteSpace($Version)) {
    $workspaceToml = Get-Content (Join-Path $rustDir 'Cargo.toml') -Raw
    if ($workspaceToml -match '(?m)^version\s*=\s*"([^"]+)"') {
        $Version = $Matches[1]
    } else {
        throw '无法从 rust/Cargo.toml 读取 version，请用 -Version 显式指定。'
    }
}

$buildDir = Join-Path $repoRoot 'build\rust-installer'
$stageDir = Join-Path $buildDir 'app'
$outputDir = Join-Path $buildDir 'output'
$harvestedWxs = Join-Path $buildDir 'Harvested.wxs'
$binDir = Join-Path $rustDir "target\$targetTriple\release"

Write-Host "产品版本: $Version   架构: $Arch ($targetTriple)"

if (-not $SkipBuild) {
    if (-not (Get-Command cargo -ErrorAction SilentlyContinue)) {
        throw '找不到 cargo，请先安装 Rust 工具链。'
    }

    Write-Host '==> 编译 release 二进制（siphon / siphon-cli / siphon-nm）'
    & cargo build --release --manifest-path (Join-Path $rustDir 'Cargo.toml') `
        --target $targetTriple `
        -p siphon-ui -p siphon-cli -p siphon-nm --bins
    if ($LASTEXITCODE -ne 0) {
        throw "cargo build 失败，退出码 $LASTEXITCODE"
    }

    Remove-Item $stageDir -Recurse -Force -ErrorAction SilentlyContinue
    New-Item -ItemType Directory -Force $stageDir | Out-Null

    foreach ($bin in @('siphon', 'siphon-cli', 'siphon-nm')) {
        $src = Join-Path $binDir "$bin.exe"
        if (-not (Test-Path $src)) {
            throw "缺少编译产物：$src"
        }
        Copy-Item $src (Join-Path $stageDir "$bin.exe") -Force
        Write-Host "  已暂存 $bin.exe"
    }
}

# -SkipBuild 时从 target 刷新 staging（staging 可能留着上一次的旧二进制）。
# 总是复制，确保出包用的是当前 target 里的最新文件。
New-Item -ItemType Directory -Force $stageDir | Out-Null
foreach ($bin in @('siphon', 'siphon-cli', 'siphon-nm')) {
    $src = Join-Path $binDir "$bin.exe"
    if (-not (Test-Path $src)) {
        throw "缺少编译产物：$src。请先不加 -SkipBuild 运行以编译。"
    }
    Copy-Item $src (Join-Path $stageDir "$bin.exe") -Force
    Write-Host "  已同步 $bin.exe"
}
if (-not (Test-Path (Join-Path $stageDir 'siphon.exe'))) {
    throw "暂存目录不完整：$stageDir 中缺少 siphon.exe。"
}

# ---------------------------------------------------------------------------
# 生成文件清单 WXS：每个文件一个 Component，GUID 由「相对路径 + 版本盐」派生。
# 加版本盐是为了跨版本升级时组件 GUID 变化，避免 InstallFiles 误判「已安装」
# 跳过复制、随后 RemoveExistingProducts 删掉旧文件。
# ---------------------------------------------------------------------------
$componentGuidSalt = "siphon-rust-$($Version.ToLowerInvariant())"
$rootFull = (Resolve-Path $stageDir).Path.TrimEnd('\')
$files = Get-ChildItem -Recurse -File $rootFull | Sort-Object FullName

$items = foreach ($file in $files) {
    $relative = $file.FullName.Substring($rootFull.Length).TrimStart('\')
    $relativeDir = Split-Path $relative -Parent
    if ($null -eq $relativeDir) { $relativeDir = '' }
    [pscustomobject]@{
        FullName    = $file.FullName
        Relative    = $relative
        RelativeDir = $relativeDir
    }
}

$dirIds = [ordered]@{}
$dirIdSeed = 0
$dirSet = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
foreach ($item in $items) {
    $current = $item.RelativeDir
    while (-not [string]::IsNullOrEmpty($current)) {
        [void]$dirSet.Add($current)
        $current = Split-Path $current -Parent
    }
}
$allDirs = @($dirSet | Sort-Object)
foreach ($dir in $allDirs) {
    $dirIdSeed++
    $dirIds[$dir] = 'dir{0:0000}' -f $dirIdSeed
}

$md5 = [System.Security.Cryptography.MD5]::Create()
$componentRefs = [System.Collections.Generic.List[string]]::new()
$sb = [System.Text.StringBuilder]::new()
$counter = @{ Value = 0 }

function Add-Components {
    param([string]$RelativeDir, [int]$Indent)

    $pad = ' ' * $Indent
    foreach ($item in ($items | Where-Object { $_.RelativeDir -eq $RelativeDir } | Sort-Object Relative)) {
        $counter.Value++
        $id = 'cmp{0:0000}' -f $counter.Value
        $hash = $md5.ComputeHash([System.Text.Encoding]::UTF8.GetBytes(
            ($item.Relative.ToLowerInvariant() + '|' + $script:componentGuidSalt)))
        $guid = ([guid]::new($hash)).ToString().ToUpperInvariant()
        $source = [System.Security.SecurityElement]::Escape($item.FullName)
        [void]$sb.AppendLine(('{0}<Component Id="{1}" Guid="{2}">' -f $pad, $id, $guid))
        [void]$sb.AppendLine(('{0}  <File Id="fil{1:0000}" Source="{2}" KeyPath="yes" />' -f $pad, $counter.Value, $source))
        [void]$sb.AppendLine(('{0}</Component>' -f $pad))
        $componentRefs.Add($id)
    }

    $children = $allDirs | Where-Object { (Split-Path $_ -Parent) -eq $RelativeDir } | Sort-Object
    foreach ($child in $children) {
        $leaf = [System.Security.SecurityElement]::Escape((Split-Path $child -Leaf))
        [void]$sb.AppendLine(('{0}<Directory Id="{1}" Name="{2}">' -f $pad, $dirIds[$child], $leaf))
        Add-Components -RelativeDir $child -Indent ($Indent + 2)
        [void]$sb.AppendLine(('{0}</Directory>' -f $pad))
    }
}

[void]$sb.AppendLine('<?xml version="1.0" encoding="utf-8"?>')
[void]$sb.AppendLine('<Wix xmlns="http://wixtoolset.org/schemas/v4/wxs">')
[void]$sb.AppendLine('  <Fragment>')
[void]$sb.AppendLine('    <DirectoryRef Id="INSTALLDIR">')
Add-Components -RelativeDir '' -Indent 6
[void]$sb.AppendLine('    </DirectoryRef>')
[void]$sb.AppendLine('    <ComponentGroup Id="AppFiles">')
foreach ($ref in $componentRefs) {
    [void]$sb.AppendLine(('      <ComponentRef Id="{0}" />' -f $ref))
}
[void]$sb.AppendLine('    </ComponentGroup>')
[void]$sb.AppendLine('  </Fragment>')
[void]$sb.AppendLine('</Wix>')

[System.IO.File]::WriteAllText($harvestedWxs, $sb.ToString(), [System.Text.UTF8Encoding]::new($false))
Write-Host "已生成文件清单：$harvestedWxs（$($componentRefs.Count) 个文件）"

if (-not (Get-Command wix -ErrorAction SilentlyContinue)) {
    throw '找不到 wix。请先执行：dotnet tool install --global wix --version 5.0.2'
}

New-Item -ItemType Directory -Force $outputDir | Out-Null
$msiPath = Join-Path $outputDir "SiphonRust-$Version-$Arch.msi"

$wixArgs = @(
    'build',
    (Join-Path $installerDir 'SiphonRust.wxs'),
    $harvestedWxs,
    '-ext', 'WixToolset.UI.wixext',
    '-arch', $Arch,
    '-culture', 'zh-CN',
    '-d', "ProductVersion=$Version",
    '-d', "InstallerDir=$installerDir",
    '-o', $msiPath
)

Write-Host "> wix $($wixArgs -join ' ')"
& wix @wixArgs
if ($LASTEXITCODE -ne 0) {
    throw "wix build 失败，退出码 $LASTEXITCODE"
}

$hash = (Get-FileHash $msiPath -Algorithm SHA256).Hash
$sizeMb = (Get-Item $msiPath).Length / 1MB
Write-Host ''
Write-Host "MSI: $msiPath"
Write-Host ('大小: {0:N1} MB' -f $sizeMb)
Write-Host "SHA256: $hash"
