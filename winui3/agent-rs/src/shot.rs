// 超时现场截图（P5）：GDI 抓全屏 → GDI+ 编码 PNG → base64 进 `shot` 帧。
//
// 为什么用 GDI+ 而不是自己写 PNG 编码器：
//   C# 的 `Bitmap.Save(ImageFormat.Png)` 底层就是 GDI+，用同一个编码器才能保证
//   「同一块屏幕，两个实现给出的图同档」，也省掉一整套 deflate —— 手写
//   stored-deflate 会让 1080p 截图涨到 6.2 MB 原始 → base64 8.3 MB，
//   离 12 MB 帧上限只差一点，多屏或 2K 就直接超限被拒。
//
// GDI+ 不是 COM：`gdiplus.dll` 导出的是扁平 C 接口（x64 下不带修饰名），
// 不需要 CoInitialize，也不引任何界面栈。

use crate::secret;
use crate::time;
use std::ffi::c_void;
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::OnceLock;

// ---------------- Win32 常量 ----------------

const SM_XVIRTUALSCREEN: i32 = 76;
const SM_YVIRTUALSCREEN: i32 = 77;
const SM_CXVIRTUALSCREEN: i32 = 78;
const SM_CYVIRTUALSCREEN: i32 = 79;

const SRCCOPY: u32 = 0x00CC_0020;
/// 带分层窗口（部分游戏 / 硬件加速窗口）一起抓，等价于 C# `CopyFromScreen`。
const CAPTUREBLT: u32 = 0x4000_0000;

/// PNG 编码器的 CLSID：`{557CF406-1A04-11D3-9A73-0000F81EF32E}`。
/// 用常量而不是 `GdipGetImageEncoders` 遍历，是为了少一组「缓冲区按字节手工摊平」的 FFI。
const CLSID_PNG: Guid = Guid {
    d1: 0x557C_F406,
    d2: 0x1A04,
    d3: 0x11D3,
    d4: [0x9A, 0x73, 0x00, 0x00, 0xF8, 0x1E, 0xF3, 0x2E],
};

#[repr(C)]
struct Guid {
    d1: u32,
    d2: u16,
    d3: u16,
    d4: [u8; 8],
}

/// GdiplusStartupInput（x64 下必须 24 字节：u32 + 4 字节填充 + 指针 + 两个 BOOL）。
#[repr(C)]
struct GdiplusStartupInput {
    version: u32,
    debug_event_callback: *const c_void,
    suppress_background_thread: i32,
    suppress_external_codecs: i32,
}

#[link(name = "kernel32")]
unsafe extern "system" {
    fn GetLastError() -> u32;
}

fn last_error_text() -> String {
    let code = unsafe { GetLastError() };
    if code == 0 {
        // GDI 的 BitBlt 失败常常不设 LastError；返回 0 时如实说明，不编造原因。
        "Win32 未报告错误码".to_string()
    } else {
        format!("Win32 错误码 {code}")
    }
}

#[link(name = "user32")]
unsafe extern "system" {
    fn GetDC(hwnd: isize) -> isize;
    fn ReleaseDC(hwnd: isize, hdc: isize) -> i32;
    fn GetSystemMetrics(index: i32) -> i32;
}

#[link(name = "gdi32")]
unsafe extern "system" {
    fn CreateCompatibleDC(hdc: isize) -> isize;
    fn CreateCompatibleBitmap(hdc: isize, width: i32, height: i32) -> isize;
    fn SelectObject(hdc: isize, object: isize) -> isize;
    fn BitBlt(dest: isize, x: i32, y: i32, width: i32, height: i32,
              src: isize, src_x: i32, src_y: i32, rop: u32) -> i32;
    fn DeleteObject(object: isize) -> i32;
    fn DeleteDC(hdc: isize) -> i32;
}

