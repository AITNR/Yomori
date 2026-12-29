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
use std::collections::{BTreeMap, HashSet};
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
    anchor: Option<Vec<u8>>,
    pending: Vec<u8>,
    discard_probe: Vec<u8>,
    /// 孤立 `\r` 之后累积的进度段，遇到换行或收尾才输出一次。
    progress: Vec<u8>,
    bom: Option<Bom>,
    header_checked: bool,
    retry_encoding_probe: bool,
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
            anchor: Some(Vec::new()),
            pending: Vec::new(),
            discard_probe: Vec::new(),
            progress: Vec::new(),
            bom: None,
            header_checked: false,
            retry_encoding_probe: false,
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
    initial_failures: BTreeMap<TailFailure, u32>,
    read_failures: BTreeMap<TailFailure, u32>,
    read_complete: bool,
    limit_reached: bool,
    current_file: Option<String>,
    error_watch_start: Option<u64>,
    detect_raw_errors: bool,
}

type FileResult<T> = Result<T, (&'static str, io::Error)>;

#[derive(Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Debug)]
pub(crate) struct TailFailure {
    pub stage: &'static str,
    pub code: i32,
}

impl TailFailure {
    fn new(stage: &'static str, error: &io::Error) -> Self {
        Self { stage, code: error.raw_os_error().unwrap_or(-1) }
    }
}

#[derive(Default)]
struct FailureBatch {
    counts: BTreeMap<TailFailure, u32>,
    first: Option<String>,
}

impl FailureBatch {
    fn record(&mut self, (stage, error): (&'static str, io::Error)) {
        let count = self.counts.entry(TailFailure::new(stage, &error)).or_default();
        *count = count.saturating_add(1);
        self.first.get_or_insert_with(|| format!("读取外部日志失败（{stage}）：{error}"));
    }
}

/// Reserved journal names must never enter ordinary display or raw discovery.
fn raw_journal_name(path: &std::path::Path) -> bool {
    let Some(name) = path.file_name().and_then(|name| name.to_str()) else { return false; };
    let bytes = name.as_bytes();
    bytes.len() == 46 && bytes[..7].eq_ignore_ascii_case(b"raw-v1-") &&
        bytes[39..].eq_ignore_ascii_case(b".rawlog") && bytes[7..39].iter().all(|byte| byte.is_ascii_hexdigit())
}

fn is_managed_raw_journal(path: &str) -> bool {
    use std::os::windows::fs::MetadataExt;
    let path = std::path::Path::new(path);
    raw_journal_name(path) || (std::fs::symlink_metadata(path).is_ok_and(|meta| meta.file_attributes() & 0x400 != 0) &&
        std::fs::canonicalize(path).is_ok_and(|target| raw_journal_name(&target)))
}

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
            initial_failures: BTreeMap::new(),
            read_failures: BTreeMap::new(),
            read_complete: false,
            limit_reached: false,
            current_file: None,
            detect_raw_errors: config.detect_raw_errors,
            error_watch_start: config.track_capture_baseline.then(|| {
                let elapsed = std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH)
                    .unwrap_or_default();
                116_444_736_000_000_000 + (elapsed.as_nanos() / 100) as u64
            }),
        };

        // 构造时建立 baseline：跟尾模式从当前文件末尾开始，只关心本次运行新写的行。
        let mut failures = FailureBatch::default();
        match tail.candidates(&mut failures) {
            Ok((candidates, overflow)) => {
                tail.note_limit(overflow);
                for file in candidates {
                    tail.add_baseline(file, config.follow_tail, &mut failures);
                }
            }
            Err(error) => failures.record(error),
        }
        tail.initial_failures = failures.counts;

        tail
    }

    fn add_baseline(&mut self, file: String, follow_tail: bool, failures: &mut FailureBatch) {
        let meta = match winfs::try_meta(&file) {
            Ok(Some(meta)) => meta,
            Ok(None) => return,
            Err(error) => {
                failures.record(("log-file-metadata", error));
                return;
            }
        };
        let mut cursor = Cursor::new(meta.creation);
        cursor.offset = if follow_tail { meta.length } else { 0 };
        cursor.pending_start = cursor.offset;
        match read_anchor(&file, cursor.offset) {
            Ok(anchor) => cursor.anchor = Some(anchor),
            Err((stage, error)) => {
                cursor.anchor = None;
                if error.kind() != io::ErrorKind::NotFound { failures.record((stage, error)); }
            }
        }
        if let Err((stage, error)) = detect_existing_bom(&file, &mut cursor) {
            cursor.retry_encoding_probe = cursor.offset > 0;
            if error.kind() != io::ErrorKind::NotFound { failures.record((stage, error)); }
        }
        if self.error_watch_start.is_some() {
            cursor.error_baseline = meta.length;
            let width = cursor.width();
            let anchor = cursor.anchor.as_deref().unwrap_or_default();
            if cursor.offset > 0 && cursor.offset != find_bom(anchor).0 as u64 &&
                (anchor.len() < width || !is_line_feed(anchor, anchor.len() - width, width, cursor.big_endian())) {
                cursor.error_baseline += 1;
            }
        }
        self.files.push((file, cursor));
    }

    fn note_limit(&mut self, overflow: bool) {
        if overflow && self.note.is_empty() {
            self.limit_reached = true;
            self.note = format!("日志目录里的匹配文件超过 {MAX_RECURSIVE_FILES} 个，只跟了前 {MAX_RECURSIVE_FILES} 个：{}（建议缩小目录或模式）", self.root);
        }
    }

    pub(crate) fn take_limit_notice(&mut self) -> Option<usize> {
        std::mem::take(&mut self.limit_reached).then_some(MAX_RECURSIVE_FILES)
    }

    // Snapshot only existing baseline evidence, not file data, pending lines, or handles.
    // The separate archive worker opens and reads files asynchronously; a delayed/replaced
    // baseline must be detected rather than silently starting at a new EOF.
    pub(crate) fn raw_source(&self) -> RawSource {
        let baseline = self.files.iter().map(|(path, cursor)| RawBaseline {
            path: path.clone(), creation: cursor.creation, offset: cursor.offset, anchor: cursor.anchor.clone(),
        }).collect();
        RawSource {
            baseline,
            complete: self.initial_failures.is_empty() && !self.limit_reached && self.note.is_empty() && !raw_journal_name(std::path::Path::new(&self.root)),
            view: LogTail {
                root: self.root.clone(), patterns: self.patterns.clone(), recursive: self.recursive,
                encoding: self.encoding, keywords: Vec::new(), files: Vec::new(), note: String::new(),
                last_error: String::new(), initial_failures: BTreeMap::new(), read_failures: BTreeMap::new(),
                read_complete: false, limit_reached: false, current_file: None, error_watch_start: None,
                detect_raw_errors: false,
            },
        }
    }

    pub(crate) fn take_initial_failures(&mut self) -> BTreeMap<TailFailure, u32> {
        std::mem::take(&mut self.initial_failures)
    }

    pub fn current_file(&self) -> Option<&str> {
        self.current_file.as_deref()
    }

    /// 最近一次诊断；读取成功后清空，构造期的提示常驻。
    pub fn last_error(&self) -> &str {
        if self.last_error.is_empty() { &self.note } else { &self.last_error }
    }

    pub(crate) fn take_read_failures(&mut self) -> (BTreeMap<TailFailure, u32>, bool) {
        (std::mem::take(&mut self.read_failures), self.read_complete)
    }

    /// 是否还有缓存或未读字节 —— 收尾是有界的 drain 循环，靠它决定再来一拍。
    pub fn has_unread_data(&self) -> bool {
        self.check_unread_data(&mut FailureBatch::default())
    }

    pub(crate) fn verify_drain(&mut self) -> bool {
        let mut failures = FailureBatch::default();
        let unread = self.check_unread_data(&mut failures);
        for (failure, count) in failures.counts {
            let total = self.read_failures.entry(failure).or_default();
            *total = total.saturating_add(count);
        }
        self.read_complete &= !unread;
        unread
    }

    fn check_unread_data(&self, failures: &mut FailureBatch) -> bool {
        if self
            .files
            .iter()
            .any(|(_, cursor)| !cursor.pending.is_empty() || !cursor.discard_probe.is_empty() || cursor.discarding_oversize)
        {
            return true;
        }

        let (candidates, overflow) = match self.candidates(failures) {
            Ok(candidates) => candidates,
            Err((_, error)) => {
                failures.record(("verify-log-root-metadata", error));
                return true;
            }
        };
        let mut unread = overflow || !failures.counts.is_empty();

        for file in candidates {
            let cursor = match self.files.iter().find(|(path, _)| path.eq_ignore_ascii_case(&file)) {
                Some((_, cursor)) => cursor,
                None => { unread = true; continue; }
            };
            let meta = match winfs::try_meta(&file) {
                Ok(Some(meta)) => meta,
                Ok(None) => continue,
                Err(error) => {
                    failures.record(("verify-log-file-metadata", error));
                    unread = true;
                    continue;
                }
            };
            if meta.length != cursor.offset {
                unread = true;
                continue;
            }
            match read_anchor(&file, cursor.offset) {
                Ok(anchor) => unread |= Some(&anchor) != cursor.anchor.as_ref(),
                Err((_, error)) if error.kind() == io::ErrorKind::NotFound => (),
                Err((_, error)) => {
                    failures.record(("verify-log-anchor", error));
                    unread = true;
                }
            }
        }

        unread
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
        let mut failures = FailureBatch::default();

        let (mut candidates, overflow) = match self.candidates(&mut failures) {
            Ok(pair) => pair,
            Err(error) => {
                failures.record(error);
                (Vec::new(), false)
            }
        };
        let scan_complete = !overflow && failures.counts.is_empty();
        self.note_limit(overflow);

        if candidates.is_empty() && scan_complete {
            // 没有匹配文件时，现存 cursor 都属于已轮转或已删除的文件。
            self.files.clear();
            self.read_failures.clear();
            self.read_complete = true;
            self.last_error = format!(
                "等待日志文件：{}（匹配 {}）",
                self.root,
                self.patterns.join(";")
            );
            return result;
        }

        candidates.sort_by_cached_key(|path| {
            std::cmp::Reverse(match winfs::try_meta(path) {
                Ok(meta) => meta.map_or(0, |meta| meta.last_write),
                Err(error) => {
                    failures.record(("sort-log-file-metadata", error));
                    0
                }
            })
        });
        if let Some(newest) = candidates.first() {
            self.current_file = Some(newest.clone());
        }

        let candidate_set: HashSet<String> = if scan_complete {
            candidates.iter().map(|p| p.to_ascii_lowercase()).collect()
        } else { HashSet::new() };

        // 删除的文件直接淘汰；重命名后不再匹配的旧文件最多再收一拍。
        self.files.retain(|(path, _)| {
            match winfs::try_meta(path) {
                Ok(meta) => meta.is_some(),
                Err(error) => {
                    failures.record(("inspect-tracked-log-metadata", error));
                    true
                }
            }
        });

        let mut order: Vec<String> = self.files.iter().map(|(path, _)| path.clone()).collect();
        order.extend(candidates.into_iter().take(1));
        let mut seen = HashSet::new();
        order.retain(|path| seen.insert(path.to_ascii_lowercase()));

        let mut files = std::mem::take(&mut self.files);
        let ctx = Ctx { encoding: self.encoding, keywords: &self.keywords, detect_raw_errors: self.detect_raw_errors,
            error_watch_start: if final_pass { None } else { self.error_watch_start } };
        let mut bytes_remaining = MAX_READ_BYTES_PER_POLL;
        let mut visited_all = true;
        for path in order {
            if bytes_remaining == 0 || result.len() >= MAX_OUTPUT_LINES_PER_POLL {
                visited_all = false;
                break;
            }
            if let Err(error) = read_file(&mut files, &path, &mut result, ctx, final_pass, &mut bytes_remaining, &mut failures) {
                failures.record(error);
            }
            let retire = (scan_complete && !candidate_set.contains(&path.to_ascii_lowercase())) || match winfs::try_meta(&path) {
                Ok(meta) => meta.is_none(),
                Err(error) => {
                    failures.record(("retire-log-file-metadata", error));
                    false
                }
            };
            if retire {
                files.retain(|(tracked, _)| !tracked.eq_ignore_ascii_case(&path));
            }
        }

        self.files = files;
        self.read_complete = scan_complete && visited_all;
        self.read_failures = failures.counts;
        self.last_error = failures.first.unwrap_or_default();
        result
    }

    fn candidates(&self, failures: &mut FailureBatch) -> FileResult<(Vec<String>, bool)> {
        if is_managed_raw_journal(&self.root) { return Ok((Vec::new(), false)); }
        if self.root.is_empty() {
            return Err(("log-root-metadata", io::Error::new(io::ErrorKind::InvalidInput, "日志路径为空")));
        }

        let meta = match winfs::try_meta(&self.root).map_err(|error| ("log-root-metadata", error))? {
            Some(meta) => meta,
            // 目录还不存在是常态（脚本启动后才建），按"暂时没有文件"处理。
            None => return Ok((Vec::new(), false)),
        };

        if !meta.is_dir {
            // 直接指定了文件：模式与递归都不参与。
            return Ok((vec![self.root.clone()], false));
        }

        Ok(self.enumerate_matches(failures))
    }

    fn enumerate_matches(&self, failures: &mut FailureBatch) -> (Vec<String>, bool) {
        let mut result = Vec::new();
        let mut seen = HashSet::new();
        let mut overflow = false;
        for pattern in &self.patterns {
            let files = winfs::enumerate_files_with_errors(
                &self.root,
                pattern,
                self.recursive,
                MAX_RECURSIVE_DEPTH,
                MAX_RECURSIVE_FILES + 1,
                |api, error| failures.record((api, error)),
            );
            for file in files {
                if is_managed_raw_journal(&file) { continue; }
                if self.recursive && winfs::depth_of(&self.root, &file) > MAX_RECURSIVE_DEPTH {
                    continue;
                }
                if seen.insert(file.to_ascii_lowercase()) {
                    if result.len() == MAX_RECURSIVE_FILES {
                        overflow = true;
                        break;
                    }
                    result.push(file);
                }
            }
            if overflow {
                break;
            }
        }

        (result, overflow)
    }
}

