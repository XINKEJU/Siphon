using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
namespace Siphon.Core;
public sealed partial class UpdateChecker{
    public IReadOnlyList<UpdateRecord> ListHistory()
    {
        lock (HistoryGate)
        {
            if (!File.Exists(HistoryPath))
            {
                return Array.Empty<UpdateRecord>();
            }

            var result = new List<UpdateRecord>();
            try
            {
                if (JsonNode.Parse(File.ReadAllText(HistoryPath)) is JsonArray array)
                {
                    foreach (var element in array)
                    {
                        if (element is JsonObject node)
                        {
                            result.Add(RecordFromNode(node));
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(L10n.T("读取更新历史失败：{0}", ex.Message));
            }

            return result;
        }
    }
    /// <summary>回滚：把最近一次记录的备份恢复到目标路径；备份不存在时明确报错。</summary>
    public UpdateRecord Rollback()
    {
        lock (HistoryGate)
        {
            var records = ListHistory()
                .Where(r => !string.Equals(r.Status, "rolled-back", StringComparison.Ordinal))
                .OrderByDescending(r => r.InstalledAt)
                .ToList();
            var record = records.FirstOrDefault(r => File.Exists(r.Backup))
                ?? throw new InvalidOperationException(L10n.T("没有可回滚的更新备份（.bak 不存在）"));

            if (!File.Exists(record.Target))
            {
                throw new FileNotFoundException(L10n.T("当前可执行文件不存在，无法回滚"), record.Target);
            }

            try
            {
                var rollbackCopy = record.Target + ".rollback";
                File.Copy(record.Backup, rollbackCopy, overwrite: true);
                File.Move(rollbackCopy, record.Target, overwrite: true);
                MarkHistory(record.Id, "rolled-back");
                SiphonLog.Info(L10n.T("[update] 已从 {0} 回滚 {1}", record.Backup, record.Target));
                return record with { Status = "rolled-back" };
            }
            catch (Exception ex) when (OperatingSystem.IsWindows() && ex is IOException or UnauthorizedAccessException)
            {
                // Windows 上正在运行的 exe 无法被覆盖：生成等待退出的回滚脚本并启动。
                var tempDir = Path.Combine(Path.GetTempPath(), "SiphonRollback-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tempDir);
                var script = Path.Combine(tempDir, "siphon-rollback.cmd");
                EnsureCmdSafe(record.Backup, record.Target, script);
                File.WriteAllText(script,
                    BuildRollbackScript(Environment.ProcessId, record.Backup, record.Target),
                    new UTF8Encoding(false));
                var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c start \"\" \"{script}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var process = System.Diagnostics.Process.Start(psi);
                MarkHistory(record.Id, "rollback-scheduled:" + script);
                SiphonLog.Info(L10n.T("[update] 直接回滚受阻（{0}），已启动回滚脚本 {1}", ex.Message, script));
                return record with { Status = "rollback-scheduled" };
            }
        }
    }

    // MARK: - helpers
    private void AppendHistory(UpdateRecord record)
    {
        lock (HistoryGate)
        {
            SiphonPaths.EnsureCreated();
            var array = new JsonArray();
            if (File.Exists(HistoryPath))
            {
                try
                {
                    if (JsonNode.Parse(File.ReadAllText(HistoryPath)) is JsonArray existing)
                    {
                        foreach (var element in existing)
                        {
                            array.Add(element?.DeepClone());
                        }
                    }
                }
                catch
                {
                    // 历史损坏时从空数组重建，不覆盖正在使用的可执行文件。
                }
            }

            array.Add(RecordNode(record));
            var temp = HistoryPath + ".tmp";
            File.WriteAllText(temp, array.ToJsonString(), new UTF8Encoding(false));
            File.Move(temp, HistoryPath, overwrite: true);
            LocalAuthToken.RestrictToCurrentUser(HistoryPath);
        }
    }
    private void MarkHistory(string id, string status)
    {
        lock (HistoryGate)
        {
            if (!File.Exists(HistoryPath))
            {
                return;
            }

            var array = new JsonArray();
            if (JsonNode.Parse(File.ReadAllText(HistoryPath)) is JsonArray existing)
            {
                foreach (var element in existing)
                {
                    array.Add(element?.DeepClone());
                }
            }

            foreach (var element in array)
            {
                if (element is JsonObject node && Value(node, "id") == id)
                {
                    node["status"] = status;
                }
            }

            var temp = HistoryPath + ".tmp";
            File.WriteAllText(temp, array.ToJsonString(), new UTF8Encoding(false));
            File.Move(temp, HistoryPath, overwrite: true);
            LocalAuthToken.RestrictToCurrentUser(HistoryPath);
        }
    }
    private static JsonObject RecordNode(UpdateRecord record) => new()
    {
        ["id"] = record.Id,
        ["version"] = record.Version,
        ["asset"] = record.Asset,
        ["url"] = record.Url,
        ["sha256"] = record.Sha256,
        ["size"] = record.Size,
        ["installedAt"] = record.InstalledAt,
        ["target"] = record.Target,
        ["backup"] = record.Backup,
        ["staged"] = record.Staged,
        ["script"] = record.Script,
        ["status"] = record.Status
    };
    private static UpdateRecord RecordFromNode(JsonObject node) => new(
        Value(node, "id"),
        Value(node, "version"),
        Value(node, "asset"),
        Value(node, "url"),
        Value(node, "sha256"),
        long.TryParse(Value(node, "size"), out var size) ? size : 0,
        Value(node, "installedAt"),
        Value(node, "target"),
        Value(node, "backup"),
        Value(node, "staged"),
        Value(node, "script"),
        Value(node, "status"));
}
