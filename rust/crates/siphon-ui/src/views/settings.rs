//! 设置窗口：把后端 `/config` 的值呈现为可编辑表单，另有外观、连接、更新、
//! 关于四个只读/即时生效的分节。
//!
//! 绘制层只收集编辑与按钮意图，真正的校验在 `model::build_config_patch`、
//! 写入在 `app::save_settings`（调 `ControlBackend::set_config`）。这样「显示
//! 的值」与「后端真值」永远同源，不会出现界面显示已保存但后端没改的幽灵。
//!
//! 分两类，界面上写明白：
//! - **要点保存**：常规（下载目录 / 并发）、速度（限速 / 乌龟 / 只在用电脑时）、
//!   保存与分类（自动归类开关 / 每个分类的子目录名）、网络代理（直连 / 手动 / 系统）、
//!   协议网关（IPFS 网关 / S3 端点与凭据）；
//! - **即时生效**：外观（深浅色、缩放）、连接（复制地址）、更新（更新源、
//!   自动检查）、关于（打开链接）。

use egui::{RichText, Sense, Stroke, Ui, vec2};

use crate::model::UiState;
use crate::theme;

/// 窗口外才知道的事实（由 app 层传入）。
pub struct AppInfo<'a> {
    pub rest: &'a str,
    pub mcp: Option<&'a str>,
    pub data_dir: &'a str,
    pub version: &'a str,
}

/// 分节标题：标题 + 一条通栏细线。设置窗口的分节此前只靠间距，长表单里
/// 很容易把「常规」的字段和「更新」的开关看成同一组。
fn section(ui: &mut Ui, title: &str, note: Option<&str>, p: &theme::Palette) {
    ui.add_space(14.0);
    ui.horizontal(|ui| {
        ui.label(
            RichText::new(title)
                .font(theme::strong())
                .strong()
                .color(p.text),
        );
        if let Some(note) = note {
            ui.label(RichText::new(note).font(theme::small()).color(p.faint));
        }
    });
    ui.add_space(3.0);
    let (rect, _) = ui.allocate_exact_size(vec2(ui.available_width(), 1.0), Sense::hover());
    ui.painter()
        .hline(rect.x_range(), rect.center().y, Stroke::new(1.0, p.border));
    ui.add_space(8.0);
}

/// 字段标题：比正文小一号的次要色，避免和输入内容抢注意力。
fn field_label(ui: &mut Ui, text: &str, p: &theme::Palette) {
    ui.label(RichText::new(text).font(theme::small()).color(p.muted));
}

/// 本帧用户点了什么。除 `Reload`/`Save` 外都由 app 层翻译成动作。
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum SettingsAction {
    Reload,
    Save,
    CheckUpdate,
    ApplyUpdateSource,
    SetAutoCheck(bool),
    /// 展开安装确认（不是直接开始下载）。
    ConfirmInstall,
    InstallUpdate,
    CancelInstall,
    /// 打开数据目录。
    OpenDataDir,
    /// 复制一段文本到剪贴板。
    CopyText(String),
    /// 在浏览器里打开链接。
    OpenUrl(String),
    /// 清空按主机 Cookie 罐（ destructive 动作，需二次确认前的直接触发）。
    ClearCookies,
    /// 改队列参数（并发 ± / 启停）。`None` 的字段表示这一项不动。
    UpdateQueue {
        name: String,
        max_concurrent: Option<usize>,
        active: Option<bool>,
    },
}

/// 返回本帧的动作；窗口未打开或没有按钮被点时为 `None`。
pub fn show(ui: &mut Ui, state: &mut UiState, info: &AppInfo) -> Option<SettingsAction> {
    if !state.settings.open {
        return None;
    }
    let mut action = None;
    let mut close_clicked = false;
    let mut window_open = true;
    egui::Window::new("设置")
        .open(&mut window_open)
        .collapsible(false)
        .resizable(true)
        .default_size([540.0, 640.0])
        .anchor(egui::Align2::CENTER_CENTER, [0.0, 0.0])
        .show(ui.ctx(), |ui| {
            ui.set_width(500.0);
            let p = theme::pal(ui);
            egui::ScrollArea::vertical()
                .auto_shrink([false, false])
                .max_height(600.0)
                .show(ui, |ui| {
                    general_section(ui, &mut state.settings, &p);
                    speed_section(ui, &mut state.settings, &p);
                    save_section(ui, &mut state.settings, &p);
                    network_section(ui, &mut state.settings, &p);
                    gateway_section(ui, &mut state.settings, &p);
                    site_rules_section(ui, &mut state.settings, &mut action, &p);
                    site_logins_section(ui, &mut state.settings, &p);
                    debrid_section(ui, &mut state.settings, &mut action, &p);
                    ui.add_space(14.0);
                    ui.horizontal(|ui| {
                        let save = ui.add(
                            egui::Button::new(
                                RichText::new(crate::i18n::ts("保存"))
                                    .font(theme::strong())
                                    .color(p.on_accent),
                            )
                            .fill(p.accent)
                            .min_size(vec2(84.0, 28.0)),
                        );
                        if save.clicked() {
                            action = Some(SettingsAction::Save);
                        }
                        if ui.button("重新读取").clicked() {
                            action = Some(SettingsAction::Reload);
                        }
                        if ui.button("关闭").clicked() {
                            close_clicked = true;
                        }
                    });
                    ui.label(
                        RichText::new(
                            "「常规」「速度」「保存与分类」需要点保存；下面各分节改完即生效。",
                        )
                        .font(theme::small())
                        .color(p.faint),
                    );

                    appearance_section(ui, state, &p);
                    queues_section(ui, state, &mut action, &p);
                    connection_section(ui, info, &mut action, &p);
                    update_section(ui, &mut state.update, &mut action, &p);
                    about_section(ui, info, &mut action, &p);
                });
        });
    if close_clicked || !window_open {
        state.settings.open = false;
        // 关窗口即放弃未确认的安装，避免下次打开时突然出现一个待确认弹层。
        state.update.confirm = false;
    }
    action
}

