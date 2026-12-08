// 外部日志行的规整与分级 —— 与 Services/ExternalLogFilter.cs 逐条对应。
//
// 顺序不能换：先去转义 → 再去控制字符 → 再压空白 → 最后截断。
// 若先压空白，夹在中间的控制字符会挡住压缩，留下大段空白。
//
// 长度一律按 UTF-16 码元算：C# 的 string.Length 就是这个数。用 chars().count()
// 会让代理对（emoji）少算一个，截断点跟主控端差一个字符。

/// 单行最大长度（超出截断），与 ExternalLogDefaults.MaxLineLength 一致。
pub const MAX_LINE_LENGTH: usize = 300;

/// 归档冗余行的逃生口，与 ExternalLogFilter.VerboseEnvironmentVariable 同名。
pub const VERBOSE_ENV: &str = "YOMORI_EXTERNAL_LOG_VERBOSE";

#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord)]
pub enum Level {
    Unknown,
    Trace,
    Debug,
    Info,
    Warn,
    Error,
}

impl Level {
    /// C# 侧是 `Level.ToString().ToLowerInvariant()`，协议里就是这个字面量。
    pub fn as_str(&self) -> &'static str {
        match self {
            Level::Unknown => "unknown",
            Level::Trace => "trace",
            Level::Debug => "debug",
            Level::Info => "info",
            Level::Warn => "warn",
            Level::Error => "error",
        }
    }
}

const ERROR_TOKENS: &[&str] = &[
    "ERROR", "ERR", "FATAL", "CRITICAL", "PANIC", "EXCEPTION", "UNHANDLED",
    "失败", "错误", "异常", "崩溃", "致命",
];
const WARN_TOKENS: &[&str] = &["WARN", "WARNING", "WRN", "警告", "重试", "超时"];
const INFO_TOKENS: &[&str] = &["INFO", "INF", "INFORMATION", "信息", "提示"];
const DEBUG_TOKENS: &[&str] = &["DEBUG", "DBG", "调试"];
const TRACE_TOKENS: &[&str] = &["TRACE", "TRC", "VERBOSE"];

/// 读取归档开关（只在进程启动时生效一次，与 C# 的静态只读字段一致）。
pub fn archive_verbose() -> bool {
    match std::env::var(VERBOSE_ENV) {
        Ok(value) => {
            let text = value.trim();
            text == "1"
                || text.eq_ignore_ascii_case("true")
                || text.eq_ignore_ascii_case("yes")
        }
        Err(_) => false,
    }
}

/// TRACE / DEBUG 不归档也不上屏；识别不出级别的一律保留（fail-open）。
pub fn should_archive(level: Level, verbose: bool) -> bool {
    verbose || !matches!(level, Level::Trace | Level::Debug)
}

fn utf16_len(text: &str) -> usize {
    text.encode_utf16().count()
}

/// 把原始行规整成能安全落盘 / 展示的形态。
pub fn normalize_line(raw: &str) -> String {
    let mut text: String = raw.chars().filter(|c| *c != '\r' && *c != '\n').collect();
    if text.is_empty() {
        return String::new();
    }

    text = strip_ansi(&text);
    text = strip_control(&text);
    text = collapse_spaces(&text);
    text = text.trim().to_string();
    truncate(text)
}

/// ANSI 转义序列（颜色码 / 光标控制）：`\x1B\[[0-9;?]*[a-zA-Z]`。
pub fn is_screenshot_error(raw: &str) -> bool {
    let clean = strip_ansi(raw);
    let text = clean.trim_start();
    let text = strip_log_timestamp(text);
    let level = if let Some(rest) = text.strip_prefix('[') {
        rest.split_once(']').map(|(level, _)| level.trim_matches(' '))
    } else if let Some(rest) = text.strip_prefix('|') {
        rest.split_once('|').map(|(level, _)| level.trim_matches(' '))
    } else {
        text.find([':', ' ', '\t']).map(|end| &text[..end])
    };
    match level.map(str::to_ascii_uppercase).as_deref() {
        Some("ERROR" | "ERR" | "CRITICAL" | "FATAL" | "FTL") => true,
        Some("INFO" | "INF" | "INFORMATION" | "WARN" | "WRN" | "WARNING" |
            "DEBUG" | "DBG" | "TRACE" | "TRC" | "VERBOSE") => false,
        _ => text.starts_with("Traceback (most recent call last):") ||
            text.split_once(':').is_some_and(|(name, _)| {
                (name.ends_with("Error") || name.ends_with("Exception")) &&
                    name.split('.').all(|part| {
                        let mut bytes = part.bytes();
                        bytes.next().is_some_and(|b| b.is_ascii_alphabetic() || b == b'_') &&
                            bytes.all(|b| b.is_ascii_alphanumeric() || b == b'_')
                    })
            }),
    }
}