// The archival reader is independent of the display cursor. All observed matching files,
// not just the newest display file, get bounded byte ranges. File handles are held through
// rotation; an observed truncation, disappearance, incomplete scan or cap is explicit partial.
const RAW_MAX_OPEN: usize = 32;
const RAW_MAX_GENERATIONS: u64 = 500;
const RAW_MAX_CAPTURE_BYTES: u64 = 16 * 1024 * 1024;
const RAW_CHUNK: usize = 4096;
const RAW_POLL: usize = 64 * 1024;

#[derive(Clone, Copy, PartialEq, Eq)]
struct RawIdentity(u32, u64);
#[repr(C)]
struct RawFileInfo {
    attrs: u32, creation: [u32; 2], access: [u32; 2], write: [u32; 2],
    volume: u32, size_high: u32, size_low: u32, links: u32,
    index_high: u32, index_low: u32,
}
#[link(name = "kernel32")]
extern "system" {
    fn GetFileInformationByHandle(handle: *mut std::ffi::c_void, info: *mut RawFileInfo) -> i32;
}
fn raw_identity(file: &File) -> io::Result<RawIdentity> {
    use std::os::windows::io::AsRawHandle;
    let mut info: RawFileInfo = unsafe { std::mem::zeroed() };
    if unsafe { GetFileInformationByHandle(file.as_raw_handle(), &mut info) } == 0 {
        return Err(io::Error::last_os_error());
    }
    Ok(RawIdentity(info.volume, (u64::from(info.index_high) << 32) | u64::from(info.index_low)))
}