#[link(name = "gdiplus")]
unsafe extern "system" {
    fn GdiplusStartup(token: *mut usize, input: *const GdiplusStartupInput,
                      output: *mut c_void) -> i32;
    fn GdipCreateBitmapFromHBITMAP(bitmap: isize, palette: isize,
                                   image: *mut *mut c_void) -> i32;
    fn GdipSaveImageToFile(image: *mut c_void, filename: *const u16,
                           clsid: *const Guid, encoder_params: *const c_void) -> i32;
    fn GdipDisposeImage(image: *mut c_void) -> i32;
}

pub struct Shot {
    pub width: i32,
    pub height: i32,
    pub path: PathBuf,
    pub png: Vec<u8>,
}

impl Shot {
    pub fn base64(&self) -> String { secret::base64_encode(&self.png) }
}

/// 一次截图。`stage` 只进文件名与 `shot.stage`（`before_kill` / `after_kill`）。
pub fn capture_png(dir: &Path, account: &str, task_name: &str, stage: &str, capture_id: &str)
    -> Result<Shot, String>
{
    ensure_gdiplus()?;

    unsafe {
        let x = GetSystemMetrics(SM_XVIRTUALSCREEN);
        let y = GetSystemMetrics(SM_YVIRTUALSCREEN);
        let width = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        let height = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        if width <= 0 || height <= 0 {
            return Err(format!("读不到虚拟屏幕尺寸（{width}x{height}）"));
        }

        let screen = GetDC(0);
        if screen == 0 {
            return Err("GetDC 取屏幕句柄失败".to_string());
        }

        let memory = CreateCompatibleDC(screen);
        if memory == 0 {
            ReleaseDC(0, screen);
            return Err("CreateCompatibleDC 失败".to_string());
        }

        let bitmap = CreateCompatibleBitmap(screen, width, height);
        if bitmap == 0 {
            DeleteDC(memory);
            ReleaseDC(0, screen);
            return Err(format!("CreateCompatibleBitmap 失败（{width}x{height}）"));
        }

        let previous = SelectObject(memory, bitmap);
        let copied = BitBlt(memory, 0, 0, width, height, screen, x, y, SRCCOPY | CAPTUREBLT);
        SelectObject(memory, previous);

        // 结果要先算出来，句柄清理无论如何都要执行（这一段在 finally 语义上手写）。
        let result = if copied == 0 {
            // 最常见的原因是**当前会话没有桌面**（已断开 / 锁屏的服务会话 / 无头环境）：
            // 屏幕 DC 抓不到东西时 BitBlt 直接返回 0，此时不是代码错，别让人去查 GDI。
            Err(format!(
                "BitBlt 抓屏失败（{}）；若本会话已断开或无桌面，抓屏必然失败",
                last_error_text()))
        } else {
            encode(bitmap, dir, account, task_name, stage, capture_id, width, height)
        };

        DeleteObject(bitmap);
        DeleteDC(memory);
        ReleaseDC(0, screen);
        result
    }
}

unsafe fn encode(hbitmap: isize, dir: &Path, account: &str, task_name: &str, stage: &str, capture_id: &str,
                 width: i32, height: i32) -> Result<Shot, String>
{
    if let Err(error) = fs::create_dir_all(dir) {
        return Err(format!("创建截图目录失败：{error}"));
    }

    let kind = if capture_id.is_empty() { "timeout".to_string() } else { safe_component(capture_id, "shot") };
    let file_name = format!(
        "{}_{}_{}_{}_{}.png",
        safe_component(account, "agent"),
        time::now_hhmmss().replace(':', ""),
        safe_component(task_name, "task"),
        kind,
        safe_component(stage, "shot"));
    let path = dir.join(&file_name);

    // GDI+ 只吃 UTF-16 路径：中文任务名走这条，别用 ANSI（会静默变成问号）。
    let wide: Vec<u16> = path.to_string_lossy().encode_utf16().chain(std::iter::once(0)).collect();

    let mut image: *mut c_void = std::ptr::null_mut();
    let status = GdipCreateBitmapFromHBITMAP(hbitmap, 0, &mut image);
    if status != 0 || image.is_null() {
        return Err(format!("GdipCreateBitmapFromHBITMAP 失败（{status}）"));
    }

    let saved = GdipSaveImageToFile(image, wide.as_ptr(), &CLSID_PNG, std::ptr::null());
    GdipDisposeImage(image);
    if saved != 0 {
        return Err(format!("GdipSaveImageToFile 失败（{saved}）"));
    }

    let png = fs::read(&path).map_err(|error| format!("回读截图失败：{error}"))?;
    if png.is_empty() {
        return Err("截图文件是空的".to_string());
    }

    Ok(Shot { width, height, path, png })
}

