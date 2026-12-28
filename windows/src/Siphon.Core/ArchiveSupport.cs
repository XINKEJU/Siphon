using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text.Json.Nodes;

namespace Siphon.Core;

// ---------------------------------------------------------------------------
// B22 — 归档：解压 / 测试 / 修复 / 自动归类（zip 走 BCL，7z/rar 走系统 7z）
// ---------------------------------------------------------------------------

public enum ArchiveKind
{
    Zip,
    Tar,
    SevenZip,
    Rar,
    Unknown
}

/// <summary>归档中的一个条目。</summary>
public sealed record ArchiveEntryInfo(string Name, long Size, long CompressedSize, bool IsDirectory);

/// <summary>安全策略拒绝（不能被加密归档的回退逻辑吞掉）。</summary>
public sealed class ArchiveSecurityException : IOException
{
    public ArchiveSecurityException(string message) : base(message) { }
}

/// <summary>加密归档未提供密码（触发 D11 密码列表自动回退）。</summary>
public sealed class ArchivePasswordRequiredException : IOException
{
    public ArchivePasswordRequiredException(string message) : base(message) { }
}

/// <summary>完整性测试结果。</summary>
public sealed record ArchiveTestReport(bool Ok, IReadOnlyList<string> Errors, IReadOnlyList<string> Passed);

/// <summary>解压/测试/修复/自动归类。所有外部工具缺失时明确失败，绝不伪造成功。</summary>
public sealed class ArchiveManager
{
    public const int MaxEntryCount = 20_000;
    public const long MaxExpandedBytes = 2L << 30;

    public static ArchiveKind KindOf(string path)
    {
        var lower = path.ToLowerInvariant();
        if (lower.EndsWith(".zip", StringComparison.Ordinal)) return ArchiveKind.Zip;
        if (lower.EndsWith(".7z", StringComparison.Ordinal)) return ArchiveKind.SevenZip;
        if (lower.EndsWith(".rar", StringComparison.Ordinal)) return ArchiveKind.Rar;
        if (lower.EndsWith(".tar", StringComparison.Ordinal) ||
            lower.EndsWith(".tar.gz", StringComparison.Ordinal) || lower.EndsWith(".tgz", StringComparison.Ordinal) ||
            lower.EndsWith(".tar.bz2", StringComparison.Ordinal) || lower.EndsWith(".tbz2", StringComparison.Ordinal) ||
            lower.EndsWith(".tbz", StringComparison.Ordinal) ||
            lower.EndsWith(".tar.xz", StringComparison.Ordinal) || lower.EndsWith(".txz", StringComparison.Ordinal))
        {
            return ArchiveKind.Tar;
        }

        return ArchiveKind.Unknown;
    }

    /// <summary>
    /// Zip Slip 防护：拒绝绝对路径、.. 穿越、盘符、反斜杠（统一按 / 处理）与控制字符。
    /// </summary>
    public static string? ValidateEntryNames(IEnumerable<string> names)
    {
        var count = 0;
        foreach (var raw in names)
        {
            count++;
            if (count > MaxEntryCount)
            {
                return L10n.T("归档条目数超过 {0} 上限", MaxEntryCount);
            }

            var name = raw.Replace('\\', '/');
            if (string.IsNullOrEmpty(name) || name.StartsWith('/'))
            {
                return L10n.T("归档包含绝对路径条目：{0}", Truncate(raw));
            }

            if (name.Any(c => c < 0x20 || c == 0x7F))
            {
                return L10n.T("归档条目包含控制字符");
            }

            if (name.Split('/').Any(part => part == ".."))
            {
                return L10n.T("归档包含路径穿越条目：{0}", Truncate(raw));
            }

            if (name.Length >= 2 && name[1] == ':')
            {
                return L10n.T("归档包含盘符路径：{0}", Truncate(raw));
            }
        }

        return null;
    }

    private static string Truncate(string value) => value.Length <= 80 ? value : value[..80];

    /// <summary>把归档内相对路径安全地映射到目标目录，越界即抛异常。</summary>
    public static string SafeDestination(string destinationRoot, string entryName)
    {
        var root = Path.GetFullPath(destinationRoot);
        var relative = entryName.Replace('\\', '/');
        var combined = Path.GetFullPath(Path.Combine(root, relative));
        var prefix = root.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
            ? root
            : root + Path.DirectorySeparatorChar;
        if (!string.Equals(combined, root, StringComparison.OrdinalIgnoreCase) &&
            !combined.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArchiveSecurityException(L10n.T("归档条目越界：{0}", entryName));
        }

        return combined;
    }

    // MARK: - D11 密码列表

