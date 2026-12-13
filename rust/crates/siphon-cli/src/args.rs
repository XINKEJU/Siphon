//! 命令行参数 → [`Command`]。
//!
//! 命令表与 Swift 版逐条对齐（`siphon <command>`，共 24 个入口 + `--version`）。
//! 两处**有意**比 Swift 严格：
//!
//! 1. **缺值的选项报用法错误**，不崩。Swift 的 `add url --name`（漏了值）会
//!    `Array.removeFirst()` 在空数组上 panic —— 那是崩溃，不是用法错误，
//!    脚本拿到的退出码会是 132 而不是 1。
//! 2. **未知选项报用法错误**，不忽略。Swift 的 `add` 用 `default: break`
//!    把拼错的 `--nam` 悄悄扔掉，用户以为名字设上了，其实没有。
//!
//! 解析是纯函数，全部用例可离线断言。

/// 一次调用的全部意图。
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Command {
    /// `add <url> [--name …] [--dir …] [--category …] [--queue …] [--later]`
    Add {
        url: String,
        name: Option<String>,
        dir: Option<String>,
        category: Option<String>,
        queue: Option<String>,
        later: bool,
    },
    /// `list [--state …] [--queue …] [--category …] [--query …] [--json]`
    List(Filters),
    /// `get <id>` / `info <id>`
    ShowTask { id: String },
    /// `status`
    Status,
    /// 带一个 id 的动作：`pause` / `resume` / `remove`（及其别名）。
    Act { path: &'static str, id: String },
    /// `priority <id> <n>`
    Priority { id: String, priority: i32 },
    /// 不需要参数的动作：`pause-all` / `resume-all` / `remove-completed`。
    Simple { path: &'static str },
    /// `config-set [--global-concurrent N] [--speed-limit TEXT] [--dir PATH] [--conflict-policy P]
    /// [--turtle-limit TEXT] [--only-when-active true|false] [--user-active true|false]`
    ConfigSet(ConfigPatch),
    /// `start-queue [name]` / `stop-queue [name]`（含 `queue-start`/`queue-stop` 别名）。
    Queue {
        action: &'static str,
        name: Option<String>,
    },
    /// 直接打印应答的只读命令（`queues` / `config` / `torrents` / `api-status` …）。
    PrintJson { path: String },
    /// `torrent-info <id>`
    TorrentInfo { id: String },
    /// `torrent-select <id> <index…>`
    TorrentSelect { id: String, indexes: Vec<usize> },
    /// `torrent-rename <id> <index> <new-path>`
    TorrentRename {
        id: String,
        index: usize,
        new_path: String,
    },
    /// `torrent-recheck <id>`
    TorrentRecheck { id: String },
    /// `video-info <url> [--quality …]`
    VideoInfo {
        url: String,
        quality: Option<String>,
    },
    /// `update [status|check|install [--yes]] [--json]`
    Update {
        action: UpdateAction,
        json: bool,
        yes: bool,
    },
    /// `schema`
    Schema,
    /// `--version` / `-v`
    Version,
    /// 无参数：打印用法，退出 1（与 Swift 一致）。
    Usage,
}

/// `update` 子命令的动作。省略子命令时是 `status`（只看状态，不联网）。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum UpdateAction {
    Status,
    Check,
    Install,
}

impl UpdateAction {
    pub fn parse(raw: &str) -> Option<Self> {
        match raw {
            "status" => Some(Self::Status),
            "check" => Some(Self::Check),
            "install" => Some(Self::Install),
            _ => None,
        }
    }
}

/// `list` 的过滤条件。
///
/// 过滤在**客户端**做（见 `commands::list`）：服务端的 `/tasks` 目前不认查询
/// 参数，把条件发过去等于静默丢掉用户的 `--state`。
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct Filters {
    pub state: Option<String>,
    pub queue: Option<String>,
    pub category: Option<String>,
    pub query: Option<String>,
    pub json: bool,
}

/// `config-set` 要改的项。`None` = 不动。
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct ConfigPatch {
    pub global_concurrent: Option<u64>,
    pub speed_limit: Option<String>,
    pub dir: Option<String>,
    pub conflict_policy: Option<String>,
    /// 乌龟模式限速（文本，语义同 `--speed-limit`）。
    pub turtle_limit: Option<String>,
    /// 「只在用电脑时限速」。
    pub only_when_active: Option<bool>,
    /// 用户此刻是否在电脑前。
    pub user_active: Option<bool>,
}

impl ConfigPatch {
    pub fn is_empty(&self) -> bool {
        self.global_concurrent.is_none()
            && self.speed_limit.is_none()
            && self.dir.is_none()
            && self.conflict_policy.is_none()
            && self.turtle_limit.is_none()
            && self.only_when_active.is_none()
            && self.user_active.is_none()
    }
}

/// 解析开关型取值。只认 `true` / `false`（不分大小写）：含糊的 `1` / `yes`
/// 交给服务端只会得到一个 400，不如在命令行就把话说清楚。
fn parse_bool(flag: &str, raw: &str) -> Result<bool, ParseError> {
    match raw.trim().to_ascii_lowercase().as_str() {
        "true" => Ok(true),
        "false" => Ok(false),
        _ => Err(ParseError(format!("{flag} 只接受 true 或 false：{raw}"))),
    }
}

/// 用法错误。文案直接进 stderr，退出码固定 1。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ParseError(pub String);

impl std::fmt::Display for ParseError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str(&self.0)
    }
}

