//! `add_url`：预解析（站点适配器 / 播放列表）→ 命名与落点 → 入表 → 调度。
//!
//! 用可编排的假引擎 + 内存 fetcher：测的是**编排**（谁被建出来、名字与落点怎么
//! 定、失败会不会留下半条任务），真网络与真传输由各引擎/协议层自己的测试覆盖。

use std::collections::BTreeMap;
use std::fs;
use std::sync::{Arc, Mutex};
use std::thread;

use siphon_core::engine::{
    Capabilities, DownloadEngine, EngineError, EngineHandle, EngineOutcome, EngineProgress,
    EngineRegistry, EngineSink, EngineTask,
};
use siphon_core::model::DownloadProtocol;
use siphon_protocols::{FetchError, Fetcher, Uri};
use siphon_runtime::{DownloadManager, HttpFetcher, ManagerConfig, ManagerError};
use tempfile::TempDir;

// ---------------------------------------------------------------- 假件

/// 按 URL 返回预置页面；未预置的 URL 一律 404。
struct MapFetcher(Mutex<BTreeMap<String, String>>);

impl MapFetcher {
    fn new(pairs: &[(&str, &str)]) -> Arc<Self> {
        Arc::new(Self(Mutex::new(
            pairs
                .iter()
                .map(|(k, v)| (k.to_string(), v.to_string()))
                .collect(),
        )))
    }
}

impl Fetcher for MapFetcher {
    fn fetch_text(&self, url: &Uri, _headers: &[(String, String)]) -> Result<String, FetchError> {
        self.0
            .lock()
            .unwrap()
            .get(&url.to_string())
            .cloned()
            .ok_or(FetchError::Status(404))
    }
}

/// 提交即报完成的引擎：验证「加任务」确实走到了调度。
struct Instant {
    name: &'static str,
}

impl DownloadEngine for Instant {
    fn name(&self) -> &'static str {
        self.name
    }

    fn supports(&self, protocol: DownloadProtocol) -> bool {
        matches!(protocol, DownloadProtocol::Http | DownloadProtocol::Https)
    }

    fn capabilities(&self) -> Capabilities {
        Capabilities::none()
    }

    fn submit(
        &self,
        task: EngineTask,
        sink: Arc<dyn EngineSink>,
    ) -> Result<EngineHandle, EngineError> {
        let id = task.id.clone();
        let total = 1;
        thread::spawn(move || {
            sink.progress(
                &id,
                EngineProgress {
                    downloaded: total,
                    total,
                    ..Default::default()
                },
            );
            sink.finished(
                &id,
                EngineOutcome {
                    total,
                    downloaded: total,
                    ..Default::default()
                },
            );
        });
        Ok(EngineHandle::new(self.name, 1))
    }

    fn pause(&self, _handle: &EngineHandle) -> Result<(), EngineError> {
        Ok(())
    }

    fn resume(
        &self,
        _handle: &EngineHandle,
        _sink: Arc<dyn EngineSink>,
    ) -> Result<(), EngineError> {
        Ok(())
    }

    fn remove(&self, _handle: &EngineHandle, _delete_partial: bool) -> Result<(), EngineError> {
        Ok(())
    }
}

fn setup(fetcher: Arc<dyn Fetcher + Send + Sync>) -> (Arc<DownloadManager>, TempDir, TempDir) {
    let store = TempDir::new().unwrap();
    let downloads = TempDir::new().unwrap();
    let mut config = ManagerConfig::new(store.path());
    config.download_dir = downloads.path().to_path_buf();
    let registry = EngineRegistry::new(vec![Arc::new(Instant { name: "instant" }) as Arc<_>]);
    let (manager, _report) = DownloadManager::open_with(config, registry, fetcher).unwrap();
    (manager, store, downloads)
}

/// 记录引擎**实际收到**的请求头。
///
/// 「头存进了任务选项」不等于「头到了引擎」——中间隔着 `EngineTask` 的投影。
/// 真机抓包暴露过一次（只按小写键取头），所以这里直接从引擎侧取证。
type SeenHeaders = Arc<Mutex<Vec<(String, String)>>>;

