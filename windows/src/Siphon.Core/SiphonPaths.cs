using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace Siphon.Core;

/// <summary>
/// Windows 版所有持久化路径的唯一出处。目录结构与 macOS 版保持语义一致，
/// 但落在 %LOCALAPPDATA%\Siphon 而不是 Application Support。
/// O6 便携模式：exe 旁存在 <c>portable.flag</c> 时，数据根切到 <c>&lt;exe 目录&gt;\Data</c>——
/// 任务/配置/日志全部随程序目录走，整个文件夹拷走即迁移；与安装版互不干扰
/// （单实例标识按数据目录派生，天然隔离）。
/// </summary>
public static class SiphonPaths
{
    public const string AppName = "Siphon";

    /// <summary>便携模式标记文件名（放在 exe 旁；便携 zip 由安装器脚本 -PortableZip 生成时写入）。</summary>
    public const string PortableFlagFile = "portable.flag";

    /// <summary>便携模式数据子目录名（与 exe 同级）。</summary>
    public const string PortableDataDir = "Data";

    public static bool IsPortable { get; } =
        OperatingSystem.IsWindows() && File.Exists(Path.Combine(AppContext.BaseDirectory, PortableFlagFile));

    /// <summary>
    /// 数据根目录。便携模式（exe 旁 portable.flag）→ &lt;exe 目录&gt;\Data；
    /// 可用 SIPHON_DATA_DIR 覆盖（测试/高级部署）；默认 %LOCALAPPDATA%\Siphon。
    /// </summary>
    public static string Root { get; } = ResolveRoot();

    private static string ResolveRoot()
    {
        var custom = Environment.GetEnvironmentVariable("SIPHON_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(custom))
        {
            try
            {
                return Path.GetFullPath(Environment.ExpandEnvironmentVariables(custom.Trim()));
            }
            catch
            {
                // 非法路径回退默认目录。
            }
        }

        if (IsPortable)
        {
            return Path.Combine(AppContext.BaseDirectory, PortableDataDir);
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppName);
    }

    public static string TasksFile => Path.Combine(Root, "tasks.json");
    public static string ConfigFile => Path.Combine(Root, "config.json");
    public static string TokenFile => Path.Combine(Root, "local-api-token");
    public static string Aria2SecretFile => Path.Combine(Root, "aria2-rpc-secret");
    public static string Aria2SessionFile => Path.Combine(Root, "aria2-session.a2");
    public static string TorrentDir => Path.Combine(Root, "torrents");
    public static string NativeMessagingDir => Path.Combine(Root, "native-messaging");

    /// <summary>轮转日志目录（C15/F4）。</summary>
    public static string LogsDir => Path.Combine(Root, "logs");

    public static string DefaultDownloadDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    /// <summary>
    /// 归一化 Windows 路径：正斜杠 / 反斜杠统一成反斜杠，展开环境变量与 <c>~</c>，
    /// 并转成绝对路径。config.json 里的下载目录可能来自手工编辑、CLI 或测试脚本
    /// （例如 <c>C:/Users/.../dl</c>），混用分隔符会让 <c>explorer /select,</c> 解析失败
    /// 并回退到「文档」目录，也会让 ShellExecute 找不到文件，所以入口统一收口到这里。
    /// </summary>
    public static string NormalizePath(string? path, string fallback)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return fallback;
        }

        var expanded = Environment.ExpandEnvironmentVariables(path.Trim());
        if (expanded == "~" || expanded.StartsWith("~/") || expanded.StartsWith("~\\"))
        {
            expanded = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                expanded.Length > 2 ? expanded[2..] : "");
        }

        try
        {
            var unified = expanded
                .Replace('/', Path.DirectorySeparatorChar)
                .Replace('\\', Path.DirectorySeparatorChar);
            var full = Path.GetFullPath(unified);
            // 目录末尾的分隔符在比较与 explorer 参数里没有意义（盘符根 C:\ 除外）。
            if (full.Length > 3 && full.EndsWith(Path.DirectorySeparatorChar))
            {
                full = full.TrimEnd(Path.DirectorySeparatorChar);
            }

            return full;
        }
        catch
        {
            return expanded;
        }
    }

    private static bool _aclApplied;

    public static void EnsureCreated()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(TorrentDir);

        // 数据目录等价于 macOS 的 0700：关闭继承，只保留当前用户。
        if (!_aclApplied)
        {
            _aclApplied = true;
            RestrictDirectoryToCurrentUser(Root);
        }
    }

    /// <summary>目录 DACL 收紧到仅当前用户（等价 0700），新文件继承该规则。</summary>
    public static void RestrictDirectoryToCurrentUser(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            var user = WindowsIdentity.GetCurrent().User;
            if (user is null)
            {
                return;
            }

            var security = new DirectorySecurity();
            security.SetOwner(user);
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(
                user,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            new DirectoryInfo(path).SetAccessControl(security);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(L10n.T("[Siphon] 收紧目录 ACL 失败：{0}", ex.Message));
        }
    }

    /// <summary>
    /// 定位 aria2c：随应用分发的 tools/aria2/**、用户目录副本、PATH，最后是常见安装位置。
    /// </summary>
    public static string? FindAria2()
    {
        foreach (var candidate in Aria2Candidates())
        {
            if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static IEnumerable<string> Aria2Candidates()
    {
        var baseDir = AppContext.BaseDirectory;

        // windows/tools/aria2/<version>/aria2c.exe（开发目录）与发布目录 tools/aria2/aria2c.exe。
        var toolsRoot = Path.Combine(baseDir, "tools", "aria2");
        if (Directory.Exists(toolsRoot))
        {
            foreach (var found in Directory.EnumerateFiles(toolsRoot, "aria2c.exe", SearchOption.AllDirectories))
            {
                yield return found;
            }
        }

        // 从 bin/x64/Debug/... 向上回溯到 windows/，再找 tools/aria2。
        var dir = new DirectoryInfo(baseDir);
        for (var i = 0; i < 8 && dir is not null; i++)
        {
            var probe = Path.Combine(dir.FullName, "tools", "aria2");
            if (Directory.Exists(probe))
            {
                foreach (var found in Directory.EnumerateFiles(probe, "aria2c.exe", SearchOption.AllDirectories))
                {
                    yield return found;
                }
            }

            dir = dir.Parent;
        }

        yield return Path.Combine(Root, "aria2c.exe");

        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var part in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            yield return Path.Combine(part.Trim(), "aria2c.exe");
        }

        yield return @"C:\Program Files\aria2\aria2c.exe";
        yield return @"C:\Program Files (x86)\aria2\aria2c.exe";
    }
}

