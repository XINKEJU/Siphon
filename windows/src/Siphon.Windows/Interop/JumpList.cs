using System.Runtime.InteropServices;
using Siphon.Core;

namespace Siphon.Windows.Interop;

/// <summary>
/// 任务栏 Jump List：右键任务栏图标时提供“显示主窗口 / 暂停全部 / 继续全部”。
/// 通过 ICustomDestinationList 提交 IShellLink 任务，并为 unpackaged 应用在
/// 开始菜单创建带 AppUserModelID 的快捷方式；任何一步失败都静默跳过。
/// </summary>
internal static class JumpList
{
    private const string AppUserModelId = "Siphon.DownloadManager";

    private static readonly Guid ShellLinkClsid = new("00021401-0000-0000-C000-000000000046");
    private static readonly Guid DestinationListClsid = new("77F10CF0-3DB5-4966-B520-B7C54FD35ED6");
    private static readonly Guid EnumerableCollectionClsid = new("2D3468C1-36A7-43B6-AC24-D3F02FD9607A");
    private static readonly Guid ObjectArrayIid = new("92CA9DCD-5622-4BBA-A805-5E9F541BD8C9");
    private static readonly Guid AppUserModelFmtid = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");
    private static readonly Guid SummaryFmtid = new("F29F85E0-4FF9-1068-AB91-08002B27B3D9");

    private const uint GpsReadWrite = 0x00000002;
    private const ushort VtLpwstr = 31;
    private const int ShcneAssocChanged = 0x08000000;
    private const uint ShcnfFlush = 0x1000;

    /// <summary>必须在创建任务栏按钮前调用，让窗口与 Jump List 使用同一个 AppUserModelID。</summary>
    public static void SetAppId()
    {
        try
        {
            SetCurrentProcessExplicitAppUserModelID(AppUserModelId);
        }
        catch
        {
            // 旧系统或受限环境下忽略。
        }
    }