/// 提交即报完成、并把请求头记下来的引擎。
struct Capturing {
    name: &'static str,
    seen: SeenHeaders,
}

impl DownloadEngine for Capturing {
    fn name(&self) -> &'static str {
        self.name
    }

    fn supports(&self, protocol: DownloadProtocol) -> bool {
        matches!(protocol, DownloadProtocol::Http | DownloadProtocol::Https)
    }

    fn capabilities(&self) -> Capabilities {
        Capabilities::none()
    }

    fn submit(
        &self,
        task: EngineTask,
        sink: Arc<dyn EngineSink>,
    ) -> Result<EngineHandle, EngineError> {
        self.seen
            .lock()
            .unwrap()
            .extend(task.headers.iter().cloned());
        let id = task.id.clone();
        let total = 1;
        thread::spawn(move || {
            sink.finished(
                &id,
                EngineOutcome {
                    total,
                    downloaded: total,
                    ..Default::default()
                },
            );
        });
        Ok(EngineHandle::new(self.name, 1))
    }

    fn pause(&self, _handle: &EngineHandle) -> Result<(), EngineError> {
        Ok(())
    }

    fn resume(
        &self,
        _handle: &EngineHandle,
        _sink: Arc<dyn EngineSink>,
    ) -> Result<(), EngineError> {
        Ok(())
    }

    fn remove(&self, _handle: &EngineHandle, _delete_partial: bool) -> Result<(), EngineError> {
        Ok(())
    }
}

/// 建一个会记录引擎请求头的管理器。
fn setup_capturing(fetcher: Arc<dyn Fetcher + Send + Sync>) -> (Arc<DownloadManager>, SeenHeaders) {
    let store = TempDir::new().unwrap();
    let downloads = TempDir::new().unwrap();
    let mut config = ManagerConfig::new(store.path());
    config.download_dir = downloads.path().to_path_buf();
    let seen: SeenHeaders = Arc::new(Mutex::new(Vec::new()));
    let registry = EngineRegistry::new(vec![Arc::new(Capturing {
        name: "capturing",
        seen: Arc::clone(&seen),
    }) as Arc<_>]);
    let (manager, _report) = DownloadManager::open_with(config, registry, fetcher).unwrap();
    (manager, seen)
}

/// 引擎收到的头里有没有这个键。
fn has_header(seen: &SeenHeaders, name: &str) -> bool {
    seen.lock()
        .unwrap()
        .iter()
        .any(|(key, _)| key.eq_ignore_ascii_case(name))
}

/// 引擎收到的这个头的值。
fn header_value(seen: &SeenHeaders, name: &str) -> Option<String> {
    seen.lock()
        .unwrap()
        .iter()
        .find(|(key, _)| key.eq_ignore_ascii_case(name))
        .map(|(_, value)| value.clone())
}

fn opts() -> BTreeMap<String, String> {
    BTreeMap::new()
}

// ---------------------------------------------------------------- 用例

#[test]
fn plain_url_becomes_one_task_and_starts() {
    let (manager, _store, downloads) = setup(MapFetcher::new(&[]));
    let ids = manager
        .add_url("https://example.com/files/a.zip", &opts())
        .unwrap();
    assert_eq!(ids.len(), 1);

    let record = manager.get(&ids[0]).unwrap();
    assert_eq!(record.name, "a.zip");
    assert_eq!(record.proto, "https");
    assert_eq!(record.source, "https://example.com/files/a.zip");
    assert_eq!(
        record.origin.as_deref(),
        Some("https://example.com/files/a.zip")
    );
    assert_eq!(
        record.destination,
        downloads.path().join("a.zip").to_string_lossy()
    );
    // 假引擎提交后立刻报完成：状态只会是 active 或 completed（取决于回调线程
    // 有没有抢在断言之前跑完），两者都证明任务确实被调度出去了。
    assert!(
        matches!(record.state.as_str(), "active" | "completed"),
        "{}",
        record.state
    );
}

