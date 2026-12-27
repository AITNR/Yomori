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

// Wire v3 is scoped to a supervised lease. The older host has no gesture field.
fn validate_gesture(
    g: &crate::proto::SkyGesture,
    kind: &str,
    hold: i32,
    delta: i32,
    start: [i32; 2],
    end: [i32; 2],
) -> Result<WindowButton, String> {
    let button = match g.button.as_str() {
        "left" => WindowButton::Left,
        "right" => WindowButton::Right,
        "middle" => WindowButton::Middle,
        _ => return Err("SKY_BUTTON".into()),
    };
    if !(1..=300).contains(&hold)
        || !(1..=5).contains(&g.count)
        || (g.count != 1 || g.shift) && kind != "click"
        || i32::from(g.count) * hold + (i32::from(g.count) - 1) * 45 > 500
        || (kind != "wheel" && (delta != 0 || g.wheel_x != 0))
        || (kind == "wheel" && (delta | g.wheel_x) == 0)
        || delta.unsigned_abs() > 2880
        || g.wheel_x.unsigned_abs() > 2880
        || (kind != "drag" && g.path.is_some())
        || !matches!(kind, "move" | "click" | "drag" | "wheel")
        || (matches!(kind, "move" | "wheel") && button != WindowButton::Left)
    {
        return Err("SKY_GESTURE".into());
    }
    if kind == "drag" {
        let path = g.path.as_ref().ok_or("SKY_PATH")?;
        if !(2..=12).contains(&path.len())
            || path.first() != Some(&start)
            || path.last() != Some(&end)
            || path.iter().all(|p| *p == start)
        {
            return Err("SKY_PATH".into());
        }
    }
    Ok(button)
}
fn local_point([px, py]: [i32; 2], x: i32, y: i32) -> Result<[i32; 2], String> {
    Ok([
        px.checked_sub(x).ok_or("SKY_POSITION")?,
        py.checked_sub(y).ok_or("SKY_POSITION")?,
    ])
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
    let gesture = input.sky_gesture.as_ref();
    let button = if let Some(g) = gesture {
        if call.text != "absolute" || input.control_source.is_none() {
            return Err("SKY_GESTURE_SCOPE".into());
        }
        validate_gesture(
            g,
            &call.button,
            hold,
            call.delta,
            [call.x, call.y],
            [call.end_x, call.end_y],
        )?
    } else {
        WindowButton::Left
    };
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
                let mut start = [0, 0];
                let mut points = Vec::new();
                with_target(false, &mut |target, _, x, y| {
                    let local = |p| -> Result<[i32; 2], String> {
                        let q = local_point(p, x, y)?;
                        target.click_position(q[0], q[1])?;
                        Ok(q)
                    };
                    if let Some(cursor) = gesture.and_then(|g| g.cursor) {
                        let expected = local(cursor)?;
                        if target.pointer_position() != Some(expected) {
                            return Err("SKY_CURSOR_CHANGED".into());
                        }
                    }
                    start = local([call.x, call.y])?;
                    if drag {
                        if let Some(path) = gesture.and_then(|g| g.path.as_ref()) {
                            for p in path {
                                points.push(local(*p)?);
                            }
                        } else {
                            points = vec![start, local([call.end_x, call.end_y])?];
                        }
                    }
                    target.pointer(start[0], start[1], WindowPointer::Move)
                })?;
                pause(12);
                let at_start = |target: &BoundWindow| -> Result<(), String> {
                    if target.click_position(start[0], start[1])? != Some(start) {
                        return Err("SKY_POSITION".into());
                    }
                    Ok(())
                };
                match call.button.as_str() {
                    "move" => with_target(false, &mut |t, _, _, _| at_start(t))?,
                    "wheel" => {
                        if let Some(g) = gesture {
                            for (value, horizontal) in [(call.delta, false), (g.wheel_x, true)] {
                                if value == 0 {
                                    continue;
                                }
                                with_target(false, &mut |target, _, _, _| {
                                    at_start(target)?;
                                    target.pointer(
                                        start[0],
                                        start[1],
                                        WindowPointer::SkyWheel(value, horizontal),
                                    )
                                })?;
                            }
                        } else if matches!(call.delta, -1 | 1) {
                            with_target(false, &mut |target, _, _, _| {
                                at_start(target)?;
                                target.pointer(start[0], start[1], WindowPointer::Wheel(call.delta))
                            })?;
                        } else {
                            return Err("SKY_ACTION".into());
                        }
                    }
                    "click" | "drag" => {
                        let count = gesture.map_or(1, |g| g.count);
                        let shift = gesture.is_some_and(|g| g.shift);
                        for n in 0..count {
                            if n > 0 {
                                pause(45);
                            }
                            if shift {
                                with_target(false, &mut |target, held, _, _| {
                                    at_start(target)?;
                                    held.press(Held::Key(0x2a, false), |k, up| {
                                        send_logged(k, up, Held::dispatch)
                                    })
                                })?;
                            }
                            with_target(false, &mut |target, held, _, _| {
                                at_start(target)?;
                                held.press(Held::Button(button), |k, up| {
                                    send_logged(k, up, Held::dispatch)
                                })
                            })?;
                            if drag {
                                let pieces = points.len() - 1;
                                let steps = 10usize.div_ceil(pieces) as i32;
                                let total = steps * pieces as i32;
                                for pair in points.windows(2) {
                                    let [sx, sy] = pair[0];
                                    let [ex, ey] = pair[1];
                                    for i in 1..=steps {
                                        pause((hold / total).max(1));
                                        with_target(true, &mut |target, _, _, _| {
                                            target.pointer(
                                                sx + (ex - sx) * i / steps,
                                                sy + (ey - sy) * i / steps,
                                                WindowPointer::Move,
                                            )
                                        })?;
                                    }
                                }
                            } else {
                                pause(hold);
                                // Always release on error via the outer cleanup, even if the target changed.
                                with_target(true, &mut |target, held, _, _| {
                                    at_start(target)?;
                                    held.release(Held::Button(button), |k, up| {
                                        send_logged(k, up, Held::dispatch)
                                    })?;
                                    if shift {
                                        held.release(Held::Key(0x2a, false), |k, up| {
                                            send_logged(k, up, Held::dispatch)
                                        })?;
                                    }
                                    Ok(())
                                })?;
                            }
                        }
                    }
                    _ => return Err("SKY_ACTION".into()),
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
        let end = local_point([call.end_x, call.end_y], x, y)?;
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

#[test]
fn supervised_v3_bounds_buttons_paths_and_raw_wheel() {
    let mut g = crate::proto::SkyGesture {
        button: "right".into(),
        count: 2,
        shift: false,
        wheel_x: 0,
        cursor: Some([100, 80]),
        path: None,
    };
    let validate = |g: &crate::proto::SkyGesture, k: &str, ms, dy| {
        validate_gesture(g, k, ms, dy, [100, 80], [120, 100])
    };
    assert_eq!(validate(&g, "click", 35, 0).unwrap(), WindowButton::Right);
    assert!(validate(&g, "click", 300, 0).is_err());
    g.count = 1;
    g.button = "middle".into();
    g.path = Some(vec![[100, 80], [110, 95], [120, 100]]);
    assert_eq!(validate(&g, "drag", 80, 0).unwrap(), WindowButton::Middle);
    assert!(validate(&g, "click", 35, 0).is_err());
    g.path = Some(vec![[100, 80]; 13]);
    assert!(validate(&g, "drag", 80, 0).is_err());
    g.path = None;
    g.button = "left".into();
    g.wheel_x = 120;
    assert!(validate(&g, "wheel", 50, -60).is_ok());
    assert!(validate(&g, "wheel", 50, i32::MIN).is_err());
    g.wheel_x = 0;
    assert!(validate(&g, "wheel", 50, 0).is_err());
    assert_eq!(local_point([100, 80], 30, 20).unwrap(), [70, 60]);
    assert!(local_point([i32::MIN, 0], 1, 0).is_err());
}
