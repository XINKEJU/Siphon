//! 应用外壳：启动后端 → eframe 主循环 → 把用户操作翻译成控制面调用。
//!
//! # 线程模型
//!
//! `logic()` 每 500 ms 从 `ControlBackend` 拉一次任务/队列快照；快照读取是
//! 内存操作，可以直接在主线程做。**只有 `add`（可能触发 yt-dlp 解析与文件名
//! 探测）与更新检查/安装走后台线程**，结果经 channel 回传，避免阻塞 UI 帧。
//! 暂停/继续/删除/优先级/队列启停都是内存操作，也在主线程直接执行，但结果
//! 一律写进 `notice` —— 静默失败会让用户以为按钮坏了。
//!
//! # 布局
//!
//! 窗口由四条面板拼成：菜单栏 → 工具栏 → 侧栏/内容 → 状态栏。全部用
//! `*_panel::show_inside`，因为它们能正确处理「谁占满剩余高度」，自己算
//! `available_height()` 减去若干固定高度会在缩放时错位。

use std::sync::{Arc, mpsc};
use std::time::Duration;

use serde_json::{Value, json};
use siphon_api::control::{ActOutcome, AddRequest, ConfigView};
use siphon_core::mdm_contract::AddAnswer;

use crate::model::{CategoryNode, UiState, build_config_patch};
use crate::theme;
use crate::views::toolbar::Action;
use crate::views::{
    detail, dialogs, mini, preview, queues, recent, settings, sidebar, status_bar, task_table,
    toolbar,
};

pub const USAGE: &str = "\
Siphon — 跨平台桌面下载器（egui / glow）

Usage: siphon [options]
  --data-dir <path>      任务库 / 令牌目录（默认按平台惯例）
  --download-dir <path>  下载落点
  --port <n>             REST 端口（默认 18801；0 = 系统分配）
  --mcp-port <n>         MCP 端口（默认 18802）
  --no-mcp               不开 MCP 监听
  --no-bt                不开 BitTorrent 引擎
  --version, -V          版本号
  --help, -h             本说明

GUI 启动时 REST / MCP 同样监听，浏览器扩展与 CLI 可直接连上。";

/// 项目主页（帮助菜单里的「项目主页」）。
const HOMEPAGE: &str = "https://github.com/XINKEJU/Siphon";

/// GUI 参数与无界面宿主一致，直接复用其解析器；只替换 USAGE 文案。
pub fn parse_args(
    argv: &[String],
    base: siphon_app::Options,
) -> Result<Option<siphon_app::Options>, String> {
    siphon_app::boot::parse_args(argv, base)
}

/// 添加任务的后台结果。
enum AddResult {
    Ok(String),
    Err(String),
}

/// 发给更新线程的指令。
enum UpdateCommand {
    /// 启动检查：尊重自动检查开关与 6 小时间隔。
    CheckOnLaunch,
    /// 手动检查：一定访问更新源。
    Check,
    /// 用户已确认安装 → 下载、校验、启动替换助手。
    Install(Box<siphon_update::UpdateInfo>),
    ApplySource {
        choice: siphon_update::SourceChoice,
        repo: Option<String>,
        feed_url: Option<String>,
    },
    SetAutoCheck(bool),
}

/// 更新线程回传给界面的结果。网络与安装全在后台，主线程只贴状态。
enum UpdateEvent {
    Checked(siphon_update::CheckOutcome),
    Progress(siphon_update::Progress),
    Installed(siphon_update::InstallOutcome),
    Failed(String),
    SourceSaved(Result<(), String>),
}

pub struct SiphonApp {
    runtime: siphon_app::Runtime,
    state: UiState,
    categories: Vec<CategoryNode>,
    add_tx: mpsc::Sender<AddRequest>,
    add_rx: mpsc::Receiver<AddResult>,
    update_tx: mpsc::Sender<UpdateCommand>,
    update_rx: mpsc::Receiver<UpdateEvent>,
    /// 安装助手已启动：下一帧关闭窗口，让进程退出给它让位。
    exit_after_install: bool,
    next_refresh: Option<std::time::Instant>,
    /// 上次已应用到 egui 的主题/缩放，避免每帧重设样式（egui 会重建样式）。
    applied_theme: Option<(bool, f32, crate::theme::Accent)>,
    /// REST 与 MCP 的展示地址（在 creator 里拿到 runtime 后填）。
    rest: String,
    mcp: Option<String>,
    /// 数据目录：帮助菜单的「打开数据目录」与启动清理都要用。
    data_dir: std::path::PathBuf,
    /// GUI 私有偏好文件（数据目录下），只存主题/缩放，不进控制面。
    preferences_path: std::path::PathBuf,
    /// 上次写盘的偏好，避免每次缩放都落盘。
    saved_preferences: crate::preferences::Preferences,
    /// 下载小窗：是否打开、给延迟视口读的快照、回传命令的通道。
    mini_open: bool,
    mini_state: std::sync::Arc<mini::MiniState>,
    mini_tx: mpsc::Sender<mini::MiniCommand>,
    mini_rx: mpsc::Receiver<mini::MiniCommand>,
}

