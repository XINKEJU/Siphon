using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace Siphon.Core;

/// <summary>
/// O1：崩溃 minidump（MDM `mdm-crash` 契约）。dbghelp `MiniDumpWriteDump` 写小型 dump
/// （数据段 + 句柄表 + 已卸载模块 + 线程信息，不抓全内存——几十 MB 内便于收集），
/// 落盘 <c>%LOCALAPPDATA%\Siphon\logs\crash-*.dmp</c>。致命异常路径只做同步、
/// 尽快、尽力三件事：失败不抛、不覆盖已有 dump、写完把路径记进日志。
/// </summary>
public static class MiniDumper
{
    private const uint MiniDumpWithDataSegs = 0x00000001;
    private const uint MiniDumpWithHandleData = 0x00000004;
    private const uint MiniDumpWithUnloadedModules = 0x00000020;
    private const uint MiniDumpWithThreadInfo = 0x00000040;

    /// <summary>小型可分析 dump：栈 + 全局数据 + 句柄 + 卸载模块 + 线程环境块。</summary>
    private const uint DumpType =
        MiniDumpWithDataSegs | MiniDumpWithHandleData | MiniDumpWithUnloadedModules | MiniDumpWithThreadInfo;

    [DllImport("dbghelp.dll", SetLastError = true)]
    private static extern bool MiniDumpWriteDump(IntPtr process, uint processId, IntPtr file,
        uint dumpType, IntPtr exceptionParam, IntPtr userStreamParam, IntPtr callbackParam);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetCurrentProcess();

    /// <summary>最近一次成功写入的 dump 路径（feature crash-dump 与日志使用）。</summary>
    public static string? LastDumpPath { get; private set; }

    /// <summary>
    /// 为当前进程写 minidump。返回 dump 路径；失败返回 null（不抛——崩溃路径上抛异常只会把现场吞掉）。
    /// </summary>
    public static string? WriteDump(string? reason = null)
    {
        try
        {
            SiphonPaths.EnsureCreated();
            Directory.CreateDirectory(SiphonPaths.LogsDir);

            var path = Path.Combine(SiphonPaths.LogsDir,
                $"crash-{DateTime.Now:yyyyMMdd-HHmmss}-{Environment.ProcessId}.dmp");

            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var process = GetCurrentProcess();
            // MiniDumpWriteDump 是同步调用，返回后即可释放句柄——不要 SetHandleAsInvalid，
            // 否则 FileStream.Dispose 不 CloseHandle，文件会一直被自身占用（冒烟实测踩过）。
            var ok = MiniDumpWriteDump(process, (uint)Environment.ProcessId, stream.SafeFileHandle.DangerousGetHandle(),
                DumpType, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            stream.Dispose();

            if (!ok)
            {
                Debug.WriteLine(L10n.T("MiniDumpWriteDump 失败：Win32Error {0}", Marshal.GetLastWin32Error()));
                TryDelete(path);
                return null;
            }

            LastDumpPath = path;
            SiphonLog.Info(L10n.T("[crash] minidump 已写入：{0}（{1} KB）", path, new FileInfo(path).Length / 1024)
                + (string.IsNullOrWhiteSpace(reason) ? "" : L10n.T(" · 原因：{0}", reason)));
            return path;
        }
        catch (Exception ex)
        {
            Debug.WriteLine(L10n.T("写 minidump 失败：{0}", ex.Message));
            return null;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
            // 崩溃路径上尽量不干扰后续处理。
        }
    }
}

/// <summary>feature crash-dump：minidump 状态查询与自检（对当前进程真实写一个 dump 验证链路）。</summary>
public sealed class CrashDumpService : IFeatureService
{
    public string Name => "crash-dump";

    public string Description => L10n.T("O1：minidump 状态查询与自检（action=status|test|clear）");

    public Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var action = FeatureResult.String(args, "action", "status").Trim();
        var node = new JsonObject();

        switch (action)
        {
            case "test":
                // 自检：对当前进程写一个真实 dump（正常退出路径，非崩溃现场）。
                var path = MiniDumper.WriteDump("crash-dump selftest");
                node["ok"] = path is not null;
                node["path"] = path ?? "";
                node["bytes"] = path is null ? 0 : new FileInfo(path).Length;
                node["magic"] = "";
                if (path is not null)
                {
                    using var reader = new FileStream(path, FileMode.Open, FileAccess.Read);
                    Span<byte> head = stackalloc byte[4];
                    if (reader.Read(head) == 4)
                    {
                        node["magic"] = System.Text.Encoding.ASCII.GetString(head);
                    }
                }

                break;

            case "clear":
                var removed = 0;
                if (Directory.Exists(SiphonPaths.LogsDir))
                {
                    foreach (var file in Directory.GetFiles(SiphonPaths.LogsDir, "crash-*.dmp"))
                    {
                        try
                        {
                            File.Delete(file);
                            removed++;
                        }
                        catch
                        {
                            // 单个失败不影响其余。
                        }
                    }
                }

                node["removed"] = removed;
                break;

            default:
                var dumps = Directory.Exists(SiphonPaths.LogsDir)
                    ? Directory.GetFiles(SiphonPaths.LogsDir, "crash-*.dmp")
                        .Select(f => new FileInfo(f))
                        .OrderByDescending(f => f.CreationTimeUtc)
                        .ToArray()
                    : Array.Empty<FileInfo>();
                node["count"] = dumps.Length;
                node["lastDump"] = MiniDumper.LastDumpPath ?? (dumps.Length > 0 ? dumps[0].FullName : "");
                node["totalBytes"] = dumps.Sum(f => f.Length);
                node["files"] = new JsonArray(dumps.Take(10)
                    .Select(f => (JsonNode?)$"{f.Name} ({f.Length / 1024} KB)")
                    .ToArray());
                break;
        }

        return Task.FromResult(FeatureResult.Ok(fill =>
        {
            foreach (var (key, value) in node)
            {
                fill[key] = value?.DeepClone();
            }
        }));
    }
}
