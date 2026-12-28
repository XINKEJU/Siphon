using System.Diagnostics;
using Siphon.Core;

namespace Siphon.Core.Tests;

/// <summary>D11 密码列表：候选构造 + 加密 zip 直通 7z（BCL 假通过/垃圾字节回归防护）。</summary>
public class ArchivePasswordListTests
{
    private static void WithConfig(string mainPassword, IEnumerable<string> list)
    {
        var config = SiphonConfig.Load();
        config.ArchivePassword = mainPassword;
        config.ArchivePasswords = list.ToList();
        config.Save();
    }

    private static string? CreateEncryptedZip(string dir, string password)
    {
        var seven = ArchiveManager.Resolve7z();
        if (seven is null)
        {
            return null;
        }

        var file = Path.Combine(dir, "secret.txt");
        File.WriteAllText(file, "siphon-d11-secret");
        var zip = Path.Combine(dir, "enc.zip");
        var psi = new ProcessStartInfo(seven)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "a", "-tzip", "-p" + password, zip, file }
        };
        using var process = Process.Start(psi);
        process?.WaitForExit(30000);
        return process is { ExitCode: 0 } && File.Exists(zip) ? zip : null;
    }

    private static string? CreateHeaderEncryptedSevenZip(string dir, string password)
    {
        var seven = ArchiveManager.Resolve7z();
        if (seven is null)
        {
            return null;
        }

        var file = Path.Combine(dir, "plain.txt");
        File.WriteAllText(file, "siphon-d11-7z");
        var archive = Path.Combine(dir, "enc.7z");
        var psi = new ProcessStartInfo(seven)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "a", "-mhe=on", "-p" + password, archive, file }
        };
        using var process = Process.Start(psi);
        process?.WaitForExit(30000);
        return process is { ExitCode: 0 } && File.Exists(archive) ? archive : null;
    }

    [Fact]
    public void GetCandidatePasswords_TrimsDedupesAndKeepsOrder()
    {
        WithConfig("main-pass", new[] { "alpha", "alpha", "  ", "", " beta ", "main-pass" });
        var candidates = ArchiveManager.GetCandidatePasswords("explicit");

        Assert.Equal<string>(new[] { "explicit", "main-pass", "alpha", "beta" }, candidates);
    }

    [Fact]
    public void GetCandidatePasswords_EmptyConfigReturnsOnlyExplicit()
    {
        WithConfig("", Array.Empty<string>());
        var candidates = ArchiveManager.GetCandidatePasswords(null);
        Assert.Empty(candidates);
    }

    [Fact]
    public async Task ExtractAsync_EncryptedZip_AutoTriesPasswordList()
    {
        var dir = Path.Combine(Path.GetTempPath(), "siphon-d11-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var zip = CreateEncryptedZip(dir, "TOPSECRET");
            if (zip is null)
            {
                return; // 本机无 7z，环境性跳过
            }

            Assert.True(ArchiveManager.ZipHasEncryptedEntries(zip));
            WithConfig("", new[] { "wrong-one", "TOPSECRET", "wrong-two" });

            var output = Path.Combine(dir, "out");
            var written = await ArchiveManager.ExtractAsync(zip, output, null);
            Assert.Single(written);
            Assert.Equal("siphon-d11-secret", File.ReadAllText(written[0]));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* 临时目录清理失败可忽略 */ }
        }
    }

    [Fact]
    public async Task ExtractAsync_EncryptedZip_NoPasswordThrowsClearError()
    {
        var dir = Path.Combine(Path.GetTempPath(), "siphon-d11-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var zip = CreateEncryptedZip(dir, "TOPSECRET");
            if (zip is null)
            {
                return;
            }

            WithConfig("", Array.Empty<string>());
            var output = Path.Combine(dir, "out");
            var ex = await Assert.ThrowsAsync<IOException>(
                () => ArchiveManager.ExtractAsync(zip, output, null));
            Assert.Contains("密码", ex.Message);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* 临时目录清理失败可忽略 */ }
        }
    }

    [Fact]
    public async Task ExtractAsync_EncryptedZip_WrongListFailsWithOriginalError()
    {
        var dir = Path.Combine(Path.GetTempPath(), "siphon-d11-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var zip = CreateEncryptedZip(dir, "TOPSECRET");
            if (zip is null)
            {
                return;
            }

            WithConfig("", new[] { "bad1", "bad2" });
            var output = Path.Combine(dir, "out");
            await Assert.ThrowsAsync<IOException>(
                () => ArchiveManager.ExtractAsync(zip, output, null));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* 临时目录清理失败可忽略 */ }
        }
    }

    [Fact]
    public async Task ExtractAsync_HeaderEncryptedSevenZip_AutoTriesPasswordList()
    {
        var dir = Path.Combine(Path.GetTempPath(), "siphon-d11-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var archive = CreateHeaderEncryptedSevenZip(dir, "SEVEN-PW");
            if (archive is null)
            {
                return;
            }

            WithConfig("main", new[] { "SEVEN-PW" });

            var output = Path.Combine(dir, "out");
            var written = await ArchiveManager.ExtractAsync(archive, output, null);
            Assert.Single(written);
            Assert.Equal("siphon-d11-7z", File.ReadAllText(written[0]));

            var entries = await ArchiveManager.ListAsync(archive, null);
            Assert.True(entries.Any(e => e.Name == "plain.txt"), "密码列表重试后应能列出条目");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* 临时目录清理失败可忽略 */ }
        }
    }

    [Fact]
    public async Task TestAsync_EncryptedZip_ReportFollowsPasswordList()
    {
        var dir = Path.Combine(Path.GetTempPath(), "siphon-d11-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var zip = CreateEncryptedZip(dir, "TOPSECRET");
            if (zip is null)
            {
                return;
            }

            // 无密码：不能假通过（BCL 读加密条目产出垃圾字节且不报错）。
            WithConfig("", Array.Empty<string>());
            var noPassword = await ArchiveManager.TestAsync(zip, null);
            Assert.False(noPassword.Ok);

            // 密码列表命中：通过。
            WithConfig("", new[] { "bad", "TOPSECRET" });
            var withPassword = await ArchiveManager.TestAsync(zip, null);
            Assert.True(withPassword.Ok);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* 临时目录清理失败可忽略 */ }
        }
    }

    [Fact]
    public void ZipHasEncryptedEntries_PlainZipReturnsFalse()
    {
        var dir = Path.Combine(Path.GetTempPath(), "siphon-d11-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var zip = Path.Combine(dir, "plain.zip");
            using (var archive = System.IO.Compression.ZipFile.Open(zip, System.IO.Compression.ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("hello.txt");
                using var writer = new StreamWriter(entry.Open());
                writer.Write("hello");
            }

            Assert.False(ArchiveManager.ZipHasEncryptedEntries(zip));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* 临时目录清理失败可忽略 */ }
        }
    }
}