    /// <summary>生成用户任务列表；涉及磁盘与 COM，建议在后台线程调用一次。</summary>
    public static void Apply()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe))
            {
                return;
            }

            EnsureStartMenuShortcut(exe);

            var directory = Path.Combine(Path.GetTempPath(), "SiphonJumpList");
            Directory.CreateDirectory(directory);
            foreach (var old in Directory.EnumerateFiles(directory, "*.lnk"))
            {
                try
                {
                    File.Delete(old);
                }
                catch
                {
                    // 旧文件删除失败不影响新建。
                }
            }

            var collection = (IObjectCollection)CreateComObject(EnumerableCollectionClsid);

            var tasks = new (string Name, string Arguments)[]
            {
                (L10n.T("显示主窗口"), "siphon://show"),
                (L10n.T("显示下载小窗"), "siphon://popup"),
                (L10n.T("暂停全部"), "siphon://pause"),
                (L10n.T("继续全部"), "siphon://resume")
            };

            foreach (var (name, arguments) in tasks)
            {
                // AddUserTasks 只接受 IShellLink / IShellItem 对象，必须直接提交链接对象，
                // 不能提交 .lnk 路径对应的 IShellItem，否则会返回 0x80040F03。
                var link = CreateTaskLink(exe, Path.Combine(directory, name + ".lnk"), name, arguments);
                collection.AddObject(link);
            }

            var list = (ICustomDestinationList)CreateComObject(DestinationListClsid);
            list.SetAppID(AppUserModelId);

            var iid = ObjectArrayIid;
            list.BeginList(out _, ref iid, out _);
            list.AddUserTasks((IObjectArray)collection);
            list.CommitList();
        }
        catch
        {
            // Jump List 属于增强功能，失败时不影响下载与托盘。
        }
    }

    private static object CreateComObject(Guid clsid)
    {
        var type = Type.GetTypeFromCLSID(clsid)
                   ?? throw new InvalidOperationException(L10n.T("无法定位 COM 类型 {0}", clsid));
        return Activator.CreateInstance(type)
               ?? throw new InvalidOperationException(L10n.T("无法创建 COM 实例 {0}", clsid));
    }

    /// <summary>
    /// 开始菜单快捷方式承担 AppID 注册（任务栏按 AppUserModelID 归组并取图标）。
    ///
    /// 必须每次启动都重写：任务栏解析 AppID 图标时读的是这份快捷方式，
    /// 旧快捷方式一旦指向已不存在的构建（例如早期 Debug 输出的 exe），
    /// 任务栏按钮就会退回 Windows 的通用占位图标——窗口图标设对了也没用。
    /// </summary>
    private static void EnsureStartMenuShortcut(string exe)
    {
        try
        {
            var path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Siphon.lnk");

            var link = (IShellLinkW)CreateComObject(ShellLinkClsid);
            link.SetPath(exe);
            link.SetDescription("Siphon");
            link.SetIconLocation(exe, 0);
            link.SetWorkingDirectory(Path.GetDirectoryName(exe) ?? string.Empty);
            SetStringProperty(link, AppUserModelFmtid, 5, AppUserModelId);
            ((IPersistFile)link).Save(path, true);
            SHChangeNotify(ShcneAssocChanged, ShcnfFlush, IntPtr.Zero, IntPtr.Zero);
        }
        catch
        {
            // 开始菜单不可写时跳过：任务栏图标会退回默认，但不影响功能。
        }
    }

    private static object CreateTaskLink(string exe, string path, string title, string arguments)
    {
        var link = (IShellLinkW)CreateComObject(ShellLinkClsid);
        link.SetPath(exe);
        link.SetDescription(title);
        link.SetIconLocation(exe, 0);
        link.SetArguments(arguments);
        SetStringProperty(link, SummaryFmtid, 2, title);
        SetStringProperty(link, AppUserModelFmtid, 5, AppUserModelId);
        ((IPersistFile)link).Save(path, true);
        return link;
    }

    /// <summary>通过链接自身的 IPropertyStore 写入字符串属性（PKEY_Title / AppUserModelID）。</summary>
    private static void SetStringProperty(object link, Guid fmtid, uint pid, string value)
    {
        var store = (IPropertyStore)link;
        var key = new PropertyKey { FormatId = fmtid, PropertyId = pid };
        var variant = new PropVariant
        {
            VariantType = VtLpwstr,
            Pointer = Marshal.StringToCoTaskMemUni(value)
        };

        try
        {
            store.SetValue(ref key, ref variant);
            store.Commit();
        }
        finally
        {
            Marshal.FreeCoTaskMem(variant.Pointer);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid FormatId;
        public uint PropertyId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public ushort VariantType;
        public ushort Reserved1;
        public ushort Reserved2;
        public ushort Reserved3;
        public IntPtr Pointer;
        public IntPtr Pointer2;
    }

    [ComImport]
    [Guid("92CA9DCD-5622-4BBA-A805-5E9F541BD8C9")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IObjectArray
    {
        uint GetCount();

        [return: MarshalAs(UnmanagedType.Interface)]
        object GetAt(uint index, ref Guid riid);
    }

    // ComImport 接口不能依赖继承关系，基接口方法需要按 vtable 顺序重复声明。
    [ComImport]
    [Guid("5632B1A4-E38A-400A-928A-D4CD63230295")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IObjectCollection
    {
        uint GetCount();

        [return: MarshalAs(UnmanagedType.Interface)]
        object GetAt(uint index, ref Guid riid);

        void AddObject([MarshalAs(UnmanagedType.IUnknown)] object item);

        void AddFromArray(IObjectArray source);

        void RemoveObjectAt(uint index);

        void Clear();
    }

    [ComImport]
    [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        uint GetCount();

        void GetAt(uint index, out PropertyKey key);

        void GetValue(ref PropertyKey key, out PropVariant value);

        void SetValue(ref PropertyKey key, ref PropVariant value);

        void Commit();
    }

    [ComImport]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath(IntPtr file, int length, IntPtr findData, uint flags);

        void GetIDList(out IntPtr idList);

        void SetIDList(IntPtr idList);

        void GetDescription(IntPtr name, int length);

        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);

        void GetWorkingDirectory(IntPtr directory, int length);

        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string directory);

        void GetArguments(IntPtr arguments, int length);

        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string arguments);

        void GetHotkey(out short hotkey);

        void SetHotkey(short hotkey);

        void GetShowCmd(out int showCommand);

        void SetShowCmd(int showCommand);

        void GetIconLocation(IntPtr iconPath, int length, out int iconIndex);

        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string iconPath, int iconIndex);

        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);

        void Resolve(IntPtr hwnd, uint flags);

        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }

    [ComImport]
    [Guid("0000010b-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPersistFile
    {
        void GetClassID(out Guid classId);

        [PreserveSig]
        int IsDirty();

        void Load([MarshalAs(UnmanagedType.LPWStr)] string fileName, uint mode);

        void Save([MarshalAs(UnmanagedType.LPWStr)] string fileName,
            [MarshalAs(UnmanagedType.Bool)] bool remember);

        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string fileName);

        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string fileName);
    }

    [ComImport]
    [Guid("6332DEBF-87B5-4670-90C0-5E57B408A49E")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICustomDestinationList
    {
        void SetAppID([MarshalAs(UnmanagedType.LPWStr)] string appId);

        void BeginList(out uint minSlots, ref Guid riid,
            [MarshalAs(UnmanagedType.Interface)] out object removedDestinations);

        void AppendCategory([MarshalAs(UnmanagedType.LPWStr)] string category, IObjectArray items);

        void AppendKnownCategory(int category);

        void AddUserTasks(IObjectArray tasks);

        void CommitList();

        void GetRemovedDestinations(ref Guid riid,
            [MarshalAs(UnmanagedType.Interface)] out object removedDestinations);

        void DeleteList([MarshalAs(UnmanagedType.LPWStr)] string? appId);

        void AbortList();
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(
        [MarshalAs(UnmanagedType.LPWStr)] string appId);

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);
}
