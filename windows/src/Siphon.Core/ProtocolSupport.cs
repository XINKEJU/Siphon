using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Siphon.Core;

// ---------------------------------------------------------------------------
// B7/B8/B11 — file/data、scp/rsync/nfs/afp、专用链、WebDAV、S3、播放列表、IPFS
// ---------------------------------------------------------------------------

/// <summary>RFC 2397 data: URI 解码结果。</summary>
public sealed record DataUriPayload(byte[] Bytes, string MimeType);

public static class DataUriCodec
{
    /// <summary>解码 data:[&lt;mediatype&gt;][;base64],&lt;data&gt;，支持百分号与 base64 两种形式。</summary>
    public static bool TryDecode(string uri, out DataUriPayload payload, out string error)
    {
        payload = null!;
        error = "";
        if (string.IsNullOrWhiteSpace(uri) || !uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            error = "不是 data: URI";
            return false;
        }

        var comma = uri.IndexOf(',');
        if (comma < 0)
        {
            error = "data: URI 缺少逗号分隔符";
            return false;
        }

        var meta = uri[5..comma].ToLowerInvariant();
        var body = uri[(comma + 1)..];
        var semicolon = meta.IndexOf(';');
        var mime = (semicolon >= 0 ? meta[..semicolon] : meta).Trim();
        if (mime.Length == 0)
        {
            mime = "text/plain";
        }

        byte[] bytes;
        if (meta.Contains(";base64", StringComparison.Ordinal))
        {
            var builder = new StringBuilder(body.Length);
            foreach (var c in body)
            {
                if (char.IsWhiteSpace(c))
                {
                    continue;
                }

                builder.Append(c is '-' ? '+' : c is '_' ? '/' : c);
            }

            var base64 = builder.ToString();
            var remainder = base64.Length % 4;
            if (remainder == 2)
            {
                base64 += "==";
            }
            else if (remainder == 3)
            {
                base64 += "=";
            }
            else if (remainder == 1)
            {
                error = "data: URI 的 base64 内容无效";
                return false;
            }

            try
            {
                bytes = Convert.FromBase64String(base64);
            }
            catch (FormatException)
            {
                error = "data: URI 的 base64 内容无效";
                return false;
            }
        }
        else
        {
            try
            {
                bytes = Encoding.UTF8.GetBytes(Uri.UnescapeDataString(body));
            }
            catch (UriFormatException)
            {
                error = "data: URI 的百分号编码无效";
                return false;
            }
        }

        payload = new DataUriPayload(bytes, mime);
        return true;
    }

    public static byte[] Decode(string uri)
    {
        if (!TryDecode(uri, out var payload, out var error))
        {
            throw new FormatException(error);
        }

        return payload.Bytes;
    }