impl SiphonApp {
    fn new(runtime: siphon_app::Runtime, ctx: &egui::Context) -> Self {
        let (add_tx, request_rx) = mpsc::channel::<AddRequest>();
        let (result_tx, result_rx) = mpsc::channel::<AddResult>();
        let backend = Arc::clone(&runtime.face);
        let mini_backend = Arc::clone(&runtime.face);
        let ctx_for_worker = ctx.clone();
        std::thread::Builder::new()
            .name("siphon-add".into())
            .spawn(move || {
                while let Ok(request) = request_rx.recv() {
                    let answer: AddAnswer = backend.add(&request);
                    let result = if answer.ok {
                        AddResult::Ok(
                            answer
                                .id
                                .unwrap_or_else(|| crate::i18n::ts("已加入队列").to_string()),
                        )
                    } else {
                        AddResult::Err(answer.note.unwrap_or_else(|| "添加失败".to_string()))
                    };
                    let _ = result_tx.send(result);
                    ctx_for_worker.request_repaint();
                }
            })
            .expect("无法启动添加任务线程");

        // 自定义分类：从后端的 rules 里读（若提供），否则只有内置树。
        let categories = custom_categories(&runtime);
        let rest = format!("http://{}", runtime.rest_addr);
        let mcp = runtime.mcp_addr.map(|addr| format!("http://{addr}/mcp"));

        // 外观偏好从数据目录恢复；读不到就用默认值，不阻止启动。
        let data_dir = runtime.options.data_dir.clone();
        let preferences_path = data_dir.join("ui-preferences.json");
        let saved_preferences = crate::preferences::load(&preferences_path);
        let mut state = UiState::new();
        state.dark_mode = saved_preferences.dark_mode;
        state.zoom = saved_preferences.zoom;
        state.accent = saved_preferences.accent;
        state.language = saved_preferences.language;
        crate::i18n::set_language(saved_preferences.language);

        // 更新线程：网络与安装都是阻塞操作，不能放在 UI 帧里做。
        let update_config = siphon_update::Config::detect(data_dir.clone());
        let update_prefs =
            siphon_update::Preferences::load(&siphon_update::preferences_path(&data_dir));
        state.update = crate::model::UpdateUi::from_preferences(
            &update_prefs,
            update_config.current_version.clone(),
        );
        let (update_tx, command_rx) = mpsc::channel::<UpdateCommand>();
        let (event_tx, update_rx) = mpsc::channel::<UpdateEvent>();
        let ctx_for_update = ctx.clone();
        std::thread::Builder::new()
            .name("siphon-update".into())
            .spawn(move || {
                let mut checker = siphon_update::Checker::new(update_config);
                while let Ok(command) = command_rx.recv() {
                    match command {
                        UpdateCommand::CheckOnLaunch => {
                            if let Some(outcome) = checker.check_on_launch() {
                                let _ = event_tx.send(UpdateEvent::Checked(outcome));
                            }
                        }
                        UpdateCommand::Check => {
                            let outcome = checker.check();
                            let _ = event_tx.send(UpdateEvent::Checked(outcome));
                        }
                        UpdateCommand::Install(info) => {
                            let mut report = |progress: siphon_update::Progress| {
                                let _ = event_tx.send(UpdateEvent::Progress(progress));
                                ctx_for_update.request_repaint();
                            };
                            let result = checker.install(&info, &mut report);
                            let event = match result {
                                Ok(outcome) => UpdateEvent::Installed(outcome),
                                Err(error) => UpdateEvent::Failed(error.to_string()),
                            };
                            let _ = event_tx.send(event);
                        }
                        UpdateCommand::ApplySource {
                            choice,
                            repo,
                            feed_url,
                        } => {
                            let result = checker
                                .set_source(choice, repo, feed_url)
                                .map_err(|error| format!("保存更新源失败：{error}"));
                            let _ = event_tx.send(UpdateEvent::SourceSaved(result));
                        }
                        UpdateCommand::SetAutoCheck(enabled) => {
                            let result = checker
                                .set_auto_check(enabled)
                                .map_err(|error| format!("保存自动检查设置失败：{error}"));
                            let _ = event_tx.send(UpdateEvent::SourceSaved(result));
                        }
                    }
                    ctx_for_update.request_repaint();
                }
            })
            .expect("无法启动更新线程");
        // 启动检查不阻塞：命令进队列，结果稍后作为事件到达。
        let _ = update_tx.send(UpdateCommand::CheckOnLaunch);

        // 启动时就把配置读一次：添加对话框要显示「保存到」、环境变量直接打开
        // 设置窗口时也不能是空白表单。读本地后端，代价可以忽略。
        state.settings.reload(&runtime.face.config());
        // 演示 / 界面自动化用：egui 窗口没有原生菜单，设置只能靠点击进入，
        // 截图与回归脚本需要一个确定入口。只读环境变量，不影响正常启动。
        if std::env::var_os("SIPHON_UI_OPEN_SETTINGS").is_some() {
            state.settings.open = true;
        }

        let (mini_tx, mini_rx) = mpsc::channel::<mini::MiniCommand>();

        Self {
            runtime,
            state,
            categories,
            add_tx,
            add_rx: result_rx,
            update_tx,
            update_rx,
            exit_after_install: false,
            next_refresh: None,
            applied_theme: None,
            rest,
            mcp,
            data_dir,
            preferences_path,
            saved_preferences,
            mini_open: false,
            mini_state: std::sync::Arc::new(mini::MiniState::new(mini_backend)),
            mini_tx,
            mini_rx,
        }
    }

    /// 打开设置窗口：每次都从后端读真值重置草稿，避免显示上一次的残留编辑。
    fn open_settings(&mut self) {
        let config = self.runtime.face.config();
        self.state.settings.reload(&config);
        self.state.settings.open = true;
    }

    fn reload_settings(&mut self) {
        let config = self.runtime.face.config();
        self.state.settings.reload(&config);
    }

    /// 保存设置：只下发改动的字段，并把后端如实回执写回窗口。
    fn save_settings(&mut self) {
        let current: ConfigView = self.runtime.face.config();
        let patch = match build_config_patch(&self.state.settings, &current) {
            Ok(patch) => patch,
            Err(error) => {
                self.state.settings.error = error;
                return;
            }
        };
        let mut raw = json!({});
        if let Some(dir) = patch.download_directory {
            raw["downloadDirectory"] = json!(dir);
        }
        if let Some(n) = patch.global_concurrent {
            raw["globalConcurrent"] = json!(n);
        }
        if let Some(limit) = patch.speed_limit {
            raw["speedLimit"] = json!(limit);
        }
        if let Some(limit) = patch.turtle_limit {
            raw["turtleLimit"] = json!(limit);
        }
        if let Some(only) = patch.only_when_active {
            raw["onlyWhenActive"] = json!(only);
        }
        if let Some(on) = patch.auto_categorize {
            raw["autoCategorize"] = json!(on);
        }
        if let Some(folders) = patch.category_folders {
            raw["categoryFolders"] = json!(folders);
        }
        if let Some(rules) = patch.site_rules {
            raw["siteRules"] = json!(rules);
        }
        if let Some(logins) = patch.site_logins {
            let rows: Vec<serde_json::Value> = logins
                .into_iter()
                .map(|login| {
                    let mut object = serde_json::Map::new();
                    object.insert("host".into(), json!(login.host));
                    object.insert("username".into(), json!(login.username));
                    if let Some(password) = login.password {
                        object.insert("password".into(), json!(password));
                    }
                    Value::Object(object)
                })
                .collect();
            raw["siteLogins"] = json!(rows);
        }
        if let Some(debrid) = patch.debrid_tokens {
            raw["debridTokens"] = json!(debrid);
        }
        if let Some(gateway) = patch.ipfs_gateway {
            raw["ipfsGateway"] = json!(gateway);
        }
        if let Some(s3) = patch.s3 {
            let mut object = serde_json::Map::new();
            if let Some(value) = s3.endpoint {
                object.insert("endpoint".into(), json!(value));
            }
            if let Some(value) = s3.region {
                object.insert("region".into(), json!(value));
            }
            if let Some(value) = s3.access_key {
                object.insert("accessKey".into(), json!(value));
            }
            if let Some(value) = s3.use_https {
                object.insert("useHttps".into(), json!(value));
            }
            if let Some(value) = s3.secret_key {
                // 空串在这里是「清除已保存的密钥」，不是「没改」—— 不能被过滤掉。
                object.insert("secretKey".into(), json!(value));
            }
            raw["s3"] = Value::Object(object);
        }
        if let Some(proxy) = patch.proxy {
            let mut object = serde_json::Map::new();
            for (key, value) in [
                ("mode", proxy.mode),
                ("type", proxy.kind),
                ("host", proxy.host),
                ("username", proxy.username),
                ("noProxy", proxy.no_proxy),
                ("password", proxy.password),
            ] {
                if let Some(value) = value {
                    object.insert(key.into(), json!(value));
                }
            }
            if let Some(port) = proxy.port {
                object.insert("port".into(), json!(port));
            }
            raw["proxy"] = Value::Object(object);
        }
        match self.runtime.face.set_config(&raw) {
            Ok(outcome) => {
                self.state.settings.reload(&outcome.config);
                self.state.settings.notes = outcome.notes;
                self.state.notice = "设置已保存（若有黄色说明请留意）".to_string();
            }
            Err(error) => {
                self.state.settings.error = error;
                self.state.notice = "设置保存失败".to_string();
            }
        }
    }

