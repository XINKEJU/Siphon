<#
.SYNOPSIS
    构建 Siphon for Windows 的 MSI 安装包。

.DESCRIPTION
    先以自包含（.NET 8 + Windows App SDK 自包含，unpackaged）方式发布主程序与浏览器网关，
    把 windows/tools/aria2 便携包一起打包，然后调用 WiX 生成 per-user MSI。

    依赖：.NET 8 SDK、WiX 5 全局工具（dotnet tool install --global wix --version 5.0.2），
    以及已安装的 WiX UI 扩展（wix extension add -g WixToolset.UI.wixext/5.0.2）。
    aria2 便携包需位于 windows/tools/aria2/aria2c.exe（不进 git）。

.PARAMETER Arch
    目标架构，默认 x64。

.PARAMETER Version
    产品版本号，默认 0.6.5，直接写进 MSI 的 ProductVersion。

.PARAMETER SkipPublish
    跳过 dotnet publish，直接复用 build/installer/app 中已就绪的文件。

.PARAMETER NoSlim
    跳过瘦身步骤，保留 Windows App SDK 自带的全部 AI/ML 与诊断组件（体积约多 50 MB）。

.EXAMPLE
    .\windows\installer\build-installer.ps1

.EXAMPLE
    .\windows\installer\build-installer.ps1 -Arch x64 -Version 0.6.2
#>
[CmdletBinding()]
param(
    [ValidateSet('x64', 'x86', 'arm64')]
    [string]$Arch = 'x64',

    [string]$Version = '0.6.5',

    [switch]$SkipPublish,

    # 跳过 publish 内的隐式 restore（离线环境 / 包已在本地缓存时使用）。
    [switch]$NoRestore,

    # 瘦身：删除自包含发布里带进来、但 Siphon 完全没用的 Windows App SDK 组件。
    [switch]$NoSlim,

    # F6：Authenticode 代码签名。二选一：
    #   -SignPfxPath  C:\path\codesign.pfx -SignPfxPassword '...'
    #   -SignThumbprint <证书指纹>（证书需在 CurrentUser\My）
    [string]$SignPfxPath = '',

    [string]$SignPfxPassword = '',

    [string]$SignThumbprint = '',

    [string]$TimestampUrl = 'http://timestamp.digicert.com',

    # 自签 / 内部证书场景：签名后 verify /pa 因根证书不受信任必然失败，
    # 加此开关降级为警告放行（仅限内部分发；正式发布必须去掉）。
    [switch]$AllowUntrustedRoot,

    # O6：MSI 之外再产出便携 zip（Siphon-Portable-<arch>-<ver>.zip）——
    # 同一份暂存目录 + portable.flag 标记，数据落在解压目录的 Data\ 下。
    # portable.flag 在 MSI 清单生成之后才写入，不会进入安装包。
    [switch]$PortableZip
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# CI 场景可用环境变量替代命令行凭据（避免密码进入命令行历史 / CI 日志）。
# 命令行参数优先：只有对应参数为空时才回退读环境变量。
if ($SignPfxPath -eq '' -and $env:SIPHON_SIGN_PFX) { $SignPfxPath = $env:SIPHON_SIGN_PFX }
if ($SignPfxPassword -eq '' -and $env:SIPHON_SIGN_PFX_PASSWORD) { $SignPfxPassword = $env:SIPHON_SIGN_PFX_PASSWORD }
if ($SignThumbprint -eq '' -and $env:SIPHON_SIGN_THUMBPRINT) { $SignThumbprint = $env:SIPHON_SIGN_THUMBPRINT }
if (-not $PSBoundParameters.ContainsKey('TimestampUrl') -and $env:SIPHON_SIGN_TIMESTAMP_URL) {
    $TimestampUrl = $env:SIPHON_SIGN_TIMESTAMP_URL
}

$installerDir = $PSScriptRoot
$windowsDir = Split-Path $installerDir -Parent
$repoRoot = Split-Path $windowsDir -Parent
$buildDir = Join-Path $repoRoot 'build\installer'
$stageDir = Join-Path $buildDir 'app'
$outputDir = Join-Path $buildDir 'output'
$harvestedWxs = Join-Path $buildDir 'Harvested.wxs'
$rid = switch ($Arch) {
    'x64' { 'win-x64' }
    'x86' { 'win-x86' }
    'arm64' { 'win-arm64' }
}

function Invoke-DotNet {
    param([string[]]$Arguments)
    Write-Host "> dotnet $($Arguments -join ' ')"
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet 执行失败，退出码 $LASTEXITCODE"
    }
}

