using System.Text;
using Siphon.Core;

namespace Siphon.Core.Tests;

public class Md4Tests
{
    private static string Hex(string input) =>
        Convert.ToHexString(Md4.Compute(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();

    [Fact]
    public void Rfc1320_EmptyString()
        => Assert.Equal("31d6cfe0d16ae931b73c59d7e0c089c0", Hex(""));

    [Fact]
    public void Rfc1320_SingleA()
        => Assert.Equal("bde52cb31de33e46245e05fbdbd6fb24", Hex("a"));

    [Fact]
    public void Rfc1320_Abc()
        => Assert.Equal("a448017aaf21d8525fc10ae87aa6729d", Hex("abc"));

    [Fact]
    public void Rfc1320_MessageDigest()
        => Assert.Equal("d9130a8164549fe818874806e1c7014b", Hex("message digest"));

    [Fact]
    public void Rfc1320_Alphabet()
        => Assert.Equal("d79e1c308aa5bbcdeea8ed63df412da9", Hex("abcdefghijklmnopqrstuvwxyz"));

    [Fact]
    public void Rfc1320_FullAlphabetWithDigits()
        => Assert.Equal("043f8582f241db351ce627e153e7f0e4",
            Hex("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789"));

    [Fact]
    public void Rfc1320_EightyBytes_MultiBlockPadding()
        => Assert.Equal("e33b4ddc9c38f2199c3e7b164fcc0536", Hex(string.Concat(Enumerable.Repeat("1234567890", 8))));

    [Fact]
    public void BuiltInSelfTest_Passes()
        => Assert.True(Md4.SelfTest());
}