    public static string Encode(byte[] data, string mimeType = "application/octet-stream") =>
        $"data:{mimeType};base64,{Convert.ToBase64String(data)}";
}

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

                throw new IOException($"无法为已存在的文件生成新名称：{destination}");
            case "refuse":
            case "ask":
            default:
                throw new IOException($"目标文件已存在且冲突策略为 {policy}：{destination}");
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
            throw new InvalidOperationException($"LocalFileEngine 不支持的源：{task.Source}");
        }

        var sourcePath = Uri.UnescapeDataString(new Uri(task.Source).LocalPath);
        if (!File.Exists(sourcePath))
        {
            throw new FileNotFoundException($"本地文件不存在：{sourcePath}");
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
            throw new FileNotFoundException($"本地文件不存在：{sourcePath}");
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
public sealed record ToolResult(string Command, int ExitCode, string Output);

/// <summary>scp / rsync / NFS / AFP 传输引擎；所有参数经 ArgumentList 传递，无 shell 注入。</summary>
public sealed class ScpRsyncEngine : IDownloadEngine
{
    public string Name => "system";

    public bool CanHandle(DownloadTask task) =>
        task is not null &&
        (task.Protocol is "scp" or "rsync" or "nfs" or "afp" ||
         task.Source.StartsWith("scp://", StringComparison.OrdinalIgnoreCase) ||
         task.Source.StartsWith("rsync://", StringComparison.OrdinalIgnoreCase) ||
         task.Source.StartsWith("nfs://", StringComparison.OrdinalIgnoreCase) ||
         task.Source.StartsWith("afp://", StringComparison.OrdinalIgnoreCase) ||
         LooksLikeScpSpecifier(task.Source));

    public async Task RunAsync(DownloadTask task, IProgress<TransferProgress> progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(task);
        var kind = NormalizeKind(task.Protocol, task.Source);
        var result = await ExecuteAsync(kind, task.Source, task.Destination, null, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            throw new IOException($"{kind} 传输失败（退出码 {result.ExitCode}）：{result.Output}");
        }

        if (File.Exists(task.Destination))
        {
            var size = new FileInfo(task.Destination).Length;
            progress?.Report(new TransferProgress(size, size, 0, 0));
        }
    }

    public static string NormalizeKind(string protocol, string source)
    {
        if (!string.IsNullOrWhiteSpace(protocol) &&
            protocol is not ("http" or "https" or "file" or "data"))
        {
            return protocol.ToLowerInvariant() switch
            {
                "sftp" => "scp",
                var value => value
            };
        }

        var lower = source.ToLowerInvariant();
        if (lower.StartsWith("scp://", StringComparison.Ordinal)) return "scp";
        if (lower.StartsWith("rsync://", StringComparison.Ordinal)) return "rsync";
        if (lower.StartsWith("nfs://", StringComparison.Ordinal)) return "nfs";
        if (lower.StartsWith("afp://", StringComparison.Ordinal)) return "afp";
        throw new ArgumentException($"无法从源推导传输类型：{source}", nameof(source));
    }

    /// <summary>
    /// 执行外部传输。工具不存在或启动失败抛明确异常；命令失败返回非零退出码与输出。
    /// </summary>
    public static async Task<ToolResult> ExecuteAsync(
        string kind, string source, string destination, string? extra = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            throw new ArgumentException("source 不能为空", nameof(source));
        }

        if (string.IsNullOrWhiteSpace(destination))
        {
            throw new ArgumentException("destination 不能为空", nameof(destination));
        }

        return kind.ToLowerInvariant() switch
        {
            "scp" => await RunScpAsync(source, destination, extra, ct).ConfigureAwait(false),
            "rsync" => await RunRsyncAsync(source, destination, extra, ct).ConfigureAwait(false),
            "nfs" or "afp" => await MountAndCopyAsync(kind.ToLowerInvariant(), source, destination, ct).ConfigureAwait(false),
            _ => throw new NotSupportedException($"不支持的传输类型：{kind}（可用 scp/rsync/nfs/afp）")
        };
    }

    private static async Task<ToolResult> RunScpAsync(string source, string destination, string? extra, CancellationToken ct)
    {
        var executable = FindTool("scp");
        var remote = RemoteSpecifier(source, out var port);
        var psi = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-q");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("BatchMode=yes");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("StrictHostKeyChecking=accept-new");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("ConnectTimeout=15");
        if (port.HasValue)
        {
            psi.ArgumentList.Add("-P");
            psi.ArgumentList.Add(port.Value.ToString(CultureInfo.InvariantCulture));
        }

        foreach (var token in Tokenize(extra))
        {
            psi.ArgumentList.Add(token);
        }

        psi.ArgumentList.Add(remote);
        psi.ArgumentList.Add(destination);

        return await ExecuteProcessAsync(psi, ct).ConfigureAwait(false);
    }

    private static async Task<ToolResult> RunRsyncAsync(string source, string destination, string? extra, CancellationToken ct)
    {
        var executable = FindTool("rsync");
        var remote = RemoteSpecifier(source, out _);
        var psi = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-av");
        psi.ArgumentList.Add("--partial");
        psi.ArgumentList.Add("--progress");
        foreach (var token in Tokenize(extra))
        {
            psi.ArgumentList.Add(token);
        }

        psi.ArgumentList.Add(remote);
        psi.ArgumentList.Add(destination);

        return await ExecuteProcessAsync(psi, ct).ConfigureAwait(false);
    }

    private static async Task<ToolResult> MountAndCopyAsync(string kind, string source, string destination, CancellationToken ct)
    {
        var uri = new Uri(source);
        var host = uri.Host;
        if (string.IsNullOrEmpty(host))
        {
            throw new FormatException($"无效的 {kind} 地址：{source}");
        }

        var remotePath = Uri.UnescapeDataString(uri.AbsolutePath).TrimStart('/');
        if (OperatingSystem.IsWindows())
        {
            var net = FindTool("net");
            var drive = FindFreeDriveLetter();
            var share = $@"\\{host}\{remotePath.Replace('/', '\\')}";
            var mount = new ProcessStartInfo(net)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            mount.ArgumentList.Add("use");
            mount.ArgumentList.Add(drive);
            mount.ArgumentList.Add(share);
            if (!string.IsNullOrEmpty(uri.UserInfo))
            {
                mount.ArgumentList.Add("/user:" + uri.UserInfo);
            }

            var mountResult = await ExecuteProcessAsync(mount, ct).ConfigureAwait(false);
            if (mountResult.ExitCode != 0)
            {
                throw new InvalidOperationException($"net use 挂载失败：{mountResult.Output}");
            }

            try
            {
                CopyFromMount(drive + Path.DirectorySeparatorChar, remotePath, destination);
                return mountResult;
            }
            finally
            {
                var unmount = new ProcessStartInfo(net)
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                unmount.ArgumentList.Add("use");
                unmount.ArgumentList.Add(drive);
                unmount.ArgumentList.Add("/delete");
                unmount.ArgumentList.Add("/y");
                await ExecuteProcessAsync(unmount, CancellationToken.None).ConfigureAwait(false);
            }
        }

        var mountExecutable = FindTool("mount");
        var mountPoint = Path.Combine(Path.GetTempPath(), $"siphon-{kind}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(mountPoint);
        var spec = $"{host}:{(remotePath.Length == 0 ? "/" : "/" + remotePath)}";
        var mountPsi = new ProcessStartInfo(mountExecutable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        mountPsi.ArgumentList.Add("-t");
        mountPsi.ArgumentList.Add(kind);
        mountPsi.ArgumentList.Add("-o");
        mountPsi.ArgumentList.Add("ro");
        mountPsi.ArgumentList.Add(spec);
        mountPsi.ArgumentList.Add(mountPoint);
        var result = await ExecuteProcessAsync(mountPsi, ct).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            Directory.Delete(mountPoint, true);
            throw new InvalidOperationException($"mount -t {kind} 失败（需要本机挂载权限）：{result.Output}");
        }

        try
        {
            CopyFromMount(mountPoint, remotePath, destination);
            return result;
        }
        finally
        {
            var umount = new ProcessStartInfo(FindTool("umount"))
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            umount.ArgumentList.Add(mountPoint);
            await ExecuteProcessAsync(umount, CancellationToken.None).ConfigureAwait(false);
            try
            {
                Directory.Delete(mountPoint, true);
            }
            catch (IOException)
            {
                // 卸载后目录可能被远程文件系统清理。
            }
        }
    }

    private static void CopyFromMount(string mountRoot, string remotePath, string destination)
    {
        var fileName = Path.GetFileName(remotePath);
        if (fileName.Length == 0)
        {
            CopyTree(mountRoot, destination);
            return;
        }

        var matches = Directory.EnumerateFiles(mountRoot, fileName, SearchOption.AllDirectories).ToList();
        if (matches.Count == 0)
        {
            throw new FileNotFoundException($"挂载点中找不到文件：{fileName}");
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(destination));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.Copy(matches[0], destination, true);
    }

    private static void CopyTree(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            var target = Path.Combine(destination, relative);
            var parent = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            File.Copy(file, target, true);
        }
    }

    private static async Task<ToolResult> ExecuteProcessAsync(ProcessStartInfo psi, CancellationToken ct)
    {
        var command = psi.FileName + " " + string.Join(" ", psi.ArgumentList.Select(QuoteArgument));
        using var process = new Process { StartInfo = psi };
        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException($"无法启动外部工具：{psi.FileName}");
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new InvalidOperationException($"无法启动外部工具 {psi.FileName}：{ex.Message}");
        }

        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }

            throw;
        }

        var output = (await stdout.ConfigureAwait(false) + "\n" + await stderr.ConfigureAwait(false)).Trim();
        return new ToolResult(command, process.ExitCode, output);
    }

    private static string QuoteArgument(string argument) =>
        argument.Contains(' ') || argument.Contains('"') ? "\"" + argument.Replace("\"", "\\\"") + "\"" : argument;

    private static IEnumerable<string> Tokenize(string? extra)
    {
        if (string.IsNullOrWhiteSpace(extra))
        {
            yield break;
        }

        foreach (Match match in Regex.Matches(extra, "\"[^\"]*\"|'[^']*'|\\S+"))
        {
            yield return match.Value.Trim('"', '\'');
        }
    }

    private static string RemoteSpecifier(string source, out int? port)
    {
        port = null;
        if (source.StartsWith("scp://", StringComparison.OrdinalIgnoreCase))
        {
            var uri = new Uri(source);
            if (!uri.IsDefaultPort)
            {
                port = uri.Port;
            }

            var host = string.IsNullOrEmpty(uri.UserInfo) ? uri.Host : $"{uri.UserInfo}@{uri.Host}";
            return $"{host}:{(uri.AbsolutePath.Length == 0 ? "/" : uri.AbsolutePath)}";
        }

        if (source.StartsWith("rsync://", StringComparison.OrdinalIgnoreCase))
        {
            var uri = new Uri(source);
            var host = string.IsNullOrEmpty(uri.UserInfo) ? uri.Host : $"{uri.UserInfo}@{uri.Host}";
            return $"{host}:{(uri.AbsolutePath.Length == 0 ? "/" : uri.AbsolutePath)}";
        }

        if (LooksLikeScpSpecifier(source))
        {
            return source;
        }

        throw new FormatException($"不是有效的 scp/rsync 源：{source}");
    }

    private static bool LooksLikeScpSpecifier(string source) =>
        source.Contains('@') && source.Contains(':') &&
        source.IndexOf('@') < source.IndexOf(':');

    private static string FindFreeDriveLetter()
    {
        var used = DriveInfo.GetDrives().Select(d => d.Name[0]).ToHashSet();
        for (var c = 'D'; c <= 'Z'; c++)
        {
            if (!used.Contains(c))
            {
                return c + @":\";
            }
        }

        throw new InvalidOperationException("没有可用的盘符用于挂载网络共享");
    }

    /// <summary>在 PATH 与常见安装位置查找可执行文件；找不到时给出明确错误。</summary>
    public static string FindTool(string name)
    {
        var candidates = OperatingSystem.IsWindows()
            ? new[] { name + ".exe", name + ".cmd", name }
            : new[] { name };

        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var candidate in candidates)
            {
                var full = Path.Combine(directory.Trim(), candidate);
                if (File.Exists(full))
                {
                    return full;
                }
            }
        }

        if (OperatingSystem.IsWindows() && name is "scp" or "ssh")
        {
            var system32 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "OpenSSH", name + ".exe");
            if (File.Exists(system32))
            {
                return system32;
            }
        }

        throw new InvalidOperationException(
            $"未找到 {name} 可执行文件；请安装对应工具（OpenSSH / rsync / 系统挂载工具）并加入 PATH。");
    }
}