    /// 手动检查：立即在后台线程发起，界面先显示「检查中」。
    fn request_check(&mut self) {
        self.state.update.checking = true;
        self.state.update.error.clear();
        self.state.update.status = "正在检查更新…".to_string();
        if self.update_tx.send(UpdateCommand::Check).is_err() {
            self.state.update.checking = false;
            self.state.update.error = "更新线程已退出".to_string();
        }
    }

    /// 更新源即时落盘。空仓库 / 空地址都转成「未配置」，让默认值继续生效。
    fn apply_update_source(&mut self) {
        let source = self.state.update.source;
        let repo = self.state.update.repo.trim();
        let feed = self.state.update.feed_url.trim();
        let command = UpdateCommand::ApplySource {
            choice: source,
            repo: (!repo.is_empty()).then(|| repo.to_string()),
            feed_url: (!feed.is_empty()).then(|| feed.to_string()),
        };
        self.state.update.error.clear();
        if self.update_tx.send(command).is_err() {
            self.state.update.error = "更新线程已退出，设置未保存".to_string();
        }
    }

    fn set_auto_check(&mut self, enabled: bool) {
        if self
            .update_tx
            .send(UpdateCommand::SetAutoCheck(enabled))
            .is_err()
        {
            self.state.update.error = "更新线程已退出，设置未保存".to_string();
        }
    }

    /// 用户已在确认区按过「安装并重启」：下载与校验交给后台线程。
    fn start_install(&mut self) {
        let Some(info) = self.state.update.available.clone() else {
            return;
        };
        self.state.update.confirm = false;
        self.state.update.installing = true;
        self.state.update.error.clear();
        self.state.update.status = "正在准备安装…".to_string();
        if self
            .update_tx
            .send(UpdateCommand::Install(Box::new(info)))
            .is_err()
        {
            self.state.update.installing = false;
            self.state.update.error = "更新线程已退出，安装未开始".to_string();
        }
    }

    /// 消费更新线程的事件。安装成功意味着本进程必须退出，让 helper 换包。
    fn apply_update_events(&mut self, ctx: &egui::Context) {
        while let Ok(event) = self.update_rx.try_recv() {
            match event {
                UpdateEvent::Checked(outcome) => self.state.update.apply(outcome),
                UpdateEvent::Progress(progress) => {
                    self.state.update.progress = Some(progress);
                }
                UpdateEvent::Installed(outcome) => {
                    self.state.update.installing = false;
                    self.state.update.progress = None;
                    self.state.update.status =
                        format!("已启动安装助手（{}），应用将重启完成替换", outcome.version);
                    self.state.update.install_log = Some(outcome.log.display().to_string());
                    self.exit_after_install = true;
                }
                UpdateEvent::Failed(error) => {
                    self.state.update.installing = false;
                    self.state.update.checking = false;
                    self.state.update.progress = None;
                    self.state.update.error = error;
                }
                UpdateEvent::SourceSaved(Ok(())) => {}
                UpdateEvent::SourceSaved(Err(error)) => {
                    self.state.update.error = error;
                }
            }
        }
        if self.exit_after_install {
            // 关闭窗口 → run_native 返回 → main 结束 → helper 等到 PID 消失后换包。
            ctx.send_viewport_cmd(egui::ViewportCommand::Close);
        }
    }

    /// 外观偏好变化才写盘：与后端 `tick()` 共用同一 500 ms 合并节奏。
    fn persist_preferences(&mut self) {
        let wanted = crate::preferences::Preferences {
            dark_mode: self.state.dark_mode,
            zoom: self.state.zoom,
            accent: self.state.accent,
            language: self.state.language,
        };
        if wanted == self.saved_preferences {
            return;
        }
        if let Err(error) = crate::preferences::save(&self.preferences_path, &wanted) {
            eprintln!("保存界面偏好失败：{error}");
            return;
        }
        self.saved_preferences = wanted;
    }

