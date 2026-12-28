// MARYCOMPLEX/OpenDive @ a5ab2084ee5e2ef029bcac5bb662a683be9431a6 (MIT)
// Copyright (c) 2026 MARYCOMPLEX. See third_party/opendive/{LICENSE,NOTICE}.
#![allow(dead_code, unsafe_op_in_unsafe_fn)]
//! Safe Rust wrapper around the official SkydiveRTC.dll WebRTC engine.

use std::ffi::{CStr, CString, c_char, c_void};
use std::os::windows::ffi::OsStrExt;
use std::path::Path;
use std::ptr;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use tokio::sync::mpsc;

type Cb1 = unsafe extern "C" fn(*mut c_void, bool);
type Cb2 = unsafe extern "C" fn(*mut c_void);
type Cb3 = unsafe extern "C" fn(*mut c_void, *const u8, usize);
type Cb4 = unsafe extern "C" fn(*mut c_void);
type Cb5 = unsafe extern "C" fn(*mut c_void, bool);
type StatCb = unsafe extern "C" fn(*mut c_void, *const u8);

type FnGenCert = unsafe extern "C" fn(*mut u8, usize, *mut u8, usize) -> bool;
type FnCreateV5 = unsafe extern "C" fn(
    i32,
    *const c_char,
    Cb1,
    Cb2,
    Cb3,
    Cb4,
    Cb5,
    *mut c_void,
    *const c_char,
    *const c_char,
    *const c_char,
) -> *mut c_void;
type FnOffer = unsafe extern "C" fn(*mut c_void, *mut u8, usize) -> i32;
type FnAnswer = unsafe extern "C" fn(*mut c_void, *const c_char) -> bool;
type FnConfigureVideo = unsafe extern "C" fn(*mut c_void, i32, i32) -> bool;
type FnVideo =
    unsafe extern "C" fn(*mut c_void, *const u8, usize, *const u8, usize, i32, i32, bool);
type FnSendV2 = unsafe extern "C" fn(*mut c_void, *const u8, usize, bool) -> bool;
type FnTakeKeyframe = unsafe extern "C" fn(*mut c_void) -> bool;
type FnAudioReady = unsafe extern "C" fn(*mut c_void) -> bool;
type FnAudioV2 = unsafe extern "C" fn(*mut c_void, *const i16, usize) -> bool;
type FnStatisticsV4 = unsafe extern "C" fn(*mut c_void, StatCb, *mut c_void);
type FnDestroy = unsafe extern "C" fn(*mut c_void);

#[derive(Clone, Copy, Debug, Default)]
pub struct RtcStats {
    pub generation: u32,
    pub sampled_at: u64,
    pub reset: bool,
    pub bytes_sent: u64,
    pub frames_sent: u64,
    pub rtt_ms: f64,
    pub packets_sent: u64,
}

#[derive(Debug)]
pub enum RtcEvent {
    DataMessage(String, u64),
    DataChannelClosed,
}

pub struct RtcShared {
    pub gather_done: AtomicBool,
    pub dc_open: AtomicBool,
    pub pc_connected: AtomicBool,
    pub closed: AtomicBool,
    pub stats: Mutex<RtcStats>,
    stats_pending: AtomicBool,
    tx: Mutex<Option<mpsc::Sender<RtcEvent>>>,
}

impl RtcShared {
    fn new(tx: mpsc::Sender<RtcEvent>) -> Self {
        Self {
            gather_done: AtomicBool::new(false),
            dc_open: AtomicBool::new(false),
            pc_connected: AtomicBool::new(false),
            closed: AtomicBool::new(false),
            stats: Mutex::new(RtcStats::default()),
            stats_pending: AtomicBool::new(false),
            tx: Mutex::new(Some(tx)),
        }
    }

    fn emit(&self, ev: RtcEvent) {
        if let Ok(guard) = self.tx.lock() {
            if let Some(tx) = guard.as_ref() {
                if tx.try_send(ev).is_err() {
                    self.closed.store(true, Ordering::SeqCst);
                }
            }
        }
    }
}