struct RawStream {
    path: String,
    file: File,
    identity: RawIdentity,
    number: u64,
    offset: u64,
    anchor: Vec<u8>,
    present: bool,
}

struct RawBaseline {
    path: String,
    creation: u64,
    offset: u64,
    anchor: Option<Vec<u8>>,
}

pub(crate) struct RawSource {
    baseline: Vec<RawBaseline>,
    complete: bool,
    view: LogTail,
}

pub(crate) struct RawCapture {
    token: u64,
    seq: u64,
    next: u64,
    written: u64,
    partial: bool,
    online: bool,
    stop: std::sync::Arc<std::sync::atomic::AtomicBool>,
    files: Vec<RawStream>,
}

impl RawCapture {
    pub(crate) fn start(source: &RawSource, token: u64, stop: std::sync::Arc<std::sync::atomic::AtomicBool>,
        send: &mut impl FnMut(crate::proto::Frame) -> bool, command: &str) -> Self {
        let partial = stop.load(std::sync::atomic::Ordering::Acquire) || !source.complete ||
            is_managed_raw_journal(&source.view.root);
        let mut capture = Self { token, seq: 0, next: 0, written: 0, partial, online: true, stop, files: Vec::new() };
        capture.emit("tail_begin", 0, 0, "", "", false, send, command);
        capture.discover(&source.view, Some(&source.baseline), send, command);
        capture
    }

