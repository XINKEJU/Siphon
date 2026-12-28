using Siphon.Core;

namespace Siphon.Core.Tests;

public class Ed2kUriTests
{
    private const string ValidLink =
        "ed2k://|file|test.iso|1048576|31D6CFE0D16AE931B73C59D7E0C089C0|/";

    [Fact]
    public void TryParse_ValidLink_ParsesAllFields()
    {
        Assert.True(Ed2kUri.TryParse(ValidLink, out var link));
        Assert.Equal("test.iso", link.Name);
        Assert.Equal(1048576L, link.Size);
        Assert.Equal("31D6CFE0D16AE931B73C59D7E0C089C0", link.Hash);
    }

    [Fact]
    public void TryParse_LowercaseHash_NormalizedToUppercase()
    {
        var lower = ValidLink.Replace("31D6CFE0D16AE931B73C59D7E0C089C0", "31d6cfe0d16ae931b73c59d7e0c089c0");
        Assert.True(Ed2kUri.TryParse(lower, out var link));
        Assert.Equal("31D6CFE0D16AE931B73C59D7E0C089C0", link.Hash);
    }

    [Fact]
    public void TryParse_InvalidLinks_Rejected()
    {
        string[] invalid =
        [
            "ed2k://|file|no-size-hash|/",
            "ed2k://|file||1048576|31D6CFE0D16AE931B73C59D7E0C089C0|/",
            "ed2k://|file|bad-size|abc|31D6CFE0D16AE931B73C59D7E0C089C0|/",
            "http://example.com/file.iso",
            "ed2k://|file|"
        ];
        foreach (var uri in invalid)
        {
            Assert.False(Ed2kUri.TryParse(uri, out _), $"应拒绝：{uri}");
        }
    }

    [Fact]
    public void Build_Roundtrip_PreservesFields()
    {
        Assert.True(Ed2kUri.TryParse(ValidLink, out var parsed));
        var rebuilt = Ed2kUri.Build(parsed);
        Assert.True(Ed2kUri.TryParse(rebuilt, out var reparsed));
        Assert.Equal(parsed.Name, reparsed.Name);
        Assert.Equal(parsed.Size, reparsed.Size);
        Assert.Equal(parsed.Hash, reparsed.Hash);
    }
}

public class Ed2kChunkHasherTests
{
    [Fact]
    public void Combine_SingleChunk_IsPassthrough()
    {
        var data = new byte[] { 1, 2, 3, 4, 5 };
        var expected = Md4.Compute(data);
        var combined = Ed2kChunkHasher.Combine(new[] { Convert.ToHexString(expected) });
        Assert.EqualBytes(expected, combined);
    }

    [Fact]
    public void Combine_MultipleChunks_IsMd4OfConcatenatedChunkHashes()
    {
        var first = Md4.Compute(new byte[] { 0xAA });
        var second = Md4.Compute(new byte[] { 0xBB });
        var concatenated = first.Concat(second).ToArray();
        var combined = Ed2kChunkHasher.Combine(
            new[] { Convert.ToHexString(first), Convert.ToHexString(second) });
        Assert.EqualBytes(Md4.Compute(concatenated), combined);
    }
}

public class Ed2kProtocolEncodingTests
{
    [Fact]
    public void Encode_FrameIsMarkerPlusLengthPlusOpcodePlusPayload()
    {
        var frame = Ed2kProtocol.Encode(0xE3, 0x14, new byte[] { 0x01, 0x02 });
        Assert.Equal(8, frame.Length);
        Assert.Equal(0xE3, frame[0]);
        // 长度字段（4 字节 LE）= opcode(1) + payload(2) = 3。
        Assert.Equal(3u, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(
            frame.AsSpan(1, 4)));
        Assert.Equal(0x14, frame[5]);
        Assert.Equal(0x01, frame[6]);
        Assert.Equal(0x02, frame[7]);
    }

    [Fact]
    public void Encode_EmptyPayload_ProducesMarkerLengthOpcode()
    {
        var frame = Ed2kProtocol.Encode(0xE3, 0x9A);
        Assert.Equal(6, frame.Length);
        Assert.Equal(0xE3, frame[0]);
        Assert.Equal(1u, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(
            frame.AsSpan(1, 4)));
        Assert.Equal(0x9A, frame[5]);
    }
}