unsafe extern "C" fn on_cb1(ctx: *mut c_void, flag: bool) {
    if ctx.is_null() {
        return;
    }
    let shared = &*(ctx as *const RtcShared);
    if flag {
        shared.dc_open.store(true, Ordering::SeqCst);
    } else {
        shared.gather_done.store(true, Ordering::SeqCst);
    }
}

unsafe extern "C" fn on_cb2(_ctx: *mut c_void) {}

unsafe extern "C" fn on_cb3(ctx: *mut c_void, ptr: *const u8, len: usize) {
    if ctx.is_null() {
        return;
    }
    let shared = &*(ctx as *const RtcShared);
    if ptr.is_null() || len == 0 || len > 65536 {
        shared.closed.store(true, Ordering::SeqCst);
        shared.emit(RtcEvent::DataChannelClosed);
        return;
    }
    let received = super::wire::tick();
    let slice = std::slice::from_raw_parts(ptr, len);
    let Ok(text) = String::from_utf8(slice.to_vec()) else {
        shared.emit(RtcEvent::DataChannelClosed);
        return;
    };
    shared.emit(RtcEvent::DataMessage(text, received));
}

unsafe extern "C" fn on_cb4(_ctx: *mut c_void) {}

unsafe extern "C" fn on_cb5(ctx: *mut c_void, connected: bool) {
    if ctx.is_null() {
        return;
    }
    let shared = &*(ctx as *const RtcShared);
    // Initial disconnected notifications are not a loss. After the first real
    // connection, even a transient loss invalidates the entire authorization.
    if shared.pc_connected.swap(connected, Ordering::SeqCst) && !connected {
        shared.closed.store(true, Ordering::Release);
        shared.emit(RtcEvent::DataChannelClosed);
    }
}

unsafe extern "C" fn on_stats(ctx: *mut c_void, ptr: *const u8) {
    if ctx.is_null() {
        return;
    }
    let shared = &*(ctx as *const RtcShared);
    if !shared.stats_pending.load(Ordering::Acquire) {
        return;
    }
    if ptr.is_null() || shared.closed.load(Ordering::Acquire) {
        shared.stats_pending.store(false, Ordering::Release);
        return;
    }
    // Only the first 11 words of the pinned v4 layout are needed.
    let b = std::slice::from_raw_parts(ptr, 11 * 8);
    let u64_at = |idx: usize| -> u64 {
        let off = idx * 8;
        u64::from_le_bytes(b[off..off + 8].try_into().unwrap_or([0; 8]))
    };
    let f64_at = |idx: usize| -> f64 {
        let off = idx * 8;
        f64::from_le_bytes(b[off..off + 8].try_into().unwrap_or([0; 8]))
    };
    if let Ok(mut out) = shared.stats.try_lock() {
        if out.generation != 0
            && (u64_at(1) < out.bytes_sent
                || u64_at(5) < out.frames_sent
                || u64_at(10) < out.packets_sent)
        {
            out.reset = true;
        }
        out.sampled_at = super::wire::tick();
        out.generation = out.generation.saturating_add(1);
        out.bytes_sent = u64_at(1);
        out.frames_sent = u64_at(5);
        out.rtt_ms = f64_at(3);
        out.packets_sent = u64_at(10);
    }
    shared.stats_pending.store(false, Ordering::Release);
}

#[test]
fn asynchronous_stats_distinguish_missing_zero_reset_and_late() {
    let (tx, _) = mpsc::channel(1);
    let state = RtcShared::new(tx);
    let ctx = &state as *const _ as *mut c_void;
    let mut words = [0u64; 18];
    assert_eq!(state.stats.lock().unwrap().generation, 0);
    for n in [0u64, 42, 1] {
        state.stats_pending.store(true, Ordering::Release);
        words[1] = n * 1024;
        words[5] = n;
        words[10] = 2 * n;
        unsafe { on_stats(ctx, words.as_ptr().cast()) };
        assert_eq!(state.stats.lock().unwrap().frames_sent, n);
        assert!(!state.stats_pending.load(Ordering::Acquire));
    }
    state.closed.store(true, Ordering::Release);
    state.stats_pending.store(true, Ordering::Release);
    unsafe { on_stats(ctx, words.as_ptr().cast()) };
    let last = state.stats.lock().unwrap();
    assert_eq!(last.generation, 3);
    assert!(last.reset);
}

