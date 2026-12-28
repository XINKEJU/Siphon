using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Numerics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
namespace Siphon.Core;


/// <summary>RFC 1320 MD4。eD2K 文件哈希以 MD4 为基础，BCL 没有 MD4，必须自带实现。</summary>
public static class Md4
{
    private static readonly int[] Round2Index = { 0, 4, 8, 12, 1, 5, 9, 13, 2, 6, 10, 14, 3, 7, 11, 15 };
    private static readonly int[] Round3Index = { 0, 8, 4, 12, 2, 10, 6, 14, 1, 9, 5, 13, 3, 11, 7, 15 };
    private static readonly int[] Shift1 = { 3, 7, 11, 19 };
    private static readonly int[] Shift2 = { 3, 5, 9, 13 };
    private static readonly int[] Shift3 = { 3, 9, 11, 15 };

    /// <summary>计算 16 字节 MD4 摘要。</summary>
    public static byte[] Compute(ReadOnlySpan<byte> data)
    {
        // 0x80 + 最多 8 字节长度，按 64 字节分块对齐。
        var paddedLength = checked(((data.Length + 8) / 64 + 1) * 64);
        var message = new byte[paddedLength];
        data.CopyTo(message);
        message[data.Length] = 0x80;
        BinaryPrimitives.WriteUInt64LittleEndian(
            message.AsSpan(paddedLength - 8, 8), (ulong)data.Length * 8UL);

        uint h0 = 0x67452301, h1 = 0xEFCDAB89, h2 = 0x98BADCFE, h3 = 0x10325476;

        Span<uint> x = stackalloc uint[16];
        for (var block = 0; block < paddedLength; block += 64)
        {
            for (var i = 0; i < 16; i++)
            {
                x[i] = BinaryPrimitives.ReadUInt32LittleEndian(message.AsSpan(block + i * 4, 4));
            }

            uint a = h0, b = h1, c = h2, d = h3;

            // F(X,Y,Z) = (X & Y) | (~X & Z)
            for (var k = 0; k < 16; k++)
            {
                var f = (b & c) | (~b & d);
                a = RotateLeft(unchecked(a + f + x[k]), Shift1[k % 4]);
                (a, b, c, d) = (d, a, b, c);
            }

            // G(X,Y,Z) = (X&Y)|(X&Z)|(Y&Z), + 0x5A827999
            for (var k = 0; k < 16; k++)
            {
                var g = (b & c) | (b & d) | (c & d);
                a = RotateLeft(unchecked(a + g + x[Round2Index[k]] + 0x5A827999u), Shift2[k % 4]);
                (a, b, c, d) = (d, a, b, c);
            }

            // H(X,Y,Z) = X ^ Y ^ Z, + 0x6ED9EBA1
            for (var k = 0; k < 16; k++)
            {
                var h = b ^ c ^ d;
                a = RotateLeft(unchecked(a + h + x[Round3Index[k]] + 0x6ED9EBA1u), Shift3[k % 4]);
                (a, b, c, d) = (d, a, b, c);
            }

            h0 = unchecked(h0 + a);
            h1 = unchecked(h1 + b);
            h2 = unchecked(h2 + c);
            h3 = unchecked(h3 + d);
        }

        var result = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(0, 4), h0);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4, 4), h1);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(8, 4), h2);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(12, 4), h3);
        return result;
    }

    /// <summary>RFC 1320 标准向量自校验（"" 与 "abc"）。</summary>
    public static bool SelfTest()
    {
        var empty = Convert.ToHexString(Compute(ReadOnlySpan<byte>.Empty)).ToLowerInvariant();
        var abc = Convert.ToHexString(Compute("abc"u8)).ToLowerInvariant();
        return empty == "31d6cfe0d16ae931b73c59d7e0c089c0"
            && abc == "a448017aaf21d8525fc10ae87aa6729d";
    }

    public static string Hex(ReadOnlySpan<byte> data) => Convert.ToHexString(Md4.Compute(data)).ToLowerInvariant();

    private static uint RotateLeft(uint value, int count) => (value << count) | (value >> (32 - count));
}

/// <summary>ed2k:// 文件链接。</summary>


public sealed class Ed2kMd4SelfTestService : IFeatureService
{
    public string Name => "ed2k-md4-selftest";
    public string Description => L10n.T("运行 RFC 1320 MD4 标准向量自校验");

    public Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken) =>
        Task.FromResult(FeatureResult.Ok(result => result["pass"] = Md4.SelfTest()));
}

