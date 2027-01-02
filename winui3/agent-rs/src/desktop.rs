// 目标会话内的桌面抓屏与无状态键鼠执行（供 MCP `mcp_call` 使用，零外部依赖）。
// 首次调用开启 Per-Monitor V2 DPI 感知（1:1 物理像素），抓屏直接在内存 IStream 编码 PNG。

use crate::log::AgentLog;
use crate::proto::Frame;
use crate::secret;
use std::ffi::c_void;
use std::sync::atomic::{AtomicBool, AtomicI64, Ordering};
use std::sync::{Arc, Once, OnceLock};
use std::thread;
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

const SRCCOPY: u32 = 0x00CC_0020;
const CAPTUREBLT: u32 = 0x4000_0000;
const HALFTONE: i32 = 4;
const STREAM_SEEK_END: u32 = 2;

const INPUT_MOUSE: u32 = 0;
const INPUT_KEYBOARD: u32 = 1;
const MOUSE_MOVE: u32 = 0x0001;
const MOUSE_LEFT_DOWN: u32 = 0x0002;
const MOUSE_LEFT_UP: u32 = 0x0004;
const MOUSE_RIGHT_DOWN: u32 = 0x0008;
const MOUSE_RIGHT_UP: u32 = 0x0010;
const MOUSE_MIDDLE_DOWN: u32 = 0x0020;
const MOUSE_MIDDLE_UP: u32 = 0x0040;
const MOUSE_XDOWN: u32 = 0x0080;
const MOUSE_XUP: u32 = 0x0100;
const XBUTTON1: u32 = 0x0001;
const XBUTTON2: u32 = 0x0002;
const MOUSE_WHEEL: u32 = 0x0800;
const MOUSE_ABS_DESK: u32 = 0x4000 | 0x8000;
const RELATIVE_MAX_DELTA: i32 = 20_000;
const RELATIVE_MAX_STEPS: usize = 100;
const RELATIVE_AUTO_CHUNK: i32 = 100;
const RELATIVE_MAX_STEP_DELAY_MS: i32 = 200;
const RELATIVE_MAX_TOTAL_DELAY_MS: u64 = 6_000;
const REL_STREAM_MAX_DELTA: i32 = 10_000;
const REL_STREAM_MAX_WHEEL: i32 = 2_880;
pub(crate) const REL_BTN_LEFT: u8 = 1 << 0;
pub(crate) const REL_BTN_RIGHT: u8 = 1 << 1;
pub(crate) const REL_BTN_MIDDLE: u8 = 1 << 2;
pub(crate) const REL_BTN_X1: u8 = 1 << 3;
pub(crate) const REL_BTN_X2: u8 = 1 << 4;
pub(crate) const REL_BTN_ALL: u8 = REL_BTN_LEFT | REL_BTN_RIGHT | REL_BTN_MIDDLE | REL_BTN_X1 | REL_BTN_X2;

const KEY_EXT: u32 = 0x0001;
const KEY_UP: u32 = 0x0002;
const KEY_UNICODE: u32 = 0x0004;
const KEY_SCAN: u32 = 0x0008;

#[repr(C)]
struct Guid { d1: u32, d2: u16, d3: u16, d4: [u8; 8] }
const CLSID_PNG: Guid = Guid { d1: 0x557C_F406, d2: 0x1A04, d3: 0x11D3, d4: [0x9A, 0x73, 0x00, 0x00, 0xF8, 0x1E, 0xF3, 0x2E] };

#[repr(C)]
struct GdiplusStartupInput { version: u32, cb: *const c_void, no_thread: i32, no_codecs: i32 }
#[repr(C)]
struct IStream { vtbl: *const IStreamVtbl }
#[repr(C)]
struct IStreamVtbl {
    qi: usize, add_ref: usize, release: unsafe extern "system" fn(*mut IStream) -> u32,
    read: usize,
    write: unsafe extern "system" fn(*mut IStream, *const u8, u32, *mut u32) -> i32,
    seek: unsafe extern "system" fn(*mut IStream, i64, u32, *mut u64) -> i32,
}

#[repr(C)] #[derive(Copy, Clone)]
struct MouseInput { dx: i32, dy: i32, mouse_data: u32, dw_flags: u32, time: u32, dw_extra_info: usize }
#[repr(C)] #[derive(Copy, Clone)]
struct KeybdInput { w_vk: u16, w_scan: u16, dw_flags: u32, time: u32, dw_extra_info: usize }
#[repr(C)] #[derive(Copy, Clone)]
union InputUnion { mi: MouseInput, ki: KeybdInput }
#[repr(C)] #[derive(Copy, Clone)]
struct NativeInput { input_type: u32, u: InputUnion }

#[link(name = "kernel32")]
unsafe extern "system" {
    fn GetLastError() -> u32;
    fn SetLastError(code: u32);
    fn GlobalLock(hmem: isize) -> *const u8;
    fn GlobalUnlock(hmem: isize) -> i32;
    fn GlobalSize(hmem: isize) -> usize;
}
#[link(name = "user32")]
unsafe extern "system" {
    fn SetProcessDpiAwarenessContext(value: isize) -> i32;
    fn SetProcessDPIAware() -> i32;
    fn GetThreadDpiAwarenessContext() -> isize;
    fn AreDpiAwarenessContextsEqual(first: isize, second: isize) -> i32;
    fn GetSystemMetrics(index: i32) -> i32;
    fn GetDC(hwnd: isize) -> isize;
    fn ReleaseDC(hwnd: isize, hdc: isize) -> i32;
    fn SendInput(c_inputs: u32, inputs: *const NativeInput, cb_size: i32) -> u32;
}
#[link(name = "gdi32")]
unsafe extern "system" {
    fn CreateCompatibleDC(hdc: isize) -> isize;
    fn CreateCompatibleBitmap(hdc: isize, width: i32, height: i32) -> isize;
    fn SelectObject(hdc: isize, object: isize) -> isize;
    fn BitBlt(dest: isize, x: i32, y: i32, w: i32, h: i32, src: isize, sx: i32, sy: i32, rop: u32) -> i32;
    fn SetStretchBltMode(hdc: isize, mode: i32) -> i32;
    fn SetBrushOrgEx(hdc: isize, x: i32, y: i32, prev: *mut c_void) -> i32;
    fn StretchBlt(dest: isize, x: i32, y: i32, w: i32, h: i32, src: isize, sx: i32, sy: i32, sw: i32, sh: i32, rop: u32) -> i32;
    fn DeleteObject(object: isize) -> i32;
    fn DeleteDC(hdc: isize) -> i32;
}
#[link(name = "ole32")]
unsafe extern "system" {
    fn CreateStreamOnHGlobal(hglobal: isize, delete_on_release: i32, stream: *mut *mut IStream) -> i32;
    fn GetHGlobalFromStream(stream: *mut IStream, hglobal: *mut isize) -> i32;
}
#[link(name = "gdiplus")]
unsafe extern "system" {
    fn GdiplusStartup(token: *mut usize, input: *const GdiplusStartupInput, output: *mut c_void) -> i32;
    fn GdipCreateBitmapFromHBITMAP(bitmap: isize, palette: isize, image: *mut *mut c_void) -> i32;
    fn GdipCreateBitmapFromScan0(width: i32, height: i32, stride: i32, format: i32, pixels: *mut u8, image: *mut *mut c_void) -> i32;
    fn GdipSaveImageToStream(image: *mut c_void, stream: *mut IStream, clsid: *const Guid, params: *const c_void) -> i32;
    fn GdipDisposeImage(image: *mut c_void) -> i32;
}

static DPI_INIT: Once = Once::new();
static FRAME_SEQ: AtomicI64 = AtomicI64::new(0);

struct DesktopCallLog<'a> {
    log: &'a AgentLog,
    id: &'a str,
    started: Instant,
}

