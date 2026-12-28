//! One exclusive, renewable automation owner per agent. The capture worker only
//! resolves window lifetimes; waits never run on it or under the input mutex.
use super::*;
use crate::wgc_capture::export::ticks;
use crate::window_capture::shell_surface::{Gesture,Navigation};
use std::sync::atomic::{AtomicBool, Ordering};
use serde_json::{json, Value};
use std::sync::Mutex;
const LIMIT: Duration = Duration::from_secs(6);
type Check<T> = Result<T, &'static str>;
#[derive(Clone, Debug, PartialEq)]
enum Event {
    Down(Held),
    Up(Held),
    Move([i32; 2]),
    Hit([i32; 2]),
    Wheel([i32; 2], i32, bool),
    Relative(i32, i32),
    Text(char),
    Wait(u64),
}
#[derive(Default)]
struct Row {
    events: Vec<Event>,
    cost: u32,
}
struct Plan {
    rows: Vec<Row>,
    cursor: Option<[i32; 2]>,
    edit: Option<isize>,
}
#[derive(Clone, Copy)]
struct Geometry {
    origin: [i32; 2],
    size: [i32; 2],
    scale: [f64; 2],
    relative: bool,
}
impl Geometry {
    fn point(&self, c: &Value, base: Option<[i32; 2]>) -> Check<[i32; 2]> {
        let mut out = [0; 2];
        for (i, k) in ["x", "y"].iter().enumerate() {
            let v = &c[*k];
            let scale = self.scale[i];
            let n = if let Some(a) = v.as_i64() {
                if a < 0 || a > 65535 {
                    return Err("INPUT_POSITION");
                }
                ((a as f64 + 0.5) * scale).floor() as i64 - self.origin[i] as i64
            } else {
                let current = base.ok_or("INPUT_CURSOR")?[i] as i64;
                let delta = if v.is_null() {
                    0
                } else {
                    integer(&v["relative"])?
                };
                if delta.unsigned_abs() > 65535 {
                    return Err("INPUT_POSITION");
                }
                current + (delta as f64 * scale).round() as i64
            };
            if n < 0 || n >= self.size[i] as i64 {
                return Err("INPUT_POSITION");
            }
            out[i] = n as i32;
        }
        Ok(out)
    }
}
fn integer(v: &Value) -> Check<i32> {
    v.as_i64()
        .and_then(|x| i32::try_from(x).ok())
        .ok_or("INPUT_NUMBER")
}
fn legacy_sky_key(key: &str) -> bool {
    matches!(key, "up" | "down" | "left" | "right" | "escape" | "space" | "backspace" | "tab" | "shift")
        || (key.len() == 1 && key.as_bytes()[0].is_ascii_alphanumeric())
}
fn names(c: &Value, sky: bool) -> Check<Vec<Held>> {
    let a = c["keys"]
        .as_array()
        .filter(|a| (1..=4).contains(&a.len()))
        .ok_or("INPUT_KEYS")?;
    let mut keys = Vec::new();
    for v in a {
        let key = v.as_str().ok_or("INPUT_KEYS")?;
        if !legacy_sky_key(key)
            && !matches!(
                    key,
                    "enter"
                        | "home"
                        | "end"
                        | "delete"
                        | "insert"
                        | "pageup"
                        | "pagedown"
                        | "ctrl"
                        | "alt"
                        | "f1"
                        | "f2"
                        | "f3"
                        | "f4"
                        | "f5"
                        | "f6"
                        | "f7"
                        | "f10"
                        | "f11"
                        | "f12"
                )
        {
            return Err("INPUT_POLICY");
        }
        let chord = desktop::parse_key_chord(key, 0, false).map_err(|_| "INPUT_KEYS")?;
        let &[(sc, ex)] = chord.as_slice() else {
            return Err("INPUT_KEYS");
        };
        let held = Held::Key(sc, ex);
        if keys.contains(&held) {
            return Err("INPUT_KEYS");
        }
        keys.push(held);
    }
    // Ctrl/Alt are scoped chords, never standalone cross-message holds. Check
    // the normalized set regardless of alias or modifier order, then press modifiers first.
    if sky {
        let ctrl = keys.contains(&Held::Key(0x1d, false));
        let alt = keys.contains(&Held::Key(0x38, false));
        if ctrl || alt {
            let mut plain = a.iter().filter_map(Value::as_str).filter(|k| !matches!(*k, "ctrl" | "alt" | "shift"));
            let key = plain.next().ok_or("INPUT_POLICY")?;
            let edit = matches!(key, "a" | "f" | "z" | "y" | "b" | "i" | "u" | "left" | "right" | "up" | "down" | "home" | "end" | "backspace" | "delete");
            if ctrl == alt || plain.next().is_some() || c["type"] != "key" ||
                (ctrl && !edit) || (alt && !matches!(key, "left" | "right" | "up" | "down")) {
                return Err("INPUT_POLICY");
            }
            keys.sort_by_key(|k| !matches!(k, Held::Key(0x1d | 0x38 | 0x2a, false)));
        }
    }
    Ok(keys)
}
fn button(c: &Value) -> Check<Held> {
    Ok(Held::Button(match c["button"].as_str() {
        Some("left") => WindowButton::Left,
        Some("right") => WindowButton::Right,
        Some("middle") => WindowButton::Middle,
        _ => return Err("INPUT_BUTTON"),
    }))
}
fn millis(c: &Value, max: u64) -> Check<u64> {
    c["ms"]
        .as_u64()
        .filter(|n| (1..=max).contains(n))
        .ok_or("INPUT_DURATION")
}
fn keyboard_only(rows: &[Value]) -> bool {
    !rows.is_empty() && rows.iter().all(|c| matches!(c["type"].as_str(), Some("key" | "hold" | "release" | "text"))
        && c.get("button").is_none())
}