/// 常规：下载目录、并发、冲突策略。
fn general_section(ui: &mut Ui, settings: &mut crate::model::SettingsDialog, p: &theme::Palette) {
    section(ui, "常规", None, p);

    field_label(ui, "下载目录", p);
    ui.add(
        egui::TextEdit::singleline(&mut settings.download_directory).desired_width(f32::INFINITY),
    );

    ui.add_space(8.0);
    field_label(ui, "全局并发（留空表示不修改）", p);
    ui.add(
        egui::TextEdit::singleline(&mut settings.global_concurrent)
            .hint_text("例如 4")
            .desired_width(f32::INFINITY),
    );

    ui.add_space(8.0);
    ui.horizontal(|ui| {
        field_label(ui, "文件名冲突", p);
        ui.label(
            RichText::new(&settings.conflict_policy)
                .font(theme::small())
                .color(p.muted),
        )
        .on_hover_text("Rust 版固定为自动重命名，不能改成跳过或覆盖");
    });

    if !settings.error.is_empty() {
        ui.add_space(6.0);
        ui.colored_label(p.danger, &settings.error);
    }
    for note in &settings.notes {
        ui.colored_label(p.warning, note);
    }
}

/// 速度：手动限速、乌龟限速、「只在用电脑时」开关，以及实际生效值。
fn speed_section(ui: &mut Ui, settings: &mut crate::model::SettingsDialog, p: &theme::Palette) {
    section(ui, crate::i18n::ts("速度"), Some("留空 = 不限速"), p);

    field_label(ui, "全局限速（字节/秒）", p);
    ui.add(
        egui::TextEdit::singleline(&mut settings.speed_limit)
            .hint_text("留空 = 不限速")
            .desired_width(f32::INFINITY),
    );

    ui.add_space(8.0);
    field_label(ui, "乌龟模式限速（字节/秒）", p);
    ui.add(
        egui::TextEdit::singleline(&mut settings.turtle_limit)
            .hint_text("留空 = 不开乌龟模式")
            .desired_width(f32::INFINITY),
    );

    ui.add_space(6.0);
    ui.checkbox(
        &mut settings.only_when_active,
        "只在用电脑时限速（离开电脑时放开全速）",
    );

    ui.add_space(6.0);
    ui.horizontal(|ui| {
        field_label(ui, "当前生效", p);
        let text = if settings.effective_speed_limit.is_empty() {
            "不限速".to_string()
        } else {
            format!("{} 字节/秒", settings.effective_speed_limit)
        };
        ui.label(RichText::new(text).font(theme::number()).color(p.muted));
        ui.label(
            RichText::new(if settings.user_active {
                "（检测到你在电脑前）"
            } else {
                "（检测到你离开了电脑）"
            })
            .font(theme::small())
            .color(p.faint),
        );
    });
}

/// 保存与分类：新任务按分类落到子目录。
///
/// 只给「开关 + 每个分类的目录名」两件事：真正决定落点的规则（显式分类优先、
/// 否则按扩展名派生、目录名只能是单层）都统一在后端，界面不再抄一份判定。
fn save_section(ui: &mut Ui, settings: &mut crate::model::SettingsDialog, p: &theme::Palette) {
    section(ui, "保存与分类", Some("只影响之后的新任务"), p);
    ui.checkbox(
        &mut settings.auto_categorize,
        crate::i18n::ts("按类型自动归类子文件夹"),
    );
    if !settings.auto_categorize {
        ui.label(
            RichText::new("关闭时所有新任务都存到上面「常规」里的下载目录。")
                .font(theme::small())
                .color(p.faint),
        );
        return;
    }

    ui.add_space(4.0);
    // 固定顺序，避免 BTreeMap 的字典序把「视频」排到「压缩包」前面跳来跳去。
    for key in [
        "compressed",
        "documents",
        "music",
        "programs",
        "video",
        "torrents",
    ] {
        let Some(folder) = settings.category_folders.get_mut(key) else {
            continue;
        };
        ui.horizontal(|ui| {
            ui.add_sized(
                [72.0, 20.0],
                egui::Label::new(
                    RichText::new(crate::format::category_label(key))
                        .font(theme::small())
                        .color(p.muted),
                ),
            );
            ui.add(
                egui::TextEdit::singleline(folder)
                    .hint_text("留空 = 下载根目录")
                    .desired_width(f32::INFINITY),
            );
        });
    }
    ui.add_space(4.0);
    ui.label(
        RichText::new(
            "「通用」始终存到下载根目录。BT / 磁力任务由 librqbit 决定落点，暂时不会进子目录。",
        )
        .font(theme::small())
        .color(p.faint),
    );
}

