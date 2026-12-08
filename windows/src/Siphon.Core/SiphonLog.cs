using System.Text;

namespace Siphon.Core;

/// <summary>
/// C15/F4：轻量文件日志。写入 %LOCALAPPDATA%\Siphon\logs\siphon.log，
/// 超过 2 MB 时轮转为 siphon.1.log（只保留一代）。所有写入失败都被静默忽略，
/// 日志绝不能影响下载主流程。
/// </summary>
public static class SiphonLog
{
    private const long MaxBytes = 2 * 1024 * 1024;
    private static readonly object Gate = new();

    public static string FilePath => Path.Combine(SiphonPaths.LogsDir, "siphon.log");

    public static void Info(string message) => Write("INFO", message);

    public static void Warn(string message) => Write("WARN", message);

    public static void Error(string message) => Write("ERROR", message);

    public static void Exception(string context, Exception exception)
        => Write("ERROR", $"{context}: {exception}");

    private static void Write(string level, string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(SiphonPaths.LogsDir);
                var path = FilePath;
                if (File.Exists(path) && new FileInfo(path).Length >= MaxBytes)
                {
                    Rotate(path);
                }

                var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} [{level}] {message}"
                           + Environment.NewLine;
                File.AppendAllText(path, line, new UTF8Encoding(false));
            }
        }
        catch
        {
            // 日志失败不应影响下载。
        }
    }

    private static void Rotate(string path)
    {
        try
        {
            var archive = Path.Combine(SiphonPaths.LogsDir, "siphon.1.log");
            if (File.Exists(archive))
            {
                File.Delete(archive);
            }

            File.Move(path, archive);
        }
        catch
        {
            // 轮转失败时继续向原文件追加。
        }
    }
}
