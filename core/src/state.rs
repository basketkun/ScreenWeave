use crate::{
    clip::Recent, events::Events, geometry::*, input::Router, model::*, transfer::Transfers,
};
use anyhow::{bail, ensure, Context, Result};
use serde_json::{json, Value};
use std::{
    collections::{BTreeMap, HashSet},
    fs,
    net::SocketAddr,
    path::PathBuf,
    sync::Arc,
    time::{Duration, Instant, SystemTime, UNIX_EPOCH},
};

pub const LEASE: Duration = Duration::from_millis(2650);

fn supports_tablet_reconnect(platform: &str) -> bool {
    matches!(platform, "Windows" | "macOS")
}

const SLEEP_RESERVE: u64 = 12 * 60 * 60;
const IDLE_TABLET_RETRY: Duration = Duration::from_secs(60);
const IDLE_DIAL: Duration = Duration::from_secs(7);

// A discovery record can expedite an ordinary connection attempt, never
// grant input. If the first address was the cached address of a desktop
// starting up, allow one correction without resetting the cooldown.
enum DesktopHint {
    Pending,
    Cooldown {
        until: Instant,
        replaceable: Option<SocketAddr>,
    },
}

fn wall_seconds() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_secs()
}

impl TabletSleep {
    // Reject expired records and implausible future dates after a clock
    // change. Restarting the desktop never renews an Android sleep.
    fn remaining(&self, now: u64) -> Option<Duration> {
        let seconds = self.expires_at.checked_sub(now)?;
        (1..=SLEEP_RESERVE)
            .contains(&seconds)
            .then(|| Duration::from_secs(seconds))
    }
}