/// 用法说明（`siphon` 不带参数或参数不认识时打印）。
pub const USAGE: &str = "\
Siphon CLI — manage downloads from the terminal

Usage: siphon-cli <command> [options]

Commands:
  add <url> [--name <name>] [--dir <path>] [--category <cat>] [--queue <q>] [--later]
  list [--state <state>] [--queue <q>] [--category <cat>] [--query <text>] [--json]
  get <id> | info <id>
  status
  pause <id> | stop <id>
  resume <id> | start <id>
  priority <id> <n>
  pause-all
  resume-all
  remove <id>
  delete <id>
  remove-completed
  start-queue [name] | stop-queue [name]
  queue-start [name] | queue-stop [name]
  queues
  config
  config-set [--global-concurrent N] [--speed-limit BYTES|\"\"] [--dir PATH] [--conflict-policy POLICY]
             [--turtle-limit BYTES|\"\"] [--only-when-active true|false] [--user-active true|false]
  torrents
  torrent-info <id>
  torrent-select <id> <index...>
  torrent-rename <id> <index> <new-path>
  torrent-recheck <id>
  video-info <url> [--quality auto|1080p|720p|480p|audio]
  update [status|check|install [--yes]] [--json]
  api-status
  schema
  --version

Environment:
  SIPHON_TOKEN          Loopback API token; else read local-api-token from data dir
  SIPHON_API_ENDPOINT   Override http://127.0.0.1:18801 (tests / tunnels)
  SIPHON_DATA_DIR       Data dir holding local-api-token (default: platform path)

Exit codes: 0 ok, 1 usage, 2 connection, 3 API error, 4 unauthorized";

/// 参数游标。缺值时给用法错误，而不是 panic。
struct Cursor<'a> {
    args: &'a [String],
    index: usize,
}

impl<'a> Cursor<'a> {
    fn new(args: &'a [String]) -> Self {
        Self { args, index: 0 }
    }

    fn take(&mut self) -> Option<&'a str> {
        let value = self.args.get(self.index)?;
        self.index += 1;
        Some(value.as_str())
    }

    /// 取一个选项的值；缺值报 `--flag 需要一个值`。
    fn value(&mut self, flag: &str) -> Result<String, ParseError> {
        self.take()
            .map(str::to_string)
            .ok_or_else(|| ParseError(format!("{flag} 需要一个值")))
    }

    /// 一个位置参数（可缺省）。
    fn positional(&mut self) -> Option<String> {
        self.take().map(str::to_string)
    }

    /// 必填位置参数。
    fn required(&mut self, what: &str) -> Result<String, ParseError> {
        self.take()
            .map(str::to_string)
            .ok_or_else(|| ParseError(format!("缺少 {what}")))
    }
}