#[test]
fn percent_encoded_basename_is_decoded() {
    let (manager, _store, downloads) = setup(MapFetcher::new(&[]));
    let ids = manager
        .add_url("https://example.com/%E6%8A%A5%E5%91%8A.pdf", &opts())
        .unwrap();
    let record = manager.get(&ids[0]).unwrap();
    assert_eq!(record.name, "报告.pdf");
    assert_eq!(
        record.destination,
        downloads.path().join("报告.pdf").to_string_lossy()
    );
}

const DRIVE_PAGE: &str = r#"<html><head>
    <title>quarterly-report.pdf - Google Drive</title>
    <meta property="og:title" content="quarterly-report.pdf">
    </head><body><form><input name="confirm" value="v2"></form></body></html>"#;

#[test]
fn site_adapter_output_drives_name_headers_and_origin() {
    let page = "https://drive.google.com/file/d/1AbCdEfGh/view";
    let (manager, _store, downloads) = setup(MapFetcher::new(&[(page, DRIVE_PAGE)]));
    let ids = manager.add_url(page, &opts()).unwrap();
    let record = manager.get(&ids[0]).unwrap();

    assert_eq!(record.name, "quarterly-report.pdf");
    assert!(
        record
            .source
            .starts_with("https://drive.usercontent.google.com/download"),
        "{}",
        record.source
    );
    // 原始链接留在 origin：直链过期后要重新解析。
    assert_eq!(record.origin.as_deref(), Some(page));
    // 适配器给的 Referer 进 option（小写键，供 core::options 识别）。
    let options = record.options.as_ref().expect("options");
    assert_eq!(
        options.get("referer").map(String::as_str),
        Some("https://drive.google.com/")
    );
    assert_eq!(
        record.destination,
        downloads
            .path()
            .join("quarterly-report.pdf")
            .to_string_lossy()
    );
}

#[test]
fn playlist_expands_into_one_task_per_entry() {
    let list = "https://a.example/list.m3u";
    let body = "#EXTINF:1,First Track\nhttps://cdn.example/1.mp3\n#EXTINF:1,Second Track\nhttps://cdn.example/2.mp3\n";
    let (manager, _store, _downloads) = setup(MapFetcher::new(&[(list, body)]));
    let ids = manager.add_url(list, &opts()).unwrap();
    assert_eq!(ids.len(), 2);

    let names: Vec<String> = ids.iter().map(|id| manager.get(id).unwrap().name).collect();
    assert_eq!(names, ["First Track", "Second Track"]);
}

#[test]
fn existing_file_on_disk_is_not_overwritten() {
    let store = TempDir::new().unwrap();
    let downloads = TempDir::new().unwrap();
    fs::write(downloads.path().join("a.zip"), b"already here").unwrap();

    let mut config = ManagerConfig::new(store.path());
    config.download_dir = downloads.path().to_path_buf();
    let registry = EngineRegistry::new(vec![Arc::new(Instant { name: "instant" }) as Arc<_>]);
    let (manager, _) = DownloadManager::open_with(config, registry, MapFetcher::new(&[])).unwrap();

    let ids = manager
        .add_url("https://example.com/a.zip", &opts())
        .unwrap();
    let record = manager.get(&ids[0]).unwrap();
    assert_eq!(record.name, "a.zip");
    assert_eq!(
        record.destination,
        downloads.path().join("a (1).zip").to_string_lossy()
    );
    // 已有文件没被动过。
    assert_eq!(
        fs::read_to_string(downloads.path().join("a.zip")).unwrap(),
        "already here"
    );
}

#[test]
fn two_calls_with_same_name_get_distinct_destinations() {
    let (manager, _store, downloads) = setup(MapFetcher::new(&[]));
    let first = manager
        .add_url("https://example.com/a.zip", &opts())
        .unwrap();
    let second = manager
        .add_url("https://example.com/a.zip", &opts())
        .unwrap();
    assert_ne!(first[0], second[0], "id 必须不同");
    let d1 = manager.get(&first[0]).unwrap().destination;
    let d2 = manager.get(&second[0]).unwrap().destination;
    assert_eq!(d1, downloads.path().join("a.zip").to_string_lossy());
    assert_eq!(d2, downloads.path().join("a (1).zip").to_string_lossy());
}

