using Siphon.Core;

namespace Siphon.Core.Tests;

public class IpfsResolverTests
{
    [Fact]
    public void Ipfs_DefaultGateway_ProducesIpfsIoUrl()
    {
        var url = IpfsResolver.Resolve("ipfs://bafybeiabc/path/file.txt");
        Assert.Equal("https://ipfs.io/ipfs/bafybeiabc/path/file.txt", url);
    }

    [Fact]
    public void Ipns_DefaultGateway_ProducesIpnsIoUrl()
    {
        var url = IpfsResolver.Resolve("ipns://example.com/data/");
        Assert.StartsWith("https://ipfs.io/ipns/", url);
        Assert.Contains("example.com/data", url);
    }

    [Fact]
    public void CustomGateway_IsUsed_AndMissingKindIsAppended()
    {
        var url = IpfsResolver.Resolve("ipfs://QmHash", "http://127.0.0.1:8080");
        Assert.Equal("http://127.0.0.1:8080/ipfs/QmHash", url);
    }

    [Fact]
    public void CustomGatewayAlreadyWithKind_NotDuplicated()
    {
        var url = IpfsResolver.Resolve("ipfs://QmHash", "https://gw.example/ipfs/");
        Assert.Equal("https://gw.example/ipfs/QmHash", url);
    }

    [Fact]
    public void NonIpfsInput_FailsToResolve()
    {
        foreach (var input in new[] { "", "ipfs://", "ipns://", "https://example.com/file.zip" })
        {
            Assert.False(IpfsResolver.TryResolve(input, null, out _));
        }
    }
}

public class TextPlaylistDetectionTests
{
    [Fact]
    public void RecognizedExtensions_AreDetected()
    {
        foreach (var input in new[]
        {
            "http://example.com/list.m3u",
            "https://example.com/stream.m3u8",
            "http://example.com/stations.pls",
            "https://example.com/feed.xspf",
            "C:\\music\\local.m3u",
            "file:///C:/music/local.m3u",
        })
        {
            Assert.True(PlaylistSupport.LooksLikeTextPlaylist(input), input);
        }
    }

    [Fact]
    public void NonPlaylistInput_IsRejected()
    {
        foreach (var input in new[]
        {
            "",
            "http://example.com/video.mp4",
            "https://youtube.com/watch?v=abc",
            "magnet:?xt=urn:btih:abc",
        })
        {
            Assert.False(PlaylistSupport.LooksLikeTextPlaylist(input), input);
        }
    }
}

public class DebridNormalizeTests
{
    [Fact]
    public void ProviderAliases_AreNormalized()
    {
        Assert.Equal("real-debrid", DebridService.Normalize("rd"));
        Assert.Equal("alldebrid", DebridService.Normalize("AD"));
        Assert.Equal("torbox", DebridService.Normalize("tb"));
        Assert.Equal("debrid-link", DebridService.Normalize("DL"));
        Assert.Equal("mega-debrid", DebridService.Normalize("mega-debrid"));
        Assert.Equal("mega-debrid", DebridService.Normalize("MegaDebrid"));
        Assert.Equal("mega-debrid", DebridService.Normalize("md"));
        Assert.Null(DebridService.Normalize("unknown-provider"));
        Assert.Null(DebridService.Normalize(""));
    }
}