fn strip_log_timestamp(text: &str) -> &str {
    let bytes = text.as_bytes();
    let mut start = usize::from(bytes.first() == Some(&b'['));
    if let Some(date) = bytes.get(start..start + 11) {
        if date.iter().enumerate().all(|(i, b)| match i {
            4 | 7 => *b == b'-',
            10 => matches!(*b, b' ' | b'T'),
            _ => b.is_ascii_digit(),
        }) {
            start += 11;
        }
    }
    let Some(clock) = bytes.get(start..start + 8) else { return text; };
    if !clock.iter().enumerate().all(|(i, b)| {
        if matches!(i, 2 | 5) { *b == b':' } else { b.is_ascii_digit() }
    }) { return text; }

    let mut end = start + 8;
    if matches!(bytes.get(end), Some(b'.' | b',')) {
        end += 1;
        let digits = bytes[end..].iter().take_while(|b| b.is_ascii_digit()).count();
        if !(1..=6).contains(&digits) { return text; }
        end += digits;
    }
    if bytes.get(end) == Some(&b']') { end += 1; }
    match text[end..].chars().next() {
        Some(c) if c.is_whitespace() || matches!(c, '[' | '|') => text[end..].trim_start(),
        _ => text,
    }
}

fn strip_ansi(text: &str) -> String {
    let chars: Vec<char> = text.chars().collect();
    let mut result = String::with_capacity(text.len());
    let mut i = 0;

    while i < chars.len() {
        if chars[i] == '\u{1B}' && i + 1 < chars.len() && chars[i + 1] == '[' {
            let mut j = i + 2;
            while j < chars.len() && matches!(chars[j], '0'..='9' | ';' | '?') {
                j += 1;
            }
            if j < chars.len() && chars[j].is_ascii_alphabetic() {
                i = j + 1;
                continue;
            }
        }
        result.push(chars[i]);
        i += 1;
    }

    result
}

/// 控制字符（除制表符外）一律去掉：`[\x00-\x08\x0B\x0C\x0E-\x1F\x7F]`。
fn strip_control(text: &str) -> String {
    text.chars()
        .filter(|c| {
            let code = *c as u32;
            !(code <= 0x08 || code == 0x0B || code == 0x0C || (0x0E..=0x1F).contains(&code) || code == 0x7F)
        })
        .collect()
}

/// 连续空白（只含制表符与空格，不含换行）压缩成单个空格：`[\t ]{2,}`。
fn collapse_spaces(text: &str) -> String {
    let mut result = String::with_capacity(text.len());
    let mut pending: Option<char> = None;
    let mut run = 0usize;

    for ch in text.chars() {
        if ch == ' ' || ch == '\t' {
            if run == 0 {
                pending = Some(ch);
            }
            run += 1;
            continue;
        }

        if let Some(first) = pending.take() {
            // 单个空白原样保留（tab 仍是 tab），≥2 个才压成一个空格。
            result.push(if run >= 2 { ' ' } else { first });
        }
        run = 0;
        result.push(ch);
    }

    if let Some(first) = pending {
        result.push(if run >= 2 { ' ' } else { first });
    }

    result
}

/// 超长截断：按 UTF-16 码元取前 300 个，尾部加省略号。
///
/// 截断点若正好落在代理对中间，C# 会留下孤立高位代理（再编码就是替换字符）；
/// 这里退一个码元保住完整字符 —— 只在含 emoji 的超长行上有差别。
fn truncate(text: String) -> String {
    if utf16_len(&text) <= MAX_LINE_LENGTH {
        return text;
    }

    let mut used = 0usize;
    let mut cut = String::new();
    for ch in text.chars() {
        let width = ch.len_utf16();
        if used + width > MAX_LINE_LENGTH {
            break;
        }
        used += width;
        cut.push(ch);
    }
    cut.push('\u{2026}');
    cut
}

/// 前 head 个 UTF-16 码元（级别字段都落在这里，再往后是正文）。
fn head_of(text: &str, limit: usize) -> String {
    let units: Vec<u16> = text.encode_utf16().take(limit).collect();
    String::from_utf16_lossy(&units)
}

