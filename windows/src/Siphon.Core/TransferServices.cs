using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
namespace Siphon.Core;


public sealed class LocalCopyService : IFeatureService
{
    public string Name => "local-copy";
    public string Description => L10n.T("分块复制本地文件并返回字节数与 SHA-256");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var source = FeatureResult.String(args, "source");
        var dest = FeatureResult.String(args, "dest");
        var chunkSize = FeatureResult.Int(args, "chunkSize", 1024 * 1024);
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(dest))
        {
            return FeatureResult.Fail(L10n.T("source 与 dest 不能为空"));
        }

        try
        {
            var result = await LocalFileEngine.CopyFileAsync(source, dest, chunkSize, null, cancellationToken).ConfigureAwait(false);
            return FeatureResult.Ok(node =>
            {
                node["bytes"] = result.Bytes;
                node["sha256"] = result.Sha256;
            });
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }
}


public sealed class TransferRunService : IFeatureService
{
    public string Name => "transfer-run";
    public string Description => L10n.T("运行 scp / rsync / nfs / afp 传输（外部工具必须可用）");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var kind = FeatureResult.String(args, "kind");
        var source = FeatureResult.String(args, "source");
        var dest = FeatureResult.String(args, "dest");
        var extra = args.TryGetPropertyValue("extra", out var extraNode) ? extraNode?.GetValue<string>() : null;
        if (string.IsNullOrWhiteSpace(kind) || string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(dest))
        {
            return FeatureResult.Fail(L10n.T("kind、source 与 dest 不能为空"));
        }

        try
        {
            var result = await ScpRsyncEngine.ExecuteAsync(kind, source, dest, extra, cancellationToken).ConfigureAwait(false);
            return FeatureResult.Ok(node =>
            {
                node["command"] = result.Command;
                node["exitCode"] = result.ExitCode;
                node["output"] = result.Output;
            });
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }
}