    fn emit(&mut self, kind: &str, file: u64, offset: u64, name: &str, data: &str, complete: bool,
        send: &mut impl FnMut(crate::proto::Frame) -> bool, command: &str) {
        if !self.online || offset > i64::MAX as u64 || name.encode_utf16().count() > 256 {
            self.online = false;
            return;
        }
        self.seq += 1;
        self.online = send(crate::proto::Frame::RawLogV1 { id: command.to_owned(), tail: self.token,
            seq: self.seq, kind: kind.into(), file, offset: offset as i64, name: name.into(),
            data: data.into(), complete });
        if !self.online { self.partial = true; }
    }

    fn stopped(&self) -> bool { self.stop.load(std::sync::atomic::Ordering::Acquire) }

    fn discover(&mut self, tail: &LogTail, baseline: Option<&[RawBaseline]>,
        send: &mut impl FnMut(crate::proto::Frame) -> bool, command: &str) {
        if self.stopped() { self.partial = true; return; }
        if !self.online {
            self.partial |= baseline.is_some_and(|old| !old.is_empty());
            return;
        }
        let mut errors = FailureBatch::default();
        let (candidates, overflow) = match tail.candidates(&mut errors) {
            Ok(value) => value,
            Err(_) => { self.partial = true; return; }
        };
        if self.stopped() { self.partial = true; return; }
        self.partial |= overflow || !errors.counts.is_empty() || candidates.len() > RAW_MAX_OPEN;
        if let Some(baseline) = baseline {
            self.partial |= baseline.iter().any(|old| !candidates.iter().any(|path| path.eq_ignore_ascii_case(&old.path)));
        }
        for entry in &mut self.files { entry.present = false; }
        if candidates.is_empty() {
            if !self.files.is_empty() { self.partial = true; }
            return;
        }
        let Ok(root) = std::fs::canonicalize(&tail.root) else { self.partial = true; return; };
        let mut seen = HashSet::new();
        let mut verified_baseline = HashSet::new();
        for path in candidates.into_iter().take(RAW_MAX_OPEN) {
            if self.stopped() { self.partial = true; break; }
            if !self.online { break; }
            let Ok(actual) = std::fs::canonicalize(&path) else { self.partial = true; continue; };
            if actual != root && !actual.starts_with(&root) { self.partial = true; continue; }
            if raw_journal_name(&actual) { self.partial = true; continue; }
            if self.stopped() { self.partial = true; break; }
            let Ok(mut file) = File::open(&actual) else { self.partial = true; continue; };
            if self.stopped() { self.partial = true; break; }
            let Ok(identity) = raw_identity(&file) else { self.partial = true; continue; };
            if let Some(existing) = self.files.iter_mut().find(|entry| entry.identity == identity) {
                existing.path = path.clone();
                existing.present = true;
                seen.insert(existing.number);
                continue;
            }
            if self.files.len() >= RAW_MAX_OPEN || self.next >= RAW_MAX_GENERATIONS {
                self.partial = true;
                continue;
            }
            let Ok(meta) = file.metadata() else { self.partial = true; continue; };
            if self.stopped() { self.partial = true; break; }
            if !meta.is_file() { self.partial = true; continue; }
            let mut offset = 0;
            let mut verified_path = None;
            if let Some(old) = baseline.and_then(|values| values.iter().find(|old| path.eq_ignore_ascii_case(&old.path))) {
                use std::os::windows::fs::MetadataExt;
                let intact = meta.creation_time() == old.creation && meta.len() >= old.offset &&
                    old.anchor.as_ref().is_some_and(|anchor| read_file_anchor(&mut file, old.offset)
                        .is_ok_and(|actual| &actual == anchor));
                if intact { offset = old.offset; verified_path = Some(old.path.clone()); }
                else { self.partial = true; }
            }
            if self.stopped() { self.partial = true; break; }
            let Ok(anchor) = read_file_anchor(&mut file, offset) else { self.partial = true; continue; };
            if self.stopped() { self.partial = true; break; }
            self.next += 1;
            let number = self.next;
            let name = actual.file_name().map(|x| x.to_string_lossy().into_owned()).unwrap_or_default();
            seen.insert(number);
            self.emit("file_begin", number, offset, &name, "", false, send, command);
            if self.online {
                if let Some(old_path) = verified_path { verified_baseline.insert(old_path); }
            }
            self.files.push(RawStream { path, file, identity, number, offset, anchor, present: true });
        }
        // Candidate presence alone does not prove that the original baseline file was
        // opened, validated and registered. Missing, skipped, duplicate-handle or replaced
        // baseline paths stay unverified and prohibit a complete observed range.
        if let Some(baseline) = baseline {
            self.partial |= baseline.iter().any(|old| !verified_baseline.contains(&old.path));
        }
        if self.files.iter().any(|entry| !seen.contains(&entry.number)) {
            // The handle may still be readable after unlink/rename. Retain and drain it, but
            // cannot prove unseen writes/rotations across a discovery gap.
            self.partial = true;
        }
    }

