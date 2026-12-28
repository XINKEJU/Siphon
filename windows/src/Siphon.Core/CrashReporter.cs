using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Siphon.Core;

/// <summary>
/// O11：崩溃报告 + 模块索引（MDM crashsend 口径的本地版）。进程崩溃时在
/// logs/crash/ 写出 JSON 报告（版本、时间、原因、异常栈、运行环境）与
/// 模块索引文件（全部已加载模块的基址/大小/路径——拿 minidump 找人符号化
/// 或提交 issue 时直接可附）。不上传任何数据；报告与转储留在本地由用户决定是否提交。
/// </summary>
public static class CrashReporter
{
    /// <summary>
    /// 写崩溃报告；返回报告文件路径（失败返回 null，绝不抛出——崩溃路径上抛异常会丢 dump）。
    /// </summary>
    public static string? WriteReport(string reason, Exception? exception)
    {
        try
        {
            var directory = Path.Combine(SiphonPaths.LogsDir, "crash");
            Directory.CreateDirectory(directory);
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);

            var report = new StringBuilder();
            report.Append("{\n");
            report.Append($"  \"time\": \"{DateTimeOffset.Now:O}\",\n");
            report.Append($"  \"version\": \"{AppVersion()}\",\n");
            report.Append($"  \"os\": \"{Environment.OSVersion.VersionString}\",\n");
            report.Append($"  \"is64BitProcess\": {Environment.Is64BitProcess},\n");
            report.Append($"  \"reason\": {Json(reason)},\n");
            if (exception is not null)
            {
                report.Append($"  \"exceptionType\": {Json(exception.GetType().FullName)},\n");
                report.Append($"  \"exceptionMessage\": {Json(exception.Message)},\n");
                report.Append($"  \"stack\": {Json(exception.StackTrace)},\n");
                if (exception.InnerException is { } inner)
                {
                    report.Append($"  \"innerException\": {Json(inner.GetType().FullName + ": " + inner.Message)},\n");
                }
            }

            report.Append("}\n");

            var reportPath = Path.Combine(directory, $"crash-{stamp}.json");
            File.WriteAllText(reportPath, report.ToString());

            // O11：模块索引——崩溃地址 → 所属模块 → 符号化的第一张表。
            try
            {
                var modules = new StringBuilder();
                modules.AppendLine("# module base end size path");
                var process = Process.GetCurrentProcess();
                foreach (System.Diagnostics.ProcessModule? module in process.Modules)
                {
                    if (module is null)
                    {
                        continue;
                    }

                    modules.AppendLine(FormattableString.Invariant(
                        $"{module.ModuleName} 0x{module.BaseAddress.ToInt64():x} 0x{(module.BaseAddress.ToInt64() + module.ModuleMemorySize):x} {module.ModuleMemorySize} {module.FileName}"));
                }

                File.WriteAllText(Path.Combine(directory, $"crash-{stamp}.modules.txt"), modules.ToString());
            }
            catch
            {
                // 模块索引写不出来不影响报告本体。
            }

            SiphonLog.Error(L10n.T("崩溃报告已写入 {0}", reportPath));
            return reportPath;
        }
        catch
        {
            return null;
        }

        static string Json(string? value) =>
            System.Text.Json.JsonSerializer.Serialize(value ?? "");

        static string AppVersion()
        {
            try
            {
                var assembly = typeof(CrashReporter).Assembly;
                var version = assembly.GetName().Version;
                return version is null ? "" : version.ToString();
            }
            catch
            {
                return "";
            }
        }
    }
}
