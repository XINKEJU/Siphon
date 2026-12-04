using System.Text.Json.Nodes;

namespace Siphon.Core;

/// <summary>
/// aria2 引擎：负责 addUri / addTorrent，并轮询 tellStatus 把进度回填到任务。
/// 暂停通过取消轮询 + aria2.forcePause 实现，恢复时优先 unpause 原 GID。
/// </summary>
public sealed class Aria2Engine : IDownloadEngine
{
    private readonly Aria2Bootstrap _bootstrap;

    public Aria2Engine(Aria2Bootstrap bootstrap)
    {
        _bootstrap = bootstrap;
    }

    public string Name => "aria2";

    public bool CanHandle(DownloadTask task) => true;

    public async Task RunAsync(DownloadTask task, IProgress<TransferProgress> progress,
        CancellationToken cancellationToken)
    {
        var client = await _bootstrap.EnsureStartedAsync(cancellationToken).ConfigureAwait(false);

        string? gid = task.EngineGid;
        if (!string.IsNullOrWhiteSpace(gid))
        {
            try
            {
                await client.UnpauseAsync(gid, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // GID 已失效（应用重启 / aria2 重启），重新添加。
                gid = null;
            }
        }

        if (string.IsNullOrWhiteSpace(gid))
        {
            gid = await AddAsync(task, client, cancellationToken).ConfigureAwait(false);
        }

        task.EngineGid = gid;

        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                JsonNode? status;
                try
                {
                    status = await client.TellStatusAsync(gid!, cancellationToken).ConfigureAwait(false);
                }
                catch (Aria2Exception ex) when (ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase))
                {
                    // GID 丢失时重新添加一次，避免任务永远卡住。
                    task.EngineGid = null;
                    gid = await AddAsync(task, client, cancellationToken).ConfigureAwait(false);
                    task.EngineGid = gid;
                    continue;
                }

                if (status is null)
                {
                    await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                var state = GetString(status, "status");
                var downloaded = GetLong(status, "completedLength");
                var total = GetLong(status, "totalLength");
                var speed = GetDouble(status, "downloadSpeed");
                var peers = (int)GetLong(status, "connections");

                task.Downloaded = downloaded;
                if (total > 0)
                {
                    task.Total = total;
                }

                task.Peers = peers;
                progress.Report(new TransferProgress(downloaded, task.Total, speed, peers));

                switch (state)
                {
                    case "complete":
                        if (task.Total <= 0)
                        {
                            task.Total = downloaded;
                        }

                        return;
                    case "error":
                        throw new Aria2Exception(string.IsNullOrWhiteSpace(GetString(status, "errorMessage"))
                            ? "aria2 下载失败"
                            : GetString(status, "errorMessage")!);
                    case "removed":
                        throw new Aria2Exception("任务已在 aria2 中被移除");
                }

                await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // 用户暂停：让 aria2 保留 GID 与部分文件，恢复时可以 unpause。
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await client.PauseAsync(gid!, timeout.Token).ConfigureAwait(false);
            }
            catch
            {
                // aria2 已退出或 GID 已完成。
            }

            throw;
        }
    }

    private static async Task<string> AddAsync(DownloadTask task, Aria2RpcClient client,
        CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(task.Destination);
        if (string.IsNullOrWhiteSpace(directory))
        {
            directory = SiphonPaths.DefaultDownloadDirectory;
        }

        Directory.CreateDirectory(directory);

        var options = new Dictionary<string, string>
        {
            ["dir"] = directory
        };

        if (task.Protocol is not ("torrent" or "bittorrent"))
        {
            options["out"] = Path.GetFileName(task.Destination);
        }

        if (task.Headers.TryGetValue("Referer", out var referer) && !string.IsNullOrWhiteSpace(referer))
        {
            options["referer"] = referer;
        }

        if (task.Headers.TryGetValue("User-Agent", out var userAgent) && !string.IsNullOrWhiteSpace(userAgent))
        {
            options["user-agent"] = userAgent;
        }

        JsonNode? result;
        if (!string.IsNullOrWhiteSpace(task.TorrentFile) && File.Exists(task.TorrentFile))
        {
            var bytes = await File.ReadAllBytesAsync(task.TorrentFile, cancellationToken).ConfigureAwait(false);
            result = await client.AddTorrentAsync(bytes, options, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            result = await client.AddUriAsync(task.Source, options, cancellationToken).ConfigureAwait(false);
        }

        var gid = result?.GetValue<string>() ?? "";
        if (string.IsNullOrWhiteSpace(gid))
        {
            throw new Aria2Exception("aria2 未返回 GID");
        }

        return gid;
    }

    private static string? GetString(JsonNode node, string name)
    {
        var value = node[name];
        return value is null ? null : value.GetValueKind() == System.Text.Json.JsonValueKind.String
            ? value.GetValue<string>()
            : value.ToString();
    }

    private static long GetLong(JsonNode node, string name)
    {
        var value = node[name];
        if (value is null)
        {
            return 0;
        }

        if (value.GetValueKind() == System.Text.Json.JsonValueKind.String)
        {
            return long.TryParse(value.GetValue<string>(), out var parsed) ? parsed : 0;
        }

        return value.GetValue<long>();
    }

    private static double GetDouble(JsonNode node, string name)
    {
        var value = node[name];
        if (value is null)
        {
            return 0;
        }

        if (value.GetValueKind() == System.Text.Json.JsonValueKind.String)
        {
            return double.TryParse(value.GetValue<string>(), out var parsed) ? parsed : 0;
        }

        return value.GetValue<double>();
    }
}