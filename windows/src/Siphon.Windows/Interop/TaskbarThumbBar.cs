using System.Runtime.InteropServices;
using Siphon.Core;

namespace Siphon.Windows.Interop;

/// <summary>
/// 任务栏缩略图工具栏（Windows 任务栏按钮悬停缩略图下方的按钮条）。
///
/// 通过 ITaskbarList3::ThumbBarAddButtons 挂三个按钮：继续全部 / 暂停全部 / 下载小窗，
/// 点击后系统向窗口发 WM_COMMAND，需要配合 <see cref="WindowSubclass"/> 接收。
/// 图标来自 Assets/Thumb*.ico（由 windows/tools/make_icons.py 生成）。
/// 任何一步失败都静默降级，不影响主流程。
/// </summary>
internal sealed class TaskbarThumbBar : IDisposable
{
    private const string Clsid = "56FDF344-FD6D-11D0-958A-006097C9A090";

    private const uint ThbIcon = 0x00000002;
    private const uint ThbTooltip = 0x00000004;
    private const uint ThbFlags = 0x00000008;

    private const uint ThbfEnabled = 0x00000000;
    private const uint ThbfDisabled = 0x00000001;

    private const uint ImageIcon = 1;
    private const uint LoadFromFile = 0x00000010;

    /// <summary>按钮 id：必须与 WM_COMMAND 的低字匹配。</summary>
    public const int CommandResumeAll = 0x5101;
    public const int CommandPauseAll = 0x5102;
    public const int CommandMini = 0x5103;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ThumbButton
    {
        public uint Mask;
        public uint Id;
        public uint Bitmap;
        public IntPtr Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string Tip;
        public uint Flags;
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
        void RegisterTab(IntPtr hwnd, IntPtr hwndTab);
        void UnregisterTab(IntPtr hwnd);
        void SetTabOrder(IntPtr hwnd, IntPtr hwndInsertBefore);
        void SetTabActive(IntPtr hwnd);
        void ThumbBarAddButtons(IntPtr hwnd, uint count, [In] ThumbButton[] buttons);
        void ThumbBarUpdateButtons(IntPtr hwnd, uint count, [In] ThumbButton[] buttons);
        void ThumbBarSetImageList(IntPtr hwnd, IntPtr imageList);
        void SetOverlayIcon(IntPtr hwnd, IntPtr icon, [MarshalAs(UnmanagedType.LPWStr)] string? description);
        void SetThumbnailTooltip(IntPtr hwnd, [MarshalAs(UnmanagedType.LPWStr)] string? tip);
        void SetThumbnailClip(IntPtr hwnd, IntPtr rect);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadImage(
        IntPtr hinst, string name, uint type, int cx, int cy, uint load);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);

    private readonly IntPtr _hwnd;
    private readonly IntPtr[] _icons = new IntPtr[3];
    private ITaskbarList3? _taskbar;
    private bool _added;

    public TaskbarThumbBar(IntPtr hwnd)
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

    /// <summary>窗口可见后调用一次；重复调用会被忽略。</summary>
    public void EnsureButtons()
    {
        if (_taskbar is null || _hwnd == IntPtr.Zero || _added)
        {
            return;
        }

        try
        {
            var buttons = new[]
            {
                Button(CommandResumeAll, "ThumbPlay.ico", L10n.T("继续全部"), enabled: true),
                Button(CommandPauseAll, "ThumbPause.ico", L10n.T("暂停全部"), enabled: true),
                Button(CommandMini, "ThumbMini.ico", L10n.T("下载小窗"), enabled: true)
            };

            _taskbar.ThumbBarAddButtons(_hwnd, (uint)buttons.Length, buttons);
            _added = true;
        }
        catch
        {
            _taskbar = null;
        }
    }

    /// <summary>按当前队列状态刷新按钮可用性。</summary>
    public void Update(bool canResumeAll, bool canPauseAll)
    {
        if (_taskbar is null || !_added)
        {
            return;
        }

        try
        {
            var buttons = new[]
            {
                Button(CommandResumeAll, "ThumbPlay.ico", L10n.T("继续全部"), canResumeAll),
                Button(CommandPauseAll, "ThumbPause.ico", L10n.T("暂停全部"), canPauseAll),
                Button(CommandMini, "ThumbMini.ico", L10n.T("下载小窗"), true)
            };

            _taskbar.ThumbBarUpdateButtons(_hwnd, (uint)buttons.Length, buttons);
        }
        catch
        {
            // 缩略图工具栏属于增强功能，失败时保持现状。
        }
    }

    /// <summary>判断 WM_COMMAND 的 wParam 是否来自本工具栏；是则返回按钮 id。</summary>
    public static bool TryGetCommand(IntPtr wParam, out int command)
    {
        command = (int)(wParam.ToInt64() & 0xFFFF);
        return command is CommandResumeAll or CommandPauseAll or CommandMini;
    }

    private ThumbButton Button(int id, string iconFile, string tip, bool enabled)
    {
        var slot = id switch
        {
            CommandResumeAll => 0,
            CommandPauseAll => 1,
            _ => 2
        };

        if (_icons[slot] == IntPtr.Zero)
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Assets", iconFile);
            if (File.Exists(path))
            {
                _icons[slot] = LoadImage(IntPtr.Zero, path, ImageIcon, 16, 16, LoadFromFile);
            }
        }

        return new ThumbButton
        {
            Mask = ThbIcon | ThbTooltip | ThbFlags,
            Id = (uint)id,
            Icon = _icons[slot],
            Tip = tip,
            Flags = enabled ? ThbfEnabled : ThbfDisabled
        };
    }

    public void Dispose()
    {
        _taskbar = null;
        foreach (var icon in _icons)
        {
            if (icon != IntPtr.Zero)
            {
                DestroyIcon(icon);
            }
        }

        Array.Clear(_icons);
    }
}
