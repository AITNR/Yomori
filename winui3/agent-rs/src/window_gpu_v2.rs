use super::*;
impl WindowFrames {
    pub(crate) fn sync_window_epoch(&mut self, epoch: u64) {
        if self.epoch != epoch {
            self.selection.clear_references();
            self.pick = None;
            self.sources.clear();
            self.monitor_stream = None;
            self.desktop_readers.clear();
            self.sky_confirmation = None;
            self.epoch = epoch;
        }
    }
    pub(crate) fn gpu_v2(
        &mut self,
        c: &desktop::CallParams,
        exe: &str,
        epoch: u64,
        videos: (&video::Sources, u64),
        leased: bool,
        owns: bool,
        timing: Option<&mut wgc_capture::export::CaptureTimes>,
        current: impl Fn(i64) -> bool,
    ) -> Result<Frame, String> {
        let _dpi = PhysicalPixels::enter()?;
        let began = Instant::now();
        let info = c.op == "gpu_v2_info";
        let bound = info && c.button == "sky-bound-window-v1";
        if bound && leased { return Err("SKY_SOURCE".into()); }
        let origin = if bound && c.text.len() != 32 {
            Some(videos.0.live_target(c, exe, epoch, videos.1)?)
        } else { None };
        let generation = if let Some((_, generation)) = &origin {
            Some(*generation)
        } else if bound {
            Some(self.selection.track_foreground()?)
        } else { None };
        if exe == "Yomori.SessionDesktop" && (matches!(c.button.as_str(), "sky-monitor-v1" | "sky-monitor-v2" | "sky-monitor-v3") || !info) {
            return self.monitor_frame(c, epoch, leased, owns, current);
        }
        let index = if info {
            let observe = match c.button.as_str() {
                "observe" => true,
                "control" | "sky-window-v1" | "sky-bound-window-v1" | "sky-window-v2" | "sky-desktop-v1" => false,
                _ => return Err("WINDOW_ACCESS_INVALID".into()),
            };
            let luid = parse_adapter(&c.key)?;
            wgc_capture::verify_hardware_adapter(luid)?;
            let target = if let Some((target, _)) = origin {
                target
            } else if c.button == "sky-window-v2" {
                self.selection.local_window(exe, &c.text)?
            } else { self.selection.select(exe, &c.text)?.refreshed(observe)? };
            let scope = match c.button.as_str() {
                "sky-window-v1" | "sky-bound-window-v1" | "sky-window-v2" | "sky-desktop-v1" if !leased => Some(sky_scope::Scope::checked(
                    &target,
                    c.button == "sky-desktop-v1", c.button == "sky-window-v2",
                )?),
                "sky-window-v1" | "sky-window-v2" | "sky-desktop-v1" => return Err("SKY_BUSY".into()),
                _ => None,
            };
            if let Some(i) = self.sources.iter().position(|g| {
                !bound && g.live.bound_generation.is_none() && g.scope == scope
                    && g.target == target
                    && g.observe == observe
                    && g.pinned == Some(luid)
            }) {
                i
            } else {
                self.expire_capture();
                if self.sources.len() >= 8 {
                    return Err("WINDOW_SOURCE_LIMIT".into());
                }
                self.sources.push(GpuWindow {
                    live: Default::default(),
                    scope,
                    target,
                    observe,
                    pinned: Some(luid),
                    token: secret::base64_encode(&secret::random_bytes(24)),
                    source: None,
                    pending: None,
                    sky_frame: None,
                    last_use: began,
                });
                self.sources.len() - 1
            }
        } else {
            self.sources
                .iter()
                .position(|g| g.token == c.key && g.target.exe.eq_ignore_ascii_case(exe))
                .ok_or("WINDOW_SOURCE_CHANGED")?
        };
        let report = self.capture_report();
        let g = &mut self.sources[index];
        let live = sky_frames::requested(c);
        if live
            && (g.scope.is_none() || leased || self.input_fence.is_some() || g.pending.is_some())
        {
            return Err("SKY_SOURCE".into());
        }
        if live {
            self.selection.track_foreground()?;
        }
        if info && g.scope.is_some() {
            g.live = Default::default();
            g.live.bound_generation = generation;
            g.source = None;
            g.pending = None;
            g.token = secret::base64_encode(&secret::random_bytes(24));
            if c.button == "sky-window-v2" {
                g.token.insert_str(0, "win3:");
                g.live.independent_scene = true;
                g.live.follow = true;
            }
        }
        if !info && g.live.bound_generation.is_some() && (!live || c.button != "sky-frame-v1") {
            return Err("SKY_SOURCE".into());
        }
        g.sky_frame = None;
        g.last_use = began;
        let luid = g.pinned.ok_or("WINDOW_ADAPTER_UNKNOWN")?;
        if let Some(scope) = g.scope {
            scope.verify_capture(&g.target)?;
            if !info && c.op != "gpu_v2_png" {
                return Err("SKY_SOURCE".into());
            }
        }
        let monitor = g.scope.and_then(|s| s.monitor);
        let (w, h, crop) = match monitor {
            Some((_, w, h)) => (w as i32, h as i32, [0, 0, w as usize, h as usize]),
            None => g.target.window.geometry()?,
        };
        let (width, height) = (crop[2] as i32, crop[3] as i32);
        let mut binding = Some(g.token.clone());
        let (frame_seq, captured_at_ms, data) = if info {
            (0, desktop::now_ms(), luid.to_string())
        } else {
            let png = c.op == "gpu_v2_png";
            if g.scope.is_some() && leased && self.input_fence.is_none() {
                return Err("SKY_MISSING_RELEASE_FENCE".into());
            }
            // This opcode copies a cropped WGC texture; PNG is a controller-side choice.
            let video = png && g.observe && c.button == "sky-video-v1";
            if video && leased {
                return Err("WINDOW_LEASE_CHANGED".into());
            }
            let owner = if png { "" } else { c.text.as_str() };
            if self.input_fence.is_some() && (g.observe || !leased) {
                return Err("WINDOW_INPUT_FENCE_INVALID".into());
            }
            if (width, height) != (c.width, c.height)
                || !valid_slot(&c.text)
                || (!live && !video && !c.button.is_empty() && (!png || !owns || g.observe))
            {
                return Err("WINDOW_REQUEST_INVALID".into());
            }
            if !g.observe
                && leased
                && (owner != self.input_source
                    || (png && !owns)
                    || self
                        .latest_input
                        .as_ref()
                        .is_none_or(|(b, _)| *b != g.target))
            {
                return Err("WINDOW_LEASE_CHANGED".into());
            }
            let now = g.target.refreshed(g.observe || g.live.follow)?;
            if now != g.target && (video || !g.observe || now.window.geometry()? != (w, h, crop)) {
                return Err("WINDOW_LAYOUT_CHANGED".into());
            }
            g.target = now;
            g.pending = None;
            let hwnd = g.target.window.hwnd;
            let create = || match monitor {
                Some((handle, _, _)) => {
                    WindowSource::new_monitor(handle, w, h, luid, report.clone(), false)
                }
                None => WindowSource::new(hwnd, w, h, luid, report.clone()),
            };
            let target = &g.target;
            let scope = g.scope;
            let observe = g.observe;
            let verify = || match scope {
                Some(s) => s.verify_capture(target),
                None => target.verify_mode(observe),
            };
            let (ticks, time) = if live {
                let Some(frame) =
                    g.live
                        .read(&mut g.source, c, crop, false, create, verify, current)?
                else {
                    return Ok(self.idle_reply(c));
                };
                frame
            } else {
                let after =
                    wgc_capture::export::ticks()?.max(self.input_fence.map_or(0, |(_, t)| t));
                if g.source.is_none() {
                    g.source = Some(create()?);
                }
                let stamp = g
                    .source
                    .as_mut()
                    .ok_or("WINDOW_SOURCE_CHANGED")?
                    .next(after, crop, &c.text, !png, timing, verify);
                if stamp.is_err() {
                    g.source = None;
                }
                stamp?.for_delivery(current)?
            };
            if !g.live.follow && began.elapsed() >= Duration::from_secs(5) {
                return Err("WINDOW_FRAME_EXPIRED".into());
            }
            if !g.observe {
                g.pending = Some(Pending {
                    fence: self.input_fence,
                    name: c.text.clone(),
                    lease: if live {
                        String::new()
                    } else {
                        c.button.clone()
                    },
                    owner: owner.into(),
                    epoch,
                    began,
                    ticks,
                    time,
                    luid,
                });
                binding = None;
            } else if png && !video && exe.eq_ignore_ascii_case("WindowInputProbe.exe") {
                g.sky_frame = Some((ticks, epoch, began));
            }
            (ticks, time, g.live.data(ticks))
        };
        Ok(Frame::McpReply {
            id: c.id.clone(),
            ok: true,
            error: String::new(),
            width,
            height,
            source_width: width,
            source_height: height,
            frame_seq,
            captured_at_ms,
            data,
            window_binding: binding,
            frame_timing_us: None,
        })
    }
}
