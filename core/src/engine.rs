use crate::{
    events::Events,
    geometry::{self, Screen},
    model::*,
    network::{self, Discovery, Shared},
    security::{Identity, PORT},
    state::State,
};
use anyhow::{bail, ensure, Context, Result};
use fs2::FileExt;
use parking_lot::Mutex;
use quinn::Endpoint;
use serde_json::{json, Value};
use std::sync::atomic::{AtomicU8, Ordering};
use std::{fs::OpenOptions, path::PathBuf, sync::Arc, time::Duration};
use tokio::runtime::Runtime;

pub struct Engine {
    pub state: Shared,
    pub events: Arc<Events>,
    ep: Endpoint,
    addresses: Mutex<Option<(std::time::Instant, Vec<String>)>>,
    discovery: Mutex<Option<Discovery>>,
    runtime: Option<Runtime>,
    _lock: std::fs::File,
    hook_route: Arc<AtomicU8>,
    deferred_buttons: Arc<crate::input::DeferredButtons>,
    recovery: Arc<AtomicU8>,
}
// A missed transition ends the current capture. Only the user's stop request
// may turn that recovery into a persistent pause, even if both arrive together.
const RETURN_LOCAL: u8 = 1;
const EMERGENCY_STOP: u8 = 2;
impl Engine {
    pub fn open(cfg: Config) -> Result<Self> {
        let ident = Identity::decode(&cfg.identity).context("读取本机身份失败")?;
        let me = ident.id()?;
        ensure!(cfg.dir.is_absolute(), "缺少本机配置目录");
        std::fs::create_dir_all(&cfg.dir)?;
        let lock = OpenOptions::new()
            .read(true)
            .write(true)
            .create(true)
            .truncate(false)
            .open(cfg.dir.join("screenweave.lock"))?;
        lock.try_lock_exclusive().context("应用已运行")?;
        let rt = tokio::runtime::Builder::new_multi_thread()
            .enable_all()
            .worker_threads(2)
            .thread_name("sw-net")
            .build()?;
        let guard = rt.enter();
        let addr = if cfg.addr.is_empty() {
            format!("0.0.0.0:{PORT}")
        } else {
            cfg.addr.clone()
        };
        let ep = ident.bind(addr.parse()?)?;
        let discover = cfg.discover.unwrap_or(true);
        let login_host = cfg.login_host;
        let events = Arc::new(Events::default());
        let state = Arc::new(Mutex::new(State::new(
            cfg,
            me,
            ep.local_addr()?,
            events.clone(),
        )?));
        state.lock().handle = Arc::downgrade(&state);
        {
            let mut s = state.lock();
            // A boot/login-screen host never publishes the local Agent port.
            if !login_host
                && s.saved.agent_local
                && s.os != "Android"
                && s.enable_agent_port(true).is_err()
            {
                s.notify("本机 Agent 接口未启动，请在连接与权限中重试");
            }
        }
        let discovery = if discover {
            match network::discover(state.clone()) {
                Ok(d) => Some(d),
                Err(_) => {
                    state.lock().notify("自动发现暂不可用，可手动输入地址");
                    None
                }
            }
        } else {
            None
        };
        network::start(state.clone(), ep.clone(), discovery.as_ref());
        drop(guard);
        let (hook_route, deferred_buttons) = {
            let s = state.lock();
            (s.hook_route.clone(), s.deferred_buttons.clone())
        };
        Ok(Self {
            state,
            events,
            ep,
            addresses: Mutex::new(None),
            discovery: Mutex::new(discovery),
            runtime: Some(rt),
            _lock: lock,
            hook_route,
            deferred_buttons,
            recovery: Default::default(),
        })
    }
    pub fn view(&self) -> Value {
        // Interface enumeration can block, particularly on Windows with VPNs.
        // It must never take the same lock as keyboard/mouse routing.
        let mut cached = self.addresses.lock();
        if cached
            .as_ref()
            .is_none_or(|(at, _)| at.elapsed() >= Duration::from_secs(10))
        {
            let addr = self.state.lock().addr;
            let ips = network::local_addresses(addr);
            *cached = Some((std::time::Instant::now(), ips));
        }
        self.state.lock().view(&cached.as_ref().unwrap().1)
    }
    #[cfg(target_os = "macos")]
    pub(crate) fn mouse_captured(&self) -> bool {
        self.hook_route.load(Ordering::Acquire) & 1 != 0
    }

