using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;

namespace Siphon.Core;

/// <summary>F7：Authenticode 签名能力探测与调用结果。</summary>
public sealed record SigningCertificate(
    string Thumbprint,
    string Subject,
    string Source,
    bool HasPrivateKey,
    string NotAfter);

public sealed record SigningStatus(bool Available, IReadOnlyList<SigningCertificate> Certificates, string SignToolPath);

public sealed record SignFileResult(bool Signed, string Output);

public sealed record VerifyFileResult(bool Verified, string Output);

/// <summary>
/// F7：Windows Authenticode 签名封装。
///
/// 不伪造成功：找不到 signtool.exe / 找不到可用证书时一律抛出明确异常，
/// 由服务层转成 ok=false。扩展名为 .nupkg 且没有 signtool 时才退回 dotnet nuget verify。
/// </summary>
public sealed class SigningSupport
{
    /// <summary>默认 RFC3161 时间戳服务；可通过参数覆盖。</summary>
    public const string DefaultTimestampUrl = "http://timestamp.digicert.com";

    private const string CodeSigningOid = "1.3.6.1.5.5.7.3.3";

    public SigningStatus GetStatus()
    {
        var certs = EnumerateCodeSigningCertificates();
        var signTool = FindSignTool();
        return new SigningStatus(signTool is not null && certs.Count > 0, certs, signTool ?? "");
    }

    /// <summary>枚举当前用户/本机“我的证书”中带代码签名用途的证书。</summary>
    public static IReadOnlyList<SigningCertificate> EnumerateCodeSigningCertificates()
    {
        var result = new List<SigningCertificate>();
        foreach (var (storeName, location, source) in new[]
                 {
                     (StoreName.My, StoreLocation.CurrentUser, "CurrentUser"),
                     (StoreName.My, StoreLocation.LocalMachine, "LocalMachine")
                 })
        {
            using var store = new X509Store(storeName, location);
            try
            {
                store.Open(OpenFlags.ReadOnly);
                foreach (var cert in store.Certificates)
                {
                    if (!HasCodeSigningUsage(cert))
                    {
                        continue;
                    }

                    result.Add(new SigningCertificate(
                        cert.Thumbprint ?? "",
                        cert.Subject ?? "",
                        source,
                        cert.HasPrivateKey,
                        cert.NotAfter.ToString("O")));
                }
            }
            catch (Exception ex)
            {
                SiphonLog.Warn(L10n.T("[sign] 读取 {0} 证书存储失败：{1}", source, ex.Message));
            }
        }

        return result;
    }

    private static bool HasCodeSigningUsage(X509Certificate2 cert)
    {
        foreach (var extension in cert.Extensions)
        {
            if (extension is X509EnhancedKeyUsageExtension eku)
            {
                foreach (var oid in eku.EnhancedKeyUsages)
                {
                    if (oid.Value == CodeSigningOid)
                    {
                        return true;
                    }
                }
            }
        }

        // 没有 EKU 扩展的证书等同于 anyExtendedKeyUsage，Windows 仍接受其代码签名。
        return !cert.Extensions.OfType<X509EnhancedKeyUsageExtension>().Any();
    }

    /// <summary>在 PATH 与 Windows SDK 常见位置查找 signtool.exe。</summary>
    public static string? FindSignTool()
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var part in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(part.Trim().Trim('"'), "signtool.exe");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        var roots = new List<string>();
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        if (!string.IsNullOrWhiteSpace(programFiles))
        {
            roots.Add(Path.Combine(programFiles, "Windows Kits"));
        }