/// <summary>迅雷 / 快车 / QQ 旋风专用链与 magnet / 普通 URL 的解析。</summary>
public static class SpecialLinkResolver
{
    private static readonly Regex UrlPattern = new(
        @"(?i)(?:https?|ftp|ftps|ed2k|magnet|thunder|flashget|qqdl)(?::|\?)[^\s""'<>\\\[\]]+",
        RegexOptions.Compiled);

    public static bool TryResolve(string input, out string resolved, out string? name)
    {
        resolved = "";
        name = null;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        var raw = input.Trim();
        var marker = raw.IndexOf("://", StringComparison.Ordinal);

        if (raw.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
        {
            resolved = raw;
            name = NameFromMagnet(raw);
            return true;
        }

        if (marker < 0)
        {
            return false;
        }

        var scheme = raw[..marker].ToLowerInvariant();
        switch (scheme)
        {
            case "thunder":
            case "flashget":
            case "qqdl":
                var payload = raw[(marker + 3)..];
                if (scheme == "flashget")
                {
                    var amp = payload.IndexOf('&');
                    if (amp >= 0)
                    {
                        payload = payload[..amp];
                    }
                }

                var question = payload.IndexOf('?');
                if (question >= 0 && !payload[..question].Contains('='))
                {
                    payload = payload[..question];
                }

                if (!TryBase64(payload, out var decoded))
                {
                    return false;
                }

                var text = Encoding.UTF8.GetString(decoded);
                if (!TryFirstUrl(text, out resolved))
                {
                    return false;
                }

                name = NameFromUrl(resolved);
                return true;

            case "http":
            case "https":
            case "ftp":
            case "ftps":
            case "ed2k":
            case "file":
            case "data":
            case "ipfs":
            case "ipns":
            case "webdav":
            case "webdavs":
            case "rsync":
            case "scp":
            case "s3":
                resolved = raw;
                name = NameFromUrl(raw);
                return true;

            default:
                return false;
        }
    }

    private static bool TryBase64(string payload, out byte[] decoded)
    {
        decoded = Array.Empty<byte>();
        var builder = new StringBuilder();
        foreach (var c in payload)
        {
            if (c == '-') builder.Append('+');
            else if (c == '_') builder.Append('/');
            else if (!char.IsWhiteSpace(c)) builder.Append(c);
        }

        var value = builder.ToString();
        var remainder = value.Length % 4;
        if (remainder == 2) value += "==";
        else if (remainder == 3) value += "=";
        else if (remainder == 1) return false;

        try
        {
            decoded = Convert.FromBase64String(value);
            return decoded.Length > 0;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool TryFirstUrl(string text, out string result)
    {
        result = "";
        var match = UrlPattern.Match(text);
        if (!match.Success)
        {
            return false;
        }

        var candidate = match.Value;
        var trimmed = text.Trim();
        if (trimmed.StartsWith("AA", StringComparison.Ordinal) && trimmed.EndsWith("ZZ", StringComparison.Ordinal) && candidate.EndsWith("ZZ", StringComparison.Ordinal))
        {
            candidate = candidate[..^2];
        }

        candidate = candidate.TrimEnd(',', ';', ')', ']', '}', '"');
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out _))
        {
            return false;
        }

        result = candidate;
        return true;
    }

    private static string? NameFromMagnet(string magnet)
    {
        var match = Regex.Match(magnet, @"(?:[?&])dn=([^&]+)", RegexOptions.IgnoreCase);
        if (!match.Success)
        {
            return null;
        }

        var value = Uri.UnescapeDataString(match.Groups[1].Value).Replace('+', ' ');
        return value.Length == 0 ? null : value;
    }

    private static string? NameFromUrl(string url)
    {
        if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var noQuery = url.Split('?', '#')[0];
        var last = noQuery.TrimEnd('/').Split('/').LastOrDefault();
        if (string.IsNullOrEmpty(last) || last.Equals("ipfs", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        try
        {
            return Uri.UnescapeDataString(last);
        }
        catch (UriFormatException)
        {
            return last;
        }
    }
}

/// <summary>WebDAV PROPFIND 目录列举与 GET 下载。</summary>
public sealed record WebDavEntry(string Name, string Href, bool IsDirectory, long Size, string? LastModified);

public sealed class WebDavClient
{
    private readonly HttpClient _http;
    private readonly string? _authorization;
    private readonly string? _cookie;

    public WebDavClient(HttpClient? httpClient = null, string? user = null, string? password = null, string? cookie = null)
    {
        _http = httpClient ?? new HttpClient();
        _authorization = string.IsNullOrEmpty(user)
            ? null
            : "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password ?? ""}"));
        _cookie = cookie;
    }

    private void ApplyHeaders(HttpRequestMessage request)
    {
        if (_authorization is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", _authorization);
        }

        if (!string.IsNullOrWhiteSpace(_cookie))
        {
            request.Headers.TryAddWithoutValidation("Cookie", _cookie);
        }
    }

    public async Task<IReadOnlyList<WebDavEntry>> ListAsync(string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            throw new FormatException($"无效的 WebDAV URL：{url}");
        }

        using var request = new HttpRequestMessage(new HttpMethod("PROPFIND"), uri);
        request.Headers.TryAddWithoutValidation("Depth", "1");
        request.Content = new StringContent(
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
            "<propfind xmlns=\"DAV:\"><prop><resourcetype/><getcontentlength/>" +
            "<displayname/><getlastmodified/></prop></propfind>",
            Encoding.UTF8, "application/xml");
        ApplyHeaders(request);

        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new IOException($"列出 WebDAV 目录失败：HTTP {(int)response.StatusCode}");
        }