pub struct RtcPeer {
    _lib: Library,
    handle: *mut c_void,
    shared: Arc<RtcShared>,
    ctx_raw: *mut c_void,
    fn_offer: FnOffer,
    fn_answer: FnAnswer,
    fn_configure_video: FnConfigureVideo,
    fn_video: FnVideo,
    fn_send_v2: FnSendV2,
    fn_take_keyframe: FnTakeKeyframe,
    fn_audio_ready: FnAudioReady,
    fn_audio_v2: FnAudioV2,
    fn_statistics_v4: FnStatisticsV4,
    fn_destroy: FnDestroy,
    call_lock: Mutex<()>,
}

unsafe impl Send for RtcPeer {}
unsafe impl Sync for RtcPeer {}

impl RtcPeer {
    pub fn new(dll_path: &Path) -> Result<(Self, mpsc::Receiver<RtcEvent>), String> {
        unsafe {
            let lib = Library::open(dll_path)?;
            let fn_gen_cert: FnGenCert = load_sym(&lib, b"skydive_rtc_generate_certificate\0")?;
            let fn_create_v5: FnCreateV5 = load_sym(&lib, b"skydive_rtc_create_v5\0")?;
            let fn_offer: FnOffer = load_sym(&lib, b"skydive_rtc_offer\0")?;
            let fn_answer: FnAnswer = load_sym(&lib, b"skydive_rtc_answer\0")?;
            let fn_configure_video: FnConfigureVideo =
                load_sym(&lib, b"skydive_rtc_configure_video\0")?;
            let fn_video: FnVideo = load_sym(&lib, b"skydive_rtc_video\0")?;
            let fn_send_v2: FnSendV2 = load_sym(&lib, b"skydive_rtc_send_v2\0")?;
            let fn_take_keyframe: FnTakeKeyframe =
                load_sym(&lib, b"skydive_rtc_take_keyframe_request\0")?;
            let fn_audio_ready: FnAudioReady = load_sym(&lib, b"skydive_rtc_audio_ready\0")?;
            let fn_audio_v2: FnAudioV2 = load_sym(&lib, b"skydive_rtc_audio_v2\0")?;
            let fn_statistics_v4: FnStatisticsV4 = load_sym(&lib, b"skydive_rtc_statistics_v4\0")?;
            let fn_destroy: FnDestroy = load_sym(&lib, b"skydive_rtc_destroy\0")?;

            let mut cert = vec![0u8; 4096];
            let mut key = vec![0u8; 4096];
            if !fn_gen_cert(cert.as_mut_ptr(), cert.len(), key.as_mut_ptr(), key.len()) {
                return Err("skydive_rtc_generate_certificate failed".to_string());
            }
            let cert_c = CStr::from_bytes_until_nul(&cert).map_err(|_| "certificate")?;
            let key_c = CStr::from_bytes_until_nul(&key).map_err(|_| "key")?;
            let empty_c = CString::new("").unwrap();

            let (tx, rx) = mpsc::channel(32);
            let shared = Arc::new(RtcShared::new(tx));
            let ctx_raw = Arc::into_raw(shared.clone()) as *mut c_void;

            let handle = fn_create_v5(
                0,
                empty_c.as_ptr(),
                on_cb1,
                on_cb2,
                on_cb3,
                on_cb4,
                on_cb5,
                ctx_raw,
                cert_c.as_ptr(),
                key_c.as_ptr(),
                ptr::null(),
            );
            key.fill(0);
            if handle.is_null() {
                drop(Arc::from_raw(ctx_raw as *const RtcShared));
                return Err("skydive_rtc_create_v5 returned null".to_string());
            }

            Ok((
                Self {
                    _lib: lib,
                    handle,
                    shared,
                    ctx_raw,
                    fn_offer,
                    fn_answer,
                    fn_configure_video,
                    fn_video,
                    fn_send_v2,
                    fn_take_keyframe,
                    fn_audio_ready,
                    fn_audio_v2,
                    fn_statistics_v4,
                    fn_destroy,
                    call_lock: Mutex::new(()),
                },
                rx,
            ))
        }
    }