        var programFiles64 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrWhiteSpace(programFiles64))
        {
            roots.Add(Path.Combine(programFiles64, "Windows Kits"));
        }

        foreach (var kitRoot in roots)
        {
            if (!Directory.Exists(kitRoot))
            {
                continue;
            }

            try
            {
                var candidates = Directory.EnumerateFiles(kitRoot, "signtool.exe", SearchOption.AllDirectories)
                    .Where(p =>
                    {
                        var full = Path.GetFullPath(p).Replace('\\', '/');
                        return full.Contains("/x64/") || full.Contains("/x86/");
                    })
                    .OrderByDescending(p => p, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (candidates.Count > 0)
                {
                    return candidates[0];
                }
            }
            catch (Exception ex)
            {
                SiphonLog.Warn(L10n.T("[sign] 扫描 Windows Kits 失败：{0}", ex.Message));
            }
        }

        return null;
    }

    /// <summary>
    /// 用 signtool.exe sign /fd SHA256 /tr &lt;rfc3161&gt; 签名。
    /// pfx 为空时使用证书存储中第一张带私钥的代码签名证书（/sha1）。
    /// </summary>
    public async Task<SignFileResult> SignAsync(
        string file,
        string? pfx = null,
        string? password = null,
        string? timestampUrl = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(file) || !File.Exists(file))
        {
            throw new FileNotFoundException(L10n.T("待签名文件不存在"), file);
        }

        var signTool = FindSignTool()
            ?? throw new InvalidOperationException(L10n.T("unavailable: 未找到 signtool.exe（安装 Windows SDK 或把它加入 PATH 后重试）"));

        var timestamp = string.IsNullOrWhiteSpace(timestampUrl) ? DefaultTimestampUrl : timestampUrl.Trim();
        var args = new StringBuilder("sign /fd SHA256 /tr ");
        args.Append(Arg(timestamp)).Append(" /td SHA256 ");

        if (!string.IsNullOrWhiteSpace(pfx))
        {
            if (!File.Exists(pfx))
            {
                throw new FileNotFoundException(L10n.T("PFX 文件不存在"), pfx);
            }

            args.Append("/f ").Append(Arg(pfx)).Append(' ');
            if (!string.IsNullOrWhiteSpace(password))
            {
                args.Append("/p ").Append(Arg(password)).Append(' ');
            }
        }
        else
        {
            var cert = EnumerateCodeSigningCertificates().FirstOrDefault(c => c.HasPrivateKey)
                ?? throw new InvalidOperationException(
                    L10n.T("unavailable: 证书存储中没有带私钥的代码签名证书，请指定 pfx 或先导入证书"));
            args.Append("/sha1 ").Append(Arg(cert.Thumbprint)).Append(' ');
        }

        args.Append(Arg(Path.GetFullPath(file)));
        var (exitCode, output) = await RunAsync(signTool, args.ToString(), cancellationToken).ConfigureAwait(false);
        if (exitCode != 0)
        {
            throw new InvalidOperationException(L10n.T("signtool sign 失败（exit={0}）：{1}", exitCode, output));
        }

        return new SignFileResult(true, output);
    }

    /// <summary>优先 signtool verify /pa；仅对 NuGet 包在缺少 signtool 时退回 dotnet nuget verify。</summary>
    public async Task<VerifyFileResult> VerifyAsync(string file, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(file) || !File.Exists(file))
        {
            throw new FileNotFoundException(L10n.T("待验证文件不存在"), file);
        }

        var signTool = FindSignTool();
        if (signTool is not null)
        {
            var args = $"verify /pa {Arg(Path.GetFullPath(file))}";
            var (exitCode, output) = await RunAsync(signTool, args, cancellationToken).ConfigureAwait(false);
            return new VerifyFileResult(exitCode == 0, $"exit={exitCode} {output}".Trim());
        }

        if (string.Equals(Path.GetExtension(file), ".nupkg", StringComparison.OrdinalIgnoreCase))
        {
            var dotnet = FindDotnet()
                ?? throw new InvalidOperationException(L10n.T("unavailable: 未找到 signtool.exe，也未找到 dotnet，无法验证签名"));
            var (exitCode, output) = await RunAsync(
                dotnet, $"nuget verify {Arg(Path.GetFullPath(file))}", cancellationToken).ConfigureAwait(false);
            return new VerifyFileResult(exitCode == 0, $"dotnet nuget verify exit={exitCode} {output}".Trim());
        }

        throw new InvalidOperationException(
            L10n.T("unavailable: 未找到 signtool.exe；dotnet nuget verify 只支持 .nupkg，无法验证该文件"));
    }

    private static string? FindDotnet()
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var part in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(part.Trim().Trim('"'), OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>
    /// C16 依赖：验证 feed 提供的 RSA-SHA256 分离式签名。
    /// publicKey 支持 &lt;RSAKeyValue&gt; XML、SubjectPublicKeyInfo Base64、裸 modulus Base64。
    /// 任何解析/验证失败都返回 false，绝不抛异常冒充“验证通过”。
    /// </summary>
    public static bool VerifyDetachedSignature(byte[] data, byte[] signature, string publicKeyXmlOrBase64)
    {
        if (data is null || signature is null || string.IsNullOrWhiteSpace(publicKeyXmlOrBase64))
        {
            return false;
        }

        try
        {
            using var rsa = RSA.Create();
            var key = publicKeyXmlOrBase64.Trim();
            if (key.StartsWith('<') && key.Contains("RSAKeyValue", StringComparison.Ordinal))
            {
                var parameters = ParseXmlPublicKey(key);
                rsa.ImportParameters(parameters);
            }
            else
            {
                var raw = Convert.FromBase64String(key);
                try
                {
                    rsa.ImportSubjectPublicKeyInfo(raw, out _);
                }
                catch (CryptographicException)
                {
                    // 兼容工具直接导出裸 modulus（常见 128/256 字节）的情形。
                    if (raw.Length is not (128 or 256 or 384 or 512))
                    {
                        return false;
                    }

                    rsa.ImportParameters(new RSAParameters
                    {
                        Modulus = raw,
                        Exponent = new byte[] { 0x01, 0x00, 0x01 }
                    });
                }
            }

            return rsa.VerifyData(data, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>解析 .NET RSAKeyValue XML 公钥；不依赖已经废弃的 FromXmlString。</summary>
    private static RSAParameters ParseXmlPublicKey(string xml)
    {
        var document = System.Xml.Linq.XDocument.Parse(xml);
        var root = document.Root
            ?? throw new CryptographicException(L10n.T("RSA XML 根节点缺失"));
        if (!string.Equals(root.Name.LocalName, "RSAKeyValue", StringComparison.Ordinal))
        {
            throw new CryptographicException(L10n.T("RSA XML 根节点必须是 RSAKeyValue"));
        }

        string Required(string name)
            => root.Elements().First(e => string.Equals(e.Name.LocalName, name, StringComparison.Ordinal)).Value.Trim();

        return new RSAParameters
        {
            Modulus = Convert.FromBase64String(Required("Modulus")),
            Exponent = Convert.FromBase64String(Required("Exponent"))
        };
    }

    private static async Task<(int ExitCode, string Output)> RunAsync(
        string executable, string arguments, CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo(executable, arguments)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        using var process = new Process { StartInfo = psi };
        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException(L10n.T("无法启动 {0}", executable));
            }

            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linked.Token.Register(() =>
            {
                try { process.Kill(entireProcessTree: true); } catch { /* 已退出 */ }
            });
            await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            var output = ((await stdout.ConfigureAwait(false)) + "\n" + (await stderr.ConfigureAwait(false))).Trim();
            return (process.ExitCode, output);
        }
        catch (OperationCanceledException)
        {
            throw new OperationCanceledException(L10n.T("{0} 执行被取消", executable));
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            throw new InvalidOperationException(L10n.T("无法执行 {0}：{1}", executable, ex.Message));
        }
    }

    /// <summary>Windows CommandLineToArgvW 兼容的参数转义。</summary>
    private static string Arg(string value)
    {
        var sb = new StringBuilder("\"");
        var slashes = 0;
        foreach (var c in value)
        {
            if (c == '\\')
            {
                sb.Append(c);
                slashes++;
                continue;
            }

            if (c == '"')
            {
                sb.Append('\\', slashes * 2 + 1);
                sb.Append('"');
                slashes = 0;
                continue;
            }

            sb.Append(c);
            slashes = 0;
        }

        sb.Append('\\', slashes * 2);
        return sb.Append('"').ToString();
    }
}

// MARK: - IFeatureService 服务

public sealed class SignStatusService : IFeatureService
{
    public string Name => "sign-status";
    public string Description => L10n.T("探测 Authenticode 签名能力：signtool 路径与代码签名证书列表");

    public Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        try
        {
            var status = new SigningSupport().GetStatus();
            var certificates = new JsonArray();
            foreach (var cert in status.Certificates)
            {
                certificates.Add(new JsonObject
                {
                    ["thumbprint"] = cert.Thumbprint,
                    ["subject"] = cert.Subject,
                    ["source"] = cert.Source,
                    ["hasPrivateKey"] = cert.HasPrivateKey,
                    ["notAfter"] = cert.NotAfter
                });
            }

            return Task.FromResult(FeatureResult.Ok(node =>
            {
                node["available"] = status.Available;
                node["signtool"] = status.SignToolPath;
                node["certificates"] = certificates;
            }));
        }
        catch (Exception ex)
        {
            return Task.FromResult(FeatureResult.FromException(ex));
        }
    }
}