        var xml = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var all = Parse(xml, uri);
        var basePath = uri.AbsolutePath.EndsWith('/') ? uri.AbsolutePath : uri.AbsolutePath + "/";
        return all.Where(entry =>
        {
            if (!Uri.TryCreate(entry.Href, UriKind.RelativeOrAbsolute, out var resolved))
            {
                return false;
            }

            var absolute = resolved.IsAbsoluteUri ? resolved : new Uri(uri, resolved);
            var path = absolute.AbsolutePath.EndsWith('/') ? absolute.AbsolutePath : absolute.AbsolutePath + "/";
            return !string.Equals(path, basePath, StringComparison.Ordinal);
        }).ToArray();
    }

    public async Task<byte[]> DownloadAsync(string url, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyHeaders(request);
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new IOException($"WebDAV 下载失败：HTTP {(int)response.StatusCode}");
        }

        return await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
    }

    /// <summary>解析 RFC 4918 multistatus（支持 DAV: 前缀与默认命名空间）。</summary>
    public static IReadOnlyList<WebDavEntry> Parse(string xml, Uri baseUrl)
    {
        var result = new List<WebDavEntry>();
        var document = XDocument.Parse(xml);
        foreach (var response in document.Descendants().Where(e => e.Name.LocalName == "response"))
        {
            var href = Child(response, "href") ?? "";
            var displayName = Child(response, "displayname") ?? "";
            var sizeText = Child(response, "getcontentlength");
            var modified = Child(response, "getlastmodified");
            var isDirectory = response.Descendants().Any(e => e.Name.LocalName == "collection");
            long.TryParse(sizeText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var size);

            string name;
            if (displayName.Length > 0)
            {
                name = displayName;
            }
            else
            {
                var last = href.TrimEnd('/').Split('/').LastOrDefault() ?? href;
                try
                {
                    name = Uri.UnescapeDataString(last);
                }
                catch (UriFormatException)
                {
                    name = last;
                }
            }

            result.Add(new WebDavEntry(name, href, isDirectory, size, string.IsNullOrEmpty(modified) ? null : modified));
        }

        return result;
    }

    private static string? Child(XElement parent, string localName) =>
        parent.Descendants().FirstOrDefault(e => e.Name.LocalName == localName)?.Value.Trim();
}

/// <summary>AWS Signature Version 4（header 签名与预签名 GET）。</summary>
public sealed record S3SignRequest(
    string Method,
    Uri Url,
    string AccessKey,
    string SecretKey,
    string Region,
    string Service = "s3",
    byte[]? Payload = null,
    DateTimeOffset? Timestamp = null,
    IReadOnlyDictionary<string, string>? Headers = null);

public static class S3Signer
{
    private const string Algorithm = "AWS4-HMAC-SHA256";

