using System.Collections.Concurrent;
using System.Text.Json.Nodes;
namespace Siphon.Core;
public sealed partial class DownloadManager : IAsyncDisposable{
    /// <summary>0.6.0：BT 做种参数按任务写入 aria2（不修改全局）。</summary>
    public async Task SetTorrentSeedingAsync(Guid id, double? seedRatio, int? seedMinutes, long? uploadBytesPerSec)
    {
        DownloadTask task;
        lock (_gate)
        {
            if (!_tasks.TryGetValue(id, out var found))
            {
                throw new InvalidOperationException($"任务不存在：{id}");
            }

            task = found;
        }

        if (task.Protocol is not ("torrent" or "bittorrent"))
        {
            throw new InvalidOperationException("只有 BT 任务支持做种参数");
        }

        if (seedRatio is not null)
        {
            await _aria2.SetSeedRatioAsync(task, seedRatio).ConfigureAwait(false);
        }

        if (seedMinutes is not null)
        {
            await _aria2.SetSeedTimeAsync(task, seedMinutes).ConfigureAwait(false);
        }

        if (uploadBytesPerSec is not null)
        {
            await _aria2.SetUploadLimitAsync(task, uploadBytesPerSec).ConfigureAwait(false);
        }
    }
    /// <summary>只对运行中的 torrent 任务调整文件选择；P0 不做种子内部重命名/校验。</summary>
    public async Task SelectTorrentFilesAsync(Guid id, IReadOnlyList<int> indexes,
        CancellationToken cancellationToken = default)
    {
        if (indexes.Count == 0)
        {
            throw new ArgumentException("缺少文件序号");
        }

        DownloadTask? task;
        string? gid;
        lock (_gate)
        {
            _tasks.TryGetValue(id, out task);
            gid = task?.EngineGid;
        }

        if (task is null)
        {
            throw new KeyNotFoundException("任务不存在");
        }

        if (!TaskNaming.RequiresAria2(task.Protocol, task.Source))
        {
            throw new InvalidOperationException("该任务不是种子 / Magnet");
        }

        if (string.IsNullOrWhiteSpace(gid))
        {
            throw new InvalidOperationException("种子任务尚未在 aria2 中启动");
        }

        var client = _aria2Bootstrap.Client
                     ?? throw new InvalidOperationException("aria2 尚未启动");
        await client.ChangeFileSelectionAsync(gid, indexes, cancellationToken).ConfigureAwait(false);
    }
    /// <summary>
    /// 对齐 macOS Aria2TorrentBackend.recheck：aria2 在恢复时按 check-integrity 校验分片，
    /// 因此设置 check-integrity=true 再 unpause 触发重新校验。
    /// </summary>
    public async Task RecheckTorrentAsync(Guid id, CancellationToken cancellationToken = default)
    {
        DownloadTask? task;
        string? gid;
        lock (_gate)
        {
            _tasks.TryGetValue(id, out task);
            gid = task?.EngineGid;
        }

        if (task is null)
        {
            throw new KeyNotFoundException("任务不存在");
        }

        if (!TaskNaming.RequiresAria2(task.Protocol, task.Source))
        {
            throw new InvalidOperationException("该任务不是种子 / Magnet");
        }

        if (string.IsNullOrWhiteSpace(gid))
        {
            throw new InvalidOperationException("种子任务尚未在 aria2 中启动，无法重新校验");
        }

        var client = _aria2Bootstrap.Client
                     ?? throw new InvalidOperationException("aria2 尚未启动");
        await client.ChangeOptionAsync(gid, new Dictionary<string, string>
        {
            ["check-integrity"] = "true"
        }, cancellationToken).ConfigureAwait(false);
        await client.UnpauseAsync(gid, cancellationToken).ConfigureAwait(false);
    }
    /// <summary>
    /// 对齐 macOS Aria2TorrentBackend.renameFile：aria2 无单文件重命名 RPC，
    /// 明确抛 NotSupportedException（服务端映射为 upstream_failure / CLI 退出码 1）。
    /// </summary>
    public Task RenameTorrentFileAsync(Guid id, int index, string newPath,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("aria2 不支持种子内单文件重命名（与 macOS aria2 后端一致）");
    /// <summary>读取 aria2 tellStatus 的文件列表（1 起）；未启动或没有 GID 时返回空列表。</summary>
    public async Task<IReadOnlyList<Dictionary<string, object?>>> GetTorrentFilesAsync(Guid id,
        CancellationToken cancellationToken = default)
    {
        DownloadTask? task;
        string? gid;
        lock (_gate)
        {
            _tasks.TryGetValue(id, out task);
            gid = task?.EngineGid;
        }

        if (task is null)
        {
            throw new KeyNotFoundException("任务不存在");
        }

        var result = new List<Dictionary<string, object?>>();
        if (string.IsNullOrWhiteSpace(gid) || _aria2Bootstrap.Client is not { } client)
        {
            return result;
        }

        JsonNode? status;
        try
        {
            status = await client.TellStatusAsync(gid, cancellationToken).ConfigureAwait(false);
        }
        catch (Aria2Exception)
        {
            // 应用重启后 aria2 可能已不再持有该 GID；返回空列表而不是把查询变成 400。
            return result;
        }

        if (status?["files"] is not JsonArray files)
        {
            return result;
        }

        var index = 1;
        foreach (var file in files)
        {
            if (file is null)
            {
                continue;
            }

            result.Add(new Dictionary<string, object?>
            {
                ["index"] = index++,
                ["path"] = file["path"]?.GetValue<string>() ?? "",
                ["length"] = ParseLong(file["length"]),
                ["completedLength"] = ParseLong(file["completedLength"]),
                ["selected"] = file["selected"]?.ToString() ?? "true"
            });
        }

        return result;
    }
    /// <summary>B7：aria2 getPeers——逐连接 ip:port / 上下行速度 / 客户端 / flags。</summary>
    public async Task<IReadOnlyList<Dictionary<string, object?>>> GetTorrentPeersAsync(Guid id,
        CancellationToken cancellationToken = default)
    {
        var result = new List<Dictionary<string, object?>>();
        DownloadTask? task;
        string? gid;
        lock (_gate)
        {
            _tasks.TryGetValue(id, out task);
            gid = task?.EngineGid;
        }

        if (task is null || string.IsNullOrWhiteSpace(gid) || _aria2Bootstrap.Client is not { } client)
        {
            return result;
        }

        JsonNode? response;
        try
        {
            response = await client.CallAsync("aria2.getPeers", new object[] { gid }, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Aria2Exception)
        {
            return result;
        }

        if (response is not JsonArray peers)
        {
            return result;
        }

        foreach (var peer in peers)
        {
            if (peer is null)
            {
                continue;
            }

            result.Add(new Dictionary<string, object?>
            {
                ["peer"] = peer["ip"]?.GetValue<string>() is { } ip ? $"{ip}:{peer["port"]?.GetValue<string>()}" : "",
                ["client"] = peer["clientVersion"] is { } clientVersion && clientVersion.GetValueKind() == System.Text.Json.JsonValueKind.String
                    ? $"{peer["client"]?.GetValue<string>() ?? ""} {clientVersion.GetValue<string>()}".Trim()
                    : peer["client"]?.GetValue<string>() ?? "",
                ["downloadSpeed"] = ParseLong(peer["downloadSpeed"]),
                ["uploadSpeed"] = ParseLong(peer["uploadSpeed"]),
                ["seeder"] = string.Equals(peer["seeder"]?.ToString(), "true", StringComparison.OrdinalIgnoreCase),
                ["flags"] = peer["flags"]?.GetValue<string>() ?? ""
            });
        }

        return result;
    }
    /// <summary>B7：aria2 tellStatus 的 tracker 列表（announce URL / 状态 / 延迟）。</summary>
    public async Task<IReadOnlyList<Dictionary<string, object?>>> GetTorrentTrackersAsync(Guid id,
        CancellationToken cancellationToken = default)
    {
        var result = new List<Dictionary<string, object?>>();
        DownloadTask? task;
        string? gid;
        lock (_gate)
        {
            _tasks.TryGetValue(id, out task);
            gid = task?.EngineGid;
        }

        if (task is null || string.IsNullOrWhiteSpace(gid) || _aria2Bootstrap.Client is not { } client)
        {
            return result;
        }

        JsonNode? status;
        try
        {
            status = await client.TellStatusAsync(gid, cancellationToken).ConfigureAwait(false);
        }
        catch (Aria2Exception)
        {
            return result;
        }

        if (status?["tracker"] is not JsonArray trackers)
        {
            return result;
        }

        foreach (var tracker in trackers)
        {
            if (tracker is null)
            {
                continue;
            }

            result.Add(new Dictionary<string, object?>
            {
                ["url"] = tracker["announceList"] is JsonArray announce && announce.Count > 0
                    ? announce[0]?.GetValue<string>() ?? ""
                    : "",
                ["status"] = tracker["status"]?.GetValue<string>() ?? "",
                ["seeds"] = ParseLong(tracker["seeder"]),
                ["leeches"] = ParseLong(tracker["completed"]),
                ["nextAnnounce"] = tracker["nextAnnounce"]?.GetValue<string>() ?? ""
            });
        }

        return result;
    }
    /// <summary>
    /// B7：分片位图——TellStatus.bitfield（十六进制，高位在前）+ numPieces。
    /// 返回 bool[numPieces]，true 表示该分片已完成；非 aria2 / 无 GID 返回 null。
    /// </summary>
    public async Task<bool[]?> GetTorrentBitfieldAsync(Guid id, CancellationToken cancellationToken = default)
    {
        DownloadTask? task;
        string? gid;
        lock (_gate)
        {
            _tasks.TryGetValue(id, out task);
            gid = task?.EngineGid;
        }

        if (task is null || string.IsNullOrWhiteSpace(gid) || _aria2Bootstrap.Client is not { } client)
        {
            return null;
        }

        JsonNode? status;
        try
        {
            status = await client.TellStatusAsync(gid, cancellationToken).ConfigureAwait(false);
        }
        catch (Aria2Exception)
        {
            return null;
        }

        var bitfield = status?["bitfield"]?.GetValue<string>();
        if (string.IsNullOrEmpty(bitfield) ||
            status?["numPieces"] is null ||
            !long.TryParse(status["numPieces"]?.ToString(), out var numPieces) ||
            numPieces <= 0)
        {
            return null;
        }

        var pieces = new bool[numPieces];
        var pieceIndex = 0;
        foreach (var hexPair in EnumerateBitfieldBits(bitfield))
        {
            if (pieceIndex >= numPieces)
            {
                break;
            }

            pieces[pieceIndex++] = hexPair;
        }

        return pieces;
    }
    /// <summary>按位展开十六进制 bitfield（每个字节高位在前），逐位产出 true/false。</summary>
    private static IEnumerable<bool> EnumerateBitfieldBits(string bitfield)
    {
        for (var i = 0; i < bitfield.Length; i += 2)
        {
            var hex = bitfield.Substring(i, Math.Min(2, bitfield.Length - i));
            if (!byte.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out var value))
            {
                continue;
            }

            for (var bit = 7; bit >= 0; bit--)
            {
                yield return (value & (1 << bit)) != 0;
            }
        }
    }
    private static long ParseLong(JsonNode? node)
    {
        if (node is null)
        {
            return 0;
        }

        return node.GetValueKind() == System.Text.Json.JsonValueKind.String
            ? long.TryParse(node.GetValue<string>(), out var parsed) ? parsed : 0
            : node.GetValue<long>();
    }
}