/// 网络代理：直连 / 手动 / 系统三种模式。
///
/// 只画「模式 + 手动代理的四项 + 旁路」：某主机该不该走代理、回环永远直连、
/// PAC 不求值这些规则全在后端（`ProxySettings::route`），界面不抄第二份判定。
fn network_section(ui: &mut Ui, settings: &mut crate::model::SettingsDialog, p: &theme::Palette) {
    section(ui, crate::i18n::ts("网络代理"), Some("改完点下面的保存"), p);
    ui.horizontal(|ui| {
        field_label(ui, "模式", p);
        for (value, label, hint) in [
            ("off", "直连", "不走代理"),
            ("manual", "手动", "自己填代理地址"),
            ("system", "系统", "读系统代理设置（PAC 不求值）"),
        ] {
            ui.selectable_value(&mut settings.proxy_mode, value.to_string(), label)
                .on_hover_text(hint);
        }
    });

    if settings.proxy_mode == "system" && settings.proxy_pac_unevaluated {
        ui.colored_label(
            p.warning,
            "系统只配置了 PAC 脚本：本实现不求值 JS，代理不会生效（/rules 也如实这么报）",
        );
    }

    if settings.proxy_mode == "manual" {
        ui.horizontal(|ui| {
            field_label(ui, crate::i18n::ts("类型"), p);
            ui.selectable_value(&mut settings.proxy_kind, "http".to_string(), "HTTP");
            ui.selectable_value(&mut settings.proxy_kind, "socks5".to_string(), "SOCKS5");
        });
        ui.horizontal(|ui| {
            field_label(ui, crate::i18n::ts("主机"), p);
            ui.add(
                egui::TextEdit::singleline(&mut settings.proxy_host)
                    .hint_text("127.0.0.1")
                    .desired_width(180.0),
            );
            field_label(ui, crate::i18n::ts("端口"), p);
            ui.add(
                egui::TextEdit::singleline(&mut settings.proxy_port)
                    .hint_text("7890")
                    .desired_width(72.0),
            );
        });
        ui.horizontal(|ui| {
            field_label(ui, "用户名", p);
            ui.add(
                egui::TextEdit::singleline(&mut settings.proxy_username)
                    .hint_text("留空表示代理不需要认证")
                    .desired_width(180.0),
            );
        });
        ui.horizontal(|ui| {
            field_label(ui, "密码", p);
            ui.add(
                egui::TextEdit::singleline(&mut settings.proxy_password)
                    .password(true)
                    .hint_text(if settings.proxy_secret_set {
                        "已保存，留空表示不改"
                    } else {
                        "留空表示没有密码"
                    })
                    .desired_width(180.0),
            );
            if settings.proxy_secret_set {
                ui.checkbox(&mut settings.clear_proxy_password, "清除已保存的密码");
            }
        });
    }

    ui.horizontal(|ui| {
        field_label(ui, "额外旁路", p);
        ui.add(
            egui::TextEdit::singleline(&mut settings.proxy_no_proxy)
                .hint_text("逗号分隔，例如 corp.example.com,.internal")
                .desired_width(f32::INFINITY),
        );
    });
    ui.label(
        RichText::new("代理密码写在 0600 的 credentials.json 里，/config 只回「是否已保存」。")
            .font(theme::small())
            .color(p.faint),
    );
}