    /// <summary>
    /// D11 密码列表候选：显式密码优先，其次主密码（ArchivePassword），再按
    /// ArchivePasswords 列表顺序；去重、去空白。
    /// </summary>
    internal static IReadOnlyList<string> GetCandidatePasswords(string? explicitPassword)
    {
        var config = SiphonConfig.Load();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();
        foreach (var candidate in new[] { explicitPassword, config.ArchivePassword }
                     .Concat(config.ArchivePasswords))
        {
            var value = (candidate ?? "").Trim();
            if (value.Length > 0 && seen.Add(value))
            {
                result.Add(value);
            }
        }

        return result;
    }

    /// <summary>判断文本是否可能由密码错误 / 加密归档引起（7z 与 BCL 输出口径；7z 输出恒为英文）。</summary>
    private static bool LooksLikePasswordText(string text)
    {
        return text.Contains("Wrong password", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Enter password", StringComparison.OrdinalIgnoreCase)
            || text.Contains("encrypted", StringComparison.OrdinalIgnoreCase)
            || text.Contains("AES", StringComparison.Ordinal);
    }

    private static bool LooksLikePasswordError(Exception ex)
        => ex is ArchivePasswordRequiredException || LooksLikePasswordText(ex.Message);

    /// <summary>
    /// 密码列表回退：显式/主密码失败后按 ArchivePasswords 顺序重试，
    /// 全部失败时抛出原始异常。
    /// </summary>
    private static async Task<T> WithPasswordCandidatesAsync<T>(
        Func<string?, CancellationToken, Task<T>> action,
        string? explicitPassword, Exception original, CancellationToken ct)
    {
        var candidates = GetCandidatePasswords(explicitPassword);
        if (candidates.Count > 0)
        {
            SiphonLog.Info(L10n.T("归档需要密码，按密码列表尝试（{0} 个候选）", candidates.Count));
        }

        var tried = new HashSet<string>(StringComparer.Ordinal) { explicitPassword ?? "" };
        foreach (var candidate in candidates)
        {
            if (!tried.Add(candidate))
            {
                continue;
            }

            try
            {
                return await action(candidate, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (LooksLikePasswordError(ex))
            {
                continue;
            }
        }

        throw original;
    }

    /// <summary>列出归档条目。</summary>
    public static async Task<IReadOnlyList<ArchiveEntryInfo>> ListAsync(string path, string? password = null, CancellationToken ct = default)
    {
        try
        {
            return await ListCoreAsync(path, password, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (LooksLikePasswordError(ex))
        {
            return await WithPasswordCandidatesAsync(
                (p, token) => ListCoreAsync(path, p, token), password, ex, ct).ConfigureAwait(false);
        }
    }

    private static async Task<IReadOnlyList<ArchiveEntryInfo>> ListCoreAsync(
        string path, string? password, CancellationToken ct)
    {
        EnsureFile(path);
        switch (KindOf(path))
        {
            case ArchiveKind.Zip:
                return ListZip(path);
            case ArchiveKind.Tar:
                return ListTar(path, ct);
            case ArchiveKind.SevenZip:
            case ArchiveKind.Rar:
                return ParseSevenListings(await SevenListAsync(path, password, ct).ConfigureAwait(false));
            default:
                throw new NotSupportedException(L10n.T("不支持的归档格式：{0}", Path.GetFileName(path)));
        }
    }

    /// <summary>
    /// 解压。zip / 未压缩的 tar / tar.gz 使用 BCL；7z / rar / tar.bz2 / tar.xz 使用外部工具。
    /// 密码错误时按 D11 密码列表（主密码 + ArchivePasswords）顺序自动重试。
    /// </summary>
    public static async Task<IReadOnlyList<string>> ExtractAsync(
        string path, string destination, string? password = null, CancellationToken ct = default)
    {
        try
        {
            return await ExtractCoreAsync(path, destination, password, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (LooksLikePasswordError(ex))
        {
            return await WithPasswordCandidatesAsync(
                (p, token) => ExtractCoreAsync(path, destination, p, token), password, ex, ct)
                .ConfigureAwait(false);
        }
    }

    private static async Task<IReadOnlyList<string>> ExtractCoreAsync(
        string path, string destination, string? password, CancellationToken ct)
    {
        EnsureFile(path);
        var kind = KindOf(path);
        if (kind == ArchiveKind.Unknown)
        {
            throw new NotSupportedException(L10n.T("不支持的归档格式：{0}", Path.GetFileName(path)));
        }

        Directory.CreateDirectory(destination);

        // 7z/rar 在交给外部工具前先按清单校验条目名，避免 Zip Slip。
        if (kind is ArchiveKind.SevenZip or ArchiveKind.Rar)
        {
            var names = (await SevenListAsync(path, password, ct).ConfigureAwait(false))
                .Where(line => line.StartsWith("Path = ", StringComparison.Ordinal))
                .Select(line => line["Path = ".Length..].Trim())
                .Where(name => name.Length > 0)
                .ToArray();
            var reason = ValidateEntryNames(names);
            if (reason is not null)
            {
                throw new InvalidDataException(L10n.T("已拒绝解压：{0}", reason));
            }
        }

        var written = new List<string>();
        switch (kind)
        {
            case ArchiveKind.Zip:
                if (ZipHasEncryptedEntries(path))
                {
                    if (string.IsNullOrWhiteSpace(password))
                    {
                        // 专用异常触发外层按密码列表自动重试。
                        throw new ArchivePasswordRequiredException(L10n.T("加密归档：未提供密码"));
                    }

                    // BCL 读加密条目不报错、只产出垃圾字节，加密 zip 统一交给 7z 解密。
                    await SevenExtractAsync(path, destination, password, "x", ct).ConfigureAwait(false);
                    written.AddRange(EnumerateFiles(destination));
                    break;
                }

                await ExtractZipAsync(path, destination, password, written, ct).ConfigureAwait(false);
                break;
            case ArchiveKind.Tar:
                await ExtractTarAsync(path, destination, written, ct).ConfigureAwait(false);
                break;
            case ArchiveKind.SevenZip:
            case ArchiveKind.Rar:
                await SevenExtractAsync(path, destination, password, "x", ct).ConfigureAwait(false);
                written.AddRange(EnumerateFiles(destination));
                break;
        }

        return written;
    }

    private static async Task<ArchiveTestReport> TestSevenReportAsync(string path, string? password, CancellationToken ct)
    {
        var sevenErrors = await SevenTestAsync(path, password, ct).ConfigureAwait(false);
        return new ArchiveTestReport(sevenErrors.Count == 0, sevenErrors, Array.Empty<string>());
    }

    /// <summary>
    /// 检查 zip 中央目录条目的 general-purpose flag bit0（加密标志）。
    /// BCL 不暴露该标志且读加密条目时不报错、只产出垃圾字节，必须自行检测。
    /// </summary>
    internal static bool ZipHasEncryptedEntries(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var reader = new BinaryReader(stream);
            while (stream.Length - stream.Position >= 46)
            {
                var sig = reader.ReadUInt32();
                if (sig != 0x02014b50u)
                {
                    stream.Seek(-3, SeekOrigin.Current);
                    continue;
                }

                stream.Seek(4, SeekOrigin.Current); // version made by + version needed
                var flags = reader.ReadUInt16();
                if ((flags & 1) != 0)
                {
                    return true;
                }

                stream.Seek(18, SeekOrigin.Current); // method/time/date/crc/sizes
                var nameLen = reader.ReadUInt16();
                var extraLen = reader.ReadUInt16();
                var commentLen = reader.ReadUInt16();
                stream.Seek(12 + nameLen + extraLen + commentLen, SeekOrigin.Current);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OutOfMemoryException)
        {
            // 结构读不出来时按非加密处理，交给后续解压逻辑给明确报错。
        }

        return false;
    }

    /// <summary>加密 zip 的测试统一走 7z（BCL 校验对加密条目会假通过）；无候选密码时明确报错。</summary>
    private static async Task<ArchiveTestReport> TestEncryptedZipAsync(string path, string? password, CancellationToken ct)
    {
        var candidates = GetCandidatePasswords(password);
        var lastErrors = new List<string>();
        foreach (var candidate in candidates)
        {
            var sevenErrors = await SevenTestAsync(path, candidate, ct).ConfigureAwait(false);
            if (sevenErrors.Count == 0)
            {
                return new ArchiveTestReport(true, Array.Empty<string>(),
                    new[] { L10n.T("7z 加密项校验通过") });
            }

            lastErrors.AddRange(sevenErrors);
        }

        if (candidates.Count == 0)
        {
            lastErrors.Add(L10n.T("加密归档：未提供密码（请在选项 → 归档设置密码或密码列表）"));
        }

        return new ArchiveTestReport(false, lastErrors, Array.Empty<string>());
    }

    /// <summary>zip 逐项读取校验 CRC；其它格式调用 7z t。</summary>
    public static async Task<ArchiveTestReport> TestAsync(string path, string? password = null, CancellationToken ct = default)
    {
        EnsureFile(path);
        var errors = new List<string>();
        var passed = new List<string>();
        var kind = KindOf(path);

        if (kind == ArchiveKind.Zip)
        {
            using var archive = ZipFile.OpenRead(path);
            var reason = ValidateEntryNames(archive.Entries.Select(entry => entry.FullName));
            if (reason is not null)
            {
                return new ArchiveTestReport(false, new[] { reason }, Array.Empty<string>());
            }

            if (ZipHasEncryptedEntries(path))
            {
                return await TestEncryptedZipAsync(path, password, ct).ConfigureAwait(false);
            }

            foreach (var entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();
                if (entry.FullName.EndsWith('/')) continue;
                try
                {
                    await using var stream = entry.Open();
                    await stream.CopyToAsync(Stream.Null, ct).ConfigureAwait(false);
                    passed.Add(entry.FullName);
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException)
                {
                    errors.Add($"{entry.FullName}: {ex.Message}");
                }
            }

            if (errors.Count > 0 &&
                (LooksLikePasswordText(string.Join('\n', errors)) || !string.IsNullOrWhiteSpace(password)))
            {
                // 加密 zip 的逐项校验交给 7z：先显式/主密码，再按密码列表顺序尝试。
                foreach (var candidate in GetCandidatePasswords(password))
                {
                    var sevenErrors = await SevenTestAsync(path, candidate, ct).ConfigureAwait(false);
                    if (sevenErrors.Count == 0)
                    {
                        errors.Clear();
                        passed.Add(L10n.T("7z 加密项校验通过"));
                        break;
                    }
                }
            }

            return new ArchiveTestReport(errors.Count == 0, errors, passed);
        }

        if (kind is ArchiveKind.SevenZip or ArchiveKind.Rar)
        {
            var sevenErrors = await SevenTestAsync(path, password, ct).ConfigureAwait(false);
            if (sevenErrors.Count > 0 && LooksLikePasswordText(string.Join('\n', sevenErrors)))
            {
                try
                {
                    return await WithPasswordCandidatesAsync(
                        (p, token) => TestSevenReportAsync(path, p, token), password,
                        new IOException(string.Join('\n', sevenErrors)), ct).ConfigureAwait(false);
                }
                catch (IOException)
                {
                    // 全部候选密码失败，回退到原始失败报告。
                }
            }

            return new ArchiveTestReport(sevenErrors.Count == 0, sevenErrors, Array.Empty<string>());
        }

        // tar：BCL 顺序读取，数据损坏时 TarReader 会抛异常。
        if (kind == ArchiveKind.Tar)
        {
            try
            {
                await foreach (var name in ReadTarNamesAsync(path, ct).ConfigureAwait(false))
                {
                    passed.Add(name);
                }

                return new ArchiveTestReport(true, errors, passed);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException)
            {
                return new ArchiveTestReport(false, new[] { ex.Message }, passed);
            }
        }

        throw new NotSupportedException(L10n.T("不支持的归档格式：{0}", Path.GetFileName(path)));
    }

    /// <summary>
    /// 修复：用 7z x 提取可读成员，再用 7z a 重建目标归档（保留原文件不动）。
    /// 没有 7z 时明确失败；不使用 7z rn 修改原归档，避免二次破坏。
    /// </summary>
    public static async Task<string> RepairAsync(string path, string destination, string? password = null, CancellationToken ct = default)
    {
        EnsureFile(path);
        var seven = Resolve7z()
            ?? throw new InvalidOperationException(L10n.T("修复需要 7z（7z.exe / 7za / 7z），但本机未找到；请安装后加入 PATH。"));

        var temp = Path.Combine(Path.GetTempPath(), "siphon-repair-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var recover = new ProcessStartInfo(seven)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            recover.ArgumentList.Add("x");
            recover.ArgumentList.Add("-y");
            recover.ArgumentList.Add("-o" + temp);
            if (!string.IsNullOrWhiteSpace(password))
            {
                recover.ArgumentList.Add("-p" + password);
            }

            recover.ArgumentList.Add(path);
            var extractResult = await RunAsync(recover, ct).ConfigureAwait(false);

            var targetDirectory = Path.GetDirectoryName(Path.GetFullPath(destination));
            if (!string.IsNullOrEmpty(targetDirectory))
            {
                Directory.CreateDirectory(targetDirectory);
            }

            var rebuild = new ProcessStartInfo(seven)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            rebuild.ArgumentList.Add("a");
            rebuild.ArgumentList.Add("-y");
            rebuild.ArgumentList.Add("-t" + (KindOf(path) == ArchiveKind.Rar ? "zip" : KindOf(path) switch
            {
                ArchiveKind.SevenZip => "7z",
                ArchiveKind.Zip => "zip",
                ArchiveKind.Tar => "tar",
                _ => "zip"
            }));
            if (!string.IsNullOrWhiteSpace(password))
            {
                rebuild.ArgumentList.Add("-p" + password);
            }

            rebuild.ArgumentList.Add(destination);
            rebuild.ArgumentList.Add(Path.Combine(temp, "*"));
            var rebuildResult = await RunAsync(rebuild, ct).ConfigureAwait(false);
            if (rebuildResult.ExitCode != 0)
            {
                throw new IOException(L10n.T("重建归档失败：{0}", rebuildResult.Output));
            }

            return (extractResult.Output + "\n" + rebuildResult.Output).Trim();
        }
        finally
        {
            try
            {
                Directory.Delete(temp, true);
            }
            catch (IOException)
            {
            }
        }
    }

    /// <summary>按扩展名归类，返回类别与目标路径（已处理同名冲突）。</summary>
    public static Task<(string Category, string Destination)> AutoCategorizeAsync(
        string path, string destinationRoot, CancellationToken ct = default)
    {
        EnsureFile(path);
        ct.ThrowIfCancellationRequested();
        var category = Categorize(path);
        var directory = Path.Combine(destinationRoot, category);
        Directory.CreateDirectory(directory);
        var fileName = Path.GetFileName(path);
        var target = Path.Combine(directory, fileName);
        for (var i = 1; File.Exists(target); i++)
        {
            var stem = Path.GetFileNameWithoutExtension(fileName);
            var extension = Path.GetExtension(fileName);
            target = Path.Combine(directory, $"{stem} ({i}){extension}");
        }

        try
        {
            File.Move(path, target);
        }
        catch (IOException) when (OperatingSystem.IsWindows())
        {
            // 跨卷移动：回退到复制 + 删除。
            File.Copy(path, target, overwrite: false);
            File.Delete(path);
        }

        return Task.FromResult((category, target));
    }

    public static string Categorize(string path)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is ".mp4" or ".mkv" or ".avi" or ".mov" or ".wmv" or ".flv" or ".webm" or ".m4v" or ".ts" or ".m2ts")
        {
            return L10n.T("视频");
        }

        if (extension is ".mp3" or ".flac" or ".wav" or ".aac" or ".ogg" or ".m4a" or ".wma" or ".opus")
        {
            return L10n.T("音频");
        }

        if (extension is ".jpg" or ".jpeg" or ".png" or ".gif" or ".bmp" or ".webp" or ".heic" or ".svg" or ".tif" or ".tiff")
        {
            return L10n.T("图片");
        }

        if (extension is ".pdf" or ".doc" or ".docx" or ".xls" or ".xlsx" or ".ppt" or ".pptx" or ".txt" or ".md" or ".rtf" or ".odt" or ".csv")
        {
            return L10n.T("文档");
        }

        if (extension is ".zip" or ".rar" or ".7z" or ".tar" or ".gz" or ".bz2" or ".xz" or ".tgz" or ".tbz2" or ".txz" or ".iso")
        {
            return L10n.T("压缩包");
        }

        return L10n.T("其它");
    }

    /// <summary>设置页配置的 7z 路径（由 DownloadManager 从 config.SevenZipPath 同步）。</summary>
    public static string? ConfiguredSevenZipPath { get; set; }

    /// <summary>自动解压的目标子目录名：去掉归档扩展名（.tar.gz / .tar.bz2 / .tar.xz 等复合后缀整体去掉）。</summary>
    public static string OutputDirectoryName(string archivePath)
    {
        var name = Path.GetFileName(archivePath);
        foreach (var suffix in new[]
                 {
                     ".tar.gz", ".tar.bz2", ".tar.xz", ".tar.zst", ".tgz", ".tbz2", ".tbz", ".txz"
                 })
        {
            if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return name[..^suffix.Length];
            }
        }

        foreach (var suffix in new[] { ".zip", ".7z", ".rar", ".tar" })
        {
            if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return name[..^suffix.Length];
            }
        }

        return Path.GetFileNameWithoutExtension(name);
    }

    /// <summary>查找 7z；找不到返回 null，由调用方给出明确错误。</summary>
    public static string? Resolve7z()
    {
        // 设置页显式配置的路径优先（必须真实存在，否则忽略并继续自动探测）。
        if (!string.IsNullOrWhiteSpace(ConfiguredSevenZipPath))
        {
            var configured = ConfiguredSevenZipPath.Trim().Trim('"');
            if (File.Exists(configured))
            {
                return configured;
            }
        }

        var envPath = Environment.GetEnvironmentVariable("SIPHON_7Z");
        if (!string.IsNullOrWhiteSpace(envPath) && File.Exists(envPath.Trim().Trim('"')))
        {
            return envPath.Trim().Trim('"');
        }

        var names = OperatingSystem.IsWindows()
            ? new[] { "7z.exe", "7za.exe", "7z" }
            : new[] { "7z", "7za" };
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var name in names)
            {
                var candidate = Path.Combine(directory.Trim(), name);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        if (OperatingSystem.IsWindows())
        {
            foreach (var programFiles in new[]
                     {
                         Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                         Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
                     })
            {
                var candidate = Path.Combine(programFiles, "7-Zip", "7z.exe");
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    // MARK: - zip

    private static IReadOnlyList<ArchiveEntryInfo> ListZip(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        return archive.Entries.Select(entry => new ArchiveEntryInfo(
            entry.FullName, entry.Length, entry.CompressedLength,
            entry.FullName.EndsWith('/'))).ToArray();
    }

    private static async Task ExtractZipAsync(
        string path, string destination, string? password, List<string> written, CancellationToken ct)
    {
        try
        {
            using var archive = ZipFile.OpenRead(path);
            var reason = ValidateEntryNames(archive.Entries.Select(entry => entry.FullName));
            if (reason is not null)
            {
                throw new ArchiveSecurityException(L10n.T("已拒绝解压：{0}", reason));
            }

            foreach (var entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();
                if (entry.FullName.EndsWith('/'))
                {
                    Directory.CreateDirectory(SafeDestination(destination, entry.FullName));
                    continue;
                }

                var target = SafeDestination(destination, entry.FullName);
                var parent = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(parent))
                {
                    Directory.CreateDirectory(parent);
                }

                await using var input = entry.Open();
                await using var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None);
                await input.CopyToAsync(output, ct).ConfigureAwait(false);
                written.Add(target);
            }
        }
        catch (InvalidDataException) when (!string.IsNullOrWhiteSpace(password))
        {
            // BCL 不支持解密，改用 7z 处理加密归档。
            written.Clear();
            await SevenExtractAsync(path, destination, password, "x", ct).ConfigureAwait(false);
            written.AddRange(EnumerateFiles(destination));
        }
    }

    // MARK: - tar

    private static IReadOnlyList<ArchiveEntryInfo> ListTar(string path, CancellationToken ct)
    {
        var entries = new List<ArchiveEntryInfo>();
        foreach (var tuple in OpenTar(path))
        {
            ct.ThrowIfCancellationRequested();
            using (tuple.Stream)
            using (var reader = new TarReader(tuple.Stream))
            {
                while (reader.GetNextEntry() is { } entry)
                {
                    entries.Add(new ArchiveEntryInfo(entry.Name, entry.DataStream?.Length ?? 0, 0,
                        entry.EntryType == TarEntryType.Directory || entry.Name.EndsWith('/')));
                }
            }
        }

        return entries;
    }

    private static async Task ExtractTarAsync(string path, string destination, List<string> written, CancellationToken ct)
    {
        var lower = path.ToLowerInvariant();
        if (lower.EndsWith(".tar.bz2", StringComparison.Ordinal) || lower.EndsWith(".tbz2", StringComparison.Ordinal) ||
            lower.EndsWith(".tbz", StringComparison.Ordinal) || lower.EndsWith(".tar.xz", StringComparison.Ordinal) ||
            lower.EndsWith(".txz", StringComparison.Ordinal))
        {
            // BCL 没有 bzip2/xz 解码器，交给系统 tar（工具缺失时明确报错）。
            var executable = ScpRsyncEngine.FindTool(OperatingSystem.IsWindows() ? "tar.exe" : "tar");
            var psi = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-xf");
            psi.ArgumentList.Add(path);
            psi.ArgumentList.Add("-C");
            psi.ArgumentList.Add(destination);
            var result = await RunAsync(psi, ct).ConfigureAwait(false);
            if (result.ExitCode != 0)
            {
                throw new IOException(L10n.T("tar 解压失败：{0}", result.Output));
            }

            written.AddRange(EnumerateFiles(destination));
            return;
        }

        // 第一遍（独立流）只读取条目名做安全校验：GZipStream 不可回退。
        var names = new List<string>();
        foreach (var tuple in OpenTar(path))
        {
            await using (tuple.Stream)
            using (var reader = new TarReader(tuple.Stream))
            {
                while (reader.GetNextEntry() is { } entry)
                {
                    names.Add(entry.Name);
                }
            }
        }

        var reason = ValidateEntryNames(names);
        if (reason is not null)
        {
            throw new ArchiveSecurityException(L10n.T("已拒绝解压：{0}", reason));
        }

        // 第二遍（重新打开流）执行落盘。
        foreach (var tuple in OpenTar(path))
        {
            await using (tuple.Stream)
            using (var reader = new TarReader(tuple.Stream))
            {
                while (reader.GetNextEntry() is { } entry)
                {
                    ct.ThrowIfCancellationRequested();
                    if (entry.EntryType == TarEntryType.Directory || entry.Name.EndsWith('/'))
                    {
                        Directory.CreateDirectory(SafeDestination(destination, entry.Name));
                        continue;
                    }

                    if (entry.EntryType != TarEntryType.RegularFile)
                    {
                        throw new ArchiveSecurityException(L10n.T("已拒绝解压：归档包含特殊条目 {0}", entry.Name));
                    }

                    var target = SafeDestination(destination, entry.Name);
                    var parent = Path.GetDirectoryName(target);
                    if (!string.IsNullOrEmpty(parent))
                    {
                        Directory.CreateDirectory(parent);
                    }

                    await using var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None);
                    if (entry.DataStream is not null)
                    {
                        await entry.DataStream.CopyToAsync(output, ct).ConfigureAwait(false);
                    }

                    written.Add(target);
                }
            }
        }
    }

    private static async IAsyncEnumerable<string> ReadTarNamesAsync(
        string path, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var tuple in OpenTar(path))
        {
            await using (tuple.Stream)
            using (var reader = new TarReader(tuple.Stream))
            {
                while (reader.GetNextEntry() is { } entry)
                {
                    ct.ThrowIfCancellationRequested();
                    yield return entry.Name;
                }
            }
        }
    }

    private static IEnumerable<(Stream Stream, bool OwnsStream)> OpenTar(string path)
    {
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var lower = path.ToLowerInvariant();
        if (lower.EndsWith(".tar.gz", StringComparison.Ordinal) || lower.EndsWith(".tgz", StringComparison.Ordinal))
        {
            yield return (new GZipStream(file, CompressionMode.Decompress), true);
        }
        else
        {
            yield return (file, true);
        }
    }

    // MARK: - 7z

    private static async Task<IReadOnlyList<string>> SevenListAsync(string path, string? password, CancellationToken ct)
    {
        var seven = Resolve7z()
            ?? throw new InvalidOperationException(L10n.T("列出 7z/rar 归档需要 7z（7z.exe / 7za / 7z），但本机未找到；请安装后加入 PATH。"));
        var psi = new ProcessStartInfo(seven)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("l");
        psi.ArgumentList.Add("-slt");
        psi.ArgumentList.Add("-y");
        if (!string.IsNullOrWhiteSpace(password))
        {
            psi.ArgumentList.Add("-p" + password);
        }

        psi.ArgumentList.Add(path);
        var result = await RunAsync(psi, ct).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            throw new IOException(L10n.T("读取归档目录失败：{0}", result.Output));
        }

        return result.Output.Split('\n');
    }

    private static IReadOnlyList<ArchiveEntryInfo> ParseSevenListings(IEnumerable<string> lines)
    {
        var entries = new List<ArchiveEntryInfo>();
        string? name = null;
        long size = 0;
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.StartsWith("Path = ", StringComparison.Ordinal))
            {
                if (name is not null)
                {
                    entries.Add(new ArchiveEntryInfo(name, size, 0, name.EndsWith('/')));
                }

                name = line["Path = ".Length..];
                size = 0;
            }
            else if (line.StartsWith("Size = ", StringComparison.Ordinal) &&
                     long.TryParse(line["Size = ".Length..].Trim(), out var parsed))
            {
                size = parsed;
            }
        }

