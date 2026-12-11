//! 应用外壳：启动后端 → eframe 主循环 → 把用户操作翻译成控制面调用。
//!
//! # 线程模型
//!
//! `logic()` 每 500 ms 从 `ControlBackend` 拉一次任务快照；快照读取是内存操作，
//! 可以直接在主线程做。**只有 `add`（可能触发 yt-dlp 解析与文件名探测）走后台
//! 线程**，结果经 channel 回传，避免阻塞 UI 帧。暂停/继续/删除是内存操作，
//! 也在主线程直接执行，但结果一律写进 `notice`，不允许静默失败。

use std::sync::{Arc, mpsc};
use std::time::Duration;

use serde_json::{Value, json};
use siphon_api::control::{ActOutcome, AddRequest, ConfigView};
use siphon_core::mdm_contract::AddAnswer;

use crate::model::{CategoryNode, UiState, build_config_patch};
use crate::views::{detail, dialogs, settings, sidebar, status_bar, task_table, toolbar};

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

pub struct SiphonApp {
    runtime: siphon_app::Runtime,
    state: UiState,
    categories: Vec<CategoryNode>,
    add_tx: mpsc::Sender<AddRequest>,
    add_rx: mpsc::Receiver<AddResult>,
    next_refresh: Option<std::time::Instant>,
    /// 上次已应用到 egui 的主题/缩放，避免每帧重设 visuals（egui 会重建样式）。
    applied_theme: Option<(bool, f32)>,
    /// REST 与 MCP 的展示地址（在 creator 里拿到 runtime 后填）。
    rest: String,
    mcp: Option<String>,
    /// GUI 私有偏好文件（数据目录下），只存主题/缩放，不进控制面。
    preferences_path: std::path::PathBuf,
    /// 上次写盘的偏好，避免每次缩放都落盘。
    saved_preferences: crate::preferences::Preferences,
}