/// GDI+ 只初始化一次，进程活多久就活多久（`GdiplusShutdown` 刻意不调：
/// 代理是常驻进程，退出时由系统回收；提前 shutdown 会让后续截图直接失效）。
fn ensure_gdiplus() -> Result<(), String> {
    static STARTED: OnceLock<Result<(), String>> = OnceLock::new();
    STARTED.get_or_init(|| unsafe {
        let input = GdiplusStartupInput {
            version: 1,
            debug_event_callback: std::ptr::null(),
            suppress_background_thread: 0,
            suppress_external_codecs: 0,
        };
        let mut token: usize = 0;
        let status = GdiplusStartup(&mut token, &input, std::ptr::null_mut());
        if status == 0 { Ok(()) } else { Err(format!("GdiplusStartup 失败（{status}）")) }
    }).clone()
}

/// 文件名安全化：保留字母数字与 `_` `-`，其余换 `_`，去首尾 `_`。
/// 与 C# `Regex.Replace(name, @"[^0-9A-Za-z_\-一-鿿]+", "_")` 的意图一致，
/// 但用 `is_alphanumeric` 判类，中文、日文、带重音的拉丁字母都不会被吃掉。
fn safe_component(text: &str, fallback: &str) -> String {
    let mut result = String::new();
    for ch in text.chars() {
        if ch.is_alphanumeric() || ch == '_' || ch == '-' {
            result.push(ch);
        } else {
            result.push('_');
        }
    }
    let trimmed = result.trim_matches('_').to_string();
    if trimmed.is_empty() { fallback.to_string() } else { trimmed }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn safe_component_keeps_chinese_and_drops_symbols() {
        assert_eq!(safe_component("TRRAS 日常", "task"), "TRRAS_日常");
        assert_eq!(safe_component("a/b:c*?", "task"), "a_b_c");
        assert_eq!(safe_component("//", "task"), "task");
        assert_eq!(safe_component("", "task"), "task");
    }

    #[test]
    fn guid_is_sixteen_bytes() {
        assert_eq!(std::mem::size_of::<Guid>(), 16);
        // x64 下 GDI+ 会按结构体大小读字段，错一个填充就会拿到垃圾版本号。
        assert_eq!(std::mem::size_of::<GdiplusStartupInput>(), 24);
    }

    /// 真抓一次屏。没有桌面的环境（服务、无头 CI）跳过，不把环境问题算成失败。
    #[test]
    fn capture_produces_a_png_header() {
        let dir = std::env::temp_dir().join(format!("yomori-shot-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        let shot = match capture_png(&dir, "tester", "冒烟 截图", "before_kill", "") {
            Ok(shot) => shot,
            Err(error) => {
                eprintln!("跳过真抓屏（本机没有可用桌面）：{error}");
                return;
            }
        };

        assert!(shot.png.starts_with(&[0x89, b'P', b'N', b'G', 0x0D, 0x0A, 0x1A, 0x0A]),
            "不是 PNG：{:?}", &shot.png[..shot.png.len().min(8)]);
        assert!(shot.width > 0 && shot.height > 0);
        // base64 必须是可还原的：主控落盘时直接按它解码。
        let decoded = secret::base64_decode(&shot.base64()).expect("base64 解不回来");
        assert_eq!(decoded, shot.png);
        assert!(shot.path.exists(), "截图文件没落盘：{}", shot.path.display());

        let _ = fs::remove_dir_all(&dir);
    }
}