# ---------------------------------------------------------------------------
# F6：Authenticode 签名
# ---------------------------------------------------------------------------
function Get-SignTool {
    $kitsRoot = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    if (-not (Test-Path $kitsRoot)) {
        return $null
    }

    $archDir = switch ($Arch) {
        'x86' { 'x86' }
        'arm64' { 'arm64' }
        default { 'x64' }
    }

    # 取版本号最大的 SDK 目录，避免硬编码 10.0.xxxxx。
    # bin 下还有 x86/x64/arm64 等非版本目录，必须先过滤，否则 [version]"x64" 抛错。
    $candidate = Get-ChildItem $kitsRoot -Directory |
        Where-Object { $_.Name -match '^\d+\.\d+\.\d+(\.\d+)?$' } |
        Sort-Object { [version]($_.Name) } -Descending |
        ForEach-Object { Join-Path $_.FullName "$archDir\signtool.exe" } |
        Where-Object { Test-Path $_ } |
        Select-Object -First 1

    return $candidate
}

$script:signEnabled = ($SignPfxPath -ne '') -or ($SignThumbprint -ne '')
$script:signTool = $null

if ($script:signEnabled) {
    if ($SignPfxPath -ne '' -and -not (Test-Path $SignPfxPath)) {
        throw "找不到代码签名证书：$SignPfxPath"
    }

    $script:signTool = Get-SignTool
    if (-not $script:signTool) {
        throw '找不到 signtool.exe。请安装 Windows SDK（Windows Kits\10\bin）。'
    }

    Write-Host "代码签名：启用（$($script:signTool)）"
} else {
    Write-Host '代码签名：未启用（未提供 -SignPfxPath / -SignThumbprint）。产出的 exe 与 MSI 不带签名。'
}

function Invoke-SignFile {
    param([string]$Path)

    if (-not $script:signEnabled) {
        return
    }

    if (-not (Test-Path $Path)) {
        throw "待签名文件不存在：$Path"
    }

    $arguments = @('sign', '/fd', 'SHA256', '/td', 'SHA256', '/tr', $TimestampUrl)
    if ($SignPfxPath -ne '') {
        $arguments += @('/f', $SignPfxPath)
        if ($SignPfxPassword -ne '') {
            $arguments += @('/p', $SignPfxPassword)
        }
    } else {
        $arguments += @('/sha1', $SignThumbprint, '/s', 'My')
    }

    $arguments += $Path
    Write-Host "> signtool $($arguments -join ' ')"
    & $script:signTool @arguments
    if ($LASTEXITCODE -ne 0) {
        throw "签名失败（$Path），退出码 $LASTEXITCODE"
    }

    # 签名后必须 verify，避免把「签了但无效」的产物发出去。
    & $script:signTool verify /pa /q $Path
    if ($LASTEXITCODE -ne 0) {
        if ($AllowUntrustedRoot) {
            Write-Warning ("签名链根证书不受信任（{0}）——自签/内部证书场景，已按 -AllowUntrustedRoot 放行；正式发布请改用 CA 签发的证书。" -f $Path)
        } else {
            throw "签名校验失败（$Path）。若使用自签名证书，请先把根证书导入「受信任的根证书颁发机构」，或临时加 -AllowUntrustedRoot。"
        }
    }
}