impl SiphonApp {
    fn new(runtime: siphon_app::Runtime, ctx: &egui::Context) -> Self {
        let (add_tx, request_rx) = mpsc::channel::<AddRequest>();
        let (result_tx, result_rx) = mpsc::channel::<AddResult>();
        let backend = Arc::clone(&runtime.face);
        let ctx_for_worker = ctx.clone();
        std::thread::Builder::new()
            .name("siphon-add".into())
            .spawn(move || {
                while let Ok(request) = request_rx.recv() {
                    let answer: AddAnswer = backend.add(&request);
                    let result = if answer.ok {
                        AddResult::Ok(answer.id.unwrap_or_else(|| "已加入队列".to_string()))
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
        let preferences_path = runtime.options.data_dir.join("ui-preferences.json");
        let saved_preferences = crate::preferences::load(&preferences_path);
        let mut state = UiState::new();
        state.dark_mode = saved_preferences.dark_mode;
        state.zoom = saved_preferences.zoom;

        Self {
            runtime,
            state,
            categories,
            add_tx,
            add_rx: result_rx,
            next_refresh: None,
            applied_theme: None,
            rest,
            mcp,
            preferences_path,
            saved_preferences,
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

    /// 外观偏好变化才写盘：与后端 `tick()` 共用同一 500 ms 合并节奏。
    fn persist_preferences(&mut self) {
        let wanted = crate::preferences::Preferences {
            dark_mode: self.state.dark_mode,
            zoom: self.state.zoom,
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
        // 清理已经不存在的选中项，避免「选了 3 项但只剩 1 项」的幽灵计数。
        let alive: std::collections::BTreeSet<String> = self
            .state
            .tasks
            .iter()
            .map(|task| task.id.clone())
            .collect();
        self.state.selected.retain(|id| alive.contains(id));
    }

    fn act(&mut self, act: &str) {
        let ids = self.state.selected_ids();
        if ids.is_empty() {
            self.state.notice = "请先选择任务".to_string();
            return;
        }
        let outcome: ActOutcome = self.runtime.face.act(act, &ids);
        self.state.notice = if outcome.done {
            format!("已执行：{act}（{} 项）", ids.len())
        } else {
            format!("{act} 未能执行：{}", outcome.why.unwrap_or_default())
        };
        self.refresh();
    }

    fn submit_add(&mut self) {
        let dialog = &self.state.add;
        let url = dialog.url.trim().to_string();
        if url.is_empty() {
            self.state.add.error = "请输入链接".to_string();
            return;
        }
        let mut raw = json!({"url": url});
        if !dialog.name.trim().is_empty() {
            raw["name"] = json!(dialog.name.trim());
        }
        if !dialog.category.trim().is_empty() {
            raw["category"] = json!(dialog.category.trim());
        }
        if !dialog.queue.trim().is_empty() {
            raw["queue"] = json!(dialog.queue.trim());
        }
        if dialog.start_paused {
            raw["later"] = json!(true);
        }
        let request = AddRequest {
            url,
            name: if dialog.name.trim().is_empty() {
                None
            } else {
                Some(dialog.name.trim().to_string())
            },
            raw,
            ..AddRequest::default()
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

    fn apply_action(&mut self, action: toolbar::Action) {
        match action {
            toolbar::Action::Add => self.state.add.open(),
            toolbar::Action::Pause => self.act("pause"),
            toolbar::Action::Resume => self.act("resume"),
            toolbar::Action::Start => self.act("start"),
            toolbar::Action::Remove => self.act("remove"),
            toolbar::Action::Detail => {
                self.state.detail = self.state.selected.iter().next().cloned();
            }
            toolbar::Action::Settings => self.open_settings(),
            toolbar::Action::ToggleTheme => self.state.dark_mode = !self.state.dark_mode,
            toolbar::Action::ZoomIn => self.state.zoom = (self.state.zoom + 0.1).min(2.0),
            toolbar::Action::ZoomOut => self.state.zoom = (self.state.zoom - 0.1).max(0.5),
            toolbar::Action::ZoomReset => self.state.zoom = 1.0,
        }
    }

    fn apply_theme(&mut self, ctx: &egui::Context) {
        let wanted = (self.state.dark_mode, self.state.zoom);
        if self.applied_theme == Some(wanted) {
            return;
        }
        ctx.set_zoom_factor(self.state.zoom);
        let visuals = if self.state.dark_mode {
            egui::Visuals::dark()
        } else {
            egui::Visuals::light()
        };
        ctx.set_visuals(visuals);
        self.applied_theme = Some(wanted);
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

impl eframe::App for SiphonApp {
    fn ui(&mut self, ui: &mut egui::Ui, _frame: &mut eframe::Frame) {
        self.apply_theme(ui.ctx());
        egui::CentralPanel::default().show(ui, |ui| {
            if let Some(action) = toolbar::show(ui, &mut self.state) {
                self.apply_action(action);
            }
            ui.separator();
            ui.horizontal_top(|ui| {
                let sidebar_width = 150.0;
                ui.allocate_ui_with_layout(
                    [sidebar_width, ui.available_height()].into(),
                    egui::Layout::top_down(egui::Align::LEFT),
                    |ui| {
                        egui::Frame::new().show(ui, |ui| {
                            sidebar::show(ui, &mut self.state, &self.categories);
                        });
                    },
                );
                ui.separator();
                ui.vertical(|ui| {
                    if let Some(id) = task_table::show(ui, &mut self.state) {
                        self.state.detail = Some(id);
                    }
                });
            });
            ui.separator();
            status_bar::show(ui, &self.state, &self.rest, self.mcp.as_deref());
        });

        if dialogs::show_add(ui, &mut self.state).is_some() {
            self.submit_add();
        }
        if let Some(confirm) = dialogs::confirm_remove(ui, &mut self.state)
            && confirm
        {
            self.act("remove");
        }

        // 设置窗口：动作由绘制层返回，app 层翻译成后端读写。
        if let Some(action) = settings::show(ui, &mut self.state) {
            match action {
                settings::SettingsAction::Reload => self.reload_settings(),
                settings::SettingsAction::Save => self.save_settings(),
            }
        }

        // 详情窗口：按 id 回查当前任务，刷新后仍跟着同一任务；BT 详情按需取。
        // 先把目标克隆成拥有值，避免持有 state.tasks 的引用跨越 `&mut state`。
        let target = self.state.detail.clone();
        let detail = target.as_ref().and_then(|id| {
            let task = self.state.tasks.iter().find(|task| &task.id == id)?.clone();
            let torrent = self.runtime.face.torrent(id);
            Some((task, torrent))
        });
        let detail_view = detail.as_ref().map(|(task, torrent)| detail::DetailData {
            task,
            torrent: torrent.as_ref(),
        });
        detail::show(ui, &mut self.state, detail_view);
    }

    fn logic(&mut self, ctx: &egui::Context, _frame: &mut eframe::Frame) {
        let now = std::time::Instant::now();
        if self.next_refresh.is_none_or(|deadline| now >= deadline) {
            self.refresh();
            self.runtime.tick();
            self.persist_preferences();
            self.next_refresh = Some(now + Duration::from_millis(500));
            ctx.request_repaint_after(Duration::from_millis(500));
        }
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
            .with_inner_size([1160.0, 720.0])
            .with_min_inner_size([820.0, 520.0]),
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

#[cfg(test)]
mod tests {
    use super::*;
    use std::path::PathBuf;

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
}
