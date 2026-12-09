//! `~/.netrc` 凭据（aria2 / curl `--netrc` 模型）。
//!
//! 移植自 `macos/Sources/Siphon/Protocols/NetRC.swift`。
//!
//! 一个文件覆盖所有主机：`machine example.com login alice password s3cret`，
//! `default` 作为兜底条目。**只解析不写**；引擎仅在服务端真的要求认证时才查它，
//! 因此没有 netrc 的安装行为与从前完全一致。
//!
//! 语法依 netrc(5)：空白分隔的 token，一行可有多个。`machine <name>` / `default` /
//! `login <u>` / `password <p>` / `account <a>` / `port <n>`（后两者被消费并忽略），
//! 以及 `macdef <name>` —— 其宏体延伸到下一个空行并被整体跳过。
//! 同一 machine 的后出现条目胜出（与 curl 一致）。

/// 一条凭据。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Entry {
    /// 主机名，或字面量 `"default"`。
    pub machine: String,
    pub login: String,
    pub password: String,
}

/// 解析 netrc 文本。
pub fn parse(text: &str) -> Vec<Entry> {
    let mut entries = Vec::new();
    let mut machine: Option<String> = None;
    let mut login: Option<String> = None;
    let mut password: Option<String> = None;
    let mut pending: Option<Pending> = None;
    let mut in_macdef = false;

    fn flush(
        entries: &mut Vec<Entry>,
        machine: &mut Option<String>,
        login: &mut Option<String>,
        password: &mut Option<String>,
    ) {
        if let (Some(m), Some(l), Some(p)) = (machine.as_ref(), login.as_ref(), password.as_ref()) {
            entries.push(Entry {
                machine: m.clone(),
                login: l.clone(),
                password: p.clone(),
            });
        }
        *machine = None;
        *login = None;
        *password = None;
    }

    for raw_line in text.split('\n') {
        let tokens: Vec<&str> = raw_line
            .split([' ', '\t'])
            .filter(|t| !t.is_empty())
            .collect();
        if tokens.is_empty() {
            // 空行终止 macdef 宏体（netrc(5)），也清掉畸形行留下的悬空键。
            in_macdef = false;
            pending = None;
            continue;
        }
        if in_macdef {
            continue;
        }
        for token in tokens {
            if let Some(key) = pending {
                match key {
                    Pending::Machine => machine = Some(token.to_string()),
                    Pending::Login => login = Some(token.to_string()),
                    Pending::Password => password = Some(token.to_string()),
                    // account / port：消费并忽略值。
                    Pending::Ignore => {}
                }
                pending = None;
                continue;
            }
            match token {
                "machine" => {
                    flush(&mut entries, &mut machine, &mut login, &mut password);
                    pending = Some(Pending::Machine);
                }
                "default" => {
                    flush(&mut entries, &mut machine, &mut login, &mut password);
                    machine = Some("default".to_string());
                }
                "login" => pending = Some(Pending::Login),
                "password" => pending = Some(Pending::Password),
                "account" | "port" => pending = Some(Pending::Ignore),
                "macdef" => in_macdef = true,
                // 散落 token：跳过。
                _ => {}
            }
        }
    }
    flush(&mut entries, &mut machine, &mut login, &mut password);
    entries
}

#[derive(Debug, Clone, Copy)]
enum Pending {
    Machine,
    Login,
    Password,
    Ignore,
}

/// 主机查找：精确 machine 匹配（大小写不敏感，后出现者胜），回退到 `default`。
pub fn credential_for<'a>(host: &str, entries: &'a [Entry]) -> Option<(&'a str, &'a str)> {
    let h = host.to_ascii_lowercase();
    if let Some(e) = entries
        .iter()
        .rev()
        .find(|e| e.machine.to_ascii_lowercase() == h)
    {
        return Some((&e.login, &e.password));
    }
    entries
        .iter()
        .rev()
        .find(|e| e.machine == "default")
        .map(|e| (&e.login[..], &e.password[..]))
}

#[cfg(test)]
mod tests {
    use super::*;

    // 用例逐条取自 macos/Tests/NetRCTests/main.swift。
    #[test]
    fn single_line_entry() {
        let e = parse("machine example.com login alice password s3cret\n");
        assert_eq!(e.len(), 1);
        assert_eq!(e[0].machine, "example.com");
        assert_eq!(e[0].login, "alice");
        assert_eq!(e[0].password, "s3cret");
    }

    #[test]
    fn tokens_may_span_lines() {
        let e = parse("machine example.com\nlogin bob\n\npassword pw2\n");
        assert_eq!(e.len(), 1);
        assert_eq!(e[0].login, "bob");
        assert_eq!(e[0].password, "pw2");
    }

    #[test]
    fn duplicate_machine_last_wins() {
        let e = parse(
            "machine a.com login u1 password p1\n\
             machine b.com login u2 password p2\n\
             machine a.com login u3 password p3\n",
        );
        assert_eq!(e.len(), 3);
        assert_eq!(e.last().unwrap().login, "u3");
        assert_eq!(credential_for("a.com", &e).unwrap().0, "u3");
    }

    #[test]
    fn default_entry_and_lookup_precedence() {
        let e = parse("machine a.com login u1 password p1\ndefault login anon password anonpw\n");
        assert_eq!(e.len(), 2);
        assert_eq!(e[1].machine, "default");
        assert_eq!(
            credential_for("A.com", &e).unwrap().0,
            "u1",
            "精确主机优先于 default"
        );
        assert_eq!(credential_for("other.org", &e).unwrap().0, "anon");
    }

    #[test]
    fn unknown_host_without_default_yields_nothing() {
        let e = parse("machine a.com login u1 password p1");
        assert_eq!(credential_for("x.org", &e), None);
    }

    #[test]
    fn account_and_port_values_are_consumed_not_treated_as_keywords() {
        let e = parse("machine a.com account myacct port 443 login u9 password p9\n");
        assert_eq!(e.len(), 1);
        assert_eq!(e[0].login, "u9");
        assert_eq!(e[0].password, "p9");
    }

    #[test]
    fn macdef_body_is_skipped_until_blank_line() {
        let e = parse(
            "machine a.com login u1 password p1\n\
             macdef upload\n\
             login decoy password decoypw\n\
             put file.txt\n\
             \n\
             machine b.com login u2 password p2\n",
        );
        assert_eq!(e.len(), 2);
        assert!(!e.iter().any(|x| x.login == "decoy"));
        assert_eq!(e.last().unwrap().machine, "b.com");
    }

    #[test]
    fn incomplete_entry_is_dropped_without_corrupting_the_next() {
        let e = parse("machine a.com login onlylogin\nmachine b.com login u2 password p2\n");
        assert_eq!(e.len(), 1);
        assert_eq!(e[0].machine, "b.com");
    }

    #[test]
    fn empty_and_garbage_input_yield_nothing() {
        assert!(parse("").is_empty());
        assert!(parse("hello world\n").is_empty());
    }
}
