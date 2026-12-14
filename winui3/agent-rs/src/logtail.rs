// 外部日志增量读（P3）：文件发现 / 字节位置 / 编码探测 / 降噪闸门。
//
// 逐条对应 Services/ExternalLogTail.cs 的未适配链路（view=raw）。投影与逐脚本适配
// 不在这一层：那是"显示形态"，由主控按自己的规则再加工，代理只负责把行抽出来。
//
// 三个不变量，改代码时别破坏：
//   1. offset 只提交"已经进了 Pending 的字节"，行数上限截断时下一拍从同一位置重读；
//   2. \r 是进度刷新而不是换行（`10%\r20%\r…` 只留最后一段）；
//   3. 结论来自复查（文件长度与 64 字节锚点），不来自"我记得读过"。

use crate::text::{self, Level};
use crate::winfs;
use std::collections::HashSet;
use std::fs::File;
use std::io::{self, Read, Seek, SeekFrom};

pub const DEFAULT_PATTERN: &str = "*.log";
pub const DEFAULT_FOLLOW_TAIL: bool = true;

/// 单拍最多读多少字节 —— 日志文件可能在几秒内暴涨，一轮必须封顶。
const MAX_READ_BYTES_PER_POLL: usize = 256 * 1024;
/// 单拍最多产出多少行。
const MAX_OUTPUT_LINES_PER_POLL: usize = 200;
/// 单行最多缓存多少字节，超了进"丢弃扫描"模式。
const MAX_PENDING_BYTES: usize = 64 * 1024;
/// 递归最多几层（LALC 的 logs/<run_id>/ 只有一层）。
const MAX_RECURSIVE_DEPTH: u32 = 3;
/// 递归最多收多少个文件。
const MAX_RECURSIVE_FILES: usize = 500;
/// 锚点长度：用它判断文件是否被截断重建。
const ANCHOR_BYTES: u64 = 64;

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum EncodingMode {
    Auto,
    Utf8,
    Gbk,
}

impl EncodingMode {
    pub fn parse(value: &str) -> Self {
        match value.trim().to_ascii_lowercase().as_str() {
            "utf8" => EncodingMode::Utf8,
            "gbk" => EncodingMode::Gbk,
            _ => EncodingMode::Auto,
        }
    }
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum Bom {
    Utf8,
    Utf16Le,
    Utf16Be,
    Utf32Le,
    Utf32Be,
}

/// 抽出来的一行。P3 只有"面板档 = 节点档"一种形态，投影留给显示层。
#[derive(Debug, Clone, PartialEq)]
pub struct Line {
    pub text: String,
    pub level: Level,
    pub keyword_hit: bool,
    pub fresh: bool,
    pub raw_error: bool,
}

pub struct TailConfig {
    /// 日志文件或日志目录，支持 `%ProgramData%` 这类环境变量。
    pub root: String,
    /// 分号分隔的通配符，空串回落 `*.log`。
    pub pattern: String,
    pub encoding: EncodingMode,
    pub follow_tail: bool,
    pub recursive: bool,
    pub keywords: Vec<String>,
    pub track_capture_baseline: bool,
    pub detect_raw_errors: bool,
}

impl Default for TailConfig {
    fn default() -> Self {
        Self {
            root: String::new(),
            pattern: DEFAULT_PATTERN.to_string(),
            encoding: EncodingMode::Auto,
            follow_tail: DEFAULT_FOLLOW_TAIL,
            recursive: false,
            keywords: Vec::new(),
            track_capture_baseline: false,
            detect_raw_errors: true,
        }
    }
}

struct Cursor {
    offset: u64,
    creation: u64,
    error_baseline: u64,
    pending_start: u64,
    progress_start: u64,
    discarded_bytes: u64,
    anchor: Vec<u8>,
    pending: Vec<u8>,
    discard_probe: Vec<u8>,
    /// 孤立 `\r` 之后累积的进度段，遇到换行或收尾才输出一次。
    progress: Vec<u8>,
    bom: Option<Bom>,
    header_checked: bool,
    discarding_oversize: bool,
}

impl Cursor {
    fn new(creation: u64) -> Self {
        Self {
            offset: 0,
            creation,
            error_baseline: 0,
            pending_start: 0,
            progress_start: 0,
            discarded_bytes: 0,
            anchor: Vec::new(),
            pending: Vec::new(),
            discard_probe: Vec::new(),
            progress: Vec::new(),
            bom: None,
            header_checked: false,
            discarding_oversize: false,
        }
    }

    fn width(&self) -> usize {
        match self.bom {
            Some(Bom::Utf16Le) | Some(Bom::Utf16Be) => 2,
            Some(Bom::Utf32Le) | Some(Bom::Utf32Be) => 4,
            _ => 1,
        }
    }

    fn big_endian(&self) -> bool {
        matches!(self.bom, Some(Bom::Utf16Be) | Some(Bom::Utf32Be))
    }
}

/// 解码与关键字是整条链路的常量，打包传递，省得每个辅助函数都多两个参数。
#[derive(Clone, Copy)]
struct Ctx<'a> {
    encoding: EncodingMode,
    keywords: &'a [String],
    error_watch_start: Option<u64>,
    detect_raw_errors: bool,
}