# ---------------------------------------------------------------------------
# 瘦身：删除自包含发布里带进来、但 Siphon 完全没有用到的组件。
#
# 只删「确认零引用」的文件，被保留组件静态引用的（WinUIEdit、WebView2、
# InteractiveExperiences、Widgets）一律不动：
#   - Microsoft.ui.xaml.dll 静态引用 WinUIEdit.dll（TextBox 底层），删了所有输入框失效；
#   - Microsoft.WinUI.dll / Siphon.dll 引用 WebView2.Core.Projection 与
#     InteractiveExperiences.Projection，删了 WinUI 类型解析可能失败。
#
# AI/ML 一组（onnxruntime / DirectML / Microsoft.Windows.AI.*）由
# Microsoft.WindowsAppSDK.AI 与 .ML 两个传递依赖带入，全项目无任何调用点；
# 诊断一组（createdump / mscordaccore / DiaSymReader / clretwrc）只在崩溃转储
# 与 ETW 追踪时加载，删掉不影响正常运行。
# ---------------------------------------------------------------------------
function Remove-UnusedPayload {
    param([Parameter(Mandatory)][string]$Root)

    $patterns = @(
        # AI / ML：Windows App SDK 1.8 的传递依赖，Siphon 无任何调用点。
        'onnxruntime.dll',
        'onnxruntime_providers_shared.dll',
        'DirectML.dll',
        'Microsoft.ML.OnnxRuntime.dll',
        'System.Numerics.Tensors.dll',
        'Microsoft.Windows.AI.*',
        # 崩溃转储 / 符号读取 / ETW：仅诊断路径加载。
        'createdump.exe',
        'mscordaccore.dll',
        'mscordaccore_amd64_amd64_*.dll',
        'mscordbi.dll',
        'Microsoft.DiaSymReader.Native.*.dll',
        'clretwrc.dll',
        'dbgshim.dll'
    )

    $freed = 0L
    $removed = 0
    foreach ($pattern in $patterns) {
        foreach ($file in @(Get-ChildItem -Path $Root -Filter $pattern -File -ErrorAction SilentlyContinue)) {
            $freed += $file.Length
            $removed++
            Remove-Item $file.FullName -Force
            Write-Host "  删除 $($file.Name)"
        }
    }

    Write-Host ('瘦身完成：删除 {0} 个文件，释放 {1:N1} MB' -f $removed, ($freed / 1MB))
}

if (-not $SkipPublish) {
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        throw '找不到 dotnet，请先安装 .NET 8 SDK。'
    }

    $aria2Exe = Join-Path $windowsDir 'tools\aria2\aria2c.exe'
    if (-not (Test-Path $aria2Exe)) {
        throw "缺少 aria2 便携包：$aria2Exe。请先把它放到 windows/tools/aria2/ 下。"
    }

    Remove-Item $stageDir -Recurse -Force -ErrorAction SilentlyContinue
    New-Item -ItemType Directory -Force $stageDir | Out-Null

    # 1) 主程序：.NET 自包含 + Windows App SDK 自包含，unpackaged。
    # -NoRestore：跳过 publish 的隐式 restore（离线环境 / 本地缓存已就绪时使用）。
    $publishArgs = @(
        'publish', (Join-Path $windowsDir 'src\Siphon.Windows\Siphon.Windows.csproj'),
        '-c', 'Release',
        '-r', $rid,
        '--self-contained', 'true',
        "-p:Platform=$Arch",
        '-p:WindowsAppSDKSelfContained=true',
        '-p:DebugType=None',
        '-p:DebugSymbols=false',
        '-o', $stageDir
    )
    if ($NoRestore) { $publishArgs += '--no-restore' }
    Invoke-DotNet $publishArgs

    # dotnet publish -o 不会复制 WinUI 的 PRI 资源；缺了它主程序启动即崩溃。
    # bin 下同时存在普通 build 与 win-x64 publish 两份 PRI，必须取最新的那份：
    # 否则 XAML 改了，安装包里仍是旧的 xbf，界面看起来没有任何变化。
    $pri = Get-ChildItem (Join-Path $windowsDir "src\Siphon.Windows\bin\$Arch\Release") -Recurse -Filter 'Siphon.pri' |
        Sort-Object LastWriteTime -Descending |
        Select-Object -First 1
    if ($null -eq $pri) {
        throw '未找到 Siphon.pri，WinUI 资源生成失败。'
    }
    Copy-Item $pri.FullName (Join-Path $stageDir 'Siphon.pri') -Force
    Write-Host "已补入 $($pri.FullName)"

    # 2) 浏览器网关：与主程序共用同一目录和运行时。
    $gatewayArgs = @(
        'publish', (Join-Path $windowsDir 'src\Siphon.BrowserHost\Siphon.BrowserHost.csproj'),
        '-c', 'Release',
        '-r', $rid,
        '--self-contained', 'true',
        '-p:DebugType=None',
        '-p:DebugSymbols=false',
        '-o', $stageDir
    )
    if ($NoRestore) { $gatewayArgs += '--no-restore' }
    Invoke-DotNet $gatewayArgs

    # 3) aria2 便携包：主程序会在 <安装目录>\tools\aria2 下查找。
    $aria2Stage = Join-Path $stageDir 'tools\aria2'
    New-Item -ItemType Directory -Force $aria2Stage | Out-Null
    Copy-Item (Join-Path $windowsDir 'tools\aria2\*') $aria2Stage -Recurse -Force
    Write-Host "已复制 aria2 便携包到 $aria2Stage"

    # 4) 界面文案：Localization 会在 <exe 目录>\Resources\i18n 找 TSV，
    #    不打包的话安装版回溯不到仓库目录，所有文案会退化成 category.all 这类资源键名。
    $i18nSource = Join-Path $windowsDir 'Resources\i18n'
    if (-not (Test-Path $i18nSource)) {
        throw "缺少界面文案目录：$i18nSource"
    }

    $i18nStage = Join-Path $stageDir 'Resources\i18n'
    New-Item -ItemType Directory -Force $i18nStage | Out-Null
    Copy-Item (Join-Path $i18nSource '*') $i18nStage -Recurse -Force
    $i18nCount = (Get-ChildItem $i18nStage -File | Measure-Object).Count
    Write-Host "已复制界面文案 $i18nCount 个文件到 $i18nStage"

    # 5) P1 帮助文档：HelpWindow 从 <exe 目录>\Resources\docs 读 docs/*.md 离线渲染。
    $docsSource = Join-Path $repoRoot 'docs'
    if (-not (Test-Path $docsSource)) {
        throw "缺少帮助文档目录：$docsSource"
    }

    $docsStage = Join-Path $stageDir 'Resources\docs'
    New-Item -ItemType Directory -Force $docsStage | Out-Null
    Copy-Item (Join-Path $docsSource '*.md') $docsStage -Force
    $docsCount = (Get-ChildItem $docsStage -File | Measure-Object).Count
    Write-Host "已复制帮助文档 $docsCount 篇到 $docsStage"
}