fn click_modifiers(values: &[Value], sky: bool) -> Check<Vec<Held>> {
    let mut result = Vec::new();
    for v in values {
        let sc = match v.as_str() {
            Some("shift") => 0x2a,
            Some("ctrl") if sky => 0x1d,
            Some("alt") if sky => 0x38,
            _ => return Err("INPUT_POLICY"),
        };
        let key = Held::Key(sc, false);
        if result.contains(&key) { return Err("INPUT_DUPLICATE_DOWN"); }
        result.push(key);
    }
    Ok(result)
}
fn plan(
    rows: &[Value],
    sky: bool,
    geo: Geometry,
    cursor: Option<[i32; 2]>,
    initial: &[Held],
    edit: Option<isize>,
) -> Check<Plan> {
    if rows.is_empty() || rows.len() > 64 {
        return Err("INPUT_COUNT");
    }
    let mut held = initial.to_vec();
    let mut result = Vec::new();
    let mut elapsed = 0u64;
    let mut held_since = 0;
    let mut pos = cursor;
    let mut original = false;
    let mut moved = false;
    for raw in rows {
        let c = if sky {
            raw.clone()
        } else {
            crate::input_commands::direct(raw).ok_or("INPUT_SCHEMA_CHANGED")?
        };
        let k = c["type"].as_str().ok_or("INPUT_SHAPE")?;
        let mut row = Row {
            cost: 1,
            ..Default::default()
        };
        let events = &mut row.events;
        match k {
            "wait" => {
                events.push(Event::Wait(millis(&c, 15000)?));
                row.cost = 0;
            }
            "text" if held.is_empty() && edit.is_some() => {
                if sky && rows.len() != 1 { return Err("INPUT_SHAPE"); }
                let text = c["text"].as_str().ok_or("INPUT_TEXT")?;
                if sky && !crate::input_commands::supervised_text(text) {
                    return Err("INPUT_TEXT");
                }
                for ch in text.chars() {
                    events.push(Event::Text(ch));
                }
            }
            "key" | "hold" => {
                let keys = names(&c, sky)?;
                for &key in &keys {
                    events.push(Event::Down(key));
                }
                if k == "key" || c.get("ms").is_some() {
                    events.push(Event::Wait(millis(&c, 6000)?));
                    for key in keys.into_iter().rev() {
                        events.push(Event::Up(key));
                    }
                }
            }
            "release" => {
                let keys = if c.get("keys").is_some() {
                    names(&c, sky)?
                } else if c.get("button").is_some() {
                    vec![button(&c)?]
                } else {
                    held.clone()
                };
                for key in keys.into_iter().rev() {
                    if held.contains(&key) {
                        events.push(Event::Up(key));
                    }
                }
                row.cost = 0;
            }
            "move_relative" => {
                let (dx, dy) = (integer(&c["dx"])?, integer(&c["dy"])?);
                let max = dx.unsigned_abs().max(dy.unsigned_abs());
                if sky && held.iter().any(|key| matches!(key, Held::Button(_))) {
                    return Err("INPUT_RELATIVE");
                }
                if max == 0 || max > if sky { 240 } else { 20000 } || (sky && !geo.relative) {
                    return Err("INPUT_RELATIVE");
                }
                let steps = max.div_ceil(24) as usize;
                for (i, (x, y)) in desktop::distribute_relative_steps(dx, dy, steps)
                    .into_iter()
                    .enumerate()
                {
                    if i != 0 {
                        events.push(Event::Wait(if sky { 10 } else { 2 }));
                    }
                    events.push(Event::Relative(x, y));
                }
                pos = None;
                moved = true;
            }
            "click" | "move" | "scroll" | "drag" | "button_hold" if !geo.relative => {
                let path = if k == "drag" {
                    Some(
                        c["points"]
                            .as_array()
                            .filter(|a| a.len() <= 12 && a.len() != 1)
                            .ok_or("INPUT_PATH")?,
                    )
                } else {
                    None
                };
                let first = path.and_then(|a| a.first()).unwrap_or(&c);
                if !moved && (!first["x"].is_number() || !first["y"].is_number()) {
                    original = true;
                }
                let p = geo.point(first, pos)?;
                pos = Some(p);
                moved = true;
                if first.get("x").is_some() || first.get("y").is_some() {
                    events.push(Event::Move(p));
                    events.push(Event::Wait(12));
                }
                events.push(Event::Hit(p));
                match k {
                    "move" => {}
                    "scroll" => {
                        let (dx, dy) = (integer(&c["dx"])?, integer(&c["dy"])?);
                        if (dx | dy) == 0 || dx.unsigned_abs().max(dy.unsigned_abs()) > 2880 {
                            return Err("INPUT_WHEEL");
                        }
                        for (n, h) in [(dy, false), (dx, true)] {
                            if n != 0 {
                                events.push(Event::Wheel(p, n, h));
                            }
                        }
                    }
                    "click" => {
                        let b = button(&c)?;
                        let count = c["count"]
                            .as_u64()
                            .filter(|n| (1..=5).contains(n))
                            .ok_or("INPUT_COUNT")?;
                        let mods = c["modifiers"].as_array().ok_or("INPUT_KEYS")?;
                        let mods = click_modifiers(mods, sky)?;
                        row.cost = count as u32;
                        for i in 0..count {
                            if i > 0 {
                                events.push(Event::Wait(45));
                            }
                            events.extend(mods.iter().copied().map(Event::Down));
                            events.push(Event::Hit(p));
                            events.push(Event::Down(b));
                            events.push(Event::Wait(millis(&c, 6000)?));
                            events.push(Event::Up(b));
                            events.extend(mods.iter().rev().copied().map(Event::Up));
                        }
                    }
                    "drag" => {
                        let b = button(&c)?;
                        events.push(Event::Down(b));
                        let points = path.unwrap();
                        if !points.is_empty() {
                            let duration = millis(&c, 6000)?;
                            let parts = points.len() - 1;
                            let steps = 10usize.div_ceil(parts);
                            let total = (steps * parts) as u64;
                            let mut n = 0;
                            for point in &points[1..] {
                                let old = pos.ok_or("INPUT_PATH")?;
                                let end = geo.point(point, pos)?;
                                for i in 1..=steps as i32 {
                                    n += 1;
                                    events.push(Event::Wait(
                                        duration * n / total - duration * (n - 1) / total,
                                    ));
                                    events.push(Event::Move([
                                        old[0] + (end[0] - old[0]) * i / steps as i32,
                                        old[1] + (end[1] - old[1]) * i / steps as i32,
                                    ]));
                                }
                                pos = Some(end);
                            }
                            events.push(Event::Up(b));
                            events.push(Event::Hit(pos.unwrap()));
                        }
                    }
                    _ => {
                        let b = button(&c)?;
                        events.push(Event::Down(b));
                        if c.get("ms").is_some() {
                            events.push(Event::Wait(millis(&c, 6000)?));
                            events.push(Event::Up(b));
                        }
                    }
                }
            }
            _ => return Err("INPUT_POLICY"),
        }
        for event in events.iter() {
            match event {
                Event::Down(key) => {
                    if held.is_empty() {
                        held_since = elapsed;
                    }
                    if held.len() >= 8 || held.contains(key) {
                        return Err("INPUT_DUPLICATE_DOWN");
                    }
                    if sky {
                        let shift = Held::Key(0x2a, false);
                        let clipboard = |k: &Held| matches!(k, Held::Key(0x52 | 0x53, true));
                        if (clipboard(key) && held.contains(&shift)) || (*key == shift && held.iter().any(clipboard)) {
                            return Err("INPUT_POLICY");
                        }
                    }
                    held.push(*key);
                }
                Event::Up(key) => {
                    let i = held.iter().position(|x| x == key).ok_or("INPUT_RELEASE")?;
                    held.remove(i);
                }
                Event::Wait(ms) => {
                    elapsed += ms;
                    if elapsed > 15000 || (!held.is_empty() && elapsed - held_since > 6000) {
                        return Err("INPUT_DURATION");
                    }
                }
                _ => {}
            }
        }
        result.push(row);
    }
    if !sky && !held.is_empty() {
        return Err("INPUT_RELEASE_REQUIRED");
    }
    Ok(Plan {
        rows: result,
        cursor: if original { cursor } else { None },
        edit,
    })
}