/// 协议网关：IPFS / IPNS 网关与 S3 兼容对象存储。
fn gateway_section(ui: &mut Ui, settings: &mut crate::model::SettingsDialog, p: &theme::Palette) {
    section(ui, "协议网关", Some("改完点下面的保存"), p);

    field_label(ui, crate::i18n::ts("IPFS / IPNS 网关"), p);
    ui.add(
        egui::TextEdit::singleline(&mut settings.ipfs_gateway)
            .hint_text(crate::i18n::ts("https://ipfs.io 或 http://127.0.0.1:8080"))
            .desired_width(f32::INFINITY),
    );
    ui.label(
        RichText::new("ipfs:// 与 ipns:// 会改写成 <网关>/ipfs/<CID> 后交给 HTTP 引擎拉取。")
            .font(theme::small())
            .color(p.faint),
    );

    ui.add_space(8.0);
    field_label(ui, "S3 Endpoint", p);
    ui.add(
        egui::TextEdit::singleline(&mut settings.s3_endpoint)
            .hint_text("s3.amazonaws.com 或 127.0.0.1:9000")
            .desired_width(f32::INFINITY),
    );
    ui.horizontal(|ui| {
        field_label(ui, crate::i18n::ts("区域"), p);
        ui.add(
            egui::TextEdit::singleline(&mut settings.s3_region)
                .hint_text("us-east-1")
                .desired_width(140.0),
        );
        field_label(ui, "Access Key", p);
        ui.add(
            egui::TextEdit::singleline(&mut settings.s3_access_key)
                .hint_text("AKIA…")
                .desired_width(180.0),
        );
    });
    ui.horizontal(|ui| {
        field_label(ui, "Secret Key", p);
        ui.add(
            egui::TextEdit::singleline(&mut settings.s3_secret_key)
                .password(true)
                .hint_text(if settings.s3_secret_set {
                    "已保存，留空表示不改"
                } else {
                    "写入 0600 凭据文件，不回显"
                })
                .desired_width(200.0),
        );
        if settings.s3_secret_set {
            ui.checkbox(&mut settings.clear_s3_secret, "清除已保存的密钥");
        }
        ui.checkbox(&mut settings.s3_use_https, crate::i18n::ts("使用 HTTPS"));
    });
    ui.label(
        RichText::new(
            "s3://bucket/key 会生成 AWS SigV4 预签名 URL（AWS S3 / MinIO / R2 / Wasabi / B2 通用）。",
        )
        .font(theme::small())
        .color(p.faint),
    );
}

/// 站点规则：按主机补 Referer / User-Agent / 自定义头，给文件名套前后缀。
///
/// 与 macOS `MDMSitesLoginsPage` 的「站点规则」段同形：每条规则一个折叠面板，
/// 自定义头用「每行 Key: Value」输入，规则只填空、不覆盖调用方显式给的头。
fn site_rules_section(
    ui: &mut Ui,
    settings: &mut crate::model::SettingsDialog,
    action: &mut Option<SettingsAction>,
    p: &theme::Palette,
) {
    section(ui, "站点规则", Some("防盗链头 / 文件名 · 改完点保存"), p);

    let mut remove_at: Option<usize> = None;
    for (index, rule) in settings.site_rules.iter_mut().enumerate() {
        let title = if rule.host.trim().is_empty() {
            "未命名站点".to_string()
        } else {
            rule.host.clone()
        };
        ui.collapsing(title, |ui| {
            field_label(ui, "主机（example.com 或 *.example.com）", p);
            ui.add(
                egui::TextEdit::singleline(&mut rule.host)
                    .hint_text("example.com")
                    .desired_width(f32::INFINITY),
            );
            field_label(ui, "Referer（防盗链）", p);
            ui.add(
                egui::TextEdit::singleline(&mut rule.referer)
                    .hint_text("https://example.com/")
                    .desired_width(f32::INFINITY),
            );
            field_label(ui, "User-Agent", p);
            ui.add(
                egui::TextEdit::singleline(&mut rule.user_agent)
                    .hint_text("留空表示不改")
                    .desired_width(f32::INFINITY),
            );
            ui.horizontal(|ui| {
                field_label(ui, "文件名前缀", p);
                ui.add(egui::TextEdit::singleline(&mut rule.filename_prefix).desired_width(150.0));
                field_label(ui, "后缀", p);
                ui.add(egui::TextEdit::singleline(&mut rule.filename_suffix).desired_width(150.0));
            });
            field_label(ui, "附加请求头（每行 Key: Value）", p);
            let mut text = headers_text(&rule.extra_headers);
            ui.add(
                egui::TextEdit::multiline(&mut text)
                    .hint_text("X-Token: abc\nAuthorization: Bearer …")
                    .desired_rows(2)
                    .desired_width(f32::INFINITY),
            );
            rule.extra_headers = parse_headers(&text);
            if ui.button("删除这条规则").clicked() {
                remove_at = Some(index);
            }
        });
    }
    if let Some(index) = remove_at {
        settings.site_rules.remove(index);
    }
    if ui.button("添加站点规则").clicked() {
        let id = next_site_rule_id(&settings.site_rules);
        settings
            .site_rules
            .push(crate::model::SiteRule::new(id, String::new()));
    }
    ui.label(
        RichText::new("规则只填补调用方没显式提供的请求头；通配主机用 *.example.com。")
            .font(theme::small())
            .color(p.faint),
    );

    // 按主机 Cookie 罐：与 macOS「站点与登录」页同块。浏览器扩展带来的 Cookie
    // 按精确主机缓存，分片/镜像/重定向后的扇出请求会复用；这里显示缓存了多少台
    // 主机，并提供清空入口（macOS MDMOptionsView+Browser.swift:118-125 同形）。
    ui.add_space(4.0);
    ui.horizontal(|ui| {
        ui.label(
            RichText::new(format!("已缓存 Cookie 主机：{}", settings.cookie_hosts))
                .font(theme::small())
                .color(p.muted),
        );
        ui.add_space(ui.available_width());
        if ui.button(crate::i18n::ts("清空 Cookie 缓存")).clicked() {
            *action = Some(SettingsAction::ClearCookies);
        }
    });
    ui.label(
        RichText::new("Cookie 由扩展随链接透传并按主机缓存复用，只存本机 0600 文件。")
            .font(theme::small())
            .color(p.faint),
    );
}