        if (name is not null)
        {
            entries.Add(new ArchiveEntryInfo(name, size, 0, name.EndsWith('/')));
        }

        return entries;
    }

    private static async Task SevenExtractAsync(string path, string destination, string? password, string mode, CancellationToken ct)
    {
        var seven = Resolve7z()
            ?? throw new InvalidOperationException(L10n.T("解压 7z/rar 或加密归档需要 7z（7z.exe / 7za / 7z），但本机未找到；请安装后加入 PATH。"));
        var psi = new ProcessStartInfo(seven)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add(mode);
        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add("-o" + destination);
        if (!string.IsNullOrWhiteSpace(password))
        {
            psi.ArgumentList.Add("-p" + password);
        }

        psi.ArgumentList.Add(path);
        var result = await RunAsync(psi, ct).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            throw new IOException(L10n.T("7z 解压失败：{0}", result.Output));
        }
    }

    private static async Task<IReadOnlyList<string>> SevenTestAsync(string path, string? password, CancellationToken ct)
    {
        var seven = Resolve7z()
            ?? throw new InvalidOperationException(L10n.T("测试 7z/rar 或加密归档需要 7z（7z.exe / 7za / 7z），但本机未找到；请安装后加入 PATH。"));
        var psi = new ProcessStartInfo(seven)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("t");
        psi.ArgumentList.Add("-y");
        if (!string.IsNullOrWhiteSpace(password))
        {
            psi.ArgumentList.Add("-p" + password);
        }

        psi.ArgumentList.Add(path);
        var result = await RunAsync(psi, ct).ConfigureAwait(false);
        return result.ExitCode == 0
            ? Array.Empty<string>()
            : new[] { string.IsNullOrWhiteSpace(result.Output) ? L10n.T("7z t 退出码 {0}", result.ExitCode) : result.Output };
    }

    private static async Task<(int ExitCode, string Output)> RunAsync(ProcessStartInfo psi, CancellationToken ct)
    {
        using var process = new Process { StartInfo = psi };
        try
        {
            if (!process.Start())
            {
                throw new IOException(L10n.T("无法启动外部工具：{0}", psi.FileName));
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new IOException(L10n.T("无法启动外部工具 {0}：{1}", psi.FileName, ex.Message));
        }

        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }

            throw;
        }

        var output = (await stdout.ConfigureAwait(false) + "\n" + await stderr.ConfigureAwait(false)).Trim();
        return (process.ExitCode, output);
    }

    private static IReadOnlyList<string> EnumerateFiles(string root) =>
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).ToArray();

    private static void EnsureFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            throw new FileNotFoundException(L10n.T("归档文件不存在：{0}", path));
        }
    }
}