    /// <summary>生成 Authorization / X-Amz-Date / X-Amz-Content-Sha256 等请求头。</summary>
    public static IReadOnlyDictionary<string, string> Sign(S3SignRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.AccessKey) || string.IsNullOrWhiteSpace(request.SecretKey))
        {
            throw new ArgumentException("S3 Access Key / Secret Key 未配置");
        }

        if (request.Url is null)
        {
            throw new ArgumentException("S3 URL 不能为空");
        }

        var method = request.Method.ToUpperInvariant();
        var payload = request.Payload ?? Array.Empty<byte>();
        var payloadHash = Sha256Hex(payload);
        var timestamp = (request.Timestamp ?? DateTimeOffset.UtcNow).UtcDateTime;
        var amzDate = timestamp.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var dateStamp = timestamp.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var service = string.IsNullOrWhiteSpace(request.Service) ? "s3" : request.Service.ToLowerInvariant();
        var scope = $"{dateStamp}/{request.Region}/{service}/aws4_request";

        var headers = new SortedDictionary<string, string>(StringComparer.Ordinal);
        headers["host"] = HostOf(request.Url);
        headers["x-amz-content-sha256"] = payloadHash;
        headers["x-amz-date"] = amzDate;
        if (request.Headers is not null)
        {
            foreach (var pair in request.Headers)
            {
                var key = pair.Key.Trim().ToLowerInvariant();
                if (key is "authorization" or "host" or "x-amz-date" or "x-amz-content-sha256")
                {
                    continue;
                }

                headers[key] = pair.Value.Trim();
            }
        }

        var canonicalHeaders = new StringBuilder();
        foreach (var pair in headers)
        {
            canonicalHeaders.Append(pair.Key).Append(':').Append(pair.Value).Append('\n');
        }

        var signedHeaders = string.Join(";", headers.Keys);
        var canonicalRequest = string.Join("\n",
            method,
            CanonicalUri(request.Url),
            CanonicalQuery(request.Url),
            canonicalHeaders.ToString(),
            signedHeaders,
            payloadHash);

        var stringToSign = string.Join("\n", Algorithm, amzDate, scope, Sha256Hex(Encoding.UTF8.GetBytes(canonicalRequest)));
        var signingKey = Hmac(
            Hmac(
                Hmac(
                    Hmac(Encoding.UTF8.GetBytes("AWS4" + request.SecretKey), dateStamp),
                    request.Region),
                service),
            "aws4_request");
        var signature = Hex(Hmac(signingKey, stringToSign));

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Authorization"] = $"{Algorithm} Credential={request.AccessKey}/{scope}, SignedHeaders={signedHeaders}, Signature={signature}",
            ["X-Amz-Date"] = amzDate,
            ["X-Amz-Content-Sha256"] = payloadHash
        };
        return result;
    }

    /// <summary>AWS 文档示例（GET examplebucket/test.txt，2013-05-24）自校验。</summary>
    public static bool SelfTest()
    {
        var sha256Vector = Sha256Hex("abc"u8.ToArray()) ==
            "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";

        var hmacVector = Convert.ToHexString(Hmac(Encoding.UTF8.GetBytes("key"),
            Encoding.UTF8.GetBytes("The quick brown fox jumps over the lazy dog"))).ToLowerInvariant() ==
            "f7bc83f430538424b13298e6aa6fb143ef4d59a14946175997479dbc2d1a3cd8";

        const string accessKey = "AKIAIOSFODNN7EXAMPLE";
        const string secretKey = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY";
        var fixedDate = new DateTimeOffset(2013, 5, 24, 0, 0, 0, TimeSpan.Zero);

        // Header 签名：PUT /test.txt，payload "hello"。
        var headers = Sign(new S3SignRequest("PUT", new Uri("https://examplebucket.s3.amazonaws.com/test.txt"),
            accessKey, secretKey, "us-east-1", "s3", Encoding.UTF8.GetBytes("hello"), fixedDate));
        var headerSignature = ExtractSignature(headers["Authorization"]) ==
            "8e768dc3edf2fb98a21450109ff7e0bc93ec815ed7b35c886ccdd8e25f98e49e";

        // 官方预签名示例（由独立 Python 参考实现交叉验证）。
        var presignedSignature = PresignGetSignature(
            "https://s3.amazonaws.com/examplebucket/test.txt", accessKey, secretKey,
            "us-east-1", "s3", 86400, fixedDate, out _);
        var presignedVector = presignedSignature ==
            "733255ef022bec3f2a8701cd61d4b371f3f28c9f193a1f02279211d48d5193d7";

        return sha256Vector && hmacVector && headerSignature && presignedVector;
    }

    /// <summary>生成预签名 GET 的 URL（S3 / MinIO / R2 等）。</summary>
    public static string PresignGet(string url, string accessKey, string secretKey, string region,
        string service = "s3", int expires = 3600, DateTimeOffset? timestamp = null)
    {
        var signature = PresignGetSignature(url, accessKey, secretKey, region, service, expires, timestamp, out var query);
        var separator = url.Contains('?') ? '&' : '?';
        return $"{url}{separator}{query}&X-Amz-Signature={signature}";
    }

    private static string PresignGetSignature(string url, string accessKey, string secretKey, string region,
        string service, int expires, DateTimeOffset? timestamp, out string canonicalQuery)
    {
        if (string.IsNullOrWhiteSpace(accessKey) || string.IsNullOrWhiteSpace(secretKey))
        {
            throw new ArgumentException("S3 凭据未配置");
        }

        var uri = new Uri(url);
        var date = (timestamp ?? DateTimeOffset.UtcNow).UtcDateTime;
        var amzDate = date.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var dateStamp = date.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var scope = $"{dateStamp}/{region}/{service}/aws4_request";
        var query = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["X-Amz-Algorithm"] = Algorithm,
            ["X-Amz-Credential"] = $"{accessKey}/{scope}",
            ["X-Amz-Date"] = amzDate,
            ["X-Amz-Expires"] = Math.Clamp(expires, 1, 604800).ToString(CultureInfo.InvariantCulture),
            ["X-Amz-SignedHeaders"] = "host"
        };
        // SigV4 的查询串中 '/' 必须Percent编码（与路径规则不同）。
        canonicalQuery = string.Join("&", query.Select(pair => $"{UriEncode(pair.Key, true)}={UriEncode(pair.Value, true)}"));
        var canonicalRequest = string.Join("\n",
            "GET", CanonicalUri(uri), canonicalQuery,
            $"host:{HostOf(uri)}\n", "host", "UNSIGNED-PAYLOAD");
        var stringToSign = string.Join("\n", Algorithm, amzDate, scope, Sha256Hex(Encoding.UTF8.GetBytes(canonicalRequest)));
        var signingKey = Hmac(Hmac(Hmac(Hmac(
            Encoding.UTF8.GetBytes("AWS4" + secretKey), dateStamp), region), service), "aws4_request");
        return Hex(Hmac(signingKey, stringToSign));
    }

    private static string ExtractSignature(string authorization)
    {
        var marker = "Signature=";
        var index = authorization.IndexOf(marker, StringComparison.Ordinal);
        return index < 0 ? "" : authorization[(index + marker.Length)..].Trim();
    }

    private static string HostOf(Uri uri) => uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";

    /// <summary>SigV4 路径编码：unreserved 字符与 '*' 保持原样，'/' 保留为分隔符。</summary>
    private static string CanonicalUri(Uri uri)
    {
        var segments = uri.AbsolutePath.Split('/');
        return string.Join("/", segments.Select(segment => UriEncode(Uri.UnescapeDataString(segment), false)));
    }

    private static string CanonicalQuery(Uri uri)
    {
        if (string.IsNullOrEmpty(uri.Query))
        {
            return "";
        }

        var items = new List<KeyValuePair<string, string>>();
        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=');
            var key = separator < 0 ? pair : pair[..separator];
            var value = separator < 0 ? "" : pair[(separator + 1)..];
            items.Add(new KeyValuePair<string, string>(
                Uri.UnescapeDataString(key), Uri.UnescapeDataString(value)));
        }

        return string.Join("&", items
            .Select(pair => new KeyValuePair<string, string>(UriEncode(pair.Key, true), UriEncode(pair.Value, true)))
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ThenBy(pair => pair.Value, StringComparer.Ordinal)
            .Select(pair => $"{pair.Key}={pair.Value}"));
    }

    internal static string UriEncode(string value, bool encodeSlash)
    {
        var builder = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(value))
        {
            var c = (char)b;
            var unreserved = b is >= (byte)'A' and <= (byte)'Z' || b is >= (byte)'a' and <= (byte)'z' ||
                             b is >= (byte)'0' and <= (byte)'9' || c is '-' or '_' or '.' or '~' or '*';
            if (unreserved || (!encodeSlash && c == '/'))
            {
                builder.Append(c);
            }
            else
            {
                builder.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
            }
        }

        return builder.ToString();
    }

    public static string Sha256Hex(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    public static byte[] Hmac(byte[] key, string data) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(data));

    public static byte[] Hmac(byte[] key, byte[] data) => HMACSHA256.HashData(key, data);

    private static string Hex(byte[] data) => Convert.ToHexString(data).ToLowerInvariant();
}