/// 附加头的双向文本转换：键排序后「Key: Value」逐行，解析时跳过空键/空值行。
fn headers_text(headers: &std::collections::BTreeMap<String, String>) -> String {
    let mut rows: Vec<_> = headers.iter().collect();
    rows.sort_by_key(|(key, _)| key.as_str());
    rows.into_iter()
        .map(|(key, value)| format!("{key}: {value}"))
        .collect::<Vec<_>>()
        .join("\n")
}

fn parse_headers(text: &str) -> std::collections::BTreeMap<String, String> {
    let mut out = std::collections::BTreeMap::new();
    for line in text.lines() {
        let Some((key, value)) = line.split_once(':') else {
            continue;
        };
        let key = key.trim();
        let value = value.trim();
        if !key.is_empty() && !value.is_empty() {
            out.insert(key.to_string(), value.to_string());
        }
    }
    out
}

/// 新规则的 id：用现有 id 里最大的整数 + 1，避免整表替换时 id 撞车。
fn next_site_rule_id(rules: &[crate::model::SiteRule]) -> String {
    let max = rules
        .iter()
        .filter_map(|rule| rule.id.parse::<u64>().ok())
        .max()
        .unwrap_or(0);
    (max + 1).to_string()
}

/// 站点登录：HTTP Basic 凭据清单。密码框不回填，只显示「已保存」与清除勾选。
fn site_logins_section(
    ui: &mut Ui,
    settings: &mut crate::model::SettingsDialog,
    p: &theme::Palette,
) {
    section(ui, "站点登录", Some("HTTP Basic · 改完点保存"), p);

    let mut remove_at: Option<usize> = None;
    for (index, login) in settings.site_logins.iter_mut().enumerate() {
        let title = if login.host.trim().is_empty() {
            "未命名站点".to_string()
        } else {
            login.host.clone()
        };
        ui.collapsing(title, |ui| {
            field_label(ui, "主机（example.com 或 *.example.com）", p);
            ui.add(
                egui::TextEdit::singleline(&mut login.host)
                    .hint_text("example.com")
                    .desired_width(f32::INFINITY),
            );
            field_label(ui, "用户名", p);
            ui.add(egui::TextEdit::singleline(&mut login.username).desired_width(f32::INFINITY));
            field_label(ui, "密码", p);
            ui.add(
                egui::TextEdit::singleline(&mut login.password)
                    .password(true)
                    .hint_text(if login.secret_set {
                        "已保存，留空表示不改"
                    } else {
                        "写入 0600 凭据文件，不回显"
                    })
                    .desired_width(f32::INFINITY),
            );
            if login.secret_set {
                ui.checkbox(&mut login.clear_secret, "清除已保存的密码");
            }
            if ui.button("删除这条").clicked() {
                remove_at = Some(index);
            }
        });
    }
    if let Some(index) = remove_at {
        settings.site_logins.remove(index);
    }
    if ui.button("添加站点登录").clicked() {
        settings
            .site_logins
            .push(crate::model::SiteLoginDraft::default());
    }
    ui.label(
        RichText::new("命中站点的请求会预置 Authorization: Basic（与 curl --netrc 同模型），密码只存本机 0600 凭据文件。")
            .font(theme::small())
            .color(p.faint),
    );
}

/// debrid：付费网盘服务商的 API token。token 框永不回填，只显示「已保存」与清除勾选。
fn debrid_section(
    ui: &mut Ui,
    settings: &mut crate::model::SettingsDialog,
    action: &mut Option<SettingsAction>,
    p: &theme::Palette,
) {
    section(
        ui,
        "网盘解析（Debrid）",
        Some("付费链接转直链 · 改完点保存"),
        p,
    );
    for (id, display, signup) in siphon_api::control::DEBRID_PROVIDERS {
        // 草稿在 reload 时为全部服务商建档；老快照若缺条目，这里补一个默认值。
        let draft = settings.debrid_tokens.entry(id.to_string()).or_default();
        ui.horizontal(|ui| {
            ui.label(
                RichText::new((*display).to_string())
                    .font(theme::strong())
                    .color(p.text),
            );
            if ui.link("获取 Token").clicked() {
                *action = Some(SettingsAction::OpenUrl(signup.to_string()));
            }
            if draft.secret_set {
                ui.label(
                    RichText::new("已保存")
                        .font(theme::small())
                        .color(p.success),
                );
            }
        });
        ui.add(
            egui::TextEdit::singleline(&mut draft.token)
                .password(true)
                .hint_text(if draft.secret_set {
                    "已保存，留空表示不改；勾选清除可移除"
                } else {
                    "填入 API Token，写入 0600 凭据文件"
                })
                .desired_width(f32::INFINITY),
        );
        if draft.secret_set {
            ui.checkbox(&mut draft.clear_secret, "清除已保存的 Token");
        }
    }
    ui.label(
        RichText::new("Token 只存本机 0600 凭据文件，GET /config 只回「是否已保存」，不回显明文。")
            .font(theme::small())
            .color(p.faint),
    );
}

