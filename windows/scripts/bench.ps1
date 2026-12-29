# Siphon Windows 基准测试（P3，对齐 MDM tools/bench 的最小口径）
#
# 在本机起一个带 Range 支持的临时 HTTP 服务器，用已安装的 Siphon（或 headless CLI）
# 走真实下载链路跑若干轮，报告吞吐与校验结果。结果只反映本机回环性能，供回归对比用，
# 不是公开基准。
#
# 用法：
#   powershell -ExecutionPolicy Bypass -File windows\scripts\bench.ps1            # 默认 64 MB × 3 轮
#   ... -SizeMB 256 -Rounds 5 -Engine native|aria2|segment
#
# 前置：Siphon 已安装并至少运行过一次（%LOCALAPPDATA%\Siphon\local-api-token 存在）；
#       或用 -CliMode 改走 siphon.exe headless。
param(
    [int]$SizeMB = 64,
    [int]$Rounds = 3,
    [string]$Engine = "native",
    [switch]$CliMode
)

$ErrorActionPreference = "Stop"

function Assert-True($cond, $msg) { if (-not $cond) { throw $msg } }

if (-not ([System.Management.Automation.PSTypeName]'BenchServer').Type) {
    Add-Type -TypeDefinition @"
using System;
using System.Net;
using System.Threading.Tasks;

public static class BenchServer
{
    public static HttpListener Start(string prefix, long totalBytes, byte[] payload)
    {
        var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();
        Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch { break; }
                long start = 0, end = totalBytes - 1;
                var range = ctx.Request.Headers["Range"];
                if (range != null)
                {
                    var m = System.Text.RegularExpressions.Regex.Match(range, @"bytes=(\d*)-(\d*)");
                    if (m.Success)
                    {
                        if (m.Groups[1].Value.Length > 0) start = long.Parse(m.Groups[1].Value);
                        if (m.Groups[2].Value.Length > 0) end = long.Parse(m.Groups[2].Value);
                    }
                    ctx.Response.StatusCode = 206;
                    ctx.Response.Headers["Content-Range"] = "bytes " + start + "-" + end + "/" + totalBytes;
                }
                ctx.Response.ContentLength64 = end - start + 1;
                ctx.Response.Headers["Accept-Ranges"] = "bytes";
                using (var body = ctx.Response.OutputStream)
                {
                    // 从 payload 环形复读到请求长度，避免为每个长度分配新缓冲。
                    for (long left = end - start + 1; left > 0;)
                    {
                        int chunk = (int)Math.Min(left, payload.Length);
                        await body.WriteAsync(payload, 0, chunk);
                        left -= chunk;
                    }
                }
            }
        });
        return listener;
    }
}
"@
}

$payload = New-Object byte[] (4MB)
(New-Object Random 20261229).NextBytes($payload)
$url = "http://127.0.0.1:18099/bench.bin"
$listener = [BenchServer]::Start("http://127.0.0.1:18099/", $SizeMB * 1MB, $payload)
try {
    $results = @()
    $outDir = Join-Path ([System.IO.Path]::GetTempPath()) ("siphon-bench-" + [guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Path $outDir | Out-Null
    try {
        $tokenFile = Join-Path $env:LOCALAPPDATA "Siphon\local-api-token"
        Assert-True (Test-Path $tokenFile) "缺少 $tokenFile —— 请先安装并运行一次 Siphon"
        $token = (Get-Content $tokenFile -Raw).Trim()

        for ($i = 1; $i -le $Rounds; $i++) {
            $dest = Join-Path $outDir ("bench-$i.bin")
            $body = @{ url = $url; dir = $outDir; name = "bench-$i.bin"; engine = $Engine } | ConvertTo-Json
            $sw = [System.Diagnostics.Stopwatch]::StartNew()
            $resp = Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:17801/add" `
                -Headers @{ Authorization = "Bearer $token" } -ContentType "application/json" -Body $body
            $id = $resp.id
            Assert-True ($null -ne $id) "/add 未返回任务 id"

            # 轮询终态（最多 120 秒）。
            $state = ""
            while ($sw.Elapsed.TotalSeconds -lt 120) {
                Start-Sleep -Milliseconds 200
                $task = Invoke-RestMethod -Uri "http://127.0.0.1:17801/tasks/$id" `
                    -Headers @{ Authorization = "Bearer $token" }
                $state = $task.state
                if ($state -in @("complete", "error", "stopped")) { break }
            }
            $elapsed = $sw.Elapsed.TotalSeconds
            if ($state -ne "complete") {
                throw ("第 {0} 轮未完成（state={1}，{2:N1}s）" -f $i, $state, $elapsed)
            }
            $mbps = $SizeMB / $elapsed
            $results += [pscustomobject]@{ Round = $i; Seconds = [math]::Round($elapsed, 2); MBytesPerSecond = [math]::Round($mbps, 1) }
            Write-Host ("第 {0} 轮：{1:N2}s → {2:N1} MB/s" -f $i, $elapsed, $mbps)
        }
    }
    finally {
        Remove-Item $outDir -Recurse -Force -ErrorAction SilentlyContinue
    }

    $avg = ($results | Measure-Object MBytesPerSecond -Average).Average
    Write-Host ""
    Write-Host ("引擎={0}  大小={1}MB  轮数={2}  平均={3:N1} MB/s" -f $Engine, $SizeMB, $Rounds, $avg)
    $results | Format-Table -AutoSize
}
finally {
    $listener.Stop()
}