/// 识别行级别，只在**级别字段**里比对，正文里的 "error" 不参与。
pub fn classify(raw: &str) -> Level {
    if raw.is_empty() {
        return Level::Unknown;
    }

    let head = head_of(raw, 60);

    // ① [BRACKET] 写法（BetterGI / MaaEnd）
    if let Some(field) = bracket_field(&head) {
        return match_level(&field);
    }
    // ② | PIPE | 写法（March7thAssistant）
    if let Some(field) = pipe_field(&head) {
        return match_level(&field);
    }
    // ③ 时间戳后紧跟独立大写词（MaaEnd 的另一种写法）
    if let Some(field) = bare_field(&head) {
        return match_level(&field);
    }

    Level::Unknown
}

fn bracket_field(text: &str) -> Option<String> {
    let chars: Vec<char> = text.chars().collect();
    for i in 0..chars.len() {
        if chars[i] != '[' {
            continue;
        }
        let mut j = i + 1;
        while j < chars.len() && chars[j].is_ascii_uppercase() {
            j += 1;
        }
        let len = j - i - 1;
        if (3..=11).contains(&len) && j < chars.len() && chars[j] == ']' {
            return Some(chars[i + 1..j].iter().collect());
        }
    }
    None
}

fn pipe_field(text: &str) -> Option<String> {
    let chars: Vec<char> = text.chars().collect();
    for i in 0..chars.len() {
        if chars[i] != '|' {
            continue;
        }
        let mut j = i + 1;
        while j < chars.len() && chars[j].is_whitespace() {
            j += 1;
        }
        let start = j;
        while j < chars.len() && chars[j].is_ascii_alphabetic() {
            j += 1;
        }
        let len = j - start;
        if !(3..=11).contains(&len) {
            continue;
        }
        while j < chars.len() && chars[j].is_whitespace() {
            j += 1;
        }
        if j < chars.len() && chars[j] == '|' {
            return Some(chars[start..start + len].iter().collect());
        }
    }
    None
}

fn bare_field(text: &str) -> Option<String> {
    let chars: Vec<char> = text.chars().collect();
    let mut i = 0;

    while i < chars.len() && chars[i].is_whitespace() {
        i += 1;
    }
    // \d{4}-\d{2}-\d{2}
    let digits = |at: usize, count: usize| -> bool {
        at + count <= chars.len() && chars[at..at + count].iter().all(|c| c.is_ascii_digit())
    };
    if !digits(i, 4) {
        return None;
    }
    i += 4;
    if i >= chars.len() || chars[i] != '-' {
        return None;
    }
    i += 1;
    if !digits(i, 2) {
        return None;
    }
    i += 2;
    if i >= chars.len() || chars[i] != '-' {
        return None;
    }
    i += 1;
    if !digits(i, 2) {
        return None;
    }
    i += 2;
    if i >= chars.len() || !matches!(chars[i], ' ' | 'T') {
        return None;
    }
    i += 1;
    // \d{2}:\d{2}:\d{2}
    if !digits(i, 2) {
        return None;
    }
    i += 2;
    if i >= chars.len() || chars[i] != ':' {
        return None;
    }
    i += 1;
    if !digits(i, 2) {
        return None;
    }
    i += 2;
    if i >= chars.len() || chars[i] != ':' {
        return None;
    }
    i += 1;
    if !digits(i, 2) {
        return None;
    }
    i += 2;
    // \s+
    let before = i;
    while i < chars.len() && chars[i].is_whitespace() {
        i += 1;
    }
    if i == before {
        return None;
    }
    // [A-Z]{3,11}\b
    let start = i;
    while i < chars.len() && chars[i].is_ascii_uppercase() {
        i += 1;
    }
    let len = i - start;
    if !(3..=11).contains(&len) {
        return None;
    }
    if i < chars.len() && (chars[i].is_ascii_alphanumeric() || chars[i] == '_') {
        return None;
    }
    Some(chars[start..i].iter().collect())
}

fn match_level(field: &str) -> Level {
    let upper = field.to_uppercase();
    if contains_any(&upper, ERROR_TOKENS) {
        return Level::Error;
    }
    if contains_any(&upper, WARN_TOKENS) {
        return Level::Warn;
    }
    if contains_any(&upper, INFO_TOKENS) {
        return Level::Info;
    }
    if contains_any(&upper, DEBUG_TOKENS) {
        return Level::Debug;
    }
    if contains_any(&upper, TRACE_TOKENS) {
        return Level::Trace;
    }
    Level::Unknown
}