#[test]
fn traversal_in_name_stays_inside_download_dir() {
    let (manager, _store, downloads) = setup(MapFetcher::new(&[]));
    let ids = manager
        .add_url("https://example.com/..%2F..%2Fetc%2Fpasswd", &opts())
        .unwrap();
    let destination = std::path::PathBuf::from(&manager.get(&ids[0]).unwrap().destination);
    assert_eq!(
        destination.parent().unwrap(),
        downloads.path(),
        "落点必须仍在下载目录里：{destination:?}"
    );
    assert!(
        !destination
            .file_name()
            .unwrap()
            .to_string_lossy()
            .contains('/')
    );
}

#[test]
fn auto_categorize_puts_new_downloads_into_category_folder() {
    let (manager, _store, downloads) = setup(MapFetcher::new(&[]));
    manager.set_auto_categorize(true);

    let ids = manager
        .add_url("https://example.com/files/a.zip", &opts())
        .unwrap();
    let destination = std::path::PathBuf::from(&manager.get(&ids[0]).unwrap().destination);
    assert_eq!(
        destination.parent().unwrap(),
        downloads.path().join("压缩包"),
        "zip 应当落到「压缩包」子目录：{destination:?}"
    );
}

#[test]
fn auto_categorize_honours_explicit_category_and_overrides() {
    let (manager, _store, downloads) = setup(MapFetcher::new(&[]));
    manager.set_auto_categorize(true);
    manager.set_category_folders(
        [("compressed".to_string(), "Archives".to_string())]
            .into_iter()
            .collect(),
    );

    // 显式分类优先于扩展名派生。
    let mut options = opts();
    options.insert("category".to_string(), "music".to_string());
    let ids = manager
        .add_url("https://example.com/files/a.zip", &options)
        .unwrap();
    let destination = std::path::PathBuf::from(&manager.get(&ids[0]).unwrap().destination);
    assert_eq!(destination.parent().unwrap(), downloads.path().join("音乐"));

    // 没有显式分类时用覆盖过的目录名。
    let ids = manager
        .add_url("https://example.com/files/b.zip", &opts())
        .unwrap();
    let destination = std::path::PathBuf::from(&manager.get(&ids[0]).unwrap().destination);
    assert_eq!(
        destination.parent().unwrap(),
        downloads.path().join("Archives")
    );
}

#[test]
fn auto_categorize_off_keeps_everything_in_the_root() {
    let (manager, _store, downloads) = setup(MapFetcher::new(&[]));
    manager.set_auto_categorize(false);
    let ids = manager
        .add_url("https://example.com/files/a.zip", &opts())
        .unwrap();
    let destination = std::path::PathBuf::from(&manager.get(&ids[0]).unwrap().destination);
    assert_eq!(destination.parent().unwrap(), downloads.path());
}

#[test]
fn claimed_site_failure_leaves_no_half_task() {
    let page = "https://www.mediafire.com/file/abc/report.pdf/file";
    let (manager, _store, _downloads) = setup(MapFetcher::new(&[(
        page,
        "<html><title>report.pdf | MediaFire</title></html>",
    )]));
    let err = manager.add_url(page, &opts()).unwrap_err();
    assert!(matches!(err, ManagerError::Normalize(_)), "{err}");
    assert!(manager.is_empty(), "失败的输入不该留下任务");
}

#[test]
fn unsupported_protocol_is_rejected_before_anything_is_added() {
    let (manager, _store, _downloads) = setup(MapFetcher::new(&[]));
    // sftp 没有注册引擎：整批拒绝，不留半条任务。
    let input = "sftp://example.com/a.zip";
    let err = manager.add_url(input, &opts()).unwrap_err();
    assert!(matches!(err, ManagerError::NoEngine(_)), "{err}");
    assert!(manager.is_empty());
}

