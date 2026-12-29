using System.IO.Compression;
using System.Text;

namespace Siphon.Core.Tests;

/// <summary>
/// Ghost-Downloader-3 对标批次（G3/G2/G4/G6/G5）的纯逻辑测试：
/// 竞速变换、站点指纹表、ZIP 中央目录解析与本地提取。
/// </summary>
public static class GhostBatchTests
{
    [Fact]
    public static void GitHubAccelerator_MatchesKnownHosts()
    {
        Assert.True(GitHubAccelerator.IsAcceleratable(
            "https://github.com/owner/repo/releases/download/v1/a.zip"));
        Assert.True(GitHubAccelerator.IsAcceleratable("https://raw.githubusercontent.com/o/r/main/x.txt"));
        Assert.True(GitHubAccelerator.IsAcceleratable(
            "https://huggingface.co/model/resolve/main/weights.bin"));
        Assert.False(GitHubAccelerator.IsAcceleratable("https://example.com/file.zip"));
        Assert.False(GitHubAccelerator.IsAcceleratable("not a url"));
    }

    [Fact]
    public static void GitHubAccelerator_TransformPrefixAndHfDomain()
    {
        var mirrored = GitHubAccelerator.Transform(
            "https://github.com/o/r/releases/download/v1/a.zip", "https://ghproxy.net/");
        Assert.True(mirrored.StartsWith("https://ghproxy.net/https://github.com/", StringComparison.Ordinal));

        var hf = GitHubAccelerator.Transform(
            "https://huggingface.co/m/resolve/main/w.bin", "https://ghproxy.net/");
        Assert.True(hf.StartsWith("https://hf-mirror.com/https://huggingface.co/", StringComparison.Ordinal));
    }

    [Fact]
    public static void GitHubAccelerator_MirrorsNormalizeAndCustomFirst()
    {
        var custom = GitHubAccelerator.Mirrors(new List<string> { "https://my.mirror.io", "", "  " });
        Assert.Equal(1, custom.Count);
        Assert.Equal("https://my.mirror.io/", custom[0]);

        // hf-mirror 特例：归一化为整域替换形态
        var withHf = GitHubAccelerator.Mirrors(new List<string> { "https://hf-mirror.com/" });
        Assert.Equal("https://hf-mirror.com/", withHf[0]);

        // 空 = 内置默认
        var defaults = GitHubAccelerator.Mirrors(new List<string>());
        Assert.True(defaults.Count >= 4);
        Assert.True(defaults.All(m => m.EndsWith("/", StringComparison.Ordinal)));
    }

    [Fact]
    public static void SiteFingerprintPolicy_LookupMatchesSubdomainSuffix()
    {
        var config = new SiphonConfig
        {
            SiteFingerprints = new List<string>
            {
                "example.com=chrome-136",
                "blocked.net",
                "extra.org=",
            }
        };
        SiteFingerprintPolicy.Apply(config);

        Assert.Equal("chrome-136", SiteFingerprintPolicy.Lookup("https://example.com/a.zip"));
        Assert.Equal("chrome-136", SiteFingerprintPolicy.Lookup("https://cdn.example.com/b.bin"));
        Assert.False(SiteFingerprintPolicy.Lookup("https://example.com.evil.io/a.zip") is not null);
        Assert.False(SiteFingerprintPolicy.Lookup("https://unrelated.io/a.zip") is not null);
        // 空目标 = 命中但用桥接默认目标（空串语义）
        Assert.Equal("", SiteFingerprintPolicy.Lookup("https://extra.org/c.zip"));
        Assert.Equal("", SiteFingerprintPolicy.Lookup("https://blocked.net/d.zip"));
    }

    [Fact]
    public static void ZipBrowse_ParseCentralDirectoryFromRealZip()
    {
        var (zipBytes, contents) = BuildTestZip();
        var tail = zipBytes[^2000..];

        var eocd = ZipBrowseSupport.FindEocd(tail);
        Assert.True(eocd is not null);
        var (cdOffset, cdSize) = eocd!.Value;
        Assert.True(cdOffset > 0 && cdSize > 0 && cdOffset + cdSize <= zipBytes.Length);

        var directory = zipBytes[(int)cdOffset..(int)(cdOffset + cdSize)];
        var entries = ZipBrowseSupport.ParseCentralDirectory(directory, cdOffset);
        Assert.Equal(2, entries.Count);
        Assert.Equal("a.txt", entries[0].Name);
        Assert.Equal("b.bin", entries[1].Name);
        Assert.Equal((ushort)8, entries[0].Method); // ZipArchive 默认 Deflate
    }

    [Fact]
    public static void ZipBrowse_ExtractDownloadedEntryFromPartialFile()
    {
        var (zipBytes, contents) = BuildTestZip();
        var tail = zipBytes[^2000..];
        var eocd = ZipBrowseSupport.FindEocd(tail) ?? throw new InvalidOperationException("no eocd");
        var entries = ZipBrowseSupport.ParseCentralDirectory(
            zipBytes[(int)eocd.Offset..(int)(eocd.Offset + eocd.Size)], eocd.Offset);

        // 模拟顺序下载到 b.bin 本地头之前：part 只包含 a.txt 完整数据。
        var cutoff = entries[1].LocalHeaderOffset;
        var partPath = Path.Combine(Path.GetTempPath(), $"siphon-zip-test-{Guid.NewGuid():N}.part");
        File.WriteAllBytes(partPath, zipBytes[..(int)cutoff]);

        try
        {
            // a.txt 已完整落盘，可提取且内容一致。
            var outA = Path.Combine(Path.GetTempPath(), $"siphon-zip-a-{Guid.NewGuid():N}.txt");
            ZipBrowseSupport.ExtractAsync(partPath, entries[0], outA, CancellationToken.None).GetAwaiter().GetResult();
            Assert.Equal(contents["a.txt"], File.ReadAllText(outA));
            File.Delete(outA);

            // b.bin 数据没到，提取应明确报「未下载」而不是产出坏文件。
            var outB = Path.Combine(Path.GetTempPath(), $"siphon-zip-b-{Guid.NewGuid():N}.bin");
            var blocked = false;
            try
            {
                ZipBrowseSupport.ExtractAsync(partPath, entries[1], outB, CancellationToken.None)
                    .GetAwaiter().GetResult();
            }
            catch (InvalidOperationException)
            {
                blocked = true;
            }

            Assert.True(blocked);
            Assert.False(File.Exists(outB));
        }
        finally
        {
            File.Delete(partPath);
        }
    }

    [Fact]
    public static void ZipBrowse_DownloadedFlagTracksPartSize()
    {
        var entry = new ZipEntryInfo("x.bin", 500, 500, 0, 1000);
        Assert.False(entry.Downloaded(1029)); // 只盖过 local header
        Assert.False(entry.Downloaded(1032)); // 盖过 header 但名字之外余量不足
        Assert.True(entry.Downloaded(1500));
    }

    private static (byte[] Bytes, Dictionary<string, string> Contents) BuildTestZip()
    {
        var path = Path.Combine(Path.GetTempPath(), $"siphon-zip-src-{Guid.NewGuid():N}.zip");
        var contents = new Dictionary<string, string>
        {
            ["a.txt"] = "hello alpha 内容" + new string('x', 200),
            ["b.bin"] = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(2048)),
        };
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            foreach (var (name, text) in contents)
            {
                var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
                using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                writer.Write(text);
            }
        }

        var bytes = File.ReadAllBytes(path);
        File.Delete(path);
        return (bytes, contents);
    }
}