    fn refresh(&mut self) {
        self.state.tasks = self.runtime.face.tasks();
        // 最近下载：低频变化，跟着 500 ms 刷新一起取，避免打开窗口时空着。
        self.state.recent = self.runtime.face.recent(60);
        // 清理已经不存在的选中项，避免「选了 3 项但只剩 1 项」的幽灵计数。
        let alive: std::collections::BTreeSet<String> = self
            .state
            .tasks
            .iter()
            .map(|task| task.id.clone())
            .collect();
        self.state.selected.retain(|id| alive.contains(id));
        self.refresh_queues();
        // 界面自动化 / 截图用：直接打开某个窗口，省掉「点开某个任务」这一步。
        // 只读环境变量，不影响正常使用。
        if std::env::var_os("SIPHON_UI_OPEN_DETAIL").is_some()
            && self.state.detail.is_none()
            && let Some(task) = self.state.tasks.first()
        {
            self.state.detail = Some(task.id.clone());
        }
        if std::env::var_os("SIPHON_UI_OPEN_QUEUES").is_some() {
            self.state.queues_open = true;
        }
        if std::env::var_os("SIPHON_UI_OPEN_ADD").is_some() {
            self.state.add.open();
        }
        if std::env::var_os("SIPHON_UI_OPEN_TORRENT").is_some() {
            self.state.add.open_torrent();
        }
        if std::env::var_os("SIPHON_UI_OPEN_COLUMNS").is_some() {
            self.state.columns_open = true;
        }
        if std::env::var_os("SIPHON_UI_OPEN_RECENT").is_some() {
            self.state.recent_view = true;
        }
        // 详情窗口要显示保存位置，而 `/tasks` 列表刻意不返回它。这里按 id
        // 取一次完整体，跟着 500 ms 的刷新走；逐帧取会把速度采样打乱。
        self.state.detail_task = self
            .state
            .detail
            .as_ref()
            .and_then(|id| self.runtime.face.task(id));
        // 预览窗格同理：只对「唯一选中」取完整体（列表那份没有落点）。
        self.state.preview_task = if self.state.preview_open && self.state.selected.len() == 1 {
            self.state
                .selected
                .iter()
                .next()
                .and_then(|id| self.runtime.face.task(id))
        } else {
            None
        };
        if std::env::var_os("SIPHON_UI_OPEN_PREVIEW").is_some() {
            // 截图 / 自动化入口：开窗并选中第一条，省掉手工点一遍。
            self.state.preview_open = true;
            if self.state.selected.is_empty()
                && let Some(id) = self.state.tasks.first().map(|task| task.id.clone())
            {
                self.state.selected.insert(id.clone());
                self.state.preview_task = self.runtime.face.task(&id);
            }
        }
    }

    /// 小窗视口 id。固定哈希：延迟视口必须每帧用同一个 id 才会复用同一扇窗。
    fn mini_viewport_id() -> egui::ViewportId {
        egui::ViewportId::from_hash_of("siphon-mini-window")
    }

    /// 消费小窗发回的命令。小窗只表达意图，后端调用仍在这里做。
    fn apply_mini_commands(&mut self, ctx: &egui::Context) {
        while let Ok(command) = self.mini_rx.try_recv() {
            match command {
                mini::MiniCommand::Pause(id) => self.act_on(&[id], "pause"),
                mini::MiniCommand::Resume(id) => self.act_on(&[id], "start"),
                mini::MiniCommand::PauseAll => {
                    self.act_all("pause", |state| matches!(state, "active" | "pending"))
                }
                mini::MiniCommand::ResumeAll => self.act_all("start", |state| state == "paused"),
                mini::MiniCommand::Reveal(id) => {
                    // `/tasks` 列表刻意不带落点，这里按 id 取一次完整体。
                    match self
                        .runtime
                        .face
                        .task(&id)
                        .and_then(|task| task.destination)
                    {
                        Some(path) => {
                            if let Err(error) = crate::shell::reveal(std::path::Path::new(&path)) {
                                self.state.notice = error;
                            }
                        }
                        None => self.state.notice = "这个任务还没有落点".to_string(),
                    }
                }
                mini::MiniCommand::CopyLink(id) => {
                    if let Some(task) = self.runtime.face.task(&id) {
                        ctx.copy_text(task.url);
                        self.state.notice = "链接已复制".to_string();
                    }
                }
                mini::MiniCommand::ShowMain => {
                    ctx.send_viewport_cmd_to(ctx.viewport_id(), egui::ViewportCommand::Focus);
                }
                mini::MiniCommand::Close => {
                    // 只停掉注册即可：下一帧不再 `show_viewport_deferred`，egui 会
                    // 自己把窗口收掉。再补发一条 `ViewportCommand::Close` 是多余的，
                    // 而且它会让关闭请求在窗口信息里再挂一帧。
                    self.mini_open = false;
                }
            }
        }
    }

    /// 对指定 id 做一次动作（供小窗这类非选中集入口用）。
    fn act_on(&mut self, ids: &[String], act: &str) {
        let outcome: ActOutcome = self.runtime.face.act(act, ids);
        let label = act_label(act);
        self.state.notice = if outcome.done {
            format!("{label}（{} 项）", ids.len())
        } else {
            format!("{label}未执行：{}", outcome.why.unwrap_or_default())
        };
        self.refresh();
    }

    /// 队列是低频变化的数据，跟着 500 ms 的刷新节奏一起读即可。
    fn refresh_queues(&mut self) {
        let (global, queues) = self.runtime.face.queues();
        self.state.global_concurrent = global;
        self.state.queues = queues;
    }

    fn act(&mut self, act: &str) {
        let ids = self.state.selected_ids();
        if ids.is_empty() {
            self.state.notice = "请先选择任务".to_string();
            return;
        }
        let outcome: ActOutcome = self.runtime.face.act(act, &ids);
        let label = act_label(act);
        self.state.notice = if outcome.done {
            format!("{label}（{} 项）", ids.len())
        } else {
            format!("{label}未执行：{}", outcome.why.unwrap_or_default())
        };
        self.refresh();
    }

    /// 批量动作：按状态挑出目标，而不是把「全部」硬塞给后端。
    fn act_all(&mut self, act: &str, want: fn(&str) -> bool) {
        let ids: Vec<String> = self
            .state
            .tasks
            .iter()
            .filter(|task| want(&task.state))
            .map(|task| task.id.clone())
            .collect();
        let label = act_label(act);
        if ids.is_empty() {
            self.state.notice = format!("没有需要{label}的任务");
            return;
        }
        let outcome: ActOutcome = self.runtime.face.act(act, &ids);
        self.state.notice = if outcome.done {
            format!("{label}（{} 项）", ids.len())
        } else {
            format!("{label}未执行：{}", outcome.why.unwrap_or_default())
        };
        self.refresh();
    }

    fn set_priority(&mut self, priority: i32) {
        let ids = self.state.selected_ids();
        if ids.is_empty() {
            self.state.notice = "请先选择任务".to_string();
            return;
        }
        let mut refused = 0;
        for id in &ids {
            if !self.runtime.face.set_priority(id, priority).done {
                refused += 1;
            }
        }
        let band = crate::model::priority_label(priority);
        self.state.notice = if refused == 0 {
            format!("优先级已设为「{band}」（{} 项）", ids.len())
        } else {
            format!("{refused} 项优先级未能修改")
        };
        self.refresh();
    }

    /// 复制第一个所选任务的链接。
    fn copy_link(&mut self, ctx: &egui::Context) {
        let Some(task) = self.selected_task() else {
            self.state.notice = "请先选择一个任务".to_string();
            return;
        };
        ctx.copy_text(task.url.clone());
        self.state.notice = "链接已复制".to_string();
    }

    fn reveal(&mut self) {
        let Some(task) = self.selected_task() else {
            self.state.notice = "请先选择一个任务".to_string();
            return;
        };
        let Some(path) = task.destination.clone() else {
            self.state.notice = "这个任务还没有落点（可能仍在等待开始）".to_string();
            return;
        };
        if let Err(error) = crate::shell::reveal(std::path::Path::new(&path)) {
            self.state.notice = error;
        }
    }

