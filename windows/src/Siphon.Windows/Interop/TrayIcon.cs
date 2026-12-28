using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Siphon.Core;

namespace Siphon.Windows.Interop;

/// <summary>
/// Win32 托盘图标：不依赖任何第三方库。
/// 内部创建一个隐藏的顶层窗口接收 Shell_NotifyIcon 回调，右键弹出原生菜单。
/// 图标复用品牌 AppIcon，生成多尺寸 ICO，并按任务栏明暗主题选择浅色/深色变体。
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    private const string ClassName = "SiphonTrayWindowClass";
    private const string WindowTitle = "SiphonTrayWindow";
    private const uint IconId = 1;

    private const int WM_APP = 0x8000;
    private const int WM_TRAY_CALLBACK = WM_APP + 0x51;
    private const int WM_COMMAND = 0x0111;
    private const int WM_SETTINGCHANGE = 0x001A;
    private const int WM_DISPLAYCHANGE = 0x007E;
    private const int WM_CONTEXTMENU = 0x007B;
    private const int NIN_BALLOONUSERCLICK = 0x0406;
    private const int WM_HOTKEY = 0x0312;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_NULL = 0x0000;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;
    private const uint NIM_SETVERSION = 0x00000004;

    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;
    private const uint NIF_INFO = 0x00000010;
    private const uint NIF_SHOWTIP = 0x00000080;
    private const uint NotifyIconVersion4 = 4;
    private const uint NIIF_INFO = 0x00000001;

    private const uint MF_STRING = 0x00000000;
    private const uint MF_SEPARATOR = 0x00000800;
    private const uint MF_CHECKED = 0x00000008;
    private const uint TPM_RETURNCMD = 0x0100;
    private const uint TPM_RIGHTBUTTON = 0x0002;
    private const uint TPM_NONOTIFY = 0x0080;

    private const int CommandToggleWindow = 1001;
    private const int CommandPauseAll = 1002;
    private const int CommandResumeAll = 1003;
    private const int CommandExit = 1004;
    private const int CommandToggleStartup = 1005;
    private const int CommandSpeedUnlimited = 2001;
    private const int CommandSpeed1M = 2002;
    private const int CommandSpeed256K = 2003;

    private const int HotKeyId = 1;
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_NOREPEAT = 0x4000;
    private const uint VK_S = 0x53;

    private const uint IMAGE_ICON = 1;
    private const uint LR_LOADFROMFILE = 0x00000010;
    private const int SM_CXSMICON = 49;
    private const int SM_CYSMICON = 50;
    private const int SW_SHOWNOACTIVATE = 4;
    private const int IDI_APPLICATION = 32512;

    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    private readonly Action _showWindow;
    private readonly Action _toggleWindow;
    private readonly Action _showPanel;
    private readonly Action _pauseAll;
    private readonly Action _resumeAll;
    private readonly Action _exit;

    /// <summary>A8：用户点击了气泡通知本体（非图标）。宿主可在此打开资源管理器等。</summary>
    public event Action? BalloonClicked;
    private readonly Func<bool> _isWindowVisible;
    private readonly Func<bool> _isStartupEnabled;
    private readonly Action _toggleStartup;
    private readonly Func<string> _getSpeedLimit;
    private readonly Action<string> _setSpeedLimit;
    private string _tooltip = L10n.T("Siphon 下载");

    private WndProcDelegate? _wndProc;
    private IntPtr _hwnd;
    private IntPtr _icon;
    private uint _taskbarCreatedMessage;
    private bool _iconAdded;
    private bool _hotKeyRegistered;
    private bool _disposed;

    public TrayIcon(
        Action showWindow,
        Action toggleWindow,
        Action showPanel,
        Action pauseAll,
        Action resumeAll,
        Action exit,
        Func<bool> isWindowVisible,
        Func<bool> isStartupEnabled,
        Action toggleStartup,
        Func<string> getSpeedLimit,
        Action<string> setSpeedLimit)
    {
        _showWindow = showWindow;
        _toggleWindow = toggleWindow;
        _showPanel = showPanel;
        _pauseAll = pauseAll;
        _resumeAll = resumeAll;
        _exit = exit;
        _isWindowVisible = isWindowVisible;
        _isStartupEnabled = isStartupEnabled;
        _toggleStartup = toggleStartup;
        _getSpeedLimit = getSpeedLimit;
        _setSpeedLimit = setSpeedLimit;
    }

    /// <summary>创建宿主窗口并添加托盘图标；失败时抛出 Win32Exception。</summary>
    public void Show()
    {
        if (_hwnd == IntPtr.Zero)
        {
            CreateHostWindow();
        }

        _icon = LoadIconForTheme();
        var data = CreateData(NIF_MESSAGE | NIF_ICON | NIF_TIP);
        if (!Shell_NotifyIcon(NIM_ADD, ref data))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), L10n.T("无法添加托盘图标"));
        }

        _iconAdded = true;

        // 版本 4：回调 lParam 低字为通知消息，wParam 携带图标坐标。
        data.uTimeoutOrVersion = NotifyIconVersion4;
        Shell_NotifyIcon(NIM_SETVERSION, ref data);

        data = CreateData(NIF_ICON | NIF_TIP | NIF_SHOWTIP);
        Shell_NotifyIcon(NIM_MODIFY, ref data);

        // 全局热键：Ctrl+Alt+S 显示/隐藏主窗口。被其他程序占用时静默跳过。
        _hotKeyRegistered = RegisterHotKey(_hwnd, HotKeyId,
            MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, VK_S);
    }

    /// <summary>把任意窗口带到前台，供托盘双击/菜单“显示”使用。</summary>
    public static void BringToForeground(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        SetForegroundWindow(hwnd);
    }

    private void CreateHostWindow()
    {
        // 隐藏的顶层窗口才能可靠接收 WM_SETTINGCHANGE / TaskbarCreated 广播。
        _wndProc = WindowProc;
        var module = GetModuleHandle(null);
        var wc = new WNDCLASSEX
        {
            cbSize = Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = module,
            lpszClassName = ClassName
        };

        if (RegisterClassEx(ref wc) == 0)
        {
            var error = Marshal.GetLastWin32Error();
            if (error != 1410) // ERROR_CLASS_ALREADY_EXISTS
            {
                throw new Win32Exception(error, L10n.T("无法注册托盘窗口类"));
            }
        }

        _hwnd = CreateWindowEx(
            WS_EX_TOOLWINDOW,
            ClassName,
            WindowTitle,
            WS_POPUP,
            0, 0, 0, 0,
            IntPtr.Zero,
            IntPtr.Zero,
            module,
            IntPtr.Zero);

        if (_hwnd == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), L10n.T("无法创建托盘宿主窗口"));
        }

        _taskbarCreatedMessage = RegisterWindowMessage("TaskbarCreated");

        // 0×0 的不激活窗口：让 SetForegroundWindow/TrackPopupMenu 的菜单可正常失焦关闭。
        ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
    }

    private IntPtr WindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_TRAY_CALLBACK)
        {
            var notification = (int)(lParam.ToInt64() & 0xFFFF);
            switch (notification)
            {
                case WM_LBUTTONUP:
                    // 左键单击弹出下载面板；双击继续走显示主窗口。
                    _showPanel();
                    return IntPtr.Zero;
                case WM_LBUTTONDBLCLK:
                    _showWindow();
                    return IntPtr.Zero;
                case WM_CONTEXTMENU:
                case WM_RBUTTONUP:
                    ShowMenu();
                    return IntPtr.Zero;
                case NIN_BALLOONUSERCLICK:
                    // A8：用户点击了气泡本体——交给宿主处理（如「在资源管理器中显示全部」）。
                    BalloonClicked?.Invoke();
                    return IntPtr.Zero;
            }
        }
        else if (msg == WM_COMMAND)
        {
            HandleCommand((int)(wParam.ToInt64() & 0xFFFF));
            return IntPtr.Zero;
        }
        else if (_taskbarCreatedMessage != 0 && msg == _taskbarCreatedMessage)
        {
            // Explorer 重启后图标会丢失，需要重新添加。
            _iconAdded = false;
            var data = CreateData(NIF_MESSAGE | NIF_ICON | NIF_TIP);
            if (Shell_NotifyIcon(NIM_ADD, ref data))
            {
                _iconAdded = true;
                data.uTimeoutOrVersion = NotifyIconVersion4;
                Shell_NotifyIcon(NIM_SETVERSION, ref data);
            }

            return IntPtr.Zero;
        }
        else if (msg == WM_SETTINGCHANGE)
        {
            var area = lParam == IntPtr.Zero ? null : Marshal.PtrToStringUni(lParam);
            if (string.Equals(area, "ImmersiveColorSet", StringComparison.OrdinalIgnoreCase))
            {
                RefreshIcon();
            }
        }
        else if (msg == WM_DISPLAYCHANGE)
        {
            // 缩放/分辨率变化后重新按当前 DPI 选择图标尺寸。
            RefreshIcon();
        }
        else if (msg == WM_HOTKEY && (int)wParam.ToInt64() == HotKeyId)
        {
            _toggleWindow();
            return IntPtr.Zero;
        }

        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private void ShowMenu()
    {
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero)
        {
            return;
        }

        try
        {
            var visible = _isWindowVisible();
            AppendMenu(menu, MF_STRING, (UIntPtr)CommandToggleWindow,
                visible ? L10n.T("隐藏主窗口 (Ctrl+Alt+S)") : L10n.T("显示主窗口 (Ctrl+Alt+S)"));
            AppendMenu(menu, MF_STRING, (UIntPtr)CommandPauseAll, L10n.T("暂停全部"));
            AppendMenu(menu, MF_STRING, (UIntPtr)CommandResumeAll, L10n.T("继续全部"));
            AppendMenu(menu, MF_SEPARATOR, UIntPtr.Zero, null);

            var startupEnabled = _isStartupEnabled();
            AppendMenu(menu, startupEnabled ? MF_STRING | MF_CHECKED : MF_STRING,
                (UIntPtr)CommandToggleStartup, L10n.T("开机启动"));

            AppendMenu(menu, MF_SEPARATOR, UIntPtr.Zero, null);

            // 三档限速预设，与配置里的 SpeedLimit 字符串保持同步。
            var limitBytes = SiphonConfig.ParseSpeedLimit(_getSpeedLimit());
            AppendMenu(menu, PresetFlags(limitBytes == 0),
                (UIntPtr)CommandSpeedUnlimited, L10n.T("不限速"));
            AppendMenu(menu, PresetFlags(limitBytes == 1024 * 1024),
                (UIntPtr)CommandSpeed1M, L10n.T("限速 1 MB/s"));
            AppendMenu(menu, PresetFlags(limitBytes == 256 * 1024),
                (UIntPtr)CommandSpeed256K, L10n.T("限速 256 KB/s"));

            AppendMenu(menu, MF_SEPARATOR, UIntPtr.Zero, null);
            AppendMenu(menu, MF_STRING, (UIntPtr)CommandExit, L10n.T("退出 Siphon"));

            GetCursorPos(out var point);
            SetForegroundWindow(_hwnd);
            var command = TrackPopupMenuEx(
                menu,
                TPM_RETURNCMD | TPM_RIGHTBUTTON | TPM_NONOTIFY,
                point.X,
                point.Y,
                _hwnd,
                IntPtr.Zero);

            // 菜单关闭后补一条空消息，避免托盘菜单残留在前台。
            PostMessage(_hwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero);

            if (command != 0)
            {
                HandleCommand(command);
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private void HandleCommand(int command)
    {
        switch (command)
        {
            case CommandToggleWindow:
                _toggleWindow();
                break;
            case CommandPauseAll:
                _pauseAll();
                break;
            case CommandResumeAll:
                _resumeAll();
                break;
            case CommandExit:
                _exit();
                break;
            case CommandToggleStartup:
                _toggleStartup();
                break;
            case CommandSpeedUnlimited:
                _setSpeedLimit("");
                break;
            case CommandSpeed1M:
                _setSpeedLimit("1M");
                break;
            case CommandSpeed256K:
                _setSpeedLimit("256K");
                break;
        }
    }

    private static uint PresetFlags(bool selected) => selected ? MF_STRING | MF_CHECKED : MF_STRING;

    /// <summary>更新托盘悬停提示：下载数量、速度与总百分比。</summary>
    public void SetTooltip(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || string.Equals(text, _tooltip, StringComparison.Ordinal))
        {
            return;
        }

        _tooltip = text;
        if (!_iconAdded || _hwnd == IntPtr.Zero)
        {
            return;
        }

        var data = CreateData(NIF_TIP | NIF_SHOWTIP);
        Shell_NotifyIcon(NIM_MODIFY, ref data);
    }

    /// <summary>托盘气泡通知（下载完成 / 失败）。图标未就绪时忽略。</summary>
    public void ShowNotification(string title, string message)
    {
        if (!_iconAdded || _hwnd == IntPtr.Zero)
        {
            return;
        }

        var data = CreateData(NIF_INFO);
        data.szInfoTitle = title;
        data.szInfo = message;
        data.dwInfoFlags = NIIF_INFO;
        Shell_NotifyIcon(NIM_MODIFY, ref data);
    }

    private void RefreshIcon()
    {
        if (!_iconAdded || _hwnd == IntPtr.Zero)
        {
            return;
        }

        var previous = _icon;
        _icon = LoadIconForTheme();
        var data = CreateData(NIF_ICON | NIF_TIP);
        Shell_NotifyIcon(NIM_MODIFY, ref data);

        if (previous != IntPtr.Zero)
        {
            DestroyIcon(previous);
        }
    }

    private NOTIFYICONDATAW CreateData(uint flags)
    {
        return new NOTIFYICONDATAW
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = _hwnd,
            uID = IconId,
            uFlags = flags,
            uCallbackMessage = WM_TRAY_CALLBACK,
            hIcon = _icon,
            szTip = _tooltip,
            szInfo = string.Empty,
            szInfoTitle = string.Empty
        };
    }

    private static IntPtr LoadIconForTheme()
    {
        var fileName = IsDarkTaskbar() ? "SiphonTrayDark.ico" : "SiphonTray.ico";
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", fileName);
        var size = SmallIconSize();

        var icon = File.Exists(path)
            ? LoadImage(IntPtr.Zero, path, IMAGE_ICON, size, size, LR_LOADFROMFILE)
            : IntPtr.Zero;

        return icon != IntPtr.Zero
            ? icon
            : LoadIcon(IntPtr.Zero, (IntPtr)IDI_APPLICATION);
    }

    private static bool IsDarkTaskbar()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("SystemUsesLightTheme") is int light && light == 0;
        }
        catch
        {
            return false;
        }
    }

    private static int SmallIconSize()
    {
        try
        {
            var dpi = GetDpiForSystem();
            if (dpi > 0)
            {
                var size = GetSystemMetricsForDpi(SM_CXSMICON, dpi);
                if (size > 0)
                {
                    return size;
                }
            }
        }
        catch
        {
            // 旧系统缺少 GetSystemMetricsForDpi 时退回普通度量。
        }

        var fallback = GetSystemMetrics(SM_CXSMICON);
        return fallback > 0 ? fallback : 16;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (_hwnd != IntPtr.Zero && _hotKeyRegistered)
        {
            UnregisterHotKey(_hwnd, HotKeyId);
            _hotKeyRegistered = false;
        }

        if (_hwnd != IntPtr.Zero)
        {
            if (_iconAdded)
            {
                var data = CreateData(NIF_MESSAGE | NIF_ICON | NIF_TIP);
                Shell_NotifyIcon(NIM_DELETE, ref data);
                _iconAdded = false;
            }

            DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }

        if (_icon != IntPtr.Zero)
        {
            DestroyIcon(_icon);
            _icon = IntPtr.Zero;
        }

        _wndProc = null;
    }

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public int cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public IntPtr lpszMenuName;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? moduleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX windowClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(
        int exStyle, string className, string windowName, int style,
        int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hwnd, int command);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint key);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hwnd, int id);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string message);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT point);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenu(IntPtr menu, uint flags, UIntPtr itemId, string? item);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr hwnd, IntPtr param);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool PostMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Shell_NotifyIcon(uint message, ref NOTIFYICONDATAW data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadImage(IntPtr instance, string name, uint type, int cx, int cy, uint load);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadIcon(IntPtr instance, IntPtr name);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int index, uint dpi);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();
}