pub struct LogTail {
    root: String,
    patterns: Vec<String>,
    recursive: bool,
    encoding: EncodingMode,
    keywords: Vec<String>,
    /// 用 Vec 而不是 HashMap：.NET 的 Dictionary 枚举是插入顺序，日志行的输出顺序依赖它。
    files: Vec<(String, Cursor)>,
    note: String,
    last_error: String,
    read_error_code: Option<i32>,
    current_file: Option<String>,
    error_watch_start: Option<u64>,
    detect_raw_errors: bool,
}

type CandidateFiles = (Vec<String>, bool, Option<(&'static str, io::Error)>);

impl LogTail {
    pub fn new(config: TailConfig) -> Self {
        let root = expand_and_full(&config.root);
        let mut tail = Self {
            root,
            patterns: parse_patterns(&config.pattern),
            recursive: config.recursive,
            encoding: config.encoding,
            keywords: config.keywords,
            files: Vec::new(),
            note: String::new(),
            last_error: String::new(),
            read_error_code: None,
            current_file: None,
            detect_raw_errors: config.detect_raw_errors,
            error_watch_start: config.track_capture_baseline.then(|| {
                let elapsed = std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH)
                    .unwrap_or_default();
                116_444_736_000_000_000 + (elapsed.as_nanos() / 100) as u64
            }),
        };

        // 构造时建立 baseline：跟尾模式从当前文件末尾开始，只关心本次运行新写的行。
        if let Ok((candidates, _, _)) = tail.candidates() {
            for file in candidates {
                let meta = match winfs::meta(&file) {
                    Some(meta) => meta,
                    None => continue,
                };
                let mut cursor = Cursor::new(meta.creation);
                cursor.offset = if config.follow_tail { meta.length } else { 0 };
                cursor.pending_start = cursor.offset;
                cursor.anchor = read_anchor(&file, cursor.offset);
                detect_existing_bom(&file, &mut cursor);
                if tail.error_watch_start.is_some() {
                    cursor.error_baseline = meta.length;
                    let width = cursor.width();
                    let anchor = &cursor.anchor;
                    if cursor.offset > 0 && cursor.offset != find_bom(anchor).0 as u64 &&
                        (anchor.len() < width || !is_line_feed(anchor, anchor.len() - width, width, cursor.big_endian())) {
                        cursor.error_baseline += 1;
                    }
                }
                tail.files.push((file, cursor));
            }
        }

        tail
    }

    pub fn current_file(&self) -> Option<&str> {
        self.current_file.as_deref()
    }

    /// 最近一次诊断；读取成功后清空，构造期的提示常驻。
    pub fn last_error(&self) -> &str {
        if self.last_error.is_empty() { &self.note } else { &self.last_error }
    }

    pub(crate) fn read_error_code(&self) -> Option<i32> { self.read_error_code }

    /// 是否还有缓存或未读字节 —— 收尾是有界的 drain 循环，靠它决定再来一拍。
    pub fn has_unread_data(&self) -> bool {
        if self
            .files
            .iter()
            .any(|(_, cursor)| {
                !cursor.pending.is_empty() || !cursor.discard_probe.is_empty() || cursor.discarding_oversize
            })
        {
            return true;
        }

        let candidates = match self.candidates() {
            Ok((list, _, _)) => list,
            Err(_) => return true,
        };

        for file in candidates {
            let cursor = match self.files.iter().find(|(path, _)| path.eq_ignore_ascii_case(&file)) {
                Some((_, cursor)) => cursor,
                None => return true,
            };
            let meta = match winfs::meta(&file) {
                Some(meta) => meta,
                None => return true,
            };
            if meta.length != cursor.offset || read_anchor(&file, cursor.offset) != cursor.anchor {
                return true;
            }
        }

        false
    }

    pub fn poll(&mut self) -> Vec<Line> {
        self.read(false)
    }

    /// 停止时读最后新增字节，并把没有换行结尾的半行也发出去。Dispose 前调用。
    pub fn drain(&mut self) -> Vec<Line> {
        self.read(true)
    }

    fn read(&mut self, final_pass: bool) -> Vec<Line> {
        let mut result = Vec::new();
        self.read_error_code = None;

        let (mut candidates, overflow, enumeration_error) = match self.candidates() {
            Ok(pair) => pair,
            Err(error) => {
                self.read_error_code = Some(error.raw_os_error().unwrap_or(-1));
                self.last_error = format!("枚举外部日志失败：{error}");
                return result;
            }
        };

        if overflow && self.note.is_empty() {
            self.note = format!(
                "日志目录里的匹配文件超过 {MAX_RECURSIVE_FILES} 个，只跟了前 {MAX_RECURSIVE_FILES} 个：{}（建议缩小目录或模式）",
                self.root
            );
        }

        if candidates.is_empty() {
            // 没有匹配文件时，现存 cursor 都属于已轮转或已删除的文件。
            self.files.clear();
            self.last_error = format!(
                "等待日志文件：{}（匹配 {}）",
                self.root,
                self.patterns.join(";")
            );
            if let Some((api, error)) = enumeration_error { self.set_read_error(api, error); }
            return result;
        }

        candidates.sort_by(|left, right| {
            let a = winfs::meta(left).map(|m| m.last_write).unwrap_or(0);
            let b = winfs::meta(right).map(|m| m.last_write).unwrap_or(0);
            b.cmp(&a)
        });
        self.current_file = Some(candidates[0].clone());

        let candidate_set: HashSet<String> = candidates.iter().map(|p| p.to_ascii_lowercase()).collect();
        let retired: HashSet<String> = self
            .files
            .iter()
            .map(|(path, _)| path.to_ascii_lowercase())
            .filter(|path| !candidate_set.contains(path))
            .collect();

        // 删除的文件直接淘汰；重命名后不再匹配的旧文件最多再收一拍。
        self.files.retain(|(path, _)| !matches!(winfs::try_meta(path), Ok(None)));

        let mut order: Vec<String> = self.files.iter().map(|(path, _)| path.clone()).collect();
        order.push(candidates[0].clone());
        let mut seen = HashSet::new();
        order.retain(|path| seen.insert(path.to_ascii_lowercase()));

        let mut files = std::mem::take(&mut self.files);
        let ctx = Ctx { encoding: self.encoding, keywords: &self.keywords, detect_raw_errors: self.detect_raw_errors,
            error_watch_start: if final_pass { None } else { self.error_watch_start } };
        let mut bytes_remaining = MAX_READ_BYTES_PER_POLL;
        let mut read_error = enumeration_error;

        for path in order {
            if bytes_remaining == 0 || result.len() >= MAX_OUTPUT_LINES_PER_POLL {
                break;
            }
            if let Err(error) = read_file(&mut files, &path, &mut result, ctx, final_pass, &mut bytes_remaining) {
                read_error.get_or_insert(("read-log-file", error));
            }
            if retired.contains(&path.to_ascii_lowercase()) || matches!(winfs::try_meta(&path), Ok(None)) {
                files.retain(|(tracked, _)| !tracked.eq_ignore_ascii_case(&path));
            }
        }

        self.files = files;
        if let Some((api, error)) = read_error {
            self.set_read_error(api, error);
        } else {
            self.last_error.clear();
        }
        result
    }

    fn set_read_error(&mut self, api: &str, error: io::Error) {
        self.read_error_code = Some(error.raw_os_error().unwrap_or(-1));
        self.last_error = format!("读取外部日志失败（{api}）：{error}");
    }

    fn candidates(&self) -> io::Result<CandidateFiles> {
        if self.root.is_empty() {
            return Err(io::Error::new(io::ErrorKind::InvalidInput, "日志路径为空"));
        }

        let meta = match winfs::try_meta(&self.root)? {
            Some(meta) => meta,
            // 目录还不存在是常态（脚本启动后才建），按"暂时没有文件"处理。
            None => return Ok((Vec::new(), false, None)),
        };

        if !meta.is_dir {
            // 直接指定了文件：模式与递归都不参与。
            return Ok((vec![self.root.clone()], false, None));
        }

        Ok(self.enumerate_matches())
    }

    fn enumerate_matches(&self) -> CandidateFiles {
        let mut result = Vec::new();
        let mut seen = HashSet::new();
        let mut overflow = false;
        let mut first_error = None;

        for pattern in &self.patterns {
            let files = winfs::enumerate_files_with_errors(
                &self.root,
                pattern,
                self.recursive,
                MAX_RECURSIVE_DEPTH,
                MAX_RECURSIVE_FILES,
                |api, error| { first_error.get_or_insert((api, error)); },
            );
            for file in files {
                if result.len() >= MAX_RECURSIVE_FILES {
                    overflow = true;
                    break;
                }
                if self.recursive && winfs::depth_of(&self.root, &file) > MAX_RECURSIVE_DEPTH {
                    continue;
                }
                if seen.insert(file.to_ascii_lowercase()) {
                    result.push(file);
                }
            }
            if overflow {
                break;
            }
        }

        (result, overflow, first_error)
    }
}

// ---------------- 单文件读取 ----------------

fn read_file(
    files: &mut Vec<(String, Cursor)>,
    path: &str,
    result: &mut Vec<Line>,
    ctx: Ctx<'_>,
    final_pass: bool,
    bytes_remaining: &mut usize,
) -> io::Result<()> {
    let meta = match winfs::try_meta(path)? {
        Some(meta) => meta,
        None => return Ok(()),
    };
    let mut file = match File::open(path) {
        Ok(file) => file,
        Err(error) if error.kind() == io::ErrorKind::NotFound => return Ok(()),
        Err(error) => return Err(error),
    };

    let index = match files.iter().position(|(tracked, _)| tracked.eq_ignore_ascii_case(path)) {
        Some(index) => index,
        None => {
            let mut cursor = Cursor::new(meta.creation);
            if ctx.error_watch_start.is_some_and(|start| meta.creation <= start) {
                cursor.error_baseline = meta.length;
            }
            files.push((path.to_string(), cursor));
            files.len() - 1
        }
    };

    // baseline 之后的截断 / 重建也必须从零开始，不能 min(baseline, length)。
    let reset = meta.creation != files[index].1.creation
        || meta.length < files[index].1.offset
        || read_anchor(path, files[index].1.offset) != files[index].1.anchor;
    if reset {
        files[index].1 = Cursor::new(meta.creation);
    }

    let cursor = &mut files[index].1;
    file.seek(SeekFrom::Start(cursor.offset))?;
    let end = meta.length;

    // 上一拍可能在输出上限处停下，但完整行已经在 Pending 里 —— 先消费掉，
    // 否则文件到 EOF 时不会再进入下面的读取循环。
    extract_lines(cursor, result, ctx, false);

    let mut buffer = [0u8; 4096];
    let mut read_error = None;
    while cursor.offset < end && *bytes_remaining > 0 && result.len() < MAX_OUTPUT_LINES_PER_POLL {
        let want = std::cmp::min(
            std::cmp::min(buffer.len(), *bytes_remaining),
            (end - cursor.offset) as usize,
        );
        let read = match file.read(&mut buffer[..want]) {
            Ok(read) => read,
            Err(error) => { read_error = Some(error); break; }
        };
        if read == 0 {
            break;
        }

        let consumed = append_bytes(cursor, &buffer[..read], result, ctx);
        // 只有已保存到 cursor 或已转换为输出的字节才提交 offset。
        cursor.offset += consumed as u64;
        *bytes_remaining -= consumed;
        if consumed < read {
            break;
        }
    }

    cursor.anchor = read_anchor(path, cursor.offset);
    if final_pass && cursor.offset >= end && result.len() < MAX_OUTPUT_LINES_PER_POLL {
        flush_final(cursor, result, ctx);
    }
    read_error.map_or(Ok(()), Err)
}

fn append_bytes(cursor: &mut Cursor, buffer: &[u8], result: &mut Vec<Line>, ctx: Ctx<'_>) -> usize {
    if !cursor.discarding_oversize
        && cursor.pending.len() >= MAX_PENDING_BYTES
        && result.len() < MAX_OUTPUT_LINES_PER_POLL
    {
        extract_lines(cursor, result, ctx, false);
        if cursor.pending.len() >= MAX_PENDING_BYTES && result.len() < MAX_OUTPUT_LINES_PER_POLL {
            cursor.discarding_oversize = true;
            cursor.discard_probe.clear();
        }
    }

    let mut i = 0;
    while i < buffer.len() && result.len() < MAX_OUTPUT_LINES_PER_POLL {
        if cursor.discarding_oversize {
            consume_discarded_byte(cursor, buffer[i], result, ctx);
            i += 1;
            continue;
        }

        cursor.pending.push(buffer[i]);
        i += 1;

        if cursor.pending.len() < MAX_PENDING_BYTES || result.len() >= MAX_OUTPUT_LINES_PER_POLL {
            continue;
        }

        extract_lines(cursor, result, ctx, false);
        if result.len() < MAX_OUTPUT_LINES_PER_POLL && cursor.pending.len() >= MAX_PENDING_BYTES {
            // 没有换行的行只保留固定大小前缀；后续字节只扫描行结束符。
            cursor.discarding_oversize = true;
            cursor.discard_probe.clear();
        }
    }

    if !cursor.discarding_oversize && result.len() < MAX_OUTPUT_LINES_PER_POLL {
        extract_lines(cursor, result, ctx, false);
    }

    i
}

fn extract_lines(cursor: &mut Cursor, result: &mut Vec<Line>, ctx: Ctx<'_>, final_pass: bool) {
    if !cursor.header_checked {
        // 跨拍的多字节字符暂存原始字节，完整行到达后才解码；
        // \r 也算行界 —— 只有进度条的程序可能整段都没有 \n。
        if !final_pass && cursor.pending.len() < 4 && !has_line_break(&cursor.pending) {
            return;
        }

        let (bom_length, bom) = find_bom(&cursor.pending);
        cursor.bom = bom;
        cursor.header_checked = true;
        if bom_length > 0 {
            cursor.pending.drain(0..bom_length);
            cursor.pending_start += bom_length as u64;
        }
    }

    let width = cursor.width();
    let big_endian = cursor.big_endian();
    let mut start = 0usize;
    let mut i = 0usize;

    while i + width <= cursor.pending.len() {
        if is_line_feed(&cursor.pending, i, width, big_endian) {
            emit_segment(cursor, start, i - start, result, ctx);
            start = i + width;
            i = start;
            if result.len() >= MAX_OUTPUT_LINES_PER_POLL {
                break;
            }
            continue;
        }

        if is_carriage_return(&cursor.pending, i, width, big_endian) {
            let next = i + width;
            if next + width <= cursor.pending.len() && is_line_feed(&cursor.pending, next, width, big_endian) {
                // \r\n：先把进度段补出来，再当一次普通换行。
                emit_segment(cursor, start, i - start, result, ctx);
                start = next + width;
                i = start;
                if result.len() >= MAX_OUTPUT_LINES_PER_POLL {
                    break;
                }
                continue;
            }

            if next + width > cursor.pending.len() && !final_pass {
                // 末字节可能是 \r\n 的前半：等下一拍再判，别把 \r\n 切成两行。
                break;
            }

            // 孤立的 \r：进度刷新，整段覆盖进 Progress，不直接产出。
            cursor.progress.clear();
            cursor.progress_start = cursor.pending_start + start as u64;
            if i > start {
                cursor.progress.extend_from_slice(&cursor.pending[start..i]);
            }
            start = next;
            i = start;
            continue;
        }

        i += width;
    }

    if start > 0 {
        cursor.pending.drain(0..start);
        cursor.pending_start += start as u64;
    }

    // 达到批次行数上限时保留完整尾行给下一轮，不能把它们合并成一行。
    if final_pass && result.len() < MAX_OUTPUT_LINES_PER_POLL {
        if !cursor.pending.is_empty() {
            // 收尾时还有半行：它同样覆盖了之前那一段进度，直接发它。
            cursor.progress.clear();
            let bytes = cursor.pending.clone();
            add_line(cursor, &bytes, result, ctx, false, cursor.pending_start);
            cursor.pending.clear();
        } else {
            flush_progress(cursor, result, ctx);
        }
    }
}

/// 输出一段到换行为止的内容。
///
/// 与挂起的进度段的关系按终端语义处理：`\r` 只是回到行首，之后写进来的字符会覆盖
/// 旧内容。所以本段非空时直接丢弃进度段，只有本段为空（`\r\n` 或末拍）才补出来。
fn emit_segment(cursor: &mut Cursor, start: usize, count: usize, result: &mut Vec<Line>, ctx: Ctx<'_>) {
    if count > 0 {
        cursor.progress.clear();
        let bytes = cursor.pending[start..start + count].to_vec();
        add_line(cursor, &bytes, result, ctx, false, cursor.pending_start + start as u64);
        return;
    }

    flush_progress(cursor, result, ctx);
}

/// 输出进度条的最后一段。批次数满时不输出也不清空 —— 这些字节已经出了 Pending，
/// 清掉就真丢了，留给下一拍。
fn flush_progress(cursor: &mut Cursor, result: &mut Vec<Line>, ctx: Ctx<'_>) {
    if cursor.progress.is_empty() || result.len() >= MAX_OUTPUT_LINES_PER_POLL {
        return;
    }
    let bytes = cursor.progress.clone();
    add_line(cursor, &bytes, result, ctx, false, cursor.progress_start);
    cursor.progress.clear();
}

fn consume_discarded_byte(cursor: &mut Cursor, value: u8, result: &mut Vec<Line>, ctx: Ctx<'_>) {
    let width = cursor.width();
    cursor.discarded_bytes += 1;
    cursor.discard_probe.push(value);
    if cursor.discard_probe.len() < width {
        return;
    }

    let big_endian = cursor.big_endian();
    if is_line_feed(&cursor.discard_probe, 0, width, big_endian)
        || is_carriage_return(&cursor.discard_probe, 0, width, big_endian)
    {
        let bytes = cursor.pending.clone();
        add_line(cursor, &bytes, result, ctx, true, cursor.pending_start);
        cursor.pending_start += bytes.len() as u64 + cursor.discarded_bytes;
        cursor.discarded_bytes = 0;
        cursor.pending.clear();
        cursor.discarding_oversize = false;
    }

    cursor.discard_probe.clear();
}

fn flush_final(cursor: &mut Cursor, result: &mut Vec<Line>, ctx: Ctx<'_>) {
    if cursor.discarding_oversize {
        let bytes = cursor.pending.clone();
        add_line(cursor, &bytes, result, ctx, true, cursor.pending_start);
        cursor.pending.clear();
        cursor.discard_probe.clear();
        cursor.discarding_oversize = false;
        return;
    }

    extract_lines(cursor, result, ctx, true);
}

fn add_line(cursor: &Cursor, bytes: &[u8], result: &mut Vec<Line>, ctx: Ctx<'_>,
    was_truncated: bool, line_start: u64) {
    let decoded = decode(bytes, cursor.bom, ctx.encoding);
    let raw = decoded.trim_end_matches('\r');
    let mut text = text::normalize_line(raw);
    if was_truncated && !text.is_empty() {
        text = text::truncated_suffix(text);
    }
    if text.is_empty() {
        return;
    }

    let level = text::classify(&text);
    let keyword_hit = text::matches_keyword(&text, ctx.keywords);
    let fresh = ctx.error_watch_start.is_some() && line_start >= cursor.error_baseline;
    let raw_error = fresh && ctx.detect_raw_errors && text::is_screenshot_error(raw);
    result.push(Line { text, level, keyword_hit, fresh, raw_error });
}

// ---------------- 编码 ----------------

fn decode(bytes: &[u8], bom: Option<Bom>, mode: EncodingMode) -> String {
    match bom {
        Some(Bom::Utf8) => String::from_utf8_lossy(bytes).into_owned(),
        Some(Bom::Utf16Le) => decode_utf16(bytes, false),
        Some(Bom::Utf16Be) => decode_utf16(bytes, true),
        Some(Bom::Utf32Le) => decode_utf32(bytes, false),
        Some(Bom::Utf32Be) => decode_utf32(bytes, true),
        None => match mode {
            EncodingMode::Gbk => winfs::gbk_decode(bytes),
            EncodingMode::Utf8 => String::from_utf8_lossy(bytes).into_owned(),
            // BOM 优先；无 BOM 时按完整行严格校验 UTF-8，失败才回退 GBK。
            EncodingMode::Auto => match std::str::from_utf8(bytes) {
                Ok(text) => text.to_string(),
                Err(_) => winfs::gbk_decode(bytes),
            },
        },
    }
}

fn decode_utf16(bytes: &[u8], big_endian: bool) -> String {
    let units: Vec<u16> = bytes
        .chunks_exact(2)
        .map(|chunk| {
            if big_endian {
                u16::from_be_bytes([chunk[0], chunk[1]])
            } else {
                u16::from_le_bytes([chunk[0], chunk[1]])
            }
        })
        .collect();
    String::from_utf16_lossy(&units)
}

fn decode_utf32(bytes: &[u8], big_endian: bool) -> String {
    let mut result = String::new();
    for chunk in bytes.chunks_exact(4) {
        let value = if big_endian {
            u32::from_be_bytes([chunk[0], chunk[1], chunk[2], chunk[3]])
        } else {
            u32::from_le_bytes([chunk[0], chunk[1], chunk[2], chunk[3]])
        };
        result.push(char::from_u32(value).unwrap_or('\u{FFFD}'));
    }
    result
}

fn find_bom(bytes: &[u8]) -> (usize, Option<Bom>) {
    if bytes.len() >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0 && bytes[3] == 0 {
        return (4, Some(Bom::Utf32Le));
    }
    if bytes.len() >= 4 && bytes[0] == 0 && bytes[1] == 0 && bytes[2] == 0xFE && bytes[3] == 0xFF {
        return (4, Some(Bom::Utf32Be));
    }
    if bytes.len() >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF {
        return (3, Some(Bom::Utf8));
    }
    if bytes.len() >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE {
        return (2, Some(Bom::Utf16Le));
    }
    if bytes.len() >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF {
        return (2, Some(Bom::Utf16Be));
    }
    (0, None)
}

fn has_line_break(bytes: &[u8]) -> bool {
    bytes.iter().any(|&value| value == 10 || value == 13)
}

fn is_line_feed(bytes: &[u8], offset: usize, width: usize, big_endian: bool) -> bool {
    matches_code_unit(bytes, offset, width, big_endian, 10)
}

fn is_carriage_return(bytes: &[u8], offset: usize, width: usize, big_endian: bool) -> bool {
    matches_code_unit(bytes, offset, width, big_endian, 13)
}

/// 比较一个码元。UTF-16 / UTF-32 下有效字节在低位，高位补 0；
/// UTF-8 与 GBK 下 0x0A / 0x0D 不可能出现在多字节字符的后续字节里，按字节比对即可。
fn matches_code_unit(bytes: &[u8], offset: usize, width: usize, big_endian: bool, value: u8) -> bool {
    if offset + width > bytes.len() {
        return false;
    }
    for i in 0..width {
        let effective = if i == if big_endian { width - 1 } else { 0 } { value } else { 0 };
        if bytes[offset + i] != effective {
            return false;
        }
    }
    true
}

// ---------------- 文件辅助 ----------------

fn read_anchor(path: &str, offset: u64) -> Vec<u8> {
    if offset == 0 {
        return Vec::new();
    }
    let length = std::cmp::min(ANCHOR_BYTES, offset) as usize;
    let mut bytes = vec![0u8; length];
    let mut file = match File::open(path) {
        Ok(file) => file,
        Err(_) => return Vec::new(),
    };
    if file.seek(SeekFrom::Start(offset - length as u64)).is_err() {
        return Vec::new();
    }
    match file.read_exact(&mut bytes) {
        Ok(_) => bytes,
        Err(_) => Vec::new(),
    }
}

fn detect_existing_bom(path: &str, cursor: &mut Cursor) {
    let mut prefix = [0u8; 4];
    let read = match File::open(path) {
        Ok(mut file) => file.read(&mut prefix).unwrap_or(0),
        Err(_) => 0,
    };
    let (_, bom) = find_bom(&prefix[..read]);
    cursor.bom = bom;
    // 从文件末尾开始时行首已经越过了 BOM，后续行只需按同一种编码解码。
    cursor.header_checked = cursor.offset > 0;
}

fn parse_patterns(pattern: &str) -> Vec<String> {
    let mut result: Vec<String> = pattern
        .split(';')
        .map(|part| part.trim())
        .filter(|part| !part.is_empty())
        .map(|part| part.to_string())
        .collect();
    if result.is_empty() {
        result.push(DEFAULT_PATTERN.to_string());
    }
    result
}

fn expand_and_full(path: &str) -> String {
    let expanded = expand_environment_variables(path.trim());
    if expanded.is_empty() {
        return String::new();
    }
    match std::path::absolute(&expanded) {
        Ok(resolved) => resolved.to_string_lossy().to_string(),
        Err(_) => expanded,
    }
}

/// `%VAR%` 替换；找不到的变量保持原样（与 Environment.ExpandEnvironmentVariables 一致）。
fn expand_environment_variables(text: &str) -> String {
    let chars: Vec<char> = text.chars().collect();
    let mut result = String::with_capacity(text.len());
    let mut i = 0;

    while i < chars.len() {
        if chars[i] != '%' {
            result.push(chars[i]);
            i += 1;
            continue;
        }

        match chars[i + 1..].iter().position(|&c| c == '%') {
            None => {
                result.push('%');
                i += 1;
            }
            Some(offset) => {
                let end = i + 1 + offset;
                let name: String = chars[i + 1..end].iter().collect();
                match std::env::var(&name) {
                    Ok(value) => result.push_str(&value),
                    Err(_) => {
                        // 原样保留，包含两个百分号。
                        result.extend(&chars[i..=end]);
                    }
                }
                i = end + 1;
            }
        }
    }

    result
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::Write;

    fn temp_dir(name: &str) -> std::path::PathBuf {
        let dir = std::env::temp_dir().join(name);
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        dir
    }

    fn tail_for(dir: &std::path::Path) -> LogTail {
        LogTail::new(TailConfig {
            root: dir.to_string_lossy().to_string(),
            follow_tail: false,
            ..Default::default()
        })
    }

    #[test]
    fn screenshot_capture_baseline_excludes_history_partial_lines_and_final_drain() {
        use std::io::Write;
        let dir = temp_dir("yomori-tail-screenshot-errors");
        let path = dir.join("run.log");
        let append = |value: &str| {
            std::fs::OpenOptions::new().append(true).open(&path).unwrap()
                .write_all(value.as_bytes()).unwrap();
        };
        for follow_tail in [false, true] {
            std::fs::write(&path, "[ERROR] 历史错误\n历史半行").unwrap();
            let mut tail = LogTail::new(TailConfig {
                root: path.to_string_lossy().to_string(),
                follow_tail,
                track_capture_baseline: true,
                ..Default::default()
            });
            append("[ERROR] 历史续行\n");
            let lines = tail.poll();
            assert!(follow_tail || lines.iter().any(|line| line.text.contains("历史错误")));
            assert!(lines.iter().all(|line| !line.fresh && !line.raw_error));
            append("[ERROR] 本轮半行");
            assert!(tail.poll().iter().all(|line| !line.fresh));
            append("\n");
            assert_eq!(tail.poll().iter().filter(|line| line.fresh && line.raw_error).count(), 1);
            std::fs::write(&path, "[ERR] 轮转\n").unwrap();
            assert_eq!(tail.poll().iter().filter(|line| line.fresh && line.raw_error).count(), 1);
            append("[ERROR] 收尾");
            let lines = tail.drain();
            assert!(lines.iter().any(|line| line.text.contains("收尾")));
            assert!(lines.iter().all(|line| !line.fresh && !line.raw_error));
        }

        std::fs::write(&path, "[ERROR] 历史错误\n").unwrap();
        let mut tail = LogTail::new(TailConfig {
            root: path.to_string_lossy().to_string(),
            follow_tail: false,
            track_capture_baseline: true,
            detect_raw_errors: false,
            ..Default::default()
        });
        append("[ERROR] 本轮错误\n");
        let lines = tail.poll();
        assert!(lines.iter().all(|line| !line.raw_error));
        let fresh: Vec<_> = lines.iter().filter(|line| line.fresh).collect();
        assert_eq!(fresh.len(), 1);
        assert!(fresh[0].text.contains("本轮错误"));
        let _ = std::fs::remove_dir_all(dir);
    }

    #[test]
    fn reads_new_lines_from_beginning() {
        let dir = temp_dir("yomori-tail-basic");
        let log = dir.join("run.log");
        std::fs::write(&log, "[INF] 第一行\n[WRN] 第二行\n").unwrap();

        let mut tail = tail_for(&dir);
        let lines = tail.poll();
        assert_eq!(lines.len(), 2, "{lines:?}");
        assert_eq!(lines[0].text, "[INF] 第一行");
        assert_eq!(lines[0].level, Level::Info);
        assert_eq!(lines[1].level, Level::Warn);

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn follow_tail_skips_existing_content() {
        let dir = temp_dir("yomori-tail-follow");
        let log = dir.join("run.log");
        std::fs::write(&log, "老内容\n").unwrap();

        let mut tail = LogTail::new(TailConfig {
            root: dir.to_string_lossy().to_string(),
            follow_tail: true,
            ..Default::default()
        });
        assert!(tail.poll().is_empty(), "跟尾模式不该把已有内容倒出来");

        let mut file = std::fs::OpenOptions::new().append(true).open(&log).unwrap();
        writeln!(file, "新内容").unwrap();
        let lines = tail.poll();
        assert_eq!(lines.len(), 1);
        assert_eq!(lines[0].text, "新内容");

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn carriage_return_keeps_only_last_segment() {
        let dir = temp_dir("yomori-tail-progress");
        let log = dir.join("run.log");
        std::fs::write(&log, "10%\r20%\r30%\n完成\n").unwrap();

        let mut tail = tail_for(&dir);
        let lines = tail.poll();
        let texts: Vec<&str> = lines.iter().map(|l| l.text.as_str()).collect();
        assert_eq!(texts, vec!["30%", "完成"], "进度条只留最后一段");

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn gbk_lines_decode_without_question_marks() {
        let dir = temp_dir("yomori-tail-gbk");
        let log = dir.join("run.log");
        // "[ERROR] 启动失败\n"：级别字段是 ASCII，正文是 GBK。
        let mut bytes = b"[ERROR] ".to_vec();
        bytes.extend_from_slice(&[0xC6, 0xF4, 0xB6, 0xAF, 0xCA, 0xA7, 0xB0, 0xDC]);
        bytes.push(b'\n');
        std::fs::write(&log, &bytes).unwrap();

        let mut tail = tail_for(&dir);
        let lines = tail.poll();
        assert_eq!(lines.len(), 1);
        assert_eq!(lines[0].text, "[ERROR] 启动失败");
        assert_eq!(lines[0].level, Level::Error);

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn truncated_file_restarts_from_zero() {
        let dir = temp_dir("yomori-tail-truncate");
        let log = dir.join("run.log");
        std::fs::write(&log, "第一行\n第二行\n").unwrap();

        let mut tail = tail_for(&dir);
        assert_eq!(tail.poll().len(), 2);

        std::fs::write(&log, "重建\n").unwrap();
        let lines = tail.poll();
        assert_eq!(lines.len(), 1, "截断重建必须从零开始：{lines:?}");
        assert_eq!(lines[0].text, "重建");

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn partial_line_waits_for_next_poll() {
        let dir = temp_dir("yomori-tail-partial");
        let log = dir.join("run.log");
        std::fs::write(&log, "完整行\n未完").unwrap();

        let mut tail = tail_for(&dir);
        let first = tail.poll();
        assert_eq!(first.len(), 1, "半行不该提前输出：{first:?}");

        let mut file = std::fs::OpenOptions::new().append(true).open(&log).unwrap();
        writeln!(file, "成").unwrap();
        let second = tail.poll();
        assert_eq!(second.len(), 1);
        assert_eq!(second[0].text, "未完成");

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn drain_emits_trailing_half_line() {
        let dir = temp_dir("yomori-tail-drain");
        let log = dir.join("run.log");
        std::fs::write(&log, "最后一行没有换行").unwrap();

        let mut tail = tail_for(&dir);
        assert!(tail.poll().is_empty());

        let lines = tail.drain();
        assert_eq!(lines.len(), 1);
        assert_eq!(lines[0].text, "最后一行没有换行");

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn utf16_bom_lines_are_split_on_code_units() {
        let dir = temp_dir("yomori-tail-utf16");
        let log = dir.join("run.log");
        let mut bytes = vec![0xFF, 0xFE];
        for unit in "第一行\n第二行\n".encode_utf16() {
            bytes.extend_from_slice(&unit.to_le_bytes());
        }
        std::fs::write(&log, &bytes).unwrap();

        let mut tail = tail_for(&dir);
        let lines = tail.poll();
        let texts: Vec<&str> = lines.iter().map(|l| l.text.as_str()).collect();
        assert_eq!(texts, vec!["第一行", "第二行"]);

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn missing_directory_reports_waiting() {
        let mut tail = LogTail::new(TailConfig {
            root: std::env::temp_dir().join("yomori-tail-not-there").to_string_lossy().to_string(),
            ..Default::default()
        });
        assert!(tail.poll().is_empty());
        assert!(tail.last_error().contains("等待日志文件"), "{}", tail.last_error());
    }

    #[test]
    fn keyword_hit_is_marked() {
        let dir = temp_dir("yomori-tail-keyword");
        let log = dir.join("run.log");
        std::fs::write(&log, "[INF] TaskChainError at node A\n").unwrap();

        let mut tail = LogTail::new(TailConfig {
            root: dir.to_string_lossy().to_string(),
            follow_tail: false,
            keywords: vec!["taskchainerror".to_string()],
            ..Default::default()
        });
        let lines = tail.poll();
        assert_eq!(lines.len(), 1);
        assert!(lines[0].keyword_hit);

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn patterns_split_on_semicolon() {
        assert_eq!(parse_patterns(" a.log ;; b.log "), vec!["a.log", "b.log"]);
        assert_eq!(parse_patterns(""), vec![DEFAULT_PATTERN]);
    }
}