    pub fn shared(&self) -> &Arc<RtcShared> {
        &self.shared
    }

    pub fn offer_sdp(&self) -> Result<String, String> {
        let _g = self.call_lock.lock().unwrap();
        let mut buf = vec![0u8; 65536];
        let n = unsafe { (self.fn_offer)(self.handle, buf.as_mut_ptr(), buf.len()) };
        if n <= 0 || n as usize > buf.len() {
            return Err("skydive_rtc_offer failed to produce SDP".to_string());
        }
        let end = buf.iter().position(|&b| b == 0).unwrap_or(n as usize);
        Ok(String::from_utf8_lossy(&buf[..end]).into_owned())
    }

    pub fn set_answer_sdp(&self, sdp: &str) -> Result<(), String> {
        let _g = self.call_lock.lock().unwrap();
        let c = CString::new(sdp).map_err(|e| format!("Invalid answer SDP: {}", e))?;
        let ok = unsafe { (self.fn_answer)(self.handle, c.as_ptr()) };
        if !ok {
            return Err("skydive_rtc_answer rejected remote SDP".to_string());
        }
        Ok(())
    }

    pub fn configure_video(&self, width: i32, height: i32) -> bool {
        let _g = self.call_lock.lock().unwrap();
        unsafe { (self.fn_configure_video)(self.handle, width, height) }
    }

    pub fn push_video(&self, hdr: &[u8], body: &[u8], width: i32, height: i32, is_keyframe: bool) {
        let _g = self.call_lock.lock().unwrap();
        unsafe {
            (self.fn_video)(
                self.handle,
                hdr.as_ptr(),
                hdr.len(),
                body.as_ptr(),
                body.len(),
                width,
                height,
                is_keyframe,
            );
        }
    }

    pub fn take_keyframe_request(&self) -> bool {
        let _g = self.call_lock.lock().unwrap();
        unsafe { (self.fn_take_keyframe)(self.handle) }
    }

    pub fn audio_ready(&self) -> bool {
        let _g = self.call_lock.lock().unwrap();
        unsafe { (self.fn_audio_ready)(self.handle) }
    }

    /// Push 48 kHz mono 16-bit signed PCM samples.
    /// Verified against SkydiveRTC.dll!skydive_rtc_audio_v2 (0x18089ffa0) and Skydive.exe (0x1407e4d22):
    /// arg3 is `num_samples` (int16 sample count, NOT bytes!), MUST be a multiple of 960 samples
    /// (20 ms = 1920 bytes) in range 960..=9600 (20 ms..=200 ms).
    pub fn push_audio_pcm16_48k_mono(&self, samples: &[i16]) -> bool {
        if !is_valid_audio_sample_count(samples.len()) {
            return false;
        }
        let _g = self.call_lock.lock().unwrap();
        unsafe { (self.fn_audio_v2)(self.handle, samples.as_ptr(), samples.len()) }
    }

    pub fn send_json(&self, text: &str) -> bool {
        let _g = self.call_lock.lock().unwrap();
        let b = text.as_bytes();
        unsafe { (self.fn_send_v2)(self.handle, b.as_ptr(), b.len(), false) }
    }

    /// Triggers an asynchronous WebRTC statistics snapshot (delivered on the RTC thread into `RtcShared::stats`).
    pub fn request_stats(&self) {
        let _g = self.call_lock.lock().unwrap();
        if self.handle.is_null()
            || self.ctx_raw.is_null()
            || self.shared.closed.load(Ordering::Acquire)
            || self.shared.stats_pending.swap(true, Ordering::AcqRel)
        {
            return;
        }
        unsafe {
            (self.fn_statistics_v4)(self.handle, on_stats, self.ctx_raw);
        }
    }

    pub fn stats(&self) -> RtcStats {
        self.shared.stats.lock().map(|g| *g).unwrap_or_default()
    }
}