impl DesktopCallLog<'_> {
    fn failure(&self, stage: &'static str, count: i32, code: i64) {
        self.log.trace(stage, self.id, count, code, self.started.elapsed().as_millis() as u64);
    }

    fn capture_failure(&self, stage: &'static str, api: &'static str, code: impl Into<i64>) -> String {
        let code = code.into();
        self.failure(stage, 0, code);
        format!("{api} 失败（错误码 {code}）")
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct CallParams {
    pub id: String, pub op: String, pub x: i32, pub y: i32, pub end_x: i32, pub end_y: i32,
    pub width: i32, pub height: i32, pub max_width: i32, pub delta: i32,
    pub scancode: i32, pub extended: bool, pub hold_ms: i32,
    pub button: String, pub key: String, pub text: String, pub exclude_cursor: bool,
}

pub fn execute(call: CallParams, abort: &AtomicBool, log: &Arc<AgentLog>) -> Frame {
    let op = call.op.trim().to_ascii_lowercase();
    let diagnostics = DesktopCallLog { log, id: &call.id, started: Instant::now() };
    ensure_dpi_aware(&diagnostics);
    let desktop_reply = match op.as_str() {
        "observe" => Some(capture_screen(&call, &diagnostics)),
        "move" => Some(mouse_move(&call, &diagnostics)),
        "move_relative" => Some(mouse_move_relative(&call, abort, &diagnostics)),
        "click" => Some(mouse_click(&call, 1, abort, &diagnostics)),
        "double_click" => Some(mouse_click(&call, 2, abort, &diagnostics)),
        "drag" => Some(mouse_drag(&call, abort, &diagnostics)),
        "wheel" => Some(mouse_wheel(&call, &diagnostics)),
        "key" | "key_press" => Some(key_press(&call, abort, &diagnostics)),
        "type" => Some(type_text(&call, abort, &diagnostics)),
        "abort" | "release_all" => {
            let reply = release_all(&call.id, log);
            crate::gpu_direct_capture::notify_input_activity();
            return reply;
        }
        _ => None,
    };
    if let Some(reply) = desktop_reply {
        if op != "observe" { crate::gpu_direct_capture::notify_input_activity(); }
        if matches!(reply, Frame::McpReply { ok: false, .. }) && !abort.load(Ordering::Relaxed) {
            diagnostics.failure(if op == "observe" { "agent_desktop_observe_failed" } else { "agent_desktop_input_failed" }, 0, 0);
        }
        return reply;
    }

    match op.as_str() {
        "gpu_direct_start" | "gpu_direct_acquire" => {
            let fps = if call.hold_ms > 0 { call.hold_ms as u32 } else { 60 };
            match crate::gpu_direct_capture::start_publisher(call.text, fps, Arc::clone(log), &call.id, op == "gpu_direct_start") {
                Ok(msg) => Frame::McpReply {
                    id: call.id, ok: true, error: String::new(), width: call.width, height: call.height,
                    source_width: 0, source_height: 0, frame_seq: 0, captured_at_ms: now_ms(), data: msg,
                    window_binding: None,
                    frame_timing_us: None,
                },
                Err(err) => {
                    diagnostics.failure("agent_gpu_start_failed", 0, 0);
                    fail_reply(&call.id, err)
                }
            }
        }
        "gpu_direct_rebind" => match crate::gpu_direct_capture::rebind_shared_texture(call.text, &call.key, log, &call.id) {
            Ok(msg) => Frame::McpReply {
                id: call.id, ok: true, error: String::new(), width: call.width, height: call.height,
                source_width: 0, source_height: 0, frame_seq: 0, captured_at_ms: now_ms(), data: msg,
                window_binding: None,
                frame_timing_us: None,
            },
            Err(err) => {
                diagnostics.failure("agent_gpu_rebind_failed", 0, 0);
                fail_reply(&call.id, err)
            }
        },
        "gpu_direct_reset_wgc" => match crate::gpu_direct_capture::reset_wgc(&call.key, log, &call.id) {
            Ok(msg) => Frame::McpReply {
                id: call.id, ok: true, error: String::new(), width: call.width, height: call.height,
                source_width: 0, source_height: 0, frame_seq: 0, captured_at_ms: now_ms(), data: msg,
                window_binding: None,
                frame_timing_us: None,
            },
            Err(err) => {
                diagnostics.failure("agent_gpu_reset_failed", 0, 0);
                fail_reply(&call.id, err)
            }
        },
        "gpu_direct_stop" => match crate::gpu_direct_capture::stop_matching_publisher(&call.text, log, Some(&call.id)) {
            Ok(evidence) => Frame::McpReply {
                id: call.id, ok: true, error: String::new(), width: 0, height: 0,
                source_width: 0, source_height: 0, frame_seq: 0, captured_at_ms: now_ms(),
                data: evidence.wire_value().to_string(), window_binding: None, frame_timing_us: None,
            },
            Err(error) => fail_reply(&call.id, error),
        },
        "gpu_direct_status" => {
            let data = crate::gpu_direct_capture::publisher_status_json(diagnostics.log, &call.id);
            Frame::McpReply {
                id: call.id, ok: true, error: String::new(), width: 0, height: 0,
                source_width: 0, source_height: 0, frame_seq: 0, captured_at_ms: now_ms(),
                data, window_binding: None, frame_timing_us: None,
            }
        }
        _ => {
            diagnostics.failure("agent_desktop_unknown_operation", 0, 0);
            fail_reply(&call.id, format!("未知桌面操作：{}", call.op))
        }
    }
}

pub fn release_all(id: &str, log: &AgentLog) -> Frame {
    let diagnostics = DesktopCallLog { log, id, started: Instant::now() };
    ensure_dpi_aware(&diagnostics);
    let result = release_inputs(|inputs| send_inputs(inputs, &diagnostics, "agent_desktop_send_release"));
    match result {
        Ok(()) => ok_reply(id, 0, 0),
        Err(error) => fail_reply(id, error),
    }
}

fn release_inputs(mut send: impl FnMut(&[NativeInput]) -> Result<(), String>) -> Result<(), String> {
    let mut failure = send(&[
        mouse_in(0, 0, 0, MOUSE_LEFT_UP),
        mouse_in(0, 0, 0, MOUSE_RIGHT_UP),
        mouse_in(0, 0, 0, MOUSE_MIDDLE_UP),
    ]).err();
    for (sc, ext) in [(0x1Du16, false), (0x1D, true), (0x2A, false), (0x36, false), (0x38, false), (0x38, true), (0x5B, true)] {
        if let Err(error) = send(&[key_in(sc, ext, true)]) {
            failure.get_or_insert(error);
        }
    }
    failure.map_or(Ok(()), Err)
}

pub fn parse_key_chord(key: &str, raw_scancode: i32, raw_extended: bool) -> Result<Vec<(u16, bool)>, String> {
    let text = key.trim();
    if !text.is_empty() {
        let parts: Vec<&str> = if text == "+" {
            vec!["+"]
        } else {
            text.split('+').map(str::trim).filter(|s| !s.is_empty()).collect()
        };
        if parts.is_empty() || parts.len() > 4 {
            return Err(format!("按键组合须为 1–4 个键：{text}"));
        }
        return parts.into_iter().map(|p| lookup_key(p).ok_or_else(|| format!("未知键名：{p}"))).collect();
    }
    if (1..=0xFF).contains(&raw_scancode) {
        return Ok(vec![(raw_scancode as u16, raw_extended)]);
    }
    Err("缺少 key（如 Esc/Enter/F8/Ctrl+C）或有效 scancode".to_string())
}

fn lookup_key(raw: &str) -> Option<(u16, bool)> {
    Some(match raw.trim().to_ascii_lowercase().as_str() {
        "esc" | "escape" => (0x01, false), "enter" | "return" => (0x1C, false),
        "space" | "spacebar" => (0x39, false), "tab" => (0x0F, false),
        "backspace" | "back" => (0x0E, false), "capslock" | "caps" => (0x3A, false),
        "shift" | "lshift" => (0x2A, false), "rshift" => (0x36, false),
        "ctrl" | "control" | "lctrl" => (0x1D, false), "rctrl" => (0x1D, true),
        "alt" | "lalt" | "menu" | "option" => (0x38, false), "ralt" => (0x38, true),
        "win" | "lwin" | "meta" | "cmd" | "super" => (0x5B, true), "rwin" => (0x5C, true),
        "up" | "arrowup" => (0x48, true), "down" | "arrowdown" => (0x50, true),
        "left" | "arrowleft" => (0x4B, true), "right" | "arrowright" => (0x4D, true),
        "insert" | "ins" => (0x52, true), "delete" | "del" => (0x53, true),
        "home" => (0x47, true), "end" => (0x4F, true),
        "pageup" | "pgup" => (0x49, true), "pagedown" | "pgdn" => (0x51, true),
        "printscreen" | "prtsc" | "snapshot" => (0x37, true), "scrolllock" => (0x46, false),
        "f1" => (0x3B, false), "f2" => (0x3C, false), "f3" => (0x3D, false), "f4" => (0x3E, false),
        "f5" => (0x3F, false), "f6" => (0x40, false), "f7" => (0x41, false), "f8" => (0x42, false),
        "f9" => (0x43, false), "f10" => (0x44, false), "f11" => (0x57, false), "f12" => (0x58, false),
        "1" => (0x02, false), "2" => (0x03, false), "3" => (0x04, false), "4" => (0x05, false), "5" => (0x06, false),
        "6" => (0x07, false), "7" => (0x08, false), "8" => (0x09, false), "9" => (0x0A, false), "0" => (0x0B, false),
        "q" => (0x10, false), "w" => (0x11, false), "e" => (0x12, false), "r" => (0x13, false), "t" => (0x14, false),
        "y" => (0x15, false), "u" => (0x16, false), "i" => (0x17, false), "o" => (0x18, false), "p" => (0x19, false),
        "a" => (0x1E, false), "s" => (0x1F, false), "d" => (0x20, false), "f" => (0x21, false), "g" => (0x22, false),
        "h" => (0x23, false), "j" => (0x24, false), "k" => (0x25, false), "l" => (0x26, false),
        "z" => (0x2C, false), "x" => (0x2D, false), "c" => (0x2E, false), "v" => (0x2F, false), "b" => (0x30, false),
        "n" => (0x31, false), "m" => (0x32, false),
        "-" | "minus" => (0x0C, false), "=" | "+" | "plus" | "equal" => (0x0D, false),
        "[" | "lbracket" => (0x1A, false), "]" | "rbracket" => (0x1B, false),
        "\\" | "backslash" => (0x2B, false), ";" | "semicolon" => (0x27, false),
        "'" | "quote" => (0x28, false), "`" | "grave" | "tilde" => (0x29, false),
        "," | "comma" => (0x33, false), "." | "period" => (0x34, false), "/" | "slash" => (0x35, false),
        _ => return None,
    })
}

fn capture_screen(call: &CallParams, diagnostics: &DesktopCallLog<'_>) -> Frame {
    if let Err(code) = ensure_gdiplus() {
        return fail_reply(&call.id, diagnostics.capture_failure("agent_desktop_gdiplus_start", "GdiplusStartup", code));
    }
    let (sx, sy, sw, sh) = match get_bounds() { Ok(b) => b, Err(e) => return fail_reply(&call.id, e) };
    let (cx, cy, w, h) = if call.width > 0 || call.height > 0 {
        if call.x < 0 || call.y < 0 || call.width <= 0 || call.height <= 0 || call.x > sw - call.width || call.y > sh - call.height {
            return fail_reply(&call.id, format!("裁剪区域超出桌面 {sw}x{sh}"));
        }
        (call.x, call.y, call.width, call.height)
    } else {
        (0, 0, sw, sh)
    };
    let (out_w, out_h) = if call.max_width > 0 && w > call.max_width {
        let tw = call.max_width.max(64);
        (tw, ((h as i64 * tw as i64 + (w as i64 / 2)) / w as i64).max(1) as i32)
    } else {
        (w, h)
    };

    match capture_png_bytes(sx + cx, sy + cy, w, h, out_w, out_h, diagnostics) {
        Ok(png) => Frame::McpReply {
            id: call.id.clone(), ok: true, error: String::new(),
            width: out_w, height: out_h, source_width: sw, source_height: sh,
            frame_seq: FRAME_SEQ.fetch_add(1, Ordering::Relaxed) + 1,
            captured_at_ms: now_ms(), data: secret::base64_encode(&png),
            window_binding: None,
            frame_timing_us: None,
        },
        Err(err) => fail_reply(&call.id, err),
    }
}

fn capture_png_bytes(src_x: i32, src_y: i32, w: i32, h: i32, out_w: i32, out_h: i32,
    diagnostics: &DesktopCallLog<'_>) -> Result<Vec<u8>, String> {
    unsafe {
        SetLastError(0);
        let screen = GetDC(0);
        if screen == 0 {
            return Err(diagnostics.capture_failure("agent_desktop_get_dc", "GetDC", GetLastError()));
        }
        let result = with_capture_bitmap(screen, w, h, diagnostics, |mem_dc, bmp| {
            with_selected_bitmap(mem_dc, bmp, diagnostics, || {
                SetLastError(0);
                if BitBlt(mem_dc, 0, 0, w, h, screen, src_x, src_y, SRCCOPY | CAPTUREBLT) != 0 {
                    return Ok(());
                }
                diagnostics.failure("agent_desktop_bitblt_fallback", 0, i64::from(GetLastError()));
                SetLastError(0);
                if BitBlt(mem_dc, 0, 0, w, h, screen, src_x, src_y, SRCCOPY) == 0 {
                    return Err(diagnostics.capture_failure("agent_desktop_bitblt_failed", "BitBlt", GetLastError()));
                }
                Ok(())
            })?;
            if out_w == w && out_h == h { return encode_hbitmap_to_png(bmp, diagnostics); }

            with_capture_bitmap(screen, out_w, out_h, diagnostics, |s_dc, s_bmp| {
                with_selected_bitmap(mem_dc, bmp, diagnostics, || {
                    with_selected_bitmap(s_dc, s_bmp, diagnostics, || {
                        SetLastError(0);
                        if SetStretchBltMode(s_dc, HALFTONE) == 0 {
                            diagnostics.failure("agent_desktop_set_stretch_mode", 0, i64::from(GetLastError()));
                        }
                        SetLastError(0);
                        if SetBrushOrgEx(s_dc, 0, 0, std::ptr::null_mut()) == 0 {
                            diagnostics.failure("agent_desktop_set_brush_origin", 0, i64::from(GetLastError()));
                        }
                        SetLastError(0);
                        if StretchBlt(s_dc, 0, 0, out_w, out_h, mem_dc, 0, 0, w, h, SRCCOPY) == 0 {
                            return Err(diagnostics.capture_failure("agent_desktop_stretchblt_failed", "StretchBlt", GetLastError()));
                        }
                        Ok(())
                    })
                })?;
                encode_hbitmap_to_png(s_bmp, diagnostics)
            })
        });
        SetLastError(0);
        if ReleaseDC(0, screen) == 0 {
            diagnostics.failure("agent_desktop_release_dc", 0, i64::from(GetLastError()));
        }
        result
    }
}

pub(crate) fn encode_bgrx_to_png(width: i32, height: i32, pixels: &mut [u8]) -> Result<Vec<u8>, String> {
    ensure_gdiplus().map_err(|status| format!("GdiplusStartup 失败（{status}）"))?;
    let stride = width.checked_mul(4).filter(|value| *value > 0).ok_or("窗口行距无效")?;
    if height <= 0 || (stride as usize).checked_mul(height as usize) != Some(pixels.len()) {
        return Err("窗口像素尺寸不一致".to_string());
    }
    unsafe {
        let mut image = std::ptr::null_mut();
        // PixelFormat32bppRGB: B, G, R, unused; ignore untrusted compositor alpha.
        let st = GdipCreateBitmapFromScan0(width, height, stride, 0x0002_2009, pixels.as_mut_ptr(), &mut image);
        if st != 0 || image.is_null() { return Err(format!("窗口 PNG 位图初始化失败（{st}）")); }
        save_png(image)
    }
}

unsafe fn save_png(image: *mut c_void) -> Result<Vec<u8>, String> {
    let mut stream: *mut IStream = std::ptr::null_mut();
    if CreateStreamOnHGlobal(0, 1, &mut stream) < 0 || stream.is_null() {
        GdipDisposeImage(image);
        return Err("CreateStreamOnHGlobal 失败".to_string());
    }
    let saved = GdipSaveImageToStream(image, stream, &CLSID_PNG, std::ptr::null());
    GdipDisposeImage(image);
    if saved != 0 {
        ((*(*stream).vtbl).release)(stream);
        return Err(format!("GdipSaveImageToStream 失败（{saved}）"));
    }

    let mut exact_len: u64 = 0;
    let mut hglobal: isize = 0;
    let ok = ((*(*stream).vtbl).seek)(stream, 0, STREAM_SEEK_END, &mut exact_len) >= 0
        && GetHGlobalFromStream(stream, &mut hglobal) >= 0 && hglobal != 0 && exact_len > 0;
    let out = if !ok {
        Err("读取内存 PNG 流失败".to_string())
    } else {
        let len = (exact_len as usize).min(GlobalSize(hglobal));
        let ptr = GlobalLock(hglobal);
        if ptr.is_null() || len == 0 {
            Err("GlobalLock 失败".to_string())
        } else {
            let bytes = std::slice::from_raw_parts(ptr, len).to_vec();
            GlobalUnlock(hglobal);
            Ok(bytes)
        }
    };
    ((*(*stream).vtbl).release)(stream);
    out
}

unsafe fn with_capture_bitmap<T>(screen: isize, width: i32, height: i32, diagnostics: &DesktopCallLog<'_>,
    capture: impl FnOnce(isize, isize) -> Result<T, String>) -> Result<T, String> {
    unsafe {
        SetLastError(0);
        let dc = CreateCompatibleDC(screen);
        if dc == 0 {
            return Err(diagnostics.capture_failure("agent_desktop_create_dc", "CreateCompatibleDC", GetLastError()));
        }
        SetLastError(0);
        let bitmap = CreateCompatibleBitmap(screen, width, height);
        let result = if bitmap == 0 {
            Err(diagnostics.capture_failure("agent_desktop_create_bitmap", "CreateCompatibleBitmap", GetLastError()))
        } else {
            capture(dc, bitmap)
        };
        SetLastError(0);
        if DeleteDC(dc) == 0 {
            diagnostics.failure("agent_desktop_delete_dc", 0, i64::from(GetLastError()));
        }
        SetLastError(0);
        if bitmap != 0 && DeleteObject(bitmap) == 0 {
            diagnostics.failure("agent_desktop_delete_bitmap", 0, i64::from(GetLastError()));
        }
        result
    }
}

unsafe fn with_selected_bitmap<T>(dc: isize, bitmap: isize, diagnostics: &DesktopCallLog<'_>,
    capture: impl FnOnce() -> Result<T, String>) -> Result<T, String> {
    unsafe {
        SetLastError(0);
        let previous = SelectObject(dc, bitmap);
        if previous == 0 || previous == -1 {
            return Err(diagnostics.capture_failure("agent_desktop_select_bitmap", "SelectObject", GetLastError()));
        }
        let result = capture();
        SetLastError(0);
        let restored = SelectObject(dc, previous);
        if restored == 0 || restored == -1 {
            let error = diagnostics.capture_failure("agent_desktop_restore_bitmap", "SelectObject restore", GetLastError());
            return result.and(Err(error));
        }
        result
    }
}

unsafe fn encode_hbitmap_to_png(hbitmap: isize, diagnostics: &DesktopCallLog<'_>) -> Result<Vec<u8>, String> {
    unsafe {
        let mut image: *mut c_void = std::ptr::null_mut();
        let status = GdipCreateBitmapFromHBITMAP(hbitmap, 0, &mut image);
        if status != 0 || image.is_null() {
            return Err(diagnostics.capture_failure("agent_desktop_create_png_image", "GdipCreateBitmapFromHBITMAP", status));
        }

        let mut stream: *mut IStream = std::ptr::null_mut();
        let hr = CreateStreamOnHGlobal(0, 1, &mut stream);
        let result = if hr < 0 || stream.is_null() {
            Err(diagnostics.capture_failure("agent_desktop_create_png_stream", "CreateStreamOnHGlobal", hr))
        } else {
            let saved = GdipSaveImageToStream(image, stream, &CLSID_PNG, std::ptr::null());
            let bytes = if saved == 0 { read_png_stream(stream, diagnostics) } else {
                Err(diagnostics.capture_failure("agent_desktop_encode_png", "GdipSaveImageToStream", saved))
            };
            ((*(*stream).vtbl).release)(stream);
            bytes
        };
        let disposed = GdipDisposeImage(image);
        if disposed != 0 {
            diagnostics.failure("agent_desktop_dispose_png", 0, i64::from(disposed));
        }
        result
    }
}

unsafe fn read_png_stream(stream: *mut IStream, diagnostics: &DesktopCallLog<'_>) -> Result<Vec<u8>, String> {
    unsafe {
        let mut exact_len = 0;
        let hr = ((*(*stream).vtbl).seek)(stream, 0, STREAM_SEEK_END, &mut exact_len);
        if hr < 0 { return Err(diagnostics.capture_failure("agent_desktop_seek_png", "IStream::Seek", hr)); }

        let mut hglobal = 0;
        let hr = GetHGlobalFromStream(stream, &mut hglobal);
        if hr < 0 || hglobal == 0 {
            return Err(diagnostics.capture_failure("agent_desktop_get_png_buffer", "GetHGlobalFromStream", hr));
        }
        SetLastError(0);
        let len = GlobalSize(hglobal) as u64;
        if len == 0 {
            return Err(diagnostics.capture_failure("agent_desktop_png_buffer_size", "GlobalSize", GetLastError()));
        }
        if exact_len == 0 || exact_len > len || exact_len > isize::MAX as u64 {
            diagnostics.failure("agent_desktop_invalid_png_length", 0, exact_len.min(i64::MAX as u64) as i64);
            return Err("PNG 流长度无效".to_string());
        }
        SetLastError(0);
        let ptr = GlobalLock(hglobal);
        if ptr.is_null() {
            return Err(diagnostics.capture_failure("agent_desktop_lock_png", "GlobalLock", GetLastError()));
        }
        let bytes = std::slice::from_raw_parts(ptr, exact_len as usize).to_vec();
        SetLastError(0);
        if GlobalUnlock(hglobal) == 0 {
            let code = GetLastError();
            if code != 0 { diagnostics.failure("agent_desktop_unlock_png", 0, i64::from(code)); }
        }
        Ok(bytes)
    }
}

fn mouse_move(call: &CallParams, diagnostics: &DesktopCallLog<'_>) -> Frame {
    let (_, _, sw, sh) = match get_bounds() { Ok(b) => b, Err(e) => return fail_reply(&call.id, e) };
    if let Err(e) = check_point(call.x, call.y, sw, sh) { return fail_reply(&call.id, e); }
    let (nx, ny) = norm_coord(sw, sh, call.x, call.y);
    match send_inputs(&[mouse_in(nx, ny, 0, MOUSE_MOVE | MOUSE_ABS_DESK)], diagnostics, "agent_desktop_send_input") {
        Ok(()) => ok_reply(&call.id, sw, sh),
        Err(e) => fail_reply(&call.id, e),
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
struct RelativeMovePlan {
    dx: i32,
    dy: i32,
    steps: usize,
    step_delay_ms: u64,
    button: Option<(u32, u32)>,
}

fn parse_relative_button(btn: &str) -> Result<Option<(u32, u32)>, String> {
    match btn.trim().to_ascii_lowercase().as_str() {
        "" => Ok(None),
        "left" => Ok(Some((MOUSE_LEFT_DOWN, MOUSE_LEFT_UP))),
        "right" => Ok(Some((MOUSE_RIGHT_DOWN, MOUSE_RIGHT_UP))),
        "middle" => Ok(Some((MOUSE_MIDDLE_DOWN, MOUSE_MIDDLE_UP))),
        other => Err(format!("不支持的鼠标键：{other}")),
    }
}

fn resolve_relative_plan(call: &CallParams) -> Result<RelativeMovePlan, String> {
    let (dx, dy) = (call.x, call.y);
    if dx == 0 && dy == 0 {
        return Err("move_relative 的 dx 和 dy 不能同时为 0".to_string());
    }
    if !(-RELATIVE_MAX_DELTA..=RELATIVE_MAX_DELTA).contains(&dx)
        || !(-RELATIVE_MAX_DELTA..=RELATIVE_MAX_DELTA).contains(&dy)
    {
        return Err(format!("move_relative 的 dx 和 dy 须在 [-{RELATIVE_MAX_DELTA}, {RELATIVE_MAX_DELTA}] 之间"));
    }
    let steps = if call.delta == 0 {
        let peak = dx.abs().max(dy.abs());
        (((peak + RELATIVE_AUTO_CHUNK - 1) / RELATIVE_AUTO_CHUNK) as usize).clamp(1, RELATIVE_MAX_STEPS)
    } else if (1..=RELATIVE_MAX_STEPS as i32).contains(&call.delta) {
        call.delta as usize
    } else {
        return Err(format!("move_relative 的 steps 须在 1 到 {RELATIVE_MAX_STEPS} 之间"));
    };
    let step_delay_ms = if call.hold_ms == -1 {
        if steps > 1 { 10 } else { 0 }
    } else if (0..=RELATIVE_MAX_STEP_DELAY_MS).contains(&call.hold_ms) {
        call.hold_ms as u64
    } else {
        return Err(format!("move_relative 的 step_delay_ms 须在 0 到 {RELATIVE_MAX_STEP_DELAY_MS} 毫秒之间"));
    };
    let total_delay_ms = (steps.saturating_sub(1) as u64).saturating_mul(step_delay_ms);
    if total_delay_ms > RELATIVE_MAX_TOTAL_DELAY_MS {
        return Err(format!("move_relative 总分段间隔超过 {RELATIVE_MAX_TOTAL_DELAY_MS} 毫秒上限"));
    }
    let button = parse_relative_button(&call.button)?;
    Ok(RelativeMovePlan { dx, dy, steps, step_delay_ms, button })
}

fn round_div_i64(numerator: i64, denominator: i64) -> i32 {
    if numerator >= 0 {
        ((numerator + denominator / 2) / denominator) as i32
    } else {
        -(((-numerator) + denominator / 2) / denominator) as i32
    }
}

pub(crate) fn distribute_relative_steps(dx: i32, dy: i32, steps: usize) -> Vec<(i32, i32)> {
    let total = steps.max(1);
    let den = total as i64;
    let mut result = Vec::with_capacity(total);
    let (mut prev_x, mut prev_y) = (0i32, 0i32);
    for step in 1..=total {
        let cur_x = round_div_i64(i64::from(dx) * (step as i64), den);
        let cur_y = round_div_i64(i64::from(dy) * (step as i64), den);
        result.push((cur_x - prev_x, cur_y - prev_y));
        prev_x = cur_x;
        prev_y = cur_y;
    }
    result
}

fn run_relative_move(
    plan: &RelativeMovePlan,
    abort: &AtomicBool,
    mut send: impl FnMut(&[NativeInput], &'static str) -> Result<(), String>,
) -> Result<(), String> {
    if abort.load(Ordering::Relaxed) {
        return Err("相对移动已中止".to_string());
    }
    if let Some((down, _)) = plan.button {
        send(&[mouse_in(0, 0, 0, down)], "agent_desktop_send_input")?;
    }

    let deltas = distribute_relative_steps(plan.dx, plan.dy, plan.steps);
    let mut aborted = false;
    let mut move_error = None;
    for (idx, (step_dx, step_dy)) in deltas.into_iter().enumerate() {
        if idx > 0 && plan.step_delay_ms > 0 {
            if sleep_abortable(Duration::from_millis(plan.step_delay_ms), abort) {
                aborted = true;
                break;
            }
        } else if abort.load(Ordering::Relaxed) {
            aborted = true;
            break;
        }
        if step_dx == 0 && step_dy == 0 {
            continue;
        }
        if let Err(error) = send(&[mouse_in(step_dx, step_dy, 0, MOUSE_MOVE)], "agent_desktop_send_input") {
            move_error = Some(error);
            break;
        }
    }

    if let Some((_, up)) = plan.button {
        let release = send(&[mouse_in(0, 0, 0, up)], "agent_desktop_send_release");
        if let Some(error) = release.err().or(move_error) {
            return Err(error);
        }
        if aborted {
            return Err("相对移动已中止并松开".to_string());
        }
        return Ok(());
    }

    if let Some(error) = move_error {
        Err(error)
    } else if aborted {
        Err("相对移动已中止".to_string())
    } else {
        Ok(())
    }
}

fn mouse_move_relative(call: &CallParams, abort: &AtomicBool, diagnostics: &DesktopCallLog<'_>) -> Frame {
    let plan = match resolve_relative_plan(call) { Ok(p) => p, Err(e) => return fail_reply(&call.id, e) };
    let (_, _, sw, sh) = match get_bounds() { Ok(b) => b, Err(e) => return fail_reply(&call.id, e) };
    match run_relative_move(&plan, abort, |inputs, stage| send_inputs(inputs, diagnostics, stage)) {
        Ok(()) => ok_reply(&call.id, sw, sh),
        Err(e) => fail_reply(&call.id, e),
    }
}

fn push_relative_button_flags(inputs: &mut Vec<NativeInput>, mask: u8, up: bool) {
    if (mask & REL_BTN_LEFT) != 0 {
        inputs.push(mouse_in(0, 0, 0, if up { MOUSE_LEFT_UP } else { MOUSE_LEFT_DOWN }));
    }
    if (mask & REL_BTN_RIGHT) != 0 {
        inputs.push(mouse_in(0, 0, 0, if up { MOUSE_RIGHT_UP } else { MOUSE_RIGHT_DOWN }));
    }
    if (mask & REL_BTN_MIDDLE) != 0 {
        inputs.push(mouse_in(0, 0, 0, if up { MOUSE_MIDDLE_UP } else { MOUSE_MIDDLE_DOWN }));
    }
    if (mask & REL_BTN_X1) != 0 {
        inputs.push(mouse_in(0, 0, XBUTTON1, if up { MOUSE_XUP } else { MOUSE_XDOWN }));
    }
    if (mask & REL_BTN_X2) != 0 {
        inputs.push(mouse_in(0, 0, XBUTTON2, if up { MOUSE_XUP } else { MOUSE_XDOWN }));
    }
}

fn build_relative_stream_inputs(dx: i32, dy: i32, down: u8, up: u8, wheel: i32, release_all: bool) -> Vec<NativeInput> {
    let mut inputs = Vec::with_capacity(8);
    if release_all {
        push_relative_button_flags(&mut inputs, REL_BTN_ALL, true);
        return inputs;
    }
    let dx = dx.clamp(-REL_STREAM_MAX_DELTA, REL_STREAM_MAX_DELTA);
    let dy = dy.clamp(-REL_STREAM_MAX_DELTA, REL_STREAM_MAX_DELTA);
    let wheel = wheel.clamp(-REL_STREAM_MAX_WHEEL, REL_STREAM_MAX_WHEEL);
    if dx != 0 || dy != 0 {
        inputs.push(mouse_in(dx, dy, 0, MOUSE_MOVE));
    }
    push_relative_button_flags(&mut inputs, down & REL_BTN_ALL, false);
    if wheel != 0 {
        inputs.push(mouse_in(0, 0, wheel as u32, MOUSE_WHEEL));
    }
    push_relative_button_flags(&mut inputs, up & REL_BTN_ALL, true);
    inputs
}

pub fn inject_relative_stream(
    dx: i32,
    dy: i32,
    down: u8,
    up: u8,
    wheel: i32,
    release_all: bool,
    log: &Arc<AgentLog>,
) -> Result<(), String> {
    let inputs = build_relative_stream_inputs(dx, dy, down, up, wheel, release_all);
    if inputs.is_empty() {
        return Ok(());
    }
    let diagnostics = DesktopCallLog { log, id: "rel_mouse", started: Instant::now() };
    ensure_dpi_aware(&diagnostics);
    send_inputs(&inputs, &diagnostics, if release_all { "agent_desktop_send_release" } else { "agent_desktop_send_input" })?;
    crate::gpu_direct_capture::notify_input_activity();
    Ok(())
}

fn mouse_click(call: &CallParams, count: i32, abort: &AtomicBool, diagnostics: &DesktopCallLog<'_>) -> Frame {
    let (_, _, sw, sh) = match get_bounds() { Ok(b) => b, Err(e) => return fail_reply(&call.id, e) };
    if let Err(e) = check_point(call.x, call.y, sw, sh) { return fail_reply(&call.id, e); }
    let (down, up) = match mouse_flags(&call.button) { Ok(f) => f, Err(e) => return fail_reply(&call.id, e) };
    let (nx, ny) = norm_coord(sw, sh, call.x, call.y);
    let hold_ms = if call.hold_ms > 0 { call.hold_ms.clamp(20, 3000) as u64 } else { 35 };

    for i in 0..count {
        if i > 0 && sleep_abortable(Duration::from_millis(60), abort) { return fail_reply(&call.id, "点击已中止"); }
        if let Err(e) = send_inputs(&[mouse_in(nx, ny, 0, MOUSE_MOVE | MOUSE_ABS_DESK), mouse_in(nx, ny, 0, down | MOUSE_ABS_DESK)],
            diagnostics, "agent_desktop_send_input") {
            return fail_reply(&call.id, e);
        }
        let aborted = hold_ms > 0 && sleep_abortable(Duration::from_millis(hold_ms), abort);
        if let Err(error) = send_inputs(&[mouse_in(nx, ny, 0, up | MOUSE_ABS_DESK)], diagnostics, "agent_desktop_send_release") {
            return fail_reply(&call.id, error);
        }
        if aborted { return fail_reply(&call.id, "点击已中止并松开"); }
    }
    ok_reply(&call.id, sw, sh)
}

fn mouse_drag(call: &CallParams, abort: &AtomicBool, diagnostics: &DesktopCallLog<'_>) -> Frame {
    let (_, _, sw, sh) = match get_bounds() { Ok(b) => b, Err(e) => return fail_reply(&call.id, e) };
    if let Err(e) = check_point(call.x, call.y, sw, sh).and_then(|_| check_point(call.end_x, call.end_y, sw, sh)) {
        return fail_reply(&call.id, e);
    }
    let (down, up) = match mouse_flags(&call.button) { Ok(f) => f, Err(e) => return fail_reply(&call.id, e) };
    let (mut nx, mut ny) = norm_coord(sw, sh, call.x, call.y);
    let step_delay = Duration::from_millis(((if call.hold_ms > 0 { call.hold_ms.clamp(60, 3000) } else { 180 }) / 12).max(8) as u64);

    if let Err(e) = send_inputs(&[mouse_in(nx, ny, 0, MOUSE_MOVE | MOUSE_ABS_DESK), mouse_in(nx, ny, 0, down | MOUSE_ABS_DESK)],
        diagnostics, "agent_desktop_send_input") {
        return fail_reply(&call.id, e);
    }
    let mut aborted = false;
    let mut move_error = None;
    for step in 1..=12 {
        if sleep_abortable(step_delay, abort) { aborted = true; break; }
        let px = call.x + (((call.end_x - call.x) as f64) * (step as f64 / 12.0)).round() as i32;
        let py = call.y + (((call.end_y - call.y) as f64) * (step as f64 / 12.0)).round() as i32;
        (nx, ny) = norm_coord(sw, sh, px, py);
        if let Err(error) = send_inputs(&[mouse_in(nx, ny, 0, MOUSE_MOVE | MOUSE_ABS_DESK)], diagnostics, "agent_desktop_send_drag") {
            move_error.get_or_insert(error);
        }
    }
    let release = send_inputs(&[mouse_in(nx, ny, 0, up | MOUSE_ABS_DESK)], diagnostics, "agent_desktop_send_release");
    if let Some(error) = release.err().or(move_error) { fail_reply(&call.id, error) }
    else if aborted { fail_reply(&call.id, "拖动已中止并松开") }
    else { ok_reply(&call.id, sw, sh) }
}

fn mouse_wheel(call: &CallParams, diagnostics: &DesktopCallLog<'_>) -> Frame {
    let (_, _, sw, sh) = match get_bounds() { Ok(b) => b, Err(e) => return fail_reply(&call.id, e) };
    if let Err(e) = check_point(call.x, call.y, sw, sh) { return fail_reply(&call.id, e); }
    if call.delta == 0 || !(-24..=24).contains(&call.delta) { return fail_reply(&call.id, "delta 须为 [-24, 24] 内非零整数"); }
    let (nx, ny) = norm_coord(sw, sh, call.x, call.y);
    match send_inputs(&[mouse_in(nx, ny, 0, MOUSE_MOVE | MOUSE_ABS_DESK), mouse_in(nx, ny, (call.delta * 120) as u32, MOUSE_WHEEL)],
        diagnostics, "agent_desktop_send_input") {
        Ok(()) => ok_reply(&call.id, sw, sh),
        Err(e) => fail_reply(&call.id, e),
    }
}

fn key_press(call: &CallParams, abort: &AtomicBool, diagnostics: &DesktopCallLog<'_>) -> Frame {
    let (_, _, sw, sh) = match get_bounds() { Ok(b) => b, Err(e) => return fail_reply(&call.id, e) };
    let chord = match parse_key_chord(&call.key, call.scancode, call.extended) { Ok(c) => c, Err(e) => return fail_reply(&call.id, e) };
    let hold_ms = if call.hold_ms > 0 { call.hold_ms.clamp(35, 6000) as u64 } else { 50 };

    let mut pressed = 0usize;
    let mut press_err = None;
    for &(sc, ext) in &chord {
        if let Err(e) = send_inputs(&[key_in(sc, ext, false)], diagnostics, "agent_desktop_send_input") {
            press_err = Some(e);
            break;
        }
        pressed += 1;
    }
    let aborted = press_err.is_none() && sleep_abortable(Duration::from_millis(hold_ms), abort);
    let mut release_error = None;
    for &(sc, ext) in chord[..pressed].iter().rev() {
        if let Err(error) = send_inputs(&[key_in(sc, ext, true)], diagnostics, "agent_desktop_send_release") {
            release_error.get_or_insert(error);
        }
    }

    if let Some(e) = release_error.or(press_err) { fail_reply(&call.id, e) }
    else if aborted { fail_reply(&call.id, "按键已中止并松开") }
    else { ok_reply(&call.id, sw, sh) }
}

fn type_text(call: &CallParams, abort: &AtomicBool, diagnostics: &DesktopCallLog<'_>) -> Frame {
    let (_, _, sw, sh) = match get_bounds() { Ok(b) => b, Err(e) => return fail_reply(&call.id, e) };
    if call.text.is_empty() { return fail_reply(&call.id, "type 操作需要非空 text"); }
    if call.text.chars().count() > 2000 { return fail_reply(&call.id, "单次输入文本上限为 2000 字符"); }

    for ch in call.text.replace("\r\n", "\n").replace('\r', "\n").chars() {
        if abort.load(Ordering::Relaxed) { return fail_reply(&call.id, "文本输入已中止"); }
        let res = match ch {
            '\n' | '\t' => {
                let key = if ch == '\n' { 0x1C } else { 0x0F };
                send_inputs(&[key_in(key, false, false)], diagnostics, "agent_desktop_send_input")
                    .and_then(|_| send_inputs(&[key_in(key, false, true)], diagnostics, "agent_desktop_send_release"))
            }
            _ => {
                let mut units = [0u16; 2];
                let mut batch = Vec::with_capacity(4);
                for &u in ch.encode_utf16(&mut units).iter() {
                    batch.push(unicode_in(u, false));
                    batch.push(unicode_in(u, true));
                }
                send_inputs(&batch, diagnostics, "agent_desktop_send_input")
            }
        };
        if let Err(e) = res { return fail_reply(&call.id, e); }
    }
    ok_reply(&call.id, sw, sh)
}

fn sleep_abortable(duration: Duration, abort: &AtomicBool) -> bool {
    let deadline = Instant::now() + duration;
    while Instant::now() < deadline {
        if abort.load(Ordering::Relaxed) { return true; }
        thread::sleep(deadline.saturating_duration_since(Instant::now()).min(Duration::from_millis(15)));
    }
    abort.load(Ordering::Relaxed)
}

fn ensure_dpi_aware(diagnostics: &DesktopCallLog<'_>) {
    DPI_INIT.call_once(|| unsafe {
        const PER_MONITOR_V2: isize = -4;
        if SetProcessDpiAwarenessContext(PER_MONITOR_V2) != 0 { return; }
        let error = GetLastError();
        let current = GetThreadDpiAwarenessContext();
        if AreDpiAwarenessContextsEqual(current, PER_MONITOR_V2) != 0 { return; }
        diagnostics.failure("agent_desktop_dpi_per_monitor", 0, i64::from(error));
        if AreDpiAwarenessContextsEqual(current, -3) != 0 {
            diagnostics.failure("agent_desktop_dpi_per_monitor_v1", 0, 0);
        } else if AreDpiAwarenessContextsEqual(current, -2) != 0 || SetProcessDPIAware() != 0 {
            diagnostics.failure("agent_desktop_dpi_system_fallback", 0, 0);
        } else {
            // SetProcessDPIAware does not expose a reliable extended error code.
            diagnostics.failure("agent_desktop_dpi_system_failed", 0, 0);
        }
    });
}

fn ensure_gdiplus() -> Result<(), i32> {
    static STARTED: OnceLock<Result<(), i32>> = OnceLock::new();
    *STARTED.get_or_init(|| unsafe {
        let input = GdiplusStartupInput { version: 1, cb: std::ptr::null(), no_thread: 0, no_codecs: 0 };
        let mut token: usize = 0;
        let st = GdiplusStartup(&mut token, &input, std::ptr::null_mut());
        if st == 0 { Ok(()) } else { Err(st) }
    })
}

fn get_bounds() -> Result<(i32, i32, i32, i32), String> {
    unsafe {
        let (mut x, mut y, mut w, mut h) = (GetSystemMetrics(76), GetSystemMetrics(77), GetSystemMetrics(78), GetSystemMetrics(79));
        if w <= 0 || h <= 0 { (x, y, w, h) = (0, 0, GetSystemMetrics(0), GetSystemMetrics(1)); }
        if w > 0 && h > 0 { Ok((x, y, w, h)) } else { Err("读不到有效桌面分辨率".to_string()) }
    }
}

fn check_point(px: i32, py: i32, w: i32, h: i32) -> Result<(), String> {
    if px >= 0 && py >= 0 && px < w && py < h { Ok(()) } else { Err(format!("坐标 ({px},{py}) 超出桌面 {w}x{h}")) }
}

fn mouse_flags(btn: &str) -> Result<(u32, u32), String> {
    match btn.trim().to_ascii_lowercase().as_str() {
        "" | "left" => Ok((MOUSE_LEFT_DOWN, MOUSE_LEFT_UP)),
        "right" => Ok((MOUSE_RIGHT_DOWN, MOUSE_RIGHT_UP)),
        "middle" => Ok((MOUSE_MIDDLE_DOWN, MOUSE_MIDDLE_UP)),
        other => Err(format!("不支持的鼠标键：{other}")),
    }
}

fn norm_coord(sw: i32, sh: i32, px: i32, py: i32) -> (i32, i32) {
    (((px as i64 * 65536 + 32768) / (sw.max(1) as i64)).clamp(0, 65535) as i32,
     ((py as i64 * 65536 + 32768) / (sh.max(1) as i64)).clamp(0, 65535) as i32)
}

fn mouse_in(dx: i32, dy: i32, data: u32, flags: u32) -> NativeInput {
    NativeInput { input_type: INPUT_MOUSE, u: InputUnion { mi: MouseInput { dx, dy, mouse_data: data, dw_flags: flags, time: 0, dw_extra_info: 0 } } }
}

fn unicode_in(unit: u16, up: bool) -> NativeInput {
    NativeInput { input_type: INPUT_KEYBOARD, u: InputUnion { ki: KeybdInput { w_vk: 0, w_scan: unit, dw_flags: KEY_UNICODE | if up { KEY_UP } else { 0 }, time: 0, dw_extra_info: 0 } } }
}

fn key_in(sc: u16, ext: bool, up: bool) -> NativeInput {
    let flags = KEY_SCAN | if ext { KEY_EXT } else { 0 } | if up { KEY_UP } else { 0 };
    NativeInput { input_type: INPUT_KEYBOARD, u: InputUnion { ki: KeybdInput { w_vk: 0, w_scan: sc, dw_flags: flags, time: 0, dw_extra_info: 0 } } }
}

fn send_inputs(inputs: &[NativeInput], diagnostics: &DesktopCallLog<'_>, stage: &'static str) -> Result<(), String> {
    submit_inputs(inputs, |sent, code| diagnostics.failure(stage, sent as i32, i64::from(code)))
}

fn submit_inputs(inputs: &[NativeInput], on_failure: impl FnOnce(u32, u32)) -> Result<(), String> {
    submit_native_inputs(inputs).map_err(|failure| {
        on_failure(failure.sent, failure.code);
        failure.to_string()
    })
}

#[derive(Clone, Copy, Debug)]
pub(crate) struct InputSendFailure {
    pub sent: u32,
    pub expected: u32,
    pub code: u32,
}

impl std::fmt::Display for InputSendFailure {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(f, "SendInput 失败（已投递 {}/{}，err={}）", self.sent, self.expected, self.code)
    }
}

fn submit_native_inputs(inputs: &[NativeInput]) -> Result<(), InputSendFailure> {
    if inputs.is_empty() { return Ok(()); }
    let expected = inputs.len() as u32;
    let (sent, code) = unsafe {
        SetLastError(0);
        let sent = SendInput(expected, inputs.as_ptr(), std::mem::size_of::<NativeInput>() as i32);
        (sent, GetLastError())
    };
    if sent == expected { return Ok(()); }
    Err(InputSendFailure { sent, expected, code })
}

// One native submission: a shell navigation tap cannot become a held Win key
// between jobs. The owner handles a partial down using the normal release path.
pub(crate) fn shell_start_tap(search: bool) -> Result<(), InputSendFailure> {
    if search {
        return submit_native_inputs(&[key_in(0x5b,true,false), key_in(0x1f,false,false),
            key_in(0x1f,false,true), key_in(0x5b,true,true)]);
    }
    submit_native_inputs(&[key_in(0x5b,true,false),key_in(0x5b,true,true)])
}

pub(crate) fn send_key(sc: u16, ext: bool, up: bool) -> Result<(), InputSendFailure> {
    submit_native_inputs(&[key_in(sc, ext, up)])
}

fn send_window_inputs(inputs: &[NativeInput]) -> Result<(), String> {
    submit_inputs(inputs, crate::session::report_window_input_send)
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum WindowButton { Left, Right, Middle }

impl WindowButton {
    fn flags(self) -> (u32, u32) {
        match self {
            Self::Left => (MOUSE_LEFT_DOWN, MOUSE_LEFT_UP),
            Self::Right => (MOUSE_RIGHT_DOWN, MOUSE_RIGHT_UP),
            Self::Middle => (MOUSE_MIDDLE_DOWN, MOUSE_MIDDLE_UP),
        }
    }
}

pub(crate) fn send_button(button: WindowButton, up: bool) -> Result<(), InputSendFailure> {
    let (down_flag, up_flag) = button.flags();
    submit_native_inputs(&[mouse_in(0, 0, 0, if up { up_flag } else { down_flag })])
}

pub(crate) enum WindowPointer { Move, Down(WindowButton), Wheel(i32), SkyWheel(i32, bool), LiveWheel(i32, bool) }

pub(crate) fn window_character(ch: char) -> Result<(),String> {
    if ch.is_control() {return Err("INPUT_TEXT".into());}
    live_character(ch)
}
pub(crate) fn live_character(ch: char) -> Result<(),String> {
    if ch.is_control() && !matches!(ch, '\r' | '\n' | '\t') {return Err("INPUT_TEXT".into());}
    let mut units=[0u16;2];let mut inputs=Vec::with_capacity(4);
    for &unit in ch.encode_utf16(&mut units).iter(){inputs.push(unicode_in(unit,false));inputs.push(unicode_in(unit,true));}
    send_window_inputs(&inputs)
}

pub(crate) fn window_relative(dx: i32, dy: i32) -> Result<(), String> {
    if dx.unsigned_abs().max(dy.unsigned_abs()) > 24 { return Err("SKY_DELTA".into()); }
    live_relative(dx, dy)
}
pub(crate) fn live_relative(dx: i32, dy: i32) -> Result<(),String> {
    send_window_inputs(&[mouse_in(dx, dy, 0, MOUSE_MOVE)])
}

pub(crate) fn window_pointer(x: i32, y: i32, action: WindowPointer) -> Result<(), String> {
    let (left, top, width, height) = get_bounds()?;
    let (px, py) = (x.checked_sub(left).ok_or("横坐标超出虚拟桌面")?, y.checked_sub(top).ok_or("纵坐标超出虚拟桌面")?);
    check_point(px, py, width, height)?;
    let (nx, ny) = norm_coord(width, height, px, py);
    match action {
        WindowPointer::Move => send_window_inputs(&[mouse_in(nx, ny, 0, MOUSE_MOVE | MOUSE_ABS_DESK)]),
        WindowPointer::Down(button) => {
            let (down, _) = button.flags();
            send_window_inputs(&[mouse_in(nx, ny, 0, MOUSE_MOVE | MOUSE_ABS_DESK | down)])
        }
        // Supervised v3 uses native wheel units. Do not multiply by WHEEL_DELTA again.
        WindowPointer::SkyWheel(raw, horizontal) | WindowPointer::LiveWheel(raw, horizontal) => {
            if raw == 0 || matches!(action, WindowPointer::SkyWheel(..)) && raw.unsigned_abs() > 2880 { return Err("SKY_WHEEL".into()); }
            let flag = if horizontal { 0x1000 } else { MOUSE_WHEEL }; // MOUSEEVENTF_HWHEEL
            send_window_inputs(&[mouse_in(nx, ny, raw as u32, MOUSE_MOVE | MOUSE_ABS_DESK | flag)])
        }
        WindowPointer::Wheel(delta) if (-24..=24).contains(&delta) && delta != 0 =>
            send_window_inputs(&[mouse_in(nx, ny, (delta * 120) as u32, MOUSE_MOVE | MOUSE_ABS_DESK | MOUSE_WHEEL)]),
        WindowPointer::Wheel(_) => Err("滚轮格数必须是 -24 到 24 的非零整数".to_string()),
    }
}

pub(crate) fn reply_data(id: String, data: String) -> Frame {
    Frame::McpReply { id, ok: true, error: String::new(), width: 0, height: 0, source_width: 0,
        frame_timing_us: None,
        source_height: 0, frame_seq: 0, captured_at_ms: now_ms(), data, window_binding: None }
}
pub fn now_ms() -> i64 {
    SystemTime::now().duration_since(UNIX_EPOCH).map(|d| d.as_millis() as i64).unwrap_or(0)
}

fn ok_reply(id: &str, sw: i32, sh: i32) -> Frame {
    Frame::McpReply { id: id.to_string(), ok: true, error: String::new(), width: 0, height: 0, source_width: sw, source_height: sh, frame_seq: 0, captured_at_ms: now_ms(), data: String::new(), window_binding: None, frame_timing_us: None }
}

pub(crate) fn fail_reply(id: &str, error: impl Into<String>) -> Frame {
    Frame::McpReply { id: id.to_string(), ok: false, error: error.into(), width: 0, height: 0, source_width: 0, source_height: 0, frame_seq: 0, captured_at_ms: now_ms(), data: String::new(), window_binding: None, frame_timing_us: None }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn native_input_abi_and_key_chords_work() {
        assert_eq!((std::mem::size_of::<MouseInput>(), std::mem::size_of::<KeybdInput>(), std::mem::size_of::<NativeInput>()), (32, 24, 40));
        assert_eq!(parse_key_chord("Esc", 0, false).unwrap(), vec![(0x01, false)]);
        assert_eq!(parse_key_chord("Up", 0, false).unwrap(), vec![(0x48, true)]);
        assert_eq!(parse_key_chord("+", 0, false).unwrap(), vec![(0x0D, false)]);
        assert_eq!(parse_key_chord("Ctrl+Shift+Esc", 0, false).unwrap(), vec![(0x1D, false), (0x2A, false), (0x01, false)]);
        assert_eq!(parse_key_chord("W+Shift", 0, false).unwrap(), vec![(0x11, false), (0x2A, false)]);
        assert_eq!(parse_key_chord("W+D", 0, false).unwrap(), vec![(0x11, false), (0x20, false)]);
        assert!(parse_key_chord("W+A+S+D+Space", 0, false).is_err());
        assert_eq!(parse_key_chord("", 0x42, false).unwrap(), vec![(0x42, false)]);
        assert!(parse_key_chord("UnknownKey", 0, false).is_err());
    }

    #[test]
    fn releasing_input_reports_failure_and_still_attempts_every_release() {
        let mut attempts = Vec::new();
        let result = release_inputs(|inputs| {
            attempts.push(inputs.len());
            match attempts.len() {
                1 => Err("mouse release failed".into()),
                3 => Err("key release failed".into()),
                _ => Ok(()),
            }
        });
        assert_eq!(attempts, vec![3, 1, 1, 1, 1, 1, 1, 1]);
        assert_eq!(result, Err("mouse release failed".to_string()));
    }

    #[test]
    fn in_memory_stream_rejects_empty_and_keeps_exact_length() {
        let path = std::env::temp_dir().join(format!("yomori-desktop-stream-{}-{}.log", std::process::id(), now_ms()));
        let log = AgentLog::for_test(path.clone());
        let diagnostics = DesktopCallLog { log: &log, id: "a103c5ee9f42", started: Instant::now() };
        let data = b"length-fixture";
        let (empty, write_hr, written, read_back) = unsafe {
            let mut stream = std::ptr::null_mut();
            assert_eq!(CreateStreamOnHGlobal(0, 1, &mut stream), 0);
            assert!(!stream.is_null());
            let empty = read_png_stream(stream, &diagnostics);
            let mut written = 0;
            let write_hr = ((*(*stream).vtbl).write)(stream, data.as_ptr(), data.len() as u32, &mut written);
            let read_back = read_png_stream(stream, &diagnostics);
            ((*(*stream).vtbl).release)(stream);
            (empty, write_hr, written, read_back)
        };
        let trace = std::fs::read_to_string(&path).expect("empty stream failure should be recorded");
        std::fs::remove_file(path).expect("remove test log");
        assert!(empty.is_err());
        assert_eq!((write_hr, written), (0, data.len() as u32));
        assert_eq!(read_back.unwrap().as_slice(), data);
        assert!(trace.contains("a103c5ee9f42"));
        assert!(!trace.contains("length-fixture"));
    }

    #[test]
    fn in_memory_png_capture_has_exact_header_and_iend_trailer() {
        let abort = AtomicBool::new(false);
        let log = Arc::new(AgentLog::for_test(std::env::temp_dir().join("yomori-desktop-test.log")));
        let reply = execute(CallParams {
            id: "t1".to_string(), op: "observe".to_string(), x: 0, y: 0, end_x: 0, end_y: 0,
            width: 128, height: 96, max_width: 64, delta: 0, scancode: 0, extended: false,
            hold_ms: 0, button: String::new(), key: String::new(), text: String::new(),
            exclude_cursor: false,
        }, &abort, &log);
        if let Frame::McpReply { ok: true, width, height, data, .. } = reply {
            assert_eq!((width, height), (64, 48));
            let raw = secret::base64_decode(&data).expect("valid base64");
            assert!(raw.starts_with(&[0x89, b'P', b'N', b'G', 0x0D, 0x0A, 0x1A, 0x0A]));
            assert!(raw.ends_with(&[0x00, 0x00, 0x00, 0x00, b'I', b'E', b'N', b'D', 0xAE, 0x42, 0x60, 0x82]));
        }
    }

    fn relative_call(dx: i32, dy: i32, steps: i32, step_delay_ms: i32, button: &str) -> CallParams {
        CallParams {
            id: "rel1".to_string(), op: "move_relative".to_string(), x: dx, y: dy, end_x: 0, end_y: 0,
            width: 0, height: 0, max_width: 0, delta: steps, scancode: 0, extended: false,
            hold_ms: step_delay_ms, button: button.to_string(), key: String::new(), text: String::new(),
            exclude_cursor: false,
        }
    }

    fn mouse_event_tuple(input: &NativeInput) -> (u32, i32, i32, u32) {
        let mi = unsafe { input.u.mi };
        (input.input_type, mi.dx, mi.dy, mi.dw_flags)
    }

    #[test]
    fn relative_move_auto_chunks_and_preserves_exact_total_delta() {
        let small = resolve_relative_plan(&relative_call(50, -30, 0, -1, "")).unwrap();
        assert_eq!((small.steps, small.step_delay_ms, small.button), (1, 0, None));

        let medium = resolve_relative_plan(&relative_call(350, -120, 0, -1, "")).unwrap();
        assert_eq!((medium.steps, medium.step_delay_ms, medium.button), (4, 10, None));

        let max_delta = resolve_relative_plan(&relative_call(20_000, -20_000, 0, -1, "")).unwrap();
        assert_eq!((max_delta.steps, max_delta.step_delay_ms), (100, 10));

        for (dx, dy, steps) in [(10, -7, 3), (-1, 0, 2), (350, -120, 4), (5, -5, 10), (-20_000, 19_999, 100)] {
            let deltas = distribute_relative_steps(dx, dy, steps);
            assert_eq!(deltas.len(), steps);
            let sum_x: i32 = deltas.iter().map(|(x, _)| *x).sum();
            let sum_y: i32 = deltas.iter().map(|(_, y)| *y).sum();
            assert_eq!((sum_x, sum_y), (dx, dy));
        }
    }

    #[test]
    fn relative_move_uses_pure_relative_flags_without_button_by_default() {
        let plan = resolve_relative_plan(&relative_call(10, -7, 3, 0, "")).unwrap();
        let abort = AtomicBool::new(false);
        let mut sent = Vec::new();
        run_relative_move(&plan, &abort, |inputs, stage| {
            assert_eq!(inputs.len(), 1);
            sent.push((mouse_event_tuple(&inputs[0]), stage));
            Ok(())
        }).unwrap();

        assert_eq!(sent.len(), 3);
        let mut total_x = 0;
        let mut total_y = 0;
        for ((kind, dx, dy, flags), stage) in sent {
            assert_eq!(kind, INPUT_MOUSE);
            assert_eq!(flags, MOUSE_MOVE);
            assert_eq!(flags & MOUSE_ABS_DESK, 0);
            assert_eq!(stage, "agent_desktop_send_input");
            total_x += dx;
            total_y += dy;
        }
        assert_eq!((total_x, total_y), (10, -7));
    }

    #[test]
    fn relative_move_holds_and_releases_optional_button_even_on_error_or_abort() {
        let plan = resolve_relative_plan(&relative_call(20, 0, 2, 0, "right")).unwrap();
        let abort = AtomicBool::new(false);
        let mut events = Vec::new();
        run_relative_move(&plan, &abort, |inputs, stage| {
            events.push((mouse_event_tuple(&inputs[0]), stage));
            Ok(())
        }).unwrap();
        assert_eq!(events.len(), 4);
        assert_eq!(events[0], ((INPUT_MOUSE, 0, 0, MOUSE_RIGHT_DOWN), "agent_desktop_send_input"));
        assert_eq!(events[1], ((INPUT_MOUSE, 10, 0, MOUSE_MOVE), "agent_desktop_send_input"));
        assert_eq!(events[2], ((INPUT_MOUSE, 10, 0, MOUSE_MOVE), "agent_desktop_send_input"));
        assert_eq!(events[3], ((INPUT_MOUSE, 0, 0, MOUSE_RIGHT_UP), "agent_desktop_send_release"));

        let left_plan = resolve_relative_plan(&relative_call(30, 0, 3, 0, "left")).unwrap();
        let mut error_events = Vec::new();
        let err = run_relative_move(&left_plan, &abort, |inputs, stage| {
            let ev = mouse_event_tuple(&inputs[0]);
            error_events.push((ev, stage));
            if error_events.len() == 3 {
                Err("injected send failure".to_string())
            } else {
                Ok(())
            }
        }).unwrap_err();
        assert_eq!(err, "injected send failure");
        assert_eq!(error_events.last(), Some(&((INPUT_MOUSE, 0, 0, MOUSE_LEFT_UP), "agent_desktop_send_release")));

        let mid_plan = resolve_relative_plan(&relative_call(40, 0, 4, 0, "middle")).unwrap();
        let abort_flag = AtomicBool::new(false);
        let mut abort_events = Vec::new();
        let abort_err = run_relative_move(&mid_plan, &abort_flag, |inputs, stage| {
            let ev = mouse_event_tuple(&inputs[0]);
            abort_events.push((ev, stage));
            if abort_events.len() == 2 {
                abort_flag.store(true, Ordering::Relaxed);
            }
            Ok(())
        }).unwrap_err();
        assert_eq!(abort_err, "相对移动已中止并松开");
        assert_eq!(abort_events.len(), 3);
        assert_eq!(abort_events[2], ((INPUT_MOUSE, 0, 0, MOUSE_MIDDLE_UP), "agent_desktop_send_release"));
    }

    #[test]
    fn relative_move_rejects_invalid_parameters() {
        for bad in [
            relative_call(0, 0, 0, 0, ""),
            relative_call(20_001, 0, 1, 0, ""),
            relative_call(i32::MIN, 0, 1, 0, ""),
            relative_call(10, 0, -1, 0, ""),
            relative_call(10, 0, 101, 0, ""),
            relative_call(10, 0, 1, -2, ""),
            relative_call(10, 0, 1, 201, ""),
            relative_call(10, 0, 100, 100, ""),
            relative_call(10, 0, 1, 0, "x1"),
        ] {
            assert!(resolve_relative_plan(&bad).is_err(), "expected rejection for {bad:?}");
        }
        let abort = AtomicBool::new(false);
        let path = std::env::temp_dir().join(format!("yomori-desktop-rel-{}-{}.log", std::process::id(), now_ms()));
        let log = Arc::new(AgentLog::for_test(path.clone()));
        let reply = execute(relative_call(0, 0, 0, 0, ""), &abort, &log);
        let _ = std::fs::remove_file(&path);
        assert!(matches!(reply, Frame::McpReply { ok: false, .. }));
    }

    #[test]
    fn relative_stream_builds_pure_relative_moves_buttons_wheel_and_release_all() {
        assert!(build_relative_stream_inputs(0, 0, 0, 0, 0, false).is_empty());

        let mixed = build_relative_stream_inputs(25_000, -25_000, REL_BTN_LEFT | REL_BTN_X1, REL_BTN_RIGHT | REL_BTN_X2, -120, false);
        assert_eq!(mixed.len(), 6);
        let unpack = |input: &NativeInput| {
            let mi = unsafe { input.u.mi };
            (input.input_type, mi.dx, mi.dy, mi.mouse_data, mi.dw_flags)
        };
        assert_eq!(unpack(&mixed[0]), (INPUT_MOUSE, REL_STREAM_MAX_DELTA, -REL_STREAM_MAX_DELTA, 0, MOUSE_MOVE));
        assert_eq!(unpack(&mixed[1]), (INPUT_MOUSE, 0, 0, 0, MOUSE_LEFT_DOWN));
        assert_eq!(unpack(&mixed[2]), (INPUT_MOUSE, 0, 0, XBUTTON1, MOUSE_XDOWN));
        assert_eq!(unpack(&mixed[3]), (INPUT_MOUSE, 0, 0, (-120i32) as u32, MOUSE_WHEEL));
        assert_eq!(unpack(&mixed[4]), (INPUT_MOUSE, 0, 0, 0, MOUSE_RIGHT_UP));
        assert_eq!(unpack(&mixed[5]), (INPUT_MOUSE, 0, 0, XBUTTON2, MOUSE_XUP));

        let released = build_relative_stream_inputs(99, 99, REL_BTN_LEFT, 0, 120, true);
        assert_eq!(released.len(), 5);
        assert_eq!(unpack(&released[0]), (INPUT_MOUSE, 0, 0, 0, MOUSE_LEFT_UP));
        assert_eq!(unpack(&released[1]), (INPUT_MOUSE, 0, 0, 0, MOUSE_RIGHT_UP));
        assert_eq!(unpack(&released[2]), (INPUT_MOUSE, 0, 0, 0, MOUSE_MIDDLE_UP));
        assert_eq!(unpack(&released[3]), (INPUT_MOUSE, 0, 0, XBUTTON1, MOUSE_XUP));
        assert_eq!(unpack(&released[4]), (INPUT_MOUSE, 0, 0, XBUTTON2, MOUSE_XUP));
    }
}