/// 外观：深浅色与界面缩放。两者都只存在 GUI 自己的偏好文件里，改完即落盘。
fn appearance_section(ui: &mut Ui, state: &mut UiState, p: &theme::Palette) {
    section(ui, crate::i18n::ts("外观"), Some("即时生效"), p);
    ui.horizontal(|ui| {
        ui.checkbox(&mut state.dark_mode, "深色外观");
        ui.add_space(16.0);
        ui.label(
            RichText::new(crate::i18n::ts("界面缩放"))
                .font(theme::small())
                .color(p.muted),
        );
        let mut zoom = state.zoom;
        if ui
            .add(
                egui::Slider::new(&mut zoom, 0.5..=2.0)
                    .suffix("%")
                    .custom_formatter(|value, _| format!("{:.0}", value * 100.0)),
            )
            .changed()
        {
            state.zoom = zoom;
        }
        if ui.button("100%").clicked() {
            state.zoom = 1.0;
        }
    });
    ui.horizontal(|ui| {
        ui.label(RichText::new("强调色").font(theme::small()).color(p.muted));
        egui::ComboBox::from_id_salt("accent")
            .selected_text(state.accent.label())
            .show_ui(ui, |ui| {
                for accent in theme::Accent::ALL {
                    ui.selectable_value(&mut state.accent, accent, accent.label());
                }
            });
        ui.label(
            RichText::new("只影响强调色，深浅与字号不变")
                .font(theme::small())
                .color(p.faint),
        );
    });
    ui.horizontal(|ui| {
        ui.label(
            RichText::new(crate::i18n::ts("界面语言"))
                .font(theme::small())
                .color(p.muted),
        );
        egui::ComboBox::from_id_salt("language")
            .selected_text(state.language.label())
            .show_ui(ui, |ui| {
                for lang in crate::i18n::Language::ALL {
                    ui.selectable_value(&mut state.language, lang, lang.label());
                }
            });
        ui.label(
            RichText::new("未翻译的文案保持中文原文")
                .font(theme::small())
                .color(p.faint),
        );
    });
}

/// 连接：本机回环地址与数据目录。
/// 队列：并发数与启停。改完即生效，不走「保存」按钮。
///
/// 只放「一眼能看懂、点一下就安全」的两项：并发 ±1 与启停。优先级/队列限速
/// 需要输入框 + 校验，留给 API（`POST /queues`），不在设置页里做半成品表单。
fn queues_section(
    ui: &mut Ui,
    state: &mut UiState,
    action: &mut Option<SettingsAction>,
    p: &theme::Palette,
) {
    section(
        ui,
        crate::i18n::ts("队列"),
        Some("改完即生效；全局并发在「常规」里"),
        p,
    );
    if state.queues.is_empty() {
        ui.label(
            RichText::new("后端没有返回队列")
                .font(theme::small())
                .color(p.faint),
        );
        return;
    }
    for queue in &state.queues {
        let mut next_concurrent = None;
        let mut next_active = None;
        ui.horizontal(|ui| {
            ui.label(RichText::new(&queue.name).font(theme::body()).color(p.text));
            if queue.sequential {
                ui.label(RichText::new("串行").font(theme::small()).color(p.muted));
            }
            if !queue.active {
                ui.label(
                    RichText::new("已停用")
                        .font(theme::small())
                        .color(p.warning),
                );
            }
            ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                if ui
                    .small_button(if queue.active { "停用" } else { "启用" })
                    .clicked()
                {
                    next_active = Some(!queue.active);
                }
                if ui.small_button("+").clicked() {
                    next_concurrent = Some(queue.max_concurrent + 1);
                }
                ui.label(
                    RichText::new(queue.max_concurrent.to_string())
                        .font(theme::number())
                        .color(p.text),
                );
                if ui.small_button("−").clicked() {
                    // 0 并发等于队列永远不动，下限按 1 收。
                    next_concurrent = Some(queue.max_concurrent.saturating_sub(1).max(1));
                }
            });
        });
        if let Some(value) = next_concurrent {
            *action = Some(SettingsAction::UpdateQueue {
                name: queue.name.clone(),
                max_concurrent: Some(value),
                active: None,
            });
        }
        if let Some(value) = next_active {
            *action = Some(SettingsAction::UpdateQueue {
                name: queue.name.clone(),
                max_concurrent: None,
                active: Some(value),
            });
        }
    }
    ui.label(
        RichText::new("队列优先级与队列级限速目前只能通过 API 修改（POST /queues）。")
            .font(theme::small())
            .color(p.faint),
    );
}

