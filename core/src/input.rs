use crate::{
    geometry::{advance, advance_guarded, Passage, Point, Screen},
    model::{Id, Input, Message},
    state::State,
};
use anyhow::{ensure, Result};
use serde_json::json;
use std::{
    collections::BTreeSet,
    sync::atomic::{AtomicU16, Ordering},
    time::{Duration, Instant},
};

// Session totals only. No event contents, coordinates, peer names or history.
#[derive(Default, serde::Serialize)]
pub(crate) struct InputHealth {
    pub edge_hits: u64,
    pub wake_signals: u64,
    pub wake_requests: u64,
    pub wake_moved_away: u64,
    pub rejoined_wakes: u64,
    pub wake_timeouts: u64,
    pub clipped_edges: u64,
    pub handoffs: u64,
    pub confirmed: u64,
    pub superseded: u64,
    pub last_ack_us: u32,
    pub max_ack_us: u32,
    pub timeouts: u64,
    pub busy_returns: u64,
    pub hook_repairs: u64,
    pub native_confirmed: u64,
    pub pointer_blocked: u64,
    pub target_changes: u64,
    pub input_delays: u64,
    pub input_refusals: u64,
    pub writer_losses: u64,
    pub position_mismatches: u64,
    pub position_recoveries: u64,
    pub blocked_edges: u64,
    pub desktop_interruptions: u64,
    pub admin_sessions: u64,
    pub admin_ended: u64,
    pub admin_canceled: u64,
    pub admin_start_failed: u64,
    pub admin_connect_failed: u64,
    pub admin_verify_failed: u64,
    pub admin_landings: u64,
    pub recovery_attempts: u64,
    pub recovery_confirmed: u64,
    pub recovery_fallbacks: u64,
    pub recovery_not_edge: u64,
    pub recovery_moved: u64,
    pub recovery_busy: u64,
    pub recovery_restricted: u64,
    pub recovery_refused: u64,
    pub seam_reversals_filtered: u64,
    pub native_timeouts: u64,
    pub remote_hook_repairs: u64,
    pub local_click_returns: u64,
    pub permission_losses: u64,
    pub stale_input_returns: u64,
    pub deferred_local_buttons: u64,
    pub repaired_local_buttons: u64,
    pub held_button_edges: u64,
}

// Only the final physical state of each local button is relevant after a
// missed callback. Do not replay clicks, route them to a peer or block a hook.
#[derive(Default)]
pub(crate) struct DeferredButtons(AtomicU16);
impl DeferredButtons {
    pub fn remember(&self, code: i32, down: bool) {
        if !(1..=5).contains(&code) {
            return;
        }
        let bit = 1u16 << (code - 1);
        // Low byte marks dirty buttons, high byte contains their final state.
        // compare_exchange_weak is also available on the project MSRV.
        let mut old = self.0.load(Ordering::Acquire);
        loop {
            let next = if down {
                old | bit | (bit << 8)
            } else {
                (old | bit) & !(bit << 8)
            };
            match self
                .0
                .compare_exchange_weak(old, next, Ordering::AcqRel, Ordering::Acquire)
            {
                Ok(_) => break,
                Err(actual) => old = actual,
            }
        }
    }
    fn take(&self) -> u16 {
        if self.0.load(Ordering::Acquire) == 0 {
            0
        } else {
            self.0.swap(0, Ordering::AcqRel)
        }
    }
}
// One timer per motion burst. Only the newest absolute position is ever
// corrected. A new focus, an ordered button or a release cancels the old tail.
#[derive(Clone, Copy)]
pub(crate) struct MotionTail {
    pub seq: u64,
    pub due: Instant,
}
pub(crate) struct EdgeWait {
    pub due: Instant,
    from: usize,
    hit: Passage,
    wake: bool,
    epoch: String,
    login: String,
}
const EDGE_MARGIN: f64 = 12.;

/// An edge can ask the OS discovery service to recheck the LAN. Never retain
/// motion, clicks, keys or focus across a disconnect.
pub(crate) struct WakeAttempt {
    from: usize,
    target: usize,
    peer: Id,
    marker: String,
    epoch: String,
    until: Instant,
    waiting_for_disconnect: bool,
    announced: bool,
}
impl WakeAttempt {
    // A transport's numeric ID is only stable while that connection
    // exists. Its storage may be reused immediately on reconnect. Arm
    // the fallback on removal of the exact old link, never by comparing
    // identifiers retained beyond that removal.
    pub(crate) fn disconnected(&mut self, peer: &str) -> bool {
        if !self.waiting_for_disconnect || self.peer != peer {
            return false;
        }
        self.waiting_for_disconnect = false;
        true
    }