/// 解析整条命令行（不含程序名）。
pub fn parse(args: &[String]) -> Result<Command, ParseError> {
    let mut cursor = Cursor::new(args);
    let Some(name) = cursor.take() else {
        return Ok(Command::Usage);
    };

    match name {
        "add" => parse_add(&mut cursor),
        "list" => parse_list(&mut cursor),
        "get" | "info" => Ok(Command::ShowTask {
            id: cursor.required("任务 id")?,
        }),
        "status" => Ok(Command::Status),
        "pause" | "stop" => Ok(Command::Act {
            // `stop` 是 CLI 侧的别名，落到同一个 `/pause`。
            path: "/pause",
            id: cursor.required("任务 id")?,
        }),
        "resume" | "start" => Ok(Command::Act {
            path: "/resume",
            id: cursor.required("任务 id")?,
        }),
        "remove" | "delete" => Ok(Command::Act {
            path: "/remove",
            id: cursor.required("任务 id")?,
        }),
        "priority" => {
            let id = cursor.required("任务 id")?;
            let raw = cursor.required("优先级")?;
            // i32 全域：更小的值会被服务端拒绝，与其让服务端报
            // `priority out of range`，不如在用法层说清楚。
            let priority = raw
                .parse::<i32>()
                .map_err(|_| ParseError(format!("优先级必须是整数：{raw}")))?;
            Ok(Command::Priority { id, priority })
        }
        "pause-all" => Ok(Command::Simple { path: "/pause-all" }),
        "resume-all" => Ok(Command::Simple {
            path: "/resume-all",
        }),
        "remove-completed" => Ok(Command::Simple {
            path: "/remove-completed",
        }),
        "queues" => Ok(Command::PrintJson {
            path: "/queues".to_string(),
        }),
        "config" => Ok(Command::PrintJson {
            path: "/config".to_string(),
        }),
        "config-set" => parse_config_set(&mut cursor),
        "start-queue" | "queue-start" => Ok(Command::Queue {
            action: "start_queue",
            name: optional_name(&mut cursor)?,
        }),
        "stop-queue" | "queue-stop" => Ok(Command::Queue {
            action: "stop_queue",
            name: optional_name(&mut cursor)?,
        }),
        "torrents" => Ok(Command::PrintJson {
            path: "/torrents".to_string(),
        }),
        "torrent-info" => Ok(Command::TorrentInfo {
            id: cursor.required("任务 id")?,
        }),
        "torrent-select" => parse_torrent_select(&mut cursor),
        "torrent-rename" => parse_torrent_rename(&mut cursor),
        "torrent-recheck" => Ok(Command::TorrentRecheck {
            id: cursor.required("任务 id")?,
        }),
        "video-info" => parse_video_info(&mut cursor),
        "api-status" => Ok(Command::PrintJson {
            path: "/ping".to_string(),
        }),
        "update" => parse_update(&mut cursor),
        "schema" => Ok(Command::Schema),
        "--version" | "-v" => Ok(Command::Version),
        other => {
            if other.starts_with('-') {
                Err(ParseError(format!("未知选项 {other}")))
            } else {
                Err(ParseError(format!("未知命令 {other}")))
            }
        }
    }
}

fn parse_add(cursor: &mut Cursor<'_>) -> Result<Command, ParseError> {
    let url = cursor.required("下载链接")?;
    let mut command = Command::Add {
        url,
        name: None,
        dir: None,
        category: None,
        queue: None,
        later: false,
    };
    while let Some(flag) = cursor.take() {
        let Command::Add {
            name,
            dir,
            category,
            queue,
            later,
            ..
        } = &mut command
        else {
            unreachable!("只在 Add 上循环");
        };
        match flag {
            "--name" => *name = Some(cursor.value(flag)?),
            "--dir" => *dir = Some(cursor.value(flag)?),
            "--category" => *category = Some(cursor.value(flag)?),
            "--queue" => *queue = Some(cursor.value(flag)?),
            "--later" => *later = true,
            other => return Err(ParseError(format!("add 不认识选项 {other}"))),
        }
    }
    Ok(command)
}