fn connection_section(
    ui: &mut Ui,
    info: &AppInfo,
    action: &mut Option<SettingsAction>,
    p: &theme::Palette,
) {
    section(ui, "连接", Some("只监听本机回环"), p);
    ui.horizontal(|ui| {
        field_label(ui, "REST", p);
        ui.label(
            RichText::new(info.rest)
                .font(theme::number())
                .color(p.muted),
        );
        if ui.button("复制").clicked() {
            *action = Some(SettingsAction::CopyText(info.rest.to_string()));
        }
    });
    if let Some(mcp) = info.mcp {
        ui.horizontal(|ui| {
            field_label(ui, "MCP", p);
            ui.label(RichText::new(mcp).font(theme::number()).color(p.muted));
            if ui.button("复制").clicked() {
                *action = Some(SettingsAction::CopyText(mcp.to_string()));
            }
        });
    }
    ui.horizontal(|ui| {
        field_label(ui, "数据目录", p);
        ui.label(
            RichText::new(info.data_dir)
                .font(theme::number())
                .color(p.muted),
        );
        if ui.button(crate::i18n::ts("打开")).clicked() {
            *action = Some(SettingsAction::OpenDataDir);
        }
    });
}

/// 关于：版本与两条真正有用的链接（原先版本号挂在侧栏顶部）。
fn about_section(
    ui: &mut Ui,
    info: &AppInfo,
    action: &mut Option<SettingsAction>,
    p: &theme::Palette,
) {
    section(ui, "关于", None, p);
    ui.horizontal(|ui| {
        ui.label(
            RichText::new("Siphon Rust")
                .font(egui::FontId::proportional(15.0))
                .strong()
                .color(p.text),
        );
        ui.label(
            RichText::new(format!("v{}", info.version))
                .font(theme::number())
                .color(p.muted),
        );
    });
    ui.label(
        RichText::new("跨平台下载管理器：同一套控制面驱动 GUI、CLI、浏览器扩展与 AI 客户端。")
            .font(theme::small())
            .color(p.muted),
    );
    ui.add_space(4.0);
    ui.horizontal(|ui| {
        if ui.link("项目主页").clicked() {
            *action = Some(SettingsAction::OpenUrl(
                "https://github.com/XINKEJU/Siphon".to_string(),
            ));
        }
        if ui.link("报告问题").clicked() {
            *action = Some(SettingsAction::OpenUrl(
                "https://github.com/XINKEJU/Siphon/issues".to_string(),
            ));
        }
    });
}