fn contains_any(text: &str, tokens: &[&str]) -> bool {
    tokens.iter().any(|token| text.contains(&token.to_uppercase()))
}

/// 是否命中用户配置的关键字（全行不区分大小写）。
pub fn matches_keyword(text: &str, keywords: &[String]) -> bool {
    if text.is_empty() || keywords.is_empty() {
        return false;
    }
    let lower = text.to_lowercase();
    keywords.iter().any(|keyword| {
        let needle = keyword.trim();
        !needle.is_empty() && lower.contains(&needle.to_lowercase())
    })
}

/// 把已在原始字节层被截断的行标出，保留行首以维持级别识别。
pub fn truncated_suffix(text: String) -> String {
    if text.is_empty() {
        return text;
    }

    const SUFFIX: &str = " [日志行原始字节超限，已截断]";
    let suffix_len = utf16_len(SUFFIX);
    let keep = MAX_LINE_LENGTH.saturating_sub(suffix_len);
    if utf16_len(&text) <= keep {
        return format!("{text}{SUFFIX}");
    }

    let mut used = 0usize;
    let mut cut = String::new();
    for ch in text.chars() {
        let width = ch.len_utf16();
        if used + width > keep {
            break;
        }
        used += width;
        cut.push(ch);
    }
    format!("{cut}{SUFFIX}")
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn screenshot_errors_use_structured_levels_and_exception_heads() {
        for line in ["2026-12-08 09:12:05 [ERR] 连接失败", "09:12:05 | fatal | 网络初始化失败",
            "Traceback (most recent call last):", "System.IO.IOException: disk full", "\x1b[31m[ERROR]\x1b[0m 失败"] {
            assert!(is_screenshot_error(line), "{line}");
        }
        for line in ["[INFO] 正在读取 ERROR 模块", "[WARN] ValueError: 使用默认值继续",
            "识别失败，正在重试", "正在清理 [ERR] 日志"] {
            assert!(!is_screenshot_error(line), "{line}");
        }
    }

    #[test]
    fn normalize_strips_ansi_and_collapses() {
        assert_eq!(normalize_line("\u{1B}[31m错误\u{1B}[0m  了"), "错误 了");
        assert_eq!(normalize_line("  a\t\t b  "), "a b");
        assert_eq!(normalize_line("x\r\ny"), "xy");
        assert_eq!(normalize_line("a\u{0}\u{7}b"), "ab");
    }

    #[test]
    fn normalize_truncates_at_300_utf16_units() {
        let long = "中".repeat(400);
        let cut = normalize_line(&long);
        assert_eq!(utf16_len(&cut), 301, "300 个字符 + 省略号");
        assert!(cut.ends_with('\u{2026}'));
    }

    #[test]
    fn classify_three_field_shapes() {
        assert_eq!(classify("[ERROR] 启动失败"), Level::Error);
        assert_eq!(classify("[INF] 正常"), Level::Info);
        assert_eq!(classify("2026-10-16 12:26:08 INFO 开始"), Level::Info);
        assert_eq!(classify("2026-10-16 | WARNING | 慢"), Level::Warn);
        assert_eq!(classify("[TRC] fn enter"), Level::Trace);
        // 正文里的 error 不算级别
        assert_eq!(classify("正在处理 error 模块"), Level::Unknown);
        assert_eq!(classify("[任务] 完成"), Level::Unknown);
    }

    #[test]
    fn archive_gate_keeps_unknown() {
        assert!(!should_archive(Level::Trace, false));
        assert!(!should_archive(Level::Debug, false));
        assert!(should_archive(Level::Info, false));
        assert!(should_archive(Level::Unknown, false));
        assert!(should_archive(Level::Trace, true));
    }

    #[test]
    fn keyword_is_case_insensitive() {
        let keywords = vec!["TaskChainError".to_string(), "  ".to_string()];
        assert!(matches_keyword("taskchainerror at node", &keywords));
        assert!(!matches_keyword("nothing", &keywords));
    }

    #[test]
    fn truncated_suffix_keeps_head() {
        let text = truncated_suffix("A".repeat(400));
        assert!(text.starts_with("AAAA"));
        assert!(text.ends_with("已截断]"));
    }
}