pub(super) struct Owner {
    id: String,
    scope: String,
    reference: String,
    expires: Instant,
    held_since: Option<Instant>,
    held: HeldInputs,
    target: Option<BoundWindow>,
    running: bool,
    point_job: bool,
    refused_read: Option<i32>,
    desktop_active: Option<Arc<AtomicBool>>,
    closing: bool,
    serial: i32,
}
impl Owner {
    fn sky(&self) -> bool {
        self.scope.starts_with("sky")
    }
    fn desktop(&self) -> bool {
        matches!(self.scope.as_str(), "desktop" | "sky-desktop" | "sky-desktop-r1" | "sky-desktop-r2" | "sky-monitor-r3" | "sky-monitor-r4")
    }
    fn detailed(&self) -> bool { matches!(self.scope.as_str(), "sky-r2" | "sky-desktop-r2" | "sky-monitor-r3" | "sky-monitor-r4") }
    fn monitor(&self) -> bool {self.scope=="sky-monitor-r3" || self.navigation()}
    fn navigation(&self) -> bool {self.scope=="sky-monitor-r4"}
    fn shift(&self) -> bool {
        self.held.0.contains(&Held::Key(0x2a, false))
    }
    fn modifiers(&self) -> (bool, bool, bool) {
        (
            self.shift(),
            self.held.0.contains(&Held::Key(0x1d, false)),
            self.held.0.contains(&Held::Key(0x38, false)),
        )
    }
    fn dragging(&self) -> bool {
        self.held.0.iter().any(|h| matches!(h, Held::Button(_)))
    }
    fn expired(&self, now: Instant) -> bool {
        self.closing
            || now >= self.expires
            || self.desktop_active.as_ref().is_some_and(|active|!active.load(Ordering::Acquire))
            || self
                .held_since
                .is_some_and(|t| now.saturating_duration_since(t) >= LIMIT)
    }
    fn clear(&mut self) -> Result<(), String> {
        if !self.held.clear(Held::dispatch).is_empty() {
            self.closing = true;
            return Err(RELEASE_PENDING.into());
        }
        self.held_since = None;
        Ok(())
    }
}
pub(crate) struct Job {
    gesture: Option<Gesture>,
    shell_v2: bool,
    navigation: Option<Navigation>,
    screen: Option<crate::window_capture::shell_surface::Scene>,
    id: String,
    serial: i32,
    plan: Plan,
    target: BoundWindow,
    sky: bool,
    relative: bool,
    budget: Duration,
}
impl InputState {
    pub(crate) fn streaming_source(&self,key:&str)->bool {
        self.automation.as_ref().is_some_and(|o|o.sky() && o.reference==key && !o.expired(Instant::now()))
    }
    pub(crate) fn can_reopen_capture(&self)->bool {
        self.lease.is_none() && self.click.is_none() && self.automation.as_ref().is_none_or(|o|o.sky() && !o.running && o.held.0.is_empty() && !o.expired(Instant::now()))
    }
    pub(crate) fn automation_busy(&self) -> bool {
        self.automation.is_some()
    }
    pub(crate) fn offer_desktop(&mut self,ticket:Option<(String,std::sync::Weak<AtomicBool>)>) {self.desk_ticket=ticket;}
    pub(crate) fn open_automation(
        &mut self,
        key: &str,
        button: &str,
        text: &str,
    ) -> Result<String, String> {
        if self.blocks_legacy()
            || self.click.is_some()
            || key.len() != 32
            || !key.bytes().all(|b| b.is_ascii_hexdigit())
            || !matches!(button, "window" | "desktop" | "sky" | "sky-desktop" | "sky-r1" | "sky-desktop-r1" | "sky-r2" | "sky-desktop-r2" | "sky-monitor-r3" | "sky-monitor-r4")
            || (button == "desktop") != text.is_empty()
            || text.len() > 128
        {
            return Err("INPUT_BUSY".into());
        }
        if matches!(button,"sky-monitor-r3"|"sky-monitor-r4")!=text.starts_with("sky3:") {return Err("INPUT_SOURCE".into());}
        let desktop_active=if matches!(button,"sky-monitor-r3"|"sky-monitor-r4") {
            let flag=self.desk_ticket.as_ref().filter(|(source,_)|source==text).and_then(|(_,flag)|flag.upgrade()).ok_or("INPUT_SOURCE")?;
            self.desk_ticket=None;
            if flag.swap(true,Ordering::AcqRel){return Err("INPUT_BUSY".into());}
            Some(flag)
        }else{None};
        self.automation = Some(Owner {
            desktop_active,
            id: key.to_owned(),
            scope: button.to_owned(),
            reference: text.to_owned(),
            expires: Instant::now() + LEASE_TERM,
            held_since: None,
            held: HeldInputs::default(),
            target: None,
            running: false,
            point_job: false,
            refused_read: None,
            closing: false,
            serial: 0,
        });
        Ok("unified_input_v1".into())
    }
    pub(crate) fn pulse_automation(&mut self, id: &str) -> Result<(), String> {
        let owner = self
            .automation
            .as_mut()
            .filter(|o| o.id == id && !o.expired(Instant::now()))
            .ok_or("INPUT_RETIRED")?;
        owner.expires = Instant::now() + LEASE_TERM;
        Ok(())
    }
    pub(crate) fn stop_automation(&mut self, id: Option<&str>) -> Result<(), String> {
        if let Some(owner) = self.automation.as_mut() {
            if id.is_some_and(|i| i != owner.id) {
                return Err("INPUT_OWNER_CHANGED".into());
            }
            owner.closing = true;
            if let Some(active)=&owner.desktop_active{active.store(false,Ordering::Release);}
            owner.clear()?;
            self.automation = None;
        }
        Ok(())
    }
    pub(super) fn watch_automation(&mut self) -> Result<(), String> {
        if self.automation.as_ref().is_some_and(|o| {
            o.expired(Instant::now())
                || (!o.held.0.is_empty() && !(o.running && o.point_job)
                    && o.target
                        .as_ref()
                        .is_none_or(|t| t.verify().is_err() || !t.sky_focus_safe()))
        }) {
            self.stop_automation(None)?;
        }
        Ok(())
    }
    pub(super) fn desk_modifiers(&self,src:&str)->Result<(bool,bool,bool),String>{
        match self.automation.as_ref(){
            None=>Ok((false,false,false)), // preview is read-only
            Some(o) if o.monitor() && o.reference==src && !o.expired(Instant::now())=>Ok(o.modifiers()),
            _=>Err("INPUT_SOURCE".into()),
        }
    }
    pub(super) fn automation_modifiers(
        &self,
        t: &BoundWindow,
        source: Option<&str>,
    ) -> Result<(bool, (bool, bool, bool)), String> {
        let Some(o) = self.automation.as_ref() else {
            return Ok((false, (false, false, false)));
        };
        if !o.sky()
            || source != Some(o.reference.as_str())
            || o.expired(Instant::now())
            || ((!o.held.0.is_empty() || o.running) && o.target.as_ref() != Some(t))
        {
            return Err("INPUT_TARGET".into());
        }
        Ok((o.dragging(), o.modifiers()))
    }
    // Called under the input mutex on the capture worker. Only a new, unstarted
    // serial without outstanding buttons may receive a zero-delivery proof.
    pub(crate) fn zero_candidate(&self, key: &str, serial: i32) -> bool {
        self.automation.as_ref().is_some_and(|o| {
            matches!(o.scope.as_str(), "sky-r1" | "sky-desktop-r1" | "sky-r2" | "sky-desktop-r2" | "sky-monitor-r3" | "sky-monitor-r4") && o.id == key
                && o.serial.checked_add(1) == Some(serial) && !o.running && o.held.0.is_empty()
                && o.held_since.is_none() && !o.expired(Instant::now())
        })
    }
    pub(crate) fn consume_expired(&mut self, key: &str, serial: i32) -> bool {
        if !self.zero_candidate(key, serial) { return false; }
        if let Some(o) = self.automation.as_mut() {
            o.serial = serial;
            return true;
        }
        false
    }
    pub(crate) fn rejected_before_job(&self, key: &str, serial: i32, error: &str) -> Option<i64> {
        let o = self.automation.as_ref()?;
        if !matches!(o.scope.as_str(), "sky-r1" | "sky-desktop-r1" | "sky-r2" | "sky-desktop-r2" | "sky-monitor-r3" | "sky-monitor-r4") || o.id != key || o.serial != serial
            || o.running || !o.held.0.is_empty() || o.held_since.is_some() || o.expired(Instant::now()) {
            return None;
        }
        Some(match error {
            "INPUT_STALE_FRAME" => 1,
            "INPUT_SOURCE" => 2,
            "INPUT_MODE" => 3,
            "INPUT_CURSOR" => 4,
            "INPUT_POSITION" | "INPUT_RELATIVE" => 5,
            "INPUT_DURATION" => 6,
            "INPUT_POLICY" | "INPUT_KEYS" | "INPUT_RELEASE_REQUIRED" | "INPUT_DUPLICATE_DOWN"
            | "INPUT_WHEEL" | "INPUT_SHAPE" | "INPUT_PATH" | "INPUT_COUNT" => 7,
            "INPUT_RETIRED" | "INPUT_SCHEMA_CHANGED" => return None,
            _ => 8, // target, foreground or other preflight fault: stop, never retry
        })
    }
    // Owned by the same serial MCP worker as the next screen read. No texture
    // has been touched and no input was attempted for this serial.
    pub(crate) fn remember_zero(&mut self,id:&str,serial:i32,reason:i64) {
        if let Some(o)=self.automation.as_mut().filter(|o|o.navigation() && o.id==id && o.serial==serial &&
            !o.running && o.held.0.is_empty() && o.held_since.is_none() && matches!(reason,3..=7)) {
            o.refused_read=Some(serial);
        }
    }
    pub(crate) fn take_zero_read(&mut self,source:&str,serial:i32)->bool {
        let Some(o)=self.automation.as_mut() else {return false;};
        if !o.navigation() || o.reference!=source || o.running || o.expired(Instant::now()) ||
           !o.held.0.is_empty() || o.held_since.is_some() || serial<=0 || o.serial!=serial {return false;}
        o.refused_read.take()==Some(serial)
    }
    pub(crate) fn prepare_automation(
        &mut self,
        frames: &mut WindowFrames,
        c: &CallParams,
    ) -> Result<Job, String> {
        self.watch_automation()?;
        let o = self
            .automation
            .as_mut()
            .filter(|o| o.id == c.key && !o.running && o.serial.checked_add(1) == Some(c.delta))
            .ok_or("INPUT_RETIRED")?;
        o.serial = c.delta;
        o.refused_read=None;
        let source = if o.sky() { "sky" } else { &o.scope };
        let scene = if o.monitor() {Some(frames.desk_scene(&o.reference,&c.button,None)?)} else {None};
        let target = if let Some(s)=&scene {s.target().clone()} else {frames.automation_target(source, &o.reference, &c.button)?};
        if o.target.as_ref().is_some_and(|t| t != &target) && (!o.held.0.is_empty() || !o.desktop())
        {
            return Err("INPUT_TARGET".into());
        }
        // A release-all is tied to the same verified target and owner. It cannot
        // create a down event, move the pointer, or acquire another user's keys.
        if o.sky() && !o.held.0.is_empty() && c.text == r#"[{"type":"release"}]"#
            && (1..=16000).contains(&c.hold_ms) && o.target.as_ref() == Some(&target) {
            target.verify()?;
            if !target.sky_focus_safe() { return Err("INPUT_TARGET".into()); }
            let events = o.held.0.iter().copied().rev().map(Event::Up).collect();
            let plan = Plan { rows: vec![Row { events, cost: 0 }], cursor: None, edit: None };
            o.running = true;
            return Ok(Job { shell_v2:false,screen:None,gesture:None,navigation:None, id: o.id.clone(), serial: o.serial, plan, target, sky: true,
                relative: false, budget: Duration::from_millis(c.hold_ms as u64) });
        }
        if c.text.len() > 65536 { return Err("INPUT_COUNT".into()); }
        let rows: Vec<Value> = serde_json::from_str(&c.text).map_err(|_| "INPUT_SHAPE")?;
        if o.sky() && !o.detailed() && rows.iter().any(|row| {
            let keys = row["keys"].as_array().into_iter().flatten().filter_map(Value::as_str);
            let mods = row["modifiers"].as_array().into_iter().flatten().filter_map(Value::as_str);
            row["type"] == "text" || keys.chain(mods).any(|key| !legacy_sky_key(key))
        }) { return Err("INPUT_POLICY".into()); }
        let keyboard = o.detailed() && keyboard_only(&rows);
        let screen_point = scene.as_ref().filter(|_| rows.len()==1 && matches!(rows[0]["type"].as_str(),Some("move"|"click")) && o.held.0.is_empty());
        let navigation=if let Some(s)=scene.as_ref().filter(|s| !s.application() && keyboard) {
            if !o.navigation() || rows.len()!=1 || !o.held.0.is_empty() {return Err("INPUT_POLICY".into());}
            Some(s.navigation(&rows[0],&o.id,o.serial)?)
        }else{None};
        if let Some(s)=&scene {
            if s.size()!=(c.end_x,c.end_y) || (screen_point.is_none() && !s.application() && navigation.is_none()) || (s.searching() && !o.navigation()) ||
                (rows.len()>1 && !keyboard) {return Err("INPUT_POLICY".into());}
        }
        let (mode, x, y, w, h) = if keyboard {
            if navigation.is_none() {WindowFrames::verify_keyboard_target(&target, o.desktop(), o.modifiers())?;}
            ("keyboard", 0, 0, c.end_x, c.end_y)
        } else if let Some(s)=screen_point {
            if WindowFrames::desktop_mode(s,o.modifiers())?!="absolute" {return Err("INPUT_MODE".into());}
            ("absolute",0,0,c.end_x,c.end_y)
        } else {
            WindowFrames::automation_geometry(&target, o.desktop(), o.dragging(), o.modifiers())?
        };
        let mut scale = [1.0; 2];
        if o.sky() {
            if mode == "unknown"
                || !(64..=1280).contains(&c.width)
                || !(64..=1280).contains(&c.height)
                || c.end_x <= 0
                || c.end_y <= 0
                || c.end_x > 8192
                || c.end_y > 8192
            {
                return Err("INPUT_MODE".into());
            }
            scale = [
                c.end_x as f64 / c.width as f64,
                c.end_y as f64 / c.height as f64,
            ];
        }
        let cursor = if keyboard { None } else if let Some(s)=screen_point {s.cursor()} else {
            target.pointer_position().filter(|[a, b]| target.click_position(*a, *b).ok() == Some(Some([*a, *b])))
        };
        let edit = if navigation.is_none() && rows.iter().any(|v| v["type"] == "text") {
            if o.detailed() { Some(target.edit_target(true).ok_or("INPUT_FOCUS")?) } else { target.safe_edit() }
        } else {
            None
        };
        let geo = Geometry {
            origin: [x, y],
            size: [w, h],
            scale,
            relative: mode == "relative",
        };
        let plan = if navigation.as_ref().is_some_and(Navigation::opens_start) {
            Plan {rows:vec![Row{events:vec![Event::Down(Held::Key(0x5b,true))],cost:1}],cursor:None,edit:None}
        }else if navigation.as_ref().is_some_and(Navigation::query) {
            let events=rows[0]["text"].as_str().ok_or("INPUT_TEXT")?.chars().map(Event::Text).collect();
            Plan {rows:vec![Row{events,cost:1}],cursor:None,edit:None}
        }else{plan(&rows, o.sky(), geo, cursor, &o.held.0, edit)?};
        if o.sky()
            && (c.x != i32::from(geo.relative)
                || plan.rows.iter().map(|r| r.cost).sum::<u32>() > c.y.max(0) as u32)
        {
            return Err("INPUT_POLICY".into());
        }
        let gesture=if let Some(s)=screen_point {
            let point=plan.rows[0].events.iter().find_map(|e|match e {Event::Hit(p)=>Some(*p),_=>None}).ok_or("INPUT_POSITION")?;
            let click=rows[0]["type"]=="click";
            let g=frames.desk_gesture(s.clone(),point,click,plan.rows[0].cost,&o.id,o.serial)?;
            if click && (g.shell() || g.crossing()) && (rows[0]["button"]!="left" ||
                !rows[0]["modifiers"].as_array().is_some_and(Vec::is_empty) || rows[0]["ms"].as_u64().unwrap_or(6000)>500) {return Err("INPUT_POLICY".into());}
            Some(g)
        }else{
            // Keep the original client-only preflight for window, drag, wheel and held input.
            for e in plan.rows.iter().flat_map(|r| r.events.iter()) {
                if let Event::Hit(p) | Event::Move(p) = e {target.click_position(p[0], p[1])?;}
            }
            None
        };
        if !(1..=16000).contains(&c.hold_ms) {
            return Err("INPUT_DURATION".into());
        }
        let budget = Duration::from_millis(c.hold_ms as u64);
        let delay: u64 = plan
            .rows
            .iter()
            .flat_map(|r| r.events.iter())
            .map(|e| if let Event::Wait(n) = e { *n } else { 0 })
            .sum();
        if delay > c.hold_ms as u64 {
            return Err("INPUT_DURATION".into());
        }
        o.running = true;
        o.point_job=gesture.is_some() || navigation.is_some();
        o.target = Some(target.clone());
        Ok(Job {
            screen: scene,
            shell_v2:o.navigation(),
            navigation,
            gesture,
            id: o.id.clone(),
            serial: o.serial,
            plan,
            target,
            sky: o.sky(),
            relative: geo.relative,
            budget,
        })
    }
}
fn apply(o: &mut Owner, t: &BoundWindow, e: &Event, edit: Option<isize>) -> Result<(), String> {
    match *e {
        Event::Down(k) => {
            if o.held.0.is_empty() {
                o.held_since = Some(Instant::now());
            }
            o.held
                .press(k, |k, up| send_logged(k, up, Held::dispatch))?;
        }
        Event::Up(k) => {
            o.held
                .release(k, |k, up| send_logged(k, up, Held::dispatch))?;
            if o.held.0.is_empty() {
                o.held_since = None;
            }
        }
        Event::Move([x, y]) => t.pointer(x, y, WindowPointer::Move)?,
        Event::Hit([x, y]) => {
            if t.click_position(x, y)? != Some([x, y]) {
                return Err("INPUT_CURSOR".into());
            }
        }
        Event::Wheel([x, y], n, h) => t.pointer(x, y, WindowPointer::SkyWheel(n, h))?,
        Event::Relative(x, y) => desktop::window_relative(x, y)?,
        Event::Text(ch) => {
            if edit.is_none() || t.edit_target(o.detailed()) != edit {
                return Err("INPUT_FOCUS".into());
            }
            desktop::window_character(ch)?;
        }
        Event::Wait(_) => unreachable!(),
    }
    Ok(())
}
fn failure_code(error: &str) -> u8 {
    match error {
        "INPUT_MODE" | "INPUT_CURSOR" | "SKY_CURSOR_UNSAFE" => 1,
        "INPUT_FOCUS" | "SKY_FOCUS" | "INPUT_MODIFIERS" | "SKY_FOREGROUND_UNSAFE" => 2,
        "INPUT_INTERRUPTED" | "INPUT_RETIRED" => 3,
        "INPUT_BUDGET" => 4,
        "INPUT_SEND" => 5,
        _ => 6,
    }
}
impl Job {
    pub(crate) fn supervised(&self) -> bool { self.sky }
    pub(crate) fn run(
        self,
        state: &Mutex<InputState>,
        cancel: impl Fn() -> bool,
    ) -> Result<String, String> {
        let started = Instant::now();
        let mut first = None;
        let mut gesture=self.gesture;
        let mut navigation=self.navigation;
        let mut sent = 0;
        let mut statuses = Vec::new();
        let mut cursor = self.plan.cursor;
        let mut failure = None;
        let mut modifier_changed = None::<Instant>;
        for row in &self.plan.rows {
            if failure.is_some() {
                statuses.push("skipped");
                continue;
            }
            // Whether the failing row reached a potentially effectful API. Never
            // infer zero delivery from a failed call, even if held keys are now clear.
            let mut attempted = false;
            let executed = (|| -> Result<(), String> {
                if let Some(g)=&mut gesture {g.inspect(false,self.shell_v2)?;}
                for e in &row.events {
                    if let Some(g)=&mut gesture {
                        if matches!(e,Event::Down(Held::Button(_))) {g.inspect(true,self.shell_v2)?;}
                    }
                    if matches!(e,Event::Down(_)|Event::Text(_)) {
                        if let Some(n)=&mut navigation {n.inspect()?;}
                    }
                    let wait = if let Event::Wait(ms) = *e {
                        Some(Instant::now() + Duration::from_millis(ms))
                    } else {
                        None
                    };
                    loop {
                        if cancel() { return Err("INPUT_INTERRUPTED".into()); }
                        if started.elapsed() >= self.budget { return Err("INPUT_BUDGET".into()); }
                        let mut guard = state.lock().unwrap();
                        let o = guard
                            .automation
                            .as_mut()
                            .filter(|o| {
                                o.id == self.id
                                    && o.serial == self.serial
                                    && o.running
                                    && !o.expired(Instant::now())
                            })
                            .ok_or("INPUT_RETIRED")?;
                        if let Some(until) = wait {
                            drop(guard);
                            let left = until.saturating_duration_since(Instant::now());
                            if left.is_zero() {
                                break;
                            }
                            std::thread::sleep(left.min(Duration::from_millis(10)));
                            continue;
                        }
                        // SendInput may return just before asynchronous state catches up. Only
                        // wait following our own modifier edge, never retry a submission.
                        if let Some(edge) = modifier_changed {
                            if !matches!(e, Event::Up(_)) && !WindowFrames::modifiers_current(o.modifiers()) {
                                if edge.elapsed() >= Duration::from_millis(30) { return Err("INPUT_MODIFIERS".into()); }
                                drop(guard);
                                std::thread::sleep(Duration::from_millis(1));
                                continue;
                            }
                        }
                        if !matches!(e,Event::Up(_)) {
                            if let Some(s)=self.screen.as_ref(){s.generation_current()?;}
                        }
                        if let Some(n)=navigation.as_ref().filter(|_|!matches!(e,Event::Up(_))) {
                            if started.elapsed()>=self.budget || cancel(){return Err("INPUT_INTERRUPTED".into());}
                            n.verify()?;
                        } else if let Some(g)=gesture.as_ref().filter(|_|!matches!(e,Event::Up(_))) {
                            g.check(!matches!(e,Event::Move(_)))?;
                            if !WindowFrames::modifiers_current(o.modifiers()) {return Err("INPUT_MODIFIERS".into());}
                            if let Some(p)=cursor.take(){if !g.cursor_matches(p){return Err("INPUT_CURSOR".into());}}
                        } else if self.sky && o.detailed() && matches!(e, Event::Down(Held::Key(..)) | Event::Text(_)) {
                            WindowFrames::verify_keyboard_target(&self.target, o.desktop(), o.modifiers())?;
                        } else if !matches!(e, Event::Up(_)) {
                            let (mode, _, _, _, _) = WindowFrames::automation_geometry(
                                &self.target,
                                o.desktop(),
                                o.dragging(),
                                o.modifiers(),
                            )?;
                            if self.sky
                                && (mode == "unknown" || (mode == "relative") != self.relative)
                            {
                                return Err("INPUT_MODE".into());
                            }
                            if let Some(point) = cursor.take() {
                                if self.target.pointer_position() != Some(point) {
                                    return Err("INPUT_CURSOR".into());
                                }
                            }
                        }
                        if cancel() || o.expired(Instant::now()) {
                            return Err("INPUT_INTERRUPTED".into());
                        }
                        if gesture.is_some() && matches!(e,Event::Hit(_)){break;}
                        if let Some(g)=&gesture {
                            if started.elapsed()>=self.budget {return Err("INPUT_BUDGET".into());}
                            if matches!(e,Event::Down(Held::Button(_))){g.arm()?;}
                        }
                        first.get_or_insert(started.elapsed().as_micros() as u64);
                        if !matches!(e, Event::Hit(_)) { attempted = true; }
                        if let Some(n)=&navigation {
                            if n.opens_start() {
                                if let Err(failure)=desktop::shell_start_tap(){
                                    if failure.sent==1 {o.held.0.push(Held::Key(0x5b,true));}
                                    return Err("INPUT_SEND".into());
                                }
                                break;
                            }
                            if let Event::Text(ch)=e {
                                desktop::window_character(*ch).map_err(|_|"INPUT_SEND")?;
                                break;
                            }
                        }
                        if let (Some(g),Event::Move(p))=(&gesture,e){
                            if *p!=g.point(){return Err("INPUT_POSITION".into());}
                            desktop::window_pointer(p[0],p[1],WindowPointer::Move).map_err(|_|"INPUT_SEND")?;
                            break;
                        }
                        apply(o, &self.target, e, self.plan.edit).map_err(|err| match e {
                            Event::Down(_) | Event::Up(_) => "INPUT_SEND".to_owned(),
                            Event::Text(_) if err != "INPUT_FOCUS" => "INPUT_SEND".to_owned(),
                            _ => err,
                        })?;
                        if self.sky && o.detailed() && matches!(e,
                            Event::Down(Held::Key(0x1d | 0x38 | 0x2a, false)) | Event::Up(Held::Key(0x1d | 0x38 | 0x2a, false))) {
                            modifier_changed = Some(Instant::now());
                        }
                        break;
                    }
                }
                Ok(())
            })();
            if let Err(error) = executed {
                failure = Some((failure_code(&error), attempted));
                statuses.push("interrupted");
            } else {
                sent += row.cost;
                statuses.push("succeeded");
            }
        }
        let mut guard = state.lock().unwrap();
        let o = guard
            .automation
            .as_mut()
            .filter(|o| o.id == self.id && o.serial == self.serial && o.running)
            .ok_or("INPUT_RETIRED")?;
        if !o.sky() || failure.is_some() || cancel() || o.expired(Instant::now()) {
            o.clear()?;
        }
        o.running = false;
        o.point_job=false;
        if cancel() || o.expired(Instant::now()) {
            return Err("INPUT_RETIRED".into());
        }
        if failure.is_none() {if let Some(n)=&navigation {n.released();}}
        let floor = ticks()?;
        crate::gpu_direct_capture::notify_input_activity();
        let mut report = json!({"serial":self.serial,"statuses":statuses,"dispatched":sent,"held":o.held.0.len(),"ticks":floor,"first_us":first,"elapsed_us":started.elapsed().as_micros() as u64});
        if o.detailed() {
            let (reason, attempted) = failure.unwrap_or((0, false));
            report["reason"] = json!(reason);
            report["attempted"] = json!(attempted);
        }
        if o.monitor() {report["handoff"]=json!(failure.is_none() && (gesture.as_ref().is_some_and(Gesture::crossing) || navigation.as_ref().is_some_and(Navigation::crossing)));}
        Ok(report.to_string())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn geo() -> Geometry {
        Geometry {
            origin: [0, 0],
            size: [1920, 1080],
            scale: [1.0, 1.0],
            relative: false,
        }
    }
    fn trace(p: &Plan) -> (Vec<(u64, Held, bool)>, u64) {
        let mut held = HeldInputs::default();
        let mut now = 0;
        let mut events = vec![];
        for e in p.rows.iter().flat_map(|r| r.events.iter()) {
            let record = |k, up| {
                events.push((now, k, up));
                Ok(())
            };
            match *e {
                Event::Down(k) => held.press(k, record).unwrap(),
                Event::Up(k) => held.release(k, record).unwrap(),
                Event::Wait(ms) => now += ms,
                _ => {}
            }
        }
        assert!(held.0.is_empty());
        (events, now)
    }
    #[test]
    fn relative_motion_keeps_keyboard_hold_but_never_drags() {
        let mut g = geo();
        g.relative = true;
        g.scale = [1.5, 1.5];
        let rows = [json!({"type":"move_relative","dx":-73,"dy":41})];
        let key = Held::Key(0x11, false);
        let p = plan(&rows, true, g, None, &[key], None).unwrap();
        let mut total = (0, 0);
        for e in &p.rows[0].events {
            match *e {
                Event::Relative(x, y) => {
                    assert!(x.abs() <= 24 && y.abs() <= 24);
                    total.0 += x;
                    total.1 += y;
                }
                Event::Wait(10) => {}
                _ => panic!("unexpected input edge"),
            }
        }
        assert_eq!(total, (-73, 41));
        assert_eq!(p.rows[0].cost, 1);
        let button = Held::Button(WindowButton::Left);
        assert!(plan(&rows, true, g, None, &[button], None).is_err());
        assert!(plan(&rows, true, geo(), None, &[], None).is_err());
        assert!(plan(&[json!({"type":"move_relative","dx":241,"dy":0})], true, g, None, &[], None).is_err());
        let release = plan(&[json!({"type":"release"})], true, g, None, &[key], None).unwrap();
        assert_eq!(release.rows[0].events, vec![Event::Up(key)]);
    }

    #[test]
    fn paired_mcp_and_sky_share_one_timeline() {
        let input = [
            json!({"type":"hold","keys":["w","d"]}),
            json!({"type":"wait","ms":500}),
            json!({"type":"release"}),
            json!({"type":"press","keys":["shift","w"],"ms":2000}),
        ];
        let sky: Vec<_> = input
            .iter()
            .map(|v| crate::input_commands::normalize(v, crate::input_commands::kind(v).unwrap()))
            .collect();
        let a = plan(&input, false, geo(), None, &[], None).unwrap();
        let b = plan(&sky, true, geo(), None, &[], None).unwrap();
        let (events, elapsed) = trace(&a);
        assert_eq!((events.clone(), elapsed), trace(&b));
        assert_eq!(elapsed, 2500);
        assert_eq!(events.len(), 8);
        assert_eq!(events[0], (0, Held::Key(0x11, false), false));
        assert_eq!(events[2], (500, Held::Key(0x20, false), true));
        assert_eq!(events[7], (2500, Held::Key(0x2a, false), true));
        assert!(plan(&input[..1], false, geo(), None, &[], None).is_err());
        assert!(plan(&sky[..1], true, geo(), None, &[], None).is_ok());
        let held = [Held::Key(0x11, false), Held::Key(0x20, false)];
        let released = plan(&sky[2..3], true, geo(), None, &held, None).unwrap();
        assert_eq!(
            released.rows[0].events,
            vec![Event::Up(held[1]), Event::Up(held[0])]
        );
        let quick = plan(
            &[
                json!({"type":"press","keys":["w"],"ms":10}),
                json!({"type":"press","keys":["d"],"ms":10}),
            ],
            false,
            geo(),
            None,
            &[],
            None,
        )
        .unwrap();
        assert_eq!(trace(&quick).1, 20); // independent of a 100 ms video interval
    }
    #[test]
    fn queued_expiry_consumes_only_the_current_unstarted_serial() {
        let key = "d".repeat(32);
        let mut state = InputState::default();
        state.open_automation(&key, "sky-r1", "source").unwrap();
        assert!(!state.consume_expired("another", 1));
        assert!(state.consume_expired(&key, 1));
        assert!(!state.consume_expired(&key, 1));
        assert!(state.zero_candidate(&key, 2));
        state.automation.as_mut().unwrap().running = true;
        assert!(!state.consume_expired(&key, 2));
    }
    #[test]
    fn zero_delivery_requires_new_serial_same_owner_and_no_held_state() {
        let mut state = InputState::default();
        let key = "c".repeat(32);
        state.open_automation(&key, "sky-desktop-r1", "source").unwrap();
        assert!(state.automation.as_ref().unwrap().desktop());
        assert!(state.zero_candidate(&key, 1));
        assert!(!state.zero_candidate("wrong", 1) && !state.zero_candidate(&key, 2));
        assert_eq!(state.rejected_before_job(&key, 1, "INPUT_SOURCE"), None);
        state.automation.as_mut().unwrap().serial = 1;
        assert!(!state.zero_candidate(&key, 1));
        assert_eq!(state.rejected_before_job(&key, 1, "INPUT_SOURCE"), Some(2));
        assert_eq!(state.rejected_before_job(&key, 1, "INPUT_STALE_FRAME"), Some(1));
        assert_eq!(state.rejected_before_job(&key, 1, "INPUT_TARGET"), Some(8));
        state.automation.as_mut().unwrap().running = true;
        assert_eq!(state.rejected_before_job(&key, 1, "INPUT_SOURCE"), None);
        state.automation.as_mut().unwrap().running = false;
        state.automation.as_mut().unwrap().held_since = Some(Instant::now());
        assert!(!state.zero_candidate(&key, 2));
        assert_eq!(state.rejected_before_job(&key, 1, "INPUT_SOURCE"), None);
        state.stop_automation(Some(&key)).unwrap();
        state.open_automation(&key, "desktop", "").unwrap();
        assert!(!state.zero_candidate(&key, 1));
    }
    #[test]
    fn keyboard_and_text_do_not_need_pointer_mode() {
        let key = json!({"type":"key","keys":["7"],"ms":50});
        let rows = [key.clone(), key.clone()];
        assert!(keyboard_only(&rows));
        assert!(!keyboard_only(&[key.clone(), json!({"type":"click"})]));
        let (events, elapsed) = trace(&plan(&rows, true, geo(), None, &[], None).unwrap());
        assert_eq!(elapsed, 100);
        assert_eq!(events.iter().map(|(_,_,up)| *up).collect::<Vec<_>>(), vec![false,true,false,true]);
        assert_eq!(events[0].1, events[2].1);
        assert_eq!(trace(&plan(&[key], true, geo(), None, &[], None).unwrap()).0.len(),2);
        let text = json!({"type":"text","text":"77中文"});
        assert!(keyboard_only(std::slice::from_ref(&text)));
        let p = plan(std::slice::from_ref(&text), true, geo(), None, &[], Some(1)).unwrap();
        assert_eq!(p.rows[0].events, "77中文".chars().map(Event::Text).collect::<Vec<_>>());
        assert_eq!(p.rows[0].cost,1);
        assert!(plan(std::slice::from_ref(&text), true, geo(), None, &[], None).is_err());
        assert!(plan(&[text],true,geo(),None,&[Held::Key(0x2a,false)],Some(1)).is_err());
    }

    #[test]
    fn scoped_edit_chords_release_in_reverse() {
        for v in [json!({"type":"key","key":"return"}),json!({"type":"key","key":"control+a"}),
            json!({"type":"hotkey","keys":["z","ctrl"]}),json!({"type":"key","key":"alt+left"}),
            json!({"type":"click","x":10,"y":2,"modifiers":["ctrl","shift"]})] {
            let cmd=crate::input_commands::normalize(&v,crate::input_commands::kind(&v).unwrap());
            let (events,_)=trace(&plan(&[cmd],true,geo(),None,&[],None).unwrap());
            let down:Vec<_>=events.iter().filter(|e|!e.2).map(|e|e.1).collect();
            let up:Vec<_>=events.iter().rev().filter(|e|e.2).map(|e|e.1).collect();
            assert!(!down.is_empty());assert_eq!(down,up);
        }
        for v in [json!({"type":"key","key":"alt+tab"}),json!({"type":"key","key":"win+r"}),
            json!({"type":"hold","key":"ctrl"}),json!({"type":"key","keys":["7","7"]}),
            json!({"type":"key","key":"ctrl+v"}),json!({"type":"key","key":"f8"})] {
            let cmd=crate::input_commands::normalize(&v,crate::input_commands::kind(&v).unwrap());
            assert!(plan(&[cmd],true,geo(),None,&[],None).is_err());
        }
        for key in ["insert", "delete"] {
            let row = json!({"type":"key","keys":[key],"ms":50});
            assert!(plan(&[row],true,geo(),None,&[Held::Key(0x2a,false)],None).is_err());
            let chord = json!({"type":"key","keys":[key,"shift"],"ms":50});
            assert!(plan(&[chord],true,geo(),None,&[],None).is_err());
        }
        assert!(click_modifiers(&[json!("ctrl")],false).is_err());
        assert!(click_modifiers(&[json!("shift"),json!("shift")],true).is_err());
    }

    #[test]
    fn report_preserves_prefix_and_skips_rest_on_budget_expiry() {
        let id = "e".repeat(32);
        let mut state = InputState::default();
        state.open_automation(&id, "sky-r2", "source").unwrap();
        let owner = state.automation.as_mut().unwrap();
        owner.serial = 1;
        owner.running = true;
        let state = Mutex::new(state);
        // No native events: the synthetic empty row completes before the second
        // row encounters a zero budget. The third row must not be started.
        let job = Job { shell_v2:false,screen:None,gesture:None,navigation:None,id, serial: 1, target: BoundWindow::fixture(), sky: true, relative: false,
            budget: Duration::ZERO, plan: Plan { cursor: None, edit: None, rows: vec![
                Row { cost: 1, events: vec![] },
                Row { cost: 1, events: vec![Event::Wait(1)] },
                Row { cost: 1, events: vec![Event::Wait(1)] },
            ] } };
        let raw = job.run(&state, || false).unwrap();
        let report: Value = serde_json::from_str(&raw).unwrap();
        assert_eq!(report["statuses"], json!(["succeeded", "interrupted", "skipped"]));
        assert_eq!(report["dispatched"], 1);
        assert_eq!(report["reason"], 4);
        assert_eq!(report["attempted"], false);
        assert_eq!(report["held"], 0);
        assert!(report["ticks"].as_i64().unwrap() > 0);
    }

    #[test]
    fn screen_coordinates_do_not_subtract_foreground_client_offset(){
        let screen=Geometry{origin:[0,0],size:[1920,1080],scale:[1.5,1.5],relative:false};
        let last=json!({"x":1279,"y":719});
        assert_eq!(screen.point(&last,None).unwrap(),[1919,1079]);
        assert!(screen.point(&json!({"x":1280,"y":719}),None).is_err());
        assert!(screen.point(&json!({}),None).is_err());
        let client=Geometry{origin:[20,30],size:[900,700],..screen};
        assert!(client.point(&last,None).is_err());
    }
    #[test]
    fn zero_refresh_is_consumed_only_by_the_current_monitor_serial(){
        let mut state=InputState::default(); let key="b".repeat(32);let token="sky3:source";
        let alive=Arc::new(AtomicBool::new(false));
        state.offer_desktop(Some((token.into(),Arc::downgrade(&alive))));
        state.open_automation(&key,"sky-monitor-r4",token).unwrap();
        state.automation.as_mut().unwrap().serial=2;
        for reason in [1,2,8,9] {state.remember_zero(&key,2,reason);assert!(!state.take_zero_read(token,2));}
        state.remember_zero(&key,2,7);
        assert!(!state.take_zero_read("other",2) && !state.take_zero_read(token,1));
        assert!(state.take_zero_read(token,2));assert!(!state.take_zero_read(token,2));
        state.remember_zero(&key,2,4);state.automation.as_mut().unwrap().running=true;
        assert!(!state.take_zero_read(token,2));
        state.stop_automation(Some(&key)).unwrap();assert!(!state.take_zero_read(token,2));
        let legacy=Arc::new(AtomicBool::new(false));
        state.offer_desktop(Some((token.into(),Arc::downgrade(&legacy))));
        state.open_automation(&key,"sky-monitor-r3",token).unwrap();
        state.automation.as_mut().unwrap().serial=2;state.remember_zero(&key,2,7);
        assert!(!state.take_zero_read(token,2));
    }
    #[test]
    fn desktop_grant_is_single_use_and_not_a_window_token(){
        let mut state=InputState::default();let key="d".repeat(32);let token="sky3:source";
        let alive=Arc::new(AtomicBool::new(false));
        assert!(state.open_automation(&key,"sky-monitor-r3",token).is_err());
        state.offer_desktop(Some((token.into(),Arc::downgrade(&alive))));
        assert!(state.open_automation(&key,"sky-desktop-r2",token).is_err());
        assert!(state.open_automation(&key,"sky-monitor-r3","source").is_err());
        state.open_automation(&key,"sky-monitor-r3",token).unwrap();
        assert!(alive.load(Ordering::Acquire) && state.zero_candidate(&key,1));
        state.stop_automation(Some(&key)).unwrap();
        assert!(!alive.load(Ordering::Acquire));
        assert!(state.open_automation(&key,"sky-monitor-r3",token).is_err());
    }

    #[test]
    fn detailed_owner_and_zero_receipt_are_negotiated() {
        let mut state = InputState::default();
        let key = "a".repeat(32);
        for scope in ["sky-r2","sky-desktop-r2"] {
            state.open_automation(&key,scope,"source").unwrap();
            let o=state.automation.as_ref().unwrap();assert!(o.sky() && o.detailed());
            assert_eq!(o.desktop(),scope=="sky-desktop-r2");assert!(state.zero_candidate(&key,1));
            state.stop_automation(Some(&key)).unwrap();
        }
        assert_eq!(failure_code("INPUT_MODE"),1);assert_eq!(failure_code("INPUT_FOCUS"),2);
        assert_eq!(failure_code("INPUT_BUDGET"),4);assert_eq!(failure_code("INPUT_SEND"),5);
    }

    #[test]
    fn preflight_and_owner_fences() {
        let bad = [
            json!({"type":"click","x":1,"y":2}),
            json!({"type":"move","x":1920,"y":1}),
        ];
        assert!(plan(&bad, false, geo(), None, &[], None).is_err());
        for v in [
            json!({"type":"press","keys":["f8"]}),
            json!({"type":"wait","ms":15001}),
            json!({"type":"text","text":"x"}),
            json!({"type":"press","keys":["w"],"ms":6001}),
        ] {
            assert!(plan(&[v], false, geo(), None, &[], None).is_err());
        }
        assert!(plan(
            &[json!({"type":"key","keys":["ctrl","v"],"ms":50})],
            true,
            geo(),
            None,
            &[],
            None
        )
        .is_err());
        let mouse = plan(
            &[
                json!({"type":"scroll","dy":120}),
                json!({"type":"drag","points":[{"x":10,"y":20},{"x":80,"y":40}]}),
            ],
            false,
            geo(),
            Some([20, 30]),
            &[],
            None,
        )
        .unwrap();
        assert!(mouse.rows[0]
            .events
            .contains(&Event::Wheel([20, 30], 120, false)));
        assert_eq!(trace(&mouse).0.len(), 2);
        let mut state = InputState::default();
        let a = "a".repeat(32);
        let b = "b".repeat(32);
        state.open_automation(&a, "desktop", "").unwrap();
        assert!(state.blocks_legacy());
        assert!(state.open_automation(&b, "desktop", "").is_err());
        assert!(state.stop_automation(Some(&b)).is_err());
        assert!(state.pulse_automation(&b).is_err());
        state.automation.as_mut().unwrap().expires = Instant::now();
        assert!(state.pulse_automation(&a).is_err());
        state.watch_automation().unwrap();
        assert!(state.recovery_clear());
        state.open_automation(&b, "sky", "source").unwrap();
        state.automation.as_mut().unwrap().held_since = Some(Instant::now() - LIMIT);
        state.watch_automation().unwrap();
        assert!(state.recovery_clear());
    }
}