fn update_section(
    ui: &mut Ui,
    update: &mut crate::model::UpdateUi,
    action: &mut Option<SettingsAction>,
    p: &theme::Palette,
) {
    section(ui, "更新", Some("即时生效"), p);
    ui.horizontal(|ui| {
        field_label(ui, "当前版本", p);
        ui.label(
            RichText::new(&update.current_version)
                .font(theme::number())
                .color(p.muted),
        );
    });
    ui.label(
        RichText::new(
            "更新源与自动检查存在数据目录的 update-preferences.json，CLI 与无界面宿主共用。",
        )
        .font(theme::small())
        .color(p.faint),
    );

    ui.add_space(4.0);
    ui.horizontal(|ui| {
        field_label(ui, "更新源", p);
        egui::ComboBox::from_id_salt("siphon-update-source")
            .selected_text(update.source.label())
            .width(200.0)
            .show_ui(ui, |ui| {
                for choice in [
                    siphon_update::SourceChoice::Github,
                    siphon_update::SourceChoice::Feed,
                    siphon_update::SourceChoice::Disabled,
                ] {
                    if ui
                        .selectable_label(update.source == choice, choice.label())
                        .clicked()
                        && update.source != choice
                    {
                        update.source = choice;
                        *action = Some(SettingsAction::ApplyUpdateSource);
                    }
                }
            });
    });

    match update.source {
        siphon_update::SourceChoice::Github => {
            ui.horizontal(|ui| {
                field_label(ui, "仓库", p);
                ui.add(
                    egui::TextEdit::singleline(&mut update.repo)
                        .hint_text("owner/repo")
                        .desired_width(260.0),
                );
                if ui.button(crate::i18n::ts("应用")).clicked() {
                    *action = Some(SettingsAction::ApplyUpdateSource);
                }
            });
            ui.label("公开仓库的 Releases 不消耗 API 配额读取（Atom 优先）。")
                .on_hover_text("限制：API 匿名配额 60 次/小时/IP；Atom 与资产页无配额");
        }
        siphon_update::SourceChoice::Feed => {
            ui.horizontal(|ui| {
                ui.label(crate::i18n::ts("地址"));
                ui.add(
                    egui::TextEdit::singleline(&mut update.feed_url)
                        .hint_text("https://…/latest.json")
                        .desired_width(260.0),
                );
                if ui.button(crate::i18n::ts("应用")).clicked() {
                    *action = Some(SettingsAction::ApplyUpdateSource);
                }
            });
            ui.label("必须是 HTTPS；包需要 SHA-256 与发布签名，否则拒绝安装。");
        }
        siphon_update::SourceChoice::Disabled => {
            ui.label("已关闭更新检查（手动检查也不会访问网络）。");
        }
    }

    if ui
        .checkbox(&mut update.auto_check, "启动时检查更新")
        .changed()
    {
        *action = Some(SettingsAction::SetAutoCheck(update.auto_check));
    }

    ui.add_space(4.0);
    ui.horizontal(|ui| {
        if ui
            .add_enabled(
                !update.checking && !update.installing,
                egui::Button::new(if update.checking {
                    "检查中…"
                } else {
                    "检查更新"
                }),
            )
            .clicked()
        {
            *action = Some(SettingsAction::CheckUpdate);
        }
        if update.can_install()
            && ui
                .add_enabled(!update.installing, egui::Button::new("安装并重启"))
                .clicked()
        {
            *action = Some(SettingsAction::ConfirmInstall);
        }
        if let Some(page) = update.release_page()
            && ui.button("打开发布页").clicked()
        {
            *action = Some(SettingsAction::OpenUrl(page.to_string()));
        }
    });

    if !update.status.is_empty() {
        ui.add_space(2.0);
        ui.label(&update.status);
    }
    if let Some(progress) = update.progress {
        ui.add_space(2.0);
        match update.percent() {
            Some(percent) => {
                ui.add(egui::ProgressBar::new(percent / 100.0).text(format!(
                    "{} {:.0}%",
                    progress.stage.label(),
                    percent
                )));
            }
            None => {
                ui.horizontal(|ui| {
                    ui.spinner();
                    ui.label(progress.stage.label());
                });
            }
        }
    }
    if !update.error.is_empty() {
        ui.colored_label(p.danger, &update.error);
    }
    if let Some(log) = &update.install_log {
        ui.label(format!("安装日志：{log}"));
    }

    // 确认区：把「从哪来、装什么、凭什么信」摆出来，再让用户按下去。
    if update.confirm && update.available.is_some() {
        ui.add_space(6.0);
        egui::Frame::group(ui.style()).show(ui, |ui| {
            ui.label("安装并重启 Siphon？");
            if let Some(summary) = update.confirm_summary() {
                ui.label(summary);
            }
            ui.label("替换当前应用后会自动重启；失败会回滚到当前版本。");
            if let Some(notes) = update
                .available
                .as_ref()
                .and_then(|info| info.notes.clone())
            {
                let brief: String = notes.chars().take(400).collect();
                ui.add_space(2.0);
                ui.collapsing("更新说明", |ui| {
                    ui.label(brief);
                });
            }
            ui.horizontal(|ui| {
                if ui
                    .add_enabled(!update.installing, egui::Button::new("安装并重启"))
                    .clicked()
                {
                    *action = Some(SettingsAction::InstallUpdate);
                }
                if ui.button(crate::i18n::ts("取消")).clicked() {
                    *action = Some(SettingsAction::CancelInstall);
                }
            });
        });
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn header_text_round_trips_sorted() {
        let mut headers = std::collections::BTreeMap::new();
        headers.insert("X-Zed".to_string(), "2".to_string());
        headers.insert("Referer".to_string(), "https://a.com".to_string());
        let text = headers_text(&headers);
        assert_eq!(text, "Referer: https://a.com\nX-Zed: 2");
        let back = parse_headers(&text);
        assert_eq!(back, headers);
    }

    #[test]
    fn parse_headers_skips_malformed_and_keeps_value_colons() {
        let parsed = parse_headers(
            "  X-Empty:   \nno colon here\nX-Token: a:b:c\n :orphan\nReferer:https://x",
        );
        assert_eq!(parsed.len(), 2);
        assert_eq!(parsed.get("X-Token").map(String::as_str), Some("a:b:c"));
        assert_eq!(parsed.get("Referer").map(String::as_str), Some("https://x"));
    }

    #[test]
    fn new_rule_id_increments_past_existing_numeric_ids() {
        let rules = vec![
            crate::model::SiteRule::new("1", "a.com"),
            crate::model::SiteRule::new("7", "b.com"),
            crate::model::SiteRule::new("not-a-number", "c.com"),
        ];
        assert_eq!(next_site_rule_id(&rules), "8");
        assert_eq!(next_site_rule_id(&[]), "1");
    }
}
