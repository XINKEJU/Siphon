using System.Collections.Concurrent;
using System.Text.Json.Nodes;
namespace Siphon.Core;
public sealed partial class DownloadManager : IAsyncDisposable{
    public void SetGlobalConcurrent(int value)
    {
        lock (_gate)
        {
            Config.GlobalConcurrent = Math.Clamp(value, 1, 32);
            Config.Save();
        }

        RaiseChanged();
        Schedule();
    }
    public void SetSpeedLimit(string limit)
    {
        lock (_gate)
        {
            Config.SpeedLimit = limit ?? "";
            Config.Save();
        }

        ApplyRuntimeSpeedLimit();
        RaiseChanged();
    }
    /// <summary>
    /// 把当前生效限速（空闲限速优先于常驻限速）同步到所有任务与 aria2。
    /// 原生引擎每读一块都读取 SpeedLimitBytes，因此运行中调整即时生效。
    /// </summary>
    private void ApplyRuntimeSpeedLimit()
    {
        long bytes;
        lock (_gate)
        {
            var baseBytes = SiphonConfig.ParseSpeedLimit(Config.SpeedLimit);
            var idleBytes = SiphonConfig.ParseSpeedLimit(Config.IdleSpeedLimit);
            bytes = _idleActive && idleBytes > 0 ? idleBytes : baseBytes;
            _effectiveLimitBytes = bytes;

            foreach (var task in _tasks.Values)
            {
                task.SpeedLimitBytes = bytes;
            }
        }

        _aria2Bootstrap.MaxOverallDownloadLimitBytes = bytes;
        if (_aria2Bootstrap.Client is { } client)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    await client.ChangeGlobalOptionAsync(
                        new Dictionary<string, string> { ["max-overall-download-limit"] = bytes.ToString() },
                        timeout.Token).ConfigureAwait(false);
                }
                catch
                {
                    // aria2 未运行或正在退出；下次启动会带上新参数。
                }
            });
        }
    }
    /// <summary>H6：全局上传限速（aria2 max-overall-upload-limit）。空 / 0 表示不限速。</summary>
    public void SetGlobalUploadLimit(string limit)
    {
        long bytes;
        lock (_gate)
        {
            Config.GlobalUploadLimit = limit ?? "";
            Config.Save();
            bytes = SiphonConfig.ParseSpeedLimit(Config.GlobalUploadLimit);
        }

        _aria2Bootstrap.MaxOverallUploadLimitBytes = bytes;
        if (_aria2Bootstrap.Client is { } client)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    await client.ChangeGlobalOptionAsync(
                        new Dictionary<string, string> { ["max-overall-upload-limit"] = bytes.ToString() },
                        timeout.Token).ConfigureAwait(false);
                }
                catch
                {
                    // aria2 未运行或正在退出；下次启动会带上新参数。
                }
            });
        }

        RaiseChanged();
    }
    /// <summary>H10：新种子任务默认顺序下载（aria2 stream-piece-selector=inorder）。</summary>
    public void SetSequentialDownload(bool enabled)
    {
        lock (_gate)
        {
            Config.SequentialDownload = enabled;
            Config.Save();
        }

        _aria2Bootstrap.SequentialDownload = enabled;
        RaiseChanged();
    }
    /// <summary>H13：BT 安全开关（DHT / LSD / PEX）。aria2 启动参数生效，改动后下次启动 aria2 时生效。</summary>
    public void SetBtSecurity(bool dht, bool lsd, bool pex)
    {
        lock (_gate)
        {
            Config.BtDhtEnabled = dht;
            Config.BtLsdEnabled = lsd;
            Config.BtPexEnabled = pex;
            Config.Save();
        }

        _aria2Bootstrap.EnableDht = dht;
        _aria2Bootstrap.EnableLsd = lsd;
        _aria2Bootstrap.EnablePex = pex;
        RaiseChanged();
    }
    /// <summary>E16：新建任务默认使用系统默认浏览器的 User-Agent。</summary>
    public void SetDefaultBrowserUserAgent(bool enabled)
    {
        lock (_gate)
        {
            Config.DefaultBrowserUserAgent = enabled;
            Config.Save();
        }

        RaiseChanged();
    }

    /// <summary>H9：公共 tracker 注入开关与用户补充列表。</summary>
    public void SetPublicTrackers(bool enabled, string custom)
    {
        lock (_gate)
        {
            Config.PublicTrackersEnabled = enabled;
            Config.PublicTrackersCustom = (custom ?? "").Trim();
            Config.Save();
        }

        PublicTrackers.Apply(Config);
        RaiseChanged();
    }

    /// <summary>G13：bootstrap 清单订阅（每行 "名称=https://..."）；保存后可在后台刷新。</summary>
    public void SetBootstrapUrls(IReadOnlyList<string>? entries)
    {
        lock (_gate)
        {
            Config.BootstrapUrls = entries?.Where(e => !string.IsNullOrWhiteSpace(e)).ToList() ?? new List<string>();
            Config.Save();
        }

        BootstrapLists.Apply(Config);
        RaiseChanged();
    }

    /// <summary>G4：GitHub / HuggingFace 镜像加速开关与镜像清单（空 = 用内置默认）。</summary>
    public void SetGitHubAccelerate(bool enabled, IReadOnlyList<string>? mirrors)
    {
        lock (_gate)
        {
            Config.GitHubAccelerate = enabled;
            Config.GitHubMirrors = mirrors?.Where(m => !string.IsNullOrWhiteSpace(m)).ToList() ?? new List<string>();
            Config.Save();
        }

        RaiseChanged();
    }

    /// <summary>G6：站点级 TLS 指纹表（"站点=目标" 每行一条，目标可空）。</summary>
    public void SetSiteFingerprints(IReadOnlyList<string> entries)
    {
        lock (_gate)
        {
            Config.SiteFingerprints = entries.Where(e => !string.IsNullOrWhiteSpace(e)).ToList();
            Config.Save();
        }

        SiteFingerprintPolicy.Apply(Config);
        RaiseChanged();
    }

    /// <summary>H15：监视文件夹列表；空列表关闭监听。</summary>
    public void SetWatchDirectories(IReadOnlyList<string> directories)
    {
        lock (_gate)
        {
            Config.WatchDirectories = directories
                .Where(dir => !string.IsNullOrWhiteSpace(dir))
                .Select(dir => dir.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            Config.Save();
        }

        if (Config.WatchDirectories.Count == 0)
        {
            _torrentWatcher?.Dispose();
            _torrentWatcher = null;
        }
        else
        {
            _torrentWatcher ??= new TorrentFolderWatcher(this, () => Config.WatchDirectories);
            _torrentWatcher.RebuildWatchers();
        }

        RaiseChanged();
    }
    /// <summary>D11：归档自动解压、密码（主密码 + 密码列表）与自定义 7z 路径。</summary>
    public void SetArchiveSettings(bool autoExtract, string? password, string? sevenZipPath,
        IEnumerable<string>? passwordList = null)
    {
        lock (_gate)
        {
            Config.AutoExtractArchives = autoExtract;
            Config.ArchivePassword = password ?? "";
            Config.SevenZipPath = (sevenZipPath ?? "").Trim();
            if (passwordList is not null)
            {
                Config.ArchivePasswords = passwordList
                    .Select(p => (p ?? "").Trim())
                    .Where(p => p.Length > 0)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
            }

            Config.Save();
        }

        ArchiveManager.ConfiguredSevenZipPath = string.IsNullOrWhiteSpace(Config.SevenZipPath)
            ? null
            : Config.SevenZipPath;
        RaiseChanged();
    }
    /// <summary>I1：Debrid 自动解锁磁力链接（对每个已配置 Key 的提供商依次尝试）。</summary>
    public void SetDebridAutoUnlock(bool enabled)
    {
        lock (_gate)
        {
            Config.DebridAutoUnlock = enabled;
            Config.Save();
        }

        RaiseChanged();
    }
    public void SetDownloadDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return;
        }

        lock (_gate)
        {
            Config.DownloadDirectory = ExpandDirectory(directory) ?? Config.DownloadDirectory;
            Config.Save();
        }

        RaiseChanged();
    }
    public void SetConflictPolicy(string policy)
    {
        if (string.IsNullOrWhiteSpace(policy))
        {
            return;
        }

        lock (_gate)
        {
            Config.ConflictPolicy = policy;
            Config.Save();
        }

        RaiseChanged();
    }
    public void SetNotificationsEnabled(bool enabled)
    {
        lock (_gate)
        {
            Config.NotificationsEnabled = enabled;
            Config.Save();
        }

        RaiseChanged();
    }
    /// <summary>B2：开启后新建的 HTTP(S) 任务走多段并发引擎（对齐 macOS 分段下载）。</summary>
    public void SetSegmentDownload(bool enabled)
    {
        lock (_gate)
        {
            Config.SegmentDownloadEnabled = enabled;
            Config.Save();
        }

        RaiseChanged();
    }
    /// <summary>设置分段引擎的同时连接数（1–32）。只影响之后新建的分段任务。</summary>
    public void SetSegmentConcurrency(int concurrency)
    {
        lock (_gate)
        {
            Config.SegmentConcurrency = Math.Clamp(concurrency, 1, 128);
            Config.Save();
        }

        RaiseChanged();
    }
    public void SetAutoCategorize(bool enabled)
    {
        lock (_gate)
        {
            Config.AutoCategorize = enabled;
            Config.Save();
        }

        RaiseChanged();
    }
    /// <summary>
    /// D6：接管规则——文件类型白名单、排除站点与最小体积。三者都写 config.json 并
    /// 立即被 /rules 握手读到，浏览器扩展不需要重启。
    /// </summary>
    public void SetCaptureRules(IEnumerable<string>? extensions, IEnumerable<string>? excludedSites, long minBytes)
    {
        lock (_gate)
        {
            if (extensions is not null)
            {
                Config.CaptureExtensions = extensions
                    .Select(ext => (ext ?? "").Trim().TrimStart('.').ToUpperInvariant())
                    .Where(ext => ext.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            if (excludedSites is not null)
            {
                Config.ExcludedSites = excludedSites
                    .Select(site => (site ?? "").Trim().TrimStart('.').ToLowerInvariant())
                    .Where(site => site.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            Config.CaptureMinSize = Math.Max(0, minBytes);
            Config.Save();
        }

        RaiseChanged();
    }
    public void SetCompletionAction(string action)
    {
        lock (_gate)
        {
            Config.CompletionAction = action;
            Config.Save();
        }

        RaiseChanged();
    }
    public void SetCompletionSound(bool enabled)
    {
        lock (_gate)
        {
            Config.CompletionSound = enabled;
            Config.Save();
        }

        RaiseChanged();
    }

    // ------------------------------------------------------------------
    // C5 空闲限速 / C6 每小时配额 / C10 调度器 / C12 Webhook
    // ------------------------------------------------------------------
    public void SetIdleLimit(bool enabled, string limit, int thresholdMinutes)
    {
        lock (_gate)
        {
            Config.IdleLimitEnabled = enabled;
            Config.IdleSpeedLimit = string.IsNullOrWhiteSpace(limit) ? "256K" : limit.Trim();
            Config.IdleThresholdMinutes = Math.Clamp(thresholdMinutes, 1, 1440);
            Config.Save();
            if (!enabled)
            {
                _idleActive = false;
            }
        }

        ApplyRuntimeSpeedLimit();
        RaiseChanged();
    }
    public void SetHourlyQuota(bool enabled, string quota)
    {
        lock (_gate)
        {
            Config.HourlyQuotaEnabled = enabled;
            Config.HourlyQuota = string.IsNullOrWhiteSpace(quota) ? "2G" : quota.Trim();
            Config.Save();
            if (!enabled)
            {
                _quotaExhausted = false;
            }
        }

        ResumeQuotaPaused();
        RaiseChanged();
    }
    public void SetScheduler(bool enabled, string mode, string startTime, string stopTime, string onceAt)
    {
        lock (_gate)
        {
            Config.SchedulerEnabled = enabled;
            Config.SchedulerMode = (mode ?? "daily").Trim().ToLowerInvariant();
            Config.SchedulerStartTime = (startTime ?? "01:00").Trim();
            Config.SchedulerStopTime = (stopTime ?? "07:00").Trim();
            Config.SchedulerOnceAt = (onceAt ?? "").Trim();
            Config.Save();

            _schedulerWindowActive = false;
            _schedulerOnceFired = false;
            _schedulerStartupFired = false;
            _schedulerState = enabled ? L10n.T("等待下次判定") : L10n.T("未启用");
            _rtcDue = null;
        }

        RaiseChanged();
        ArmRtcWakeTimer();
    }
    public void SetAutoRetry(bool enabled, int maxRetries, int delaySeconds)
    {
        lock (_gate)
        {
            Config.AutoRetryEnabled = enabled;
            Config.AutoRetryMax = Math.Clamp(maxRetries, 1, 20);
            Config.AutoRetryDelaySeconds = Math.Clamp(delaySeconds, 1, 3600);
            Config.Save();
        }

        RaiseChanged();
    }
    /// <summary>
    /// B13：保存全局代理模式（direct / system / manual）与手动地址、绕过列表。
    /// 返回归一化后的手动代理 URL（null 表示无效或不适用），供设置页显示提示。
    /// </summary>
    public string? SetProxy(string mode, string manualUrl, string bypass, string? pacUrl = null)
    {
        var parsedMode = ProxyModeExtensions.Parse(mode);
        var url = (manualUrl ?? "").Trim();
        var bypassList = (bypass ?? "").Trim();
        var normalized = SystemProxy.NormalizeProxyUrl(url);

        lock (_gate)
        {
            Config.ProxyMode = parsedMode.ToId();
            Config.ProxyUrl = url;
            Config.ProxyBypass = bypassList;
            if (pacUrl is not null)
            {
                Config.ProxyPacUrl = pacUrl.Trim();
            }

            Config.Save();
        }

        // 切到系统模式时强制重新探测，避免沿用旧的系统代理快照。
        if (parsedMode == ProxyMode.System)
        {
            SystemProxy.Invalidate();
        }

        GlobalProxy.Apply(Config);
        SiteTrust.Apply(Config);
        SiteFingerprintPolicy.Apply(Config);
        PublicTrackers.Apply(Config);
        // H15：目录表变化时重建监听（TorrentFolderWatcher 自身也会周期性重建）。
        if (Config.WatchDirectories.Count == 0)
        {
            _torrentWatcher?.Dispose();
            _torrentWatcher = null;
        }
        else
        {
            _torrentWatcher ??= new TorrentFolderWatcher(this, () => Config.WatchDirectories);
            _torrentWatcher.RebuildWatchers();
        }
        RaiseChanged();
        return parsedMode == ProxyMode.Manual ? normalized : null;
    }
    /// <summary>
    /// B13：保存出站绑定地址（本机 IP 或网卡名；空表示系统默认路由）。
    /// 返回 null 表示已应用，返回字符串表示输入无法解析（原配置保持不变）。
    /// </summary>
    public string? SetOutboundInterface(string value)
    {
        var raw = (value ?? "").Trim();
        var normalized = OutboundBinding.Normalize(raw);
        if (normalized.Length == 0 && raw.Length > 0)
        {
            return L10n.T("「{0}」不是本机地址，也不是已存在的网卡名", raw);
        }

        lock (_gate)
        {
            Config.OutboundInterface = normalized;
            Config.Save();
        }

        OutboundBinding.Apply(Config);
        RaiseChanged();
        return null;
    }
    /// <summary>
    /// G07：保存自定义 DNS。mode 为 system / doh / dot；endpoint 为空表示用默认端点。
    /// 返回 null 表示已应用，返回字符串表示输入不合法（原配置保持不变）。
    /// </summary>
    public string? SetDns(string mode, string endpoint, bool fallbackToSystem)
    {
        var normalizedMode = (mode ?? "system").Trim().ToLowerInvariant();
        if (normalizedMode is not ("system" or "doh" or "dot"))
        {
            return L10n.T("DNS 模式只能是 system / doh / dot");
        }

        var value = (endpoint ?? "").Trim();
        if (normalizedMode == "doh" && value.Length > 0 &&
            (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
             (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)))
        {
            return L10n.T("DoH 端点必须是 http(s):// 地址");
        }

        if (normalizedMode == "dot" && value.Contains("://", StringComparison.Ordinal))
        {
            return L10n.T("DoT 端点写成 host 或 host:853，不要带协议前缀");
        }

        lock (_gate)
        {
            Config.DnsMode = normalizedMode;
            Config.DnsEndpoint = value;
            Config.DnsFallbackToSystem = fallbackToSystem;
            Config.Save();
        }

        DnsRouting.Apply(Config);
        RaiseChanged();
        return null;
    }
    /// <summary>B14：保存镜像故障转移开关与单镜像超时（秒）。</summary>
    public void SetMirrorFailover(bool enabled, int attemptTimeoutSeconds)
    {
        lock (_gate)
        {
            Config.MirrorFailoverEnabled = enabled;
            Config.MirrorAttemptTimeoutSeconds = Math.Clamp(attemptTimeoutSeconds, 5, 600);
            Config.Save();
        }

        RaiseChanged();
    }

    /// <summary>F12：.torrent 链接是否作为普通文件下载（只影响新建任务）。</summary>
    public void SetSaveTorrentLinksAsFiles(bool enabled)
    {
        if (Config.SaveTorrentLinksAsFiles == enabled)
        {
            return;
        }

        lock (_gate)
        {
            Config.SaveTorrentLinksAsFiles = enabled;
            Config.Save();
        }

        RaiseChanged();
    }

    /// <summary>D14：进度窗口的自动打开与最小化启动。</summary>
    public void SetProgressWindowBehavior(bool openOnStart, bool startMinimized)
    {
        if (Config.OpenProgressWindowOnStart == openOnStart && Config.ProgressWindowStartMinimized == startMinimized)
        {
            return;
        }

        lock (_gate)
        {
            Config.OpenProgressWindowOnStart = openOnStart;
            Config.ProgressWindowStartMinimized = startMinimized;
            Config.Save();
        }

        RaiseChanged();
    }

    /// <summary>G09：站点直链解析开关（关闭后分享链接不再尝试换直链）。</summary>
    public void SetResolveSiteLinks(bool enabled)
    {
        if (Config.ResolveSiteLinks == enabled)
        {
            return;
        }

        lock (_gate)
        {
            Config.ResolveSiteLinks = enabled;
            Config.Save();
        }

        RaiseChanged();
    }
    public void SetWebhook(string url, string secret, bool onComplete, bool onError)
    {
        lock (_gate)
        {
            Config.WebhookUrl = (url ?? "").Trim();
            Config.WebhookSecret = secret ?? "";
            Config.WebhookOnComplete = onComplete;
            Config.WebhookOnError = onError;
            Config.Save();
        }

        RaiseChanged();
    }
    public void SetExternalTools(string? ytDlpPath, string? galleryDlPath)
    {
        lock (_gate)
        {
            Config.YtDlpPath = (ytDlpPath ?? "").Trim();
            Config.GalleryDlPath = (galleryDlPath ?? "").Trim();
            Config.Save();
        }

        RaiseChanged();
    }
    /// <summary>ipfs:// / ipns:// 重写用的 HTTP 网关；留空回退公共网关。</summary>
    public void SetIpfsGateway(string? gateway)
    {
        lock (_gate)
        {
            Config.IpfsGateway = (gateway ?? "").Trim();
            Config.Save();
        }

        RaiseChanged();
    }
    public void SetTheme(string themeId, string mode, double uiScale)
    {
        lock (_gate)
        {
            Config.ThemeId = string.IsNullOrWhiteSpace(themeId) ? "siphon" : themeId.Trim();
            Config.ThemeMode = mode is "light" or "dark" ? mode : "system";
            Config.UiScale = Math.Clamp(uiScale, 1.0, 2.0);
            Config.Save();
        }

        RaiseChanged();
        ThemeChanged?.Invoke(this, EventArgs.Empty);
    }
    /// <summary>E9：切换窗口材质（mica / acrylic / glass / solid），复用主题变更通知刷新窗口。</summary>
    public void SetMaterial(string material)
    {
        var normalized = string.IsNullOrWhiteSpace(material) ? "mica" : material.Trim().ToLowerInvariant();
        if (normalized is not ("mica" or "acrylic" or "glass" or "solid"))
        {
            normalized = "mica";
        }

        lock (_gate)
        {
            Config.Material = normalized;
            Config.Save();
        }

        RaiseChanged();
        ThemeChanged?.Invoke(this, EventArgs.Empty);
    }
    public void SetClickNLoad(bool enabled, string password)
    {
        lock (_gate)
        {
            Config.ClickNLoadEnabled = enabled;
            if (!string.IsNullOrWhiteSpace(password))
            {
                Config.ClickNLoadPassword = password.Trim();
            }

            Config.Save();
        }

        RaiseChanged();
    }
    /// <summary>发送一条测试事件；使用与正式事件相同的 SSRF 校验与签名逻辑。</summary>
    public async Task<WebhookResult> SendTestWebhookAsync(string? url = null, string? secret = null)
    {
        var sample = new DownloadTask
        {
            Name = L10n.T("Webhook 测试"),
            Source = "https://example.com/test.bin",
            Destination = Path.Combine(Config.DownloadDirectory, "test.bin"),
            State = DownloadState.Complete,
            Total = 1024,
            Downloaded = 1024,
            CompletedAt = DateTimeOffset.Now
        };

        var target = string.IsNullOrWhiteSpace(url) ? Config.WebhookUrl : url.Trim();
        return await _webhook.SendAsync(target, secret ?? Config.WebhookSecret, "test", sample)
            .ConfigureAwait(false);
    }
    public AutomationStatus GetAutomationStatus()
    {
        var idle = IdleMonitor.GetIdleTime();
        lock (_gate)
        {
            return new AutomationStatus
            {
                IdleLimitEnabled = Config.IdleLimitEnabled,
                IdleActive = _idleActive,
                IdleSeconds = Math.Round(idle.TotalSeconds, 1),
                IdleSpeedLimit = Config.IdleSpeedLimit,
                EffectiveSpeedLimitBytes = _effectiveLimitBytes,
                HourlyQuotaEnabled = Config.HourlyQuotaEnabled,
                HourlyQuota = Config.HourlyQuota,
                QuotaLimitBytes = SiphonConfig.ParseSpeedLimit(Config.HourlyQuota),
                QuotaUsedBytes = _quotaUsedBytes,
                QuotaHour = _quotaHour,
                QuotaExhausted = _quotaExhausted,
                QueueQuotas = BuildQueueQuotaStatus(),
                SchedulerEnabled = Config.SchedulerEnabled,
                SchedulerMode = Config.SchedulerMode,
                SchedulerState = _schedulerState,
                SchedulerNextEvent = NextSchedulerEvent(),
                RtcWakeArmed = _wakeTimer.IsArmed,
                RtcWakeState = _rtcState,
                AutoRetryEnabled = Config.AutoRetryEnabled,
                AutoRetryMax = Config.AutoRetryMax,
                AutoRetryDelaySeconds = Config.AutoRetryDelaySeconds,
                QueueRunning = Config.QueueRunning,
                WebhookUrl = Config.WebhookUrl,
                WebhookOnComplete = Config.WebhookOnComplete,
                WebhookOnError = Config.WebhookOnError
            };
        }
    }
    /// <summary>
    /// G14：设置单任务代理覆盖。空串或 <c>direct</c> 表示清空（跟随全局）；
    /// 返回 null 表示已保存，返回字符串表示地址无法识别。
    ///
    /// 已经在跑的任务不会被热切换（HttpClient 已建好），新代理从下一次启动/重试开始生效。
    /// </summary>
    public string? SetTaskProxy(Guid id, string? proxy)
    {
        var raw = (proxy ?? "").Trim();
        string? normalized = null;
        if (raw.Length > 0 &&
            !raw.Equals("direct", StringComparison.OrdinalIgnoreCase) &&
            !raw.Equals("none", StringComparison.OrdinalIgnoreCase) &&
            !raw.Equals("system", StringComparison.OrdinalIgnoreCase))
        {
            normalized = SystemProxy.NormalizeProxyUrl(raw);
            if (normalized is null)
            {
                return L10n.T("代理地址无法识别（示例：http://127.0.0.1:7890 / socks5://127.0.0.1:1080 / direct）");
            }
        }

        lock (_gate)
        {
            if (!_tasks.TryGetValue(id, out var task))
            {
                return L10n.T("任务不存在");
            }

            task.Proxy = normalized;
            _dirty = true;
        }

        SaveNow();
        RaiseChanged();
        return null;
    }
}
