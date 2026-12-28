using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Numerics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
namespace Siphon.Core;


/// <summary>
/// eD2K 下载引擎。使用真实 eDonkey/eMule TCP 帧、随机 user hash/peer id、
/// 服务器寻源、多源 180 KiB 分块请求、断点续传与取消保留。
/// 构造函数可注入 HttpClient（拉取服务器列表 URL）或服务器列表，便于本地 mock 测试。
/// </summary>
public sealed class Ed2kEngine : IDownloadEngine, IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly IReadOnlyList<string> _servers;
    private readonly int _timeoutMs;
    private readonly Ed2kProfile _profile;
    private readonly byte[] _userHash;
    private readonly byte[] _peerId;
    private const ushort ListenPort = 4662;

    public Ed2kEngine(
        HttpClient? httpClient = null,
        IReadOnlyList<string>? servers = null,
        string? serverListPath = null,
        int connectTimeoutMs = 8000,
        Ed2kProfile profile = Ed2kProfile.Emule)
    {
        _http = httpClient ?? new HttpClient();
        _ownsHttp = httpClient is null;
        _servers = servers?.ToArray() ?? Array.Empty<string>();
        ServerListPath = string.IsNullOrWhiteSpace(serverListPath) ? Ed2kServerList.DefaultFile : serverListPath!;
        _timeoutMs = connectTimeoutMs;
        _profile = profile;

        _userHash = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
        _userHash[5] = 0x0E;  // eMule 用来区分 client HELLO 与 server LOGIN 的标记
        _userHash[14] = 0x6F;
        _peerId = System.Security.Cryptography.RandomNumberGenerator.GetBytes(4);
    }

    public string ServerListPath { get; }

    public string Name => "ed2k";

    public bool CanHandle(DownloadTask task) =>
        task is not null && (task.Protocol.Equals("ed2k", StringComparison.OrdinalIgnoreCase) ||
            task.Source.StartsWith("ed2k://", StringComparison.OrdinalIgnoreCase));

    public void Dispose()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }

    /// <summary>
    /// B5 诊断：连接一个 eD2K 服务器、发登录与状态查询，确认能收到服务器握手。
    /// 只验证「服务器协议路径」，不搜索文件也不下载（那还需要真实 peer）。
    /// </summary>
    public async Task<string> ProbeAsync(string host, int port, CancellationToken cancellationToken)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);
        var stream = client.GetStream();

        await SendAsync(stream, BuildLogin(), cancellationToken).ConfigureAwait(false);
        await SendAsync(stream, BuildServerStatus(), cancellationToken).ConfigureAwait(false);

        for (var i = 0; i < 12; i++)
        {
            var frame = await Ed2kProtocol.ReadFrameAsync(stream, cancellationToken, _timeoutMs)
                .ConfigureAwait(false);
            if (IsServerHandshake(frame))
            {
                return L10n.T("握手成功：opcode=0x{0:X2}，载荷 {1} 字节", frame.Opcode, frame.Payload.Length);
            }
        }

        throw new InvalidOperationException(L10n.T("已连接但 12 帧内没有收到服务器握手（可能不是 eD2K 服务器或需要更高协议版本）"));
    }

    public async Task RunAsync(DownloadTask task, IProgress<TransferProgress> progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(task);
        if (!Ed2kUri.TryParseDetailed(task.Source, out var parsed))
        {
            throw new FormatException(L10n.T("无效的 ed2k 链接：{0}", task.Source));
        }

        var link = parsed.Link;
        if (link.Size <= 0)
        {
            throw new InvalidDataException(L10n.T("eD2K 文件大小为 0，无法传输"));
        }

        var fileHash = Convert.FromHexString(link.Hash);
        progress?.Report(new TransferProgress(0, link.Size, 0, 0));

        var peers = new List<Ed2kPeer>(parsed.Sources);
        if (peers.Count == 0)
        {
            peers.AddRange(await DiscoverSourcesAsync(fileHash, link.Size, cancellationToken).ConfigureAwait(false));
        }

        if (peers.Count == 0)
        {
            throw new InvalidOperationException(
                L10n.T("没有可用的 eD2K 源：链接未携带 |sources,host:port|，且已配置的服务器均不可用；") +
                L10n.T("Kad DHT 未实现，无法凭哈希自行寻源。"));
        }

        await TransferAsync(link, fileHash, peers, task.Destination, progress, cancellationToken).ConfigureAwait(false);
    }

    // MARK: - 服务器寻源

    private async Task<List<Ed2kPeer>> DiscoverSourcesAsync(byte[] fileHash, long size, CancellationToken ct)
    {
        var found = new List<Ed2kPeer>();
        var endpoints = await ResolveServerEndpointsAsync(ct).ConfigureAwait(false);
        foreach (var server in endpoints)
        {
            ct.ThrowIfCancellationRequested();
            TcpClient? client = null;
            try
            {
                client = new TcpClient();
                await client.ConnectAsync(server.Host, server.Port, ct).ConfigureAwait(false);
                var stream = client.GetStream();

                await SendAsync(stream, BuildLogin(), ct).ConfigureAwait(false);
                await SendAsync(stream, BuildServerStatus(), ct).ConfigureAwait(false);
                for (var i = 0; i < 12; i++)
                {
                    var frame = await Ed2kProtocol.ReadFrameAsync(stream, ct, _timeoutMs).ConfigureAwait(false);
                    if (IsServerHandshake(frame))
                    {
                        break;
                    }
                }

                await SendAsync(stream, BuildFileSearch(fileHash, size), ct).ConfigureAwait(false);
                for (var i = 0; i < 12; i++)
                {
                    var frame = await Ed2kProtocol.ReadFrameAsync(stream, ct, _timeoutMs).ConfigureAwait(false);
                    if (frame.Payload.Length < 17 ||
                        !(_profile == Ed2kProfile.Simple
                            ? frame.Opcode is Ed2kOpcode.FileStatus or Ed2kOpcode.FileData or Ed2kOpcode.ServerStatus
                            : frame.Opcode == Ed2kOpcode.WireFoundSources))
                    {
                        continue;
                    }

                    var sources = ParseSources(frame.Payload);
                    if (sources.Count > 0)
                    {
                        foreach (var peer in sources)
                        {
                            if (!found.Contains(peer))
                            {
                                found.Add(peer);
                            }
                        }

                        return found;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or SocketException or InvalidOperationException)
            {
                // 单个服务器失败就换下一个，找不到源时由调用方明确抛错。
            }
            finally
            {
                client?.Dispose();
            }
        }

        return found;
    }

    private async Task<List<Ed2kPeer>> ResolveServerEndpointsAsync(CancellationToken ct)
    {
        var result = new List<Ed2kPeer>();
        var entries = new List<string>(_servers);
        if (entries.Count == 0)
        {
            entries.AddRange(Ed2kServerList.List());
        }

        if (entries.Count == 0 && File.Exists(ServerListPath))
        {
            entries.AddRange(File.ReadAllLines(ServerListPath)
                .Select(x => x.Trim())
                .Where(x => x.Length > 0 && !x.StartsWith('#')));
        }

        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            var value = entry.Trim();
            if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var text = await _http.GetStringAsync(value, ct).ConfigureAwait(false);
                    foreach (var line in text.Split('\n'))
                    {
                        var candidate = line.Trim();
                        if (candidate.Length > 0 && !candidate.StartsWith('#') &&
                            Ed2kServerList.TryParseEndpoint(candidate, out var endpoint) &&
                            !result.Contains(endpoint))
                        {
                            result.Add(endpoint);
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException)
                {
                    // 列表 URL 不可达：记录行为空，最终由调用方抛明确错误。
                }
            }
            else if (Ed2kServerList.TryParseEndpoint(value, out var endpoint) && !result.Contains(endpoint))
            {
                result.Add(endpoint);
            }
        }

        return result;
    }

    /// <summary>OP_FOUND_SOURCES / FILE_STATUS：<hash16><count><ip4 + port u16 LE>*。</summary>
    internal static List<Ed2kPeer> ParseSources(byte[] payload)
    {
        var result = new List<Ed2kPeer>();
        if (payload.Length < 17)
        {
            return result;
        }

        var offset = 16;
        int count;
        if (payload[offset] <= 32 && payload.Length >= 17 + payload[offset] * 6)
        {
            count = payload[offset];
            offset++;
        }
        else if (payload.Length >= 20)
        {
            count = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(offset, 4));
            offset += 4;
        }
        else
        {
            return result;
        }

        for (var i = 0; i < count && offset + 6 <= payload.Length; i++)
        {
            var host = $"{payload[offset]}.{payload[offset + 1]}.{payload[offset + 2]}.{payload[offset + 3]}";
            var port = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(offset + 4, 2));
            offset += 6;
            if (port > 0)
            {
                result.Add(new Ed2kPeer(host, port));
            }
        }

        return result;
    }

    // MARK: - 消息构造

    private byte[] BuildHello()
    {
        if (_profile == Ed2kProfile.Simple)
        {
            var simple = new byte[20];
            _userHash.CopyTo(simple, 0);
            _peerId.CopyTo(simple, 16);
            return Ed2kProtocol.Encode(Ed2kProtocol.MarkerEdonkey, Ed2kOpcode.Hello, simple);
        }

        var writer = new Ed2kWriter();
        writer.U8(0x10);
        writer.Bytes(_userHash);
        writer.U32(0);                 // client id（等待服务器分配）
        writer.U16(ListenPort);
        writer.U32(2);
        writer.StringTag("name", "Siphon");
        writer.StringTag("version", "1.0");
        writer.U32(0);                 // server ip
        writer.U16(0);                 // server port
        return Ed2kProtocol.Encode(Ed2kProtocol.MarkerEdonkey, Ed2kOpcode.WireHello, writer.Data);
    }

    private byte[] BuildEmuleInfo()
    {
        var writer = new Ed2kWriter();
        writer.U16(0x3C);
        writer.U32(0);
        return Ed2kProtocol.Encode(Ed2kProtocol.MarkerEmule, Ed2kOpcode.WireHello, writer.Data);
    }

    private byte[] BuildLogin()
    {
        if (_profile == Ed2kProfile.Simple)
        {
            return Ed2kProtocol.Encode(Ed2kProtocol.MarkerEdonkey, Ed2kOpcode.Login, _userHash);
        }

        var writer = new Ed2kWriter();
        writer.Bytes(_userHash);
        writer.U32(0);
        writer.U16(ListenPort);
        writer.U32(2);
        writer.StringTag("name", "Siphon");
        writer.StringTag("version", "1.0");
        return Ed2kProtocol.Encode(Ed2kProtocol.MarkerEdonkey, Ed2kOpcode.WireLogin, writer.Data);
    }

    private byte[] BuildServerStatus()
    {
        var opcode = _profile == Ed2kProfile.Simple ? Ed2kOpcode.ServerStatus : Ed2kOpcode.WireServerStatus;
        return Ed2kProtocol.Encode(Ed2kProtocol.MarkerEdonkey, opcode);
    }

    private byte[] BuildFileSearch(byte[] fileHash, long size)
    {
        if (_profile == Ed2kProfile.Simple)
        {
            var payload = new byte[24];
            fileHash.CopyTo(payload, 0);
            BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(16, 8), (ulong)size);
            return Ed2kProtocol.Encode(Ed2kProtocol.MarkerEdonkey, Ed2kOpcode.FileSearch, payload);
        }

        var writer = new Ed2kWriter();
        writer.Bytes(fileHash);
        if (size <= uint.MaxValue)
        {
            writer.U32((uint)size);
        }
        else
        {
            writer.U32(0);
            writer.U64((ulong)size);
        }

        return Ed2kProtocol.Encode(Ed2kProtocol.MarkerEdonkey, Ed2kOpcode.WireGetSources, writer.Data);
    }

    private byte[] BuildFileStatus(byte[] fileHash)
    {
        var opcode = _profile == Ed2kProfile.Simple ? Ed2kOpcode.FileStatus : Ed2kOpcode.WireStartUpload;
        return Ed2kProtocol.Encode(Ed2kProtocol.MarkerEdonkey, opcode, fileHash);
    }

    private byte[] BuildStartUpload(byte[] fileHash) =>
        Ed2kProtocol.Encode(Ed2kProtocol.MarkerEdonkey, Ed2kOpcode.WireStartUpload, fileHash);

    private byte[] BuildRequestParts(byte[] fileHash, long start, long end, bool use64)
    {
        if (_profile == Ed2kProfile.Simple)
        {
            var payload = new byte[28];
            fileHash.CopyTo(payload, 0);
            BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(16, 8), (ulong)start);
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(24, 4), (uint)(end - start));
            return Ed2kProtocol.Encode(Ed2kProtocol.MarkerEdonkey, Ed2kOpcode.FileRequest, payload);
        }

        if (use64)
        {
            var writer = new Ed2kWriter();
            writer.Bytes(fileHash);
            writer.U64((ulong)start);
            writer.U64((ulong)end);
            return Ed2kProtocol.Encode(Ed2kProtocol.MarkerEmule, Ed2kOpcode.WireRequestParts64, writer.Data);
        }

        var request = new byte[40];
        fileHash.CopyTo(request, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(16, 4), (uint)start);
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(28, 4), (uint)end);
        return Ed2kProtocol.Encode(Ed2kProtocol.MarkerEdonkey, Ed2kOpcode.WireRequestParts, request);
    }

    private byte[] BuildEndOfDownload(byte[] fileHash)
    {
        var opcode = _profile == Ed2kProfile.Simple ? Ed2kOpcode.EndOfDownload : Ed2kOpcode.WireEndOfDownload;
        return Ed2kProtocol.Encode(Ed2kProtocol.MarkerEdonkey, opcode, fileHash);
    }

    private byte[] BuildCancelTransfer(byte[] fileHash)
    {
        var opcode = _profile == Ed2kProfile.Simple ? Ed2kOpcode.CancelTransfer : Ed2kOpcode.WireCancelTransfer;
        return Ed2kProtocol.Encode(Ed2kProtocol.MarkerEdonkey, opcode, fileHash);
    }

    private static bool IsServerHandshake(Ed2kFrame frame) =>
        frame.Opcode is Ed2kOpcode.WireIdChange or Ed2kOpcode.WireServerIdent or Ed2kOpcode.ServerStatus;

    // MARK: - 传输

    private async Task TransferAsync(
        Ed2kLink link, byte[] fileHash, IReadOnlyList<Ed2kPeer> peers, string destination,
        IProgress<TransferProgress>? progress, CancellationToken ct)
    {
        var total = link.Size;
        var use64 = total > uint.MaxValue;
        var blockCount = (int)((total + Ed2kProtocol.BlockSize - 1) / Ed2kProtocol.BlockSize);
        var directory = Path.GetDirectoryName(Path.GetFullPath(destination));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var partPath = destination + ".siphon-part";
        await using var file = new FileStream(destination, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read,
            Ed2kProtocol.BlockSize, FileOptions.RandomAccess);
        if (file.Length != total)
        {
            SparseFile.Preallocate(file, total); // 稀疏预分配，取消后已写入的块可续传
        }

        var map = BlockMap.Load(partPath, link.Hash, total, Ed2kProtocol.BlockSize, blockCount);
        var known = map.ReceivedCount;
        var started = DateTimeOffset.UtcNow;
        var connectedPeers = 0;
        var cancelSent = false;

        void Report(long downloaded)
        {
            var elapsed = (DateTimeOffset.UtcNow - started).TotalSeconds;
            var speed = elapsed > 0 ? downloaded / elapsed : 0;
            progress?.Report(new TransferProgress(downloaded, total, speed, connectedPeers));
        }

        Report(known * (long)Ed2kProtocol.BlockSize);

        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var missing = Enumerable.Range(0, blockCount).Where(i => !map[i]).ToList();
                if (missing.Count == 0)
                {
                    break;
                }

                var progressed = false;
                foreach (var peer in peers)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!missing.Any(i => !map[i]))
                    {
                        break;
                    }

                    try
                    {
                        var got = await DrainPeerAsync(peer, fileHash, total, use64, map, file, blockCount, ct).ConfigureAwait(false);
                        if (got > 0)
                        {
                            progressed = true;
                            connectedPeers++;
                            Report(map.ReceivedCount * (long)Ed2kProtocol.BlockSize);
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex) when (ex is IOException or SocketException or InvalidDataException or InvalidOperationException)
                    {
                        // 单个源失败不影响其他源；全部失败时下面明确报错。
                    }
                }

                if (!progressed)
                {
                    throw new IOException(L10n.T("eD2K 下载不完整：仍有 {0}/{1} 个分块未取到（{2} 个源均不可用）", missing.Count, blockCount, peers.Count));
                }
            }

            Report(total);
        }
        catch (OperationCanceledException) when (!cancelSent)
        {
            cancelSent = true;
            // 尽力通知对端；无论成功与否都保留部分文件与块位图供续传。
            try
            {
                using var cancelClient = new TcpClient();
                await cancelClient.ConnectAsync(peers[0].Host, peers[0].Port, CancellationToken.None).ConfigureAwait(false);
                var cancelStream = cancelClient.GetStream();
                await SendAsync(cancelStream, BuildCancelTransfer(fileHash), CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // 取消通知失败不影响保留续传状态。
            }

            throw;
        }
        finally
        {
            map.Save(partPath, link.Hash, total, Ed2kProtocol.BlockSize);
            await file.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }

        // 最终哈希校验：损坏/伪造的块绝不能被报告为成功。
        var hashes = await new Ed2kChunkHasher(file, total).ComputeAsync(ct).ConfigureAwait(false);
        var actual = Convert.ToHexString(Ed2kChunkHasher.Combine(hashes));
        if (!string.Equals(actual, link.Hash, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(L10n.T("eD2K 校验失败：期望 {0}，实际 {1}", link.Hash, actual));
        }

        File.Delete(partPath);
    }

    private async Task<int> DrainPeerAsync(
        Ed2kPeer peer, byte[] fileHash, long total, bool use64, BlockMap map,
        FileStream file, int blockCount, CancellationToken ct)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(peer.Host, peer.Port, ct).ConfigureAwait(false);
        var stream = client.GetStream();

        await SendAsync(stream, BuildHello(), ct).ConfigureAwait(false);
        if (_profile == Ed2kProfile.Emule)
        {
            await SendAsync(stream, BuildEmuleInfo(), ct).ConfigureAwait(false);
        }

        var handshakeOk = false;
        for (var i = 0; i < 12; i++)
        {
            var frame = await Ed2kProtocol.ReadFrameAsync(stream, ct, _timeoutMs).ConfigureAwait(false);
            if (frame.Marker == Ed2kProtocol.MarkerEdonkey && frame.Opcode == Ed2kOpcode.WireNoSuchFile)
            {
                throw new InvalidOperationException(L10n.T("eD2K 节点报告无此文件"));
            }

            if (frame.Opcode is Ed2kOpcode.WireHelloAnswer or Ed2kOpcode.WireHello or Ed2kOpcode.FileStatus)
            {
                handshakeOk = true;
                break;
            }
        }

        if (!handshakeOk)
        {
            throw new InvalidOperationException(L10n.T("eD2K 握手未收到 HELLO 应答"));
        }

        if (_profile == Ed2kProfile.Simple)
        {
            await SendAsync(stream, BuildLogin(), ct).ConfigureAwait(false);
            await SendAsync(stream, BuildFileStatus(fileHash), ct).ConfigureAwait(false);
        }
        else
        {
            await SendAsync(stream, BuildStartUpload(fileHash), ct).ConfigureAwait(false);
        }

        if (_profile == Ed2kProfile.Emule)
        {
            var accepted = false;
            for (var i = 0; i < 12; i++)
            {
                var frame = await Ed2kProtocol.ReadFrameAsync(stream, ct, _timeoutMs).ConfigureAwait(false);
                if (frame.Opcode == Ed2kOpcode.WireAcceptUpload)
                {
                    accepted = true;
                    break;
                }

                if (frame.Opcode == Ed2kOpcode.WireNoSuchFile)
                {
                    throw new InvalidOperationException(L10n.T("eD2K 节点报告无此文件"));
                }
            }

            if (!accepted)
            {
                throw new InvalidOperationException(L10n.T("eD2K 节点未允许上传（可能仍在队列中）"));
            }
        }

        var received = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var batch = Enumerable.Range(0, blockCount).Where(i => !map[i]).Take(3).ToArray();
            if (batch.Length == 0)
            {
                break;
            }

            foreach (var index in batch)
            {
                var start = (long)index * Ed2kProtocol.BlockSize;
                var end = Math.Min(start + Ed2kProtocol.BlockSize, total);
                await SendAsync(stream, BuildRequestParts(fileHash, start, end, use64), ct).ConfigureAwait(false);
            }

            var gotInBatch = 0;
            for (var i = 0; i < batch.Length; i++)
            {
                var frame = await Ed2kProtocol.ReadFrameAsync(stream, ct, _timeoutMs).ConfigureAwait(false);
                if (frame.Opcode == Ed2kOpcode.WireNoSuchFile ||
                    frame.Opcode == Ed2kOpcode.WireOutOfParts ||
                    frame.Opcode == Ed2kOpcode.EndOfDownload ||
                    frame.Opcode == Ed2kOpcode.WireEndOfDownload ||
                    frame.Opcode == Ed2kOpcode.FileStatus ||
                    frame.Opcode == Ed2kOpcode.ServerStatus)
                {
                    continue;
                }

                if (!TryParsePart(frame, fileHash, total, out var partStart, out var partData))
                {
                    continue;
                }

                var index = (int)(partStart / Ed2kProtocol.BlockSize);
                if (index < 0 || index >= blockCount || map[index])
                {
                    continue;
                }

                var expectedStart = (long)index * Ed2kProtocol.BlockSize;
                var expectedEnd = Math.Min(expectedStart + Ed2kProtocol.BlockSize, total);
                if (partStart != expectedStart || partStart + partData.Length != expectedEnd)
                {
                    throw new InvalidDataException(L10n.T("eD2K 分块偏移越界"));
                }

                file.Position = partStart;
                await file.WriteAsync(partData, ct).ConfigureAwait(false);
                map[index] = true;
                received++;
                gotInBatch++;
            }

            if (gotInBatch == 0)
            {
                break;
            }
        }

        try
        {
            await SendAsync(stream, BuildEndOfDownload(fileHash), CancellationToken.None).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // END_OF_DOWNLOAD 是礼貌性通知，失败不影响已落盘的数据。
        }

        return received;
    }

    private static bool TryParsePart(Ed2kFrame frame, byte[] fileHash, long total, out long start, out byte[] data)
    {
        start = 0;
        data = Array.Empty<byte>();
        var payload = frame.Payload;
        if (payload.Length < 24 ||
            (frame.Opcode == Ed2kOpcode.FileData && payload.Length < 28))
        {
            return false;
        }

        for (var i = 0; i < fileHash.Length; i++)
        {
            if (payload[i] != fileHash[i])
            {
                return false;
            }
        }

        long end;
        int offset;
        if (frame.Marker == Ed2kProtocol.MarkerEmule && frame.Opcode == Ed2kOpcode.WireSendingPart64)
        {
            if (payload.Length < 32)
            {
                return false;
            }

            start = (long)BinaryPrimitives.ReadUInt64LittleEndian(payload.AsSpan(16, 8));
            end = (long)BinaryPrimitives.ReadUInt64LittleEndian(payload.AsSpan(24, 8));
            offset = 32;
        }
        else if (frame.Opcode == Ed2kOpcode.FileData)
        {
            start = (long)BinaryPrimitives.ReadUInt64LittleEndian(payload.AsSpan(16, 8));
            var length = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(24, 4));
            end = start + length;
            offset = 28;
        }
        else
        {
            start = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(16, 4));
            end = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(20, 4));
            offset = 24;
        }

        if (start < 0 || end < start || end > total || payload.Length - offset != end - start)
        {
            return false;
        }

        data = payload.AsSpan(offset).ToArray();
        return true;
    }

    private static async Task SendAsync(NetworkStream stream, byte[] frame, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(8000);
        try
        {
            await stream.WriteAsync(frame, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IOException(L10n.T("eD2K 写入超时"));
        }
    }

    // MARK: - 断点续传位图

    private sealed class BlockMap
    {
        private const string Magic = "SIPHON-ED2K-PART1";
        private readonly byte[] _bits;

        private BlockMap(int count) => _bits = new byte[(count + 7) / 8];

        public int ReceivedCount
        {
            get
            {
                var count = 0;
                foreach (var value in _bits)
                {
                    count += BitOperations.PopCount((uint)value);
                }

                return count;
            }
        }

        public bool this[int index]
        {
            get => (_bits[index / 8] & (1 << (index % 8))) != 0;
            set
            {
                var mask = 1 << (index % 8);
                if (value)
                {
                    _bits[index / 8] |= (byte)mask;
                }
                else
                {
                    _bits[index / 8] &= (byte)~mask;
                }
            }
        }

        public static BlockMap Load(string path, string hashHex, long size, int blockSize, int blockCount)
        {
            var map = new BlockMap(blockCount);
            if (!File.Exists(path))
            {
                return map;
            }

            try
            {
                var bytes = File.ReadAllBytes(path);
                var text = Encoding.ASCII.GetString(bytes);
                var lines = text.Split('\n', 5);
                if (lines.Length < 5 || lines[0] != Magic ||
                    !string.Equals(lines[1], hashHex, StringComparison.OrdinalIgnoreCase) ||
                    !long.TryParse(lines[2], out var storedSize) || storedSize != size ||
                    !int.TryParse(lines[3], out var storedBlockSize) || storedBlockSize != blockSize)
                {
                    return map;
                }

                var headerLength = lines.Take(4).Sum(line => line.Length + 1);
                var available = Math.Min(map._bits.Length, bytes.Length - headerLength);
                if (available > 0)
                {
                    bytes.AsSpan(headerLength, available).CopyTo(map._bits);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
            {
                // 损坏的续传文件直接丢弃，不伪造进度。
            }

            return map;
        }

        public void Save(string path, string hashHex, long size, int blockSize)
        {
            try
            {
                var header = Encoding.ASCII.GetBytes(
                    $"{Magic}\n{hashHex}\n{size.ToString(CultureInfo.InvariantCulture)}\n{blockSize.ToString(CultureInfo.InvariantCulture)}\n");
                var bytes = new byte[header.Length + _bits.Length];
                header.CopyTo(bytes, 0);
                _bits.CopyTo(bytes, header.Length);
                File.WriteAllBytes(path, bytes);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 位图保存失败不应改变已下载的数据；下次会重新下载全部分块。
            }
        }
    }

    /// <summary>eD2K 小端写入器。</summary>
    private sealed class Ed2kWriter
    {
        private readonly List<byte> _data = new();

        public byte[] Data => _data.ToArray();

        public void U8(byte value) => _data.Add(value);

        public void U16(ushort value)
        {
            Span<byte> buffer = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(buffer, value);
            _data.AddRange(buffer.ToArray());
        }

        public void U32(uint value)
        {
            Span<byte> buffer = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(buffer, value);
            _data.AddRange(buffer.ToArray());
        }

        public void U64(ulong value)
        {
            Span<byte> buffer = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(buffer, value);
            _data.AddRange(buffer.ToArray());
        }

        public void Bytes(ReadOnlySpan<byte> value) => _data.AddRange(value.ToArray());

        public void StringTag(string name, string value)
        {
            U8(0x02);
            var nameBytes = Encoding.UTF8.GetBytes(name);
            U16((ushort)nameBytes.Length);
            Bytes(nameBytes);
            var valueBytes = Encoding.UTF8.GetBytes(value);
            U16((ushort)valueBytes.Length);
            Bytes(valueBytes);
        }
    }
}

// MARK: - IFeatureService 服务

