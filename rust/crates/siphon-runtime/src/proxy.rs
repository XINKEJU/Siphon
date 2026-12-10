//! 代理路由器：把 [`siphon_protocols::proxy`] 的纯决策接到真实网络上。
//!
//! 三件事：
//!
//! 1. **持有配置** —— 手动代理优先，其次系统代理（由 [`crate::system_proxy`] 发现）。
//!    配置可热改（设置页），因此内部是 `RwLock`。
//! 2. **给出 `ureq::Agent`** —— 按代理串缓存。`Agent` 的构造含 TLS 上下文，
//!    每次请求新建会很贵；而代理的种类在实际使用中只有一两个。
//! 3. **给出子进程环境** —— curl / yt-dlp / gallery-dl / scp / rsync 只认
//!    `HTTP_PROXY` 这类环境变量，见 [`ProxySettings::environment`]。
//!
//! # 为什么按「URL」而不是「主机」要 `Agent`
//!
//! `NO_PROXY` 的条目可以带端口（`h:8443`），所以决策输入必须是 `host + port`；
//! 但调用方手里通常就是一个 URL 字符串。两者之间只差一次 scheme 默认端口的
//! 补全，[`ProxySettings::route_for`] 负责。

use std::collections::HashMap;
use std::sync::{Arc, Mutex, RwLock};
use std::time::Duration;

use siphon_protocols::proxy::{ProxyRoute, ProxySettings};

/// 连接/读超时。与 [`crate::fetch::HttpFetcher`] 的默认值一致。
const CONNECT_TIMEOUT: Duration = Duration::from_secs(10);
const READ_TIMEOUT: Duration = Duration::from_secs(20);
const WRITE_TIMEOUT: Duration = Duration::from_secs(20);

/// 代理路由器。可被多个引擎共享（`Arc<ProxyRouter>`）。
pub struct ProxyRouter {
    settings: RwLock<ProxySettings>,
    /// 代理串（`""` = 直连）→ Agent。代理种类实际很少，不设上限也不淘汰。
    agents: Mutex<HashMap<String, ureq::Agent>>,
}

impl Default for ProxyRouter {
    fn default() -> Self {
        Self::disabled()
    }
}

impl std::fmt::Debug for ProxyRouter {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        // `ureq::Agent` 不实现 Debug，也不值得打出来。
        let settings = self.settings();
        f.debug_struct("ProxyRouter")
            .field("manual", &settings.manual.is_some())
            .field("use_system", &settings.use_system)
            .field("system_proxy", &settings.system_proxy.is_some())
            .field("pac_unevaluated", &settings.pac_unevaluated())
            .finish()
    }
}

impl ProxyRouter {
    /// 全部直连。**默认值**：与 Swift 版「PAC 默认关闭」一致，也避免在
    /// 无系统代理的环境里多一次子进程调用。
    pub fn disabled() -> Self {
        Self::new(ProxySettings::disabled())
    }

    pub fn new(settings: ProxySettings) -> Self {
        Self {
            settings: RwLock::new(settings),
            agents: Mutex::new(HashMap::new()),
        }
    }

    /// 读环境变量并**可选**叠加系统代理。
    ///
    /// `use_system` 为真时才去读 `scutil` / 注册表（可能起子进程、可能慢）。
    /// 环境变量总是先读；检出的是环境变量时按**手动代理**处理（显式指定，
    /// 优先级最高），检出的是系统设置时按 `system_proxy` 处理（可在设置页关掉）。
    pub fn discover(use_system: bool) -> Self {
        let found = crate::system_proxy::discover(use_system);
        let settings = if found.source == "env" {
            ProxySettings {
                manual: found.proxy,
                no_proxy: found.no_proxy,
                ..ProxySettings::default()
            }
        } else {
            ProxySettings {
                manual: None,
                use_system,
                system_proxy: found.proxy,
                pac_url: found.pac_url,
                no_proxy: found.no_proxy,
            }
        };
        Self::new(settings)
    }

    pub fn settings(&self) -> ProxySettings {
        self.settings.read().map(|s| s.clone()).unwrap_or_default()
    }

    /// 热替换整份配置（设置页保存时调用）。**已建好的 Agent 不重建** ——
    /// 它们在下次取用时按新的代理串自然落到新的缓存项。
    pub fn set_settings(&self, settings: ProxySettings) {
        if let Ok(mut slot) = self.settings.write() {
            *slot = settings;
        }
    }

    /// 只改手动代理，保留系统代理与旁路。
    pub fn set_manual(&self, manual: Option<siphon_protocols::proxy::ManualProxy>) {
        if let Ok(mut slot) = self.settings.write() {
            slot.manual = manual;
        }
    }

    /// 某 URL 的路由决策。
    pub fn route_for(&self, url: &str) -> ProxyRoute {
        self.settings().route_for(url)
    }

    /// 某 URL 的代理串（含认证）。
    pub fn proxy_url_for(&self, url: &str) -> Option<String> {
        self.settings().proxy_url_for(url)
    }

    /// 子进程环境（curl / yt-dlp / gallery-dl / scp / rsync 共用）。
    pub fn environment(&self, url: &str) -> Vec<(String, String)> {
        self.settings().environment(url)
    }

