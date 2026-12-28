using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;

namespace Siphon.Core;

/// <summary>
/// 稀疏文件预分配。对齐 macOS <c>F_PREALLOCATE</c> 的语义：先把逻辑长度扩到最终大小，
/// 让后续随机写不必反复扩展文件、也不必先写零填充。
/// Windows 用 <c>FSCTL_SET_SPARSE</c> 标记稀疏，再用 <c>SetEndOfFile</c> 设置长度，
/// 这样扩容瞬时完成且不实际占用磁盘；不支持稀疏的卷（FAT32/exFAT/部分网络盘）回退到
/// 普通 <see cref="FileStream.SetLength"/>，行为与未做优化时一致。
/// </summary>
public static class SparseFile
{
    private const uint FsctlSetSparse = 0x000900C4;
    private const int ErrorInvalidFunction = 1;
    private const int ErrorNotSupported = 50;
    private const int ErrorIncorrectFunction = 1;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        IntPtr lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    /// <summary>
    /// 把 <paramref name="file"/> 的逻辑长度扩到 <paramref name="length"/>。
    /// 能标记稀疏就先标记，失败则静默回退，绝不因为预分配失败而中断下载。
    /// </summary>
    /// <returns>是否成功标记为稀疏文件。</returns>
    public static bool Preallocate(FileStream file, long length)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (length < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length));
        }

        var sparse = TryEnableSparse(file.SafeFileHandle);
        try
        {
            // 已经是稀疏文件时，这一步只改逻辑长度，不落物理簇。
            file.SetLength(length);
        }
        catch (IOException) when (sparse)
        {
            // 极少数网络重定向器会拒绝在稀疏句柄上 SetEndOfFile，退回普通扩容。
            file.SetLength(length);
            return false;
        }

        return sparse;
    }

    /// <summary>仅尝试打开稀疏标记，不改长度。用于已打开句柄的场景。</summary>
    public static bool TryEnableSparse(SafeFileHandle handle)
    {
        if (handle is null || handle.IsInvalid || handle.IsClosed)
        {
            return false;
        }

        // Windows 之外的运行时（单元测试/交叉编译产物）直接跳过。
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            if (!DeviceIoControl(handle, FsctlSetSparse, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero))
            {
                var error = Marshal.GetLastWin32Error();
                // 已经标记过稀疏会返回 ERROR_SUCCESS 之外的无害错误，其余按不支持处理。
                if (error is ErrorInvalidFunction or ErrorNotSupported or ErrorIncorrectFunction)
                {
                    return false;
                }

                return false;
            }

            return true;
        }
        catch (DllNotFoundException)
        {
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }
}

/// <summary>
/// 诊断入口：对指定文件做一次稀疏预分配，回报是否成功标记稀疏与最终逻辑长度。
/// 供 CLI 自测 <c>siphon feature sparse-preallocate '{"path":...,"length":...}' --local</c>，
/// 与 <c>update-parse-release</c>、<c>checksum-verify</c> 同属离线可验证项。
/// </summary>
public sealed class SparsePreallocateService : IFeatureService
{
    public string Name => "sparse-preallocate";

    public string Description => L10n.T("稀疏预分配自测（FSCTL_SET_SPARSE + SetEndOfFile，对齐 macOS F_PREALLOCATE）");

    public Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var path = FeatureResult.String(args, "path");
        var length = FeatureResult.Long(args, "length", 0);
        if (string.IsNullOrWhiteSpace(path))
        {
            return Task.FromResult(FeatureResult.Fail(L10n.T("path 不能为空")));
        }

        if (length <= 0)
        {
            return Task.FromResult(FeatureResult.Fail(L10n.T("length 必须大于 0")));
        }

        try
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
            var sparse = SparseFile.Preallocate(file, length);
            return Task.FromResult(FeatureResult.Ok(node =>
            {
                node["ok"] = true;
                node["sparse"] = sparse;
                node["length"] = file.Length;
                node["requested"] = length;
            }));
        }
        catch (Exception ex)
        {
            return Task.FromResult(FeatureResult.FromException(ex));
        }
    }
}
