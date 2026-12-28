using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
namespace Siphon.Core;


/// <summary>file:// 与 data: URI 的本地落盘引擎。</summary>
public sealed class LocalFileEngine : IDownloadEngine
{
    private readonly int _chunkSize;

    public LocalFileEngine(int chunkSize = 1024 * 1024)
    {
        if (chunkSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(chunkSize));
        }

        _chunkSize = chunkSize;
    }

    public string Name => "local";

    public bool CanHandle(DownloadTask task) =>
        task is not null &&
        (task.Protocol.Equals("file", StringComparison.OrdinalIgnoreCase) ||
         task.Protocol.Equals("data", StringComparison.OrdinalIgnoreCase) ||
         task.Source.StartsWith("file://", StringComparison.OrdinalIgnoreCase) ||
         task.Source.StartsWith("data:", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 按任务的 x-siphon-conflict 头（回落到 ConflictPolicy）决定目标路径。
    /// 返回 null 表示 skip。
    /// </summary>
    public static string? ResolveDestination(string destination, DownloadTask task)
    {
        var policy = task.ConflictPolicy;
        if (task.Headers.TryGetValue("x-siphon-conflict", out var header) && !string.IsNullOrWhiteSpace(header))
        {
            policy = header.Trim();
        }

        if (!File.Exists(destination) && !Directory.Exists(destination))
        {
            return destination;
        }

        switch (policy.ToLowerInvariant())
        {
            case "overwrite":
                return destination;
            case "skip":
                return null;
            case "rename":
                var directory = Path.GetDirectoryName(Path.GetFullPath(destination)) ?? ".";
                var stem = Path.GetFileNameWithoutExtension(destination);
                var extension = Path.GetExtension(destination);
                for (var i = 1; i < 10_000; i++)
                {
                    var candidate = Path.Combine(directory, $"{stem} ({i}){extension}");
                    if (!File.Exists(candidate) && !Directory.Exists(candidate))
                    {
                        return candidate;
                    }
                }

                throw new IOException(L10n.T("无法为已存在的文件生成新名称：{0}", destination));
            case "refuse":
            case "ask":
            default:
                throw new IOException(L10n.T("目标文件已存在且冲突策略为 {0}：{1}", policy, destination));
        }
    }

    public async Task RunAsync(DownloadTask task, IProgress<TransferProgress> progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(task);
        var target = ResolveDestination(task.Destination, task);
        if (target is null)
        {
            task.Downloaded = 0;
            task.Total = 0;
            return; // skip：保留已有文件，不伪造字节数
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(target));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        if (task.Source.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            if (!DataUriCodec.TryDecode(task.Source, out var payload, out var error))
            {
                throw new FormatException(error);
            }

            await File.WriteAllBytesAsync(target, payload.Bytes, cancellationToken).ConfigureAwait(false);
            task.Total = payload.Bytes.Length;
            task.Downloaded = payload.Bytes.Length;
            progress?.Report(new TransferProgress(payload.Bytes.Length, payload.Bytes.Length, 0, 0));
            return;
        }

        if (!task.Source.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(L10n.T("LocalFileEngine 不支持的源：{0}", task.Source));
        }

        var sourcePath = Uri.UnescapeDataString(new Uri(task.Source).LocalPath);
        if (!File.Exists(sourcePath))
        {
            throw new FileNotFoundException(L10n.T("本地文件不存在：{0}", sourcePath));
        }

        var result = await CopyFileAsync(sourcePath, target, _chunkSize, progress, cancellationToken).ConfigureAwait(false);
        task.Total = result.Bytes;
        task.Downloaded = result.Bytes;
    }

    /// <summary>分块复制并在流中计算 SHA-256，可被 CLI/REST 服务直接复用。</summary>
    public static async Task<(long Bytes, string Sha256)> CopyFileAsync(
        string sourcePath, string destination, int chunkSize,
        IProgress<TransferProgress>? progress = null, CancellationToken ct = default)
    {
        if (!File.Exists(sourcePath))
        {
            throw new FileNotFoundException(L10n.T("本地文件不存在：{0}", sourcePath));
        }

        if (chunkSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(chunkSize));
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(destination));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var total = new FileInfo(sourcePath).Length;
        var buffer = new byte[chunkSize];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        await using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None);
        var written = 0L;
        var started = DateTimeOffset.UtcNow;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var read = await input.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            hash.AppendData(buffer, 0, read);
            written += read;
            var elapsed = (DateTimeOffset.UtcNow - started).TotalSeconds;
            progress?.Report(new TransferProgress(written, total, elapsed > 0 ? written / elapsed : 0, 0));
        }

        return (written, Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant());
    }
}

/// <summary>外部传输工具的一次执行结果。</summary>