fn parse_list(cursor: &mut Cursor<'_>) -> Result<Command, ParseError> {
    let mut filters = Filters::default();
    while let Some(flag) = cursor.take() {
        match flag {
            "--state" => filters.state = Some(cursor.value(flag)?),
            "--queue" => filters.queue = Some(cursor.value(flag)?),
            "--category" => filters.category = Some(cursor.value(flag)?),
            "--query" => filters.query = Some(cursor.value(flag)?),
            "--json" => filters.json = true,
            other => return Err(ParseError(format!("list 不认识选项 {other}"))),
        }
    }
    Ok(Command::List(filters))
}

fn parse_config_set(cursor: &mut Cursor<'_>) -> Result<Command, ParseError> {
    let mut patch = ConfigPatch::default();
    while let Some(flag) = cursor.take() {
        match flag {
            "--global-concurrent" => {
                let raw = cursor.value(flag)?;
                // `0` 在服务端会被拒（并发至少 1），这里先挡住，错误文案更近。
                let value = raw
                    .parse::<u64>()
                    .ok()
                    .filter(|n| *n >= 1)
                    .ok_or_else(|| ParseError(format!("并发上限必须是 >= 1 的整数：{raw}")))?;
                patch.global_concurrent = Some(value);
            }
            "--speed-limit" => patch.speed_limit = Some(cursor.value(flag)?),
            "--dir" => patch.dir = Some(cursor.value(flag)?),
            "--conflict-policy" => patch.conflict_policy = Some(cursor.value(flag)?),
            "--turtle-limit" => patch.turtle_limit = Some(cursor.value(flag)?),
            "--only-when-active" => {
                patch.only_when_active = Some(parse_bool(flag, &cursor.value(flag)?)?);
            }
            "--user-active" => {
                patch.user_active = Some(parse_bool(flag, &cursor.value(flag)?)?);
            }
            other => return Err(ParseError(format!("config-set 不认识选项 {other}"))),
        }
    }
    if patch.is_empty() {
        return Err(ParseError("config-set 没有要改的项".to_string()));
    }
    Ok(Command::ConfigSet(patch))
}

fn parse_torrent_select(cursor: &mut Cursor<'_>) -> Result<Command, ParseError> {
    let id = cursor.required("任务 id")?;
    let mut indexes = Vec::new();
    while let Some(raw) = cursor.take() {
        // 文件序号从 1 开始：`0` 在服务端会被丢掉，与其让它静默无效，
        // 不如在这里明确报错。
        let index = raw
            .parse::<usize>()
            .ok()
            .filter(|n| *n >= 1)
            .ok_or_else(|| ParseError(format!("文件序号必须是从 1 开始的整数：{raw}")))?;
        indexes.push(index);
    }
    if indexes.is_empty() {
        return Err(ParseError("缺少文件序号".to_string()));
    }
    Ok(Command::TorrentSelect { id, indexes })
}

fn parse_torrent_rename(cursor: &mut Cursor<'_>) -> Result<Command, ParseError> {
    let id = cursor.required("任务 id")?;
    let raw = cursor.required("文件序号")?;
    let index = raw
        .parse::<usize>()
        .ok()
        .filter(|n| *n >= 1)
        .ok_or_else(|| ParseError(format!("文件序号必须是从 1 开始的整数：{raw}")))?;
    let new_path = cursor.required("新路径")?;
    Ok(Command::TorrentRename {
        id,
        index,
        new_path,
    })
}

fn parse_video_info(cursor: &mut Cursor<'_>) -> Result<Command, ParseError> {
    let url = cursor.required("视频页面链接")?;
    let mut quality = None;
    while let Some(flag) = cursor.take() {
        match flag {
            "--quality" => quality = Some(cursor.value(flag)?),
            other => return Err(ParseError(format!("video-info 不认识选项 {other}"))),
        }
    }
    Ok(Command::VideoInfo { url, quality })
}

fn parse_update(cursor: &mut Cursor<'_>) -> Result<Command, ParseError> {
    let action = match cursor.positional() {
        None => UpdateAction::Status,
        Some(raw) => UpdateAction::parse(&raw).ok_or_else(|| {
            ParseError(format!(
                "update 不认识子命令 {raw}（可用：status / check / install）"
            ))
        })?,
    };
    let mut json = false;
    let mut yes = false;
    while let Some(flag) = cursor.take() {
        match flag {
            "--json" => json = true,
            "--yes" | "-y" => yes = true,
            other => return Err(ParseError(format!("update 不认识选项 {other}"))),
        }
    }
    // `--yes` 只对 install 有意义：给别的子命令带上它，说明用户以为会发生
    // 安装。明确拒绝比静默忽略更安全。
    if yes && action != UpdateAction::Install {
        return Err(ParseError("--yes 只用于 `update install`".to_string()));
    }
    Ok(Command::Update { action, json, yes })
}

