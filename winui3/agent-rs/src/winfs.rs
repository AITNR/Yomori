// Win32 文件枚举 + 文本解码的最小封装。
//
// 为什么不用 std::fs::read_dir：.NET 的 Directory.EnumerateFiles 走 FindFirstFileW，
// 通配符语义（含 8.3 短名回退、`*.` 匹配无扩展名）只能靠同一个 API 对齐；
// 自己写通配符匹配迟早会在某个 pattern 上和主控端抽出不同的文件集合。
//
// 为什么不用 encoding_rs：GBK 的权威实现是 Windows 代码页 936，.NET 的
// Encoding.GetEncoding(936) 内部就是 MultiByteToWideChar。直接调同一个系统函数，
// 边缘字节的映射与主控端逐字节一致，也不需要内嵌两万多码位的表。

use std::ffi::OsStr;
use std::io;
use std::os::windows::ffi::OsStrExt;

const INVALID_HANDLE_VALUE: isize = -1;
const ERROR_NO_MORE_FILES: i32 = 18;
const FILE_ATTRIBUTE_DIRECTORY: u32 = 0x10;
const GET_FILE_EX_INFO_STANDARD: u32 = 0;
const CODE_PAGE_GBK: u32 = 936;

#[repr(C)]
#[derive(Clone, Copy, Default)]
struct FileTime {
    low: u32,
    high: u32,
}

impl FileTime {
    fn value(&self) -> u64 {
        (self.high as u64) << 32 | self.low as u64
    }
}

#[repr(C)]
#[derive(Default)]
struct Win32FileAttributeData {
    attributes: u32,
    creation: FileTime,
    last_access: FileTime,
    last_write: FileTime,
    size_high: u32,
    size_low: u32,
}

/// 592 字节（x64）。字段错一个，cFileName 就整体偏移，而且不报错。
#[repr(C)]
struct FindDataW {
    attributes: u32,
    creation: FileTime,
    last_access: FileTime,
    last_write: FileTime,
    size_high: u32,
    size_low: u32,
    reserved0: u32,
    reserved1: u32,
    file_name: [u16; 260],
    alternate: [u16; 14],
}

// [u16; 260] 没有 Default（标准库只实现到 32 个元素），必须手写。
impl Default for FindDataW {
    fn default() -> Self {
        Self {
            attributes: 0,
            creation: FileTime::default(),
            last_access: FileTime::default(),
            last_write: FileTime::default(),
            size_high: 0,
            size_low: 0,
            reserved0: 0,
            reserved1: 0,
            file_name: [0; 260],
            alternate: [0; 14],
        }
    }
}

