using Siphon.Core;

namespace Siphon.Core.Tests;

/// <summary>PacMiniRuntime 为 internal，经 Siphon.Core 的 InternalsVisibleTo 直测解释器本身。</summary>
public class PacMiniRuntimeTests
{
    private const string PlainHostScript = """
        function FindProxyForURL(url, host) {
            if (isPlainHostName(host)) {
                return "DIRECT";
            }
            return "PROXY 127.0.0.1:8080";
        }
        """;

    [Fact]
    public void LiteralReturn_Direct()
    {
        var script = "function FindProxyForURL(url, host) { return \"DIRECT\"; }";
        Assert.Equal("DIRECT", PacMiniRuntime.Run(script, "http://example.com/", "example.com"));
    }

    [Fact]
    public void IsPlainHostName_PlainHost_GoesDirect()
        => Assert.Equal("DIRECT", PacMiniRuntime.Run(PlainHostScript, "http://intranet/", "intranet"));

    [Fact]
    public void IsPlainHostName_DottedHost_GoesProxy()
        => Assert.Equal("PROXY 127.0.0.1:8080", PacMiniRuntime.Run(PlainHostScript, "http://example.com/", "example.com"));

    [Fact]
    public void DnsDomainIs_MatchesDomainSuffix()
    {
        var script = """
            function FindProxyForURL(url, host) {
                if (dnsDomainIs(host, "example.com")) {
                    return "PROXY 10.0.0.1:3128";
                }
                return "DIRECT";
            }
            """;
        Assert.Equal("PROXY 10.0.0.1:3128",
            PacMiniRuntime.Run(script, "http://www.example.com/", "www.example.com"));
        Assert.Equal("PROXY 10.0.0.1:3128",
            PacMiniRuntime.Run(script, "http://example.com/", "example.com"));
        Assert.Equal("DIRECT",
            PacMiniRuntime.Run(script, "http://other.org/", "other.org"));
    }

    [Fact]
    public void StringConcat_BuildsProxyInstruction()
    {
        var script = """
            function FindProxyForURL(url, host) {
                var port = 8080;
                return "PROXY 127.0.0.1:" + port;
            }
            """;
        Assert.Equal("PROXY 127.0.0.1:8080",
            PacMiniRuntime.Run(script, "http://example.com/", "example.com"));
    }

    [Fact]
    public void MissingFindProxyForURL_Throws()
        => Assert.Throws<InvalidOperationException>(
            () => PacMiniRuntime.Run("function helper() { return 1; }", "http://x/", "x"));

    [Fact]
    public void MissingReturn_Throws()
        => Assert.Throws<InvalidOperationException>(
            () => PacMiniRuntime.Run("function FindProxyForURL(url, host) { var x = 1; }", "http://x/", "x"));
}