#[test]
fn options_reach_the_task_record() {
    let (manager, _store, _downloads) = setup(MapFetcher::new(&[]));
    let mut options = BTreeMap::new();
    options.insert("user-agent".to_string(), "Siphon/1.0".to_string());
    options.insert("cookie".to_string(), "sid=abc".to_string());
    let ids = manager
        .add_url("https://example.com/a.zip", &options)
        .unwrap();
    let record = manager.get(&ids[0]).unwrap();
    let saved = record.options.as_ref().unwrap();
    assert_eq!(
        saved.get("user-agent").map(String::as_str),
        Some("Siphon/1.0")
    );
    assert_eq!(saved.get("cookie").map(String::as_str), Some("sid=abc"));
}

#[test]
fn default_manager_uses_real_http_fetcher() {
    // 不注入 fetcher 的默认路径：未认领的 host 直接透传，不发请求即可成功。
    let store = TempDir::new().unwrap();
    let registry = EngineRegistry::new(vec![Arc::new(Instant { name: "instant" }) as Arc<_>]);
    let (manager, _report) =
        DownloadManager::open(ManagerConfig::new(store.path()), registry).unwrap();
    assert!(manager.download_dir().ends_with("Downloads"));
    let ids = manager
        .add_url("https://example.com/offline.zip", &opts())
        .unwrap();
    assert_eq!(manager.get(&ids[0]).unwrap().name, "offline.zip");
}

#[test]
fn http_fetcher_is_usable_as_the_injected_backend() {
    // 类型层面确认 HttpFetcher 满足 `Arc<dyn Fetcher + Send + Sync>`。
    let store = TempDir::new().unwrap();
    let registry = EngineRegistry::new(vec![Arc::new(Instant { name: "instant" }) as Arc<_>]);
    let fetcher: Arc<dyn Fetcher + Send + Sync> = Arc::new(HttpFetcher::new());
    let (manager, _report) =
        DownloadManager::open_with(ManagerConfig::new(store.path()), registry, fetcher).unwrap();
    assert_eq!(manager.len(), 0);
}

// ---------------------------------------------------------------- 文件名探测

/// 记下探测调用、按预置答复的假探测器。
struct FakeProbe {
    answer: Option<&'static str>,
    calls: Mutex<Vec<(String, Option<String>)>>,
}

impl FakeProbe {
    fn new(answer: Option<&'static str>) -> Arc<Self> {
        Arc::new(Self {
            answer,
            calls: Mutex::new(Vec::new()),
        })
    }

    fn calls(&self) -> Vec<(String, Option<String>)> {
        self.calls.lock().unwrap().clone()
    }
}

impl siphon_protocols::remote_filename::RangeProbe for FakeProbe {
    fn probe(
        &self,
        _url: &str,
        method: &str,
        range: Option<&str>,
        _headers: &[(String, String)],
    ) -> Option<siphon_protocols::remote_filename::ProbeResponse> {
        self.calls
            .lock()
            .unwrap()
            .push((method.to_string(), range.map(str::to_string)));
        self.answer
            .map(|cd| siphon_protocols::remote_filename::ProbeResponse {
                status: 200,
                content_disposition: Some(format!("attachment; filename=\"{cd}\"")),
            })
    }
}

fn setup_with_prober(prober: Arc<FakeProbe>) -> (Arc<DownloadManager>, TempDir, TempDir) {
    let store = TempDir::new().unwrap();
    let downloads = TempDir::new().unwrap();
    let mut config = ManagerConfig::new(store.path());
    config.download_dir = downloads.path().to_path_buf();
    config.prober =
        Some(prober as Arc<dyn siphon_protocols::remote_filename::RangeProbe + Send + Sync>);
    let registry = EngineRegistry::new(vec![Arc::new(Instant { name: "instant" }) as Arc<_>]);
    let (manager, _report) =
        DownloadManager::open_with(config, registry, MapFetcher::new(&[])).unwrap();
    (manager, store, downloads)
}

#[test]
fn endpoint_url_takes_the_server_given_name() {
    let probe = FakeProbe::new(Some("real-name.zip"));
    let (manager, _store, downloads) = setup_with_prober(Arc::clone(&probe));
    let ids = manager
        .add_url("https://example.com/download?id=9", &opts())
        .unwrap();
    let record = manager.get(&ids[0]).unwrap();
    assert_eq!(record.name, "real-name.zip");
    assert_eq!(
        record.destination,
        downloads.path().join("real-name.zip").to_string_lossy()
    );
    // 先 HEAD，失败才 GET + Range（这里是 HEAD 就给了答案）。
    assert_eq!(probe.calls(), vec![("HEAD".to_string(), None)]);
}