    pub(crate) fn poll(&mut self, source: &RawSource,
        send: &mut impl FnMut(crate::proto::Frame) -> bool, command: &str) -> bool {
        if self.stopped() { self.partial = true; return false; }
        if !self.online { return false; }
        self.discover(&source.view, None, send, command);
        if self.stopped() { self.partial = true; return false; }
        let mut budget = RAW_POLL;
        let mut remaining = false;
        let mut files = std::mem::take(&mut self.files);
        for mut entry in files.drain(..) {
            if self.stopped() { self.partial = true; self.files.push(entry); continue; }
            if !self.online { break; }
            let check = entry.file.metadata().and_then(|meta| {
                if self.stopped() { return Err(io::Error::new(io::ErrorKind::Interrupted, "capture stopped")); }
                read_file_anchor(&mut entry.file, entry.offset).map(|anchor| (meta.len(), anchor))
                    .map_err(|(_, error)| error)
            });
            if self.stopped() { self.partial = true; self.files.push(entry); continue; }
            let end = match check {
                Ok((end, anchor)) if end >= entry.offset && anchor == entry.anchor => end,
                _ => {
                    // In-place rewrite can destroy unread bytes; close old generation as partial.
                    self.partial = true;
                    self.emit("file_end", entry.number, entry.offset, "", "", false, send, command);
                    remaining = true;
                    continue;
                }
            };
            let mut buffer = [0u8; RAW_CHUNK];
            while entry.offset < end && budget > 0 && self.online && !self.stopped() {
                if self.written >= RAW_MAX_CAPTURE_BYTES { self.partial = true; break; }
                let count = RAW_CHUNK.min(budget).min((end - entry.offset) as usize)
                    .min((RAW_MAX_CAPTURE_BYTES-self.written) as usize);
                let read = entry.file.seek(SeekFrom::Start(entry.offset)).and_then(|_| entry.file.read(&mut buffer[..count]));
                // A read completing after task stop cannot be attributed to its old tail.
                // Do not emit it or advance offset, even if the next task already appended.
                if self.stopped() { self.partial = true; break; }
                let Ok(actual) = read else { self.partial = true; remaining = true; break; };
                if actual == 0 { self.partial = true; remaining = true; break; }
                let data = crate::secret::base64_encode(&buffer[..actual]);
                self.emit("data", entry.number, entry.offset, "", &data, false, send, command);
                entry.offset += actual as u64;
                self.written += actual as u64;
                budget -= actual;
                // Compare an anchor derived from bytes actually captured (not reread bytes that
                // might already have changed), preserving evidence across in-place rewrite.
                entry.anchor.extend_from_slice(&buffer[..actual]);
                if entry.anchor.len() > ANCHOR_BYTES as usize {
                    entry.anchor.drain(..entry.anchor.len() - ANCHOR_BYTES as usize);
                }
            }
            remaining |= entry.offset < end;
            if !entry.present && entry.offset == end {
                self.partial = true;
                self.emit("file_end", entry.number, entry.offset, "", "", false, send, command);
            } else { self.files.push(entry); }
        }
        remaining && self.online && self.written < RAW_MAX_CAPTURE_BYTES
    }

