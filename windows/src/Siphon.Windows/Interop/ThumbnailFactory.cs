using System.Runtime.InteropServices;
using Microsoft.UI.Xaml.Media;
using System.Runtime.InteropServices.WindowsRuntime;

namespace Siphon.Windows.Interop;

/// <summary>解码后的缩略图像素数据（32bpp BGRA，顶行在前）。转成 XAML 位图须在 UI 线程做。</summary>
internal sealed record ThumbnailPixels(byte[] Pixels, int Width, int Height);

/// <summary>
/// A6：本地文件缩略图工厂。通过 shell32 的 SHCreateItemFromParsingName 拿到
/// IShellItemImageFactory，再 GetImage(SIIGBF_THUMBNONLY | SIIGBF_RESIZETOFIT)
/// 生成 48–64px 的位图。失败（无缩略图 / 文件不存在）返回 null，由调用方回退扩展名图标。
/// 结果按「路径 + LastWriteTime」缓存原始像素；XAML 位图由 <see cref="ToImageSource"/> 在
/// UI 线程创建（WriteableBitmap 有线程亲和性）。
/// </summary>
internal static class ThumbnailFactory
{
    public const int DefaultSize = 56;

    private const uint SIIGBF_RESIZETOFIT = 0x00000000;
    private const uint SIIGBF_THUMBNONLY = 0x00000004;

    private const int DefaultCacheCapacity = 256;

    private static readonly object Gate = new();
    private static readonly Dictionary<string, CacheEntry> Cache = new(StringComparer.OrdinalIgnoreCase);

    private sealed record CacheEntry(DateTimeStamp Stamp, ThumbnailPixels? Pixels);

    /// <summary>路径 + 最后写入时间的复合键。</summary>
    private readonly record struct DateTimeStamp(string Path, DateTime LastWriteUtc);

    /// <summary>
    /// 异步取缩略图像素；命中缓存立即返回，未命中在后台线程走 Shell。
    /// 返回 null 表示没有可用缩略图。
    /// </summary>
    public static async Task<ThumbnailPixels?> GetThumbnailPixelsAsync(string path, int size = DefaultSize)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        DateTime lastWrite;
        try
        {
            lastWrite = File.GetLastWriteTimeUtc(path);
        }
        catch
        {
            return null;
        }

        var stamp = new DateTimeStamp(path, lastWrite);
        lock (Gate)
        {
            if (Cache.TryGetValue(path, out var hit) && hit.Stamp == stamp)
            {
                return hit.Pixels;
            }
        }

        var pixels = await Task.Run(() => CreatePixels(path, size)).ConfigureAwait(false);

        lock (Gate)
        {
            Cache[path] = new CacheEntry(stamp, pixels);
            while (Cache.Count > DefaultCacheCapacity)
            {
                var oldest = Cache.MinBy(pair => pair.Value.Stamp.LastWriteUtc).Key;
                Cache.Remove(oldest);
            }
        }

        return pixels;
    }

    /// <summary>把像素数据转成 XAML 可用的 WriteableBitmap。必须在 UI 线程调用。</summary>
    public static ImageSource? ToImageSource(ThumbnailPixels pixels)
    {
        try
        {
            var result = new Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap(pixels.Width, pixels.Height);
            using var stream = result.PixelBuffer.AsStream();
            stream.Write(pixels.Pixels, 0, pixels.Pixels.Length);
            result.Invalidate();
            return result;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>清空缓存（窗口关闭时调用）。</summary>
    public static void ClearCache()
    {
        lock (Gate)
        {
            Cache.Clear();
        }
    }

    private static ThumbnailPixels? CreatePixels(string path, int size)
    {
        try
        {
            var hr = SHCreateItemFromParsingName(path, IntPtr.Zero, typeof(IShellItemImageFactory).GUID,
                out var factoryObj);
            if (hr != 0 || factoryObj is not IShellItemImageFactory factory)
            {
                return null;
            }

            if (factory.GetImage(size, size, SIIGBF_RESIZETOFIT | SIIGBF_THUMBNONLY, out var hBitmap) != 0)
            {
                // 该类型没有 shell 缩略图；故意不用 SIIGBF_ICONONLY 回退，
                // 让界面层用扩展名字形图标兜底。
                return null;
            }

            try
            {
                return PixelsFromHBitmap(hBitmap);
            }
            finally
            {
                DeleteObject(hBitmap);
            }
        }
        catch
        {
            // Shell COM 不可用或路径无法解析时回退字形图标。
            return null;
        }
    }

    /// <summary>把 32bpp BGRA 的 HBITMAP 拷成字节数组，并处理底行在前的 DIB 方向。</summary>
    private static ThumbnailPixels? PixelsFromHBitmap(IntPtr hBitmap)
    {
        if (GetObject(hBitmap, Marshal.SizeOf<BITMAP>(), out var bitmap) == 0
            || bitmap.Width <= 0 || bitmap.Height == 0 || bitmap.Bits == IntPtr.Zero)
        {
            return null;
        }

        var width = bitmap.Width;
        var height = Math.Abs(bitmap.Height);
        var stride = width * 4; // 32bpp 无行填充，整块连续。
        var buffer = new byte[stride * height];
        Marshal.Copy(bitmap.Bits, buffer, 0, buffer.Length);

        if (bitmap.Height > 0)
        {
            // 正高度 = 底行在前，翻成顶行在前。
            var row = new byte[stride];
            for (var top = 0; top < height / 2; top++)
            {
                var bottom = height - 1 - top;
                Array.Copy(buffer, top * stride, row, 0, stride);
                Array.Copy(buffer, bottom * stride, buffer, top * stride, stride);
                Array.Copy(row, 0, buffer, bottom * stride, stride);
            }
        }

        return new ThumbnailPixels(buffer, width, height);
    }

    [ComImport]
    [Guid("bcc18b79-ba16-442f-8024-2a7c48109c69")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(int width, int height, uint flags, out IntPtr phbm);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAP
    {
        public int Type;
        public int Width;
        public int Height;
        public int Planes;
        public int BitsPixel;
        public IntPtr Bits;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(
        string path, IntPtr pbc, in Guid riid, [MarshalAs(UnmanagedType.Interface)] out object? ppv);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern int GetObject(IntPtr handle, int count, out BITMAP bitmap);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr handle);
}