/// <summary>下载完成后自动解压的任务引擎包装。</summary>
public sealed class ArchiveEngine : IDownloadEngine
{
    private readonly IDownloadEngine _inner;
    private readonly string _extractRoot;

    public ArchiveEngine(IDownloadEngine inner, string? extractRoot = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _extractRoot = extractRoot ?? "";
    }

    public string Name => "archive+" + _inner.Name;

    public bool CanHandle(DownloadTask task) => _inner.CanHandle(task);

    public async Task RunAsync(DownloadTask task, IProgress<TransferProgress> progress, CancellationToken cancellationToken)
    {
        await _inner.RunAsync(task, progress, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(task.Destination) || !File.Exists(task.Destination))
        {
            return;
        }

        var kind = ArchiveManager.KindOf(task.Destination);
        if (kind == ArchiveKind.Unknown)
        {
            return;
        }

        var root = string.IsNullOrEmpty(_extractRoot)
            ? Path.GetDirectoryName(Path.GetFullPath(task.Destination)) ?? "."
            : _extractRoot;
        var name = Path.GetFileNameWithoutExtension(task.Destination);
        var destination = Path.Combine(root, name + "-extracted");
        await ArchiveManager.ExtractAsync(task.Destination, destination, null, cancellationToken).ConfigureAwait(false);
    }
}