    pub(crate) fn finish(mut self,
        send: &mut impl FnMut(crate::proto::Frame) -> bool, command: &str) {
        // No stop-time file watermark is available without doing I/O on the task path.
        // Retire only the already observed ranges; never discover or read a later task's bytes.
        self.partial = true;
        for entry in std::mem::take(&mut self.files) {
            self.emit("file_end", entry.number, entry.offset, "", "", false, send, command);
        }
        self.emit("tail_end", 0, 0, "", "", false, send, command);
    }

}

// Per-command raw I/O worker. A stuck filesystem read cannot delay task startup,
// task settlement, log display or runner teardown. A global worker cap prevents
// pathological file I/O in abandoned runs from creating unbounded threads.
static RAW_WORKERS: std::sync::atomic::AtomicUsize = std::sync::atomic::AtomicUsize::new(0);
enum RawWork { Start(u64, RawSource, std::sync::Arc<std::sync::atomic::AtomicBool>), Stop(u64), Finish }

pub(crate) struct RawWorker {
    queue: std::sync::Mutex<Option<std::sync::mpsc::SyncSender<RawWork>>>,
    incomplete: std::sync::Arc<std::sync::atomic::AtomicBool>,
    stops: std::sync::Mutex<BTreeMap<u64, std::sync::Arc<std::sync::atomic::AtomicBool>>>,
}

impl RawWorker {
    pub(crate) fn spawn(output: std::sync::Arc<crate::session::SessionOutput>, epoch: u64, command: String) -> Option<Self> {
        use std::sync::atomic::Ordering;
        if RAW_WORKERS.fetch_update(Ordering::AcqRel, Ordering::Acquire,
                |active| (active < 8).then_some(active + 1)).is_err() { return None; }
        let (tx, rx) = std::sync::mpsc::sync_channel(64);
        let incomplete = std::sync::Arc::new(std::sync::atomic::AtomicBool::new(false));
        let failed = std::sync::Arc::clone(&incomplete);
        let started = std::thread::Builder::new().name("raw-log-capture".into()).spawn(move || {
            struct WorkerRelease;
            impl Drop for WorkerRelease {
                fn drop(&mut self) { RAW_WORKERS.fetch_sub(1, std::sync::atomic::Ordering::AcqRel); }
            }
            let _release = WorkerRelease;
            let mut send = |frame| {
                let sent = output.send_raw(epoch, frame);
                if !sent { failed.store(true, Ordering::Release); }
                sent
            };
            let mut active: Vec<(u64, RawSource, RawCapture)> = Vec::new();
            let mut normal = false;
            loop {
                match rx.recv_timeout(std::time::Duration::from_millis(250)) {
                    Ok(RawWork::Start(token, source, stop)) => {
                        if token > RAW_MAX_GENERATIONS || active.len() >= RAW_MAX_OPEN {
                            failed.store(true, Ordering::Release);
                            continue;
                        }
                        let capture = RawCapture::start(&source, token, stop, &mut send, &command);
                        active.push((token, source, capture));
                    }
                    Ok(RawWork::Stop(token)) => {
                        if let Some(index) = active.iter().position(|entry| entry.0 == token) {
                            let (_, _, capture) = active.remove(index);
                            capture.finish(&mut send, &command);
                        } else { failed.store(true, Ordering::Release); }
                    }
                    Ok(RawWork::Finish) => { normal = true; break; }
                    Err(std::sync::mpsc::RecvTimeoutError::Timeout) => {
                        for (_, source, capture) in &mut active { capture.poll(source, &mut send, &command); }
                    }
                    Err(std::sync::mpsc::RecvTimeoutError::Disconnected) => break,
                }
            }
            if !normal || !active.is_empty() { failed.store(true, Ordering::Release); }
            for (_, _, capture) in active {
                capture.finish(&mut send, &command);
            }
            send(crate::proto::Frame::RawLogV1 { id: command, tail: 0, seq: 0,
                kind: "command_end".into(), file: 0, offset: 0, name: String::new(), data: String::new(),
                complete: normal && !failed.load(Ordering::Acquire) });
        });
        if started.is_err() {
            RAW_WORKERS.fetch_sub(1, Ordering::AcqRel);
            return None;
        }
        Some(Self { queue: std::sync::Mutex::new(Some(tx)), incomplete, stops: std::sync::Mutex::new(BTreeMap::new()) })
    }

    fn post(&self, item: RawWork) {
        use std::sync::atomic::Ordering;
        let Ok(queue) = self.queue.lock() else { self.incomplete.store(true, Ordering::Release); return; };
        if queue.as_ref().is_none_or(|tx| tx.try_send(item).is_err()) {
            self.incomplete.store(true, Ordering::Release);
        }
    }