/// <summary>m3u/m3u8、pls、xspf 播放列表导入。</summary>
public sealed record PlaylistEntry(string Url, string? Name, double? Duration);

public static class PlaylistImporter
{
    public static IReadOnlyList<PlaylistEntry> Parse(string content, string? fileName = null)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return Array.Empty<PlaylistEntry>();
        }

        var text = content.Trim();
        if (text.StartsWith("[playlist]", StringComparison.OrdinalIgnoreCase))
        {
            return ParsePls(text);
        }

        if (text.StartsWith('<'))
        {
            return ParseXspf(text);
        }

        if (text.StartsWith('[') || text.StartsWith('{'))
        {
            return ParseJson(text);
        }

        return ParseM3u(content, fileName);
    }

    private static IReadOnlyList<PlaylistEntry> ParseM3u(string content, string? baseName)
    {
        var entries = new List<PlaylistEntry>();
        string? pendingName = null;
        double? pendingDuration = null;

        foreach (var raw in content.Split('\n'))
        {
            var line = raw.Trim().TrimEnd('\r');
            if (line.Length == 0)
            {
                continue;
            }

            if (line.StartsWith("#EXTINF", StringComparison.OrdinalIgnoreCase))
            {
                var comma = line.IndexOf(',');
                var info = comma >= 0 ? line[8..comma] : line[8..];
                if (double.TryParse(info, NumberStyles.Float, CultureInfo.InvariantCulture, out var duration))
                {
                    pendingDuration = duration;
                }

                pendingName = comma >= 0 && comma + 1 < line.Length ? line[(comma + 1)..].Trim() : null;
                continue;
            }

            if (line.StartsWith('#'))
            {
                continue;
            }

            if (Uri.TryCreate(line, UriKind.Absolute, out var absolute))
            {
                entries.Add(new PlaylistEntry(absolute.AbsoluteUri, pendingName, pendingDuration));
            }
            else if (!string.IsNullOrWhiteSpace(baseName) && Uri.TryCreate(baseName, UriKind.Absolute, out var baseUri)
                     && Uri.TryCreate(baseUri, line, out var relative))
            {
                entries.Add(new PlaylistEntry(relative.AbsoluteUri, pendingName, pendingDuration));
            }

            pendingName = null;
            pendingDuration = null;
        }

        return entries;
    }

    private static IReadOnlyList<PlaylistEntry> ParsePls(string text)
    {
        var files = new Dictionary<int, string>();
        var titles = new Dictionary<int, string>();
        var lengths = new Dictionary<int, double>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim().TrimEnd('\r');
            var separator = line.IndexOf('=');
            if (separator <= 0)
            {
                continue;
            }

            var key = line[..separator].Trim().ToLowerInvariant();
            var value = line[(separator + 1)..].Trim();
            if (key.StartsWith("file", StringComparison.Ordinal) && int.TryParse(key[4..], out var fileIndex))
            {
                files[fileIndex] = value;
            }
            else if (key.StartsWith("title", StringComparison.Ordinal) && int.TryParse(key[5..], out var titleIndex))
            {
                titles[titleIndex] = value;
            }
            else if (key.StartsWith("length", StringComparison.Ordinal) && int.TryParse(key[6..], out var lengthIndex)
                     && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var length))
            {
                lengths[lengthIndex] = length;
            }
        }

        return files.Keys.OrderBy(k => k)
            .Where(k => Uri.TryCreate(files[k], UriKind.Absolute, out _))
            .Select(k => new PlaylistEntry(files[k], titles.GetValueOrDefault(k), lengths.GetValueOrDefault(k, -1) >= 0 ? lengths.GetValueOrDefault(k) : null))
            .ToArray();
    }

    private static IReadOnlyList<PlaylistEntry> ParseXspf(string text)
    {
        var document = XDocument.Parse(text);
        var entries = new List<PlaylistEntry>();
        foreach (var track in document.Descendants().Where(e => e.Name.LocalName == "track"))
        {
            var location = track.Descendants().FirstOrDefault(e => e.Name.LocalName == "location")?.Value.Trim();
            if (string.IsNullOrEmpty(location) || !Uri.TryCreate(location, UriKind.Absolute, out _))
            {
                continue;
            }

            var title = track.Descendants().FirstOrDefault(e => e.Name.LocalName == "title")?.Value.Trim();
            var durationText = track.Descendants().FirstOrDefault(e => e.Name.LocalName == "duration")?.Value.Trim();
            double? duration = null;
            if (double.TryParse(durationText, NumberStyles.Float, CultureInfo.InvariantCulture, out var milliseconds))
            {
                duration = milliseconds / 1000d;
            }

            entries.Add(new PlaylistEntry(location, string.IsNullOrEmpty(title) ? null : title, duration));
        }

        if (entries.Count == 0)
        {
            // ASX / WPL 兜底。
            foreach (var element in document.Descendants())
            {
                string? url = null;
                if (element.Name.LocalName == "ref") url = element.Attribute("href")?.Value;
                else if (element.Name.LocalName == "media") url = element.Attribute("src")?.Value;
                if (!string.IsNullOrEmpty(url) && Uri.TryCreate(url, UriKind.Absolute, out _))
                {
                    entries.Add(new PlaylistEntry(url, null, null));
                }
            }
        }

        return entries;
    }

    private static IReadOnlyList<PlaylistEntry> ParseJson(string text)
    {
        try
        {
            var node = JsonNode.Parse(text);
            var urls = new List<string>();
            if (node is JsonArray array)
            {
                foreach (var item in array)
                {
                    if (item is JsonValue value && value.TryGetValue<string>(out var url)) urls.Add(url);
                    else if (item is JsonObject obj && obj["url"] is JsonValue nested && nested.TryGetValue<string>(out var nestedUrl)) urls.Add(nestedUrl);
                }
            }
            else if (node is JsonObject root && root["urls"] is JsonArray list)
            {
                foreach (var item in list)
                {
                    if (item is JsonValue value && value.TryGetValue<string>(out var url)) urls.Add(url);
                }
            }

            return urls.Where(url => Uri.TryCreate(url, UriKind.Absolute, out _))
                .Select(url => new PlaylistEntry(url, null, null)).ToArray();
        }
        catch (JsonException)
        {
            return Array.Empty<PlaylistEntry>();
        }
    }
}

