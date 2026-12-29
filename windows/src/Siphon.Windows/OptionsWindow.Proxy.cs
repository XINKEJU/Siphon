using System.Text.Json.Nodes;
using System.Diagnostics;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Siphon.Core;
using Siphon.Windows.Controls;
using Siphon.Windows.Interop;
using Siphon.Windows.Services;
using Windows.Graphics;
using Windows.Storage.Pickers;
namespace Siphon.Windows;
public sealed partial class OptionsWindow : Window{
    private void BuildProxyPage()
    {
        AddHeader(L10n.T("代理与 DNS"),
            L10n.T("全局代理支持直连、系统代理与手动 HTTP / SOCKS5；规则按域名或 URL 覆盖全局，PAC 与 WPAD 会自动求值。") +
            L10n.T("所有设置写入 config.json，对之后添加的任务立即生效。"));

        var config = _manager.Config;
        var currentMode = ProxyModeExtensions.Parse(config.ProxyMode);

        // ---------------- 手动代理字段（模式为「手动」时可编辑） ----------------
        var manualType = new ComboBox { Width = 150 };
        manualType.Items.Add(new ComboBoxItem { Content = "HTTP / HTTPS", Tag = "http" });
        manualType.Items.Add(new ComboBoxItem { Content = "SOCKS5", Tag = "socks" });

        var hostBox = new TextBox { Width = 220, PlaceholderText = "127.0.0.1" };
        var portBox = new NumberBox
        {
            Width = 110,
            Minimum = 1,
            Maximum = 65535,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
            Value = 8080
        };
        var userBox = new TextBox { Width = 150, PlaceholderText = L10n.T("用户名（可选）") };
        var passBox = new PasswordBox { Width = 150, PlaceholderText = L10n.T("口令（可选）") };
        var bypassBox = new TextBox
        {
            Text = config.ProxyBypass,
            PlaceholderText = "<local>;*.internal.example.com;10.*"
        };

        var scheme = "http";
        var initialHost = "";
        var initialPort = 8080;
        var initialUser = "";
        var initialPass = "";
        if (Uri.TryCreate(config.ProxyUrl, UriKind.Absolute, out var savedProxy))
        {
            scheme = savedProxy.Scheme.StartsWith("socks", StringComparison.OrdinalIgnoreCase) ? "socks" : "http";
            initialHost = savedProxy.Host;
            if (!savedProxy.IsDefaultPort)
            {
                initialPort = savedProxy.Port;
            }

            if (!string.IsNullOrEmpty(savedProxy.UserInfo))
            {
                var split = savedProxy.UserInfo.IndexOf(':');
                initialUser = split < 0 ? savedProxy.UserInfo : savedProxy.UserInfo[..split];
                initialPass = split < 0 ? "" : savedProxy.UserInfo[(split + 1)..];
            }
        }

        manualType.SelectedIndex = scheme == "socks" ? 1 : 0;
        hostBox.Text = initialHost;
        portBox.Value = initialPort;
        userBox.Text = Uri.UnescapeDataString(initialUser);
        passBox.Password = Uri.UnescapeDataString(initialPass);

        var manualPanel = new StackPanel { Spacing = 10 };
        manualPanel.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Children =
            {
                Field(L10n.T("类型"), manualType),
                Field(L10n.T("主机"), hostBox),
                Field(L10n.T("端口"), portBox)
            }
        });
        manualPanel.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Children =
            {
                Field(L10n.T("用户名"), userBox, L10n.T("留空表示代理不需要认证")),
                Field(L10n.T("口令"), passBox)
            }
        });
        manualPanel.Children.Add(Field(L10n.T("绕过列表"), bypassBox,
            L10n.T("分号或逗号分隔；<local> 表示无点号的内网主机，支持 * 与 ? 通配符。对系统代理与手动代理都生效。")));

        // ---------------- 模式选择 ----------------
        var modeCombo = new ComboBox { Width = 260 };
        modeCombo.Items.Add(new ComboBoxItem { Content = L10n.T("直连（不使用代理）"), Tag = "direct" });
        modeCombo.Items.Add(new ComboBoxItem { Content = L10n.T("使用系统代理（含 PAC / WPAD）"), Tag = "system" });
        modeCombo.Items.Add(new ComboBoxItem { Content = L10n.T("手动代理（HTTP / SOCKS5）"), Tag = "manual" });
        modeCombo.Items.Add(new ComboBoxItem { Content = L10n.T("自定义 PAC 脚本（按 URL 求值）"), Tag = "pac" });
        modeCombo.SelectedIndex = currentMode switch
        {
            ProxyMode.System => 1,
            ProxyMode.Manual => 2,
            ProxyMode.Pac => 3,
            _ => 0
        };

        var pacPanel = new StackPanel { Spacing = 8 };
        var pacBox = new TextBox
        {
            Header = L10n.T("PAC 脚本 URL（http:// 或 https://）"),
            Text = _manager.Config.ProxyPacUrl,
            PlaceholderText = L10n.T("例如 http://internal.example.com/proxy.pac")
        };
        pacPanel.Children.Add(pacBox);

        var applyStatus = InfoLine("");
        void SyncManualEnabled()
        {
            var isManual = modeCombo.SelectedItem is ComboBoxItem { Tag: "manual" };
            manualPanel.Opacity = isManual ? 1 : 0.5;
            manualPanel.IsHitTestVisible = isManual;
            var isPac = modeCombo.SelectedItem is ComboBoxItem { Tag: "pac" };
            pacPanel.Opacity = isPac ? 1 : 0.5;
            pacPanel.IsHitTestVisible = isPac;
        }

        SyncManualEnabled();
        modeCombo.SelectionChanged += (_, _) => SyncManualEnabled();

        var apply = new Button { Content = L10n.T("应用代理设置"), HorizontalAlignment = HorizontalAlignment.Left };
        apply.Click += (_, _) =>
        {
            var modeId = modeCombo.SelectedItem is ComboBoxItem { Tag: string tag } ? tag : "direct";
            var manualUrl = "";
            if (modeId == "manual")
            {
                var typeId = manualType.SelectedItem is ComboBoxItem { Tag: string typeTag } ? typeTag : "http";
                var host = hostBox.Text.Trim();
                var port = double.IsNaN(portBox.Value) ? 0 : (int)portBox.Value;
                if (string.IsNullOrWhiteSpace(host) || port is <= 0 or > 65535)
                {
                    applyStatus.Text = L10n.T("手动代理需要填写主机与有效端口（1–65535）。");
                    return;
                }

                var auth = string.IsNullOrWhiteSpace(userBox.Text)
                    ? ""
                    : $"{Uri.EscapeDataString(userBox.Text.Trim())}:{Uri.EscapeDataString(passBox.Password)}@";
                manualUrl = $"{(typeId == "socks" ? "socks5" : "http")}://{auth}{host}:{port}";
            }

            if (modeId == "pac" && string.IsNullOrWhiteSpace(pacBox.Text.Trim()))
            {
                applyStatus.Text = L10n.T("PAC 模式需要填写脚本 URL。");
                return;
            }

            var normalized = _manager.SetProxy(modeId, manualUrl, bypassBox.Text, pacBox.Text);
            _settingsSaved?.Invoke();
            applyStatus.Text = modeId == "manual" && normalized is null
                ? L10n.T("已保存，但代理地址无法识别，请检查主机与端口。")
                : L10n.T("已保存到 config.json — ") + GlobalProxy.Current.Describe();
        };

        PagePanel.Children.Add(Card(
            Field(L10n.T("代理模式"), modeCombo),
            pacPanel,
            manualPanel,
            apply,
            applyStatus,
            InfoLine(L10n.T("「使用系统代理」读取 Windows「Internet 选项」的静态代理、PAC 脚本与 WPAD 自动探测，按目标 URL 求值。")),
            InfoLine(L10n.T("「自定义 PAC 脚本」每 10 分钟刷新脚本并按目标 URL 真实求值（Node.js 优先，缺失时用内置解释器）；") +
                     L10n.T("求值失败退化为直连并在日志记录 pac-error。")),
            InfoLine(L10n.T("SOCKS5 对 HTTP(S) 下载（多段 / 单流 / HLS / DASH 引擎）、curl 与 yt-dlp / gallery-dl 全部生效；") +
                     L10n.T("aria2 的 BT / 磁力 / Metalink 只支持 HTTP 代理，在 SOCKS5 模式下会明确报错而不是悄悄直连。")),
            InfoLine(L10n.T("代理认证（用户名/口令）会以 Proxy-Authorization 发送；HTTP 与 SOCKS5 都支持。"))));

        // ---------------- 系统代理探测 ----------------
        var detectStatus = InfoLine("");
        void RefreshDetect(bool force)
        {
            var info = SystemProxy.Detect(force);
            var lines = new List<string> { info.Summary };
            if (info.Enabled)
            {
                lines.Add(L10n.T("自动检测（WPAD）：{0}", info.AutoDetect ? L10n.T("是") : L10n.T("否")));
                lines.Add(L10n.T("PAC 脚本：{0}", string.IsNullOrWhiteSpace(info.AutoConfigUrl) ? L10n.T("无") : info.AutoConfigUrl));
                var normalized = SystemProxy.NormalizeProxyServer(info.ProxyServer);
                lines.Add(L10n.T("代理服务器：{0}", string.IsNullOrWhiteSpace(info.ProxyServer) ? L10n.T("无") : info.ProxyServer) +
                          (normalized is null ? "" : L10n.T("（归一化 {0}）", normalized)));
                lines.Add(L10n.T("绕过列表：{0}", string.IsNullOrWhiteSpace(info.Bypass) ? L10n.T("无") : info.Bypass));
            }

            if (info.Error is not null)
            {
                lines.Add(L10n.T("错误：") + info.Error);
            }

            lines.Add(L10n.T("来源：{0}；探测时间 {1:HH:mm:ss}", info.Source, DateTime.Now));
            detectStatus.Text = string.Join("\n", lines);
        }

        RefreshDetect(force: false);

        var refreshDetect = new Button { Content = L10n.T("重新探测") };
        refreshDetect.Click += (_, _) =>
        {
            SystemProxy.Invalidate();
            RefreshDetect(force: true);
        };

        var useDetected = new Button { Content = L10n.T("填入手动代理"), Margin = new Thickness(8, 0, 0, 0) };
        useDetected.Click += (_, _) =>
        {
            var info = SystemProxy.Detect(force: true);
            var normalized = SystemProxy.NormalizeProxyServer(info.ProxyServer);
            if (normalized is null)
            {
                detectStatus.Text = !string.IsNullOrWhiteSpace(info.AutoConfigUrl) || info.AutoDetect
                    ? L10n.T("系统使用 PAC / 自动检测，无法静态填入手动代理；请把模式设为「使用系统代理」。")
                    : L10n.T("系统没有可用的静态代理，请先在 Windows「Internet 选项」里配置。");
                return;
            }

            if (Uri.TryCreate(normalized, UriKind.Absolute, out var proxyUri))
            {
                manualType.SelectedIndex = proxyUri.Scheme.StartsWith("socks", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
                hostBox.Text = proxyUri.Host;
                portBox.Value = proxyUri.IsDefaultPort ? 8080 : proxyUri.Port;
                userBox.Text = "";
                passBox.Password = "";
                if (!string.IsNullOrWhiteSpace(info.Bypass))
                {
                    bypassBox.Text = info.Bypass;
                }

                modeCombo.SelectedIndex = 2;
                SyncManualEnabled();
                detectStatus.Text = L10n.T("已填入 {0}；点「应用代理设置」保存。", normalized);
            }
        };

        PagePanel.Children.Add(Card(
            detectStatus,
            new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children = { refreshDetect, useDetected }
            }));

        // ---------------- 按域名 / URL 的代理规则 ----------------
        var rulesPanel = new StackPanel { Spacing = 4 };
        var ruleStatus = InfoLine("");
        void RefreshRules()
        {
            rulesPanel.Children.Clear();
            IReadOnlyList<ProxyRule> rules;
            try
            {
                rules = ProxyRouter.Shared.Rules;
            }
            catch (Exception ex)
            {
                rulesPanel.Children.Add(InfoLine(L10n.T("读取 proxy-rules.json 失败：") + ex.Message));
                return;
            }

            if (rules.Count == 0)
            {
                rulesPanel.Children.Add(InfoLine(L10n.T("还没有规则；未命中的主机走上面的全局模式。")));
                return;
            }

            foreach (var rule in rules)
            {
                var target = rule.Kind == "direct"
                    ? L10n.T("直连")
                    : $"{rule.Kind.ToUpperInvariant()} {rule.Host}:{rule.Port}";
                var row = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    VerticalAlignment = VerticalAlignment.Center
                };
                row.Children.Add(new TextBlock
                {
                    Text = $"{rule.Pattern} → {target}",
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true
                });
                var remove = new Button { Content = L10n.T("删除"), FontSize = 12 };
                var pattern = rule.Pattern;
                remove.Click += (_, _) =>
                {
                    ProxyRouter.Shared.RemoveRule(pattern);
                    RefreshRules();
                    ruleStatus.Text = L10n.T("已删除规则 {0}。", pattern);
                };
                row.Children.Add(remove);
                rulesPanel.Children.Add(row);
            }
        }

        RefreshRules();

        var rulePattern = new TextBox { Width = 220, PlaceholderText = L10n.T("*.example.com 或 https://host/path") };
        var ruleKind = new ComboBox { Width = 110 };
        ruleKind.Items.Add(new ComboBoxItem { Content = "HTTP", Tag = "http" });
        ruleKind.Items.Add(new ComboBoxItem { Content = "SOCKS", Tag = "socks" });
        ruleKind.Items.Add(new ComboBoxItem { Content = L10n.T("直连"), Tag = "direct" });
        ruleKind.SelectedIndex = 0;
        var ruleHost = new TextBox { Width = 160, PlaceholderText = "127.0.0.1" };
        var rulePort = new NumberBox
        {
            Width = 100,
            Minimum = 1,
            Maximum = 65535,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
            Value = 8080
        };
        var addRule = new Button { Content = L10n.T("添加规则") };
        addRule.Click += (_, _) =>
        {
            var pattern = rulePattern.Text.Trim();
            if (string.IsNullOrWhiteSpace(pattern))
            {
                ruleStatus.Text = L10n.T("规则需要匹配模式（域名或 URL，支持 * 与 ?）。");
                return;
            }

            var kind = ruleKind.SelectedItem is ComboBoxItem { Tag: string kindTag } ? kindTag : "http";
            var host = kind == "direct" ? "" : ruleHost.Text.Trim();
            var port = kind == "direct" ? 0 : (int)(double.IsNaN(rulePort.Value) ? 0 : rulePort.Value);
            if (kind != "direct" && (string.IsNullOrWhiteSpace(host) || port is <= 0 or > 65535))
            {
                ruleStatus.Text = L10n.T("HTTP / SOCKS 规则需要主机与有效端口。");
                return;
            }

            try
            {
                ProxyRouter.Shared.AddRule(new ProxyRule(pattern, kind, host, port, 0));
                RefreshRules();
                ruleStatus.Text = L10n.T("已添加：{0} → {1}", pattern, kind == "direct" ? L10n.T("直连") : $"{kind.ToUpperInvariant()} {host}:{port}");
            }
            catch (Exception ex)
            {
                ruleStatus.Text = L10n.T("添加失败：") + ex.Message;
            }
        };

        PagePanel.Children.Add(Card(
            InfoLine(L10n.T("规则按优先级匹配完整 URL 或主机名；命中即覆盖全局代理，回环地址永远直连。规则保存在 proxy-rules.json。")),
            rulesPanel,
            new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 10,
                Children =
                {
                    Field(L10n.T("匹配"), rulePattern),
                    Field(L10n.T("类型"), ruleKind),
                    Field(L10n.T("主机"), ruleHost),
                    Field(L10n.T("端口"), rulePort)
                }
            },
            addRule,
            ruleStatus));

        // ---------------- 下载解析用的 DNS（G07） ----------------
        var routingMode = new ComboBox { Width = 170 };
        routingMode.Items.Add(new ComboBoxItem { Content = L10n.T("系统 DNS"), Tag = "system" });
        routingMode.Items.Add(new ComboBoxItem { Content = "DoH（HTTPS）", Tag = "doh" });
        routingMode.Items.Add(new ComboBoxItem { Content = "DoT（853）", Tag = "dot" });
        routingMode.SelectedIndex = _manager.Config.DnsMode switch
        {
            "doh" => 1,
            "dot" => 2,
            _ => 0
        };

        var routingEndpoint = new TextBox
        {
            Width = 300,
            Text = _manager.Config.DnsEndpoint,
            PlaceholderText = _manager.Config.DnsMode == "dot"
                ? DnsResolver.DefaultDotEndpoint
                : DnsResolver.DefaultDohEndpoint
        };

        var routingFallback = new ToggleSwitch
        {
            IsOn = _manager.Config.DnsFallbackToSystem,
            OnContent = L10n.T("失败回退系统 DNS"),
            OffContent = L10n.T("失败直接报错")
        };

        var routingStatus = InfoLine(DnsRouting.Describe());

        routingMode.SelectionChanged += (_, _) =>
        {
            routingEndpoint.PlaceholderText = routingMode.SelectedIndex == 2
                ? DnsResolver.DefaultDotEndpoint
                : DnsResolver.DefaultDohEndpoint;
        };

        var applyRouting = new Button
        {
            Content = L10n.T("保存并应用"),
            Style = (Style)Application.Current.Resources["AccentButtonStyle"]
        };
        applyRouting.Click += (_, _) =>
        {
            var mode = routingMode.SelectedItem is ComboBoxItem { Tag: string tag } ? tag : "system";
            var error = _manager.SetDns(mode, routingEndpoint.Text, routingFallback.IsOn);
            if (error is not null)
            {
                routingStatus.Text = error;
                return;
            }

            routingStatus.Text = DnsRouting.Describe();
            StatusText.Text = L10n.T("DNS 设置已应用：新建立的连接会按它解析");
        };

        PagePanel.Children.Add(Card(
            Field(L10n.T("下载使用的 DNS"), routingMode,
                L10n.T("非「系统 DNS」时，下载引擎在建立 TCP 前先按 DoH/DoT 解析 A/AAAA，再连 IP。")),
            Field("Endpoint", routingEndpoint, L10n.T("DoH 填 https:// 地址；DoT 填 host 或 host:853；留空用默认端点。")),
            routingFallback,
            applyRouting,
            routingStatus,
            InfoLine(L10n.T("解析结果缓存 5 分钟；回退开启时，自定义 DNS 解析失败会自动改用系统解析，不会让下载直接失败。"))));

        // ---------------- DNS 查询（DoH / DoT） ----------------
        var dnsName = new TextBox { Width = 220, PlaceholderText = "example.com" };
        var dnsType = new ComboBox { Width = 110 };
        dnsType.Items.Add("A（IPv4）");
        dnsType.Items.Add("AAAA（IPv6）");
        dnsType.SelectedIndex = 0;
        var dnsMode = new ComboBox { Width = 150 };
        dnsMode.Items.Add("DoH（HTTPS）");
        dnsMode.Items.Add("DoT（853）");
        dnsMode.SelectedIndex = 0;
        var dnsEndpoint = new TextBox
        {
            Width = 300,
            PlaceholderText = L10n.T("留空用默认：{0}", DnsResolver.DefaultDohEndpoint)
        };
        var dnsResult = InfoLine("");
        var dnsQuery = new Button { Content = L10n.T("查询") };

        dnsMode.SelectionChanged += (_, _) =>
        {
            dnsEndpoint.PlaceholderText = dnsMode.SelectedIndex == 1
                ? L10n.T("留空用默认：{0}", DnsResolver.DefaultDotEndpoint)
                : L10n.T("留空用默认：{0}", DnsResolver.DefaultDohEndpoint);
        };

        dnsQuery.Click += async (_, _) =>
        {
            var name = dnsName.Text.Trim();
            if (string.IsNullOrWhiteSpace(name))
            {
                dnsResult.Text = L10n.T("请输入域名。");
                return;
            }

            dnsQuery.IsEnabled = false;
            dnsResult.Text = L10n.T("查询中…");
            try
            {
                var type = dnsType.SelectedIndex == 1 ? DnsRecordType.AAAA : DnsRecordType.A;
                var mode = dnsMode.SelectedIndex == 1 ? DnsQueryMode.Dot : DnsQueryMode.Doh;
                var endpoint = string.IsNullOrWhiteSpace(dnsEndpoint.Text) ? null : dnsEndpoint.Text.Trim();
                var answer = await DnsResolver.QueryAsync(name, type, mode, endpoint);
                var lines = new List<string>
                {
                    L10n.T("{0}  {1}  共 {2} 条应答", name, type, answer.Answers.Count)
                };
                lines.AddRange(answer.Addresses.Count == 0
                    ? new[] { L10n.T("没有匹配的地址记录。") }
                    : answer.Addresses.Select(address => "• " + address));
                dnsResult.Text = string.Join("\n", lines);
            }
            catch (Exception ex)
            {
                dnsResult.Text = L10n.T("查询失败：") + ex.Message;
            }
            finally
            {
                dnsQuery.IsEnabled = true;
            }
        };

        PagePanel.Children.Add(Card(
            new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 10,
                Children =
                {
                    Field(L10n.T("域名"), dnsName),
                    Field(L10n.T("记录"), dnsType),
                    Field(L10n.T("协议"), dnsMode),
                    Field("Endpoint", dnsEndpoint)
                }
            },
            dnsQuery,
            dnsResult,
            InfoLine(L10n.T("DoH 走 RFC 8484 POST；DoT 走 853 端口 TLS。这条只用于诊断与连通性验证，上面那张卡才是真正生效的解析设置。"))));

        // ---------------- 出站网卡绑定（B13） ----------------
        var bindBox = new ComboBox { Width = 420 };
        bindBox.Items.Add(new ComboBoxItem
        {
            Content = L10n.T("系统默认路由（由操作系统选网卡）"),
            Tag = ""
        });

        var interfaces = OutboundBinding.ListInterfaces();
        foreach (var nic in interfaces)
        {
            bindBox.Items.Add(new ComboBoxItem
            {
                Content = $"{nic.Name} · {nic.Address}（{nic.Family}{(nic.IsUp ? "" : L10n.T("，未连接"))}）",
                Tag = nic.Address
            });
        }

        var currentBind = OutboundBinding.Configured;
        bindBox.SelectedIndex = 0;
        if (currentBind.Length > 0)
        {
            for (var i = 1; i < bindBox.Items.Count; i++)
            {
                if (bindBox.Items[i] is ComboBoxItem { Tag: string tag } &&
                    string.Equals(tag, currentBind, StringComparison.OrdinalIgnoreCase))
                {
                    bindBox.SelectedIndex = i;
                    break;
                }
            }
        }

        var bindStatus = InfoLine(OutboundBinding.Describe());
        var probeTarget = new TextBox { Width = 190, Text = "www.microsoft.com:443" };
        var bindApply = new Button { Content = L10n.T("应用绑定") };
        var bindProbe = new Button { Content = L10n.T("自检") };

        bindApply.Click += (_, _) =>
        {
            var value = bindBox.SelectedItem is ComboBoxItem { Tag: string tag } ? tag : "";
            var error = _manager.SetOutboundInterface(value);
            bindStatus.Text = error ?? OutboundBinding.Describe();
            StatusText.Text = error is null
                ? (value.Length == 0 ? L10n.T("已恢复系统默认路由") : L10n.T("已绑定出站地址 {0}", OutboundBinding.Address))
                : error;
        };

        bindProbe.Click += async (_, _) =>
        {
            var raw = probeTarget.Text.Trim();
            var host = raw;
            var port = 443;
            var separator = raw.LastIndexOf(':');
            if (separator > 0 &&
                int.TryParse(raw[(separator + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPort))
            {
                host = raw[..separator];
                port = parsedPort;
            }

            if (host.Length == 0 || port is <= 0 or > 65535)
            {
                bindStatus.Text = L10n.T("目标格式应为 host:port，例如 www.microsoft.com:443");
                return;
            }

            bindProbe.IsEnabled = false;
            bindStatus.Text = L10n.T("自检中…");
            try
            {
                var probe = await OutboundBinding.ProbeAsync(host, port, CancellationToken.None);
                bindStatus.Text = probe.Success
                    ? L10n.T("自检成功：{0} 使用本地端点 {1}（{2:0} ms）", probe.Target, probe.LocalEndPoint, probe.ElapsedMs)
                    : L10n.T("自检失败：{0}", probe.Error);
                bindStatus.Text += "\n" + OutboundBinding.Describe();
            }
            finally
            {
                bindProbe.IsEnabled = true;
            }
        };

        var nicPanel = new StackPanel { Spacing = 3 };
        try
        {
            foreach (var nic in NetworkInterfaces.Enumerate())
            {
                var addresses = nic.Addresses.Count == 0 ? L10n.T("无地址") : string.Join(", ", nic.Addresses);
                nicPanel.Children.Add(InfoLine(
                    $"• {nic.Name}（{nic.Description}）— {nic.Status}" + (nic.IsLoopback ? L10n.T("，回环") : "") + $"；{addresses}"));
            }
        }
        catch (Exception ex)
        {
            nicPanel.Children.Add(InfoLine(L10n.T("枚举网卡失败：") + ex.Message));
        }

        var bindRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        bindRow.Children.Add(bindBox);
        bindRow.Children.Add(bindApply);
        bindRow.Children.Add(probeTarget);
        bindRow.Children.Add(bindProbe);

        PagePanel.Children.Add(Card(
            bindRow,
            bindStatus,
            InfoLine(L10n.T("绑定的是一次连接的源地址：多段/单流/流式引擎、aria2（--interface）、curl（--interface）、")
                     + L10n.T("yt-dlp（--source-address）都会带上它；回环与内网同样遵守。")
                     + L10n.T("未绑定时完全走系统默认路由，行为与旧版本一致。")),
            nicPanel));

        // ---------------- 主机健康度与镜像故障转移（B14） ----------------
        var mirrorToggle = new ToggleSwitch
        {
            Header = L10n.T("多镜像故障转移"),
            IsOn = _manager.Config.MirrorFailoverEnabled,
            OnContent = L10n.T("开启"),
            OffContent = L10n.T("关闭")
        };
        var mirrorTimeout = new TextBox
        {
            Width = 90,
            Text = _manager.Config.MirrorAttemptTimeoutSeconds.ToString(CultureInfo.InvariantCulture)
        };
        var mirrorApply = new Button { Content = L10n.T("保存镜像策略") };
        var mirrorStatus = InfoLine("");
        var healthPanel = new StackPanel { Spacing = 2 };
        var healthSummary = InfoLine("");
        var healthRefresh = new Button { Content = L10n.T("刷新健康度") };
        var healthReset = new Button { Content = L10n.T("重置全部") };

        void RefreshHealth()
        {
            healthPanel.Children.Clear();
            IReadOnlyList<HostHealthSnapshot> hosts;
            try
            {
                hosts = HostHealthStore.Shared.List();
            }
            catch (Exception ex)
            {
                healthPanel.Children.Add(InfoLine(L10n.T("读取健康度失败：") + ex.Message));
                healthSummary.Text = "";
                return;
            }

            if (hosts.Count == 0)
            {
                healthPanel.Children.Add(InfoLine(L10n.T("还没有真实传输记录。任务下载成功或失败后，这里会出现按主机聚合的速度与错误率。")));
                healthSummary.Text = L10n.T("0 个主机");
                return;
            }

            foreach (var host in hosts
                         .OrderByDescending(h => h.Successes + h.Failures)
                         .Take(12))
            {
                var flag = host.InCooldown ? L10n.T("· 冷却中") : "";
                healthPanel.Children.Add(InfoLine(
                    L10n.T("• {0} — 成功 {1} / 失败 {2}", host.Host, host.Successes, host.Failures)
                    + L10n.T("，错误率 {0:0.0}%", host.ErrorRate * 100)
                    + L10n.T("，平均 {0}/s {1}", TaskNaming.FormatBytes((long)host.EwmaBytesPerSecond), flag)
                    + (string.IsNullOrWhiteSpace(host.LastError) ? "" : "\n  " + L10n.T("最近错误：{0}", host.LastError))));
            }

            healthSummary.Text = L10n.T("{0} 个主机", hosts.Count)
                                 + (hosts.Any(h => h.InCooldown) ? L10n.T("，部分处于冷却") : "");
        }

        healthRefresh.Click += (_, _) => RefreshHealth();
        healthReset.Click += (_, _) =>
        {
            HostHealthStore.Shared.Reset(null);
            RefreshHealth();
            StatusText.Text = L10n.T("已重置主机健康度与冷却状态");
        };
        mirrorApply.Click += (_, _) =>
        {
            var seconds = int.TryParse(mirrorTimeout.Text.Trim(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var parsed) ? parsed : 30;
            _manager.SetMirrorFailover(mirrorToggle.IsOn, seconds);
            mirrorTimeout.Text = _manager.Config.MirrorAttemptTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
            mirrorStatus.Text = _manager.Config.MirrorFailoverEnabled
                ? L10n.T("已保存：故障转移开启，单镜像超时 {0}s", _manager.Config.MirrorAttemptTimeoutSeconds)
                : L10n.T("已保存：故障转移关闭（有镜像的任务也会直接用主地址）");
        };

        RefreshHealth();

        var mirrorRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        mirrorRow.Children.Add(Field(L10n.T("单镜像超时（秒）"), mirrorTimeout));
        mirrorRow.Children.Add(mirrorApply);

        var healthRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        healthRow.Children.Add(healthRefresh);
        healthRow.Children.Add(healthReset);

        PagePanel.Children.Add(Card(
            mirrorToggle,
            mirrorRow,
            mirrorStatus,
            InfoLine(L10n.T("有镜像的任务（本地接口 /add 的 mirrors 或 CLI --mirror）会按主机健康度排序后逐个尝试，")
                     + L10n.T("单个镜像超时或报错就换下一个；全部失败才把最后一次的真实错误交给调度器。")),
            healthRow,
            healthSummary,
            healthPanel));

        // ---------------- E23：站点规则 ----------------
        var siteRulePanel = new StackPanel { Spacing = 4 };
        var ruleSite = new TextBox { Width = 150, Height = 30, PlaceholderText = L10n.T("站点后缀，如 github.com") };
        var ruleUa = new TextBox { Width = 180, Height = 30, PlaceholderText = L10n.T("User-Agent（可空）") };
        var ruleHeaders = new TextBox { Width = 200, Height = 30, PlaceholderText = L10n.T("请求头，K: V; K: V") };
        var ruleProxy = new TextBox { Width = 140, Height = 30, PlaceholderText = L10n.T("代理（可空，跟随全局）") };

        static Dictionary<string, string> ParseHeaderList(string text) =>
            text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(part => (part.IndexOf(':') is > 0 and var at
                    ? (part[..at].Trim(), part[(at + 1)..].Trim())
                    : (part.Trim(), "")))
                .Where(pair => pair.Item1.Length > 0)
                .ToDictionary(pair => pair.Item1, pair => pair.Item2, StringComparer.OrdinalIgnoreCase);

        void RebuildSiteRules()
        {
            siteRulePanel.Children.Clear();
            if (config.SiteRules.Count == 0)
            {
                siteRulePanel.Children.Add(InfoLine(L10n.T("还没有站点规则。")));
                return;
            }

            for (var index = 0; index < config.SiteRules.Count; index++)
            {
                var rule = config.SiteRules[index];
                var ruleIndex = index;
                var siteBox = new TextBox { Text = rule.Site, Width = 150, Height = 30 };
                var uaBox = new TextBox { Text = rule.UserAgent, Width = 180, Height = 30 };
                var headerBox = new TextBox
                {
                    Text = string.Join("; ", rule.Headers.Select(kv => $"{kv.Key}: {kv.Value}")),
                    Width = 200,
                    Height = 30
                };
                var proxyBox = new TextBox { Text = rule.Proxy, Width = 140, Height = 30 };

                void SaveRule()
                {
                    rule.Site = siteBox.Text.Trim();
                    rule.UserAgent = uaBox.Text.Trim();
                    rule.Headers = ParseHeaderList(headerBox.Text);
                    rule.Proxy = proxyBox.Text.Trim();
                    SaveConfig();
                }

                siteBox.LostFocus += (_, _) => SaveRule();
                uaBox.LostFocus += (_, _) => SaveRule();
                headerBox.LostFocus += (_, _) => SaveRule();
                proxyBox.LostFocus += (_, _) => SaveRule();

                var del = new Button { Content = L10n.T("删除") };
                del.Click += (_, _) =>
                {
                    config.SiteRules.RemoveAt(ruleIndex);
                    SaveConfig();
                    RebuildSiteRules();
                };

                var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                line.Children.Add(siteBox);
                line.Children.Add(uaBox);
                line.Children.Add(headerBox);
                line.Children.Add(proxyBox);
                line.Children.Add(del);
                siteRulePanel.Children.Add(line);
            }
        }

        var addSiteRule = new Button
        {
            Content = L10n.T("添加规则"),
            Style = (Style)Application.Current.Resources["AccentButtonStyle"]
        };
        addSiteRule.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(ruleSite.Text.Trim()))
            {
                StatusText.Text = L10n.T("添加失败：需要站点后缀");
                return;
            }

            config.SiteRules.Add(new SiteRule
            {
                Site = ruleSite.Text.Trim(),
                UserAgent = ruleUa.Text.Trim(),
                Headers = ParseHeaderList(ruleHeaders.Text),
                Proxy = ruleProxy.Text.Trim()
            });
            SaveConfig();
            RebuildSiteRules();
            ruleSite.Text = "";
            ruleUa.Text = "";
            ruleHeaders.Text = "";
            ruleProxy.Text = "";
            StatusText.Text = L10n.T("站点规则已保存；之后添加的任务会自动套用。");
        };

        RebuildSiteRules();
        PagePanel.Children.Add(Card(
            InfoLine(L10n.T("站点规则（E23）：命中的站点按规则补 User-Agent / 请求头 / 代理；任务自己的值优先。")),
            new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children = { ruleSite, ruleUa, ruleHeaders, ruleProxy, addSiteRule }
            },
            siteRulePanel));

        // ---------------- E22：站点自有证书 ----------------
        var certPanel = new StackPanel { Spacing = 4 };
        var certHost = new TextBox { Width = 200, Height = 30, PlaceholderText = L10n.T("站点，如 nas.corp.local") };
        var certThumb = new TextBox { Width = 340, Height = 30, PlaceholderText = L10n.T("SHA-256 指纹（留空=信任该站任意证书）") };

        void RebuildCerts()
        {
            certPanel.Children.Clear();
            if (config.SiteTrustedCertificates.Count == 0)
            {
                certPanel.Children.Add(InfoLine(L10n.T("还没有受信任的站点证书。")));
                return;
            }

            foreach (var host in config.SiteTrustedCertificates.Keys.OrderBy(key => key, StringComparer.OrdinalIgnoreCase).ToList())
            {
                var thumbBox = new TextBox
                {
                    Text = config.SiteTrustedCertificates[host],
                    Width = 360,
                    Height = 30
                };
                var hostLabel = new TextBlock { Text = host, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
                thumbBox.LostFocus += (_, _) =>
                {
                    config.SiteTrustedCertificates[host] = thumbBox.Text.Trim();
                    SaveConfig();
                };
                var del = new Button { Content = L10n.T("删除") };
                del.Click += (_, _) =>
                {
                    config.SiteTrustedCertificates.Remove(host);
                    SaveConfig();
                    RebuildCerts();
                };
                var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                line.Children.Add(hostLabel);
                line.Children.Add(thumbBox);
                line.Children.Add(del);
                certPanel.Children.Add(line);
            }
        }

        var addCert = new Button
        {
            Content = L10n.T("信任站点"),
            Style = (Style)Application.Current.Resources["AccentButtonStyle"]
        };
        addCert.Click += (_, _) =>
        {
            var host = certHost.Text.Trim().TrimEnd('.').ToLowerInvariant();
            if (host.Length == 0)
            {
                StatusText.Text = L10n.T("添加失败：需要站点域名");
                return;
            }

            config.SiteTrustedCertificates[host] = certThumb.Text.Trim();
            SaveConfig();
            RebuildCerts();
            certHost.Text = "";
            certThumb.Text = "";
            StatusText.Text = L10n.T("已信任站点证书：{0}（之后添加的 http(s) 任务即生效）", host);
        };

        RebuildCerts();
        PagePanel.Children.Add(Card(
            InfoLine(L10n.T("站点自有证书（E22）：自签 / 私有 CA 的站点记入这里，原生 HTTP 引擎对命中站点放行 TLS 校验。")),
            new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children = { certHost, certThumb, addCert }
            },
            certPanel));

        // ---------------- G6：站点级 TLS 指纹 ----------------
        var fpPanel = new StackPanel { Spacing = 4 };
        var fpSite = new TextBox { Width = 200, Height = 30, PlaceholderText = L10n.T("站点，如 example.com") };
        var fpTarget = new TextBox { Width = 220, Height = 30, PlaceholderText = L10n.T("impersonate 目标（留空=默认）") };

        void RebuildFingerprints()
        {
            fpPanel.Children.Clear();
            if (config.SiteFingerprints.Count == 0)
            {
                fpPanel.Children.Add(InfoLine(L10n.T("还没有指纹站点。命中的站点直接走浏览器指纹通道下载。")));
                return;
            }

            for (var index = 0; index < config.SiteFingerprints.Count; index++)
            {
                var raw = config.SiteFingerprints[index];
                var eq = raw.IndexOf('=');
                var site = eq >= 0 ? raw[..eq] : raw;
                var target = eq >= 0 ? raw[(eq + 1)..] : "";
                var siteIndex = index;

                var siteBox = new TextBox { Text = site, Width = 200, Height = 30 };
                var targetBox = new TextBox { Text = target, Width = 220, Height = 30 };
                var del = new Button { Content = L10n.T("删除") };
                del.Click += (_, _) =>
                {
                    config.SiteFingerprints.RemoveAt(siteIndex);
                    SiteFingerprintPolicy.Apply(config);
                    SaveConfig();
                    RebuildFingerprints();
                };
                var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                line.Children.Add(siteBox);
                line.Children.Add(targetBox);
                line.Children.Add(del);
                fpPanel.Children.Add(line);
            }
        }

        var addFingerprint = new Button
        {
            Content = L10n.T("添加指纹站点"),
            Style = (Style)Application.Current.Resources["AccentButtonStyle"]
        };
        addFingerprint.Click += (_, _) =>
        {
            var site = fpSite.Text.Trim().ToLowerInvariant();
            if (site.Length == 0)
            {
                StatusText.Text = L10n.T("添加失败：需要站点域名");
                return;
            }

            config.SiteFingerprints.Add(
                site + (fpTarget.Text.Trim().Length > 0 ? "=" + fpTarget.Text.Trim() : ""));
            SiteFingerprintPolicy.Apply(config);
            SaveConfig();
            RebuildFingerprints();
            fpSite.Text = "";
            fpTarget.Text = "";
            StatusText.Text = L10n.T("已保存指纹站点：{0}（http(s) 任务从此直接走浏览器指纹通道）", site);
        };

        RebuildFingerprints();
        PagePanel.Children.Add(Card(
            InfoLine(L10n.T("站点级 TLS 指纹（G6）：反复被 403/429 拦截的站点记入这里，下载从第一跑就带浏览器指纹（需本机 yt-dlp）。")),
            new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children = { fpSite, fpTarget, addFingerprint }
            },
            fpPanel));

        // ---------------- G4：GitHub / HuggingFace 加速 ----------------
        var githubToggle = new CheckBox
        {
            Content = L10n.T("GitHub / HuggingFace 镜像加速"),
            IsChecked = config.GitHubAccelerate
        };
        var githubMirrors = new TextBox
        {
            Height = 96,
            Width = 560,
            AcceptsReturn = true,
            Text = string.Join("\n", config.GitHubMirrors),
            PlaceholderText = L10n.T("每行一个镜像前缀（以 / 结尾）；留空用内置默认清单")
        };
        var githubApply = new Button { Content = L10n.T("保存加速设置") };
        githubApply.Click += (_, _) =>
        {
            var mirrors = githubMirrors.Text
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
            _manager.SetGitHubAccelerate(githubToggle.IsChecked == true, mirrors);
            StatusText.Text = L10n.T("加速设置已保存；命中 GitHub/HF 的任务将按镜像竞速选路，全部失败回落原站。");
        };

        PagePanel.Children.Add(Card(
            InfoLine(L10n.T("GitHub / HF 加速（G4）：release / raw / codeload / LFS 链接按镜像清单频闪竞速选路，结果缓存 10 分钟；")
                     + L10n.T("默认关闭——镜像由第三方运营，仅在你信任的清单上开启。")),
            new StackPanel
            {
                Spacing = 8,
                Children = { githubToggle, githubMirrors, githubApply }
            }));
    }

    // ------------------------------------------------------------------
    // 12. 高级
    // ------------------------------------------------------------------
}