    pub fn wait(&self, ms: u64) -> Option<Value> {
        self.events.wait(ms)
    }
    #[allow(clippy::too_many_arguments)] // mirrors the C ABI
    pub fn input(
        &self,
        kind: i32,
        x: f64,
        y: f64,
        dx: f64,
        dy: f64,
        code: i32,
        down: bool,
    ) -> bool {
        // Never block a system input hook behind a slow disk operation.
        let Some(mut s) = self.state.try_lock_for(Duration::from_millis(4)) else {
            // Suppress a captured event locally. A missed key/button transition
            // must release the other end even when the disk is temporarily busy.
            let mask = self.hook_route.load(Ordering::Acquire);
            let captured = mask & if kind == 3 { 2 } else { 1 } != 0;
            let action = match kind {
                4 => EMERGENCY_STOP,
                1 | 8 if !captured && (kind == 1 || !down) => {
                    self.deferred_buttons.remember(code, down);
                    return false;
                }
                8 => return false, // local reconciliation never owns a captured release
                1 | 3 | 6 if captured => RETURN_LOCAL,
                _ => return captured,
            };
            if self.recovery.fetch_max(action, Ordering::AcqRel) == 0 {
                let state = self.state.clone();
                let flag = self.recovery.clone();
                if let Some(rt) = &self.runtime {
                    rt.spawn_blocking(move || {
                        let mut s = state.lock();
                        let pending = flag.swap(0, Ordering::AcqRel);
                        if s.closed {
                            return;
                        }
                        if pending == EMERGENCY_STOP {
                            s.pause(true);
                        } else if pending == RETURN_LOCAL
                            && s.hook_route.load(Ordering::Acquire) != 0
                        {
                            s.input_health.busy_returns += 1;
                            s.release_input();
                            s.notify("已回到本机，可直接移入其他设备");
                        }
                    });
                }
            }
            return captured || kind == 4;
        };
        if s.closed {
            return false;
        }
        // Don't send more keys or a drag to the old target before its queued
        // release. A physical emergency stop always has priority.
        if self.recovery.load(Ordering::Acquire) != 0 {
            if kind == 4 {
                self.recovery.store(0, Ordering::Release);
                s.pause(true);
                return true;
            }
            return kind != 8
                && self.hook_route.load(Ordering::Acquire) & if kind == 3 { 2 } else { 1 } != 0;
        }
        s.drain_local_buttons();
        let prior_due = s.router.edge_wait.as_ref().map(|w| w.due);
        let prior_tail = s.router.motion_tail.map(|t| t.seq);
        if !matches!(kind, 0 | 5 | 7 | 8) {
            s.router.edge_wait = None;
            s.router.wake_attempt = None;
        }
        let consumed = match kind {
            0 => s.motion(x, y, dx, dy),
            // Captured deltas have no local coordinates. Android may still
            // deliver samples after the cursor returned and before its window
            // acknowledged the capture release. Never treat those as (0,0).
            5 if s.router.remote(&s) => s.motion(0., 0., dx, dy),
            7 => s.clipped_edge(x, y, dx, dy),
            8 if !down => s.repair_local_button(code),
            1 => s.button(code, down),
            6 => s.side_shortcut(code, down),
            2 => s.scroll(dx, dy),
            3 => s.key(code, down),
            4 => {
                s.pause(true);
                true
            }
            _ => false,
        };
        s.refresh_hook_route();
        if let Some(due) = s
            .router
            .edge_wait
            .as_ref()
            .map(|w| w.due)
            .filter(|due| Some(*due) != prior_due)
        {
            if let Some(rt) = &self.runtime {
                let state = self.state.clone();
                rt.spawn(async move {
                    tokio::time::sleep_until(due.into()).await;
                    state.lock().finish_edge_wait(due);
                });
            }
        }
        if let (Some(rt), Some(tail)) = (
            &self.runtime,
            s.router.motion_tail.filter(|t| Some(t.seq) != prior_tail),
        ) {
            let state = s.handle.clone();
            rt.spawn(async move {
                let mut due = tail.due;
                loop {
                    tokio::time::sleep_until(due.into()).await;
                    let Some(state) = state.upgrade() else { return };
                    let next = state.lock().finish_motion_tail(tail.seq);
                    let Some(next) = next else { return };
                    due = next;
                }
            });
        }
        consumed
    }
    pub fn command(&self, v: Value) -> Result<Value> {
        let _guard = self.runtime.as_ref().context("已关闭")?.enter();
        let op = v["op"].as_str().context("缺少操作")?;
        let id = v["id"].as_str().unwrap_or_default();
        let to = v["to"].as_str().unwrap_or_default();
        if op == "state" {
            return Ok(self.view());
        }
        if matches!(op, "network_changed" | "suspend" | "pairing") {
            *self.addresses.lock() = None;
        }
        if op == "bt_open" {
            return crate::bluetooth::open(
                self.state.clone(),
                self.ep.clone(),
                v["dial"].as_bool().context("请选择蓝牙连接方向")?,
            );
        }
        if op == "connect" {
            let addr = network::parse_addr(v["addr"].as_str().context("请输入地址")?)?;
            let expected = if id.is_empty() {
                None
            } else {
                ensure!(valid_id(id), "设备标识错误");
                Some(id.into())
            };
            network::dial(self.state.clone(), self.ep.clone(), addr, expected, true)?;
            return Ok(json!({"ok":true}));
        }
        let mut s = self.state.lock();
        ensure!(!s.closed, "连接已关闭");
        let b = |k: &str| v[k].as_bool().context("开关值无效");
        let strv = |k: &str| v[k].as_str().context("请填写完整");
        let iv = |k: &str| {
            v[k].as_i64()
                .and_then(|n| i32::try_from(n).ok())
                .context("坐标无效")
        };
        let paths = || serde_json::from_value::<Vec<PathBuf>>(v["paths"].clone());
        let manual = v["manual"].as_bool().unwrap_or(false);
        match op {
            "agent_grant" => s.grant_agent(id, b("enabled")?)?,
            #[cfg(not(target_os = "android"))]
            "agent_setup" => s.check_codex(b("connect")?)?,
            #[cfg(not(target_os = "android"))]
            "mcp_config" => {
                s.ensure_agent_setup()?;
                let dir = s.dir.clone();
                drop(s);
                return crate::agent_setup::mcp_config(&dir, v.get("format"));
            }
            "agent_local" => s.enable_agent_port(b("enabled")?)?,
            "agent_run" => return s.run_agent(&v, false),
            "agent_resolve" => return s.resolve_agent(&v),
            "agent_done" => s.finish_agent(&v)?,
            "agent_result" => return s.agent_result(strv("request")?),
            "bt_close" => s.close_bridge(Some(strv("instance")?)),
            "pairing" => {
                s.pairing_open(b("enabled")?)?;
                if let Some(temporary) = v["temporary"].as_bool().filter(|_| s.pairing) {
                    s.set_guest_mode(temporary)?;
                }
            }
            "temporary" => s.set_guest_mode(b("enabled")?)?,
            "end_guest" => s.end_guest(id)?,
            "refresh_pin" => s.refresh_pin()?,
            "verify_pin" => s.verify_pin(id, strv("pin")?)?,
            "approve" => {
                let link = s.links.get(id).context("配对请求已过期")?;
                ensure!(
                    !link.active && link.code == strv("code")?,
                    "本次配对校验码不符"
                );
                s.approve(id)?
            }
            "reject" => {
                if let Some(p) = s.links.get(id).filter(|p| !p.active) {
                    p.send(Message::Reject);
                    p.close();
                }
                s.events.changed()
            }
            "forget" => {
                if s.guest(id) {
                    s.end_guest(id)?;
                    return Ok(json!({"ok":true}));
                }
                ensure!(s.saved.trusted.contains_key(id), "设备不在配对列表中");
                s.saved.trusted.remove(id);
                s.saved.agent_allowed.remove(id);
                if s.saved.login_device == id {
                    s.saved.login_device.clear();
                    s.saved.login_mouse_configured = true;
                }
                crate::profiles::remove_device(&mut s.saved.profiles, id);
                s.saved
                    .positions
                    .retain(|k, _| !k.starts_with(&format!("{id}/")));
                s.recovering.remove(id);
                s.sleeping_peers.remove(id);
                s.saved.tablet_sleep.remove(id);
                s.transfers.forget(id);
                if let Some(p) = s.links.get(id) {
                    let c = p.conn.stable_id();
                    s.disconnected(id, c, "已取消配对")
                }
                if s.saved.trusted.is_empty() {
                    s.reset();
                    s.saved.layout.lead = s.me.clone();
                    s.saved.layout.source.clear();
                    s.saved.layout.target.clear();
                    s.saved.layout.paused = true;
                    s.lead_ready = true;
                    s.rebuild(true);
                } else if s.saved.layout.lead == id {
                    s.lead_ready = false;
                    s.reset()
                }
                s.persist()
            }
            "pause" => s.pause(b("paused")?),
            "network_changed" => s.refresh_network(),
            "wake_display" => {
                ensure!(s.request_wake(id), "当前设备不能唤醒这块屏幕");
            }
            "login_device" => {
                ensure!(
                    matches!(s.os.as_str(), "macOS" | "Android")
                        && !s.screen_off
                        && !s.local_stop(),
                    "请先在本机解锁后再设置"
                );
                ensure!(
                    id.is_empty()
                        || (!s.guest(id)
                            && s.saved.trusted.get(id).is_some_and(|d| d.os == "Windows")
                            && s.saved.prefs.control
                            && s.receiver_ready),
                    "请选择已长期配对的 Windows，并开启接收键鼠"
                );
                s.saved.login_device = id.to_owned();
                s.saved.login_mouse_configured = true;
                s.persist();
            }
            "windows_session" => {
                ensure!(s.os == "Windows", "仅适用于 Windows 会话");
                s.windows_session(b("locked")?)?;
            }
            "windows_login" => {
                ensure!(s.os == "Windows", "仅适用于 Windows 登录界面");
                s.set_windows_login(b("enabled")?);
            }
            "windows_login_ready" => {
                ensure!(s.os == "Windows", "仅适用于 Windows 登录界面");
                s.set_windows_login_ready(b("enabled")?);
            }
            "screen_off" => {
                // A generic display or power event is never evidence of
                // a successful unlock of the interactive Windows session.
                ensure!(!s.windows_locked(), "请先在 Windows 本机解锁");
                let off = b("enabled")?;
                let wake = off
                    && matches!(s.os.as_str(), "macOS" | "Android")
                    && v["wake"].as_bool().unwrap_or(false);
                let locked = off
                    && !wake
                    && matches!(s.os.as_str(), "macOS" | "Android")
                    && v["locked"] == true;
                let hint = v["wake_hint"].as_str().unwrap_or_default();
                ensure!(
                    hint.is_empty() || (wake && s.os == "Android" && valid_wake_hint(hint)),
                    "息屏重连标记无效"
                );
                if s.screen_off != off || s.wake_display != wake || s.locked != locked {
                    s.login_generation = s.login_generation.wrapping_add(1);
                    s.locked = locked;
                    s.login_session = if locked { token() } else { String::new() };
                    s.wake_display = wake;
                    s.wake_hint = hint.into();
                    if off {
                        s.pairing_open(false)?;
                    }
                    s.screen_off = off;
                    s.reset();
                    s.broadcast(Message::Info(s.info()));
                    s.next_dial = std::time::Instant::now();
                    s.next_ping = s.next_dial;
                    if !off && !s.leader() {
                        s.tell(&s.saved.layout.lead, Message::RequestLayout);
                    }
                } else if s.wake_hint != hint {
                    // NSD finishes registering after the screen-off broadcast.
                    // This does not change any input or login authority.
                    s.wake_hint = hint.into();
                    s.broadcast(Message::Info(s.info()));
                }
            }
            "suspend" => {
                s.suspended = b("enabled")?;
                if s.suspended {
                    s.close_bridge(None);
                    s.pairing_open(false)?;
                    s.reset();
                    s.broadcast(Message::Info(s.info()));
                    if s.leader() {
                        let mut l = s.saved.layout.clone();
                        l.paused = true;
                        l.epoch = token();
                        s.broadcast(Message::Layout(l));
                    }
                    for p in s.links.values() {
                        p.close()
                    }
                } else {
                    s.next_dial = std::time::Instant::now();
                    if s.leader() {
                        s.rebuild(true)
                    }
                }
                s.events.changed()
            }
            "native_alive" => {
                let token = v["token"].as_u64().context("缺少接管序号")?;
                return Ok(json!({"ok":s.native_alive(token)}));
            }
            "native_probe" => {
                let token = v["token"].as_u64().context("缺少接管序号")?;
                return Ok(json!({"ok":s.probe_native(token)}));
            }
            "native_reject" => {
                let token = v["token"].as_u64().context("缺少接管序号")?;
                let rejected = s.reject_native(token);
                return Ok(json!({"ok":rejected.is_some(),"edge":rejected.unwrap_or(false)}));
            }
            "admin_input_status" => {
                ensure!(s.os == "Windows", "仅供 Windows 接收端使用");
                // Observational only. This command never grants privileges.
                let health = &mut s.input_health;
                match v["result"].as_str() {
                    Some("started") => health.admin_sessions += 1,
                    Some("closed") => health.admin_ended += 1,
                    Some("canceled") => health.admin_canceled += 1,
                    Some("start_failed") => health.admin_start_failed += 1,
                    Some("connect_failed") => health.admin_connect_failed += 1,
                    Some("verify_failed") => health.admin_verify_failed += 1,
                    _ => bail!("未知的授权状态"),
                }
                return Ok(json!({"ok":true}));
            }
            "pointer_recovery" => {
                ensure!(s.os == "Windows", "仅供 Windows 接收端使用");
                let health = &mut s.input_health;
                // Only fixed status codes cross the local diagnostics port.
                // No application, window, cursor or key data is retained.
                match v["result"].as_str() {
                    Some("target_changed") => health.target_changes += 1,
                    Some("input_delayed") => health.input_delays += 1,
                    Some("input_refused") => health.input_refusals += 1,
                    Some("writer_lost") => health.writer_losses += 1,
                    Some("position_mismatch") => health.position_mismatches += 1,
                    Some("position_restored") => health.position_recoveries += 1,
                    Some("attempt") => health.recovery_attempts += 1,
                    Some("fallback") => health.recovery_fallbacks += 1,
                    Some("confirmed") => health.recovery_confirmed += 1,
                    Some("not_edge") => health.recovery_not_edge += 1,
                    Some("moved" | "changed") => health.recovery_moved += 1,
                    Some("disabled" | "restricted" | "ordinary") => health.recovery_restricted += 1,
                    Some("held" | "cooldown" | "expired" | "busy") => health.recovery_busy += 1,
                    Some("refused") => health.recovery_refused += 1,
                    _ => bail!("未知的恢复状态"),
                }
                return Ok(json!({"ok":true}));
            }
            "native_confirm" => {
                let token = v["token"].as_u64().context("缺少接管序号")?;
                let accepted = s.confirm_native(token);
                if accepted
                    && s.input_health.admin_sessions > s.input_health.admin_ended
                    && v["admin_landing"] == true
                {
                    s.input_health.admin_landings += 1;
                }
                return Ok(json!({"ok":accepted}));
            }
            "receiver_ready" => {
                let ready = b("enabled")? && !s.windows_locked();
                if v["native_ack"] == true {
                    s.native_ack = true;
                }
                // Lock-screen reception is owned by windows_login_ready and
                // windows_session; an ordinary desktop readiness callback
                // neither enables nor clears it.
                let login_mode = s.os == "Windows" && s.locked && s.login_enabled && s.login_ready;
                if !login_mode && s.receiver_ready != ready {
                    s.receiver_ready = ready;
                    if !ready {
                        match v["reason"].as_str() {
                            Some("physical") => s.input_health.local_click_returns += 1,
                            Some("permission") => s.input_health.permission_losses += 1,
                            Some("stale") => s.input_health.stale_input_returns += 1,
                            Some("desktop") => s.input_health.desktop_interruptions += 1,
                            _ => {}
                        }
                        s.events.discard_input();
                        s.release_input();
                    }
                    s.broadcast(Message::Info(s.info()));
                    s.events.changed();
                }
            }
            "windows_login_edge" => {
                let n = |k: &str| v[k].as_f64().context("缺少鼠标位置");
                let hit = s.windows_login_edge(strv("id")?, n("x")?, n("y")?, n("dx")?, n("dy")?);
                return Ok(json!({"ok":true,"hit":hit}));
            }
            "cursor_lock" => {
                let enabled = v["enabled"].as_bool().context("请选择光标锁定状态")?;
                ensure!(
                    !enabled || s.source() && s.saved.layout.mouse,
                    "请在当前键鼠来源锁定光标"
                );
                s.lock_cursor(enabled);
            }
            "prefs" => {
                let mut original = serde_json::to_value(&s.saved.prefs)?;
                for (k, value) in v["values"].as_object().context("缺少偏好设置")? {
                    ensure!(original.get(k).is_some(), "无法识别的选项");
                    original[k] = value.clone();
                }
                let prefs: Prefs = serde_json::from_value(original)?;
                ensure!(
                    prefs.edge_delay_ms <= 1000 && prefs.corner_size <= 128,
                    "切屏延迟或边角范围超出限制"
                );
                ensure!(prefs.inbox.is_absolute(), "接收目录无效");
                if s.saved.first_pair_defaults {
                    let before = s.saved.first_pair_overrides.len();
                    for key in ["control", "clipboard", "manual_text", "files"] {
                        if v["values"].get(key).is_some() {
                            s.saved.first_pair_overrides.insert(key.to_owned());
                        }
                    }
                    if before != s.saved.first_pair_overrides.len() {
                        s.persist();
                    }
                }
                if prefs != s.saved.prefs {
                    s.router.edge_wait = None;
                    if prefs.scroll_lock != s.saved.prefs.scroll_lock {
                        s.lock_cursor(false);
                    }
                    if !prefs.control {
                        s.assistant.clear();
                    }
                    if prefs.control != s.saved.prefs.control
                        || prefs.adapt_keys != s.saved.prefs.adapt_keys
                    {
                        s.release_input()
                    }
                    let old = s.saved.prefs.clone();
                    s.saved.prefs = prefs;
                    s.clear_disabled(&old);
                    s.broadcast(Message::Info(s.info()));
                    s.persist();
                }
            }
            "displays" => s.set_displays(serde_json::from_value(v["displays"].clone())?)?,
            "identify" => {
                ensure!(s.leader(), "请在主设备识别屏幕");
                s.events.send(json!({"kind":"identify"}));
                s.broadcast(Message::Identify)
            }
            "profile_create" | "profile_select" | "profile_rename" | "profile_delete" => {
                s.edit_profile(op, &v)?
            }
            "layout" => {
                ensure!(s.leader(), "只有主设备可以调整屏幕");
                let mut l = s.saved.layout.clone();
                if v.get("source").is_some() {
                    let source = strv("source")?;
                    ensure!(
                        source.is_empty()
                            || source == s.me
                            || s.live(source) && s.saved.trusted.contains_key(source),
                        "键鼠来源不在线"
                    );
                    l.source = source.into();
                }
                if v.get("target").is_some() {
                    let target = strv("target")?;
                    ensure!(target.is_empty() || s.live(target), "键盘接收设备不在线");
                    l.target = target.into()
                }
                if l.target == l.origin() {
                    l.target.clear()
                }
                if v.get("mouse").is_some() {
                    l.mouse = b("mouse")?
                }
                if v.get("keys").is_some() {
                    l.keys = b("keys")?
                }
                if v.get("screens").is_some() {
                    let map: Vec<Screen> = serde_json::from_value(v["screens"].clone())?;
                    ensure!(
                        map.len() == l.screens.len()
                            && map.iter().all(|a| l
                                .screens
                                .iter()
                                .any(|b| b.same(&a.node, &a.id) && b.w == a.w && b.h == a.h)),
                        "屏幕已变化，请重新排列"
                    );
                    geometry::check(&map)?;
                    l.screens = map
                }
                if l != s.saved.layout {
                    let changed_origin = l.origin() != s.saved.layout.origin();
                    if !changed_origin && l.screens != s.saved.layout.screens {
                        s.undo = Some(s.saved.layout.screens.clone())
                    }
                    s.release_input();
                    let previous = std::mem::replace(&mut s.saved.layout, l);
                    if changed_origin {
                        s.undo = None;
                        let supplied = v.get("screens").map(|_| s.saved.layout.screens.clone());
                        if let Err(err) = s.load_arrangement() {
                            s.saved.layout = previous;
                            return Err(err);
                        }
                        if let Some(map) = supplied {
                            s.saved.layout.screens = map
                        }
                    }
                    s.update_layout()
                }
            }
            "place" => {
                ensure!(s.leader(), "请在主设备上排列屏幕");
                let prev = s.saved.layout.screens.clone();
                let connected = geometry::place(
                    &mut s.saved.layout.screens,
                    strv("node")?,
                    id,
                    iv("x")?,
                    iv("y")?,
                    iv("snap").unwrap_or(60),
                )?;
                if prev == s.saved.layout.screens {
                    return Ok(json!({"ok":true}));
                }
                s.undo = Some(prev);
                s.update_layout();
                s.notify(if connected {
                    "已保存屏幕布局"
                } else {
                    "部分屏幕没有相接，请将屏幕边缘靠齐"
                })
            }
            "reset_layout" => {
                ensure!(s.leader(), "请在主设备上操作");
                let prev = s.saved.layout.screens.clone();
                s.saved.positions.clear();
                s.saved.layout.screens.clear();
                s.rebuild(true);
                if prev != s.saved.layout.screens {
                    s.undo = Some(prev);
                }
            }
            "undo_layout" => {
                ensure!(s.leader(), "只有主设备可以撤销布局");
                let previous = s.undo.take().context("当前没有可撤销的排列")?;
                let current = &s.saved.layout.screens;
                ensure!(
                    previous.len() == current.len()
                        && previous.iter().all(|p| current
                            .iter()
                            .any(|c| c.same(&p.node, &p.id) && c.w == p.w && c.h == p.h)),
                    "显示器已变化，请重新排列"
                );
                geometry::check(&previous)?;
                s.saved.layout.screens = previous;
                s.update_layout();
                s.notify("已撤销上一次排列")
            }
            "request_lead" => {
                ensure!(
                    s.tell(&s.saved.layout.lead, Message::RequestLead),
                    "主设备不在线"
                );
                s.notify("已请求接任主设备")
            }
            "dismiss_request" => {
                s.asking.clear();
                s.events.changed()
            }
            "lead" => {
                ensure!(
                    !s.guest(id) && !s.guest(&s.saved.layout.lead),
                    "临时连接不能交接主设备，可直接切换键鼠来源"
                );
                ensure!(
                    id == s.me || s.saved.trusted.contains_key(id) && s.live(id),
                    "请选择在线的已配对设备"
                );
                let current = s.saved.layout.lead.clone();
                if id == current && s.live(&current) && s.lead_ready {
                    return Ok(json!({"ok":true}));
                }
                if id != s.me {
                    ensure!(
                        s.links
                            .get(id)
                            .and_then(|p| p.info.as_ref())
                            .is_some_and(|i| !i.screen_off && !i.halted),
                        "请先唤醒或恢复目标设备"
                    )
                }
                if !s.leader() && s.live(&current) && s.lead_ready {
                    let capable = s.links[&current]
                        .info
                        .as_ref()
                        .is_some_and(|i| i.can_handoff);
                    ensure!(capable || id == s.me, "原主设备版本较早，请先升级该设备");
                    let msg = if capable {
                        Message::SelectLead {
                            target: id.into(),
                            epoch: s.saved.layout.epoch.clone(),
                        }
                    } else {
                        Message::RequestLead
                    };
                    ensure!(s.tell(&current, msg), "主设备不在线");
                    if !capable {
                        s.notify("原主设备版本较早，请在原主设备确认一次")
                    }
                } else {
                    s.handoff(id)
                }
            }
            "read" => {
                ensure!(s.authorized(to, &s.saved.layout.epoch), "目标不可用");
                ensure!(
                    ["text", "image", "files"]
                        .iter()
                        .any(|k| s.can_share(to, k, true)),
                    "请在两端打开剪贴板共享，并允许至少一种相同的内容类型"
                );
                s.ask_clipboard(to, true)
            }
            "share" | "send_to" => {
                // The shell supplies only an opaque menu ticket and file paths.
                // It cannot choose a protocol, infer a peer by name or auto-save.
                #[cfg(not(target_os = "android"))]
                let selected = if op == "send_to" {
                    Some(s.file_recipient(strv("ticket")?)?)
                } else {
                    None
                };
                #[cfg(target_os = "android")]
                let selected: Option<String> = {
                    ensure!(op == "share", "此平台不支持桌面右键");
                    None
                };
                let to = selected.as_deref().unwrap_or(to);
                let manual = selected.is_some() || manual;
                if let Some(epoch) = v["epoch"].as_str() {
                    ensure!(s.saved.layout.epoch == epoch, "本次交接已过期")
                }
                ensure!(
                    v.get("sensitive").and_then(Value::as_bool) != Some(true),
                    "敏感内容已跳过"
                );
                let kind = if selected.is_some() {
                    "inbox"
                } else {
                    strv("type")?
                };
                if kind == "text" {
                    s.text(to, strv("text")?, manual)?
                } else {
                    s.check_offer(to, kind, manual)?;
                    let epoch = s.saved.layout.epoch.clone();
                    let files = parking_lot::MutexGuard::unlocked(&mut s, || {
                        crate::transfer::PreparedFiles::read(paths()?)
                    })?;
                    ensure!(!s.closed && s.saved.layout.epoch == epoch, "本次交接已过期");
                    #[cfg(not(target_os = "android"))]
                    if selected.is_some() {
                        ensure!(
                            s.file_recipient(strv("ticket")?)? == to,
                            "设备连接已变化，未发送"
                        );
                    }
                    let transfer = s.offer_files(to, kind, files, manual)?;
                    if let Some(stamp) = v["stamp"].as_u64().filter(|_| selected.is_none()) {
                        s.bind_clipboard(&transfer, stamp)
                    }
                    return Ok(json!({"ok":true,"transfer":transfer}));
                }
            }
            "confirm_file" => s.confirm_file(id, v["stamp"].as_u64()),
            "paste" | "accept_file" => {
                let inbox = op == "accept_file";
                ensure!(!inbox || !id.is_empty(), "请选择要接收的文件");
                let id = if id.is_empty() {
                    s.transfers.pending().context("尚无待粘贴文件")?
                } else {
                    id.to_owned()
                };
                if inbox {
                    ensure!(v.get("folder").is_none(), "文件中转仅使用本机接收文件夹");
                    s.fetch(&id, None, "inbox")?
                } else {
                    let path = v["folder"]
                        .as_str()
                        .filter(|s| !s.is_empty())
                        .map(PathBuf::from);
                    s.fetch(&id, path, "files")?
                }
            }
            "cancel" => s.cancel_job(id),
            "repair_input" => {
                if s.router.remote(&s) || !s.router.last_key_target.is_empty() {
                    s.input_health.remote_hook_repairs += 1;
                }
                s.input_health.hook_repairs += 1;
                s.release_input();
            }
            "release" => s.release_input(),
            "notice" => s.notify(strv("message")?),
            "metrics" => {
                let bytes: u64 = s
                    .links
                    .values()
                    .filter(|p| p.active)
                    .map(|p| {
                        let stats = p.conn.stats();
                        stats.udp_tx.bytes + stats.udp_rx.bytes
                    })
                    .sum();
                return Ok(json!({"ack_us":s.router.latencies,"quic_bytes":bytes}));
            }
            _ => bail!("未知操作"),
        }
        Ok(json!({"ok":true}))
    }
    pub fn close(&self) {
        let mut s = self.state.lock();
        if s.closed {
            return;
        }
        s.reset();
        s.closed = true;
        s.agent_port = None;
        s.close_bridge(None);
        s.broadcast(Message::Exit);
        for p in s.links.values() {
            p.close()
        }
        let _ = s.flush();
        drop(s);
        self.discovery.lock().take();
        self.ep.close(0u32.into(), b"exit");
        self.events.finish();
    }
}
impl Drop for Engine {
    fn drop(&mut self) {
        self.close();
        if let Some(rt) = self.runtime.take() {
            rt.shutdown_timeout(Duration::from_millis(500))
        }
    }
}