/// <summary>ipfs://CID/path 与 ipns://name/path 到可配置网关的解析。</summary>
public static class IpfsResolver
{
    public const string DefaultIpfsGateway = "https://ipfs.io/ipfs/";
    public const string DefaultIpnsGateway = "https://ipfs.io/ipns/";

    public static bool TryResolve(string uri, string? gateway, out string url)
    {
        url = "";
        if (string.IsNullOrWhiteSpace(uri))
        {
            return false;
        }

        var value = uri.Trim();
        var isIpns = value.StartsWith("ipns://", StringComparison.OrdinalIgnoreCase);
        var isIpfs = value.StartsWith("ipfs://", StringComparison.OrdinalIgnoreCase);
        if (!isIpfs && !isIpns)
        {
            return false;
        }

        var path = value[(isIpfs ? "ipfs://".Length : "ipns://".Length)..].TrimStart('/').TrimEnd('/');
        if (path.Length == 0)
        {
            return false;
        }

        var baseGateway = string.IsNullOrWhiteSpace(gateway)
            ? (isIpns ? DefaultIpnsGateway : DefaultIpfsGateway)
            : gateway!.Trim();
        var kind = isIpns ? "ipns/" : "ipfs/";
        if (!baseGateway.EndsWith('/'))
        {
            baseGateway += "/";
        }

        if (!baseGateway.EndsWith(kind, StringComparison.OrdinalIgnoreCase))
        {
            baseGateway += kind;
        }

        url = baseGateway + path;
        return Uri.TryCreate(url, UriKind.Absolute, out _);
    }

    public static string Resolve(string uri, string? gateway = null)
    {
        if (!TryResolve(uri, gateway, out var url))
        {
            throw new FormatException($"无效的 IPFS/IPNS URI：{uri}");
        }

        return url;
    }
}

// MARK: - IFeatureService 服务

public sealed class LocalCopyService : IFeatureService
{
    public string Name => "local-copy";
    public string Description => "分块复制本地文件并返回字节数与 SHA-256";

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var source = FeatureResult.String(args, "source");
        var dest = FeatureResult.String(args, "dest");
        var chunkSize = FeatureResult.Int(args, "chunkSize", 1024 * 1024);
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(dest))
        {
            return FeatureResult.Fail("source 与 dest 不能为空");
        }

        try
        {
            var result = await LocalFileEngine.CopyFileAsync(source, dest, chunkSize, null, cancellationToken).ConfigureAwait(false);
            return FeatureResult.Ok(node =>
            {
                node["bytes"] = result.Bytes;
                node["sha256"] = result.Sha256;
            });
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }
}

public sealed class DataDecodeService : IFeatureService
{
    public string Name => "data-decode";
    public string Description => "解码 data: URI（base64 或百分号编码）并落盘";

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var uri = FeatureResult.String(args, "uri");
        var dest = FeatureResult.String(args, "dest");
        if (string.IsNullOrWhiteSpace(uri) || string.IsNullOrWhiteSpace(dest))
        {
            return FeatureResult.Fail("uri 与 dest 不能为空");
        }

        try
        {
            if (!DataUriCodec.TryDecode(uri, out var payload, out var error))
            {
                return FeatureResult.Fail(error);
            }

            var directory = Path.GetDirectoryName(Path.GetFullPath(dest));
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await File.WriteAllBytesAsync(dest, payload.Bytes, cancellationToken).ConfigureAwait(false);
            return FeatureResult.Ok(node =>
            {
                node["bytes"] = (long)payload.Bytes.Length;
                node["mime"] = payload.MimeType;
            });
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }
}