    // Keep the sleep request only at the shared edge that started it.
    // A clipped move can have zero normal delta or a small inward recoil.
    // Leaving the segment, crossing another seam or changing the layout
    // must still cancel before a returning tablet can light its display.
    fn at_edge(&self, map: &[Screen], epoch: &str, index: usize, hit: &Passage) -> bool {
        if self.epoch != epoch || self.from != index {
            return false;
        }
        let (Some(source), Some(target)) = (map.get(index), map.get(self.target)) else {
            return false;
        };
        if target.node != self.peer || !source.adjacent(target) {
            return false;
        }
        if hit.crossed {
            return hit.index == self.target;
        }
        let p = hit.point;
        if source.right() == target.x || target.right() == source.x {
            let edge = source.x.max(target.x);
            (p.x - f64::from(edge)).abs() < EDGE_MARGIN
                && p.y >= f64::from(target.y)
                && p.y < f64::from(target.bottom())
        } else {
            let edge = source.y.max(target.y);
            (p.y - f64::from(edge)).abs() < EDGE_MARGIN
                && p.x >= f64::from(target.x)
                && p.x < f64::from(target.right())
        }
    }
}
// A small reversal after crossing a seam must not transfer ownership again.
// Accumulate signed distance on each axis so a deliberate push works at any
// speed, including several 1px reports clipped at the boundary. A three-way
// corner can have a different neighbour on the other axis.
struct SeamReturn {
    landed: usize,
    travel: Point,
    entered: Instant,
}
impl SeamReturn {
    const LIFETIME: Duration = Duration::from_millis(420);
    fn new(map: &[Screen], source: usize, hit: Passage) -> Option<Self> {
        let a = map.get(source)?;
        let b = map.get(hit.index)?;
        if a.node == b.node || !a.adjacent(b) {
            return None;
        }
        let depth = if a.right() == b.x {
            hit.point.x - f64::from(b.x)
        } else if a.x == b.right() {
            f64::from(b.right()) - hit.point.x
        } else if a.bottom() == b.y {
            hit.point.y - f64::from(b.y)
        } else {
            f64::from(b.bottom()) - hit.point.y
        };
        (depth < EDGE_MARGIN).then(|| Self {
            landed: hit.index,
            travel: Point::default(),
            entered: Instant::now(),
        })
    }
    fn filter(
        &mut self,
        map: &[Screen],
        index: usize,
        dx: f64,
        dy: f64,
        hit: &Passage,
    ) -> Option<bool> {
        if index != self.landed || self.entered.elapsed() >= Self::LIFETIME {
            return None;
        }
        let here = &map[index];
        let next = &map[hit.index];
        if hit.crossed && here.node == next.node {
            return None;
        }
        self.travel.x += dx;
        self.travel.y += dy;
        if !hit.crossed {
            let inside = (hit.point.x - f64::from(here.x))
                .min(f64::from(here.right()) - hit.point.x)
                .min(hit.point.y - f64::from(here.y))
                .min(f64::from(here.bottom()) - hit.point.y);
            return (inside < EDGE_MARGIN).then_some(false);
        }
        let pressure = if here.right() == next.x {
            self.travel.x
        } else if here.x == next.right() {
            -self.travel.x
        } else if here.bottom() == next.y {
            self.travel.y
        } else {
            -self.travel.y
        };
        (pressure < EDGE_MARGIN).then_some(true)
    }
}
#[derive(Default)]
pub struct Router {
    pub at: Option<usize>,
    pub position: Point,
    pub seq: u64,
    pub focus: u64,
    pub pending: Option<Instant>,
    pending_native: Option<Instant>,
    native_edge: bool,
    native_alive: Option<Instant>,
    native_probe: bool,
    pub latencies: Vec<u32>,
    pub rx_focus: u64,
    pub rx_seq: u64,
    pub rx_move: u64,
    rx_point: Option<(Id, Point)>,
    button_seq: u64,
    last_button: Option<Instant>,
    pub owner: Id,
    pub last_key_target: Id,
    pub held: BTreeSet<i32>,
    pub suppress: BTreeSet<i32>,
    pub buttons: BTreeSet<i32>,
    pub clip_transition: Option<(Id, Id, Instant)>,
    pub(crate) motion_tail: Option<MotionTail>,
    pub cursor_locked: bool,
    scroll_down: bool,
    pub(crate) edge_wait: Option<EdgeWait>,
    seam_return: Option<SeamReturn>,
    pub(crate) wake_attempt: Option<WakeAttempt>,
}
impl Router {
    fn accept_motion(&mut self, focus: u64, seq: u64, after_button: Option<u64>) -> bool {
        // A datagram racing ahead of its button must not advance the watermark.
        // A reliable final position also follows every burst.
        if focus != self.rx_focus
            || seq <= self.rx_seq.max(self.rx_move)
            || after_button.is_some_and(|button| button > self.rx_seq)
        {
            return false;
        }
        self.rx_move = seq;
        true
    }