impl Drop for RtcPeer {
    fn drop(&mut self) {
        self.shared.closed.store(true, Ordering::Release);
        if let Ok(mut g) = self.shared.tx.lock() {
            g.take();
        }
        let _g = self.call_lock.lock().ok();
        if !self.handle.is_null() {
            unsafe {
                (self.fn_destroy)(self.handle);
            }
            self.handle = ptr::null_mut();
        }
        if !self.ctx_raw.is_null() {
            // A final callback reference remains valid until this one-shot process exits.
            self.ctx_raw = ptr::null_mut();
        }
    }
}

pub fn is_valid_audio_sample_count(num_samples: usize) -> bool {
    (960..=9600).contains(&num_samples) && num_samples.is_multiple_of(960)
}

// One peer per restricted process. The controller resolves the installed package;
// never search PATH, current directory or environment-provided DLL directories.
struct Library(*mut c_void);
#[link(name = "kernel32")]
unsafe extern "system" {
    fn LoadLibraryExW(path: *const u16, file: *mut c_void, flags: u32) -> *mut c_void;
    fn GetProcAddress(module: *mut c_void, name: *const u8) -> *mut c_void;
}
impl Library {
    fn open(path: &Path) -> Result<Self, String> {
        let mut parts = path.components().rev();
        for component in ["SkydiveRTC.dll", "skydive", "resources", "app"] {
            if parts.next().is_none_or(|p| p.as_os_str() != component) {
                return Err("path".into());
            }
        }
        let name = parts
            .next()
            .and_then(|p| p.as_os_str().to_str())
            .ok_or("package")?;
        if !path.is_absolute()
            || !name.starts_with("OpenAI.Codex_")
            || !name.ends_with("_x64__2p2nqsd0c76g0")
            || parts.next().is_none_or(|p| p.as_os_str() != "WindowsApps")
        {
            return Err("package".into());
        }
        let mut wide: Vec<u16> = path.as_os_str().encode_wide().collect();
        if wide.contains(&0) {
            return Err("path".into());
        }
        wide.push(0);
        let handle = unsafe { LoadLibraryExW(wide.as_ptr(), ptr::null_mut(), 0x900) };
        if handle.is_null() {
            return Err("load".into());
        }
        // Keep the DLL mapped for the lifetime of the job, including late native callbacks.
        Ok(Self(handle))
    }
}
unsafe fn load_sym<T: Copy>(lib: &Library, name: &[u8]) -> Result<T, String> {
    let ptr = unsafe { GetProcAddress(lib.0, name.as_ptr()) };
    if ptr.is_null() || std::mem::size_of::<T>() != std::mem::size_of_val(&ptr) {
        return Err("export".into());
    }
    Ok(unsafe { std::mem::transmute_copy(&ptr) })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn disconnect_fences_video_even_without_data_messages() {
        let (tx, mut rx) = mpsc::channel(2);
        let state = RtcShared::new(tx);
        let ctx = std::ptr::from_ref(&state).cast_mut().cast();
        unsafe {
            on_cb5(ctx, false);
            on_cb5(ctx, true);
        }
        assert!(!state.closed.load(Ordering::Acquire));
        unsafe {
            on_cb5(ctx, false);
        }
        assert!(state.closed.load(Ordering::Acquire));
        assert!(matches!(rx.try_recv(), Ok(RtcEvent::DataChannelClosed)));
    }

    #[test]
    fn test_audio_v2_sample_count_abi() {
        assert!(!is_valid_audio_sample_count(0));
        assert!(!is_valid_audio_sample_count(480)); // 10ms rejected by DLL (% 960 != 0)
        assert!(is_valid_audio_sample_count(960)); // 20ms @ 48kHz mono = 960 i16 samples (1920 bytes)
        assert!(is_valid_audio_sample_count(1920)); // 40ms @ 48kHz mono = 1920 i16 samples (3840 bytes)
        assert!(is_valid_audio_sample_count(9600)); // 200ms max
        assert!(!is_valid_audio_sample_count(10560));
    }
}
