using System.Runtime.InteropServices;

namespace Siphon.Windows.Interop;

internal enum TaskbarProgressState
{
    None,
    Indeterminate,
    Normal,
    Error,
    Paused
}

/// <summary>
/// 任务栏进度条：通过 ITaskbarList3（无第三方库）把整体下载进度画在任务栏按钮上。
/// COM 初始化失败时静默降级，不影响主流程。
/// </summary>
internal sealed class TaskbarProgress
{
    private const string Clsid = "56FDF344-FD6D-11D0-958A-006097C9A090";

    private const uint TBPF_NOPROGRESS = 0;
    private const uint TBPF_INDETERMINATE = 1;
    private const uint TBPF_NORMAL = 2;
    private const uint TBPF_ERROR = 4;
    private const uint TBPF_PAUSED = 8;

    private readonly IntPtr _hwnd;
    private ITaskbarList3? _taskbar;

    public TaskbarProgress(IntPtr hwnd)
    {
        _hwnd = hwnd;
        try
        {
            var type = Type.GetTypeFromCLSID(new Guid(Clsid));
            if (type is null)
            {
                return;
            }

            _taskbar = (ITaskbarList3)Activator.CreateInstance(type)!;
            _taskbar.HrInit();
        }
        catch
        {
            _taskbar = null;
        }
    }

    public void Set(long completed, long total, TaskbarProgressState state)
    {
        if (_taskbar is null || _hwnd == IntPtr.Zero)
        {
            return;
        }

        try
        {
            _taskbar.SetProgressState(_hwnd, state switch
            {
                TaskbarProgressState.Indeterminate => TBPF_INDETERMINATE,
                TaskbarProgressState.Normal => TBPF_NORMAL,
                TaskbarProgressState.Error => TBPF_ERROR,
                TaskbarProgressState.Paused => TBPF_PAUSED,
                _ => TBPF_NOPROGRESS
            });

            if (state is TaskbarProgressState.Normal or TaskbarProgressState.Error or TaskbarProgressState.Paused
                && total > 0)
            {
                var value = Math.Clamp(completed, 0, total);
                _taskbar.SetProgressValue(_hwnd, (ulong)value, (ulong)total);
            }
        }
        catch
        {
            _taskbar = null;
        }
    }

    [ComImport]
    [Guid("ea1afb91-9e28-4b86-90e9-9e9f8a5eefaf")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarList3
    {
        void HrInit();
        void AddTab(IntPtr hwnd);
        void DeleteTab(IntPtr hwnd);
        void ActivateTab(IntPtr hwnd);
        void SetActiveAlt(IntPtr hwnd);
        void MarkFullscreenWindow(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool fullscreen);
        void SetProgressValue(IntPtr hwnd, ulong completed, ulong total);
        void SetProgressState(IntPtr hwnd, uint flags);
    }
}