/// <summary>读取/生成 32 字节随机十六进制令牌，并写到 owner-only 语义的文件。</summary>
public static class LocalAuthToken
{
    private static readonly object Gate = new();
    private static string? _cached;

    /// <summary>当前令牌；首次调用时生成并发布到 %LOCALAPPDATA%\Siphon\local-api-token。</summary>
    public static string Current()
    {
        lock (Gate)
        {
            if (_cached is not null)
            {
                return _cached;
            }

            var fromEnvironment = Environment.GetEnvironmentVariable("SIPHON_LOCAL_API_TOKEN");
            if (!string.IsNullOrWhiteSpace(fromEnvironment))
            {
                _cached = fromEnvironment.Trim();
                return _cached;
            }

            SiphonPaths.EnsureCreated();
            var existing = ReadExisting();
            if (existing is not null)
            {
                _cached = existing;
                // 旧版本生成的令牌也要在启动时补上 owner-only DACL。
                RestrictToCurrentUser(SiphonPaths.TokenFile);
                return _cached;
            }

            var token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
                .ToLowerInvariant();
            WriteFile(token);
            _cached = token;
            return token;
        }
    }

    /// <summary>只读取已有令牌，不生成；CLI / 网关在应用未启动时使用。</summary>
    public static string? ReadExisting()
    {
        try
        {
            if (!File.Exists(SiphonPaths.TokenFile))
            {
                return null;
            }

            var text = File.ReadAllText(SiphonPaths.TokenFile, Encoding.UTF8).Trim();
            return text.Length == 0 ? null : text;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>轮换令牌（设置页“重新生成”）。</summary>
    public static string Rotate()
    {
        lock (Gate)
        {
            var token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
                .ToLowerInvariant();
            WriteFile(token);
            _cached = token;
            return token;
        }
    }

    /// <summary>接受 "Bearer &lt;token&gt;" 与裸 token 两种形式，常量时间比较。</summary>
    public static bool Verify(string? presented)
    {
        if (string.IsNullOrWhiteSpace(presented))
        {
            return false;
        }

        var candidate = presented.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? presented[7..].Trim()
            : presented.Trim();
        return ConstantTimeEquals(candidate, Current());
    }

    public static bool ConstantTimeEquals(string a, string b)
    {
        var left = Encoding.UTF8.GetBytes(a);
        var right = Encoding.UTF8.GetBytes(b);
        if (left.Length != right.Length)
        {
            return false;
        }

        var diff = 0;
        for (var i = 0; i < left.Length; i++)
        {
            diff |= left[i] ^ right[i];
        }

        return diff == 0;
    }

    private static void WriteFile(string token)
    {
        SiphonPaths.EnsureCreated();
        var temp = SiphonPaths.TokenFile + ".tmp";
        File.WriteAllText(temp, token, new UTF8Encoding(false));
        File.Move(temp, SiphonPaths.TokenFile, overwrite: true);
        try
        {
            File.SetAttributes(SiphonPaths.TokenFile, FileAttributes.Hidden);
        }
        catch
        {
            // 某些文件系统不允许设置隐藏属性；令牌仍只存在于当前用户目录。
        }

        RestrictToCurrentUser(SiphonPaths.TokenFile);
    }

    /// <summary>
    /// 把文件 DACL 收紧到仅当前用户（等价于 macOS 的 0600）。
    /// 关闭继承并只保留一条 FullControl 规则；失败时退化为仅隐藏文件。
    /// </summary>
    public static void RestrictToCurrentUser(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            var user = WindowsIdentity.GetCurrent().User;
            if (user is null)
            {
                return;
            }

            var security = new FileSecurity();
            security.SetOwner(user);
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(
                user, FileSystemRights.FullControl, AccessControlType.Allow));
            new FileInfo(path).SetAccessControl(security);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(L10n.T("[Siphon] 收紧 ACL 失败：{0}", ex.Message));
        }
    }
}