    /// 当前选中的唯一任务（多选时取第一个，用于「详情」这类单目标动作）。
    fn selected_task(&self) -> Option<&siphon_api::control::TaskView> {
        let id = self.state.selected.iter().next()?;
        self.state.tasks.iter().find(|task| &task.id == id)
    }

    fn toggle_queue(&mut self, name: &str, start: bool) {
        let action = if start { "start_queue" } else { "stop_queue" };
        let outcome = self.runtime.face.queue_action(action, Some(name));
        self.state.notice = if outcome.done {
            format!("队列「{name}」已{}", if start { "启动" } else { "停止" })
        } else {
            format!(
                "队列「{name}」未能{}：{}",
                if start { "启动" } else { "停止" },
                outcome.why.unwrap_or_default()
            )
        };
        self.refresh_queues();
    }

    fn submit_add(&mut self) {
        let request = match add_request(&self.state.add) {
            Ok(request) => request,
            Err(error) => {
                self.state.add.error = error;
                return;
            }
        };
        if let Err(error) = self.add_tx.send(request) {
            self.state.add.error = format!("添加线程已退出：{error}");
            return;
        }
        // 先关弹窗并显示「正在添加」，结果到达时覆盖。
        self.state.add.open = false;
        self.state.add.error.clear();
        self.state.add.url.clear();
        self.state.add.name.clear();
        self.state.notice = "正在添加任务…".to_string();
    }

    /// 批量提交：逐条走与单个添加完全相同的 `add_request` 与后台通道，
    /// 只是把对话框的公共字段（队列 / 保持暂停）套到每一行上。
    /// 后端契约无需改动；哪条失败由各自的回执通知，不在这里假装原子成功。
    fn submit_batch(&mut self, links: Vec<String>) {
        let queue = self.state.batch.queue.trim().to_string();
        let paused = self.state.batch.start_paused;
        let mut sent = 0usize;
        for url in links {
            let dialog = crate::model::AddDialog {
                url: url.clone(),
                queue: queue.clone(),
                start_paused: paused,
                ..Default::default()
            };
            match add_request(&dialog) {
                Ok(request) => {
                    if self.add_tx.send(request).is_ok() {
                        sent += 1;
                    }
                }
                Err(_) => continue,
            }
        }
        self.state.batch.text.clear();
        self.state.notice = if sent > 0 {
            format!("正在添加 {sent} 个任务…")
        } else {
            "没有可添加的有效链接".to_string()
        };
    }

    /// 查找下一个：在当前可见任务里，从上一次选中的下一条开始轮转。
    /// 复用 `state.visible()` 的过滤顺序，保证「下一个」与眼睛看到的列表一致。
    fn find_next(&mut self) {
        let visible = self.state.visible();
        if visible.is_empty() {
            self.state.find.message = "没有匹配的任务".to_string();
            return;
        }
        let current = self
            .state
            .selected
            .iter()
            .next()
            .and_then(|id| visible.iter().position(|task| &task.id == id));
        let next = match current {
            Some(index) => (index + 1) % visible.len(),
            None => 0,
        };
        let target = visible[next].id.clone();
        self.state.selected.clear();
        self.state.selected.insert(target.clone());
        self.state.anchor = Some(target);
        self.state.find.message = format!("第 {} / {} 项", next + 1, visible.len());
    }

    /// 键盘快捷键。文本输入获得焦点时一律不接管，否则在搜索框里按退格
    /// 会变成「移除任务」。
    fn shortcuts(&self, ctx: &egui::Context) -> Vec<Action> {
        if ctx.egui_wants_keyboard_input() {
            return Vec::new();
        }
        ctx.input(|input| {
            let mut out = Vec::new();
            let command = input.modifiers.command;
            if command {
                if input.key_pressed(egui::Key::N) {
                    out.push(Action::Add);
                }
                if input.key_pressed(egui::Key::Comma) {
                    out.push(Action::OpenSettings);
                }
                if input.key_pressed(egui::Key::Q) {
                    out.push(Action::Quit);
                }
                if input.key_pressed(egui::Key::F) {
                    out.push(Action::OpenFind);
                }
                if input.key_pressed(egui::Key::B) {
                    out.push(Action::OpenBatch);
                }
                if input.key_pressed(egui::Key::R) {
                    out.push(Action::Start);
                }
                if input.key_pressed(egui::Key::P) {
                    out.push(Action::Pause);
                }
                if input.key_pressed(egui::Key::Plus) || input.key_pressed(egui::Key::Equals) {
                    out.push(Action::ZoomIn);
                }
                if input.key_pressed(egui::Key::Minus) {
                    out.push(Action::ZoomOut);
                }
                if input.key_pressed(egui::Key::Num0) {
                    out.push(Action::ZoomReset);
                }
            } else if input.key_pressed(egui::Key::Delete)
                || input.key_pressed(egui::Key::Backspace)
            {
                out.push(Action::Remove);
            } else if input.key_pressed(egui::Key::Space) {
                // 空格 = 暂停/继续切换，和多数下载器一致。
                out.push(Action::Pause);
            }
            out
        })
    }

