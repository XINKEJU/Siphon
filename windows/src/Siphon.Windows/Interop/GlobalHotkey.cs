using System.Runtime.InteropServices;
using Siphon.Core;

namespace Siphon.Windows.Interop;

/// <summary>
/// M3：全局热键。用消息专用窗口（HWND_MESSAGE）承载 RegisterHotKey，
/// WM_HOTKEY 经消息泵分发（WinUI 主线程本身在泵 Win32 消息）。
/// 手势字符串与 macOS 口径一致："Ctrl+Alt+S"，也接受 "Win+Shift+D" 这类组合。
/// </summary>
internal sealed class GlobalHotkey : IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    private static readonly IntPtr MessageOnlyParent = new(-3); // HWND_MESSAGE
    private const int GWLP_WNDPROC = -4;

    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_WIN = 0x0008;
    private const uint MOD_NOREPEAT = 0x4000;

    private IntPtr _hwnd;
    private IntPtr _oldProc = IntPtr.Zero;
    private uint _id;
    private string? _gesture;

    /// <summary>热键触发（从 UI 线程消息泵回调）。参数为注册时的手势字符串。</summary>
    public event Action<string>? Pressed;

    /// <summary>注册当前手势；失败（被占用/手势非法）返回 false，原因写入 Error。</summary>
    public bool Register(string gesture, out string error)
    {
        Unregister();
        error = "";

        if (!TryParse(gesture, out var modifiers, out var vk, out var display))
        {
            error = L10n.T("无法解析热键手势：{0}（形如 Ctrl+Alt+S）", gesture);
            return false;
        }

        if (_hwnd == IntPtr.Zero && !TryCreateMessageWindow())
        {
            error = L10n.T("创建消息窗口失败，无法注册全局热键");
            return false;
        }

        _id = 1;
        if (!RegisterHotKey(_hwnd, _id, modifiers | MOD_NOREPEAT, vk))
        {
            var code = Marshal.GetLastWin32Error();
            error = code == 1409
                ? L10n.T("热键 {0} 已被其他程序占用", display)
                : L10n.T("注册热键失败（Win32 错误码 {0}）", code);
            return false;
        }

        _gesture = gesture;
        HookProc();
        return true;
    }

    public void Unregister()
    {
        if (_hwnd != IntPtr.Zero && _id != 0)
        {
            UnregisterHotKey(_hwnd, _id);
            _id = 0;
        }

        if (_oldProc != IntPtr.Zero && _hwnd != IntPtr.Zero)
        {
            SetWindowLongPtr(_hwnd, GWLP_WNDPROC, _oldProc);
            _oldProc = IntPtr.Zero;
        }

        _gesture = null;
    }

    public void Dispose()
    {
        Unregister();
        if (_hwnd != IntPtr.Zero)
        {
            DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }
    }

    /// <summary>解析 "Ctrl+Alt+S" 手势：修饰键 + 单个主键。返回人类可读形式供错误提示。</summary>
    private static bool TryParse(string gesture, out uint modifiers, out uint vk, out string display)
    {
        modifiers = 0;
        vk = 0;
        display = "";
        if (string.IsNullOrWhiteSpace(gesture))
        {
            return false;
        }

        uint mainKey = 0;
        foreach (var rawPart in gesture.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var part = rawPart.ToLowerInvariant();
            switch (part)
            {
                case "ctrl" or "control":
                    modifiers |= MOD_CONTROL;
                    break;
                case "alt":
                    modifiers |= MOD_ALT;
                    break;
                case "shift":
                    modifiers |= MOD_SHIFT;
                    break;
                case "win" or "windows":
                    modifiers |= MOD_WIN;
                    break;
                default:
                    if (mainKey != 0)
                    {
                        return false; // 不允许多个主键
                    }

                    mainKey = ParseMainKey(part);
                    break;
            }
        }

        if (mainKey == 0 || modifiers == 0)
        {
            return false;
        }

        vk = mainKey;
        display = gesture.Trim();
        return true;
    }

    private static uint ParseMainKey(string key)
    {
        // 单字符键：字母与数字直接用其大写 VK 码。
        if (key.Length == 1)
        {
            var c = char.ToUpperInvariant(key[0]);
            if (c is >= 'A' and <= 'Z')
            {
                return c;
            }

            if (c is >= '0' and <= '9')
            {
                return c;
            }
        }

        return key.ToLowerInvariant() switch
        {
            "f1" => 0x70, "f2" => 0x71, "f3" => 0x72, "f4" => 0x73,
            "f5" => 0x74, "f6" => 0x75, "f7" => 0x76, "f8" => 0x77,
            "f9" => 0x78, "f10" => 0x79, "f11" => 0x7A, "f12" => 0x7B,
            "space" => 0x20, "enter" or "return" => 0x0D, "tab" => 0x09,
            "esc" or "escape" => 0x1B, "home" => 0x24, "end" => 0x23,
            "insert" => 0x2D, "delete" => 0x2E,
            _ => 0
        };
    }

    private bool TryCreateMessageWindow()
    {
        var className = "SiphonHotkeyWindow_" + Guid.NewGuid().ToString("N");
        var wc = new WNDCLASS
        {
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(DefaultWndProcDelegate),
            lpszClassName = className,
            hInstance = GetModuleHandle(null)
        };
        var atom = RegisterClass(ref wc);
        if (atom == 0)
        {
            return false;
        }

        _hwnd = CreateWindowEx(0, className, "", 0, 0, 0, 0, 0,
            MessageOnlyParent, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);
        return _hwnd != IntPtr.Zero;
    }

    private void HookProc()
    {
        _oldProc = GetWindowLongPtr(_hwnd, GWLP_WNDPROC);
        _hotkeyProcDelegate = WndProc;
        SetWindowLongPtr(_hwnd, GWLP_WNDPROC,
            Marshal.GetFunctionPointerForDelegate(_hotkeyProcDelegate));
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_HOTKEY && wParam.ToInt64() == _id)
        {
            Pressed?.Invoke(_gesture ?? "");
        }

        return CallWindowProc(_oldProc, hWnd, msg, wParam, lParam);
    }

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private static readonly WndProcDelegate DefaultWndProcDelegate = DefWindowProcProc;
    private WndProcDelegate? _hotkeyProcDelegate;

    private static IntPtr DefWindowProcProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
        => DefWindowProc(hwnd, msg, wParam, lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct WNDCLASS
    {
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClass(ref WNDCLASS wc);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(uint style, string className, string windowName,
        uint styleFlags, int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hwnd, uint id, uint modifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hwnd, uint id);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? name);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr newProc);

    [DllImport("user32.dll")]
    private static extern IntPtr CallWindowProc(IntPtr prevProc, IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
}
