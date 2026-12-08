using System.Runtime.InteropServices;
using System.Text;
using Siphon.Core;

namespace Siphon.Windows.Interop;

/// <summary>
/// Windows Shell 文件操作：用 SHFileOperation(FO_DELETE + FOF_ALLOWUNDO) 把文件或目录
/// 送入回收站，用户之后可从回收站恢复。
/// </summary>
internal static class ShellFileOperations
{
    private const uint FO_DELETE = 0x0003;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOERRORUI = 0x0400;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? pTo;
        public ushort fFlags;
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref SHFILEOPSTRUCT operation);

    /// <summary>把单个文件/目录送入回收站；路径不存在时返回 false。</summary>
    public static bool MoveToRecycleBin(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        if (!File.Exists(path) && !Directory.Exists(path))
        {
            return false;
        }

        var operation = new SHFILEOPSTRUCT
        {
            wFunc = FO_DELETE,
            // pFrom 必须是双 null 结尾的字符串。
            pFrom = path + '\0' + '\0',
            fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI
        };

        try
        {
            return SHFileOperation(ref operation) == 0 && !operation.fAnyOperationsAborted;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// A17：给已完成的下载文件写入「来自何处」。
/// Zone.Identifier 让资源管理器识别为 Internet 来源（ZoneId=3），
/// Siphon.Source 保存原始 URL / magnet，便于溯源。
/// </summary>
internal static class SourceTagging
{
    public static void Apply(DownloadTask task)
    {
        if (string.IsNullOrWhiteSpace(task.Destination) || !File.Exists(task.Destination))
        {
            return;
        }

        try
        {
            var host = task.Source;
            if (Uri.TryCreate(task.Source, UriKind.Absolute, out var uri))
            {
                host = uri.Host;
            }

            var zone = new StringBuilder()
                .Append("[ZoneTransfer]\r\n")
                .Append("ZoneId=3\r\n");

            if (!string.IsNullOrWhiteSpace(host))
            {
                zone.Append("HostUrl=").Append(host).Append("\r\n");
            }

            zone.Append("ReferrerUrl=\r\n");
            WriteStream(task.Destination, "Zone.Identifier", zone.ToString());
            WriteStream(task.Destination, "Siphon.Source", task.Source);
        }
        catch
        {
            // 写入 ADS 失败不影响下载结果（例如只读介质或非 NTFS）。
        }
    }

    private static void WriteStream(string file, string streamName, string content)
    {
        using var stream = new FileStream(
            $"{file}:{streamName}",
            FileMode.Create,
            FileAccess.Write,
            FileShare.ReadWrite);
        var bytes = Encoding.UTF8.GetBytes(content);
        stream.Write(bytes, 0, bytes.Length);
    }
}