    fn apply_action(&mut self, ctx: &egui::Context, action: Action) {
        match action {
            Action::Add => self.state.add.open(),
            Action::AddTorrent => self.state.add.open_torrent(),
            Action::Pause => self.act("pause"),
            Action::Resume | Action::Start => self.act("start"),
            Action::Remove => {
                if self.state.selected.is_empty() {
                    self.state.notice = "请先选择任务".to_string();
                } else {
                    self.state.confirm_remove = true;
                }
            }
            Action::Detail => {
                if self.state.selected.len() == 1 {
                    self.state.detail = self.state.selected.iter().next().cloned();
                }
            }
            Action::PauseAll => {
                self.act_all("pause", |state| matches!(state, "active" | "pending"))
            }
            Action::ResumeAll => self.act_all("start", |state| state == "paused"),
            Action::RemoveCompleted => self.act_all("remove", |state| state == "completed"),
            Action::SetPriority(priority) => self.set_priority(priority),
            Action::CopyLink => self.copy_link(ctx),
            Action::OpenFolder => self.reveal(),
            Action::OpenSettings => self.open_settings(),
            Action::OpenQueues => {
                self.refresh_queues();
                self.state.queues_open = true;
            }
            Action::OpenDataDir => {
                if let Err(error) = crate::shell::open_path(&self.data_dir) {
                    self.state.notice = error;
                }
            }
            Action::OpenHomepage => {
                if let Err(error) = crate::shell::open_url(HOMEPAGE) {
                    self.state.notice = error;
                }
            }
            Action::About => self.state.about_open = true,
            Action::OpenShortcuts => self.state.shortcuts_open = true,
            Action::OpenFind => {
                self.state.find.open();
                self.state.find.query = self.state.query.clone();
            }
            Action::OpenBatch => self.state.batch.open(),
            Action::OpenColumns => self.state.columns_open = true,
            Action::OpenRecent => self.state.recent_view = !self.state.recent_view,
            Action::ToggleMini => {
                self.mini_open = !self.mini_open;
                if self.mini_open {
                    self.mini_state.mark_opened();
                }
            }
            Action::TogglePreview => {
                self.state.preview_open = !self.state.preview_open;
                // 关掉时立刻丢掉快照，下一次打开不会先闪一条旧任务。
                if !self.state.preview_open {
                    self.state.preview_task = None;
                }
            }
            Action::FindNext => self.find_next(),
            Action::CheckUpdate => {
                self.state.settings.open = true;
                self.request_check();
            }
            Action::ToggleTheme => self.state.dark_mode = !self.state.dark_mode,
            Action::ZoomIn => self.state.zoom = (self.state.zoom + 0.1).min(2.0),
            Action::ZoomOut => self.state.zoom = (self.state.zoom - 0.1).max(0.5),
            Action::ZoomReset => self.state.zoom = 1.0,
            Action::ToggleQueue { name, start } => self.toggle_queue(&name, start),
            Action::Quit => ctx.send_viewport_cmd(egui::ViewportCommand::Close),
        }
    }

    fn apply_theme(&mut self, ctx: &egui::Context) {
        // 语言切换走设置页下拉改 state.language；在这里同步到 i18n 全局，
        // 下一帧绘制即生效（set_language 幂等，重复调用无副作用）。
        crate::i18n::set_language(self.state.language);
        let wanted = (self.state.dark_mode, self.state.zoom, self.state.accent);
        if self.applied_theme == Some(wanted) {
            return;
        }
        theme::apply(
            ctx,
            self.state.dark_mode,
            self.state.zoom,
            self.state.accent,
        );
        self.applied_theme = Some(wanted);
    }
}

fn act_label(act: &str) -> &'static str {
    match act {
        "pause" => crate::i18n::ts("已暂停"),
        "start" | "resume" => "已开始",
        "remove" | "delete" => crate::i18n::ts("已移除"),
        _ => "已执行",
    }
}

/// 从 `/rules` 的 `categories` 字段读取自定义分类；后端没提供时返回空。
fn custom_categories(runtime: &siphon_app::Runtime) -> Vec<CategoryNode> {
    let rules: Value = runtime.face.rules();
    let mut nodes = crate::model::builtin_tree();
    if let Some(list) = rules.get("categories").and_then(Value::as_array) {
        for entry in list {
            let Some(key) = entry.get("key").and_then(Value::as_str) else {
                continue;
            };
            if nodes.iter().any(|node| node.key == key) {
                continue;
            }
            let label = entry
                .get("name")
                .and_then(Value::as_str)
                .unwrap_or(key)
                .to_string();
            nodes.push(CategoryNode {
                key: key.to_string(),
                label,
            });
        }
    }
    nodes
}

/// 把对话框内容折成一次添加请求。
///
/// 抽成纯函数是为了可断言**字段名**：这些键必须是控制面认识的
/// （`category` / `queue` / `paused`），写错一个字符界面上不会报错，
/// 只会「勾了也不生效」。
fn add_request(dialog: &crate::model::AddDialog) -> Result<AddRequest, String> {
    let url = dialog.url.trim().to_string();
    if url.is_empty() {
        return Err("请输入链接".to_string());
    }
    let mut raw = json!({ "url": url });
    let name = dialog.name.trim();
    if !name.is_empty() {
        raw["name"] = json!(name);
    }
    if !dialog.category.trim().is_empty() {
        raw["category"] = json!(dialog.category.trim());
    }
    if !dialog.queue.trim().is_empty() {
        raw["queue"] = json!(dialog.queue.trim());
    }
    if dialog.start_paused {
        raw["paused"] = json!(true);
    }
    Ok(AddRequest {
        url,
        name: (!name.is_empty()).then(|| name.to_string()),
        raw,
        ..AddRequest::default()
    })
}