/// The rate limit and status belong to the running process. A saved
/// subscription alone never authorizes input or starts a wake attempt.
#[derive(Default)]
pub(crate) struct SleepingPeer {
    pub last_signal: Option<Instant>,
    pub retry_after: Option<Instant>,
    pub timed_out: bool,
}
pub struct State {
    pub(crate) codex: &'static str,
    pub(crate) assistant: crate::assistant::Assistant,
    pub(crate) agent_port: Option<crate::agent_port::LocalPort>,
    pub handle: std::sync::Weak<parking_lot::Mutex<State>>,
    pub me: Id,
    pub os: String,
    pub dir: PathBuf,
    pub addr: SocketAddr,
    pub displays: Vec<Display>,
    pub saved: Saved,
    pub events: Arc<Events>,
    pub links: BTreeMap<Id, Link>,
    pub nearby: BTreeMap<Id, Candidate>,
    desktop_hints: BTreeMap<Id, DesktopHint>,
    pub dialing: HashSet<SocketAddr>,
    pub hook_route: Arc<std::sync::atomic::AtomicU8>,
    pub(crate) deferred_buttons: Arc<crate::input::DeferredButtons>,
    pub receiver_ready: bool,
    // Runtime-only Windows login-screen receiver policy. Never persisted.
    pub login_enabled: bool,
    pub login_ready: bool,
    pub(crate) file_inbox: bool,
    pub(crate) native_ack: bool,
    pub(crate) native_token: u64,
    pub(crate) pointer_blocked_until: Option<Instant>,
    pub halted: bool,
    pub suspended: bool,
    pub screen_off: bool,
    pub wake_display: bool,
    pub(crate) wake_hint: String,
    pub locked: bool,
    pub login_session: String,
    pub login_generation: u32,
    pub last_wake: Option<Instant>,
    pub(crate) sleeping_peers: BTreeMap<Id, SleepingPeer>,
    pub recovering: BTreeMap<Id, (Instant, Vec<Display>)>,
    pub lost_heartbeats: u64,
    pub dropped_links: u64,
    pub resumes: u64,
    pub last_disconnect: &'static str,
    // Only the last affected platform, its role and a monotonic timestamp.
    // No screen IDs, addresses, device names or input data leave this process.
    last_link_loss: Option<(&'static str, bool, Instant)>,
    pub lead_ready: bool,
    pub pairing: bool,
    pub pair_temporary: bool,
    pub guest_base: Option<Box<Saved>>,
    pub(crate) bridge: Option<crate::bluetooth::Bridge>,
    pub pair_code: Option<crate::pairing::Code>,
    pub closed: bool,
    pub note: String,
    pub asking: Id,
    pub router: Router,
    pub(crate) input_health: crate::input::InputHealth,
    pub transfers: Transfers,
    pub recent: Recent,
    pub undo: Option<Vec<Screen>>,
    pub dirty: bool,
    pub next_ping: Instant,
    pub next_dial: Instant,
}
fn config_path(dir: &std::path::Path) -> PathBuf {
    dir.join("desk-v1.json")
}
impl State {
    pub fn new(cfg: Config, me: Id, addr: SocketAddr, events: Arc<Events>) -> Result<Self> {
        validate_displays(&cfg.displays)?;
        ensure!(
            cfg.dir.is_absolute() && cfg.inbox.is_absolute(),
            "需要绝对目录"
        );
        fs::create_dir_all(&cfg.dir)?;
        let path = config_path(&cfg.dir);
        let mut saved: Saved = if path.exists() {
            let data = fs::read(&path)?;
            ensure!(data.len() < 2_000_000, "设置文件过大");
            serde_json::from_slice(&data).context("布局设置无法读取，原文件已保留")?
        } else {
            Saved {
                first_pair_defaults: true,
                first_pair_start: true,
                login_mouse_configured: cfg.television,
                agent_local: matches!(cfg.os.as_str(), "macOS" | "Windows"),
                ..Saved::default()
            }
        };
        if saved.name.is_empty() {
            saved.name = clean_name(&cfg.name)
        }
        if saved.name.is_empty() {
            saved.name = cfg.os.clone()
        }
        if saved.layout.lead.is_empty() || (saved.trusted.is_empty() && saved.layout.lead != me) {
            saved.layout.lead = me.clone();
            saved.layout.source.clear();
            saved.layout.target.clear();
            saved.layout.paused = true;
        }
        if saved.prefs.inbox.as_os_str().is_empty() {
            saved.prefs.inbox = cfg.inbox.clone()
        }
        check(&saved.layout.screens)?;
        crate::profiles::validate(&saved.profiles)?;
        let lead_ready = saved.layout.lead == me;
        let mut s = Self {
            assistant: Default::default(),
            agent_port: None,
            codex: "",
            handle: Default::default(),
            me,
            os: cfg.os,
            dir: cfg.dir,
            addr,
            displays: cfg.displays,
            saved,
            events,
            links: BTreeMap::new(),
            nearby: BTreeMap::new(),
            desktop_hints: BTreeMap::new(),
            dialing: HashSet::new(),
            hook_route: Default::default(),
            deferred_buttons: Default::default(),
            receiver_ready: cfg.receiver_ready.unwrap_or(true),
            login_enabled: false,
            login_ready: false,
            file_inbox: cfg.file_inbox,
            native_ack: false,
            native_token: 0,
            pointer_blocked_until: None,
            halted: false,
            suspended: false,
            screen_off: false,
            wake_display: false,
            wake_hint: String::new(),
            locked: false,
            login_session: String::new(),
            login_generation: 0,
            last_wake: None,
            sleeping_peers: BTreeMap::new(),
            recovering: BTreeMap::new(),
            lost_heartbeats: 0,
            dropped_links: 0,
            resumes: 0,
            last_disconnect: "",
            last_link_loss: None,
            lead_ready,
            pairing: false,
            pair_temporary: false,
            guest_base: None,
            bridge: None,
            pair_code: None,
            closed: false,
            note: String::new(),
            asking: String::new(),
            router: Router::default(),
            input_health: Default::default(),
            transfers: Transfers::default(),
            recent: Recent::default(),
            undo: None,
            dirty: false,
            next_ping: Instant::now(),
            next_dial: Instant::now(),
        };
        s.restore_sleeping_tablets();
        if s.leader() {
            s.rebuild(true)
        }
        Ok(s)
    }
    pub fn leader(&self) -> bool {
        self.saved.layout.lead == self.me
    }
    pub fn local_stop(&self) -> bool {
        self.halted || self.suspended || self.closed
    }
    pub fn live(&self, id: &str) -> bool {
        id == self.me
            || self.links.get(id).is_some_and(|p| {
                p.active && p.alive.elapsed() < LEASE && p.conn.close_reason().is_none()
            })
    }
    pub(crate) fn windows_locked(&self) -> bool {
        self.os == "Windows" && self.locked
    }
    /// A workstation lock revokes the whole local interaction, not the LAN
    /// pairing. Only this computer's session notification may clear it. It
    /// never creates a lock-screen input grant or accepts a remote unlock.
    pub(crate) fn windows_session(&mut self, locked: bool) -> Result<()> {
        if locked == self.locked {
            return Ok(());
        }
        if locked {
            self.pairing_open(false)?;
            self.close_bridge(None);
            self.input_health.desktop_interruptions += u64::from(self.receiver_ready);
        }
        self.locked = locked;
        // Reuse the established non-interactive state for older peers,
        // including their file, clipboard, and Agent permission checks.
        self.screen_off = locked;
        self.login_generation = self.login_generation.wrapping_add(1);
        self.login_session.clear();
        self.receiver_ready = false;
        self.pointer_blocked_until = None;
        self.reset();
        if locked {
            let guests: Vec<_> = self
                .links
                .iter()
                .filter(|(_, p)| p.temporary)
                .map(|(id, p)| (id.clone(), p.conn.stable_id()))
                .collect();
            for (id, conn) in guests {
                self.disconnected(&id, conn, "Windows 已锁屏");
            }
            // The local native login path is already ready: open the manual
            // login window for the current layout source. Whether that source
            // really is an eligible Mac is rechecked by windows_login_receiver.
            if self.login_enabled && self.login_ready {
                self.receiver_ready = true;
                self.login_session = token();
            }
        } else if !self.suspended {
            self.next_ping = Instant::now();
            self.next_dial = self.next_ping;
        }
        self.broadcast(Message::Info(self.info()));
        Ok(())
    }
    pub fn ready(&self) -> bool {
        let l = &self.saved.layout;
        self.lead_ready
            && (!self.windows_locked() || self.windows_login_receiver())
            && !self.local_stop()
            && !l.paused
            && self.live(&l.lead)
            && (self.leader()
                || self.links.get(&l.lead).is_some_and(|p| {
                    p.ack == l.epoch
                        && p.info
                            .as_ref()
                            .is_some_and(|i| !i.halted && i.lead == l.lead)
                }))
    }
    pub fn authorized(&self, id: &str, epoch: &str) -> bool {
        let l = &self.saved.layout;
        self.ready()
            && epoch == l.epoch
            && self.live(id)
            && self.links.get(id).is_some_and(|p| {
                p.active
                    && p.ack == l.epoch
                    && p.info
                        .as_ref()
                        .is_some_and(|i| i.lead == l.lead && !i.halted)
            })
    }
    pub fn can_input(&self, id: &str) -> bool {
        id == self.me
            || (self.authorized(id, &self.saved.layout.epoch)
                && self.links[id].info.as_ref().is_some_and(|i| {
                    (i.control && !i.screen_off && !i.locked)
                        || (self.os == "Windows"
                            && self.source()
                            && self.saved.layout.mouse
                            && self.saved.layout.keys
                            && !self.guest(id)
                            && matches!(self.links[id].dev.os.as_str(), "macOS" | "Android")
                            && i.locked
                            && i.screen_off
                            && !i.login_session.is_empty())
                        // A locked Windows login screen can receive manual
                        // keyboard and mouse input from this Mac as the current
                        // layout source. The Windows side still verifies the
                        // login session value and every eligibility condition.
                        || (self.os == "macOS"
                            && self.source()
                            && self.saved.layout.mouse
                            && self.saved.layout.keys
                            && !self.local_stop()
                            && !self.guest(id)
                            && self.links[id].dev.os == "Windows"
                            && !self.links[id].bluetooth
                            && i.login_input)
                }))
    }
    fn auto_login_mouse(&self) -> bool {
        self.os == "Android"
            && !self.saved.login_mouse_configured
            && self.saved.login_device.is_empty()
            && !self
                .saved
                .trusted
                .iter()
                .any(|(peer, d)| d.os == "Windows" && !self.guest(peer))
    }
    /// Only the previously designated keyboard/mouse source may provide
    /// manual input to a lit lock screen.
    pub fn login_receiver(&self) -> bool {
        let origin = self.saved.layout.origin();
        matches!(self.os.as_str(), "macOS" | "Android")
            && self.locked
            && self.screen_off
            && !self.wake_display
            && self.saved.layout.mouse
            && self.saved.layout.keys
            && !self.local_stop()
            && !self.saved.layout.paused
            && self.saved.prefs.control
            && self.receiver_ready
            && !self.login_session.is_empty()
            && self.saved.login_device == origin
            && origin != self.me
            && self
                .saved
                .trusted
                .get(origin)
                .is_some_and(|d| d.os == "Windows")
            && !self.guest(origin)
    }
    /// Policy for the Windows login-screen receiver, without the runtime
    /// receiver_ready/login_session handshake values. Only the current layout
    /// origin, a long-term paired non-guest macOS device over LAN, may inject
    /// manual keyboard and mouse input into the locked Windows session.
    pub fn windows_login_armed(&self) -> bool {
        let l = &self.saved.layout;
        let origin = l.origin();
        self.os == "Windows"
            && self.locked
            && self.screen_off
            && self.login_enabled
            && self.login_ready
            && !self.local_stop()
            && !l.paused
            && self.saved.prefs.control
            && l.mouse
            && l.keys
            && !origin.is_empty()
            && origin != self.me
            && !self.guest(origin)
            && self
                .saved
                .trusted
                .get(origin)
                .is_some_and(|d| d.os == "macOS")
            && !self.links.get(origin).is_some_and(|p| p.bluetooth)
    }
    /// Windows is actively receiving manual login-screen input. Clipboard,
    /// files, Agent and normal `control` stay unavailable because screen_off
    /// is true throughout the login session.
    pub fn windows_login_receiver(&self) -> bool {
        self.windows_login_armed() && self.receiver_ready && !self.login_session.is_empty()
    }
    /// windows_login / windows_login_ready(true). While unlocked this only
    /// records the policy flags. While locked it opens (or keeps) the login
    /// receiver as soon as the policy conditions hold.
    fn activate_windows_login(&mut self) -> bool {
        if !self.windows_login_armed() {
            return false;
        }
        if self.login_session.is_empty() {
            self.login_session = token();
            self.login_generation = self.login_generation.wrapping_add(1);
        }
        self.receiver_ready = true;
        self.broadcast(Message::Info(self.info()));
        self.events.changed();
        true
    }
    /// windows_login(false) / windows_login_ready(false). An active login
    /// session on the locked Windows session is revoked immediately; LAN
    /// links and the pairing stay alive. Unlocked normal reception is never
    /// touched by the login readiness flags.
    fn revoke_windows_login(&mut self) -> bool {
        if !self.windows_locked() || (!self.receiver_ready && self.login_session.is_empty()) {
            return false;
        }
        self.release_input();
        self.login_session.clear();
        self.receiver_ready = false;
        self.login_generation = self.login_generation.wrapping_add(1);
        self.broadcast(Message::Info(self.info()));
        self.events.changed();
        true
    }
    pub(crate) fn set_windows_login(&mut self, enabled: bool) {
        self.login_enabled = enabled;
        if enabled {
            self.activate_windows_login();
        } else {
            self.revoke_windows_login();
        }
    }
    pub(crate) fn set_windows_login_ready(&mut self, ready: bool) {
        if ready {
            // `login_ready` reports that the local native injection path is
            // ready for native_enter/native_poll. A boot/login-screen host
            // opens its core without a desktop receiver handshake.
            self.native_ack = true;
        }
        self.login_ready = ready;
        if ready {
            self.activate_windows_login();
        } else {
            self.revoke_windows_login();
        }
    }
    // Android's NSD subscription and the per-peer Info message must agree.
    // The selected source must survive loss of its link while asleep. Only
    // an acknowledged, live source can start a new subscription.
    fn tablet_wake_source(&self, id: &str) -> bool {
        let layout = &self.saved.layout;
        self.os == "Android"
            && self.receiver_ready
            && self.saved.prefs.control
            && !self.local_stop()
            && layout.mouse
            && !layout.paused
            && layout.origin() == id
            && self
                .saved
                .trusted
                .get(id)
                .is_some_and(|d| supports_tablet_reconnect(&d.os))
            && !self
                .links
                .get(id)
                .is_some_and(|p| p.temporary || p.bluetooth)
    }
    pub(crate) fn refresh_network(&mut self) {
        for sleep in self.sleeping_peers.values_mut() {
            sleep.retry_after = None;
        }
        self.next_dial = Instant::now();
        self.next_ping = self.next_dial;
    }
    // Discovery belongs to the current source and this display sleep, not
    // the desk geometry. A fresh gesture still binds to the current epoch.
    fn prune_tablet_sleep(&mut self) {
        let layout = &self.saved.layout;
        let allowed = supports_tablet_reconnect(&self.os)
            && !layout.paused
            && layout.mouse
            && layout.origin() == self.me
            && (self.leader() || self.saved.trusted.contains_key(&layout.lead));
        let now = wall_seconds();
        self.saved.tablet_sleep.retain(|id, slot| {
            allowed
                && valid_id(id)
                && valid_wake_hint(&slot.marker)
                && slot.remaining(now).is_some()
                && self
                    .saved
                    .trusted
                    .get(id)
                    .is_some_and(|d| d.os == "Android")
                && !layout.guests.contains(id)
                && layout.screens.iter().any(|s| s.node == *id)
        });
    }
    fn restore_sleeping_tablets(&mut self) {
        if self.saved.tablet_sleep.is_empty() {
            return;
        }
        let before = self.saved.tablet_sleep.len();
        self.prune_tablet_sleep();
        self.dirty |= before != self.saved.tablet_sleep.len();
        let now = wall_seconds();
        for (id, slot) in &self.saved.tablet_sleep {
            let displays: Vec<_> = self
                .saved
                .layout
                .screens
                .iter()
                .filter(|s| s.node == *id)
                .map(|s| Display {
                    id: s.id.clone(),
                    w: s.w,
                    h: s.h,
                    ..Display::default()
                })
                .collect();
            if displays.is_empty() || validate_displays(&displays).is_err() {
                continue;
            }
            if let Some(remaining) = slot.remaining(now) {
                self.recovering
                    .insert(id.clone(), (Instant::now() + remaining, displays));
                self.sleeping_peers
                    .insert(id.clone(), SleepingPeer::default());
            }
        }
    }
    fn remember_tablet_sleep(&mut self, id: &str) {
        let link = &self.links[id];
        let Some(info) = &link.info else { return };
        if link.dev.os != "Android" && !self.saved.tablet_sleep.contains_key(id) {
            return;
        }
        if !supports_tablet_reconnect(&self.os)
            || link.dev.os != "Android"
            || link.temporary
            || link.bluetooth
            || !self.saved.trusted.contains_key(id)
            || self.halted
            || !info.screen_off
            || info.halted
            || !info.wake_display
            || !valid_wake_hint(&info.wake_hint)
            || info.lead != self.saved.layout.lead
            || self.saved.layout.origin() != self.me
            || !self.saved.layout.mouse
            || self.saved.layout.paused
        {
            self.dirty |= self.saved.tablet_sleep.remove(id).is_some();
            return;
        }
        if self
            .saved
            .tablet_sleep
            .get(id)
            .is_some_and(|s| s.marker == info.wake_hint)
        {
            return;
        }
        self.dirty |= self.saved.tablet_sleep.remove(id).is_some();
        if link.ack == self.saved.layout.epoch {
            self.saved.tablet_sleep.insert(
                id.into(),
                TabletSleep {
                    marker: info.wake_hint.clone(),
                    expires_at: wall_seconds() + SLEEP_RESERVE,
                },
            );
            self.dirty = true;
        }
    }
    pub fn can_wake(&self, id: &str) -> bool {
        self.source()
            && !self.guest(id)
            && self.saved.layout.mouse
            && self.authorized(id, &self.saved.layout.epoch)
            && self
                .links
                .get(id)
                .and_then(|p| p.info.as_ref())
                .is_some_and(|i| i.screen_off && i.wake_display)
    }
    pub fn request_wake(&mut self, id: &str) -> bool {
        if !self.can_wake(id) {
            return false;
        }
        if self
            .last_wake
            .is_some_and(|when| when.elapsed() < Duration::from_secs(2))
        {
            return true;
        }
        let sent = self.tell(
            id,
            Message::WakeDisplay {
                epoch: self.saved.layout.epoch.clone(),
            },
        );
        if sent {
            self.last_wake = Some(Instant::now());
            self.input_health.wake_requests += 1;
        }
        sent
    }
    pub fn source(&self) -> bool {
        self.ready() && !self.screen_off && self.saved.layout.origin() == self.me
    }
    pub fn info(&self) -> Info {
        let p = &self.saved.prefs;
        Info {
            locked: self.locked,
            login_session: if self.login_receiver() || self.windows_login_receiver() {
                self.login_session.clone()
            } else {
                String::new()
            },
            login_input: self.windows_login_receiver(),
            agent: true,
            agent_granted: None,
            displays: self.displays.clone(),
            lead: self.saved.layout.lead.clone(),
            screen_off: self.screen_off,
            can_handoff: true,
            file_inbox: self.file_inbox,
            file_folders: self.file_inbox,
            mouse_actions: true,
            wake_hint: String::new(),
            pointer_blocked: self.pointer_blocked_until.is_some(),
            wake_display: self.wake_display
                && self.screen_off
                && self.saved.prefs.control
                && self.receiver_ready
                && !self.local_stop(),
            control: p.control
                && self.receiver_ready
                && !self.screen_off
                && self.pointer_blocked_until.is_none(),
            halted: self.local_stop(),
            clipboard: p.clipboard && !self.screen_off,
            manual_text: p.manual_text,
            text: p.text && !self.screen_off,
            image: p.image && !self.screen_off,
            files: p.files && !self.screen_off,
            drop: p.drop && !self.screen_off,
        }
    }
    pub fn tell(&self, id: &str, mut m: Message) -> bool {
        let Some(link) = self.links.get(id).filter(|p| p.active) else {
            return false;
        };
        if let Message::Info(info) = &mut m {
            // This peer learns only its own grant. Every Info path, including
            // transient receiver state changes, goes through this function.
            info.agent_granted = Some(!link.temporary && self.saved.agent_allowed.contains(id));
            if info.wake_display && self.tablet_wake_source(id) {
                info.wake_hint.clone_from(&self.wake_hint);
            }
        }
        link.send(m)
    }
    pub fn broadcast(&self, m: Message) {
        for id in self.links.keys() {
            self.tell(id, m.clone());
        }
    }
    pub fn notify(&mut self, msg: &str) {
        self.note = msg.chars().take(180).collect();
        self.events.changed()
    }
    pub fn persist(&mut self) {
        self.dirty = true;
        self.events.changed()
    }
    pub fn flush(&mut self) -> Result<()> {
        if !self.dirty {
            return Ok(());
        }
        let tmp = self.dir.join("desk-v1.tmp");
        let data = serde_json::to_vec(&self.durable_settings())?;
        ensure!(data.len() < 2_000_000, "设置文件过大，原文件已保留");
        fs::write(&tmp, data)?;
        fs::rename(tmp, config_path(&self.dir))?;
        self.dirty = false;
        Ok(())
    }
    fn desktop_edge(&self, id: &str) -> Option<&'static str> {
        let layout = &self.saved.layout;
        if self.os != "macOS"
            || !self.source()
            || !layout.mouse
            || self.router.cursor_locked
            || !self.can_input(id)
            || self.guest(id)
            || !self.links.get(id).is_some_and(|p| {
                p.dev.os == "Windows"
                    && !p.bluetooth
                    && p.info
                        .as_ref()
                        .is_some_and(|i| (!i.locked && !i.screen_off && i.control) || i.login_input)
            })
        {
            return None;
        }
        let mut longest = None;
        for local in layout.screens.iter().filter(|s| s.node == self.me) {
            for other in layout.screens.iter().filter(|s| s.node == id) {
                longest = longest.max(local.shared_edge(other, self.saved.prefs.corner_size));
            }
        }
        longest.map(|(_, direction)| direction)
    }
    pub(crate) fn view(&self, ips: &[String]) -> Value {
        let l = &self.saved.layout;
        let mut peers = Vec::new();
        let mut pending = Vec::new();
        for (id, d) in &self.saved.trusted {
            let p = self.links.get(id).filter(|p| p.active);
            let online = self.live(id);
            let info = p.and_then(|p| p.info.as_ref());
            let bluetooth = p.is_some_and(|p| p.bluetooth);
            let detail = match info {
                _ if !online && self.can_signal_sleeping(id) => {
                    if self.sleeping_peers[id].timed_out {
                        "未连上 · 按电源键"
                    } else {
                        "息屏 · 碰边重连"
                    }
                }
                _ if !online && self.sleeping_peers.contains_key(id) && d.os == "Android" => {
                    "息屏断连 · 按电源键"
                }
                _ if !online && self.sleeping_peers.contains_key(id) => "息屏 · 等待重连",
                _ if !online && self.recovering.contains_key(id) => "正在重连",
                _ if !online => "离线",
                None => "正在读取共享设置",
                Some(i) if i.lead != l.lead => "主设备不同，请先统一主设备",
                Some(i) if i.halted => "对方已暂停",
                Some(i) if i.login_input => {
                    if self.can_input(id) {
                        "登录界面 · 可穿屏"
                    } else {
                        "登录界面 · 需要共享键盘和鼠标"
                    }
                }
                Some(i) if i.locked && !i.login_session.is_empty() && self.can_input(id) => {
                    if self.links[id].dev.os == "Android" {
                        "已亮屏 · 鼠标解锁"
                    } else {
                        "已亮屏 · 再次碰边可手动登录"
                    }
                }
                Some(i) if i.locked && d.os == "Windows" => "已锁屏 · 等待本机解锁",
                Some(i) if i.locked && self.source() && (!l.keys || !l.mouse) => {
                    "已锁屏 · 手动登录需同时共享键盘和鼠标"
                }
                Some(i) if i.locked => "已锁屏 · 等待本机解锁",
                Some(i) if i.screen_off && self.can_wake(id) => "息屏 · 碰边唤醒",
                Some(i) if i.screen_off => "息屏 · 已连接",
                Some(_) if l.paused || self.local_stop() => "已连接 · 共享暂停",
                Some(_) if !self.authorized(id, &l.epoch) => "等待主设备同步布局",
                Some(_) if id == l.origin() => "键鼠来源",
                Some(i) if !i.control => "对方未允许接收键鼠",
                Some(_) => "可以接收键鼠",
            };
            let agent = self.agent_target(id);
            let inbox = self.file_route(id, "inbox");
            let legacy = self.file_route(id, "drop");
            // Select the route before the user chooses files. A request must
            // never silently turn into an automatic save on a different client.
            let file_send = if inbox.is_ok() {
                "inbox"
            } else if legacy.is_ok() {
                "drop"
            } else {
                ""
            };
            peers.push(
                json!({"id":id,"name":d.name,"os":d.os,"addr":if bluetooth || d.addr.port()==0 {"蓝牙".into()} else {d.addr.to_string()},"online":online,"detail":detail,"bluetooth":bluetooth,"reconnecting":!online && self.recovering.contains_key(id),
                "info":p.and_then(|p|p.info.as_ref()),"ready":self.authorized(id,&l.epoch),"can_wake":self.can_wake(id),
                "wake_source":self.tablet_wake_source(id),"desktop_edge":self.desktop_edge(id),
                "file_folders":inbox.is_ok() && self.folder_peer(id),
                "file_send":file_send,"file_direct_note":legacy.err().unwrap_or_default(),
                "file_paste_note":self.file_route(id,"files").err().unwrap_or_default(),
                "file_inbox_note":inbox.err().unwrap_or_default(),
                "agent_ready":agent.is_ok(),"agent_note":agent.err().unwrap_or_default(),
                "agent_allowed":self.saved.agent_allowed.contains(id)&&!self.guest(id),
                "temporary":p.is_some_and(|p|p.temporary),"remaining":p.and_then(|p|p.expires).map(|t|t.saturating_duration_since(Instant::now()).as_secs())}),
            )
        }
        for (id, p) in &self.links {
            if !p.active && (!p.approved || !self.saved.trusted.contains_key(id)) {
                pending.push(json!({"id":id,"code":p.code,"name":p.dev.name,"os":p.dev.os,"addr":if p.bluetooth {"蓝牙".into()}else{p.dev.addr.to_string()},"bluetooth":p.bluetooth,"waiting":p.approved,"outbound":p.outbound,"quick":p.quick&&!p.accepted,"checking":p.exchange.is_some(),"temporary":p.temporary}))
            }
        }
        let nearby: Vec<_> = self
            .nearby
            .values()
            .filter(|p| !self.links.contains_key(&p.id) && !self.saved.trusted.contains_key(&p.id))
            .collect();
        let state = if self.suspended {
            "系统休眠"
        } else if self.windows_login_receiver() {
            "登录界面 · 允许 Mac 键鼠"
        } else if self.windows_locked() {
            "已锁屏 · 等待本机解锁"
        } else if self.screen_off && self.live(&l.lead) && self.lead_ready {
            "息屏保持连接"
        } else if self.halted {
            "本机已暂停"
        } else if !self.live(&l.lead) || !self.lead_ready {
            "主设备离线"
        } else if l.paused {
            "已暂停共享"
        } else if l.origin() != self.me && !self.saved.trusted.contains_key(l.origin()) {
            "请与键鼠来源配对"
        } else if !self.live(l.origin()) {
            "键鼠来源离线"
        } else if !self.links.values().any(|p| p.active) {
            "等待连接"
        } else {
            "共享中"
        };
        let mut view = json!({"id":self.me,"name":self.saved.name,"os":self.os,"addr":self.addr,
            "addresses":ips,"devices":peers,"nearby":nearby,"pending":pending,"displays":self.displays,"prefs":self.saved.prefs,
            "layout":l,"is_leader":self.leader(),"leader_alive":self.live(&l.lead)&&self.lead_ready,
            "active":self.ready(),"source":self.source(),"halted":self.halted,"pairing":self.pairing,"pair_pin":self.pin_display(),"status":state,
            "connected":check(&l.screens).unwrap_or(false),"message":self.note,"request":self.asking,
            "can_undo":self.leader()&&self.undo.is_some(),"focus":self.router.focus_id(self),"remote":self.router.remote(self),"transfers":self.transfers.summary()});
        #[cfg(not(target_os = "android"))]
        {
            view["file_targets"] = json!(self.file_targets());
        }
        let use_pointer = l.mouse
            && (self
                .links
                .keys()
                .any(|id| self.can_input(id) || self.can_wake(id))
                || self
                    .saved
                    .tablet_sleep
                    .keys()
                    .any(|id| self.can_arm_tablet_edge(id)));
        let use_keyboard = !l.mouse
            && l.keys
            && !l.target.is_empty()
            && l.target != self.me
            && self.can_input(&l.target);
        view["can_capture"] = json!(self.source() && (use_pointer || use_keyboard));
        view["cursor_locked"] = json!(self.router.cursor_locked);
        view["suspended"] = json!(self.suspended);
        view["input_busy"] = json!(
            !self.router.buttons.is_empty()
                || !self.router.held.is_empty()
                || !self.router.owner.is_empty()
                || self.router.pending.is_some()
        );
        view["profiles"] = self.profile_view();
        view["codex"] = json!(self.codex);
        #[cfg(not(target_os = "android"))]
        if self.os != "Android" {
            view["codex_card"] =
                crate::agent_setup::presentation(self.codex, self.agent_port.is_some());
        }
        view["agent_local"] = json!(self.agent_port.is_some());
        view["agent_result"] = self.assistant.status();
        view["bluetooth"] = json!(self.bridge.as_ref().is_some_and(|b| b.ready));
        view["pair_temporary"] = json!(self.pair_temporary);
        view["receiver_ready"] = json!(self.receiver_ready && !self.screen_off);
        view["screen_off"] = json!(self.screen_off);
        view["session_locked"] = json!(self.windows_locked());
        view["login_generation"] = json!(self.login_generation);
        view["first_pair_defaults"] =
            json!(self.saved.first_pair_defaults && self.saved.trusted.is_empty());
        if self.saved.first_pair_defaults && self.saved.trusted.is_empty() {
            let p = self.saved.paired_prefs();
            let mut features = Vec::new();
            if p.control {
                features.push("键鼠");
            }
            if p.clipboard && p.text && !p.manual_text {
                features.push("文字");
            }
            if p.clipboard && p.image {
                features.push("图片");
            }
            if p.clipboard && p.files {
                features.push("文件剪贴板");
            }
            if p.control && p.agent_for_new {
                features.push("Agent 控制");
            }
            if !features.is_empty() {
                view["pair_hint"] = json!(format!("长期配对后共享{}", features.join("、")));
            }
        } else if self.saved.prefs.control && self.saved.prefs.agent_for_new {
            view["pair_hint"] = json!("新增长期配对将允许 Agent 查找并点击普通控件");
        }
        view["auto_login_mouse"] = json!(self.auto_login_mouse());
        view["login_device"] = json!(self.saved.login_device);
        view["login_input"] = json!(
            (self.login_receiver() || self.windows_login_receiver())
                && self.authorized(l.origin(), &l.epoch)
        );
        view["connection_stats"] = json!({"timeouts":self.lost_heartbeats,"closed":self.dropped_links,"resumes":self.resumes,"last":self.last_disconnect,"last_link":self.last_link_status()});
        view["connection_stats"]["wake_signals"] = json!(self.input_health.wake_signals);
        view["connection_stats"]["rejoined_wakes"] = json!(self.input_health.rejoined_wakes);
        view["can_receive"] = json!(
            self.saved.prefs.control
                && !self.screen_off
                && self.receiver_ready
                && l.origin() != self.me
                && (l.mouse || l.keys && l.target == self.me)
                && self.authorized(l.origin(), &l.epoch)
        );
        view
    }
    pub fn reset(&mut self) {
        self.assistant.clear();
        self.release_input();
        self.transfers.invalidate();
        self.events.send(json!({"kind":"invalidate"}));
        self.events.changed();
    }
    fn remember_positions(&mut self) {
        for s in &self.saved.layout.screens {
            if self.saved.layout.guests.contains(&s.node) || self.guest(&s.node) {
                continue;
            }
            self.saved
                .positions
                .insert(format!("{}/{}", s.node, s.id), (s.x, s.y));
        }
    }
    pub fn update_layout(&mut self) {
        debug_assert!(self.leader());
        self.reset();
        self.saved.layout.epoch = token();
        self.prune_tablet_sleep();
        self.saved.layout.guests = self
            .links
            .iter()
            .filter(|(_, p)| p.active && p.temporary)
            .map(|(id, _)| id.clone())
            .collect();
        self.remember_positions();
        self.save_arrangement();
        self.lead_ready = true;
        for p in self.links.values_mut() {
            p.ack.clear()
        }
        self.broadcast(Message::Layout(self.saved.layout.clone()));
        if self.locked {
            self.broadcast(Message::Info(self.info()));
        }
        self.broadcast(Message::Ack {
            epoch: self.saved.layout.epoch.clone(),
        });
        self.persist();
    }
    pub fn rebuild(&mut self, force: bool) {
        if !self.leader() {
            return;
        }
        let mut devices = vec![(self.me.clone(), self.displays.clone())];
        // Preserve unplugged displays in the saved positions even though the
        // active map only contains reachable devices.
        for (id, p) in &self.links {
            if let Some(info) = p.info.as_ref().filter(|i| p.active && i.lead == self.me) {
                devices.push((id.clone(), info.displays.clone()))
            }
        }
        // A brief outage must not rearrange the whole desk. Offline screens
        // reserve space but can_input still denies the transition immediately.
        for (id, (until, ds)) in &self.recovering {
            if *until > Instant::now()
                && self.saved.trusted.contains_key(id)
                && !devices.iter().any(|(d, _)| d == id)
            {
                devices.push((id.clone(), ds.clone()))
            }
        }
        let l = &mut self.saved.layout;
        let mut screens = reconcile(&l.screens, &devices, &self.saved.positions);
        screens.sort_by(|a, b| (&a.node, &a.id).cmp(&(&b.node, &b.id)));
        if check(&screens).is_err() {
            self.notify("屏幕报告超出允许范围");
            return;
        }
        if force || screens != l.screens {
            if screens != l.screens {
                self.undo = None
            }
            l.screens = screens;
            self.update_layout()
        }
    }
    pub fn check_layout(&self, l: &Layout) -> Result<()> {
        ensure!(
            valid_id(&l.lead)
                && l.guests.len() <= 40
                && l.guests.iter().all(|id| valid_id(id) && id != &l.lead)
                && l.profile_name.chars().count() <= 32
                && clean_name(&l.profile_name) == l.profile_name
                && (l.source.is_empty() || valid_id(&l.source))
                && (l.target.is_empty() || valid_id(&l.target))
                && l.epoch.len() == 32,
            "布局标识错误"
        );
        check(&l.screens)?;
        for s in &l.screens {
            ensure!(valid_id(&s.node), "无效设备");
            if s.node == self.me {
                ensure!(
                    self.displays
                        .iter()
                        .any(|d| d.id == s.id && d.w == s.w && d.h == s.h),
                    "显示信息已变化，正在重新同步"
                )
            }
        }
        Ok(())
    }
    pub fn on_layout(&mut self, id: &str, l: Layout) -> Result<()> {
        // Different groups can remain paired while the user chooses a common
        // manager. Their unsolicited map must neither take over nor cause a
        // reconnect loop when a previously selected leader goes offline.
        if id != self.saved.layout.lead {
            return Ok(());
        }
        ensure!(
            id == self.saved.layout.lead && id == l.lead && id != self.me,
            "只有主设备能更改布局"
        );
        self.check_layout(&l)?;
        let changed = !self.lead_ready || l.epoch != self.saved.layout.epoch;
        if changed {
            self.reset();
            self.saved.layout = l;
            self.prune_tablet_sleep();
            self.remember_positions();
            self.lead_ready = true;
            if self.locked {
                self.broadcast(Message::Info(self.info()));
            }
            self.persist();
        }
        let epoch = self.saved.layout.epoch.clone();
        self.links.get_mut(id).unwrap().ack = epoch.clone();
        self.broadcast(Message::Ack { epoch });
        self.events.changed();
        Ok(())
    }
    pub fn handoff(&mut self, target: &str) {
        if self.guest(target) || self.guest(&self.saved.layout.lead) {
            self.notify("临时连接不能交接主设备，可直接切换键鼠来源");
            return;
        }
        if target == self.saved.layout.lead {
            return;
        }
        let mut layout = self.saved.layout.clone();
        layout.lead = target.into();
        layout.epoch = token();
        if self.leader() {
            for (id, link) in &self.links {
                if link.active {
                    link.send(Message::Handover {
                        layout: layout.clone(),
                        profiles: if id == target {
                            self.durable_settings().profiles.clone()
                        } else {
                            Default::default()
                        },
                    });
                }
            }
        } else {
            layout.paused = true;
        }
        self.adopt_layout(layout)
    }
    pub fn adopt_layout(&mut self, mut l: Layout) {
        let changed_origin = l.origin() != self.saved.layout.origin();
        self.reset();
        self.lead_ready = l.lead == self.me;
        for p in self.links.values_mut() {
            p.ack.clear()
        }
        self.asking.clear();
        self.undo = None;
        l.epoch = token();
        self.saved.layout = l;
        self.saved.tablet_sleep.clear();
        if self.leader()
            && (changed_origin || self.saved.profiles.contains_key(self.saved.layout.origin()))
        {
            if let Err(e) = self.load_arrangement() {
                self.notify(&e.to_string());
            }
        }
        self.remember_positions();
        self.broadcast(Message::Info(self.info()));
        if self.leader() {
            self.rebuild(true)
        } else {
            self.tell(&self.saved.layout.lead, Message::RequestLayout);
        }
        self.persist()
    }
    pub fn pause(&mut self, paused: bool) {
        self.saved.first_pair_start = false;
        self.reset();
        if self.leader() {
            self.saved.layout.paused = paused;
            self.halted = false;
            self.update_layout();
        } else {
            self.halted = paused;
            if paused && !self.saved.tablet_sleep.is_empty() {
                self.saved.tablet_sleep.clear();
                self.persist();
            }
            self.broadcast(Message::Info(self.info()));
        }
        self.notify(if paused {
            "已收回本机控制"
        } else {
            "已恢复本机共享设置"
        })
    }
    pub fn set_displays(&mut self, ds: Vec<Display>) -> Result<()> {
        validate_displays(&ds)?;
        if ds != self.displays {
            self.reset();
            self.displays = ds;
            self.broadcast(Message::Info(self.info()));
            if self.leader() {
                self.rebuild(true)
            } else {
                self.lead_ready = false;
                self.tell(&self.saved.layout.lead, Message::RequestLayout);
            }
            self.events.changed();
        }
        Ok(())
    }
    pub(crate) fn last_link_status(&self) -> Value {
        let Some((platform, route, since)) = self.last_link_loss else {
            return Value::Null;
        };
        json!({"platform":platform,"on_input_route":route,"reason":self.last_disconnect,
               "age_ms":since.elapsed().as_millis()})
    }
    pub fn disconnected(&mut self, id: &str, conn: usize, reason: &'static str) {
        if self
            .links
            .get(id)
            .is_none_or(|p| p.conn.stable_id() != conn)
        {
            return;
        }
        let p = self.links.remove(id).unwrap();
        if p.bluetooth && self.bluetooth_peer(p.conn.remote_address()) {
            self.bridge = None;
            self.events.changed();
        }
        self.assistant.remove(id);
        p.close();
        if p.active {
            let edge_retry = self
                .router
                .wake_attempt
                .as_mut()
                .is_some_and(|w| w.disconnected(id));
            self.dropped_links += 1;
            self.last_disconnect = reason;
            let platform = match p.dev.os.as_str() {
                "Windows" => "Windows",
                "macOS" => "macOS",
                "Android" => "Android",
                _ => "other",
            };
            let on_route = self.saved.layout.lead == id
                || self.saved.layout.origin() == id
                || self.router.focus_id(self) == id
                || self.router.last_key_target == id;
            self.last_link_loss = Some((platform, on_route, Instant::now()));
            if p.temporary {
                self.finish_guest(id);
                return;
            }
            if self.saved.trusted.contains_key(id) && !self.closed {
                if let Some(i) = p.info.as_ref() {
                    let reserve = if i.screen_off && !i.halted {
                        // A sleeping Android can briefly answer a connection,
                        // then freeze again. A background dial must not start
                        // another rapid dial/timeout cycle. Incoming sessions
                        // and deliberate wake gestures are never delayed.
                        let idle = !edge_retry && self.saved.tablet_sleep.contains_key(id);
                        let retry_after = idle.then(|| Instant::now() + IDLE_TABLET_RETRY);
                        self.sleeping_peers.insert(
                            id.to_owned(),
                            SleepingPeer {
                                retry_after,
                                ..Default::default()
                            },
                        );
                        SLEEP_RESERVE
                    } else {
                        20
                    };
                    self.recovering.insert(
                        id.to_owned(),
                        (
                            Instant::now() + Duration::from_secs(reserve),
                            i.displays.clone(),
                        ),
                    );
                }
                self.next_dial = Instant::now() + Duration::from_millis(180);
            }
            if self.saved.layout.lead == id {
                self.lead_ready = false;
                self.reset();
                self.notify("主设备离线，已暂停全部共享")
            } else {
                if self.saved.layout.origin() == id
                    || self.router.focus_id(self) == id
                    || self.router.last_key_target == id
                {
                    self.release_input()
                }
                if self.leader() {
                    self.rebuild(false)
                }
            }
            self.transfers.forget(id);
        }
        self.events.changed()
    }
    pub fn activate(&mut self, id: &str) -> Result<()> {
        let first = self.saved.trusted.is_empty();
        let existing = self.saved.trusted.contains_key(id);
        ensure!(
            existing || (!self.screen_off && !self.suspended),
            "请先解锁本机"
        );
        let (dev, remote_lead, outbound, temporary) = {
            let p = self.links.get_mut(id).context("连接已断开")?;
            if p.active || !p.approved || !p.accepted {
                return Ok(());
            }
            p.active = true;
            p.alive = Instant::now();
            if p.temporary {
                p.expires = Some(Instant::now() + crate::guest::LIMIT)
            }
            (
                p.dev.clone(),
                p.remote_lead.clone(),
                p.outbound,
                p.temporary,
            )
        };
        if temporary && self.guest_base.is_none() {
            self.guest_base = Some(Box::new(self.saved.clone()))
        }
        let mut dev = dev;
        if self.links[id].bluetooth {
            dev.addr = self
                .saved
                .trusted
                .get(id)
                .map(|p| p.addr)
                .unwrap_or_else(|| ([0, 0, 0, 0], 0).into());
        }
        // Choose once at permanent pairing. Reconnect, a temporary guest or a
        // second computer cannot silently replace the user's lock-screen mouse.
        if !existing && !temporary && dev.os == "Windows" && self.auto_login_mouse() {
            self.saved.login_device = id.to_owned();
            self.saved.login_mouse_configured = true;
        }
        // Commit defaults only on approved permanent pairing. Never resume an
        // existing desk, change a guest session, or undo an explicit pause.
        if !temporary && !existing && self.guest_base.is_none() {
            if first && self.saved.first_pair_defaults {
                self.saved.prefs = self.saved.paired_prefs();
            }
            // Store the grant at approval, never on connect or on a preference
            // refresh. A revoke survives restart, sleep, and a new pairing.
            if self.saved.prefs.control && self.saved.prefs.agent_for_new {
                self.saved.agent_allowed.insert(id.to_owned());
            }
            if first
                && self.saved.first_pair_start
                && self.leader()
                && outbound
                && remote_lead.is_empty()
            {
                self.saved.layout.paused = false;
            }
            self.saved.first_pair_defaults = false;
            self.saved.first_pair_overrides.clear();
            self.saved.first_pair_start = false;
        }
        self.saved.trusted.insert(id.into(), dev);
        if first && !existing {
            // An existing workspace invites a new device. In a fresh pair the
            // device which initiated the verified connection manages the desk.
            let remote_has_group = !remote_lead.is_empty();
            if !outbound || remote_has_group {
                let lead = if remote_has_group {
                    remote_lead
                } else {
                    id.into()
                };
                if lead != self.me {
                    self.saved.layout.lead = lead;
                    self.lead_ready = false;
                    self.reset()
                }
            }
        }
        self.tell(id, Message::Info(self.info()));
        if self.leader() {
            self.tell(id, Message::Layout(self.saved.layout.clone()));
        } else if self.saved.layout.lead == id {
            self.tell(id, Message::RequestLayout);
        }
        self.tell(
            id,
            Message::Ack {
                epoch: self.saved.layout.epoch.clone(),
            },
        );
        self.persist();
        self.notify(if temporary {
            "已临时连接 · 断开或 2 小时后自动移除"
        } else {
            "已建立加密连接"
        });
        Ok(())
    }
    pub fn on_control(&mut self, id: &str, m: Message) -> Result<()> {
        let heartbeat = matches!(&m, Message::Heartbeat { .. });
        let link = self.links.get_mut(id).context("连接不存在")?;
        if !link.active {
            match m {
                Message::PinStart { .. }
                | Message::PinReply { .. }
                | Message::PinFinish { .. }
                | Message::PinFailed => self.pin_message(id, m)?,
                Message::Approve { lead } => {
                    ensure!(lead.is_empty() || valid_id(&lead), "主设备标识不正确");
                    link.accepted = true;
                    link.remote_lead = lead;
                    self.activate(id)?
                }
                Message::Reject => {
                    link.close();
                    self.notify("对方取消了配对")
                }
                _ => bail!("请先完成两端配对"),
            }
            return Ok(());
        }
        match m {
            Message::Agent {
                epoch,
                request,
                panel,
                click,
                query,
            } => self.accept_agent(id, epoch, request, panel, click, query),
            Message::AgentResult {
                epoch,
                request,
                reply,
            } => self.receive_agent(id, &epoch, &request, reply),
            Message::Info(info) => {
                ensure!(
                    info.login_session.is_empty()
                        || (info.login_session.len() == 32
                            && info
                                .login_session
                                .as_bytes()
                                .iter()
                                .all(u8::is_ascii_hexdigit)
                            && info.locked
                            && info.screen_off
                            && !info.control
                            && !info.wake_display),
                    "锁屏状态无效"
                );
                let login_changed = link
                    .info
                    .as_ref()
                    .is_some_and(|i| i.login_session != info.login_session);
                validate_displays(&info.displays)?;
                ensure!(valid_id(&info.lead), "主设备标识错误");
                let offline = info.halted || info.lead != self.saved.layout.lead;
                let revoked = !info.control && link.info.as_ref().is_some_and(|i| i.control);
                let pointer_blocked = revoked && info.pointer_blocked && link.dev.os == "Windows";
                let changed = link.info.as_ref() != Some(&info);
                link.info = Some(info);
                self.sleeping_peers.remove(id);
                if self.recovering.remove(id).is_some() {
                    self.resumes += 1;
                }
                if changed {
                    if login_changed
                        && (self.router.focus_id(self) == id || self.router.last_key_target == id)
                    {
                        self.release_input();
                    }
                    if offline && self.saved.layout.lead == id {
                        self.lead_ready = false;
                        self.reset()
                    } else if (offline
                        && (self.saved.layout.origin() == id || self.router.focus_id(self) == id))
                        || (revoked
                            && (self.router.remote(self) && self.router.focus_id(self) == id
                                || self.router.last_key_target == id))
                    {
                        self.release_input();
                        if pointer_blocked {
                            self.notify(
                                "Windows 未能移动指针，已收回控制。切回普通窗口后可再次碰边",
                            );
                        }
                    }
                    if offline {
                        self.transfers.forget(id);
                    }
                    self.remember_tablet_sleep(id);
                    self.revoke_transfers(id);
                    if self.leader() {
                        self.rebuild(false)
                    }
                    self.events.changed()
                }
            }
            Message::Layout(l) => self.on_layout(id, l)?,
            Message::WakeDisplay { epoch } => {
                if matches!(self.os.as_str(), "macOS" | "Android")
                    && !self.guest(id)
                    && self.screen_off
                    && self.wake_display
                    && self.receiver_ready
                    && self.saved.prefs.control
                    && self.saved.layout.mouse
                    && id == self.saved.layout.origin()
                    && self.authorized(id, &epoch)
                    && self
                        .last_wake
                        .is_none_or(|t| t.elapsed() >= Duration::from_secs(2))
                {
                    self.last_wake = Some(Instant::now());
                    self.events
                        .send(json!({"kind":"wake_display","epoch":epoch,"from":id}));
                }
            }
            Message::RequestLayout => {
                if self.leader() {
                    self.tell(id, Message::Layout(self.saved.layout.clone()));
                }
            }
            Message::Heartbeat { epoch } | Message::Ack { epoch } => {
                ensure!(epoch.len() == 32, "会话标识错误");
                // Layout acknowledgements may trail a disconnect. Only a
                // periodic heartbeat may extend an established session.
                if heartbeat {
                    link.alive = Instant::now();
                }
                let changes = link.ack != epoch;
                link.ack = epoch.clone();
                if changes {
                    self.remember_tablet_sleep(id);
                    self.events.changed()
                }
                if self.saved.layout.lead == id
                    && (!self.lead_ready || self.saved.layout.epoch != epoch)
                {
                    self.tell(id, Message::RequestLayout);
                }
            }
            Message::Identify => {
                if id == self.saved.layout.lead && self.lead_ready && !self.local_stop() {
                    self.events.send(json!({"kind":"identify"}))
                }
            }
            Message::SelectLead { epoch, target } => {
                if self.leader()
                    && !self.guest(id)
                    && !self.guest(&target)
                    && !self.local_stop()
                    && self.saved.layout.epoch == epoch
                    && self.links[id]
                        .info
                        .as_ref()
                        .is_some_and(|i| i.lead == self.me && !i.halted)
                    && self.links[id].ack == epoch
                    && self.live(id)
                    && self.saved.trusted.contains_key(&target)
                    && self.live(&target)
                    && self.links[&target]
                        .info
                        .as_ref()
                        .is_some_and(|i| !i.halted && i.lead == self.me && !i.screen_off)
                {
                    self.handoff(&target)
                }
            }
            Message::RequestLead => {
                if self.leader() && !self.guest(id) {
                    self.asking = id.into();
                    self.events.changed()
                }
            }
            Message::Handover { layout, profiles } => {
                if id != self.saved.layout.lead {
                    return Ok(());
                }
                ensure!(
                    self.saved.layout.lead == id
                        && !self.guest(id)
                        && !self.guest(&layout.lead)
                        && layout.lead != id
                        && (layout.lead == self.me
                            || self.saved.trusted.contains_key(&layout.lead)),
                    "未授权的主设备交接"
                );
                self.check_layout(&layout)?;
                if layout.lead == self.me && !profiles.is_empty() {
                    crate::profiles::validate(&profiles)?;
                    let mut merged = self.saved.profiles.clone();
                    merged.extend(profiles);
                    crate::profiles::validate(&merged)?;
                    self.saved.profiles = merged;
                }
                self.adopt_layout(layout)
            }
            Message::Exit => {
                link.close();
            }
            Message::Hello(_)
            | Message::Approve { .. }
            | Message::Reject
            | Message::PinStart { .. }
            | Message::PinReply { .. }
            | Message::PinFinish { .. }
            | Message::PinFailed => bail!("配对已结束"),
            Message::Input { epoch, event } => self.receive_input(id, &epoch, event)?,
            Message::FocusAck { epoch, focus } => self.focus_ack(id, &epoch, focus),
            Message::ShareTo { epoch, to } => {
                if self.authorized(id, &epoch)
                    && self.saved.layout.origin() == id
                    && self.authorized(&to, &epoch)
                {
                    self.ask_clipboard(&to, false)
                }
            }
            m => self.on_transfer(id, m)?,
        }
        Ok(())
    }
    pub fn discovered(&mut self, peer: Candidate) {
        // Use only the platform from the saved pairing. A public mDNS
        // record cannot opt a phone, a guest or an unknown peer into this.
        if !self.local_stop()
            && !self.links.contains_key(&peer.id)
            && matches!(self.os.as_str(), "macOS" | "Windows")
            && self
                .saved
                .trusted
                .get(&peer.id)
                .is_some_and(|d| d.addr.port() != 0 && matches!(d.os.as_str(), "Windows" | "macOS"))
        {
            self.desktop_hints
                .entry(peer.id.clone())
                .or_insert(DesktopHint::Pending);
        }
        self.nearby.insert(peer.id.clone(), peer);
        self.events.changed();
    }
    pub fn ticks(&mut self) -> Vec<(SocketAddr, String)> {
        let now = Instant::now();
        let mut connect = vec![];
        self.expire_pin();
        if self.assistant.expire() {
            self.events.changed()
        }
        self.expire_guests(now);
        if self.pointer_blocked_until.is_some_and(|until| now >= until) {
            self.pointer_blocked_until = None;
            // Re-evaluate the live settings. A pause, lock or permission
            // change during recovery must take precedence over the retry.
            self.broadcast(Message::Info(self.info()));
        }
        let mut stale = Vec::new();
        for (id, p) in &self.links {
            if (p.active && p.alive.elapsed() > LEASE)
                || (!p.active && p.opened.elapsed() > Duration::from_secs(90))
            {
                stale.push((id.clone(), p.conn.stable_id()))
            }
        }
        for (id, conn) in stale {
            if self.links[&id].active {
                self.lost_heartbeats += 1;
            }
            self.disconnected(&id, conn, "未收到设备心跳")
        }
        let was = self.recovering.len();
        self.recovering.retain(|_, (until, _)| *until > now);
        if was != self.recovering.len() {
            self.sleeping_peers
                .retain(|id, _| self.recovering.contains_key(id));
            let prior = self.saved.tablet_sleep.len();
            self.saved
                .tablet_sleep
                .retain(|id, _| self.recovering.contains_key(id) || self.links.contains_key(id));
            if prior != self.saved.tablet_sleep.len() {
                self.persist()
            }
            if self.leader() {
                self.rebuild(false)
            }
            self.events.changed()
        }
        self.input_tick();
        self.expire_transfers();
        if now >= self.next_ping {
            if !self.saved.tablet_sleep.is_empty() {
                let prior = self.saved.tablet_sleep.len();
                let time = wall_seconds();
                self.saved
                    .tablet_sleep
                    .retain(|_, s| s.remaining(time).is_some());
                if prior != self.saved.tablet_sleep.len() {
                    self.persist();
                }
            }
            self.next_ping =
                now + Duration::from_millis(if self.os == "Android" { 580 } else { 750 });
            self.broadcast(Message::Heartbeat {
                epoch: self.saved.layout.epoch.clone(),
            });
        }
        let regular = now >= self.next_dial && !self.suspended;
        let expedite = !regular && !self.local_stop();
        self.desktop_hints.retain(|id, hint| {
            let candidate = self.nearby.get(id).map(|p| p.addr);
            let (until, correction) = match *hint {
                DesktopHint::Pending => (now + IDLE_DIAL, false),
                DesktopHint::Cooldown { until, replaceable } => {
                    if now >= until {
                        return false;
                    }
                    let (Some(prior), Some(next)) = (replaceable, candidate) else {
                        return true;
                    };
                    if next == prior || !crate::security::local_addr(next) {
                        return true;
                    }
                    (until, true)
                }
            };
            // Recheck the pairing before every dial. Don't let a hint target
            // an Android device, a temporary link or an unrelated address.
            let mut replaceable = None;
            if let (Some(saved), Some(addr)) = (self.saved.trusted.get(id), candidate) {
                if expedite
                    && matches!(saved.os.as_str(), "Windows" | "macOS")
                    && saved.addr.port() != 0
                    && !self.saved.layout.guests.contains(id)
                    && !self.links.contains_key(id)
                    && !self.sleeping_peers.contains_key(id)
                    && !self.dialing.contains(&addr)
                    && crate::security::local_addr(addr)
                {
                    connect.push((addr, id.clone()));
                    if !correction && addr == saved.addr {
                        replaceable = Some(addr);
                    }
                }
            }
            *hint = DesktopHint::Cooldown { until, replaceable };
            true
        });
        if regular {
            self.next_dial = now
                + if self.recovering.len() == self.sleeping_peers.len() {
                    IDLE_DIAL
                } else {
                    Duration::from_millis(1000)
                };
            for (id, d) in &self.saved.trusted {
                if !self.links.contains_key(id) {
                    let addr = self.nearby.get(id).map(|p| p.addr).unwrap_or(d.addr);
                    if addr.port() != 0 && !self.dialing.contains(&addr) {
                        if let Some(sleep) = self
                            .sleeping_peers
                            .get_mut(id)
                            .filter(|_| self.saved.tablet_sleep.contains_key(id))
                        {
                            if sleep.retry_after.is_some_and(|until| now < until) {
                                continue;
                            }
                            sleep.retry_after = Some(now + IDLE_TABLET_RETRY);
                        }
                        connect.push((addr, id.clone()))
                    }
                }
            }
        }
        if self.dirty {
            if let Err(e) = self.flush() {
                self.notify(&format!("无法保存设置 {e}"))
            }
        }
        connect
    }
}