    pub fn focus_id<'a>(&'a self, s: &'a State) -> &'a str {
        if !self.owner.is_empty() {
            return &self.owner;
        }
        self.at
            .and_then(|i| s.saved.layout.screens.get(i))
            .map(|b| b.node.as_str())
            .unwrap_or(&s.me)
    }
    pub fn remote(&self, s: &State) -> bool {
        self.at
            .and_then(|i| s.saved.layout.screens.get(i))
            .is_some_and(|v| v.node != s.me)
    }
}
impl State {
    pub fn lock_cursor(&mut self, enabled: bool) {
        self.router.edge_wait = None;
        self.router.wake_attempt = None;
        self.router.cursor_locked = enabled;
        self.events.changed();
    }
    pub(crate) fn refresh_hook_route(&self) {
        let mouse = self.router.remote(self);
        let keys = self.saved.layout.keys && (mouse || !self.router.last_key_target.is_empty());
        self.hook_route.store(
            mouse as u8 | ((keys as u8) << 1),
            std::sync::atomic::Ordering::Release,
        );
    }
    pub(crate) fn drain_local_buttons(&mut self) {
        let pending = self.deferred_buttons.take();
        if pending == 0 || self.router.remote(self) || !self.source() || !self.saved.layout.mouse {
            return;
        }
        self.router.edge_wait = None;
        self.router.wake_attempt = None;
        for code in 1..=5 {
            let bit = 1u16 << (code - 1);
            if pending & bit == 0 {
                continue;
            }
            self.input_health.deferred_local_buttons += 1;
            if pending & (bit << 8) != 0 {
                self.router.buttons.insert(code);
            } else {
                self.router.buttons.remove(&code);
            }
        }
    }
    // The Windows hook may never see the UP after an app takes focus. This
    // clears local bookkeeping only. A remote drag must get its real release.
    pub(crate) fn repair_local_button(&mut self, code: i32) -> bool {
        if self.os != "Windows"
            || !self.source()
            || self.router.remote(self)
            || self.router.pending.is_some()
            || !(1..=5).contains(&code)
            || !self.router.buttons.remove(&code)
        {
            return false;
        }
        self.router.edge_wait = None;
        self.input_health.repaired_local_buttons += 1;
        true
    }
    fn may_leave_screen(&self) -> bool {
        // As in Deskflow, normal clicks and drags belong to the display
        // where the button went down. Never split a down/up across hosts.
        self.router.buttons.is_empty()
    }
    fn edge_session(&self, id: &str) -> &str {
        self.links
            .get(id)
            .and_then(|l| l.info.as_ref())
            .map_or("", |i| i.login_session.as_str())
    }
    // A heartbeat may expire between two network ticks, or the tablet's
    // Info can arrive before its layout acknowledgement. Keep just the edge
    // intent through both gaps. Neither qualifies as a live wake or as
    // authority to inject input.
    pub(crate) fn can_arm_tablet_edge(&self, id: &str) -> bool {
        self.saved.tablet_sleep.contains_key(id)
            && self.source()
            && self.saved.layout.mouse
            && !self.guest(id)
            && self.saved.trusted.contains_key(id)
            && (self.sleeping_peers.contains_key(id) || self.links.contains_key(id))
    }
    pub(crate) fn can_signal_sleeping(&self, id: &str) -> bool {
        self.sleeping_peers.contains_key(id) && !self.live(id) && self.can_arm_tablet_edge(id)
    }
    fn wake_from_edge(&mut self, from: usize, target: usize) {
        // Motion at the same edge cannot extend a request's expiry or
        // resend it on the same connection. A different edge cancels first.
        if self.router.wake_attempt.is_some() {
            return;
        }
        let peer = self.saved.layout.screens[target].node.clone();
        let (marker, waiting_for_disconnect) = if self.can_wake(&peer) {
            // An Android process may already be frozen while the previous
            // heartbeat is still valid. Try the live channel immediately.
            // Retain only a short, same-sleep fallback for a new connection.
            self.request_wake(&peer);
            let link = &self.links[&peer];
            let Some(info) = &link.info else { return };
            if link.dev.os != "Android"
                || link.bluetooth
                || !crate::model::valid_wake_hint(&info.wake_hint)
            {
                return;
            }
            (info.wake_hint.clone(), true)
        } else if self.can_arm_tablet_edge(&peer) {
            if let Some(sleep) = self.sleeping_peers.get_mut(&peer) {
                sleep.retry_after = None;
            }
            self.next_dial = Instant::now();
            (self.saved.tablet_sleep[&peer].marker.clone(), false)
        } else {
            return;
        };
        self.router.wake_attempt = Some(WakeAttempt {
            from,
            target,
            peer,
            marker,
            epoch: self.saved.layout.epoch.clone(),
            until: Instant::now() + Duration::from_secs(7),
            waiting_for_disconnect,
            announced: false,
        });
    }
    // Called by the existing network tick, never from a platform input hook.
    // A discovery record may cause a reconnect only. A fresh authenticated
    // session, its layout acknowledgement and this same sleep are mandatory.
    pub(crate) fn poll_wake_attempt(&mut self) -> Option<String> {
        let mut request = self.router.wake_attempt.take()?;
        if !self.source()
            || !self.saved.layout.mouse
            || self.saved.layout.epoch != request.epoch
            || self.router.cursor_locked
            || !self.router.buttons.is_empty()
            || !self.router.held.is_empty()
            || self.guest(&request.peer)
            || !self.saved.trusted.contains_key(&request.peer)
        {
            return None;
        }
        if Instant::now() >= request.until {
            if let Some(sleep) = self.sleeping_peers.get_mut(&request.peer) {
                self.input_health.wake_timeouts += 1;
                sleep.timed_out = true;
                self.events.changed();
            }
            return None;
        }
        if let Some(info) = self.links.get(&request.peer).and_then(|p| p.info.as_ref()) {
            if !info.wake_display || info.wake_hint != request.marker {
                return None;
            }
            if !request.waiting_for_disconnect && self.can_wake(&request.peer) {
                let before = self.last_wake;
                if self.request_wake(&request.peer) && before != self.last_wake {
                    self.input_health.rejoined_wakes += 1;
                    return None;
                }
            }
        }
        let signal = if !request.announced
            && self.can_signal_sleeping(&request.peer)
            && self.saved.tablet_sleep[&request.peer].marker == request.marker
            && self.sleeping_peers[&request.peer]
                .last_signal
                .is_none_or(|last| last.elapsed() >= Duration::from_secs(3))
        {
            let sleep = self.sleeping_peers.get_mut(&request.peer)?;
            sleep.last_signal = Some(Instant::now());
            if sleep.timed_out {
                sleep.timed_out = false;
                self.events.changed();
            }
            request.announced = true;
            self.input_health.wake_signals += 1;
            Some(request.marker.clone())
        } else {
            None
        };
        self.router.wake_attempt = Some(request);
        signal
    }
    pub(crate) fn finish_edge_wait(&mut self, due: Instant) {
        self.drain_local_buttons();
        if self.router.edge_wait.as_ref().is_none_or(|w| w.due != due) {
            return;
        }
        let wait = self.router.edge_wait.take().unwrap();
        let layout = &self.saved.layout;
        if self.closed
            || !self.source()
            || !layout.mouse
            || self.router.cursor_locked
            || !self.may_leave_screen()
            || self.router.at != Some(wait.from)
            || wait.epoch != layout.epoch
        {
            return;
        }
        let Some(to) = layout.screens.get(wait.hit.index) else {
            return;
        };
        if self.edge_session(&to.node) != wait.login {
            return;
        }
        if wait.wake {
            if (self.can_wake(&to.node) || self.can_arm_tablet_edge(&to.node))
                && self.router.buttons.is_empty()
                && self.router.held.is_empty()
            {
                self.wake_from_edge(wait.from, wait.hit.index);
            }
        } else if self.can_input(&to.node) {
            self.transition(wait.from, wait.hit, true);
            self.refresh_hook_route();
        }
    }
    pub fn release_input(&mut self) {
        self.deferred_buttons.take();
        self.hook_route
            .store(0, std::sync::atomic::Ordering::Release);
        let seq = self.router.seq;
        let focus = self.router.focus;
        let latencies = std::mem::take(&mut self.router.latencies);
        let mut suppress = std::mem::take(&mut self.router.suppress);
        suppress.append(&mut self.router.held);
        if self.router.remote(self) {
            self.emit("leave", 0, false, 0., 0., false);
        } else if !self.router.last_key_target.is_empty() {
            self.emit_to(
                &self.router.last_key_target.clone(),
                "leave",
                0,
                false,
                0.,
                0.,
                false,
            );
        }
        self.router = Router {
            seq: seq + 2,
            focus: focus + 1,
            latencies,
            suppress,
            ..Default::default()
        };
        let login = self.login_receiver() || self.windows_login_receiver();
        self.events.send(json!({"kind":"release","login":login}));
    }
    fn emit(&mut self, action: &str, code: i32, down: bool, dx: f64, dy: f64, fast: bool) -> bool {
        let to = self.router.focus_id(self).to_owned();
        self.emit_to(&to, action, code, down, dx, dy, fast)
    }
    #[allow(clippy::too_many_arguments)]
    fn emit_to(
        &mut self,
        to: &str,
        action: &str,
        code: i32,
        down: bool,
        dx: f64,
        dy: f64,
        fast: bool,
    ) -> bool {
        let Some(link) = self.links.get(to) else {
            return false;
        };
        if !link.active {
            return false;
        }
        let screen = self
            .router
            .at
            .and_then(|i| self.saved.layout.screens.get(i))
            .filter(|s| s.node == to);
        self.router.seq += 1;
        // Datagram delivery can overtake a reliable up/down. Keep the first
        // moves ordered for older receivers, without sleeping or batching.
        if action == "button" {
            self.router.button_seq = self.router.seq;
            self.router.last_button = Some(Instant::now());
            self.router.motion_tail = None;
        }
        let fast = fast
            && !self
                .router
                .last_button
                .is_some_and(|t| t.elapsed() < Duration::from_millis(50));
        let manual_key = action == "physical_key";
        let edge_entry = action == "edge_enter";
        let event = Input {
            edge_entry,
            manual_key,
            login_session: link
                .info
                .as_ref()
                .map(|i| i.login_session.clone())
                .unwrap_or_default(),
            seq: self.router.seq,
            after_button: (action == "move" && self.router.button_seq != 0)
                .then_some(self.router.button_seq),
            focus: self.router.focus,
            action: if manual_key {
                "key"
            } else if edge_entry {
                "enter"
            } else {
                action
            }
            .into(),
            screen: screen.map(|s| s.id.clone()).unwrap_or_default(),
            x: self.router.position.x,
            y: self.router.position.y,
            code,
            down,
            dx,
            dy,
        };
        let m = Message::Input {
            epoch: self.saved.layout.epoch.clone(),
            event,
        };
        if fast {
            if let Ok(bytes) = serde_json::to_vec(&m) {
                if link.conn.send_datagram(bytes.into()).is_ok() {
                    // A lost final datagram should not wait for the 160ms
                    // housekeeping tick. Do not queue a timer for each report.
                    let due = Instant::now() + Duration::from_millis(24);
                    let seq = self.router.seq;
                    self.router
                        .motion_tail
                        .get_or_insert(MotionTail { seq, due })
                        .due = due;
                    return true;
                }
            }
        }
        if action == "move" {
            self.router.motion_tail = None;
        }
        link.send(m)
    }
    fn flush_motion_tail(&mut self) {
        if self.router.motion_tail.take().is_some()
            && self.source()
            && self.saved.layout.mouse
            && self.router.remote(self)
            && self.can_input(self.router.focus_id(self))
        {
            self.emit("move", 0, false, 0., 0., false);
        }
    }
    pub(crate) fn finish_motion_tail(&mut self, seq: u64) -> Option<Instant> {
        let tail = self.router.motion_tail.filter(|t| t.seq == seq)?;
        if tail.due > Instant::now() {
            return Some(tail.due);
        }
        self.flush_motion_tail();
        None
    }
    fn pixel(&self, s: &Screen, p: Point) -> Option<Point> {
        self.displays
            .iter()
            .find(|d| d.id == s.id)
            .map(|d| s.native(d, p))
    }
    fn move_event(&self, s: &Screen, p: Point, warp: bool) {
        if let Some(q) = self.pixel(s, p) {
            self.events.send(json!({"kind":"motion","x":q.x,"y":q.y,"screen":s.id,"warp":warp,"epoch":self.saved.layout.epoch,"login_generation":self.login_generation,"login":self.login_receiver() || self.windows_login_receiver()}))
        }
    }
    // Windows can keep reporting the last pixel when the mouse is still
    // moving outward. A relative sample may only complete a local crossing.
    // Never apply a late duplicate as motion on an already captured target.
    pub(crate) fn clipped_edge(&mut self, x: f64, y: f64, dx: f64, dy: f64) -> bool {
        if self.os != "Windows"
            || self.router.remote(self)
            || !self.source()
            || !self.saved.layout.mouse
            || self.router.cursor_locked
            || ![x, y, dx, dy].iter().all(|v| v.is_finite())
        {
            return false;
        }
        let Some(d) = self.displays.iter().find(|d| {
            x >= d.x as f64 && x < (d.x + d.w) as f64 && y >= d.y as f64 && y < (d.y + d.h) as f64
        }) else {
            return false;
        };
        let pressure = |at: f64, start: i32, length: i32, delta: f64| {
            if at == start as f64 && delta < 0. {
                -2.
            } else if at == (start + length - 1) as f64 && delta > 0. {
                2.
            } else {
                0.
            }
        };
        let mx = pressure(x, d.x, d.w, dx);
        let my = pressure(y, d.y, d.h, dy);
        if mx == 0. && my == 0. {
            return false;
        }
        // Let Windows carry a pointer between physically adjacent local panels.
        if self.displays.iter().any(|other| {
            other.id != d.id
                && x + mx >= other.x as f64
                && x + mx < (other.x + other.w) as f64
                && y + my >= other.y as f64
                && y + my < (other.y + other.h) as f64
        }) {
            return false;
        }
        self.input_health.clipped_edges += 1;
        self.motion(x, y, mx, my)
    }
    fn local_step(&self, x: f64, y: f64, dx: f64, dy: f64) -> Option<(usize, Point, f64, f64)> {
        let d = self.displays.iter().find(|d| {
            x >= d.x as f64 && y >= d.y as f64 && x < (d.x + d.w) as f64 && y < (d.y + d.h) as f64
        })?;
        let (index, screen) = self
            .saved
            .layout
            .screens
            .iter()
            .enumerate()
            .find(|(_, s)| s.same(&self.me, &d.id))?;
        Some((
            index,
            screen.logical(d, x, y),
            dx * screen.w as f64 / d.w as f64,
            dy * screen.h as f64 / d.h as f64,
        ))
    }
    /// Geometry and eligibility only. The Bluetooth owner must independently
    /// verify its bonded keyboard and mouse subscriptions. This never changes
    /// focus, adds an online peer, or puts a key on the network.
    pub(crate) fn windows_login_edge(&self, id: &str, x: f64, y: f64, dx: f64, dy: f64) -> bool {
        let layout = &self.saved.layout;
        if self.os != "macOS"
            || !self.source()
            || self.locked
            || !self.receiver_ready
            || !layout.mouse
            || !layout.keys
            || self.live(id)
            || self.guest(id)
            || !self
                .saved
                .trusted
                .get(id)
                .is_some_and(|d| d.os == "Windows")
            || self.router.cursor_locked
            || self.router.remote(self)
            || !self.router.owner.is_empty()
            || self.router.pending.is_some()
            || self.router.seam_return.is_some()
            || !self.router.held.is_empty()
            || !self.may_leave_screen()
            || ![x, y, dx, dy].iter().all(|v| v.is_finite())
        {
            return false;
        }
        let Some((index, pos, mx, my)) = self.local_step(x, y, dx, dy) else {
            return false;
        };
        let hit = advance_guarded(
            &layout.screens,
            index,
            pos,
            mx,
            my,
            self.saved.prefs.corner_size,
            |node| {
                node == id
                    || self.can_input(node)
                    || self.can_wake(node)
                    || self.can_arm_tablet_edge(node)
            },
        );
        hit.crossed && layout.screens[hit.index].node == id
    }
    pub fn motion(&mut self, x: f64, y: f64, dx: f64, dy: f64) -> bool {
        let previous = self.router.edge_wait.take();
        if !self.source()
            || !self.saved.layout.mouse
            || ![x, y, dx, dy].iter().all(|v| v.is_finite())
        {
            return false;
        }
        let l = &self.saved.layout;
        let remote = self.router.remote(self);
        let (index, pos, mx, my) = if remote {
            (self.router.at.unwrap(), self.router.position, dx, dy)
        } else {
            let Some(step) = self.local_step(x, y, dx, dy) else {
                return false;
            };
            step
        };
        if !remote {
            let here = &l.screens[index];
            if !here.contains(pos.x + mx, pos.y + my) {
                self.input_health.edge_hits += 1;
                if !self.may_leave_screen() {
                    self.input_health.held_button_edges += 1;
                }
            }
        }
        let mut hit = advance_guarded(
            &l.screens,
            index,
            pos,
            mx,
            my,
            self.saved.prefs.corner_size,
            |n| self.can_input(n) || self.can_wake(n) || self.can_arm_tablet_edge(n),
        );
        if let Some(guard) = &mut self.router.seam_return {
            match guard.filter(&l.screens, index, mx, my, &hit) {
                Some(true) => {
                    self.input_health.seam_reversals_filtered += 1;
                    hit = advance(&l.screens, index, pos, mx, my, |_| false);
                }
                Some(false) => (),
                None => self.router.seam_return = None,
            }
        }
        let destination = &l.screens[hit.index].node;
        if self
            .router
            .wake_attempt
            .as_ref()
            .is_some_and(|w| !w.at_edge(&l.screens, &l.epoch, index, &hit))
        {
            self.input_health.wake_moved_away += 1;
            self.router.wake_attempt = None;
        }
        if hit.crossed
            && destination != &l.screens[index].node
            && (!self.may_leave_screen()
                || (self.tablet_lock(destination) || !self.edge_session(destination).is_empty())
                    && (!self.router.buttons.is_empty() || !self.router.held.is_empty()))
        {
            return remote;
        }
        if hit.crossed && destination != &l.screens[index].node {
            let delay = self.saved.prefs.edge_delay_ms;
            if self.router.cursor_locked || delay != 0 {
                if !self.router.cursor_locked {
                    let wake = !self.can_input(destination);
                    let login = self.edge_session(destination);
                    // Sliding along an edge to another device starts a fresh timer.
                    let mut wait = previous
                        .filter(|w| {
                            w.from == index
                                && w.hit.index == hit.index
                                && w.wake == wake
                                && w.login == login
                                && w.epoch == l.epoch
                        })
                        .unwrap_or_else(|| EdgeWait {
                            due: Instant::now() + Duration::from_millis(delay.into()),
                            from: index,
                            hit,
                            wake,
                            epoch: l.epoch.clone(),
                            login: login.into(),
                        });
                    wait.hit = hit;
                    self.router.edge_wait = Some(wait);
                }
                hit = advance(&l.screens, index, pos, mx, my, |_| false);
            }
        }
        if hit.crossed && !self.can_input(&l.screens[hit.index].node) {
            if self.router.buttons.is_empty() && self.router.held.is_empty() {
                self.wake_from_edge(index, hit.index);
            }
            if remote {
                // Stop at the visible edge on the current receiver. The
                // tablet is still only a wake target, never an input target.
                let edge = advance(&self.saved.layout.screens, index, pos, mx, my, |_| false);
                return self.transition(index, edge, false);
            }
            return false;
        }
        let old = &l.screens[index];
        if !remote && !hit.crossed {
            // An OS-internal seam that was moved on the shared map must not
            // leak through into the native neighbor on an unconnected segment.
            let native_end = (x + dx, y + dy);
            let other = self.displays.iter().any(|d| {
                d.id != old.id
                    && native_end.0 >= d.x as f64
                    && native_end.1 >= d.y as f64
                    && native_end.0 < (d.x + d.w) as f64
                    && native_end.1 < (d.y + d.h) as f64
            });
            self.router.at = Some(index);
            self.router.position = pos;
            if other && self.links.iter().any(|(id, _)| self.can_input(id)) {
                self.move_event(old, hit.point, true);
                return true;
            }
            return false;
        }
        self.transition(index, hit, true)
    }
    fn cycle_device(&mut self, forward: bool) -> bool {
        if !self.source()
            || !self.saved.layout.mouse
            || self.router.cursor_locked
            || !self.router.buttons.is_empty()
            || !self.router.held.is_empty()
        {
            return false;
        }
        let here = self.router.focus_id(self).to_owned();
        let mut order = Vec::new();
        let mut indices: Vec<_> = self
            .saved
            .layout
            .screens
            .iter()
            .enumerate()
            .filter(|(_, s)| self.can_input(&s.node))
            .collect();
        indices.sort_by_key(|(_, s)| (s.x, s.y));
        for (index, screen) in indices {
            if !order.iter().any(|&(_, name)| name == &screen.node) {
                order.push((index, &screen.node));
            }
        }
        if order.len() < 2 {
            return false;
        }
        let Some(pos) = order.iter().position(|(_, n)| **n == here) else {
            return false;
        };
        let index = order[(pos + if forward { 1 } else { order.len() - 1 }) % order.len()].0;
        let s = &self.saved.layout.screens[index];
        self.transition(
            order[pos].0,
            crate::geometry::Passage {
                index,
                crossed: true,
                point: Point {
                    x: f64::from(s.x) + f64::from(s.w) * 0.5,
                    y: f64::from(s.y) + f64::from(s.h) * 0.5,
                },
            },
            false,
        )
    }
    fn transition(&mut self, source: usize, hit: Passage, from_edge: bool) -> bool {
        let from = self.saved.layout.screens[source].node.clone();
        let remote = self.router.remote(self);
        let next = &self.saved.layout.screens[hit.index];
        let to = next.node.clone();
        let changed = hit.crossed && from != to;
        // A new deliberate crossing supersedes an unconfirmed entry. The
        // ordered leave cancels its native token, and incrementing focus
        // below makes a late acknowledgement harmless. Never replay motion
        // after waiting for a slow or disconnected intermediate display.
        let next = next.clone();
        if hit.crossed {
            self.router.seam_return = SeamReturn::new(&self.saved.layout.screens, source, hit);
        }
        if changed {
            if self.router.pending.take().is_some() {
                self.input_health.superseded += 1;
            }
            if remote {
                self.emit("leave", 0, false, 0., 0., false);
            } else {
                self.events.send(json!({"kind":"capture","enabled":true}));
            }
            self.router.suppress.append(&mut self.router.held);
            self.router.focus += 1;
            if self.router.buttons.is_empty() {
                let origin = self
                    .router
                    .clip_transition
                    .take()
                    .map(|t| t.0)
                    .unwrap_or(from.clone());
                if origin != to {
                    self.router.clip_transition = Some((origin, to.clone(), Instant::now()))
                }
            }
            self.router.motion_tail = None;
        }
        self.router.at = Some(hit.index);
        self.router.position = hit.point;
        if to == self.me {
            if changed {
                self.events.send(json!({"kind":"capture","enabled":false}));
                self.router.pending = None;
            }
            self.move_event(&next, hit.point, true);
        } else if changed {
            self.input_health.handoffs += 1;
            self.router.pending = Some(Instant::now());
            let action =
                if from_edge && self.router.suppress.is_empty() && self.router.buttons.is_empty() {
                    "edge_enter"
                } else {
                    "enter"
                };
            if !self.emit(action, 0, false, 0., 0., false) {
                self.release_input();
                return false;
            }
        } else {
            self.emit("move", 0, false, 0., 0., true);
        }
        // The focus changes at pointer frequency. Do not rebuild settings,
        // enumerate network adapters or re-register OS hooks on a crossing.
        if changed {
            self.events
                .send(json!({"kind":"focus","to":to,"remote":to!=self.me}))
        }
        true
    }
    fn tablet_lock(&self, id: &str) -> bool {
        self.links
            .get(id)
            .is_some_and(|p| p.dev.os == "Android" && p.info.as_ref().is_some_and(|i| i.locked))
    }
    pub fn button(&mut self, code: i32, down: bool) -> bool {
        // A discrete physical action ends the preceding crossing gesture.
        self.router.seam_return = None;
        if code != 1 && self.tablet_lock(self.router.focus_id(self)) {
            return true;
        }
        if !self.source() || !self.saved.layout.mouse {
            return false;
        }
        let remote = self.router.remote(self);
        if !(1..=5).contains(&code) {
            return false;
        }
        let changed = if down {
            self.router.buttons.insert(code)
        } else {
            self.router.buttons.remove(&code)
        };
        if !changed {
            return remote;
        }
        if !remote {
            return false;
        }
        if !self.emit("button", code, down, 0., 0., false) {
            // A redirected button must not click the unrelated source
            // window when its channel disappears between down and up.
            self.release_input();
            self.notify("鼠标按键发送中断，已收回本机控制");
        }
        true
    }
    /// A mouse shortcut is an explicit action on the focused computer. It never
    /// remaps an ordinary keyboard and does not read or transfer any clipboard.
    pub fn side_shortcut(&mut self, action: i32, down: bool) -> bool {
        if self.tablet_lock(self.router.focus_id(self)) {
            return true;
        }
        if matches!(action, 15 | 16) {
            return if down {
                self.cycle_device(action == 16)
            } else {
                self.source() && self.saved.layout.mouse
            };
        }
        if !self.source() || !self.saved.layout.mouse || !self.router.remote(self) {
            return false;
        }
        if self
            .links
            .get(self.router.focus_id(self))
            .and_then(|p| p.info.as_ref())
            .is_some_and(|i| i.locked)
        {
            return true;
        }
        if action == 7 {
            return true;
        }
        // A recorded chord has four modifier bits and one non-modifier HID usage.
        let custom = (0x10000..=0x10fff).contains(&action) && (4..=115).contains(&(action & 255));
        if !self.saved.layout.keys || (!custom && !(1..=14).contains(&action)) {
            return false;
        }
        if !down {
            return true;
        }
        let target = self.router.focus_id(self).to_string();
        let Some(link) = self.links.get(&target) else {
            return false;
        };
        if !self.can_input(&target) {
            return false;
        }
        let mac = link.dev.os == "macOS";
        let android = link.dev.os == "Android";
        if android
            && link.info.as_ref().is_some_and(|i| i.mouse_actions)
            && matches!(action, 1 | 2 | 5 | 6 | 8 | 10 | 11 | 12 | 13 | 14)
        {
            if self.router.held.iter().any(|k| (224..=231).contains(k)) {
                return true;
            }
            return self.emit_to(&target, "mouse_action", action, true, 0., 0., false);
        }
        let modifier = if mac { 227 } else { 224 };
        let mut recorded = Vec::new();
        let chord: &[i32] = match action {
            _ if custom => {
                for bit in 0..4 {
                    if action & (0x100 << bit) != 0 {
                        recorded.push(224 + bit);
                    }
                }
                recorded.push(action & 255);
                &recorded
            }
            1 => &[modifier, 6],
            2 => &[modifier, 25],
            3 => &[modifier, 29],
            4 if mac || android => &[modifier, 225, 29],
            4 => &[224, 28],
            5 => &[modifier, 27],
            6 => &[modifier, 4],
            8 if mac => &[224, 82],
            8 if !android => &[227, 43],
            9 if mac => &[227, 225, 33],
            9 if !android => &[227, 225, 22],
            10 if mac => &[68],
            10 if !android => &[227, 7],
            11 if mac => &[227, 47],
            12 if mac => &[227, 48],
            11 => &[226, 80],
            12 => &[226, 79],
            13 if mac => &[227, 43],
            13 => &[226, 43],
            14 => &[74],
            _ => return false,
        };
        // Never release, steal, or combine with a key the user is holding.
        if self
            .router
            .held
            .iter()
            .any(|k| (224..=231).contains(k) || chord.contains(k))
        {
            return true;
        }
        for (keys, pressed) in [
            (chord.to_vec(), true),
            (chord.iter().rev().copied().collect(), false),
        ] {
            for hid in keys {
                if !self.emit_to(&target, "key", hid, pressed, 0., 0., false) {
                    self.release_input();
                    return true;
                }
            }
        }
        true
    }
    pub fn scroll(&mut self, x: f64, y: f64) -> bool {
        // A discrete physical action ends the preceding crossing gesture.
        self.router.seam_return = None;
        if self.tablet_lock(self.router.focus_id(self)) {
            return true;
        }
        self.source()
            && self.saved.layout.mouse
            && self.router.remote(self)
            && x.is_finite()
            && y.is_finite()
            && self.emit("scroll", 0, false, x, y, false)
    }
    pub fn key(&mut self, code: i32, down: bool) -> bool {
        // A discrete physical action ends the preceding crossing gesture.
        self.router.seam_return = None;
        if self.tablet_lock(self.router.focus_id(self)) {
            return true;
        }
        if code == 71 {
            if self.router.scroll_down {
                self.router.scroll_down = down;
                return true;
            }
            if down && self.source() && self.saved.layout.mouse && self.saved.prefs.scroll_lock {
                self.router.scroll_down = true;
                self.lock_cursor(!self.router.cursor_locked);
                return true;
            }
        }
        if !down && self.router.suppress.remove(&code) {
            return true;
        }
        if down {
            self.router.suppress.remove(&code);
        }
        if !self.source() || !self.saved.layout.keys || !(1..=65535).contains(&code) {
            return false;
        }
        let l = &self.saved.layout;
        let dest = if l.mouse {
            self.router.focus_id(self).to_owned()
        } else {
            l.target.clone()
        };
        if dest == self.me || dest.is_empty() || !self.can_input(&dest) {
            return false;
        }
        if !l.mouse && self.router.last_key_target != dest {
            self.router.focus += 1;
            self.router.last_key_target = dest.clone();
            self.router.pending = Some(Instant::now());
            self.emit_to(&dest, "key_enter", 0, false, 0., 0., false);
        }
        if !down && !self.router.held.contains(&code) {
            return false;
        }
        if down {
            self.router.held.insert(code);
        } else {
            self.router.held.remove(&code);
        }
        if !self.emit_to(&dest, "physical_key", code, down, 0., 0., false) {
            // Once routed, a keystroke must never fall through to the source
            // window just because the network queue was closed or full.
            self.release_input();
            self.notify("按键发送中断，已收回本机控制");
        }
        true
    }
    pub fn receive_input(&mut self, id: &str, epoch: &str, e: Input) -> Result<()> {
        let l = &self.saved.layout;
        let mac_android_login = self.login_receiver();
        let windows_login = self.windows_login_receiver();
        let login = mac_android_login || windows_login;
        if !self.authorized(id, epoch)
            || self.pointer_blocked_until.is_some()
            || (self.screen_off && !login)
            || e.login_session != self.login_session
            || !self.saved.prefs.control
            || !self.receiver_ready
            || l.origin() != id
        {
            return Ok(());
        }
        // Lit Mac/Android lock screens remain manual-only. A Windows login
        // receiver accepts the full manual keyboard, mouse button, wheel and
        // motion set above; Windows itself still validates the credential.
        if mac_android_login
            && !matches!(e.action.as_str(), "enter" | "move" | "leave")
            && !(e.action == "button" && e.code == 1
                || self.os == "macOS"
                    && e.action == "key"
                    && matches!(e.code,4..=56|76|79..=82|84..=99|225|226|229|230))
        {
            return Ok(());
        }
        ensure!(
            [e.x, e.y, e.dx, e.dy]
                .iter()
                .all(|x| x.is_finite() && x.abs() <= 3_000_000.),
            "输入坐标无效"
        );
        if e.action == "move" {
            if !self.router.accept_motion(e.focus, e.seq, e.after_button) {
                return Ok(());
            }
        } else {
            if e.seq <= self.router.rx_seq {
                return Ok(());
            }
            self.router.rx_seq = e.seq;
        }
        let entering = matches!(e.action.as_str(), "enter" | "key_enter");
        let keyonly = !l.mouse && l.keys && l.target == self.me;
        if entering {
            if (e.action == "key_enter" && !keyonly) || (e.action == "enter" && !l.mouse) {
                return Ok(());
            }
            if e.action == "enter" && !l.screens.iter().any(|s| s.same(&self.me, &e.screen)) {
                return Ok(());
            }
            self.router.native_alive = None;
            self.router.native_probe = false;
            self.router.rx_focus = e.focus;
            self.router.owner = id.into();
            self.events.send(json!({"kind":"release","login":login}));
            if self.native_ack {
                // Windows verifies the first native position independently of
                // any later motion coalesced by the platform event queue.
                self.native_token = self.native_token.wrapping_add(1);
                self.router.pending_native = Some(Instant::now());
                self.router.native_edge = e.edge_entry
                    && e.action == "enter"
                    && !self.guest(id)
                    && self.saved.trusted.contains_key(id);
                let mut native = json!({"kind":"native_enter","token":self.native_token,
                    "epoch":epoch,"login":login,"login_generation":self.login_generation});
                if self.os == "Windows" && e.action == "enter" {
                    native["pointer"] = json!(true);
                    // This flag exists only in the local host event. A packet
                    // from a guest or an Agent command cannot opt into it.
                    native["paired_pointer"] = json!(
                        !login
                            && !self.guest(id)
                            && self.saved.trusted.contains_key(id)
                            && matches!(self.links[id].dev.os.as_str(), "Windows" | "macOS")
                    );
                    if let Some(screen) = l.screens.iter().find(|s| s.same(&self.me, &e.screen)) {
                        if let Some(q) = self.pixel(screen, screen.clamp(Point { x: e.x, y: e.y }))
                        {
                            native["x"] = json!(q.x);
                            native["y"] = json!(q.y);
                        }
                    }
                }
                self.events.send(native);
            } else {
                self.tell(
                    id,
                    Message::FocusAck {
                        epoch: epoch.to_owned(),
                        focus: e.focus,
                    },
                );
            }
        }
        if self.router.owner != id || self.router.rx_focus != e.focus {
            return Ok(());
        }
        if !entering && e.action != "move" {
            // Never surface a window for a click, key or scroll in flight.
            self.router.native_edge = false;
        }
        if e.action == "leave" {
            self.router.native_alive = None;
            self.router.native_probe = false;
            self.router.owner.clear();
            self.router.pending_native = None;
            self.events.send(json!({"kind":"release","login":login}));
            return Ok(());
        }
        if e.action == "key_enter" {
            return Ok(());
        }
        if e.action == "mouse_action" {
            if self.os != "Android"
                || !l.keys
                || !l.mouse
                || !e.down
                || !matches!(e.code, 1 | 2 | 5 | 6 | 8 | 10 | 11 | 12 | 13 | 14)
                || !l.screens.iter().any(|s| s.same(&self.me, &e.screen))
            {
                return Ok(());
            }
        } else if e.action == "key" {
            if !l.keys || (!l.mouse && !keyonly) || !(1..=65535).contains(&e.code) {
                return Ok(());
            }
        } else {
            if !l.mouse {
                return Ok(());
            }
            let Some(screen) = l.screens.iter().find(|s| s.same(&self.me, &e.screen)) else {
                return Ok(());
            };
            let p = screen.clamp(Point { x: e.x, y: e.y });
            // Buttons include absolute coordinates for packet loss recovery.
            // Reposting an unchanged point before up synthesizes a drag on macOS.
            if entering
                || !self
                    .router
                    .rx_point
                    .as_ref()
                    .is_some_and(|(name, point)| name == &screen.id && *point == p)
            {
                self.move_event(screen, p, false);
                self.router.rx_point = Some((screen.id.clone(), p));
            }
            if entering || e.action == "move" {
                return Ok(());
            }
            if !(e.action == "button" && (1..=5).contains(&e.code) || e.action == "scroll") {
                return Ok(());
            }
        }
        self.events.send(
            json!({"kind":"input","action":e.action,"code":e.code,"down":e.down,"dx":e.dx,"dy":e.dy,
            "manual_key":e.manual_key && e.action=="key" && self.os=="macOS" && !login && l.keys && l.mouse
                && self.saved.login_device==id && !self.guest(id) && self.saved.trusted.get(id).is_some_and(|d|d.os=="Windows"),
            "epoch":epoch,"login_generation":self.login_generation,"login":login,"adapt":self.saved.prefs.adapt_keys && !login,"os":self.links[id].dev.os}),
        );
        Ok(())
    }
    pub(crate) fn windows_route(&self, token: u64) -> bool {
        let id = &self.router.owner;
        self.os == "Windows"
            && self.native_ack
            && token == self.native_token
            && self.receiver_ready
            && (!self.screen_off || self.windows_login_receiver())
            && self.saved.prefs.control
            && !id.is_empty()
            && self.saved.layout.origin() == id
            && self.authorized(id, &self.saved.layout.epoch)
    }
    pub(crate) fn probe_native(&self, token: u64) -> bool {
        self.windows_route(token)
            && self
                .router
                .pending_native
                .is_some_and(|t| t.elapsed() < Duration::from_millis(450))
    }
    pub(crate) fn reject_native(&mut self, token: u64) -> Option<bool> {
        if !self.windows_route(token)
            || (self.router.pending_native.is_none() && self.router.native_alive.is_none())
        {
            return None;
        }
        let edge = self.router.native_edge && self.probe_native(token);
        self.input_health.pointer_blocked += 1;
        self.input_health.blocked_edges += u64::from(edge);
        // Keep the route withdrawn long enough for a pending foreground
        // change. Without this, one push at 125 Hz can trigger 50 entries.
        self.pointer_blocked_until = Some(Instant::now() + Duration::from_millis(1350));
        self.withdraw_native(true);
        Some(edge)
    }
    pub(crate) fn confirm_native(&mut self, token: u64) -> bool {
        if token != self.native_token || !self.native_ack {
            return false;
        }
        let Some(since) = self.router.pending_native.take() else {
            return false;
        };
        let id = &self.router.owner;
        let epoch = &self.saved.layout.epoch;
        if since.elapsed() >= Duration::from_millis(450)
            || !self.receiver_ready
            || !self.saved.prefs.control
            || self.screen_off && !(self.login_receiver() || self.windows_login_receiver())
            || !self.authorized(id, epoch)
            || self.saved.layout.origin() != id
            || !self.tell(
                id,
                Message::FocusAck {
                    epoch: epoch.clone(),
                    focus: self.router.rx_focus,
                },
            )
        {
            self.abandon_native();
            return false;
        }
        self.router.native_alive = Some(Instant::now());
        self.input_health.native_confirmed += 1;
        true
    }
    pub(crate) fn native_alive(&mut self, token: u64) -> bool {
        if token != self.native_token
            || !self.router.native_probe
            || self.router.native_alive.is_none()
            || self.router.owner.is_empty()
        {
            return false;
        }
        self.router.native_alive = Some(Instant::now());
        self.router.native_probe = false;
        true
    }
    fn abandon_native(&mut self) {
        self.input_health.native_timeouts += 1;
        self.withdraw_native(false);
    }
    fn withdraw_native(&mut self, blocked: bool) {
        if (blocked || self.router.native_alive.is_some()) && !self.router.owner.is_empty() {
            // The transport can still be healthy while an application stops
            // servicing events. Withdraw the route for this peer only. The
            // next isolated enter still needs a fresh native confirmation.
            let mut unavailable = self.info();
            unavailable.control = false;
            unavailable.pointer_blocked = blocked;
            unavailable.login_session.clear();
            unavailable.login_input = false;
            self.tell(&self.router.owner, Message::Info(unavailable));
            if !blocked {
                self.tell(&self.router.owner, Message::Info(self.info()));
            }
        }
        self.events.discard_input();
        self.release_input();
    }
    pub fn focus_ack(&mut self, id: &str, epoch: &str, focus: u64) {
        if self.authorized(id, epoch)
            && self.router.focus == focus
            && (self.router.focus_id(self) == id || self.router.last_key_target == id)
        {
            if let Some(t) = self.router.pending.take() {
                let elapsed = t.elapsed().as_micros().min(u32::MAX as u128) as u32;
                self.input_health.confirmed += 1;
                self.input_health.last_ack_us = elapsed;
                self.input_health.max_ack_us = self.input_health.max_ack_us.max(elapsed);
                // QUIC datagrams can overtake the ordered enter message.
                // Reconcile the latest position as soon as the receiver is
                // ready, without replaying intermediate motion or buttons.
                self.flush_motion_tail();
                if self.router.latencies.len() == 4096 {
                    self.router.latencies.drain(..2048);
                }
                self.router.latencies.push(elapsed);
            }
        }
    }
    pub fn input_tick(&mut self) {
        self.drain_local_buttons();
        if let Some(last) = self.router.native_alive {
            if last.elapsed() >= Duration::from_millis(1500) {
                self.abandon_native();
                return;
            }
            if !self.router.native_probe && last.elapsed() >= Duration::from_millis(600) {
                self.router.native_probe = true;
                self.events
                    .send(json!({"kind":"native_poll","token":self.native_token}));
            }
        }
        if self
            .router
            .pending_native
            .is_some_and(|t| t.elapsed() >= Duration::from_millis(450))
        {
            self.abandon_native();
            return;
        }
        if self
            .router
            .pending
            .is_some_and(|t| t.elapsed() > Duration::from_millis(650))
        {
            self.input_health.timeouts += 1;
            self.release_input();
            self.notify("对方未确认接管，已回到本机");
            return;
        }
        if !self.source() {
            return;
        }
        if self
            .router
            .clip_transition
            .as_ref()
            .is_some_and(|(_, _, t)| t.elapsed() > Duration::from_millis(180))
        {
            let (from, to, _) = self.router.clip_transition.take().unwrap();
            if self.router.focus_id(self) == to {
                if from == self.me {
                    self.ask_clipboard(&to, false)
                } else {
                    self.tell(
                        &from,
                        Message::ShareTo {
                            epoch: self.saved.layout.epoch.clone(),
                            to,
                        },
                    );
                }
            }
        }
    }
}

