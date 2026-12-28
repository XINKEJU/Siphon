using System.Diagnostics;
using Siphon.Core;

namespace Siphon.Windows.Interop;

/// <summary>
/// 统一的「用默认程序打开 / 在资源管理器中定位」入口。
///
/// 所有路径先经 <see cref="SiphonPaths.NormalizePath"/> 归一化为反斜杠绝对路径：
/// 旧任务或手工配置里的 <c>C:/Users/…/dl\file.exe</c> 混用分隔符时，
/// <c>Process.Start(UseShellExecute)</c> 会找不到文件，<c>explorer /select,</c>
/// 解析失败则回退到「文档」目录——用户看到的就是「打不开文件、定位跳到文档」。
/// </summary>
internal static class ShellLauncher
{
    /// <summary>打开文件（目录则打开资源管理器）。失败时返回可读原因。</summary>
    public static bool OpenPath(string? path, out string? error)
    {
        error = null;
        var full = SiphonPaths.NormalizePath(path, "");
        if (full.Length == 0)
        {
            error = L10n.T("路径为空");
            return false;
        }

        if (!File.Exists(full) && !Directory.Exists(full))
        {
            error = L10n.T("路径不存在：{0}", full);
            return false;
        }

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = full,
                UseShellExecute = true,
                WorkingDirectory = Directory.Exists(full)
                    ? full
                    : Path.GetDirectoryName(full) ?? ""
            };
            Process.Start(startInfo);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>在资源管理器中选中文件/目录；路径已不存在时退到最近一层存在的上级目录。</summary>
    public static bool RevealInExplorer(string? path, out string? error)
    {
        error = null;
        var full = SiphonPaths.NormalizePath(path, "");
        if (full.Length == 0)
        {
            error = L10n.T("路径为空");
            return false;
        }

        try
        {
            if (File.Exists(full) || Directory.Exists(full))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{full}\"")
                {
                    UseShellExecute = true
                });
                return true;
            }

            // 文件被移动/清理时不要交给 explorer 处理不存在的路径（那会打开「文档」）：
            // 自己向上找到第一个真实存在的目录，直接打开它。
            var directory = Path.GetDirectoryName(full);
            while (!string.IsNullOrEmpty(directory))
            {
                if (Directory.Exists(directory))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{directory}\"")
                    {
                        UseShellExecute = true
                    });
                    error = L10n.T("文件已不存在，已打开所在目录");
                    return true;
                }

                directory = Path.GetDirectoryName(directory);
            }

            error = L10n.T("路径与上级目录都不存在：{0}", full);
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }
}
