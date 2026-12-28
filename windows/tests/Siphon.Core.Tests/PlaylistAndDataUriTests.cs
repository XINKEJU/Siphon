using System.Text;
using Siphon.Core;

namespace Siphon.Core.Tests;

public class PlaylistImporterTests
{
    [Fact]
    public void M3u_ParsesEntriesAndMetadata()
    {
        var m3u = """
            #EXTM3U
            #EXTINF:123,Sample Artist - First Track
            http://example.com/first.mp3
            #EXTINF:45,Second Track
            http://example.com/second.mp3
            http://example.com/plain.flac
            """;
        var entries = PlaylistImporter.Parse(m3u, "list.m3u");
        Assert.Equal(3, entries.Count);
        Assert.Equal("http://example.com/first.mp3", entries[0].Url);
        Assert.Equal(123d, entries[0].Duration);
        Assert.Equal("http://example.com/second.mp3", entries[1].Url);
        Assert.Equal(45d, entries[1].Duration);
        Assert.Equal("http://example.com/plain.flac", entries[2].Url);
    }

    [Fact]
    public void Pls_ParsesNumberedEntries()
    {
        var pls = """
            [playlist]
            File1=http://example.com/a.mp3
            Title1=Track A
            Length1=100
            File2=http://example.com/b.mp3
            NumberOfEntries=2
            Version=2
            """;
        var entries = PlaylistImporter.Parse(pls, "list.pls");
        Assert.Equal(2, entries.Count);
        Assert.Equal("http://example.com/a.mp3", entries[0].Url);
        Assert.Equal(100d, entries[0].Duration);
        Assert.Equal("http://example.com/b.mp3", entries[1].Url);
    }

    [Fact]
    public void Xspf_ParsesTrackElements()
    {
        const string xspf = """
            <?xml version="1.0" encoding="UTF-8"?>
            <playlist version="1" xmlns="http://xspf.org/ns/0/">
              <trackList>
                <track>
                  <location>http://example.com/one.mp3</location>
                  <title>One</title>
                  <duration>60000</duration>
                </track>
                <track>
                  <location>http://example.com/two.mp3</location>
                </track>
              </trackList>
            </playlist>
            """;
        var entries = PlaylistImporter.Parse(xspf, "list.xspf");
        Assert.Equal(2, entries.Count);
        Assert.Equal("http://example.com/one.mp3", entries[0].Url);
        Assert.Equal("http://example.com/two.mp3", entries[1].Url);
    }

    [Fact]
    public void Json_ParsesUrlFields()
    {
        const string json = """
            [
              {"url": "http://example.com/j1.mp3", "title": "J1", "duration": 30},
              {"url": "http://example.com/j2.mp3"}
            ]
            """;
        var entries = PlaylistImporter.Parse(json, "list.json");
        Assert.Equal(2, entries.Count);
        Assert.Equal("http://example.com/j1.mp3", entries[0].Url);
        // JSON 形式只提取 url；duration 不解析（设计如此，null）。
        Assert.Null(entries[0].Duration);
        Assert.Equal("http://example.com/j2.mp3", entries[1].Url);
    }

    [Fact]
    public void EmptyContent_ReturnsEmpty()
        => Assert.Equal(0, PlaylistImporter.Parse("", "empty.m3u").Count);
}

public class DataUriCodecTests
{
    [Fact]
    public void TryDecode_PercentEncodedText()
    {
        Assert.True(DataUriCodec.TryDecode("data:text/plain,hello%20world", out var payload, out var error));
        Assert.Equal("", error);
        Assert.Equal("text/plain", payload.MimeType);
        Assert.Equal("hello world", Encoding.UTF8.GetString(payload.Bytes));
    }

    [Fact]
    public void TryDecode_Base64Form()
    {
        var bytes = new byte[] { 0x89, 0x50, 0x4E, 0x47 };
        Assert.True(DataUriCodec.TryDecode(
            "data:image/png;base64," + Convert.ToBase64String(bytes),
            out var payload, out _));
        Assert.Equal("image/png", payload.MimeType);
        Assert.EqualBytes(bytes, payload.Bytes);
    }

    [Fact]
    public void TryDecode_NonDataUri_Rejected()
    {
        Assert.False(DataUriCodec.TryDecode("http://example.com/x", out _, out var error));
        Assert.Contains("data:", error);
    }

    [Fact]
    public void EncodeDecode_Roundtrip()
    {
        var bytes = Enumerable.Range(0, 64).Select(i => (byte)i).ToArray();
        var encoded = DataUriCodec.Encode(bytes, "application/octet-stream");
        Assert.True(DataUriCodec.TryDecode(encoded, out var payload, out _));
        Assert.EqualBytes(bytes, payload.Bytes);
    }
}
