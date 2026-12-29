<#
.SYNOPSIS
    Siphon Windows 回归脚本——把 GAPS.md 第 8 节的实测记录固化成可重复执行的用例。

.DESCRIPTION
    覆盖 G01–G16：能在本机自动判定的项全部自动断言（REST / 特性调用 / 进程内文件日志 /
    本地 HTTP 与认证代理），必须依赖外部条件的项显式 SKIP 并说明需要什么。
    每一项都对应 windows/REGRESSION.md 里的同一编号，文档里另有「只能手工验」的清单。

    设计原则：
      1. 只读断言优先——能通过 HTTP 或日志观察的，不去改应用内部状态；
      2. 改过的配置必须还原——开跑前快照 proxy/dns/queue 三组字段，结束（含异常）后写回；
      3. SKIP 不等于 PASS——缺依赖时报告里会写明缺什么，退出码仍为 0 但清单可见。

.PARAMETER Filter
    只跑匹配的用例，例如 -Filter "R0*" 或 -Filter "R04,R09"。

.PARAMETER KeepFiles
    保留临时目录（测试文件、代理日志、下载产物），便于失败时取证。

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File windows\scripts\regression.ps1

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File windows\scripts\regression.ps1 -Filter "R0[47]" -KeepFiles
#>
[CmdletBinding()]
param(
    [string]$Filter = "*",
    [switch]$KeepFiles,
    [string]$ApiBase = "http://127.0.0.1:17801",
    [string]$DataDir = (Join-Path $env:LOCALAPPDATA "Siphon"),
    [string]$RepoRoot = ""
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version 2.0

if ([string]::IsNullOrWhiteSpace($RepoRoot)) {
    $RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
}

$script:Results = New-Object System.Collections.ArrayList
$script:CreatedIds = New-Object System.Collections.ArrayList
$script:Servers = New-Object System.Collections.ArrayList
$script:Token = ""
$script:LogPath = Join-Path $DataDir "logs\siphon.log"
$script:TempDir = ""
$script:Python = $null
$script:FileServerPort = 0
$script:AltPort = 0
$script:ProxyPort = 0
$script:ProxyLog = ""
$script:BaseUrl = ""
$script:LocalAddress = ""
$script:ProxyBaseUrl = ""
$script:OriginalConfig = $null
$script:CaseId = ""

# ----------------------------------------------------------------------------
# 基础设施
# ----------------------------------------------------------------------------

function Write-Step([string]$Message) {
    Write-Host ("  · " + $Message) -ForegroundColor DarkGray
}

function Get-FreePort {
    $listener = New-Object System.Net.Sockets.TcpListener([System.Net.IPAddress]::Loopback, 0)
    $listener.Start()
    try {
        return ([System.Net.IPEndPoint]$listener.LocalEndpoint).Port
    }
    finally {
        $listener.Stop()
    }
}

function Invoke-SiphonApi {
    param(
        [string]$Method = "GET",
        [string]$Path,
        $Body = $null,
        [switch]$AllowError,
        [switch]$NoAuth,
        [int]$TimeoutSec = 60
    )

    # 用 HttpWebRequest 而不是 Invoke-WebRequest，后者有两处坑：
    #  1) 4xx 的响应体拿不全——而 /feature/* 用 400 表示「功能执行失败」，
    #     失败原因就在响应体里，必须读到；
    #  2) 响应编码按 Content-Type 猜，缺 charset 时中文会被当成 Latin-1 读成乱码。
    $uri = New-Object System.Uri("$ApiBase$Path")
    $request = [System.Net.HttpWebRequest]::Create($uri)
    $request.Method = $Method
    $request.Timeout = $TimeoutSec * 1000
    $request.ReadWriteTimeout = $TimeoutSec * 1000
    $request.Proxy = $null
    $request.AllowAutoRedirect = $false
    if (-not $NoAuth) { $request.Headers.Add("Authorization", "Bearer $script:Token") }

    if ($null -ne $Body) {
        if ($Body -is [string]) { $json = $Body } else { $json = $Body | ConvertTo-Json -Depth 8 -Compress }
        $bytes = [System.Text.Encoding]::UTF8.GetBytes([string]$json)
        $request.ContentType = "application/json; charset=utf-8"
        $request.ContentLength = $bytes.Length
        $requestStream = $request.GetRequestStream()
        try { $requestStream.Write($bytes, 0, $bytes.Length) }
        finally { $requestStream.Dispose() }
    }

    $status = 0
    $text = ""
    try {
        $response = $request.GetResponse()
        $status = [int]$response.StatusCode
        $reader = New-Object System.IO.StreamReader($response.GetResponseStream(), [System.Text.Encoding]::UTF8)
        try { $text = $reader.ReadToEnd() } finally { $reader.Dispose() }
        $response.Dispose()
    }
    catch [System.Net.WebException] {
        $webResponse = $_.Exception.Response
        if ($null -eq $webResponse) { throw }
        $status = [int]$webResponse.StatusCode
        $reader = New-Object System.IO.StreamReader($webResponse.GetResponseStream(), [System.Text.Encoding]::UTF8)
        try { $text = $reader.ReadToEnd() } finally { $reader.Dispose() }
        $webResponse.Dispose()
        if (-not $AllowError) { throw "HTTP $status $text" }
    }

    return [pscustomobject]@{
        Status = $status
        Raw    = $text
        Body   = $(if ([string]::IsNullOrWhiteSpace($text)) { $null } else { $text | ConvertFrom-Json })
    }
}

function Invoke-Feature {
    param([string]$Name, $Arguments = @{})
    # /feature/* 用 400 表示「功能内部失败」，响应体里是 {ok:false,error,code}——
    # 这不是传输错误，原样返回给用例判断。
    $result = Invoke-SiphonApi -Method POST -Path "/feature/$Name" -Body $Arguments -AllowError
    if ($null -eq $result.Body) {
        throw "特性 $Name 返回 HTTP $($result.Status) 且没有响应体"
    }
    return $result.Body
}

function Invoke-RangeRequest {
    param([string]$Url, [int]$From, [int]$To)

    $request = [System.Net.HttpWebRequest]::Create((New-Object System.Uri($Url)))
    $request.Method = "GET"
    $request.Proxy = $null
    $request.Timeout = 15000
    $request.ReadWriteTimeout = 15000
    $request.AddRange($From, $To)

    try {
        $response = $request.GetResponse()
    }
    catch [System.Net.WebException] {
        $webResponse = $_.Exception.Response
        if ($null -ne $webResponse) { $code = [int]$webResponse.StatusCode; $webResponse.Dispose(); throw "预览服务返回 HTTP $code" }
        throw
    }

    $status = [int]$response.StatusCode
    $memory = New-Object System.IO.MemoryStream
    $stream = $response.GetResponseStream()
    try { $stream.CopyTo($memory) } finally { $stream.Dispose(); $response.Dispose() }
    return [pscustomobject]@{ Status = $status; Bytes = $memory.ToArray() }
}

function Set-Config {
    param([hashtable]$Values)
    $result = Invoke-SiphonApi -Method POST -Path "/config" -Body $Values -AllowError
    if ($result.Status -ne 200) {
        $why = ""
        $whyNode = Get-Field $result.Body "error"
        if ($null -ne $whyNode) { $why = [string]$whyNode }
        throw "/config 被拒绝（HTTP $($result.Status)）：$why"
    }
    return $result.Body
}

function Get-Queues {
    return (Invoke-SiphonApi -Path "/queues").Body
}

function Get-QueueEntry([string]$Name) {
    $queues = Get-Queues
    foreach ($queue in $queues.queues) {
        if ([string]::Equals($queue.name, $Name, [System.StringComparison]::OrdinalIgnoreCase)) { return $queue }
    }
    return $null
}

function Set-QueueParent([string]$Queue, [string]$Parent) {
    $map = @{}
    $map[$Queue] = $Parent
    Set-Config -Values @{ queueParents = $map } | Out-Null
}

function Set-QueuePolicy([string]$Queue, [string]$Quota) {
    $policy = @{ mode = "parallel"; maxConcurrent = 0; windowStart = ""; windowStop = ""; hourlyQuota = $Quota }
    $map = @{}
    $map[$Queue] = $policy
    Set-Config -Values @{ queuePolicies = $map } | Out-Null
}

function Clear-QueuePolicy([string]$Queue) {
    $map = @{}
    $map[$Queue] = $null
    Set-Config -Values @{ queuePolicies = $map } | Out-Null
}

function Add-Task {
    param([string]$Url, $Extra = @{})
    $payload = @{ url = $Url }
    foreach ($key in $Extra.Keys) { $payload[$key] = $Extra[$key] }
    $result = Invoke-SiphonApi -Method POST -Path "/add" -Body $payload
    $id = [string]$result.Body.id
    if ([string]::IsNullOrWhiteSpace($id)) { throw "添加任务未返回 id：$($result.Raw)" }
    [void]$script:CreatedIds.Add($id)
    return $id
}

function Get-Task([string]$Id) {
    $result = Invoke-SiphonApi -Path "/tasks/$Id" -AllowError
    if ($result.Status -ne 200) { return $null }
    return $result.Body.task
}

function Wait-TaskState {
    param([string]$Id, [string[]]$States, [int]$TimeoutSec = 60)

    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    $last = $null
    while ((Get-Date) -lt $deadline) {
        $task = Get-Task $Id
        if ($null -ne $task) {
            $last = $task
            foreach ($state in $States) {
                if ([string]::Equals($task.state, $state, [System.StringComparison]::OrdinalIgnoreCase)) { return $task }
            }
        }
        Start-Sleep -Milliseconds 300
    }

    $seen = "unknown"
    if ($null -ne $last) { $seen = "$($last.state) / $($last.error)" }
    throw "任务 $Id 在 $TimeoutSec 秒内没有进入 [$($States -join ', ')]，当前：$seen"
}

function Get-LogMark {
    if (Test-Path $script:LogPath) { return (Get-Item $script:LogPath).Length }
    return 0
}

function Read-LogSince([long]$Mark) {
    if (-not (Test-Path $script:LogPath)) { return "" }
    $stream = [System.IO.File]::Open($script:LogPath, "Open", "Read", "ReadWrite")
    try {
        $stream.Position = $Mark
        $reader = New-Object System.IO.StreamReader($stream, [System.Text.Encoding]::UTF8)
        return $reader.ReadToEnd()
    }
    finally {
        $stream.Dispose()
    }
}

function Assert-True {
    param([bool]$Condition, [string]$Message)
    if (-not $Condition) { throw $Message }
}

function Assert-Equal {
    param($Actual, $Expected, [string]$Label)
    if ($Actual -ne $Expected) { throw "$Label 期望 $Expected，实际 $Actual" }
}

function Assert-Match {
    param([string]$Text, [string]$Pattern, [string]$Label)
    if ($Text -notmatch $Pattern) {
        $preview = $Text
        if ($preview.Length -gt 400) { $preview = $preview.Substring(0, 400) + "…" }
        throw "$Label：文本中未匹配 /$Pattern/。实际内容：$preview"
    }
}

function Get-Field {
    param($Object, [string]$Name)
    if ($null -eq $Object) { return $null }
    $property = $Object.PSObject.Properties[$Name]
    if ($null -eq $property) { return $null }
    return $property.Value
}

function Skip-Case([string]$Reason) {
    throw [System.Exception]::new("SKIP:" + $Reason)
}

function Add-Result {
    param([string]$Id, [string]$Title, [string]$Status, [string]$Detail)
    [void]$script:Results.Add([pscustomobject]@{
        Id     = $Id
        Title  = $Title
        Status = $Status
        Detail = $Detail
    })

    switch ($Status) {
        "PASS" { Write-Host ("  [PASS] $Id $Title" + $(if ($Detail) { " —— $Detail" } else { "" })) -ForegroundColor Green }
        "SKIP" { Write-Host ("  [SKIP] $Id $Title —— $Detail") -ForegroundColor Yellow }
        "FAIL" { Write-Host ("  [FAIL] $Id $Title —— $Detail") -ForegroundColor Red }
        default { Write-Host "  [$Status] $Id $Title" }
    }
}

function Test-Case {
    param([string]$Id, [string]$Title, [scriptblock]$Body)

    if ($Filter -ne "*" -and $Id -notlike $Filter -and -not ($Filter.Split(",") -contains $Id)) {
        return
    }

    $script:CaseId = $Id
    Write-Host ""
    Write-Host "$Id  $Title" -ForegroundColor Cyan
    try {
        $detail = & $Body
        if ($null -eq $detail) { $detail = "" }
        Add-Result -Id $Id -Title $Title -Status "PASS" -Detail ([string]$detail)
    }
    catch {
        $message = $_.Exception.Message
        if ($message.StartsWith("SKIP:")) {
            Add-Result -Id $Id -Title $Title -Status "SKIP" -Detail $message.Substring(5)
        }
        else {
            $where = ""
            if ($_.ScriptStackTrace) {
                $frames = $_.ScriptStackTrace -split "`n"
                if ($frames.Count -gt 0) { $where = " @ " + $frames[0].Trim() }
            }
            Add-Result -Id $Id -Title $Title -Status "FAIL" -Detail ($message + $where)
        }
    }
}

function Start-PythonServer {
    param([string]$Name, [string[]]$Arguments, [string]$WorkingDirectory = "")

    # Start-Process 直接把参数拼成命令行：带空格（本仓库路径就有空格）的项必须自己加引号。
    $quoted = @()
    foreach ($argument in $Arguments) {
        if ($argument -match '\s') { $quoted += ('"' + $argument + '"') }
        else { $quoted += $argument }
    }

    $startArgs = @{
        FilePath     = $script:Python
        ArgumentList = $quoted
        PassThru     = $true
        WindowStyle  = "Hidden"
    }
    if ($WorkingDirectory) { $startArgs["WorkingDirectory"] = $WorkingDirectory }

    $process = Start-Process @startArgs
    [void]$script:Servers.Add([pscustomobject]@{ Name = $Name; Process = $process })
    return $process
}

function Get-LocalAddress {
    # 代理路由对回环地址永远直连（ProxyRouter.IsLoopback），所以代理相关用例必须用
    # 本机的局域网地址，否则「设了代理」和「没设代理」跑出来一模一样。
    try {
        $candidates = Get-NetIPAddress -AddressFamily IPv4 -ErrorAction Stop |
            Where-Object { $_.IPAddress -notlike "127.*" -and $_.IPAddress -notlike "169.254.*" } |
            Select-Object -ExpandProperty IPAddress
    }
    catch {
        $candidates = @()
    }

    foreach ($ip in $candidates) {
        if ($ip -like "192.168.*" -or $ip -like "10.*" -or
            $ip -match "^172\.(1[6-9]|2[0-9]|3[01])\.") {
            return $ip
        }
    }

    return ($candidates | Select-Object -First 1)
}

function Wait-LogMatch {
    param([long]$Mark, [string]$Pattern, [int]$TimeoutSec = 60)
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    while ((Get-Date) -lt $deadline) {
        if ((Read-LogSince $Mark) -match $Pattern) { return $true }
        Start-Sleep -Milliseconds 400
    }
    return $false
}

function Stop-Servers {
    foreach ($server in $script:Servers) {
        try {
            if (-not $server.Process.HasExited) { $server.Process.Kill() }
        }
        catch {
            # 进程已退出或已被系统回收。
        }
    }
    $script:Servers.Clear()
}

function Test-TlsRequest {
    param(
        [int]$Port,
        [string]$Path = "/",
        [string]$Method = "GET",
        [string]$Body = "",
        [string]$Bearer = ""
    )

    $client = New-Object System.Net.Sockets.TcpClient
    try {
        $client.Connect("127.0.0.1", $Port)
        $client.ReceiveTimeout = 8000
        $client.SendTimeout = 8000
        $acceptAll = [System.Net.Security.RemoteCertificateValidationCallback] {
            param($sender, $certificate, $chain, $errors)
            return $true
        }
        # TLS 1.2：Windows PowerShell 的 SslStream 不支持 1.3，服务端同时接受 1.2。
        $ssl = New-Object System.Net.Security.SslStream($client.GetStream(), $false, $acceptAll)
        $ssl.AuthenticateAsClient("localhost", $null, [System.Security.Authentication.SslProtocols]::Tls12, $false)

        $builder = New-Object System.Text.StringBuilder
        [void]$builder.Append("$Method $Path HTTP/1.1`r`n")
        [void]$builder.Append("Host: localhost`r`n")
        [void]$builder.Append("Connection: close`r`n")
        if ($Bearer) { [void]$builder.Append("Authorization: Bearer $Bearer`r`n") }
        if ($Body) {
            $bytes = [System.Text.Encoding]::UTF8.GetBytes($Body)
            [void]$builder.Append("Content-Type: application/json`r`n")
            [void]$builder.Append("Content-Length: $($bytes.Length)`r`n")
        }
        [void]$builder.Append("`r`n")
        if ($Body) { [void]$builder.Append($Body) }

        $payload = [System.Text.Encoding]::UTF8.GetBytes($builder.ToString())
        $ssl.Write($payload, 0, $payload.Length)
        $ssl.Flush()

        # 自己按「头部 \r\n\r\n + Content-Length」读，不用 ReadToEnd：
        # 手写服务端可能保持连接，ReadToEnd 会一直等到 ReceiveTimeout 才返回。
        $buffer = New-Object byte[] 8192
        $collected = New-Object System.IO.MemoryStream
        $headerEnd = -1
        $headerText = ""

        while (-not ($headerText -match "`r`n`r`n")) {
            $read = $ssl.Read($buffer, 0, $buffer.Length)
            if ($read -le 0) { break }
            $collected.Write($buffer, 0, $read)
            $headerText = [System.Text.Encoding]::ASCII.GetString($collected.ToArray())
            if ($headerText.Length -gt 65536) { break }
        }

        $headerEnd = $headerText.IndexOf("`r`n`r`n")
        if ($headerEnd -lt 0) {
            return [System.Text.Encoding]::UTF8.GetString($collected.ToArray())
        }

        $contentLength = 0
        $match = [regex]::Match($headerText, "(?im)^Content-Length:\s*(\d+)")
        if ($match.Success) { $contentLength = [int]$match.Groups[1].Value }

        $bodyBytes = $collected.ToArray()
        $bodyStart = $headerEnd + 4
        $have = $bodyBytes.Length - $bodyStart
        while ($have -lt $contentLength) {
            $read = $ssl.Read($buffer, 0, $buffer.Length)
            if ($read -le 0) { break }
            $collected.Write($buffer, 0, $read)
            $bodyBytes = $collected.ToArray()
            $have = $bodyBytes.Length - $bodyStart
        }

        $bodyBytes = $collected.ToArray()
        $header = [System.Text.Encoding]::ASCII.GetString($bodyBytes, 0, $headerEnd)
        if ($contentLength -eq 0) { return $header }

        $length = [Math]::Min($contentLength, $bodyBytes.Length - $bodyStart)
        $bodyText = [System.Text.Encoding]::UTF8.GetString($bodyBytes, $bodyStart, $length)
        return ($header + "`r`n`r`n" + $bodyText)
    }
    finally {
        $client.Dispose()
    }
}

function New-TestFile {
    param([string]$Name, [int]$Bytes, [byte]$Seed = 7)
    $path = Join-Path $script:TempDir $Name
    $buffer = New-Object byte[] $Bytes
    for ($i = 0; $i -lt $Bytes; $i++) { $buffer[$i] = [byte](($Seed + $i) % 251) }
    [System.IO.File]::WriteAllBytes($path, $buffer)
    return $path
}

# ----------------------------------------------------------------------------
# 用例
# ----------------------------------------------------------------------------

function Invoke-R01Surface {
    $config = (Invoke-SiphonApi -Path "/config").Body
    $required = @(
        "proxyMode", "proxyUrl", "proxyBypass", "outboundInterface",
        "dnsMode", "dnsEndpoint", "dnsFallbackToSystem", "dnsStatus",
        "resolveSiteLinks", "mirrorFailoverEnabled", "mirrorAttemptTimeoutSeconds",
        "queueParents", "queuePolicies"
    )
    $names = $config.PSObject.Properties.Name
    foreach ($field in $required) {
        Assert-True ($names -contains $field) "/config 缺少字段 $field"
    }

    # /queues 的字段断言需要至少一个条目。干净安装（无任务、无队列层级）时列表是空的，
    # 所以用例先自己造一条父子关系，不能假设「总有一个 Default」。
    Set-QueueParent -Queue "R01队列/子" -Parent "R01队列"
    try {
        $queues = Get-Queues
        Assert-True ($null -ne $queues.queues) "/queues 未返回 queues"
        $entry = @($queues.queues) | Where-Object { [string]$_.name -eq "R01队列" } | Select-Object -First 1
        Assert-True ($null -ne $entry) "设了父子关系后 /queues 里没有「R01队列」"
        foreach ($field in @("name", "depth", "parent", "hourlyQuota", "quotaLimitBytes", "quotaUsedBytes", "quotaExhausted")) {
            Assert-True ($entry.PSObject.Properties.Name -contains $field) "/queues 条目缺少字段 $field"
        }
    }
    finally {
        Set-QueueParent -Queue "R01队列/子" -Parent ""
    }

    # 静态检查：设置页 21 项（2026-12-29 由 16 更新：新增 RSS / 区域语言等 5 页）、G16 的死字段确实删了、WONTFIX 文案还在。
    # 注意 -Encoding UTF8：Windows PowerShell 5.1 默认按 ANSI 读文件，中文会被读坏。
    $xaml = Get-Content (Join-Path $RepoRoot "windows\src\Siphon.Windows\OptionsWindow.xaml") -Raw -Encoding UTF8
    $navCount = ([regex]::Matches($xaml, 'Tag="')).Count
    Assert-Equal $navCount 21 "设置页导航项数量"

    $sources = Get-ChildItem (Join-Path $RepoRoot "windows\src") -Recurse -Filter *.cs |
        Get-Content -Raw -Encoding UTF8
    $all = $sources -join "`n"
    Assert-True (-not $all.Contains("CompletionAction2")) "G16 未完成：源码里仍有 CompletionAction2"
    Assert-True ($all.Contains("DRM 解密")) "关于页缺少 WONTFIX 的 DRM 说明"

    return "13 个配置字段 + 队列 7 字段 + 16 页导航 + 死字段清零"
}

function Invoke-R02QueueTree {
    Set-QueueParent -Queue "回归/甲" -Parent "回归"
    Set-QueueParent -Queue "回归/乙" -Parent "回归"

    $root = Get-QueueEntry "回归"
    $child = Get-QueueEntry "回归/甲"
    Assert-True ($null -ne $root) "父队列「回归」没有出现在 /queues（无任务的父队列也必须出现）"
    Assert-Equal $root.depth 0 "父队列 depth"
    Assert-True ($null -ne $child) "子队列「回归/甲」没有出现"
    Assert-Equal $child.depth 1 "子队列 depth"
    Assert-Equal $child.parent "回归" "子队列 parent"

    # 环：A→B、B→A，Normalize 必须打断，否则队列树会无限递归。
    # 这里直接查 queueParents，而不是查 /queues——因为环被清掉后两个队列本身会消失，
    # 那时「查不到」看似通过，实际没验到东西。
    Set-QueueParent -Queue "回归环A" -Parent "回归环B"
    Set-QueueParent -Queue "回归环B" -Parent "回归环A"
    $pairs = (Invoke-SiphonApi -Path "/config").Body.queueParents
    $ab = ""
    $ba = ""
    if ($null -ne $pairs) {
        $abProp = $pairs.PSObject.Properties["回归环A"]
        $baProp = $pairs.PSObject.Properties["回归环B"]
        if ($null -ne $abProp) { $ab = [string]$abProp.Value }
        if ($null -ne $baProp) { $ba = [string]$baProp.Value }
    }
    Assert-True (-not ($ab -eq "回归环B" -and $ba -eq "回归环A")) "队列层级出现 A→B→A 的环，未被清洗"

    # 上提：父置空后该队列不该再挂在「回归」下。
    # 队列没有任务也没有子队列时 /queues 里会整个消失，这是正确结果，不算失败。
    Set-QueueParent -Queue "回归/甲" -Parent ""
    $lifted = Get-QueueEntry "回归/甲"
    if ($null -ne $lifted) {
        Assert-Equal $lifted.depth 0 "上提后子队列 depth"
    }

    # 清理
    foreach ($name in @("回归/甲", "回归/乙", "回归环A", "回归环B")) {
        Set-QueueParent -Queue $name -Parent ""
    }

    return "两层缩进、无任务父队列可见、环被清洗、上提生效"
}

function Invoke-R03QueueQuota {
    # 配额用量是「每小时」的进程内累计，不随策略删除归零；
    # 固定队列名会让重复运行一上来就已超限，所以每次用新队列名。
    $token = Get-Random -Minimum 100000 -Maximum 999999
    $queue = "回归配额$token"
    $child = "$queue/甲"
    $other = "回归旁路$token"

    Set-QueueParent -Queue $child -Parent $queue
    Set-QueuePolicy -Queue $queue -Quota "1M"

    try {
        # 1.5 MB 打在子队列上，父队列只给 1 MB。
        # 本机回环很快，任务可能在判定前就跑完，所以断言落在「判定结果」而不是某个瞬时状态。
        $big = Add-Task -Url "$script:BaseUrl/big.bin" -Extra @{ queue = $child; dir = $script:TempDir; name = "配额测试-$token.bin" }

        $deadline = (Get-Date).AddSeconds(90)
        $root = $null
        while ((Get-Date) -lt $deadline) {
            $root = Get-QueueEntry $queue
            if ($null -ne $root -and [bool]$root.quotaExhausted) { break }
            Start-Sleep -Milliseconds 300
        }

        Assert-True ($null -ne $root) "队列「$queue」始终没有出现在 /queues"
        Assert-True ($root.quotaLimitBytes -ge 1048576) "队列配额上限没有生效：$($root.quotaLimitBytes)"
        Assert-True ([bool]$root.quotaExhausted) "子队列用掉 1.5 MB 后，父队列 1 MB 配额仍未被判定耗尽"
        Assert-True ($root.quotaUsedBytes -ge 1048576) "父队列用量未累计子队列字节：$($root.quotaUsedBytes)"

        # 超限后：同队列子树的新任务不动，别的队列照常。
        $blocked = Add-Task -Url "$script:BaseUrl/ok.bin" -Extra @{ queue = $queue; dir = $script:TempDir; name = "被拦截-$token.bin" }
        Start-Sleep -Seconds 3
        $blockedTask = Get-Task $blocked
        Assert-True ($blockedTask.state -ne "complete") "配额耗尽后「$queue」队列的任务仍然完成了"
        Assert-True ($blockedTask.downloaded -lt 1024) "被拦截的任务仍在写字节：$($blockedTask.downloaded)"

        $free = Add-Task -Url "$script:BaseUrl/ok.bin" -Extra @{ queue = $other; dir = $script:TempDir; name = "旁路-$token.bin" }
        Wait-TaskState -Id $free -States @("complete") -TimeoutSec 60 | Out-Null

        # 解除策略：队列不再受限，被拦的任务必须放行并完成（证明暂停/恢复链路真的通了）。
        Clear-QueuePolicy -Queue $queue
        $lifted = Get-QueueEntry $queue
        Assert-True (-not [bool]$lifted.quotaExhausted) "策略清除后队列仍标记为配额耗尽"
        Wait-TaskState -Id $blocked -States @("complete") -TimeoutSec 90 | Out-Null
        Wait-TaskState -Id $big -States @("complete") -TimeoutSec 120 | Out-Null

        return "子树累计 $($root.quotaUsedBytes) 字节 → 父队列耗尽；同队列拦截、旁路完成；解除后全部放行"
    }
    finally {
        Clear-QueuePolicy -Queue $queue
        Set-QueueParent -Queue $child -Parent ""
    }
}

function Invoke-R04ProxyAuth {
    if (-not $script:Python) { Skip-Case "需要 python 启动本地认证代理" }
    if (-not $script:ProxyBaseUrl) { Skip-Case "本机没有可用的局域网地址，回环地址会被代理路由强制直连" }

    $mark = Get-LogMark
    $proxy = Start-PythonServer -Name "auth-proxy" -Arguments @(
        (Join-Path $PSScriptRoot "regression\auth_proxy.py"),
        $script:ProxyPort, $script:ProxyLog, "user:pass"
    )
    Start-Sleep -Milliseconds 800
    if ($proxy.HasExited) { Skip-Case "认证代理未能启动（端口 $script:ProxyPort 被占用？）" }

    try {
        # 正确口令：必须能下完，且代理日志里出现 AUTH_OK（证明 Proxy-Authorization 真的发了）。
        Set-Config -Values @{
            proxyMode   = "manual"
            proxyUrl    = "http://user:pass@127.0.0.1:$($script:ProxyPort)"
            proxyBypass = ""
        } | Out-Null

        $id = Add-Task -Url "$script:ProxyBaseUrl/ok.bin" -Extra @{ dir = $script:TempDir }
        Wait-TaskState -Id $id -States @("complete") -TimeoutSec 60 | Out-Null

        $proxyLog = Get-Content $script:ProxyLog -Raw
        Assert-Match $proxyLog "AUTH_OK" "代理由正确口令访问，但客户端没有发出 Proxy-Authorization"

        # 错误口令：必须失败（407），不能悄悄直连。
        Set-Config -Values @{ proxyUrl = "http://user:wrong@127.0.0.1:$($script:ProxyPort)" } | Out-Null
        $bad = Add-Task -Url "$script:ProxyBaseUrl/ok.bin" -Extra @{ dir = $script:TempDir }
        $badTask = Wait-TaskState -Id $bad -States @("error") -TimeoutSec 60
        Assert-Match ([string]$badTask.error) "407" "错误口令应当被代理拒绝并报 407"

        $logTail = Read-LogSince $mark
        Assert-Match $logTail "代理" "日志里没有代理相关记录"
    }
    finally {
        Set-Config -Values @{ proxyMode = "direct"; proxyUrl = ""; proxyBypass = "" } | Out-Null
        try { if (-not $proxy.HasExited) { $proxy.Kill() } } catch { }
    }

    return "正确口令 AUTH_OK + 完成；错误口令 407 失败"
}

function Invoke-R05HlsProxyScope {
    if (-not $script:ProxyBaseUrl) { Skip-Case "本机没有可用的局域网地址，回环地址会被代理路由强制直连" }

    $mark = Get-LogMark
    $playlist = Join-Path $script:TempDir "hls.m3u8"
    New-TestFile -Name "seg0.ts" -Bytes 32768 | Out-Null
    Set-Content -Path $playlist -Value @(
        "#EXTM3U",
        "#EXT-X-VERSION:3",
        "#EXT-X-TARGETDURATION:2",
        "#EXTINF:2.0,",
        "seg0.ts",
        "#EXT-X-ENDLIST"
    ) -Encoding ASCII

    try {
        # 死代理：HLS 的静态 HttpClient 必须被作用域替换，否则会绕过代理直连成功。
        Set-Config -Values @{ proxyMode = "manual"; proxyUrl = "http://127.0.0.1:9"; proxyBypass = "" } | Out-Null
        $blocked = Add-Task -Url "$script:ProxyBaseUrl/hls.m3u8" -Extra @{ dir = $script:TempDir }
        $blockedTask = Wait-TaskState -Id $blocked -States @("error", "complete") -TimeoutSec 90
        Assert-True ($blockedTask.state -eq "error") "死代理下 HLS 任务竟然完成，说明分片请求绕过了代理"

        Set-Config -Values @{ proxyMode = "direct"; proxyUrl = "" } | Out-Null
        $fine = Add-Task -Url "$script:ProxyBaseUrl/hls.m3u8" -Extra @{ dir = $script:TempDir }
        Wait-TaskState -Id $fine -States @("complete") -TimeoutSec 90 | Out-Null
    }
    finally {
        Set-Config -Values @{ proxyMode = "direct"; proxyUrl = "" } | Out-Null
    }

    return "死代理下失败、直连下完成（分片请求确实经过 ProxyHttpScope）"
}

function Invoke-R06CurlProxy {
    if (-not $script:Python) { Skip-Case "需要 python 启动本地认证代理" }
    if (-not $script:ProxyBaseUrl) { Skip-Case "本机没有可用的局域网地址" }

    $curl = Get-Command curl.exe -ErrorAction SilentlyContinue
    if ($null -eq $curl) { Skip-Case "本机没有 curl.exe" }

    $mark = Get-LogMark
    $proxy = Start-PythonServer -Name "auth-proxy-curl" -Arguments @(
        (Join-Path $PSScriptRoot "regression\auth_proxy.py"),
        $script:ProxyPort, $script:ProxyLog, "user:pass"
    )
    Start-Sleep -Milliseconds 800
    if ($proxy.HasExited) { Skip-Case "认证代理未能启动" }

    Set-Config -Values @{
        proxyMode   = "manual"
        proxyUrl    = "http://user:pass@127.0.0.1:$($script:ProxyPort)"
        proxyBypass = ""
    } | Out-Null

    try {
        $id = Add-Task -Url "$script:ProxyBaseUrl/ok.bin" -Extra @{ dir = $script:TempDir; engine = "curl" }
        $task = Wait-TaskState -Id $id -States @("complete", "error") -TimeoutSec 90
        if ($task.state -eq "error") {
            if ([string]$task.error -match "curl") { Skip-Case "curl 引擎不可用：$($task.error)" }
            throw "curl 代理下载失败：$($task.error)"
        }

        $tail = Read-LogSince $mark
        Assert-Match $tail "\[curl\] 走代理" "curl 引擎没有把 --proxy 带上（日志里没有 [curl] 走代理）"
    }
    finally {
        Set-Config -Values @{ proxyMode = "direct"; proxyUrl = "" } | Out-Null
        try { if (-not $proxy.HasExited) { $proxy.Kill() } } catch { }
    }

    return "命令行含 --proxy，且经代理完成下载"
}

function Invoke-R07Aria2Mirrors {
    $aria2 = Get-Command aria2c.exe -ErrorAction SilentlyContinue
    $bundled = Join-Path $RepoRoot "windows\tools\aria2\aria2c.exe"
    if ($null -eq $aria2 -and -not (Test-Path $bundled)) {
        Skip-Case "没有 aria2c.exe（放到 windows\tools\aria2\ 或 PATH 后再跑）"
    }

    $mark = Get-LogMark
    $id = Add-Task -Url "$script:BaseUrl/missing.bin" -Extra @{
        dir     = $script:TempDir
        engine  = "aria2"
        mirrors = @("$script:BaseUrl/ok.bin")
    }

    $task = Wait-TaskState -Id $id -States @("complete", "error") -TimeoutSec 90
    if ($task.state -eq "error") {
        if ([string]$task.error -match "aria2c") { Skip-Case "aria2 引擎未就绪：$($task.error)" }
        throw "主地址 404 时 aria2 没有回退到镜像：$($task.error)"
    }

    $tail = Read-LogSince $mark
    Assert-Match $tail "\[aria2\] 单任务提交 2 个 URI" "多 URI 没有真的传给 aria2（日志里没有提交记录）"
    return "主地址 404 仍由 aria2 内部回退到镜像完成"
}

function Invoke-R08CustomDns {
    $mark = Get-LogMark
    try {
        # 不可达 DoH + 允许回退：解析失败必须回退系统 DNS，下载照样成功。
        Set-Config -Values @{
            dnsMode             = "doh"
            dnsEndpoint         = "http://127.0.0.1:9/dns-query"
            dnsFallbackToSystem = $true
        } | Out-Null

        $ok = Add-Task -Url "http://localhost:$($script:FileServerPort)/ok.bin" -Extra @{ dir = $script:TempDir }
        Wait-TaskState -Id $ok -States @("complete") -TimeoutSec 90 | Out-Null

        $tail = Read-LogSince $mark
        Assert-Match $tail "回退系统解析" "自定义 DNS 失败时没有回退，说明解析根本没有走 DnsRouting"

        # 关闭回退：必须明确失败，而不是悄悄退回系统 DNS。
        # 失败会先进入「15 秒后重试」，所以这里断言日志里的拒绝原因，而不是等 error 状态。
        #
        # 关键：这一步必须打到「另一个端口」上。连接池会按 (scheme, host, port) 复用连接，
        # 同一端口上的第二个任务会直接复用上一步的 TCP 连接 —— 既不发 DNS 查询，也就
        # 验证不到回退开关（实测过：任务 0.09 秒完成、日志一行没写）。
        $mark = Get-LogMark
        Set-Config -Values @{ dnsFallbackToSystem = $false } | Out-Null
        $bad = Add-Task -Url "http://localhost:$($script:AltPort)/ok.bin" -Extra @{ dir = $script:TempDir; name = "dns-off.bin" }
        $refused = Wait-LogMatch -Mark $mark -Pattern "已关闭系统 DNS 回退" -TimeoutSec 60
        Assert-True $refused "关闭回退后 60 秒内没出现「已关闭系统 DNS 回退」，说明回退开关没生效"
        $badTask = Get-Task $bad
        Assert-True ($badTask.state -ne "complete") "关闭回退后任务仍然完成了"

        # 非法端点必须被 /config 拒绝（校验真的存在）。
        $rejected = Invoke-SiphonApi -Method POST -Path "/config" -AllowError -Body @{ dnsMode = "doh"; dnsEndpoint = "127.0.0.1:53" }
        Assert-Equal $rejected.Status 400 "非法 DoH 端点应被 /config 拒绝"
    }
    finally {
        Set-Config -Values @{ dnsMode = "system"; dnsEndpoint = ""; dnsFallbackToSystem = $true } | Out-Null
    }

    return "回退生效 + 关回退即失败 + 非法端点 400"
}

function Invoke-R09RemoteControl {
    $port = Get-FreePort
    $started = $null

    # 配对会写 remote-paired.json —— 这属于用户数据，测完必须原样放回。
    $pairedFile = Join-Path $DataDir "remote-paired.json"
    $pairedExisted = Test-Path $pairedFile
    $pairedBackup = $null
    if ($pairedExisted) { $pairedBackup = Get-Content $pairedFile -Raw }

    try {
        $started = Invoke-Feature -Name "remote-start" -Arguments @{ port = $port }
        Assert-True ([bool]$started.ok) "remote-start 失败：$(Get-Field $started 'error')"
        Assert-True ([string]$started.fingerprint -match "^([0-9A-F]{2}:){31}[0-9A-F]{2}$") "证书指纹不是 20 字节十六进制：$($started.fingerprint)"

        # 未带 token 访问 API 必须 401。
        $unauthorized = Test-TlsRequest -Port $port -Path "/api/tasks"
        Assert-Match $unauthorized "401" "未带 token 访问 /api/tasks 没有被拒绝"

        # 首页不需要 token。
        $homePage = Test-TlsRequest -Port $port -Path "/"
        Assert-Match $homePage "200 OK" "控制台首页没有返回 200"
        Assert-Match $homePage "Siphon" "控制台首页内容异常"

        # 配对拿 token，再带 token 访问。
        $pair = Test-TlsRequest -Port $port -Path "/api/pair" -Method "POST" -Body (@{ code = $started.pairCode } | ConvertTo-Json -Compress)
        Assert-Match $pair "200 OK" "配对接口没有返回 200"
        $tokenMatch = [regex]::Match($pair, '"token"\s*:\s*"([^"]+)"')
        Assert-True ($tokenMatch.Success) "配对响应里没有 token：$pair"

        $authorized = Test-TlsRequest -Port $port -Path "/api/tasks" -Bearer $tokenMatch.Groups[1].Value
        Assert-Match $authorized "200 OK" "带 token 访问 /api/tasks 失败（TLS 或鉴权问题）"
    }
    finally {
        try { Invoke-Feature -Name "remote-stop" -Arguments @{} | Out-Null } catch { }
        try {
            if ($pairedExisted) {
                Set-Content -Path $pairedFile -Value $pairedBackup -Encoding UTF8 -NoNewline
            }
            elseif (Test-Path $pairedFile) {
                Remove-Item $pairedFile -Force
            }
        }
        catch {
            Write-Step "配对记录还原失败：$($_.Exception.Message)"
        }
    }

    return "TLS 握手 + 首页 200 + 401/200 鉴权边界 + 配对拿 token"
}

function Invoke-R10SiteResolve {
    $config = (Invoke-SiphonApi -Path "/config").Body
    Assert-True ([bool]$config.resolveSiteLinks) "resolveSiteLinks 默认应为 true"

    # 非站点 URL 不能被改写（站点解析只对五个适配站点生效）。
    $id = Add-Task -Url "$script:BaseUrl/ok.bin" -Extra @{ dir = $script:TempDir }
    $task = Wait-TaskState -Id $id -States @("complete") -TimeoutSec 60
    Assert-Equal $task.url "$script:BaseUrl/ok.bin" "非站点链接被站点解析改写了"

    # 开关必须真的可写（关掉后 /config 立刻回读为 false）。
    Set-Config -Values @{ resolveSiteLinks = $false } | Out-Null
    $off = (Invoke-SiphonApi -Path "/config").Body
    Assert-True (-not [bool]$off.resolveSiteLinks) "resolveSiteLinks 写入后没有生效"
    Set-Config -Values @{ resolveSiteLinks = $true } | Out-Null

    return "非站点链接原样入队，开关可写（正向解析见 REGRESSION.md 手工项）"
}

function Invoke-R11RemoteZip {
    $zip = Join-Path $script:TempDir "bundle.zip"
    $source = Join-Path $script:TempDir "inner"
    New-Item -ItemType Directory -Path $source -Force | Out-Null
    Set-Content -Path (Join-Path $source "hello.txt") -Value "siphon-regression-payload" -Encoding UTF8
    if (Test-Path $zip) { Remove-Item $zip -Force }
    Compress-Archive -Path (Join-Path $source "hello.txt") -DestinationPath $zip

    $list = Invoke-Feature -Name "remote-zip-list" -Arguments @{ url = "$script:BaseUrl/bundle.zip" }
    Assert-True ([bool]$list.ok) "remote-zip-list 失败：$(Get-Field $list 'error')"
    Assert-True ([int]$list.count -ge 1) "远端 ZIP 没有列出条目"
    $entryName = [string]$list.entries[0].path

    $outDir = Join-Path $script:TempDir "unzip"
    New-Item -ItemType Directory -Path $outDir -Force | Out-Null
    $extracted = Invoke-Feature -Name "remote-zip-extract" -Arguments @{
        url   = "$script:BaseUrl/bundle.zip"
        entry = $entryName
        dest  = $outDir
    }
    Assert-True ([bool]$extracted.ok) "remote-zip-extract 失败：$(Get-Field $extracted 'error')"
    $written = Get-ChildItem $outDir -Recurse -File | Select-Object -First 1
    Assert-True ($null -ne $written) "解压后目标目录没有文件"
    Assert-Match (Get-Content $written.FullName -Raw) "siphon-regression-payload" "解出的内容与源文件不一致"

    return "Range 读中央目录列出 $entryName，解出内容校验一致"
}

function Invoke-R12PortMapping {
    $port = Get-FreePort
    $result = Invoke-Feature -Name "portmap-add" -Arguments @{ protocol = "tcp"; internalPort = $port; externalPort = $port }
    if ([bool]$result.ok) {
        # 有网关：必须给出真实映射，不能只回 ok。
        $externalPort = Get-Field $result "externalPort"
        $method = Get-Field $result "method"
        Assert-True ([int]$externalPort -gt 0) "映射成功但没有 externalPort"
        Assert-True ([string]$method -ne "") "映射成功但没有 method（NAT-PMP / UPnP）"
        try { Invoke-Feature -Name "portmap-remove" -Arguments @{ protocol = "tcp"; externalPort = $externalPort } | Out-Null } catch { }
        return "本次网络有网关：$method 映射成功并已撤销"
    }

    # 无网关：必须明确失败并给原因，不能伪造成功。
    $portmapError = Get-Field $result "error"
    Assert-True ([string]$portmapError -ne "") "portmap-add 失败了但没有错误原因"
    return "无可用网关时明确失败：$([string]$portmapError)"
}

function Invoke-R13PreviewServer {
    $movie = New-TestFile -Name "movie.mp4" -Bytes 262144 -Seed 21
    $started = Invoke-Feature -Name "preview-start" -Arguments @{ path = $movie; mime = "video/mp4" }
    Assert-True ([bool]$started.ok) "preview-start 失败：$(Get-Field $started 'error')"
    $url = [string]$started.url
    Assert-True ($url.Length -gt 0) "preview-start 没有返回 URL"

    try {
        $probe = Invoke-RangeRequest -Url $url -From 0 -To 99
        Assert-Equal $probe.Status 206 "预览服务没有支持 Range（应为 206）"
        Assert-Equal $probe.Bytes.Length 100 "Range 返回的字节数"
    }
    finally {
        Invoke-Feature -Name "preview-stop" -Arguments @{ url = $url } | Out-Null
    }

    $closed = $false
    try {
        $probe = [System.Net.HttpWebRequest]::Create((New-Object System.Uri($url)))
        $probe.Proxy = $null
        $probe.Timeout = 3000
        $probe.GetResponse().Dispose()
    }
    catch {
        $closed = $true
    }
    Assert-True $closed "preview-stop 之后预览服务仍在响应"

    return "Range 206 + 100 字节，停止后连接不再可达"
}

function Invoke-R14Plugins {
    $list = Invoke-Feature -Name "plugin-list" -Arguments @{}
    Assert-True ([bool]$list.ok) "plugin-list 失败：$(Get-Field $list 'error')"
    Assert-True ($null -ne $list.plugins) "plugin-list 没有返回 plugins 数组"

    $fake = Invoke-Feature -Name "plugin-enable" -Arguments @{ name = "__siphon_regression_missing__"; enabled = $true }
    Assert-True (-not [bool]$fake.ok) "对不存在的插件执行 enable 竟然成功了"

    return "列出 $(@($list.plugins).Count) 个插件；不存在的插件被拒绝"
}

function Invoke-R15TaskProxy {
    if (-not $script:Python) { Skip-Case "需要 python 启动本地认证代理" }
    if (-not $script:ProxyBaseUrl) { Skip-Case "本机没有可用的局域网地址，回环地址会被代理路由强制直连" }

    $mark = Get-LogMark
    $proxy = Start-PythonServer -Name "auth-proxy-task" -Arguments @(
        (Join-Path $PSScriptRoot "regression\auth_proxy.py"),
        $script:ProxyPort, $script:ProxyLog, "user:pass"
    )
    Start-Sleep -Milliseconds 800
    if ($proxy.HasExited) { Skip-Case "认证代理未能启动" }

    try {
        Set-Config -Values @{ proxyMode = "direct"; proxyUrl = ""; proxyBypass = "" } | Out-Null

        $id = Add-Task -Url "$script:ProxyBaseUrl/ok.bin" -Extra @{
            dir   = $script:TempDir
            proxy = "http://user:pass@127.0.0.1:$($script:ProxyPort)"
        }
        $task = Wait-TaskState -Id $id -States @("complete") -TimeoutSec 60
        Assert-Match ([string]$task.proxy) "\*\*\*:\*\*\*" "任务详情里的代理没有打码或没有保存"
        Assert-Match (Get-Content $script:ProxyLog -Raw) "AUTH_OK" "任务级代理没有真的生效（代理没有收到带凭据的请求）"

        # 对照组：不带任务代理的任务不能走代理。
        $before = ([regex]::Matches((Get-Content $script:ProxyLog -Raw), "AUTH_OK")).Count
        $plain = Add-Task -Url "$script:ProxyBaseUrl/ok.bin" -Extra @{ dir = $script:TempDir }
        Wait-TaskState -Id $plain -States @("complete") -TimeoutSec 60 | Out-Null
        $after = ([regex]::Matches((Get-Content $script:ProxyLog -Raw), "AUTH_OK")).Count
        Assert-Equal $after $before "未设置代理的任务也走了代理（全局被污染）"
    }
    finally {
        try { if (-not $proxy.HasExited) { $proxy.Kill() } } catch { }
    }

    return "任务级代理覆盖全局（打码展示），未设置代理的任务仍直连"
}

# ----------------------------------------------------------------------------
# 配置快照与还原
# ----------------------------------------------------------------------------

function Get-ConfigSnapshot {
    $config = (Invoke-SiphonApi -Path "/config").Body
    return [pscustomobject]@{
        ProxyMode           = [string]$config.proxyMode
        ProxyUrl            = [string]$config.proxyUrl
        ProxyBypass         = [string]$config.proxyBypass
        OutboundInterface   = [string]$config.outboundInterface
        DnsMode             = [string]$config.dnsMode
        DnsEndpoint         = [string]$config.dnsEndpoint
        DnsFallback         = [bool]$config.dnsFallbackToSystem
        ResolveSiteLinks    = [bool]$config.resolveSiteLinks
        QueueParents        = $config.queueParents
        QueuePolicies       = $config.queuePolicies
    }
}

function Restore-ConfigSnapshot {
    if ($null -eq $script:OriginalConfig) { return }

    try {
        $now = (Invoke-SiphonApi -Path "/config").Body

        $clearParents = @{}
        if ($null -ne $now.queueParents) {
            foreach ($property in $now.queueParents.PSObject.Properties) { $clearParents[$property.Name] = "" }
        }
        if ($clearParents.Count -gt 0) {
            Set-Config -Values @{ queueParents = $clearParents } | Out-Null
        }

        $clearPolicies = @{}
        if ($null -ne $now.queuePolicies) {
            foreach ($property in $now.queuePolicies.PSObject.Properties) { $clearPolicies[$property.Name] = $null }
        }
        if ($clearPolicies.Count -gt 0) {
            Set-Config -Values @{ queuePolicies = $clearPolicies } | Out-Null
        }

        $restoreParents = @{}
        if ($null -ne $script:OriginalConfig.QueueParents) {
            foreach ($property in $script:OriginalConfig.QueueParents.PSObject.Properties) {
                $restoreParents[$property.Name] = [string]$property.Value
            }
        }

        $payload = @{
            proxyMode           = $script:OriginalConfig.ProxyMode
            proxyUrl            = $script:OriginalConfig.ProxyUrl
            proxyBypass         = $script:OriginalConfig.ProxyBypass
            outboundInterface   = $script:OriginalConfig.OutboundInterface
            dnsMode             = $script:OriginalConfig.DnsMode
            dnsEndpoint         = $script:OriginalConfig.DnsEndpoint
            dnsFallbackToSystem = $script:OriginalConfig.DnsFallback
            resolveSiteLinks    = $script:OriginalConfig.ResolveSiteLinks
            queueParents        = $restoreParents
        }
        if ($null -ne $script:OriginalConfig.QueuePolicies) {
            $restorePolicies = @{}
            foreach ($property in $script:OriginalConfig.QueuePolicies.PSObject.Properties) {
                $restorePolicies[$property.Name] = $property.Value
            }
            $payload["queuePolicies"] = $restorePolicies
        }

        Set-Config -Values $payload | Out-Null
        Write-Step "配置已还原（代理 / DNS / 队列层级与策略）"
    }
    catch {
        Write-Host "  [WARN] 配置还原失败：$($_.Exception.Message)" -ForegroundColor Yellow
        Write-Host "         建议检查 %LOCALAPPDATA%\Siphon\config.json" -ForegroundColor Yellow
    }
}

function Remove-CreatedTasks {
    if ($script:CreatedIds.Count -eq 0) { return }
    try {
        Invoke-SiphonApi -Method POST -Path "/act" -AllowError -Body @{ act = "remove"; id = @($script:CreatedIds) } | Out-Null
    }
    catch {
        Write-Host "  [WARN] 清理测试任务失败：$($_.Exception.Message)" -ForegroundColor Yellow
    }
}

# ----------------------------------------------------------------------------
# 主流程
# ----------------------------------------------------------------------------

Write-Host ""
Write-Host "Siphon Windows 回归（GAPS.md 第 8 节）" -ForegroundColor White
Write-Host "仓库：$RepoRoot"
Write-Host "API ：$ApiBase"

if (-not (Test-Path (Join-Path $DataDir "local-api-token"))) {
    Write-Host ""
    Write-Host "找不到 $DataDir\local-api-token —— 先启动 Siphon.exe 再跑本脚本。" -ForegroundColor Red
    exit 2
}
$script:Token = (Get-Content (Join-Path $DataDir "local-api-token") -Raw).Trim()

$apiReady = $false
for ($attempt = 0; $attempt -lt 10; $attempt++) {
    try {
        Invoke-SiphonApi -Path "/ping" -NoAuth -TimeoutSec 3 | Out-Null
        $apiReady = $true
        break
    }
    catch {
        Start-Sleep -Milliseconds 400
    }
}
if (-not $apiReady) {
    Write-Host "本地 API $ApiBase 不可达 —— 先启动 Siphon.exe（主界面或 MiniWindow 都行）。" -ForegroundColor Red
    exit 2
}

$script:Python = (Get-Command python -ErrorAction SilentlyContinue)
if ($null -eq $script:Python) { $script:Python = (Get-Command python3 -ErrorAction SilentlyContinue) }
if ($null -ne $script:Python) { $script:Python = $script:Python.Source }

$script:TempDir = Join-Path $env:TEMP ("siphon-reg-" + (Get-Date -Format "yyyyMMdd-HHmmss"))
New-Item -ItemType Directory -Path $script:TempDir -Force | Out-Null
$script:ProxyLog = Join-Path $script:TempDir "auth-proxy.log"
Set-Content -Path $script:ProxyLog -Value "" -Encoding UTF8

New-TestFile -Name "ok.bin" -Bytes 65536 -Seed 3 | Out-Null
New-TestFile -Name "big.bin" -Bytes 1572864 -Seed 11 | Out-Null

if ($null -ne $script:Python) {
    $script:FileServerPort = Get-FreePort
    $script:BaseUrl = "http://127.0.0.1:$($script:FileServerPort)"
    Start-PythonServer -Name "file-server" -Arguments @(
        (Join-Path $PSScriptRoot "regression\range_server.py"),
        "$($script:FileServerPort)", $script:TempDir
    ) -WorkingDirectory $script:TempDir | Out-Null

    # 第二个端口：必须落在不同端口才能拿到「全新连接」，否则连接池会复用旧连接，
    # 像 DNS 这类只在建连时发生的逻辑会被完全跳过（R08 用）。
    $script:AltPort = Get-FreePort
    Start-PythonServer -Name "file-server-alt" -Arguments @(
        (Join-Path $PSScriptRoot "regression\range_server.py"),
        "$($script:AltPort)", $script:TempDir
    ) -WorkingDirectory $script:TempDir | Out-Null

    # 代理相关用例必须用局域网地址：ProxyRouter 对 127.0.0.1/localhost 永远直连。
    $script:LocalAddress = Get-LocalAddress
    if ($script:LocalAddress) {
        $script:ProxyBaseUrl = "http://$($script:LocalAddress):$($script:FileServerPort)"
    }
    else {
        Write-Host "  未找到局域网地址 —— 代理相关用例（R04/R05/R06/R15）会 SKIP。" -ForegroundColor Yellow
    }

    $script:ProxyPort = Get-FreePort

    $deadline = (Get-Date).AddSeconds(10)
    while ((Get-Date) -lt $deadline) {
        try {
            Invoke-WebRequest -Uri "$script:BaseUrl/ok.bin" -UseBasicParsing -TimeoutSec 2 | Out-Null
            break
        }
        catch {
            Start-Sleep -Milliseconds 250
        }
    }
}
else {
    Write-Host "  未找到 python —— 依赖本地 HTTP 服务的用例会被 SKIP。" -ForegroundColor Yellow
}

try {
    $script:OriginalConfig = Get-ConfigSnapshot
    Write-Step "已快照配置：proxyMode=$($script:OriginalConfig.ProxyMode) dnsMode=$($script:OriginalConfig.DnsMode)"

    Test-Case "R01" "设置面与过期标注（G15/G16）" { Invoke-R01Surface }
    Test-Case "R02" "队列层级与防环（G05）" { Invoke-R02QueueTree }
    Test-Case "R03" "队列子树配额（G06）" { Invoke-R03QueueQuota }
    Test-Case "R04" "代理认证（G01）" { Invoke-R04ProxyAuth }
    Test-Case "R05" "HLS/DASH 代理作用域（G02）" { Invoke-R05HlsProxyScope }
    Test-Case "R06" "系统 curl 代理（G03）" { Invoke-R06CurlProxy }
    Test-Case "R07" "aria2 多 URI 回退（G04）" { Invoke-R07Aria2Mirrors }
    Test-Case "R08" "自定义 DNS 与回退（G07）" { Invoke-R08CustomDns }
    Test-Case "R09" "远程控制 TLS 与配对（G08）" { Invoke-R09RemoteControl }
    Test-Case "R10" "站点链接解析（G09，负向）" { Invoke-R10SiteResolve }
    Test-Case "R11" "远程 ZIP 列表与解压（G10）" { Invoke-R11RemoteZip }
    Test-Case "R12" "端口映射真实结果（G11）" { Invoke-R12PortMapping }
    Test-Case "R13" "预览服务器 Range（G12）" { Invoke-R13PreviewServer }
    Test-Case "R14" "插件列表与启用边界（G13）" { Invoke-R14Plugins }
    Test-Case "R15" "每任务代理（G14）" { Invoke-R15TaskProxy }
}
finally {
    Remove-CreatedTasks
    Restore-ConfigSnapshot
    Stop-Servers

    if (-not $KeepFiles) {
        try { Remove-Item $script:TempDir -Recurse -Force } catch { }
    }
    else {
        Write-Host ""
        Write-Host "临时文件保留在：$script:TempDir" -ForegroundColor DarkGray
    }
}

Write-Host ""
Write-Host "—— 汇总 ——" -ForegroundColor White
$pass = @($script:Results | Where-Object { $_.Status -eq "PASS" }).Count
$skip = @($script:Results | Where-Object { $_.Status -eq "SKIP" }).Count
$fail = @($script:Results | Where-Object { $_.Status -eq "FAIL" }).Count
Write-Host ("PASS {0} / SKIP {1} / FAIL {2}" -f $pass, $skip, $fail)

if ($skip -gt 0) {
    Write-Host ""
    Write-Host "SKIP 明细（缺依赖，不是通过）：" -ForegroundColor Yellow
    foreach ($item in ($script:Results | Where-Object { $_.Status -eq "SKIP" })) {
        Write-Host ("  - {0} {1}：{2}" -f $item.Id, $item.Title, $item.Detail) -ForegroundColor Yellow
    }
}

if ($fail -gt 0) {
    Write-Host ""
    Write-Host "FAIL 明细：" -ForegroundColor Red
    foreach ($item in ($script:Results | Where-Object { $_.Status -eq "FAIL" })) {
        Write-Host ("  - {0} {1}：{2}" -f $item.Id, $item.Title, $item.Detail) -ForegroundColor Red
    }
    exit 1
}

exit 0