// MARK: - IFeatureService 服务

public sealed class ArchiveListService : IFeatureService
{
    public string Name => "archive-list";
    public string Description => L10n.T("列出 zip/tar/7z/rar 归档内的条目");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var path = FeatureResult.String(args, "path");
        var password = args.TryGetPropertyValue("password", out var passwordNode) ? passwordNode?.GetValue<string>() : null;
        try
        {
            var entries = await ArchiveManager.ListAsync(path, password, cancellationToken).ConfigureAwait(false);
            var array = new JsonArray();
            foreach (var entry in entries)
            {
                array.Add(new JsonObject
                {
                    ["name"] = entry.Name,
                    ["size"] = entry.Size,
                    ["compressedSize"] = entry.CompressedSize,
                    ["isDirectory"] = entry.IsDirectory
                });
            }

            return FeatureResult.Ok(node => node["entries"] = array);
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }
}

public sealed class ArchiveExtractService : IFeatureService
{
    public string Name => "archive-extract";
    public string Description => L10n.T("解压归档（含 Zip Slip 防护）并返回落盘文件列表");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var path = FeatureResult.String(args, "path");
        var dest = FeatureResult.String(args, "dest");
        var password = args.TryGetPropertyValue("password", out var passwordNode) ? passwordNode?.GetValue<string>() : null;
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(dest))
        {
            return FeatureResult.Fail(L10n.T("path 与 dest 不能为空"));
        }

        try
        {
            var files = await ArchiveManager.ExtractAsync(path, dest, password, cancellationToken).ConfigureAwait(false);
            var array = new JsonArray();
            foreach (var file in files)
            {
                array.Add(file);
            }

            return FeatureResult.Ok(node => node["files"] = array);
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }
}