fn optional_name(cursor: &mut Cursor<'_>) -> Result<Option<String>, ParseError> {
    match cursor.positional() {
        None => Ok(None),
        Some(name) if name.starts_with('-') => Err(ParseError(format!(
            "队列名不能以 - 开头：{name}（这是选项还是名字？）"
        ))),
        Some(name) => Ok(Some(name)),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn args(line: &str) -> Vec<String> {
        line.split_whitespace().map(str::to_string).collect()
    }

    #[test]
    fn no_arguments_means_usage() {
        assert_eq!(parse(&[]).unwrap(), Command::Usage);
    }

    #[test]
    fn add_collects_every_flag() {
        let command = parse(&args(
            "add https://x/a.zip --name a.zip --dir /tmp --category 视频 --queue main --later",
        ))
        .unwrap();
        assert_eq!(
            command,
            Command::Add {
                url: "https://x/a.zip".into(),
                name: Some("a.zip".into()),
                dir: Some("/tmp".into()),
                category: Some("视频".into()),
                queue: Some("main".into()),
                later: true,
            }
        );
    }

    #[test]
    fn missing_flag_value_is_a_usage_error_not_a_crash() {
        // Swift 在这里会 `removeFirst()` panic；脚本拿到 132 而不是 1。
        let error = parse(&args("add https://x/a.zip --name")).unwrap_err();
        assert!(error.0.contains("--name"), "{error}");
        assert!(error.0.contains("需要一个值"), "{error}");
    }

    #[test]
    fn unknown_flags_are_rejected_instead_of_ignored() {
        let error = parse(&args("add https://x/a.zip --nam a.zip")).unwrap_err();
        assert!(error.0.contains("--nam"), "{error}");
        let error = parse(&args("config-set --wat 1")).unwrap_err();
        assert!(error.0.contains("--wat"), "{error}");
    }

    #[test]
    fn aliases_collapse_onto_the_same_route() {
        assert_eq!(
            parse(&args("stop abc")).unwrap(),
            Command::Act {
                path: "/pause",
                id: "abc".into()
            }
        );
        assert_eq!(
            parse(&args("start abc")).unwrap(),
            Command::Act {
                path: "/resume",
                id: "abc".into()
            }
        );
        assert_eq!(
            parse(&args("delete abc")).unwrap(),
            Command::Act {
                path: "/remove",
                id: "abc".into()
            }
        );
        assert_eq!(
            parse(&args("queue-stop")).unwrap(),
            Command::Queue {
                action: "stop_queue",
                name: None
            }
        );
    }

    #[test]
    fn priority_must_fit_in_an_i32() {
        assert_eq!(
            parse(&args("priority abc -3")).unwrap(),
            Command::Priority {
                id: "abc".into(),
                priority: -3
            }
        );
        let error = parse(&args("priority abc 99999999999")).unwrap_err();
        assert!(error.0.contains("整数"), "{error}");
    }

    #[test]
    fn list_parses_filters_and_json() {
        assert_eq!(
            parse(&args("list --state active --query iso --json")).unwrap(),
            Command::List(Filters {
                state: Some("active".into()),
                query: Some("iso".into()),
                json: true,
                ..Default::default()
            })
        );
        // 没有任何过滤条件也是合法调用。
        assert_eq!(
            parse(&args("list")).unwrap(),
            Command::List(Filters::default())
        );
    }

    #[test]
    fn config_set_requires_at_least_one_key() {
        let error = parse(&args("config-set")).unwrap_err();
        assert!(error.0.contains("没有要改的项"), "{error}");

        assert_eq!(
            parse(&args("config-set --global-concurrent 8 --speed-limit 0")).unwrap(),
            Command::ConfigSet(ConfigPatch {
                global_concurrent: Some(8),
                speed_limit: Some("0".into()),
                ..Default::default()
            })
        );

        let error = parse(&args("config-set --global-concurrent 0")).unwrap_err();
        assert!(error.0.contains(">= 1"), "{error}");
    }

    #[test]
    fn config_set_parses_the_limit_folding_switches() {
        assert_eq!(
            parse(&args(
                "config-set --turtle-limit 512 --only-when-active true --user-active FALSE"
            ))
            .unwrap(),
            Command::ConfigSet(ConfigPatch {
                turtle_limit: Some("512".into()),
                only_when_active: Some(true),
                user_active: Some(false),
                ..Default::default()
            })
        );

        // 开关只认 true/false：含糊的取值在命令行就说清楚，别丢给服务端报 400。
        let error = parse(&args("config-set --only-when-active yes")).unwrap_err();
        assert!(error.0.contains("true 或 false"), "{error}");
        let error = parse(&args("config-set --user-active 1")).unwrap_err();
        assert!(error.0.contains("true 或 false"), "{error}");
    }

    #[test]
    fn torrent_select_rejects_zero_indexes() {
        assert_eq!(
            parse(&args("torrent-select abc 1 3")).unwrap(),
            Command::TorrentSelect {
                id: "abc".into(),
                indexes: vec![1, 3]
            }
        );
        let error = parse(&args("torrent-select abc 0")).unwrap_err();
        assert!(error.0.contains("从 1 开始"), "{error}");
        let error = parse(&args("torrent-select abc")).unwrap_err();
        assert!(error.0.contains("文件序号"), "{error}");
    }

    #[test]
    fn torrent_rename_needs_all_three_parts() {
        assert_eq!(
            parse(&args("torrent-rename abc 2 dir/new.mkv")).unwrap(),
            Command::TorrentRename {
                id: "abc".into(),
                index: 2,
                new_path: "dir/new.mkv".into()
            }
        );
        assert!(parse(&args("torrent-rename abc 2")).is_err());
        assert!(parse(&args("torrent-rename abc x y")).is_err());
    }

    #[test]
    fn queue_name_starting_with_dash_is_rejected() {
        // `start-queue --name x` 的写法不存在；把 `--name` 当成队列名会
        // 让人以为启动了队列，实际是启动了一个不存在的名字。
        let error = parse(&args("start-queue --name")).unwrap_err();
        assert!(error.0.contains('-'), "{error}");
    }

    #[test]
    fn update_subcommands_and_flags() {
        assert_eq!(
            parse(&args("update")).unwrap(),
            Command::Update {
                action: UpdateAction::Status,
                json: false,
                yes: false
            }
        );
        assert_eq!(
            parse(&args("update check --json")).unwrap(),
            Command::Update {
                action: UpdateAction::Check,
                json: true,
                yes: false
            }
        );
        assert_eq!(
            parse(&args("update install --yes")).unwrap(),
            Command::Update {
                action: UpdateAction::Install,
                json: false,
                yes: true
            }
        );
        assert_eq!(
            parse(&args("update install -y")).unwrap(),
            Command::Update {
                action: UpdateAction::Install,
                json: false,
                yes: true
            }
        );
        // 拼错的子命令必须报错：否则脚本会以为「check 成功」。
        let error = parse(&args("update chek")).unwrap_err();
        assert!(error.0.contains("不认识子命令"), "{error}");
        // --yes 只对 install 有意义，别让人以为「检查」会装东西。
        let error = parse(&args("update check --yes")).unwrap_err();
        assert!(error.0.contains("--yes"), "{error}");
        let error = parse(&args("update --wat")).unwrap_err();
        assert!(error.0.contains("--wat"), "{error}");
    }

    #[test]
    fn version_and_unknown_commands() {
        assert_eq!(parse(&args("--version")).unwrap(), Command::Version);
        assert_eq!(parse(&args("-v")).unwrap(), Command::Version);
        let error = parse(&args("teleport")).unwrap_err();
        assert!(error.0.contains("未知命令"), "{error}");
        let error = parse(&args("--wat")).unwrap_err();
        assert!(error.0.contains("未知选项"), "{error}");
    }
}