impl eframe::App for SiphonApp {
    fn ui(&mut self, ui: &mut egui::Ui, _frame: &mut eframe::Frame) {
        self.apply_theme(ui.ctx());
        let p = theme::pal(ui);
        ui.painter().rect_filled(ui.max_rect(), 0, p.bg);

        let mut actions = self.shortcuts(ui.ctx());

        egui::Panel::top("menu-bar")
            .exact_size(theme::MENUBAR_H)
            .frame(
                egui::Frame::new()
                    .fill(p.panel)
                    .inner_margin(egui::Margin::symmetric(10, 1)),
            )
            .show(ui, |ui| toolbar::menu(ui, &self.state, &mut actions));

        egui::Panel::top("toolbar")
            .exact_size(theme::TOOLBAR_H)
            .frame(
                egui::Frame::new()
                    .fill(p.panel)
                    .inner_margin(egui::Margin::symmetric(14, 9)),
            )
            .show(ui, |ui| toolbar::show(ui, &mut self.state, &mut actions));

        egui::Panel::bottom("status-bar")
            .exact_size(theme::STATUS_H)
            .frame(
                egui::Frame::new()
                    .fill(p.panel)
                    .inner_margin(egui::Margin::symmetric(14, 4)),
            )
            .show(ui, |ui| {
                if let Some(status) =
                    status_bar::show(ui, &self.state, &self.rest, self.mcp.as_deref())
                {
                    actions.push(match status {
                        status_bar::StatusAction::OpenSettings => Action::OpenSettings,
                        status_bar::StatusAction::OpenQueues => Action::OpenQueues,
                        status_bar::StatusAction::ToggleTheme => Action::ToggleTheme,
                    });
                }
            });

        egui::Panel::left("sidebar")
            .exact_size(theme::SIDEBAR_W)
            .resizable(false)
            .frame(
                egui::Frame::new()
                    .fill(p.sidebar)
                    .inner_margin(egui::Margin::symmetric(10, 10)),
            )
            .show(ui, |ui| {
                sidebar::show(ui, &mut self.state, &self.categories, &mut actions)
            });

        egui::CentralPanel::default()
            .frame(
                egui::Frame::new()
                    .fill(p.panel)
                    .inner_margin(egui::Margin::ZERO),
            )
            .show(ui, |ui| {
                if self.state.recent_view {
                    // 历史记录是主列表的另一种读法，嵌在内容区而不是另开一扇窗。
                    recent::hint(ui, &mut self.state);
                    recent::show(ui, &mut self.state);
                } else {
                    // 预览窗格先占右侧宽度，表格在剩下的区域里排版。
                    actions.extend(preview::show(ui, &mut self.state));
                    let outcome = task_table::show(ui, &mut self.state);
                    if let Some(id) = outcome.opened {
                        self.state.detail = Some(id);
                    }
                    actions.extend(outcome.actions);
                }
            });

        if dialogs::show_add(ui, &mut self.state).is_some() {
            self.submit_add();
        }
        let queue_names: Vec<String> = self
            .state
            .queues
            .iter()
            .map(|queue| queue.name.clone())
            .collect();
        if let Some(links) = dialogs::show_batch(ui, &mut self.state, &queue_names) {
            self.submit_batch(links);
        }
        let find = dialogs::show_find(ui, &mut self.state);
        if find.next {
            // 查询串即时生效：用户边输入边按「下一个」，不必先回车。
            self.state.query = self.state.find.query.clone();
            self.find_next();
        }
        if let Some(confirm) = dialogs::confirm_remove(ui, &mut self.state)
            && confirm
        {
            self.act("remove");
        }
        dialogs::about(ui, &mut self.state);
        dialogs::show_shortcuts(ui, &mut self.state);
        dialogs::show_columns(ui, &mut self.state);

        // 设置窗口：动作由绘制层返回，app 层翻译成后端读写。
        let info = settings::AppInfo {
            rest: &self.rest,
            mcp: self.mcp.as_deref(),
            data_dir: &self.data_dir.display().to_string(),
            version: env!("CARGO_PKG_VERSION"),
        };
        if let Some(action) = settings::show(ui, &mut self.state, &info) {
            match action {
                settings::SettingsAction::Reload => self.reload_settings(),
                settings::SettingsAction::Save => self.save_settings(),
                settings::SettingsAction::ClearCookies => match self.runtime.face.clear_cookies() {
                    Ok(outcome) => {
                        self.state.settings.reload(&outcome.config);
                        self.state.notice = "已清空 Cookie 缓存".to_string();
                    }
                    Err(error) => self.state.notice = error,
                },
                settings::SettingsAction::CheckUpdate => self.request_check(),
                settings::SettingsAction::ApplyUpdateSource => self.apply_update_source(),
                settings::SettingsAction::SetAutoCheck(enabled) => self.set_auto_check(enabled),
                settings::SettingsAction::UpdateQueue {
                    name,
                    max_concurrent,
                    active,
                } => {
                    let patch = siphon_api::QueuePatch {
                        max_concurrent,
                        active,
                        ..Default::default()
                    };
                    match self.runtime.face.update_queue(&name, &patch) {
                        Ok(outcome) => {
                            // 马上用应答里的整表更新，不必等下一帧的 `/queues` 轮询。
                            self.state.queues = outcome.queues;
                            self.state.global_concurrent = outcome.global_concurrent;
                            if let Some(note) = outcome.notes.first() {
                                self.state.notice = note.clone();
                            }
                        }
                        Err(error) => {
                            self.state.notice = error;
                            // 失败后立刻重读，界面不要停在用户以为改成功的状态。
                            self.state.queues = self.runtime.face.queues().1;
                        }
                    }
                }
                settings::SettingsAction::ConfirmInstall => {
                    if self.state.update.can_install() {
                        self.state.update.confirm = true;
                    }
                }
                settings::SettingsAction::InstallUpdate => self.start_install(),
                settings::SettingsAction::CancelInstall => self.state.update.confirm = false,
                settings::SettingsAction::OpenDataDir => {
                    if let Err(error) = crate::shell::open_path(&self.data_dir) {
                        self.state.notice = error;
                    }
                }
                settings::SettingsAction::CopyText(text) => {
                    ui.ctx().copy_text(text);
                    self.state.notice = "已复制到剪贴板".to_string();
                }
                settings::SettingsAction::OpenUrl(url) => {
                    if let Err(error) = crate::shell::open_url(&url) {
                        self.state.notice = error;
                    }
                }
            }
        }

        // 下载小窗：延迟视口必须每帧重发，否则下一帧 egui 会认为它已关闭。
        if self.mini_open {
            let state = std::sync::Arc::clone(&self.mini_state);
            let tx = self.mini_tx.clone();
            let viewport_id = Self::mini_viewport_id();
            let builder = egui::ViewportBuilder::default()
                .with_title("Siphon 小窗")
                .with_inner_size([330.0, 470.0])
                .with_min_inner_size([280.0, 200.0])
                .with_always_on_top()
                .with_taskbar(false);
            ui.ctx()
                .show_viewport_deferred(viewport_id, builder, move |ui, _class| {
                    mini::draw(ui, &state, &tx, viewport_id);
                });
        }

        actions.extend(queues::show(ui, &mut self.state));

        // 详情窗口：按 id 回查当前任务，刷新后仍跟着同一任务；BT 详情按需取。
        let target = self.state.detail.clone();
        let detail_data = target.as_ref().and_then(|id| {
            // 优先用完整体（带落点）；拿不到时退回列表视图，窗口至少还能显示
            // 状态与进度，而不是变成空白。
            let task = self
                .state
                .detail_task
                .clone()
                .filter(|task| &task.id == id)
                .or_else(|| {
                    self.state
                        .tasks
                        .iter()
                        .find(|task| &task.id == id)?
                        .clone()
                        .into()
                })?;
            let torrent = self.runtime.face.torrent(id);
            Some((task, torrent))
        });
        let detail_view = detail_data
            .as_ref()
            .map(|(task, torrent)| detail::DetailData {
                task,
                torrent: torrent.as_ref(),
            });
        let detail_outcome = detail::show(ui, &mut self.state, detail_view);
        actions.extend(detail_outcome.actions);
        if let (Some(indexes), Some(id)) = (detail_outcome.torrent_select, target.as_ref()) {
            let outcome = self.runtime.face.torrent_select(id, &indexes);
            self.state.notice = if outcome.done {
                format!("已更新文件选择（{} 个）", indexes.len())
            } else {
                format!("文件选择未能更新：{}", outcome.why.unwrap_or_default())
            };
        }
        if let Some(id) = detail_outcome.torrent_recheck.as_ref() {
            let outcome = self.runtime.face.torrent_recheck(id);
            self.state.notice = if outcome.done {
                "已开始重校验".to_string()
            } else {
                format!("重校验未能开始：{}", outcome.why.unwrap_or_default())
            };
        }

        for action in actions {
            self.apply_action(ui.ctx(), action);
        }
    }