#[cfg(test)]
mod ordering_tests {
    use super::Router;
    #[test]
    fn reordered_pointer_cannot_drag_past_release() {
        let mut router = Router {
            rx_focus: 5,
            rx_seq: 10,
            ..Default::default()
        };
        assert!(router.accept_motion(5, 11, Some(10)));
        assert!(!router.accept_motion(5, 14, Some(13)));
        assert!(router.accept_motion(5, 12, Some(10)));
        router.rx_seq = 13;
        assert!(!router.accept_motion(5, 12, Some(10)));
        assert!(router.accept_motion(5, 14, Some(13)));
        assert!(!router.accept_motion(4, 15, None));
        assert!(router.accept_motion(5, 15, None));
    }
}

#[cfg(test)]
mod wake_edge_tests {
    use super::*;
    fn screen(node: &str, x: i32, y: i32) -> Screen {
        Screen {
            node: node.into(),
            id: "one".into(),
            x,
            y,
            w: 100,
            h: 100,
        }
    }
    #[test]
    fn a_live_wake_needs_its_own_link_to_end_before_rearming() {
        let mut wake = WakeAttempt {
            from: 0,
            target: 1,
            peer: "tablet".into(),
            marker: "same".into(),
            epoch: "current".into(),
            until: Instant::now() + Duration::from_secs(7),
            waiting_for_disconnect: true,
            announced: false,
        };
        assert!(!wake.disconnected("other"));
        assert!(wake.waiting_for_disconnect);
        assert!(wake.disconnected("tablet"));
        assert!(!wake.waiting_for_disconnect);
        assert!(!wake.disconnected("tablet"));
    }
    #[test]
    fn wake_tolerates_edge_jitter_only_on_the_original_shared_segment() {
        let source = screen("desktop", 0, 0);
        for (target, contact, recoil, away, partial) in [
            (
                screen("tablet", 100, 50),
                (99., 68.),
                (95., 90.),
                (84., 83.),
                (99., 49.),
            ),
            (
                screen("tablet", -100, 50),
                (0., 68.),
                (5., 90.),
                (16., 83.),
                (1., 49.),
            ),
            (
                screen("tablet", 50, 100),
                (68., 99.),
                (90., 95.),
                (83., 84.),
                (49., 99.),
            ),
            (
                screen("tablet", 50, -100),
                (68., 0.),
                (90., 5.),
                (83., 16.),
                (49., 1.),
            ),
        ] {
            let map = [source.clone(), target];
            let wake = WakeAttempt {
                from: 0,
                target: 1,
                peer: "tablet".into(),
                marker: String::new(),
                epoch: "same".into(),
                until: Instant::now() + Duration::from_secs(7),
                waiting_for_disconnect: false,
                announced: false,
            };
            let sample = |(x, y)| Passage {
                index: 0,
                crossed: false,
                point: Point { x, y },
            };
            for p in [contact, recoil] {
                assert!(wake.at_edge(&map, "same", 0, &sample(p)));
                assert!(!wake.at_edge(&map, "changed", 0, &sample(p)));
                assert!(!wake.at_edge(&map, "same", 1, &sample(p)));
            }
            for p in [away, partial] {
                assert!(!wake.at_edge(&map, "same", 0, &sample(p)));
            }
            let mut crossed = sample(contact);
            crossed.crossed = true;
            crossed.index = 1;
            assert!(wake.at_edge(&map, "same", 0, &crossed));
            crossed.index = 2;
            assert!(!wake.at_edge(&map, "same", 0, &crossed));
        }
    }
}