public sealed class ArchiveTestService : IFeatureService
{
    public string Name => "archive-test";
    public string Description => L10n.T("逐项校验归档完整性（zip CRC / 7z t）");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var path = FeatureResult.String(args, "path");
        var password = args.TryGetPropertyValue("password", out var passwordNode) ? passwordNode?.GetValue<string>() : null;
        try
        {
            var report = await ArchiveManager.TestAsync(path, password, cancellationToken).ConfigureAwait(false);
            var errors = new JsonArray();
            foreach (var error in report.Errors)
            {
                errors.Add(error);
            }

            return FeatureResult.Ok(node =>
            {
                node["ok"] = report.Ok;
                node["errors"] = errors;
            });
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }
}

public sealed class ArchiveRepairService : IFeatureService
{
    public string Name => "archive-repair";
    public string Description => L10n.T("用 7z 提取并重建损坏归档（无 7z 时明确失败）");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var path = FeatureResult.String(args, "path");
        var dest = FeatureResult.String(args, "dest");
        var password = args.TryGetPropertyValue("password", out var passwordNode) ? passwordNode?.GetValue<string>() : null;
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(dest))
        {
            return FeatureResult.Fail(L10n.T("path 与 dest 不能为空"));
        }

        try
        {
            var output = await ArchiveManager.RepairAsync(path, dest, password, cancellationToken).ConfigureAwait(false);
            return FeatureResult.Ok(node => node["output"] = output);
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }
}

public sealed class ArchiveClassifyService : IFeatureService
{
    public string Name => "archive-classify";
    public string Description => L10n.T("按扩展名把文件归类到视频/音频/图片/文档/压缩包/其它目录");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var path = FeatureResult.String(args, "path");
        var destRoot = FeatureResult.String(args, "destRoot");
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(destRoot))
        {
            return FeatureResult.Fail(L10n.T("path 与 destRoot 不能为空"));
        }

        try
        {
            var result = await ArchiveManager.AutoCategorizeAsync(path, destRoot, cancellationToken).ConfigureAwait(false);
            return FeatureResult.Ok(node =>
            {
                node["category"] = result.Category;
                node["destination"] = result.Destination;
            });
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }
}