public sealed class SignFileService : IFeatureService
{
    public string Name => "sign-file";
    public string Description => L10n.T("用 signtool /fd SHA256 /tr RFC3161 对 Windows 可执行文件进行 Authenticode 签名");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var path = FeatureResult.String(args, "path");
        if (string.IsNullOrWhiteSpace(path))
        {
            return FeatureResult.Fail(L10n.T("path 不能为空"));
        }

        try
        {
            var result = await new SigningSupport().SignAsync(
                path,
                NullIfEmpty(FeatureResult.String(args, "pfx")),
                NullIfEmpty(FeatureResult.String(args, "password")),
                NullIfEmpty(FeatureResult.String(args, "timestampUrl")),
                cancellationToken).ConfigureAwait(false);
            return FeatureResult.Ok(node =>
            {
                node["signed"] = result.Signed;
                node["output"] = result.Output;
            });
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }

    private static string? NullIfEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value;
}

public sealed class SignVerifyService : IFeatureService
{
    public string Name => "sign-verify";
    public string Description => L10n.T("验证文件签名（signtool verify /pa，NuGet 包可退回 dotnet nuget verify）");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var path = FeatureResult.String(args, "path");
        if (string.IsNullOrWhiteSpace(path))
        {
            return FeatureResult.Fail(L10n.T("path 不能为空"));
        }

        try
        {
            var result = await new SigningSupport().VerifyAsync(path, cancellationToken).ConfigureAwait(false);
            return FeatureResult.Ok(node =>
            {
                node["verified"] = result.Verified;
                node["output"] = result.Output;
            });
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }
}
