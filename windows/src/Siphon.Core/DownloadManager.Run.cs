using System.Collections.Concurrent;
using System.Text.Json.Nodes;
namespace Siphon.Core;
public sealed partial class DownloadManager : IAsyncDisposable{
    public (int Downloading, double TotalSpeed, int Waiting) GetTotals()
    {
        lock (_gate)
        {
            var active = _tasks.Values.Count(t => t.State == DownloadState.Downloading);
            var waiting = _tasks.Values.Count(t => t.State is DownloadState.Queued or DownloadState.Stopped);
            var speed = _tasks.Values.Where(t => t.State == DownloadState.Downloading).Sum(t => t.Speed);
            return (active, speed, waiting);
        }
    }
    /// <summary>
    /// I1：磁力 → 直链。对每个已配置 API Key 的 Debrid 提供商依次尝试，第一个成功即采纳；
    /// 全部失败或未配置 Key 时保留原磁力链接，交给 aria2 直接处理，不阻塞任务。
    /// </summary>
    private async Task TryUnlockMagnetAsync(DownloadTask task, CancellationToken cancellationToken)
    {
        foreach (var provider in DebridService.Providers)
        {
            if (string.IsNullOrWhiteSpace(DebridService.ReadKey(provider.Id)))
            {
                continue;
            }

            try
            {
                var links = await new DebridService()
                    .UnlockAsync(provider.Id, task.Source, null, cancellationToken)
                    .ConfigureAwait(false);
                if (links.Count == 0)
                {
                    continue;
                }

                var primary = links[0];
                lock (_gate)
                {
                    task.Source = primary.Url;
                    task.Protocol = TaskNaming.DetectProtocol(primary.Url);
                    foreach (var link in links.Skip(1))
                    {
                        if (!task.Mirrors.Contains(link.Url, StringComparer.OrdinalIgnoreCase))
                        {
                            task.Mirrors.Add(link.Url);
                        }
                    }

                    _dirty = true;
                }

                // I2：直链不下泄——日志只记提供商、任务名与文件名（含字节数），绝不落 URL。
                SiphonLog.Info(L10n.T("Debrid 解锁成功（{0}）：{1} → {2}", provider.DisplayName, task.Name, primary.FileName ?? L10n.T("(未命名)")) +
                    (primary.Size > 0 ? L10n.T("，{0} 字节", primary.Size) : ""));
                TaskEventLog.Append(task.Id, "unlock",
                    L10n.T("磁力已通过 {0} 解锁为直链（{1}，", provider.DisplayName, primary.FileName ?? L10n.T("(未命名)"))
                    + (primary.Size > 0 ? L10n.T("{0} 字节", primary.Size) : L10n.T("大小未知")) + L10n.T("），其余链接并入镜像"));
                return;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                SiphonLog.Warn(L10n.T("Debrid 解锁失败（{0}）：{1}，尝试下一个提供商", provider.DisplayName, ex.Message));
            }
        }

        SiphonLog.Info(L10n.T("Debrid 自动解锁未得到直链（未配置 Key 或全部失败），按原磁力链接继续"));
    }
    /// <summary>D11：下载完成后自动解压归档到同名子目录；任何失败只记日志，不影响任务状态。</summary>
    private async Task TryAutoExtractAsync(DownloadTask task)
    {
        try
        {
            var path = task.Destination;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path) ||
                ArchiveManager.KindOf(path) == ArchiveKind.Unknown)
            {
                return;
            }

            var parent = Path.GetDirectoryName(path);
            if (string.IsNullOrWhiteSpace(parent))
            {
                return;
            }