# 瘦身放在 publish 之后、WXS 清单生成之前：这样被删掉的文件不会进 MSI。
if (-not $NoSlim) {
    Remove-UnusedPayload -Root $stageDir
} else {
    Write-Host '瘦身：已跳过（-NoSlim）。'
}

if (-not (Test-Path (Join-Path $stageDir 'Siphon.exe'))) {
    throw "暂存目录不完整：$stageDir 中缺少 Siphon.exe。"
}
if (-not (Test-Path (Join-Path $stageDir 'tools\aria2\aria2c.exe'))) {
    throw "暂存目录缺少 tools\aria2\aria2c.exe。"
}

# 生成文件清单 WXS（每个文件一个 Component，GUID 由相对路径稳定派生）。
function New-HarvestedWxs {
    param(
        [Parameter(Mandatory)][string]$Root,
        [Parameter(Mandatory)][string]$OutFile
    )

    # 组件 GUID 必须按版本区分：只按相对路径做哈希时，不同版本的同一文件会得到相同 GUID，
    # 大版本升级时 Windows Installer 认为组件「已安装」而跳过文件复制，
    # 随后 RemoveExistingProducts 删掉旧文件 —— 结果升级完 Siphon.exe / Siphon.dll 直接消失。
    # 加入版本号做盐：同一版本重复构建结果稳定（可重复安装），跨版本则各自独立。
    $ComponentGuidSalt = "siphon-$($Version.ToLowerInvariant())"

    $rootFull = (Resolve-Path $Root).Path.TrimEnd('\')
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
    # 包含所有中间目录（例如 tools 与 tools\aria2），否则子目录不会出现在 Directory 树里。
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
            $hash = $md5.ComputeHash([System.Text.Encoding]::UTF8.GetBytes(($item.Relative.ToLowerInvariant() + '|' + $ComponentGuidSalt)))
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

    [System.IO.File]::WriteAllText($OutFile, $sb.ToString(), [System.Text.UTF8Encoding]::new($false))
    Write-Host "已生成文件清单：$OutFile（$($componentRefs.Count) 个文件）"
}

# F6：MSI 打包前先对可执行文件签名，确保安装后落盘的二进制带签名。
if ($script:signEnabled) {
    $signTargets = @()
    $signTargets += Get-ChildItem $stageDir -Filter '*.exe' -File | ForEach-Object { $_.FullName }
    foreach ($name in @('Siphon.dll', 'Siphon.Core.dll')) {
        $path = Join-Path $stageDir $name
        if (Test-Path $path) {
            $signTargets += $path
        }
    }

    Write-Host "待签名文件：$($signTargets.Count) 个"
    foreach ($target in $signTargets) {
        Invoke-SignFile -Path $target
    }
}

New-HarvestedWxs -Root $stageDir -OutFile $harvestedWxs

# 调用 WiX。
if (-not (Get-Command wix -ErrorAction SilentlyContinue)) {
    throw '找不到 wix。请先执行：dotnet tool install --global wix --version 5.0.2'
}

New-Item -ItemType Directory -Force $outputDir | Out-Null
$msiPath = Join-Path $outputDir "Siphon-$Version-$Arch.msi"

$wixArgs = @(
    'build',
    (Join-Path $installerDir 'Siphon.wxs'),
    (Join-Path $installerDir 'OptionsDlg.wxs'),
    $harvestedWxs,
    '-ext', 'WixToolset.UI.wixext',
    '-arch', $Arch,
    '-culture', 'zh-CN',
    '-d', "ProductVersion=$Version",
    '-d', "PublishDir=$stageDir",
    '-d', "NativeManifestPath=$(Join-Path $installerDir 'com.xinkeju.siphon.json')",
    '-d', "LicenseRtf=$(Join-Path $installerDir 'license.rtf')",
    '-o', $msiPath
)

Write-Host "> wix $($wixArgs -join ' ')"
& wix @wixArgs
if ($LASTEXITCODE -ne 0) {
    throw "wix build 失败，退出码 $LASTEXITCODE"
}

# F6：MSI 本身也要签名，否则用户双击时仍会看到未知发布者。
Invoke-SignFile -Path $msiPath

$hash = (Get-FileHash $msiPath -Algorithm SHA256).Hash
$sizeMb = (Get-Item $msiPath).Length / 1MB
Write-Host ''
Write-Host "MSI: $msiPath"
Write-Host ('大小: {0:N1} MB' -f $sizeMb)
Write-Host "SHA256: $hash"

# ---------------------------------------------------------------------------
# O6：便携 zip。MSI 清单已经 harvest 完，此时往暂存目录补 portable.flag
# 与说明文件不会混进安装包；数据根 = 解压目录下的 Data\。
# ---------------------------------------------------------------------------
if ($PortableZip) {
    Set-Content -Path (Join-Path $stageDir 'portable.flag') -Value '' -NoNewline -Encoding Ascii
    $readme = @'
Siphon 便携版（O6 portable）

用法：
  解压到任意可写目录（含 U 盘），双击 Siphon.exe 即可运行；无需安装。
  exe 旁的 portable.flag 是便携模式的开关标记——删掉它，数据目录会切回
  %LOCALAPPDATA%\Siphon（与安装版共用）。

数据位置：
  所有任务 / 配置 / 日志都存放在本目录的 Data\ 下；整个文件夹拷走即完成迁移。
  便携版与安装版可以并存，互不干扰（任务、配置、单实例完全独立）。

注意：
  - 自包含运行时已打包，目标机器无需安装 .NET；
  - aria2 引擎在 tools\aria2 下随包分发；
  - 浏览器扩展的「原生网关」注册表项仍指向解压时的绝对路径，
    换目录解压后请在设置 → 浏览器扩展里重新写一次网关。
'@
    Set-Content -Path (Join-Path $stageDir 'README-Portable.txt') -Value $readme -Encoding UTF8

    $zipPath = Join-Path $outputDir "Siphon-Portable-$Arch-$Version.zip"
    if (Test-Path $zipPath) {
        Remove-Item $zipPath -Force
    }
    Write-Host "> Compress-Archive $stageDir -> $zipPath"
    Compress-Archive -Path (Join-Path $stageDir '*') -DestinationPath $zipPath -CompressionLevel Optimal

    $zipHash = (Get-FileHash $zipPath -Algorithm SHA256).Hash
    $zipSizeMb = (Get-Item $zipPath).Length / 1MB
    Write-Host ''
    Write-Host "Portable ZIP: $zipPath"
    Write-Host ('大小: {0:N1} MB' -f $zipSizeMb)
    Write-Host "SHA256: $zipHash"
}

# 签名路径上 signtool verify 的退出码会残留到 $LASTEXITCODE；脚本自身判断失败靠
# throw，走到这里即成功。显式 exit 0，避免 powershell -File 把 1/2 透传给 CI。
exit 0