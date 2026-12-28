using Siphon.Core;

namespace Siphon.Core.Tests;

public class ChecksumVerifierTests
{
    private const string Sha256OfAbc = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";

    [Fact]
    public void Compute_Sha256_KnownVector()
    {
        using var stream = new MemoryStream("abc"u8.ToArray());
        var digest = Convert.ToHexString(ChecksumVerifier.Compute(stream, "sha256")).ToLowerInvariant();
        Assert.Equal(Sha256OfAbc, digest);
    }

    [Fact]
    public void Compute_Crc32_KnownVector()
    {
        using var stream = new MemoryStream("123456789"u8.ToArray());
        var digest = Convert.ToHexString(ChecksumVerifier.Compute(stream, "crc32")).ToLowerInvariant();
        Assert.Equal("cbf43926", digest);
    }

    [Fact]
    public void Compute_Md5_KnownVector()
    {
        using var stream = new MemoryStream("abc"u8.ToArray());
        var digest = Convert.ToHexString(ChecksumVerifier.Compute(stream, "md5")).ToLowerInvariant();
        Assert.Equal("900150983cd24fb0d6963f7d28e17f72", digest);
    }

    [Fact]
    public void VerifyAndDescribe_CorrectHash_ReportsOk()
    {
        var path = Path.Combine(Path.GetTempPath(), $"siphon-test-{Guid.NewGuid():N}.txt");
        try
        {
            File.WriteAllBytes(path, "abc"u8.ToArray());
            var description = ChecksumVerifier.VerifyAndDescribe($"sha256:{Sha256OfAbc}", path);
            Assert.Contains("校验通过", description);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void VerifyAndDescribe_WrongHash_ThrowsMismatch()
    {
        var path = Path.Combine(Path.GetTempPath(), $"siphon-test-{Guid.NewGuid():N}.txt");
        try
        {
            File.WriteAllBytes(path, "abc"u8.ToArray());
            var wrong = new string('0', 64);
            var ex = Assert.Throws<ChecksumMismatchException>(
                () => ChecksumVerifier.VerifyAndDescribe($"sha256:{wrong}", path));
            Assert.Contains(Sha256OfAbc, ex.Message);
        }
        finally
        {
            File.Delete(path);
        }
    }
}

public class IntegritySupportTests
{
    [Fact]
    public void TryVerifyWantDigest_MatchingDigest_Passes()
    {
        using var content = new MemoryStream("abc"u8.ToArray());
        var digest = ChecksumVerifier.Compute(new MemoryStream("abc"u8.ToArray()), "sha256");
        var expected = $"sha-256={Convert.ToBase64String(digest)}";
        using var again = new MemoryStream("abc"u8.ToArray());
        var (ok, error) = IntegritySupport.TryVerifyWantDigest(expected, again);
        Assert.True(ok, error);
        Assert.Null(error);
    }

    [Fact]
    public void TryVerifyWantDigest_MismatchedDigest_Fails()
    {
        using var content = new MemoryStream("abc"u8.ToArray());
        var wrong = Convert.ToBase64String(new byte[32]);
        var (ok, error) = IntegritySupport.TryVerifyWantDigest($"sha-256={wrong}", content);
        Assert.False(ok);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void TryVerifyWantDigest_MissingHeader_Skipped()
    {
        using var content = new MemoryStream("abc"u8.ToArray());
        var (ok, error) = IntegritySupport.TryVerifyWantDigest(null, content);
        Assert.True(ok);
        Assert.Null(error);
    }
}