            var output = Path.Combine(parent, ArchiveManager.OutputDirectoryName(path));
            var password = string.IsNullOrWhiteSpace(Config.ArchivePassword) ? null : Config.ArchivePassword;
            var written = await ArchiveManager.ExtractAsync(path, output, password, CancellationToken.None)
                .ConfigureAwait(false);
            SiphonLog.Info(L10n.T("自动解压完成：{0} → {1}（{2} 个文件）", Path.GetFileName(path), output, written.Count));
            TaskEventLog.Append(task.Id, "extract",
                L10n.T("自动解压完成：{0} → {1}（{2} 个文件）", Path.GetFileName(path), ArchiveManager.OutputDirectoryName(path), written.Count));
        }
        catch (Exception ex)
        {
            SiphonLog.Warn(L10n.T("自动解压失败：{0}：{1}", Path.GetFileName(task.Destination), ex.Message));
            TaskEventLog.Append(task.Id, "extract",
                L10n.T("自动解压失败：{0}：{1}", Path.GetFileName(task.Destination), ex.Message));
        }
    }
    private async Task ResolveSiteLinkAsync(DownloadTask task, CancellationToken cancellationToken)
    {
        if (task.Protocol is not ("http" or "https") ||
            !Uri.TryCreate(task.Source, UriKind.Absolute, out var uri) ||
            !SiteLinkResolver.TryGetSite(uri, out var adapter))
        {
            return;
        }

        var (source, mirrors, resolvedAdapter) = await SiteLinkResolver
            .ResolveAsync(task.Source, cancellationToken).ConfigureAwait(false);

        if (string.Equals(source, task.Source, StringComparison.Ordinal))
        {
            return;
        }

        lock (_gate)
        {
            task.Source = source;
            foreach (var mirror in mirrors)
            {
                if (!task.Mirrors.Contains(mirror, StringComparer.OrdinalIgnoreCase))
                {
                    task.Mirrors.Add(mirror);
                }
            }

            _dirty = true;
        }

        var target = Uri.TryCreate(source, UriKind.Absolute, out var resolved) ? resolved.Host : source;
        SiphonLog.Info(L10n.T("站点直链已解析（{0}）：{1} → {2}", resolvedAdapter, uri.Host, target) +
                       (mirrors.Count > 0 ? L10n.T("，另有 {0} 个候选", mirrors.Count) : ""));
    }
    private async Task RunTaskAsync(DownloadTask task)
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            if (!_running.TryGetValue(task.Id, out cts))
            {
                return;
            }
        }

        var token = cts.Token;

        try
        {
            // D7：从站点登录表补 HTTP Basic 预认证头（旧任务 / 重解析后的来源主机也可能命中）。
            lock (_gate)
            {
                ApplySiteLogin(task);
            }

            // I1：开启 Debrid 自动解锁时，磁力任务先用已配置 Key 的网盘换成直链再交给下载引擎。
            if (Config.DebridAutoUnlock && task.Protocol is "magnet")
            {
                await TryUnlockMagnetAsync(task, token).ConfigureAwait(false);
            }

            // G09：具体站点（GDrive / Mediafire / Rapidgator / Dropbox / OneDrive）先把页面解析成直链。
            // 放在 Resolve 之前，这样引擎看到的是真实文件地址；解析失败保留原地址，不阻塞任务。
            if (Config.ResolveSiteLinks)
            {
                await ResolveSiteLinkAsync(task, token).ConfigureAwait(false);
            }

            var engine = _router.Resolve(task, task.PreferredEngine);
            lock (_gate)
            {
                task.Engine = engine.Name;
            }

            var progress = new ActionProgress(sample =>
            {
                lock (_gate)
                {
                    if (_removed.Contains(task.Id))
                    {
                        return;
                    }

                    if (sample.Downloaded > task.Downloaded || sample.Speed > 0)
                {
                    // H19：有实际字节推进才刷新「上次推进时刻」，调度器据此判 stall。
                    task.LastProgressAt = DateTimeOffset.Now;
                }

                task.Downloaded = sample.Downloaded;
                    if (sample.Total > 0)
                    {
                        task.Total = sample.Total;
                    }

                    if (sample.Speed > 0)
                    {
                        task.Speed = sample.Speed;
                    }

                    task.Peers = sample.Peers;
                }
            });

            // 0.6.0：可配置重试真正贯通传输层。retryWait 是下限，不覆盖引擎自身的退避。
            var maxAttempts = Config.AutoRetryEnabled ? Math.Clamp(Config.AutoRetryMax, 1, 20) : 1;
            var attempt = 0;
            while (true)
            {
                try
                {
                    await engine.RunAsync(task, progress, token).ConfigureAwait(false);
                    break;
                }
                catch (Exception ex) when (ex is not OperationCanceledException &&
                                           Config.AutoRetryEnabled &&
                                           attempt < maxAttempts - 1 &&
                                           !token.IsCancellationRequested)
                {
                    attempt++;
                    lock (_gate)
                    {
                        task.RetryCount = attempt;
                        task.Error = L10n.T("第 {0} 次重试：{1}", attempt, ex.Message);
                        _dirty = true;
                    }

                    var delay = Math.Clamp(
                        Math.Max(Config.AutoRetryDelaySeconds, Config.RetryWaitSeconds), 0, 3600);
                    SiphonLog.Warn(L10n.T("任务 {0} 传输失败，{1} 秒后第 {2} 次重试：{3}", task.Name, delay, attempt, ex.Message));
                    await Task.Delay(TimeSpan.FromSeconds(delay), token).ConfigureAwait(false);
                }
            }

            lock (_gate)
            {
                // 守卫 3/4：removed 吸收态 + checksumFailed 不得转 completed；
                // 并确认当前仍处于 active，防止陈旧引擎回调改写终态。
                if (_removed.Contains(task.Id) || _checksumFailed.Contains(task.Id) ||
                    task.State != DownloadState.Downloading)
                {
                    return;
                }

                task.RetryCount = 0;
                task.State = DownloadState.Complete;
                task.WasActive = false;
                task.CompletedAt = DateTimeOffset.Now;
                task.Speed = 0;
                task.Peers = 0;
                task.Error = null;
                TaskEventLog.Append(task.Id, "complete",
                    L10n.T("下载完成：{0}（{1}）", task.Name, TaskNaming.FormatBytes(task.Total > 0 ? task.Total : task.Downloaded)));
                if (task.Total > 0)
                {
                    task.Downloaded = task.Total;
                }

                // 保留 aria2 GID：已完成种子仍可通过 torrent-info 查询文件列表。
                _lastBytes[task.Id] = task.Downloaded;
                _dirty = true;
            }

            if (Config.AutoCategorize)
            {
                TryAutoCategorize(task);
            }

            // D11：开启自动解压时，下载完成的归档解压到同名子目录；失败只记日志，不改任务状态。
            if (Config.AutoExtractArchives)
            {
                await TryAutoExtractAsync(task).ConfigureAwait(false);
            }

            // F3：.siphon.json 元数据 sidecar（在 AutoCategorize 之后写，路径为最终落点）。
            if (Config.SidecarMetadataEnabled)
            {
                WriteSidecar(task);
            }

            FireWebhook("complete", task);
        }
        catch (OperationCanceledException)
        {
            lock (_gate)
            {
                if (!_removed.Contains(task.Id) && task.State == DownloadState.Downloading)
                {
                    task.State = DownloadState.Stopped;
                    task.WasActive = false;
                    TaskEventLog.Append(task.Id, "stopped", L10n.T("下载被取消/暂停，已停止"));
                }

                task.Speed = 0;
                _dirty = true;
            }
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                // 守卫 2：写 error 前确认当前状态是 pending 或 active（且未 removed）。
                if (!_removed.Contains(task.Id) && task.State is DownloadState.Queued or DownloadState.Downloading)
                {
                    if (ex is ChecksumMismatchException)
                    {
                        _checksumFailed.Add(task.Id);
                    }

                    task.State = DownloadState.Error;
                    task.WasActive = false;
                    task.Error = ex.Message;
                    TaskEventLog.Append(task.Id, "error", L10n.T("下载失败：{0}", ex.Message));
                }

                task.Speed = 0;
                _dirty = true;
            }

            FireWebhook("error", task);
        }
        finally
        {
            lock (_gate)
            {
                _running.Remove(task.Id);
                _removed.Remove(task.Id);
            }

            RaiseChanged();
            SaveSoon();
            Schedule();
        }
    }
    private void FireWebhook(string eventName, DownloadTask task)
    {
        if (string.IsNullOrWhiteSpace(Config.WebhookUrl))
        {
            return;
        }

        if (eventName == "complete" && !Config.WebhookOnComplete)
        {
            return;
        }

        if (eventName == "error" && !Config.WebhookOnError)
        {
            return;
        }

        var snapshot = task.Clone();
        var url = Config.WebhookUrl;
        var secret = Config.WebhookSecret;
        _ = Task.Run(async () =>
        {
            try
            {
                await _webhook.SendAsync(url, secret, eventName, snapshot).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                SiphonLog.Exception(L10n.T("Webhook 异步发送失败"), ex);
            }
        });
    }
    /// <summary>同步 IProgress：引擎可能在后台线程调用，直接写入任务字段。</summary>
    private sealed class ActionProgress : IProgress<TransferProgress>
    {
        private readonly Action<TransferProgress> _action;

        public ActionProgress(Action<TransferProgress> action)
        {
            _action = action;
        }

        public void Report(TransferProgress value) => _action(value);
    }
}