#[test]
fn normal_urls_do_not_pay_for_a_probe() {
    let probe = FakeProbe::new(Some("ignored.zip"));
    let (manager, _store, _downloads) = setup_with_prober(Arc::clone(&probe));
    let ids = manager
        .add_url("https://example.com/files/a.zip", &opts())
        .unwrap();
    assert_eq!(manager.get(&ids[0]).unwrap().name, "a.zip");
    assert!(probe.calls().is_empty());
}

#[test]
fn a_failed_probe_leaves_a_downloadable_fallback_name() {
    let probe = FakeProbe::new(None);
    let (manager, _store, _downloads) = setup_with_prober(probe);
    let ids = manager
        .add_url("https://example.com/download?id=9", &opts())
        .unwrap();
    // 探测不到不影响建任务：退化成路径末段。
    assert_eq!(manager.get(&ids[0]).unwrap().name, "download");
}

#[test]
fn category_queue_and_paused_land_in_the_record() {
    let (manager, _store, _downloads) = setup(MapFetcher::new(&[]));
    let mut options = opts();
    options.insert("category".to_string(), "music".to_string());
    options.insert("queue".to_string(), "main".to_string());
    options.insert("paused".to_string(), "1".to_string());
    let ids = manager
        .add_url("https://example.com/a.mp3", &options)
        .unwrap();
    let record = manager.get(&ids[0]).unwrap();
    assert_eq!(record.category.as_deref(), Some("music"));
    assert_eq!(record.queue_name, "main");
    // 暂停入库，调度器不该把它拉起来（否则「添加后暂停」只是句空话）。
    assert_eq!(record.state, "paused");
    assert_eq!(record.downloaded, 0);
}

#[test]
fn site_rule_adds_headers_and_adjusts_file_name() {
    let (manager, _store, downloads) = setup(MapFetcher::new(&[]));
    let mut rule = siphon_api::control::SiteRule::new("1", "example.com");
    rule.referer = "https://example.com/page".to_string();
    rule.user_agent = "SiteUA/1.0".to_string();
    rule.filename_prefix = "clip ".to_string();
    rule.filename_suffix = " [siphon]".to_string();
    rule.extra_headers
        .insert("X-Token".to_string(), "abc".to_string());
    manager.replace_site_rules(vec![rule]);

    // 用户显式给的 User-Agent 不能被规则覆盖；Referer 与 X-Token 由规则补上。
    let mut options = opts();
    options.insert("User-Agent".to_string(), "Mine/1".to_string());
    let ids = manager
        .add_url("https://example.com/files/a.zip", &options)
        .unwrap();
    let record = manager.get(&ids[0]).unwrap();

    assert_eq!(
        record.name, "clip a [siphon].zip",
        "文件名前后缀应插在扩展名之前"
    );
    assert_eq!(
        record.destination,
        downloads
            .path()
            .join("clip a [siphon].zip")
            .to_string_lossy()
    );
    let saved = record.options.expect("补头后应有 options");
    assert_eq!(
        saved.get("User-Agent").map(String::as_str),
        Some("Mine/1"),
        "用户显式的头不能被站点规则覆盖"
    );
    assert_eq!(
        saved.get("Referer").map(String::as_str),
        Some("https://example.com/page")
    );
    assert_eq!(saved.get("X-Token").map(String::as_str), Some("abc"));
}

#[test]
fn site_rule_missing_host_is_rejected_by_enrich_helper() {
    // 空主机规则命中不了任何 URL：补头应原样返回，不改变调用方的头。
    let (manager, _store, _downloads) = setup(MapFetcher::new(&[]));
    let rule = siphon_api::control::SiteRule::new("1", "");
    manager.replace_site_rules(vec![rule]);
    let url = Uri::parse("https://example.com/a.zip").unwrap();
    let mut options = opts();
    options.insert("X-Only".to_string(), "1".to_string());
    let enriched = manager.enrich_headers_for(&options, &url);
    assert_eq!(enriched, options, "空主机规则不应改动任何头");
}

