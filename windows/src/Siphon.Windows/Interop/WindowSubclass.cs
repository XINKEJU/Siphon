using System.Runtime.InteropServices;

namespace Siphon.Windows.Interop;

/// <summary>
/// 窗口过程子类化：给 WinUI 3 窗口挂一个可撤销的 WndProc 钩子。
///
/// WinUI 3 不暴露 WndProc，但任务栏缩略图工具栏按钮（WM_COMMAND）、最小尺寸约束
/// （WM_GETMINMAXINFO）这类消息必须自己处理，所以用 SetWindowLongPtr 换掉窗口过程，
/// 处理完再转交原过程。委托必须由本对象长期持有，否则被 GC 回收后回调会崩溃。
/// </summary>
internal sealed class WindowSubclass : IDisposable
{
    private const int GwlpWndProc = -4;

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hwnd, int index, IntPtr value);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr32(IntPtr hwnd, int index, IntPtr value);

    [DllImport("user32.dll")]
    private static extern IntPtr CallWindowProc(
        IntPtr previous, IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    private readonly IntPtr _hwnd;
    private readonly WndProcDelegate _proc;
    private IntPtr _previous;
    private bool _disposed;

    public WindowSubclass(IntPtr hwnd)
    {
        _hwnd = hwnd;
        _proc = Hook;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        var pointer = Marshal.GetFunctionPointerForDelegate(_proc);
        _previous = IntPtr.Size == 8
            ? SetWindowLongPtr64(hwnd, GwlpWndProc, pointer)
            : SetWindowLongPtr32(hwnd, GwlpWndProc, pointer);
    }

    /// <summary>消息处理器；返回 true 表示已处理，不再转交原窗口过程。</summary>
    public Func<uint, IntPtr, IntPtr, bool>? Handler { get; set; }

    private IntPtr Hook(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (Handler?.Invoke(msg, wParam, lParam) == true)
            {
                return IntPtr.Zero;
            }
        }
        catch
        {
            // 钩子里的异常不能冒泡到消息循环。
        }

        return CallWindowProc(_previous, hwnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Handler = null;
        if (_hwnd == IntPtr.Zero || _previous == IntPtr.Zero)
        {
            return;
        }

        if (IntPtr.Size == 8)
        {
            SetWindowLongPtr64(_hwnd, GwlpWndProc, _previous);
        }
        else
        {
            SetWindowLongPtr32(_hwnd, GwlpWndProc, _previous);
        }
    }
}
