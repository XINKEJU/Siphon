using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
namespace Siphon.Core;


/// <summary>外部传输工具的一次执行结果。</summary>
public sealed record ToolResult(string Command, int ExitCode, string Output);

/// <summary>scp / rsync / NFS / AFP 传输引擎；所有参数经 ArgumentList 传递，无 shell 注入。</summary>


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
            throw new IOException(L10n.T("{0} 传输失败（退出码 {1}）：{2}", kind, result.ExitCode, result.Output));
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
        throw new ArgumentException(L10n.T("无法从源推导传输类型：{0}", source), nameof(source));
    }

    /// <summary>
    /// 执行外部传输。工具不存在或启动失败抛明确异常；命令失败返回非零退出码与输出。
    /// </summary>
    public static async Task<ToolResult> ExecuteAsync(
        string kind, string source, string destination, string? extra = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            throw new ArgumentException(L10n.T("source 不能为空"), nameof(source));
        }

        if (string.IsNullOrWhiteSpace(destination))
        {
            throw new ArgumentException(L10n.T("destination 不能为空"), nameof(destination));
        }

        return kind.ToLowerInvariant() switch
        {
            "scp" => await RunScpAsync(source, destination, extra, ct).ConfigureAwait(false),
            "rsync" => await RunRsyncAsync(source, destination, extra, ct).ConfigureAwait(false),
            "nfs" or "afp" => await MountAndCopyAsync(kind.ToLowerInvariant(), source, destination, ct).ConfigureAwait(false),
            _ => throw new NotSupportedException(L10n.T("不支持的传输类型：{0}（可用 scp/rsync/nfs/afp）", kind))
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
            throw new FormatException(L10n.T("无效的 {0} 地址：{1}", kind, source));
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
                throw new InvalidOperationException(L10n.T("net use 挂载失败：{0}", mountResult.Output));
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
            throw new InvalidOperationException(L10n.T("mount -t {0} 失败（需要本机挂载权限）：{1}", kind, result.Output));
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
            throw new FileNotFoundException(L10n.T("挂载点中找不到文件：{0}", fileName));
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
                throw new InvalidOperationException(L10n.T("无法启动外部工具：{0}", psi.FileName));
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new InvalidOperationException(L10n.T("无法启动外部工具 {0}：{1}", psi.FileName, ex.Message));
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

        throw new FormatException(L10n.T("不是有效的 scp/rsync 源：{0}", source));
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

        throw new InvalidOperationException(L10n.T("没有可用的盘符用于挂载网络共享"));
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
            L10n.T("未找到 {0} 可执行文件；请安装对应工具（OpenSSH / rsync / 系统挂载工具）并加入 PATH。", name));
    }
}

/// <summary>迅雷 / 快车 / QQ 旋风专用链与 magnet / 普通 URL 的解析。</summary>