#[link(name = "kernel32")]
unsafe extern "system" {
    fn GetFileAttributesExW(name: *const u16, level: u32, info: *mut Win32FileAttributeData) -> i32;
    fn FindFirstFileW(pattern: *const u16, data: *mut FindDataW) -> isize;
    fn FindNextFileW(handle: isize, data: *mut FindDataW) -> i32;
    fn FindClose(handle: isize) -> i32;
    fn MultiByteToWideChar(
        code_page: u32,
        flags: u32,
        input: *const u8,
        input_bytes: i32,
        output: *mut u16,
        output_chars: i32,
    ) -> i32;
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Meta {
    pub length: u64,
    pub creation: u64,
    pub last_write: u64,
    pub is_dir: bool,
}

fn wide(value: &str) -> Vec<u16> {
    OsStr::new(value).encode_wide().chain(std::iter::once(0)).collect()
}

/// 文件或目录的元数据。不存在、无权访问都返回 None —— 调用方按"暂时看不到"处理。
pub fn meta(path: &str) -> Option<Meta> {
    try_meta(path).ok().flatten()
}

pub fn try_meta(path: &str) -> std::io::Result<Option<Meta>> {
    let name = wide(path);
    let mut data = Win32FileAttributeData::default();
    unsafe {
        if GetFileAttributesExW(name.as_ptr(), GET_FILE_EX_INFO_STANDARD, &mut data) == 0 {
            let error = std::io::Error::last_os_error();
            return if error.kind() == std::io::ErrorKind::NotFound { Ok(None) } else { Err(error) };
        }
    }
    Ok(Some(Meta {
        length: (data.size_high as u64) << 32 | data.size_low as u64,
        creation: data.creation.value(),
        last_write: data.last_write.value(),
        is_dir: data.attributes & FILE_ATTRIBUTE_DIRECTORY != 0,
    }))
}

fn entry_name(data: &FindDataW) -> String {
    let end = data.file_name.iter().position(|&c| c == 0).unwrap_or(data.file_name.len());
    String::from_utf16_lossy(&data.file_name[..end])
}

fn find_entries(directory: &str, pattern: &str, directories: bool,
                report_error: &mut impl FnMut(&'static str, io::Error)) -> Vec<String> {
    let mut result = Vec::new();
    let target = join(directory, pattern);
    let target_wide = wide(&target);
    let mut data = FindDataW::default();

    unsafe {
        let handle = FindFirstFileW(target_wide.as_ptr(), &mut data);
        if handle == INVALID_HANDLE_VALUE || handle == 0 {
            let error = io::Error::last_os_error();
            if error.kind() != io::ErrorKind::NotFound { report_error("FindFirstFileW", error); }
            return result;
        }

        loop {
            let name = entry_name(&data);
            let is_directory = data.attributes & FILE_ATTRIBUTE_DIRECTORY != 0;
            if is_directory == directories && !name.is_empty() && name != "." && name != ".." {
                result.push(join(directory, &name));
            }
            data = FindDataW::default();
            if FindNextFileW(handle, &mut data) == 0 {
                let error = io::Error::last_os_error();
                if error.raw_os_error() != Some(ERROR_NO_MORE_FILES) { report_error("FindNextFileW", error); }
                break;
            }
        }
        if FindClose(handle) == 0 { report_error("FindClose", io::Error::last_os_error()); }
    }

    result
}

fn join(directory: &str, name: &str) -> String {
    if directory.ends_with('\\') || directory.ends_with('/') {
        format!("{directory}{name}")
    } else {
        format!("{directory}\\{name}")
    }
}

/// 单个目录（可选递归）里匹配 pattern 的文件，按深度上限过滤。
///
/// depth_limit 只对递归生效：根目录下的文件按 0 层算，`root\run_id\run.log` 是 1 层。
/// 顺序不保证与 .NET 一致（NTFS 枚举顺序随索引变化），调用方必须自己排序。
pub fn enumerate_files(root: &str, pattern: &str, recursive: bool, depth_limit: u32, limit: usize) -> Vec<String> {
    enumerate_files_with_errors(root, pattern, recursive, depth_limit, limit, |_, _| {})
}

pub(crate) fn enumerate_files_with_errors(root: &str, pattern: &str, recursive: bool, depth_limit: u32, limit: usize,
                                         mut report_error: impl FnMut(&'static str, io::Error)) -> Vec<String> {
    let mut result = Vec::new();
    let mut seen = std::collections::HashSet::new();
    let mut overflow = false;

    let mut queue = std::collections::VecDeque::new();
    queue.push_back((root.to_string(), 0u32));

    while let Some((directory, depth)) = queue.pop_front() {
        for file in find_entries(&directory, pattern, false, &mut report_error) {
            if result.len() >= limit {
                overflow = true;
                break;
            }
            if seen.insert(file.to_ascii_lowercase()) {
                result.push(file);
            }
        }
        if overflow {
            break;
        }

        if recursive && depth < depth_limit {
            for child in find_entries(&directory, "*", true, &mut report_error) {
                queue.push_back((child, depth + 1));
            }
        }
    }

    result
}

/// 命中的文件数是否已到达上限（调用方据此写"只跟了前 N 个"的诊断）。
pub fn is_at_limit(root: &str, pattern: &str, recursive: bool, depth_limit: u32, limit: usize) -> bool {
    enumerate_files(root, pattern, recursive, depth_limit, limit).len() >= limit
}

/// 相对根目录的层数：root 下为 0，`run_id\run.log` 为 1。
pub fn depth_of(root: &str, file: &str) -> u32 {
    let parent = std::path::Path::new(file)
        .parent()
        .map(|p| p.to_string_lossy().to_string())
        .unwrap_or_default();
    let root = root.trim_end_matches(['\\', '/']).to_ascii_lowercase();
    let parent_lower = parent.trim_end_matches(['\\', '/']).to_ascii_lowercase();
    if parent_lower.len() <= root.len() {
        return 0;
    }
    let rest = &parent_lower[root.len()..];
    rest.matches('\\').count() as u32
}

/// GBK / GB2312（代码页 936）。与 .NET 的 Encoding.GetEncoding(936) 同源。
pub fn gbk_decode(bytes: &[u8]) -> String {
    if bytes.is_empty() {
        return String::new();
    }

    unsafe {
        let need = MultiByteToWideChar(
            CODE_PAGE_GBK,
            0,
            bytes.as_ptr(),
            bytes.len() as i32,
            std::ptr::null_mut(),
            0,
        );
        if need <= 0 {
            return String::new();
        }

        let mut buffer = vec![0u16; need as usize];
        let written = MultiByteToWideChar(
            CODE_PAGE_GBK,
            0,
            bytes.as_ptr(),
            bytes.len() as i32,
            buffer.as_mut_ptr(),
            need,
        );
        if written <= 0 {
            return String::new();
        }

        buffer.truncate(written as usize);
        String::from_utf16_lossy(&buffer)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn find_data_layout_matches_win32() {
        // x64 上 sizeof(WIN32_FIND_DATAW) = 592。这个数错了 cFileName 会整体偏移。
        assert_eq!(std::mem::size_of::<FindDataW>(), 592);
        assert_eq!(std::mem::size_of::<Win32FileAttributeData>(), 36);
    }

    #[test]
    fn meta_reads_self_directory() {
        let dir = std::env::temp_dir();
        let info = meta(&dir.to_string_lossy()).expect("临时目录读不到");
        assert!(info.is_dir);
        assert!(meta(r"Z:\绝对不存在的目录\yomori").is_none());
    }

    #[test]
    fn gbk_decodes_chinese() {
        // "错误" 的 GBK 编码
        let bytes = [0xB4u8, 0xED, 0xCE, 0xF3];
        assert_eq!(gbk_decode(&bytes), "错误");
        assert_eq!(gbk_decode(&[]), "");
    }

    #[test]
    fn enumerate_matches_wildcard() {
        let root = std::env::temp_dir().join("yomori-winfs-test");
        let _ = std::fs::remove_dir_all(&root);
        std::fs::create_dir_all(&root).unwrap();
        std::fs::write(root.join("a.log"), b"x").unwrap();
        std::fs::write(root.join("b.txt"), b"x").unwrap();
        std::fs::create_dir_all(root.join("sub")).unwrap();
        std::fs::write(root.join("sub").join("c.log"), b"x").unwrap();

        let text = root.to_string_lossy().to_string();
        let flat = enumerate_files(&text, "*.log", false, 3, 100);
        assert_eq!(flat.len(), 1, "不递归时只该有根目录那一份：{flat:?}");

        let deep = enumerate_files(&text, "*.log", true, 3, 100);
        assert_eq!(deep.len(), 2, "递归时子目录也要收：{deep:?}");
        assert_eq!(depth_of(&text, &deep.iter().find(|p| p.contains("sub")).unwrap().clone()), 1);

        let _ = std::fs::remove_dir_all(&root);
    }
}