#[test]
fn site_rule_custom_header_reaches_the_engine() {
    // 站点规则的自定义头（防盗链 token 之类）必须一路到引擎。
    // 此前 `EngineTask::from_record` 只投影 6 类白名单头，`X-Token` 存进任务
    // 选项却到不了引擎 —— 「配了不生效」的一类静默缺口。
    let (manager, seen) = setup_capturing(MapFetcher::new(&[]));
    let mut rule = siphon_api::control::SiteRule::new("1", "example.com");
    rule.extra_headers
        .insert("X-Token".to_string(), "abc".to_string());
    manager.replace_site_rules(vec![rule]);

    manager
        .add_url("https://example.com/files/a.zip", &opts())
        .unwrap();

    assert_eq!(header_value(&seen, "X-Token").as_deref(), Some("abc"));
}

#[test]
fn site_login_credential_is_injected_at_submit_time_not_persisted() {
    // 凭据落在 `credentials.json`（0600）里，不能被复制进 `tasks.json`（0644）。
    // 所以任务选项里没有它，改由提交期从凭据表重新推导。
    let (manager, seen) = setup_capturing(MapFetcher::new(&[]));
    manager.replace_site_logins(vec![siphon_runtime::credentials::SiteLogin {
        host: "example.com".to_string(),
        username: "alice".to_string(),
        password: "p@ss".to_string(),
    }]);

    let ids = manager
        .add_url("https://example.com/files/a.zip", &opts())
        .unwrap();
    let record = manager.get(&ids[0]).unwrap();
    let saved = record.options.unwrap_or_default();
    assert!(
        !saved
            .keys()
            .any(|key| key.eq_ignore_ascii_case("authorization")),
        "站点凭据不该写进任务选项（会落进 0644 的 tasks.json）：{saved:?}"
    );
    // 但引擎拿得到 —— alice:p@ss 的 base64 = YWxpY2U6cEBzcw==
    assert_eq!(
        header_value(&seen, "Authorization").as_deref(),
        Some("Basic YWxpY2U6cEBzcw==")
    );
}

#[test]
fn explicit_authorization_header_wins_over_site_login() {
    let (manager, seen) = setup_capturing(MapFetcher::new(&[]));
    manager.replace_site_logins(vec![siphon_runtime::credentials::SiteLogin {
        host: "example.com".to_string(),
        username: "alice".to_string(),
        password: "p@ss".to_string(),
    }]);
    let mut options = opts();
    options.insert("Authorization".to_string(), "Bearer custom".to_string());

    let ids = manager
        .add_url("https://example.com/a.zip", &options)
        .unwrap();
    let record = manager.get(&ids[0]).unwrap();
    let saved = record.options.expect("options 应在");
    assert_eq!(
        saved.get("Authorization").map(String::as_str),
        Some("Bearer custom"),
        "用户显式的 Authorization 不能被站点登录覆盖"
    );
    assert_eq!(
        header_value(&seen, "Authorization").as_deref(),
        Some("Bearer custom"),
        "引擎拿到的也应是用户显式给的那一个"
    );
}

#[test]
fn site_login_does_not_leak_to_a_different_host() {
    let (manager, seen) = setup_capturing(MapFetcher::new(&[]));
    manager.replace_site_logins(vec![siphon_runtime::credentials::SiteLogin {
        host: "secret.example.com".to_string(),
        username: "alice".to_string(),
        password: "p@ss".to_string(),
    }]);
    let ids = manager.add_url("https://other.org/a.zip", &opts()).unwrap();
    let record = manager.get(&ids[0]).unwrap();
    let saved = record.options.unwrap_or_default();
    assert!(
        !saved
            .keys()
            .any(|key| key.eq_ignore_ascii_case("authorization")),
        "凭据不能发给不匹配的主机"
    );
    assert!(
        !has_header(&seen, "authorization"),
        "引擎也不该拿到不匹配主机的凭据：{:?}",
        seen.lock().unwrap()
    );
}
