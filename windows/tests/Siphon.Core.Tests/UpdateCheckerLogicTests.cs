using Siphon.Core;

namespace Siphon.Core.Tests;

public class UpdateCheckerLogicTests
{
    [Fact]
    public void IsNewer_PatchBump_True()
        => Assert.True(UpdateChecker.IsNewer("0.6.4", "0.6.3"));

    [Fact]
    public void IsNewer_SameVersion_False()
        => Assert.False(UpdateChecker.IsNewer("0.6.3", "0.6.3"));

    [Fact]
    public void IsNewer_OlderCandidate_False()
        => Assert.False(UpdateChecker.IsNewer("0.6.3", "0.7.0"));

    [Fact]
    public void IsNewer_MissingSegment_TreatedAsZero()
        => Assert.False(UpdateChecker.IsNewer("0.6", "0.6.3"));

    [Fact]
    public void IsNewer_NumericNotLexicographic()
    {
        // "10" 按数字大于 "9"；若误用字典序会得到相反结论。
        Assert.True(UpdateChecker.IsNewer("0.10.0", "0.9.9"));
    }

    [Fact]
    public void IsNewer_NullCandidate_False()
    {
        // null 候选归一为空串 → 与任何当前版本比较都不新。
        Assert.False(UpdateChecker.IsNewer(null!, "0.6.3"));
    }

    [Fact]
    public void IsNewer_NullCurrent_AnyCandidateWins()
    {
        // 无当前版本（首次安装）语义：任何非空候选都视为更新。
        Assert.True(UpdateChecker.IsNewer("0.6.4", null!));
    }

    [Fact]
    public void IsValidSha256_AcceptsSixtyFourHexDigits()
    {
        Assert.True(UpdateChecker.IsValidSha256(new string('a', 64)));
        Assert.True(UpdateChecker.IsValidSha256(new string('F', 64)));
    }

    [Fact]
    public void IsValidSha256_RejectsBadInput()
    {
        Assert.False(UpdateChecker.IsValidSha256(null));
        Assert.False(UpdateChecker.IsValidSha256(""));
        Assert.False(UpdateChecker.IsValidSha256(new string('a', 63)));
        Assert.False(UpdateChecker.IsValidSha256(new string('g', 64)));
    }

    [Fact]
    public void ParseFeed_FlatObject_MapsAllFields()
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(
            """
            {
              "version": "0.6.4",
              "publishedAt": "2026-12-28T00:00:00Z",
              "notes": "release notes",
              "publicKey": "feed-key",
              "assets": [
                {
                  "name": "Siphon-0.6.4-x64.msi",
                  "url": "https://example.com/Siphon-0.6.4-x64.msi",
                  "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                  "size": "123456",
                  "signature": "sig-value",
                  "publicKey": "asset-key"
                }
              ]
            }
            """)!.AsObject();

        var feed = UpdateChecker.ParseFeed(node);
        Assert.Equal("0.6.4", feed.Version);
        Assert.Equal("release notes", feed.Notes);
        Assert.Equal("feed-key", feed.PublicKey);
        Assert.Equal(1, feed.Assets.Count);
        var asset = feed.Assets[0];
        Assert.Equal("Siphon-0.6.4-x64.msi", asset.Name);
        Assert.Equal("https://example.com/Siphon-0.6.4-x64.msi", asset.Url);
        Assert.Equal(123456L, asset.Size);
        Assert.Equal("sig-value", asset.Signature);
        Assert.Equal("asset-key", asset.PublicKey);
    }

    [Fact]
    public void ParseFeed_WrappedUpdateObject_IsUnwrapped()
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(
            """
            {"update": {"version": "1.0.0", "assets": [{"url": "https://h/a.zip"}]}}
            """)!.AsObject();
        var feed = UpdateChecker.ParseFeed(node);
        Assert.Equal("1.0.0", feed.Version);
        Assert.Equal("https://h/a.zip", feed.Assets[0].Url);
    }

    [Fact]
    public void ParseFeed_MissingVersion_Throws()
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(
            """{"assets": [{"url": "https://h/a.zip"}]}""")!.AsObject();
        Assert.Throws<InvalidOperationException>(() => UpdateChecker.ParseFeed(node));
    }

    [Fact]
    public void ParseFeed_MissingAssets_Throws()
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(
            """{"version": "1.0.0"}""")!.AsObject();
        Assert.Throws<InvalidOperationException>(() => UpdateChecker.ParseFeed(node));
    }
}