    /// 「系统配了 PAC 但我们不求值」——供 `/rules` 如实上报。
    pub fn pac_unevaluated(&self) -> bool {
        self.settings().pac_unevaluated()
    }

    /// 按 URL 取一个 `ureq::Agent`（带默认超时，已套用该 URL 的代理）。
    ///
    /// 同一代理串共享同一个 Agent：ureq 的 Agent 内含连接池，复用才有意义。
    pub fn agent_for(&self, url: &str) -> ureq::Agent {
        let proxy = self.proxy_url_for(url);
        self.agent_with_proxy(proxy.as_deref())
    }

    /// 按代理串（`None` = 直连）取 Agent。
    pub fn agent_with_proxy(&self, proxy: Option<&str>) -> ureq::Agent {
        let key = proxy.unwrap_or("").to_string();
        if let Ok(cache) = self.agents.lock()
            && let Some(agent) = cache.get(&key)
        {
            return agent.clone();
        }
        let agent = build_agent(proxy);
        if let Ok(mut cache) = self.agents.lock() {
            // 双检：并发首次取用时后写者覆盖前者，两者等价，无所谓。
            cache.insert(key, agent.clone());
        }
        agent
    }

    /// 已有缓存项的条数（测试用）。
    pub fn cached_agents(&self) -> usize {
        self.agents.lock().map(|c| c.len()).unwrap_or(0)
    }
}

/// 建一个 Agent。代理串无效时**退回直连**而不是报错：用户填错代理不该让
/// 所有下载都失败，而且配置校验在 `ManualProxy::is_valid` 那一层已经做过。
fn build_agent(proxy: Option<&str>) -> ureq::Agent {
    build_agent_with(proxy, CONNECT_TIMEOUT, READ_TIMEOUT, WRITE_TIMEOUT)
}

/// 同上，可指定超时（探测要比抓取更急，见 [`crate::HttpProbe`]）。
pub fn build_agent_with(
    proxy: Option<&str>,
    connect: Duration,
    read: Duration,
    write: Duration,
) -> ureq::Agent {
    let mut builder = ureq::AgentBuilder::new()
        .timeout_connect(connect)
        .timeout_read(read)
        .timeout_write(write);
    if let Some(text) = proxy
        && let Ok(parsed) = ureq::Proxy::new(text)
    {
        builder = builder.proxy(parsed);
    }
    builder.build()
}

/// 共享句柄（引擎、抓取器、探测器都持有它）。
pub type SharedProxy = Arc<ProxyRouter>;

#[cfg(test)]
mod tests {
    use super::*;
    use siphon_protocols::proxy::{ManualProxy, ProxyKind};

    #[test]
    fn disabled_router_is_always_direct() {
        let router = ProxyRouter::disabled();
        assert!(router.route_for("https://example.com/a").is_direct());
        assert!(router.proxy_url_for("https://example.com/a").is_none());
        assert!(!router.pac_unevaluated());
    }

    #[test]
    fn a_manual_proxy_applies_to_remote_hosts_only() {
        let router = ProxyRouter::new(ProxySettings::with_manual(ManualProxy::new(
            ProxyKind::Http,
            "corp",
            3128,
        )));
        assert_eq!(
            router.proxy_url_for("https://example.com/a").as_deref(),
            Some("http://corp:3128")
        );
        assert!(
            router
                .proxy_url_for("http://127.0.0.1:18801/ping")
                .is_none()
        );
    }

    #[test]
    fn agents_are_cached_per_proxy_string() {
        let router = ProxyRouter::disabled();
        let direct = router.agent_for("https://a.example/1");
        let direct_again = router.agent_for("https://b.example/2");
        // 同一个直连 Agent：两次取用不该新建。
        assert_eq!(router.cached_agents(), 1);
        let _ = (direct, direct_again);

        router.set_manual(Some(ManualProxy::new(ProxyKind::Http, "corp", 3128)));
        let _proxied = router.agent_for("https://c.example/3");
        assert_eq!(router.cached_agents(), 2);
    }

    #[test]
    fn a_broken_proxy_string_falls_back_to_a_direct_agent() {
        // 用户填了畸形串：不 panic、不报错，Agent 仍然可用（直连）。
        let agent = build_agent(Some("::::"));
        let _ = agent;
    }

    #[test]
    fn settings_can_be_replaced_while_running() {
        let router = ProxyRouter::disabled();
        assert!(router.route_for("https://x.example/").is_direct());
        router.set_settings(ProxySettings::with_manual(ManualProxy::new(
            ProxyKind::Socks5,
            "127.0.0.1",
            1080,
        )));
        assert_eq!(
            router.route_for("https://x.example/").endpoint(),
            Some(("127.0.0.1", 1080))
        );
    }

    #[test]
    fn subprocess_environment_reflects_the_decision() {
        let router = ProxyRouter::new(ProxySettings::with_manual(ManualProxy::new(
            ProxyKind::Http,
            "corp",
            3128,
        )));
        let env = router.environment("https://example.com/a");
        assert!(
            env.iter()
                .any(|(k, v)| k == "HTTPS_PROXY" && v == "http://corp:3128")
        );
        let local = router.environment("http://localhost:18801/ping");
        assert!(
            local.iter().any(|(k, v)| k == "NO_PROXY" && v == "*"),
            "{local:?}"
        );
    }
}