    fn logic(&mut self, ctx: &egui::Context, _frame: &mut eframe::Frame) {
        // 拖放：文件走 file:// 链接交给已有的添加链路（单文件填添加框、
        // 多文件填批量框），不在这里直接下载 —— 分类/落点要让用户确认。
        let dropped: Vec<String> = ctx.input(|input| {
            input
                .raw
                .dropped_files
                .iter()
                .map(|file| file.path())
                .filter(|path| !path.as_os_str().is_empty())
                .map(|path| {
                    let absolute =
                        std::fs::canonicalize(path).unwrap_or_else(|_| path.to_path_buf());
                    format!("file://{}", absolute.display())
                })
                .collect()
        });
        if dropped.len() == 1 {
            self.state.add.url = dropped.into_iter().next().unwrap();
            self.state.add.open();
            ctx.request_repaint();
        } else if dropped.len() > 1 {
            self.state.batch.text = dropped.join("\n");
            self.state.batch.open();
            ctx.request_repaint();
        }

        // 刷新节拍。**每一帧都要重新上弦**：只在真正刷新时请求重绘的话，
        // 只要有一次提前到来的帧（小窗创建、输入事件）落在两个节拍之间，
        // 这一帧就不会重新请求重绘 —— 之后主窗口再也没有任何东西唤醒它，
        // 界面就此冻死（实测：打开小窗后主窗口停止刷新）。
        let now = std::time::Instant::now();
        match self.next_refresh {
            Some(deadline) if now < deadline => ctx.request_repaint_after(deadline - now),
            _ => {
                self.refresh();
                self.runtime.tick();
                self.persist_preferences();
                self.next_refresh = Some(now + Duration::from_millis(500));
                ctx.request_repaint_after(Duration::from_millis(500));
            }
        }
        // 更新事件每帧都查：检查/下载可能随时完成，不该等到下一个 500 ms。
        self.apply_update_events(ctx);
        self.apply_mini_commands(ctx);
        while let Ok(result) = self.add_rx.try_recv() {
            match result {
                AddResult::Ok(id) => {
                    self.state.notice = format!("已添加任务：{id}");
                    self.refresh();
                }
                AddResult::Err(error) => self.state.notice = format!("添加失败：{error}"),
            }
        }
    }
}

/// 启动后端并打开窗口。`eframe::run_native` 返回错误时由入口打印。
pub fn launch(options: siphon_app::Options) -> Result<(), Box<dyn std::error::Error>> {
    let runtime = siphon_app::start(options)?;
    let mut native_options = eframe::NativeOptions {
        viewport: egui::ViewportBuilder::default()
            .with_title("Siphon")
            .with_inner_size([1180.0, 760.0])
            .with_min_inner_size([860.0, 540.0])
            .with_icon(app_icon()),
        ..Default::default()
    };
    native_options.renderer = eframe::Renderer::Glow;
    eframe::run_native(
        "Siphon",
        native_options,
        Box::new(move |cc| {
            let ctx = cc.egui_ctx.clone();
            Ok(Box::new(SiphonApp::new(runtime, &ctx)))
        }),
    )?;
    Ok(())
}

/// 应用图标（内嵌 PNG）。
///
/// **必须显式给**：eframe 在 `viewport.icon` 为 `None` 时会拿 **egui 的默认图标**
/// 调 `NSApp.setApplicationIconImage()`，运行时把 bundle 里的 `AppIcon.icns`
/// 覆盖掉 —— 于是 Dock 上显示成 egui 的黑色六边形而不是 Siphon 的图标。
/// 这不是图标缓存问题，重置 LaunchServices 也不会恢复。
fn app_icon() -> std::sync::Arc<egui::IconData> {
    let png = include_bytes!("../assets/icon.png");
    std::sync::Arc::new(eframe::icon_data::from_png_bytes(png).expect("内嵌图标必须是合法 PNG"))
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::path::PathBuf;

    #[test]
    fn add_request_uses_the_field_names_the_backend_reads() {
        let dialog = crate::model::AddDialog {
            url: "  https://example.com/a.mp3  ".to_string(),
            category: "music".to_string(),
            queue: "main".to_string(),
            start_paused: true,
            ..Default::default()
        };
        let request = add_request(&dialog).unwrap();
        assert_eq!(request.url, "https://example.com/a.mp3");
        assert_eq!(request.raw["category"], json!("music"));
        assert_eq!(request.raw["queue"], json!("main"));
        // 「添加后暂停」必须落在 `paused`；写成 `later` 之类的别名后端不认。
        assert_eq!(request.raw["paused"], json!(true));
        assert!(request.raw.get("later").is_none());

        // 空链接直接报错，不发请求。
        let blank = crate::model::AddDialog {
            url: "   ".to_string(),
            ..Default::default()
        };
        assert!(add_request(&blank).is_err());

        // 留空的可选字段不该以空串下发：空分类会挡住后端的扩展名推导。
        let sparse = crate::model::AddDialog {
            url: "https://example.com/b.bin".to_string(),
            ..Default::default()
        };
        let request = add_request(&sparse).unwrap();
        assert!(request.raw.get("category").is_none());
        assert!(request.raw.get("queue").is_none());
        assert!(request.name.is_none());
    }

    /// 从路径构造最小 options，避免测试依赖真实数据目录。
    fn test_options(dir: PathBuf) -> siphon_app::Options {
        siphon_app::Options {
            data_dir: dir,
            enable_bt: false,
            enable_mcp: false,
            ..Default::default()
        }
    }

    #[test]
    fn gui_reuses_headless_argument_parser() {
        let base = test_options(PathBuf::from("/tmp/siphon-ui-test"));
        let parsed = parse_args(&["--port".into(), "0".into()], base.clone())
            .unwrap()
            .unwrap();
        assert_eq!(parsed.rest_port, 0);
        assert!(!parsed.enable_bt);
        assert!(
            parse_args(&["--help".into()], base.clone())
                .unwrap()
                .is_none()
        );
        assert!(parse_args(&["--port".into(), "bad".into()], base).is_err());
    }

    #[test]
    fn action_labels_never_leak_raw_command_names() {
        // 状态栏会给用户看这些词，不能出现 "pause"/"remove" 这种英文命令。
        for act in ["pause", "start", "resume", "remove", "delete"] {
            let label = act_label(act);
            assert!(
                label.chars().all(|ch| !ch.is_ascii_alphabetic()),
                "{act} 的文案没翻译：{label}"
            );
        }
    }
}