public sealed class TransferRunService : IFeatureService
{
    public string Name => "transfer-run";
    public string Description => "运行 scp / rsync / nfs / afp 传输（外部工具必须可用）";

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var kind = FeatureResult.String(args, "kind");
        var source = FeatureResult.String(args, "source");
        var dest = FeatureResult.String(args, "dest");
        var extra = args.TryGetPropertyValue("extra", out var extraNode) ? extraNode?.GetValue<string>() : null;
        if (string.IsNullOrWhiteSpace(kind) || string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(dest))
        {
            return FeatureResult.Fail("kind、source 与 dest 不能为空");
        }

        try
        {
            var result = await ScpRsyncEngine.ExecuteAsync(kind, source, dest, extra, cancellationToken).ConfigureAwait(false);
            return FeatureResult.Ok(node =>
            {
                node["command"] = result.Command;
                node["exitCode"] = result.ExitCode;
                node["output"] = result.Output;
            });
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }
}

public sealed class SpecialLinkService : IFeatureService
{
    public string Name => "special-link";
    public string Description => "解码 thunder / flashget / qqdl 专用链，直通 magnet 与普通 URL";

    public Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var link = FeatureResult.String(args, "link");
        if (!SpecialLinkResolver.TryResolve(link, out var resolved, out var name))
        {
            return Task.FromResult(FeatureResult.Fail("无法解析专用链"));
        }

        return Task.FromResult(FeatureResult.Ok(node =>
        {
            node["resolved"] = resolved;
            if (name is not null)
            {
                node["name"] = name;
            }
        }));
    }
}

public sealed class WebDavListService : IFeatureService
{
    public string Name => "webdav-list";
    public string Description => "PROPFIND 列出 WebDAV 目录条目";

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var url = FeatureResult.String(args, "url");
        var user = args.TryGetPropertyValue("user", out var userNode) ? userNode?.GetValue<string>() : null;
        var password = args.TryGetPropertyValue("password", out var passwordNode) ? passwordNode?.GetValue<string>() : null;
        if (string.IsNullOrWhiteSpace(url))
        {
            return FeatureResult.Fail("url 不能为空");
        }

        try
        {
            var client = new WebDavClient(null, user, password);
            var entries = await client.ListAsync(url, cancellationToken).ConfigureAwait(false);
            var array = new JsonArray();
            foreach (var entry in entries)
            {
                array.Add(new JsonObject
                {
                    ["name"] = entry.Name,
                    ["href"] = entry.Href,
                    ["isDirectory"] = entry.IsDirectory,
                    ["size"] = entry.Size,
                    ["lastModified"] = entry.LastModified
                });
            }

            return FeatureResult.Ok(node => node["entries"] = array);
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }
}

public sealed class S3SignService : IFeatureService
{
    public string Name => "s3-sign";
    public string Description => "生成 AWS Signature V4 请求头";

    public Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        try
        {
            var method = FeatureResult.String(args, "method", "GET");
            var url = FeatureResult.String(args, "url");
            var accessKey = FeatureResult.String(args, "accessKey");
            var secretKey = FeatureResult.String(args, "secretKey");
            var region = FeatureResult.String(args, "region", "us-east-1");
            var service = FeatureResult.String(args, "service", "s3");
            var payload = FeatureResult.String(args, "payload");
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                return Task.FromResult(FeatureResult.Fail("无效的 url"));
            }

            var headers = S3Signer.Sign(new S3SignRequest(method, uri, accessKey, secretKey, region, service,
                Encoding.UTF8.GetBytes(payload), DateTimeOffset.UtcNow));
            var node = new JsonObject();
            foreach (var pair in headers)
            {
                node[pair.Key] = pair.Value;
            }

            return Task.FromResult(FeatureResult.Ok(result => result["headers"] = node));
        }
        catch (Exception ex)
        {
            return Task.FromResult(FeatureResult.FromException(ex));
        }
    }
}

public sealed class S3SelfTestService : IFeatureService
{
    public string Name => "s3-selftest";
    public string Description => "用 AWS 官方示例校验 Signature V4 实现";

    public Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken) =>
        Task.FromResult(FeatureResult.Ok(node => node["pass"] = S3Signer.SelfTest()));
}

public sealed class PlaylistParseService : IFeatureService
{
    public string Name => "playlist-parse";
    public string Description => "解析 m3u/m3u8、pls、xspf 播放列表为条目列表";

    public Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        try
        {
            var path = FeatureResult.String(args, "path");
            var fileName = FeatureResult.String(args, "fileName");
            string content;
            if (!string.IsNullOrWhiteSpace(path))
            {
                if (!File.Exists(path))
                {
                    return Task.FromResult(FeatureResult.Fail("播放列表文件不存在"));
                }

                content = File.ReadAllText(path);
                if (string.IsNullOrWhiteSpace(fileName))
                {
                    fileName = Path.GetFileName(path);
                }
            }
            else
            {
                content = FeatureResult.String(args, "content");
            }

            var entries = PlaylistImporter.Parse(content, fileName);
            var array = new JsonArray();
            foreach (var entry in entries)
            {
                array.Add(new JsonObject
                {
                    ["url"] = entry.Url,
                    ["name"] = entry.Name,
                    ["duration"] = entry.Duration.HasValue ? JsonValue.Create(entry.Duration.Value) : null
                });
            }

            return Task.FromResult(FeatureResult.Ok(node => node["entries"] = array));
        }
        catch (Exception ex)
        {
            return Task.FromResult(FeatureResult.FromException(ex));
        }
    }
}

public sealed class IpfsResolveService : IFeatureService
{
    public string Name => "ipfs-resolve";
    public string Description => "把 ipfs:// 与 ipns:// 链接转换为网关 URL";

    public Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var uri = FeatureResult.String(args, "uri");
        var gateway = args.TryGetPropertyValue("gateway", out var gatewayNode) ? gatewayNode?.GetValue<string>() : null;
        if (!IpfsResolver.TryResolve(uri, gateway, out var resolved))
        {
            return Task.FromResult(FeatureResult.Fail("无效的 IPFS/IPNS URI"));
        }

        return Task.FromResult(FeatureResult.Ok(node => node["url"] = resolved));
    }
}
