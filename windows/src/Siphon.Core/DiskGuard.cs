using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
namespace Siphon.Core;


/// <summary>磁盘空间守卫失败时抛出；服务层据此返回 code="insufficient_disk"。</summary>
public sealed class DiskGuardException : Exception
{
    public DiskGuardException(string message) : base(message)
    {
    }

    public string Code => "insufficient_disk";
}


public sealed record DiskSpaceReport(
    bool Ok,
    long FreeBytes,
    long RequiredBytes,
    long MinFreeBytes,
    string? Error);

/// <summary>
/// 磁盘空间守卫：目标盘剩余空间必须 ≥ 文件所需字节 + 配置的最小保留空间
/// （<see cref="SiphonConfig.MinFreeDiskBytes"/>，由调用方传入）。
/// </summary>


/// <summary>
/// 磁盘空间守卫：目标盘剩余空间必须 ≥ 文件所需字节 + 配置的最小保留空间
/// （<see cref="SiphonConfig.MinFreeDiskBytes"/>，由调用方传入）。
/// </summary>
public static class DiskGuard
{
    public static DiskSpaceReport Check(string destinationPath, long requiredBytes, long minFreeBytes = 0)
    {
        requiredBytes = Math.Max(0, requiredBytes);
        minFreeBytes = Math.Max(0, minFreeBytes);
        try
        {
            var full = Path.GetFullPath(destinationPath);
            var root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root) || !Path.IsPathRooted(full))
            {
                return new DiskSpaceReport(false, 0, requiredBytes, minFreeBytes,
                    L10n.T("无法确定目标路径所在磁盘：{0}", destinationPath));
            }

            if (root.StartsWith(@"\\", StringComparison.Ordinal))
            {
                // UNC 路径没有盘符可用 DriveInfo，直接放行并注明。
                return new DiskSpaceReport(true, -1, requiredBytes, minFreeBytes, null);
            }

            var drive = new DriveInfo(root);
            if (!drive.IsReady)
            {
                return new DiskSpaceReport(false, 0, requiredBytes, minFreeBytes,
                    L10n.T("目标磁盘 {0} 未就绪，无法检查剩余空间", root));
            }

            var free = drive.AvailableFreeSpace;
            var needed = checked(requiredBytes + minFreeBytes);
            if (free >= needed)
            {
                return new DiskSpaceReport(true, free, requiredBytes, minFreeBytes, null);
            }

            return new DiskSpaceReport(false, free, requiredBytes, minFreeBytes,
                L10n.T("磁盘剩余空间不足：{0} 剩余 {1} 字节，需要 {2} 字节", root, free, needed) +
                L10n.T("（文件 {0} + 最小保留 {1}）", requiredBytes, minFreeBytes));
        }
        catch (Exception ex) when (ex is not DiskGuardException)
        {
            return new DiskSpaceReport(false, 0, requiredBytes, minFreeBytes,
                L10n.T("磁盘空间检查失败：{0}", ex.Message));
        }
    }
}


public sealed class IntegrityDiskService : IFeatureService
{
    public string Name => "integrity-disk";
    public string Description => L10n.T("检查目标路径所在盘剩余空间是否满足要求（配合 MinFreeDiskBytes）");

    public Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var path = FeatureResult.String(args, "path");
        if (string.IsNullOrWhiteSpace(path))
        {
            return Task.FromResult(FeatureResult.Fail(L10n.T("path 不能为空")));
        }

        var config = SiphonConfig.Load();
        var requiredBytes = GetLong(args, "requiredBytes",
            GetLong(args, "minFreeDiskBytes", config.MinFreeDiskBytes));
        var minFree = config.MinFreeDiskBytes;

        var report = DiskGuard.Check(path, requiredBytes, minFree);
        var node = new JsonObject
        {
            ["ok"] = report.Ok,
            ["freeBytes"] = report.FreeBytes,
            ["requiredBytes"] = report.RequiredBytes,
            ["minFreeDiskBytes"] = report.MinFreeBytes
        };
        if (report.Ok)
        {
            return Task.FromResult(node);
        }

        node["error"] = report.Error ?? L10n.T("磁盘剩余空间不足");
        node["code"] = "insufficient_disk";
        return Task.FromResult(node);
    }

    private static long GetLong(JsonObject args, string key, long fallback)
    {
        if (args.TryGetPropertyValue(key, out var node) && node is not null &&
            long.TryParse(node.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
        {
            return value;
        }

        return fallback;
    }
}