    pub(crate) fn start(&self, token: u64, source: RawSource) {
        let stop = std::sync::Arc::new(std::sync::atomic::AtomicBool::new(false));
        if let Ok(mut stops) = self.stops.lock() {
            if stops.len() >= RAW_MAX_GENERATIONS as usize {
                self.incomplete.store(true, std::sync::atomic::Ordering::Release);
                return;
            }
            stops.insert(token, std::sync::Arc::clone(&stop));
        } else {
            self.incomplete.store(true, std::sync::atomic::Ordering::Release);
            return;
        }
        self.post(RawWork::Start(token, source, stop));
    }

    pub(crate) fn stop(&self, token: u64) {
        if let Ok(mut stops) = self.stops.lock() {
            if let Some(stop) = stops.remove(&token) {
                stop.store(true, std::sync::atomic::Ordering::Release);
            }
        }
        self.post(RawWork::Stop(token));
    }

    pub(crate) fn finish(&self) {
        if let Ok(mut stops) = self.stops.lock() {
            for stop in stops.values() { stop.store(true, std::sync::atomic::Ordering::Release); }
            stops.clear();
        }
        self.post(RawWork::Finish);
        if let Ok(mut queue) = self.queue.lock() { queue.take(); }
        // No JoinHandle is retained or awaited by a task/runner.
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
    failures: &mut FailureBatch,
) -> FileResult<()> {
    let meta = match winfs::try_meta(path).map_err(|error| ("log-file-metadata", error))? {
        Some(meta) => meta,
        None => return Ok(()),
    };
    let mut file = match File::open(path) {
        Ok(file) => file,
        Err(error) if error.kind() == io::ErrorKind::NotFound => return Ok(()),
        Err(error) => return Err(("open-log-file", error)),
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
    let cursor = &files[index].1;
    let reset = meta.creation != cursor.creation || meta.length < cursor.offset ||
        match &cursor.anchor {
            Some(anchor) => &read_file_anchor(&mut file, cursor.offset)? != anchor,
            None => false,
        };
    if reset {
        files[index].1 = Cursor::new(meta.creation);
    }

    let cursor = &mut files[index].1;
    if cursor.retry_encoding_probe {
        read_existing_bom(&mut file, cursor)?;
        cursor.retry_encoding_probe = false;
    }
    file.seek(SeekFrom::Start(cursor.offset)).map_err(|error| ("seek-log-file", error))?;
    let end = meta.length;

    // 上一拍可能在输出上限处停下，但完整行已经在 Pending 里 —— 先消费掉，
    // 否则文件到 EOF 时不会再进入下面的读取循环。
    extract_lines(cursor, result, ctx, false);

    let mut buffer = [0u8; 4096];
    while cursor.offset < end && *bytes_remaining > 0 && result.len() < MAX_OUTPUT_LINES_PER_POLL {
        let want = std::cmp::min(
            std::cmp::min(buffer.len(), *bytes_remaining),
            (end - cursor.offset) as usize,
        );
        let read = match file.read(&mut buffer[..want]) {
            Ok(read) => read,
            Err(error) => { failures.record(("read-log-file", error)); break; }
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

    match read_file_anchor(&mut file, cursor.offset) {
        Ok(anchor) => cursor.anchor = Some(anchor),
        Err(error) => {
            cursor.anchor = None;
            failures.record(error);
        }
    }
    if final_pass && cursor.offset >= end && result.len() < MAX_OUTPUT_LINES_PER_POLL {
        flush_final(cursor, result, ctx);
    }
    Ok(())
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

fn read_anchor(path: &str, offset: u64) -> FileResult<Vec<u8>> {
    if offset == 0 { return Ok(Vec::new()); }
    let mut file = File::open(path).map_err(|error| ("open-log-anchor", error))?;
    read_file_anchor(&mut file, offset)
}

fn read_file_anchor(file: &mut File, offset: u64) -> FileResult<Vec<u8>> {
    if offset == 0 { return Ok(Vec::new()); }
    let length = std::cmp::min(ANCHOR_BYTES, offset) as usize;
    let mut bytes = vec![0u8; length];
    file.seek(SeekFrom::Start(offset - length as u64)).map_err(|error| ("seek-log-anchor", error))?;
    file.read_exact(&mut bytes).map_err(|error| ("read-log-anchor", error))?;
    Ok(bytes)
}

fn detect_existing_bom(path: &str, cursor: &mut Cursor) -> FileResult<()> {
    // 从文件末尾开始时行首已经越过了 BOM，后续行只需按同一种编码解码。
    cursor.header_checked = cursor.offset > 0;
    let mut file = File::open(path).map_err(|error| ("open-log-encoding", error))?;
    read_existing_bom(&mut file, cursor)
}

fn read_existing_bom(file: &mut File, cursor: &mut Cursor) -> FileResult<()> {
    let mut prefix = [0u8; 4];
    file.seek(SeekFrom::Start(0)).map_err(|error| ("read-log-encoding", error))?;
    let read = file.read(&mut prefix).map_err(|error| ("read-log-encoding", error))?;
    let (_, bom) = find_bom(&prefix[..read]);
    cursor.bom = bom;
    Ok(())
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
        assert!(tail.take_read_failures().0.is_empty());
    }

    #[test]
    fn blocked_baseline_reports_probe_failures_and_preserves_utf16_follow_tail() {
        use std::os::windows::fs::OpenOptionsExt;

        let dir = temp_dir("yomori-tail-baseline-probe-failure");
        let path = dir.join("fixture.log");
        let other_path = dir.join("readable.log");
        let mut previous = vec![0xff, 0xfe];
        for unit in "上次任务\n".encode_utf16() { previous.extend_from_slice(&unit.to_le_bytes()); }
        std::fs::write(&path, previous).unwrap();
        std::fs::write(&other_path, "旧记录\n").unwrap();
        let locked = std::fs::OpenOptions::new().read(true).share_mode(0).open(&path).unwrap();
        let mut tail = LogTail::new(TailConfig { root: dir.to_string_lossy().into_owned(), ..Default::default() });
        let initial = tail.take_initial_failures();
        assert_eq!(initial.get(&TailFailure { stage: "open-log-anchor", code: 32 }), Some(&1));
        assert_eq!(initial.get(&TailFailure { stage: "open-log-encoding", code: 32 }), Some(&1));
        assert!(tail.take_initial_failures().is_empty());
        std::fs::OpenOptions::new().append(true).open(&other_path).unwrap().write_all("另一份日志\n".as_bytes()).unwrap();
        let lines = tail.poll();
        assert_eq!(lines.iter().map(|line| line.text.as_str()).collect::<Vec<_>>(), ["另一份日志"]);
        let (failures, complete) = tail.take_read_failures();
        assert!(complete);
        assert_eq!(failures.get(&TailFailure { stage: "open-log-file", code: 32 }), Some(&1));

        drop(locked);
        let mut file = std::fs::OpenOptions::new().append(true).open(&path).unwrap();
        for unit in "本次任务\n".encode_utf16() { file.write_all(&unit.to_le_bytes()).unwrap(); }
        drop(file);
        let lines = tail.poll();
        assert_eq!(lines.iter().map(|line| line.text.as_str()).collect::<Vec<_>>(), ["本次任务"]);
        assert!(tail.take_read_failures().0.is_empty());
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn partial_scan_preserves_all_failures_and_tracked_offsets() {
        use std::os::windows::fs::OpenOptionsExt;

        let dir = temp_dir("yomori-tail-multiple-failures");
        let first = dir.join("first.log");
        let second = dir.join("second.log");
        let readable = dir.join("readable.log");
        for path in [&first, &second, &readable] { std::fs::write(path, "old\n").unwrap(); }
        let hold = |path: &std::path::Path| std::fs::OpenOptions::new().read(true).share_mode(0).open(path).unwrap();
        let append = |path: &std::path::Path, text: &str| {
            std::fs::OpenOptions::new().append(true).open(path).unwrap().write_all(text.as_bytes()).unwrap();
        };
        let mut tail = LogTail::new(TailConfig {
            root: dir.to_string_lossy().into_owned(),
            pattern: "bad|*.log;*.log".into(),
            ..Default::default()
        });
        assert_eq!(tail.take_initial_failures().get(&TailFailure { stage: "FindFirstFileW", code: 123 }), Some(&1));
        let held_first = hold(&first);
        let held_second = hold(&second);
        append(&readable, "readable\n");
        assert_eq!(tail.poll().iter().map(|line| line.text.as_str()).collect::<Vec<_>>(), ["readable"]);
        let (failures, complete) = tail.take_read_failures();
        assert!(!complete);
        assert_eq!(failures.get(&TailFailure { stage: "FindFirstFileW", code: 123 }), Some(&1));
        assert_eq!(failures.get(&TailFailure { stage: "open-log-file", code: 32 }), Some(&2));

        tail.drain();
        assert!(tail.verify_drain());
        let (failures, complete) = tail.take_read_failures();
        assert!(!complete);
        assert_eq!(failures.get(&TailFailure { stage: "FindFirstFileW", code: 123 }), Some(&2));
        assert_eq!(failures.get(&TailFailure { stage: "verify-log-anchor", code: 32 }), Some(&2));

        drop(held_first);
        append(&first, "released\n");
        assert_eq!(tail.poll().iter().map(|line| line.text.as_str()).collect::<Vec<_>>(), ["released"]);
        assert_eq!(tail.take_read_failures().0.get(&TailFailure { stage: "open-log-file", code: 32 }), Some(&1));

        drop(held_second);
        tail.patterns = vec!["*.log".into()];
        tail.drain();
        assert!(!tail.verify_drain());
        assert_eq!(tail.take_read_failures(), (BTreeMap::new(), true));
        std::fs::remove_dir_all(dir).unwrap();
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
