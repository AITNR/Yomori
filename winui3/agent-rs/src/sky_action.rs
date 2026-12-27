//! Short, non-replayable gestures. No sleeps while holding the watchdog mutex.
use super::*;
use crate::wgc_capture::export::ticks;
use std::sync::Mutex;

fn keys(key: &str) -> Result<Vec<Held>, String> {
    let base = key.strip_prefix("shift+").unwrap_or(key);
    if !matches!(
        base,
        "up" | "down" | "left" | "right" | "space" | "escape" | "tab" | "backspace"
    ) && !(base.len() == 1 && base.as_bytes()[0].is_ascii_alphanumeric())
    {
        return Err("SKY_KEY".into());
    }
    Ok(desktop::parse_key_chord(key, 0, false)?
        .into_iter()
        .map(|(sc, ex)| Held::Key(sc, ex))
        .collect())
}

fn segments(dx: i32, dy: i32) -> Result<Vec<(i32, i32)>, String> {
    let span = dx.unsigned_abs().max(dy.unsigned_abs());
    if !(1..=240).contains(&span) {
        return Err("SKY_DELTA".into());
    }
    Ok(desktop::distribute_relative_steps(
        dx,
        dy,
        span.div_ceil(24) as usize,
    ))
}

pub(crate) fn run(
    state: &Mutex<InputState>,
    frames: &WindowFrames,
    input: &WindowInput,
    call: &CallParams,
    epoch: u64,
    observed: Option<u64>,
    received: Instant,
    cancelled: impl Fn() -> bool,
) -> Result<String, String> {
    let lease_id = input.lease_id.as_deref().ok_or("SKY_LEASE")?;
    let hold = call.hold_ms;
    if !(1..=300).contains(&hold) || !matches!(call.text.as_str(), "absolute" | "relative") {
        return Err("SKY_BUDGET".into());
    }
    let mut step = 0;
    let mut with_target =
        |dragging: bool,
         send: &mut dyn FnMut(&BoundWindow, &mut HeldInputs, i32, i32) -> Result<(), String>|
         -> Result<(), String> {
            let mut guard = state.lock().unwrap();
            guard.tick()?;
            if cancelled()
                || !guard.owns_lease(lease_id)
                || guard.click.is_some()
                || guard.last_release.is_some()
                || received.elapsed() >= Duration::from_millis(900)
            {
                return Err("SKY_STOP".into());
            }
            let target = guard.checked_target(frames, input, epoch, observed, false)?;
            let lease = guard.lease.as_mut().ok_or("SKY_LEASE")?;
            let own_shift = lease.held.0.contains(&Held::Key(0x2a, false));
            let (mode, x, y) = frames.sky_scene(target, dragging, own_shift)?;
            if mode != call.text
                || cancelled()
                || lease.expires <= Instant::now() + Duration::from_millis(400)
                || (step == 0 && !lease.held.0.is_empty())
            {
                return Err("SKY_MODE".into());
            }
            step += 1;
            send(target, &mut lease.held, x, y)
        };
    let pause = |ms: i32| std::thread::sleep(Duration::from_millis(ms as u64));
    let result = (|| -> Result<(), String> {
        match call.button.as_str() {
            "key" => {
                for key in keys(&call.key)? {
                    with_target(false, &mut |_, held, _, _| {
                        held.press(key, |k, up| send_logged(k, up, Held::dispatch))
                    })?;
                }
                pause(hold);
            }
            "relative" if call.text == "relative" => {
                let mut parts = segments(call.x, call.y)?.into_iter().peekable();
                while let Some((dx, dy)) = parts.next() {
                    with_target(false, &mut |_, _, _, _| desktop::window_relative(dx, dy))?;
                    if parts.peek().is_some() {
                        pause(12);
                    }
                }
            }
            "move" | "click" | "drag" | "wheel" if call.text == "absolute" => {
                let drag = call.button == "drag";
                let mut start = (0, 0);
                let mut end = (0, 0);
                with_target(false, &mut |target, _, x, y| {
                    let local = |a: i32, b: i32| -> Result<(i32, i32), String> {
                        let u = a.checked_sub(x).ok_or("SKY_POSITION")?;
                        let v = b.checked_sub(y).ok_or("SKY_POSITION")?;
                        target.click_position(u, v)?;
                        Ok((u, v))
                    };
                    start = local(call.x, call.y)?;
                    if drag {
                        end = local(call.end_x, call.end_y)?;
                    }
                    target.pointer(start.0, start.1, WindowPointer::Move)
                })?;
                pause(12);
                with_target(false, &mut |target, held, _, _| {
                    let (x, y) = start;
                    if target.click_position(x, y)? != Some([x, y]) {
                        return Err("SKY_POSITION".into());
                    }
                    match call.button.as_str() {
                        "move" => Ok(()),
                        "wheel" if matches!(call.delta, -1 | 1) => {
                            target.pointer(x, y, WindowPointer::Wheel(call.delta))
                        }
                        "click" | "drag" => held
                            .press(Held::Button(WindowButton::Left), |k, up| {
                                send_logged(k, up, Held::dispatch)
                            }),
                        _ => Err("SKY_ACTION".into()),
                    }
                })?;
                if drag {
                    for n in 1..=8 {
                        pause((hold / 8).max(4));
                        with_target(true, &mut |target, _, _, _| {
                            target.pointer(
                                start.0 + (end.0 - start.0) * n / 8,
                                start.1 + (end.1 - start.1) * n / 8,
                                WindowPointer::Move,
                            )
                        })?;
                    }
                } else if call.button == "click" {
                    pause(hold);
                }
            }
            _ => return Err("SKY_ACTION".into()),
        }
        Ok(())
    })();
    let mut guard = state.lock().unwrap();
    if guard.epoch != epoch || !guard.owns_lease(lease_id) {
        return Err("SKY_INTERRUPTED".into());
    }
    let lease = guard.lease.as_mut().ok_or("SKY_LEASE")?;
    let failures = lease.held.clear(Held::dispatch);
    if !failures.is_empty() {
        lease.releasing = true;
        return Err(RELEASE_PENDING.into());
    }
    result?;
    let floor = ticks()?;
    if cancelled() || received.elapsed() >= Duration::from_secs(1) {
        return Err("SKY_INTERRUPTED".into());
    }
    lease.target.verify()?;
    if call.button == "drag" {
        let (_, x, y) = frames.sky_scene(&lease.target, false, false)?;
        let end = [call.end_x - x, call.end_y - y];
        if lease.target.click_position(end[0], end[1])? != Some(end) {
            return Err("SKY_POSITION".into());
        }
    }
    let sequence = guard.sequence.checked_add(1).ok_or("SKY_SEQUENCE")?;
    guard.sequence = sequence;
    guard.last_move = None;
    guard.last_release = Some((sequence, floor));
    guard.release_gpu = frames.input_gpu.clone();
    crate::gpu_direct_capture::notify_input_activity();
    Ok(serde_json::json!({"clock":"qpc_100ns","input_sequence":sequence,"released_at_100ns":floor,"held":0,"dispatched":true}).to_string())
}

#[test]
fn bounded_gestures_and_no_system_shortcuts() {
    for key in [
        "ctrl+v",
        "alt+tab",
        "win+r",
        "shift+shift+w",
        "f8",
        "f9",
        "enter",
        "+",
    ] {
        assert!(keys(key).is_err());
    }
    assert_eq!(keys("shift+w").unwrap().len(), 2);
    assert!(segments(0, 0).is_err() && segments(i32::MIN, 0).is_err() && segments(0, 241).is_err());
    for (dx, dy) in [(-240, 100), (1, -2), (90, 5)] {
        let chunks = segments(dx, dy).unwrap();
        assert!(chunks.len() <= 10 && chunks.iter().all(|(x, y)| x.abs() <= 24 && y.abs() <= 24));
        assert_eq!(
            chunks.iter().fold((0, 0), |(a, b), (x, y)| (a + x, b + y)),
            (dx, dy)
        );
    }
}
