use screenweave::{geometry::Display, model::Config, security::Identity, Engine};
use serde_json::{json, Value};
use std::{
    fs, thread,
    time::{Duration, Instant},
};
struct Desk {
    engine: Engine,
    config: Config,
    _tmp: tempfile::TempDir,
    id: String,
    addr: String,
}
impl Desk {
    fn new(name: &str, displays: usize) -> Self {
        let d = Self::fresh(name, displays);
        d.cmd(json!({"op":"prefs","values":{"control":true,"clipboard":true,"drop":true,"manual_text":true,"files":true}}));
        d
    }
    fn fresh(name: &str, displays: usize) -> Self {
        Self::with_file_inbox(name, displays, matches!(name, "macOS" | "Windows"))
    }
    fn with_file_inbox(name: &str, displays: usize, file_inbox: bool) -> Self {
        Self::configured(name, displays, file_inbox, false)
    }
    fn configured(name: &str, displays: usize, file_inbox: bool, television: bool) -> Self {
        let tmp = tempfile::tempdir().unwrap();
        let ident = Identity::new().unwrap();
        let id = ident.id().unwrap();
        let cfg = Config {
            dir: tmp.path().join("profile"),
            inbox: tmp.path().join("inbox"),
            name: name.into(),
            os: name.into(),
            identity: ident.encode(),
            receiver_ready: None,
            television,
            file_inbox,
            login_host: false,
            discover: Some(false),
            addr: "127.0.0.1:0".into(),
            displays: (0..displays)
                .map(|i| Display {
                    id: format!("{i}"),
                    name: format!("Panel {i}"),
                    x: (i * 640) as i32,
                    w: 640,
                    h: 480,
                    primary: i == 0,
                    ..Default::default()
                })
                .collect(),
        };
        let engine = Engine::open(cfg.clone()).unwrap();
        let addr = engine.view()["addr"].as_str().unwrap().to_owned();
        Self {
            engine,
            config: cfg,
            _tmp: tmp,
            id,
            addr,
        }
    }
    fn restart(self) -> Self {
        drop(self.engine);
        let engine = Engine::open(self.config.clone()).unwrap();
        let addr = engine.view()["addr"].as_str().unwrap().to_owned();
        Self {
            engine,
            addr,
            ..self
        }
    }
    fn cmd(&self, v: Value) {
        if let Err(e) = self.engine.command(v.clone()) {
            panic!("operation {} failed: {e:#}", v["op"])
        }
    }
    fn view(&self) -> Value {
        self.engine.view()
    }
    fn wait(&self, what: &str, p: impl Fn(&Value) -> bool) {
        let t = Instant::now();
        loop {
            let v = self.view();
            if p(&v) {
                return;
            }
            assert!(
                t.elapsed() < Duration::from_secs(6),
                "{}: {} timed out. last state {}",
                v["name"],
                what,
                v
            );
            thread::sleep(Duration::from_millis(12))
        }
    }
    fn drain(&self) {
        while self.engine.wait(0).is_some() {}
    }
    fn event(&self, k: &str) -> Value {
        let t = Instant::now();
        while t.elapsed() < Duration::from_secs(4) {
            if let Some(v) = self.engine.wait(100) {
                if v["kind"] == k {
                    return v;
                }
            }
        }
        panic!(
            "{} missing event {}. state {}",
            self.view()["name"],
            k,
            self.view()
        )
    }
    fn pair(&self, b: &Desk) {
        b.cmd(json!({"op":"pairing","enabled":true}));
        self.cmd(json!({"op":"connect","addr":b.addr,"id":b.id}));
        for (p, other) in [(self, b), (b, self)] {
            p.wait("pair request", |s| s["pending"][0]["id"] == other.id);
        }
        let code = self.view()["pending"][0]["code"].clone();
        assert_eq!(code, b.view()["pending"][0]["code"]);
        assert!(self
            .engine
            .command(json!({"op":"approve","id":b.id,"code":"wrong"}))
            .is_err());
        self.cmd(json!({"op":"approve","id":b.id,"code":code}));
        assert!(self.view()["devices"]
            .as_array()
            .unwrap()
            .iter()
            .all(|p| p["id"] != b.id));
        b.cmd(json!({"op":"approve","id":self.id,"code":code}));
        self.wait("approved", |v| {
            v["devices"]
                .as_array()
                .unwrap()
                .iter()
                .any(|p| p["id"] == b.id && p["online"] == true && p["info"].is_object())
        });
        b.wait("approved", |v| {
            v["devices"]
                .as_array()
                .unwrap()
                .iter()
                .any(|p| p["id"] == self.id && p["online"] == true && p["info"].is_object())
        });
        b.cmd(json!({"op":"pairing","enabled":false}))
    }
    fn live(&self, n: usize) {
        self.wait("all peers authorised", |v| {
            v["active"] == true
                && v["devices"].as_array().unwrap().len() == n
                && v["devices"]
                    .as_array()
                    .unwrap()
                    .iter()
                    .all(|p| p["ready"] == true)
        })
    }
    fn play(&self) {
        self.cmd(json!({"op":"pause","paused":false}))
    }
    #[allow(clippy::too_many_arguments)]
    fn input(&self, k: i32, x: f64, y: f64, dx: f64, dy: f64, c: i32, d: bool) -> bool {
        self.engine.input(k, x, y, dx, dy, c, d)
    }
}
#[test]
fn three_roles_internal_seam_disconnect() {
    let a = Desk::new("Android", 1);
    let m = Desk::new("macOS", 1);
    let w = Desk::new("Windows", 2);
    a.pair(&m);
    a.pair(&w);
    m.pair(&w);
    a.play();
    for p in [&a, &m, &w] {
        p.live(2)
    }
    assert!(w
        .engine
        .command(json!({"op":"place","node":w.id,"id":"0","x":10,"y":0}))
        .is_err());
    let mut map = a.view()["layout"]["screens"].clone();
    for row in map.as_array_mut().unwrap() {
        let (x, y) = if row["node"] == w.id {
            if row["id"] == "0" {
                (-640, 0)
            } else {
                (640, 0)
            }
        } else if row["node"] == a.id {
            (0, -480)
        } else {
            (0, 0)
        };
        row["x"] = json!(x);
        row["y"] = json!(y);
    }
    a.cmd(json!({"op":"layout","screens":map,"source":w.id}));
    let epoch = a.view()["layout"]["epoch"].clone();
    for p in [&a, &m, &w] {
        p.wait("same layout", |v| v["layout"]["epoch"] == epoch);
        p.live(2);
        p.drain()
    }
    assert!(w.input(0, 639., 128., 1000., 0., 0, false));
    let pos = m.event("motion");
    assert_eq!(pos["y"], 128.);
    assert!(pos["x"].as_f64().unwrap() <= 639.);
    w.wait("ack", |_| {
        !w.engine.state.lock().router.latencies.is_empty()
    });
    assert!(w.input(3, 0., 0., 0., 0., 4, true));
    assert_eq!(m.event("input")["code"], 4);
    assert!(w.input(0, 639., 128., 6., 0., 0, false));
    assert_eq!(w.event("motion")["screen"], "1");
    assert!(w.input(3, 0., 0., 0., 0., 4, false));
    assert!(w.input(0, 640., 128., -4., 0., 0, false));
    m.event("motion");
    assert!(w.input(3, 0., 0., 0., 0., 224, true));
    m.event("input");
    let t = Instant::now();
    a.engine.close();
    w.wait("controller offline", |v| v["active"] == false);
    m.wait("controller offline", |v| v["active"] == false);
    assert!(t.elapsed() < Duration::from_secs(3));
    assert!(w.view()["devices"]
        .as_array()
        .unwrap()
        .iter()
        .any(|p| p["id"] == m.id && p["online"] == true));
    assert!(!w.input(0, 639., 128., 8., 0., 0, false));
    assert!(w
        .engine
        .command(json!({"op":"share","to":m.id,"type":"text","text":"paused","manual":true}))
        .is_err());
    m.event("release");
}
#[test]
fn clipboard_image_cache_is_cleaned_on_pause_and_read_checks_common_types() {
    let a = Desk::new("Android", 1);
    let b = Desk::new("Windows", 1);
    a.pair(&b);
    a.play();
    a.live(1);
    b.live(1);
    a.drain();
    b.drain();
    let png = a._tmp.path().join("sample.png");
    let data = include_bytes!("../../Android/app/src/main/res/drawable-nodpi/ic_launcher.png");
    fs::write(&png, data).unwrap();
    a.cmd(json!({"op":"share","type":"image","manual":true,"paths":[png],"to":b.id}));
    let begin = b.event("clip_begin");
    assert_eq!(begin["from"], a.id);
    let file = b
        ._tmp
        .path()
        .join("profile/images")
        .join(format!("{}.png", begin["id"].as_str().unwrap()));
    b.wait("image committed", |v| {
        file.exists() && v["transfers"].as_array().unwrap().is_empty()
    });
    assert_eq!(fs::read(&file).unwrap(), data.as_slice());
    b.cmd(json!({"op":"prefs","values":{"text":false,"image":false,"files":false}}));
    assert!(!file.exists());
    assert!(b.engine.command(json!({"op":"read","to":a.id})).is_err());
    b.cmd(json!({"op":"prefs","values":{"text":true}}));
    b.cmd(json!({"op":"read","to":a.id}));
    assert_eq!(b.event("read_clipboard")["allow"], json!(["text"]));
    assert!(png.exists());
}
#[test]
fn clipboard_wetype_confirmed_and_lazy_files() {
    let a = Desk::new("Windows", 1);
    let b = Desk::new("macOS", 1);
    a.pair(&b);
    a.play();
    a.live(1);
    b.live(1);
    a.drain();
    b.drain();
    assert!(a
        .engine
        .command(json!({"op":"share","type":"text","to":b.id,"text":"not sent"}))
        .is_err());
    assert!(a.engine.command(json!({"op":"share","type":"text","manual":true,"sensitive":true,"to":b.id,"text":"private sample"})).is_err());
    a.cmd(
        json!({"op":"share","type":"text","to":b.id,"manual":true,"text":"微信输入法 · 测试 123"}),
    );
    assert_eq!(b.event("clip_text")["text"], "微信输入法 · 测试 123");
    let src = a._tmp.path().join("原始 文件🧩.bin");
    let bytes: Vec<u8> = (0..2 * 1024 * 1024 + 77)
        .map(|n| (n * 13 % 251) as u8)
        .collect();
    fs::write(&src, &bytes).unwrap();
    a.cmd(json!({"op":"share","type":"files","to":b.id,"paths":[src]}));
    let f = b.event("clip_files");
    thread::sleep(Duration::from_millis(300));
    assert_eq!(a.view()["transfers"][0]["bytes"], 0);
    assert!(!b._tmp.path().join("inbox").exists());
    let folder = b._tmp.path().join("selected");
    b.cmd(json!({"op":"paste","id":f["id"],"folder":folder}));
    let path = b.event("received")["paths"][0].as_str().unwrap().to_owned();
    assert!(std::path::Path::new(&path).starts_with(fs::canonicalize(&folder).unwrap()));
    assert_eq!(fs::read(path).unwrap(), bytes);
    assert!(b
        .engine
        .command(json!({"op":"paste","id":f["id"]}))
        .is_err());
    a.cmd(json!({"op":"prefs","values":{"clipboard":false}}));
    // Both old direct-save flags are enabled. Confirmation still cannot
    // be skipped, even by the retired file-edge request.
    assert!(a
        .engine
        .command(json!({"op":"share","type":"drop","to":b.id,"paths":[src],"manual":true}))
        .is_err());
    assert_eq!(b.view()["transfers"], json!([]));
    a.cmd(json!({"op":"share","type":"inbox","to":b.id,"paths":[src],"manual":true}));
    let pending = b.event("file_request");
    b.cmd(json!({"op":"accept_file","id":pending["id"]}));
    let path = b.event("received")["paths"][0].as_str().unwrap().to_owned();
    assert_eq!(fs::read(path).unwrap(), bytes);
    assert_eq!(fs::read(src).unwrap(), bytes);
}
#[test]
fn only_keyboard_follow_and_handover() {
    let a = Desk::new("macOS", 1);
    let b = Desk::new("Windows", 1);
    a.pair(&b);
    a.cmd(json!({"op":"layout","source":a.id,"mouse":false,"target":b.id}));
    a.play();
    a.live(1);
    b.live(1);
    assert!(!a.input(0, 639., 130., 12., 0., 0, false));
    assert!(a.input(3, 0., 0., 0., 0., 5, true));
    b.event("input");
    assert!(a.input(3, 0., 0., 0., 0., 5, false));
    assert!(!b.event("input")["down"].as_bool().unwrap());
    a.cmd(json!({"op":"lead","id":b.id}));
    b.wait("new master", |v| v["is_leader"] == true);
    a.live(1);
    b.live(1);
    assert_eq!(b.view()["layout"]["source"], a.id);
    b.cmd(json!({"op":"pause","paused":true}));
    a.wait("remote pause", |v| v["active"] == false);
    b.cmd(json!({"op":"forget","id":a.id}));
    b.wait("revoked", |v| v["devices"].as_array().unwrap().is_empty());
}

#[test]
fn handover_keeps_custom_four_screen_map_and_source() {
    let a = Desk::new("Android", 1);
    let m = Desk::new("macOS", 1);
    let w = Desk::new("Windows", 2);
    a.pair(&m);
    a.pair(&w);
    m.pair(&w);
    a.play();
    for d in [&a, &w, &m] {
        d.live(2)
    }
    let mut map = a.view()["layout"]["screens"].clone();
    for s in map.as_array_mut().unwrap() {
        let (x, y) = if s["node"] == w.id {
            if s["id"] == "0" {
                (-1200, 36)
            } else {
                (80, 36)
            }
        } else if s["node"] == a.id {
            (-560, -444)
        } else {
            (-560, 36)
        };
        s["x"] = json!(x);
        s["y"] = json!(y);
    }
    a.cmd(json!({"op":"layout","screens":map,"source":m.id}));
    for d in [&a, &w, &m] {
        d.wait("map synced", |v| v["layout"]["screens"] == map);
        d.live(2)
    }
    for (old, new) in [(&a, &w), (&w, &m), (&m, &a)] {
        old.cmd(json!({"op":"lead","id":new.id}));
        for d in [&a, &w, &m] {
            d.wait("four-screen layout after handover", |v| {
                v["layout"]["lead"] == new.id && v["layout"]["screens"] == map
            });
            d.live(2);
            assert_eq!(d.view()["layout"]["source"], m.id);
        }
    }
}

#[test]
fn silent_third_peer_does_not_interrupt_a_drag_between_desktops() {
    assert_third_peer_isolated(false)
}

#[test]
fn tablet_frozen_after_screen_off_preserves_desktop_control() {
    assert_third_peer_isolated(true)
}

fn assert_third_peer_isolated(screen_off: bool) {
    let w = Desk::new("Windows", 1);
    let m = Desk::new("macOS", 1);
    let a = Desk::new("Android", 1);
    w.pair(&m);
    w.pair(&a);
    m.pair(&a);
    w.play();
    for desk in [&w, &m, &a] {
        desk.live(2)
    }
    let mut map = w.view()["layout"]["screens"].clone();
    for row in map.as_array_mut().unwrap() {
        row["x"] = json!(if row["node"] == w.id {
            0
        } else if row["node"] == m.id {
            640
        } else {
            1280
        });
        row["y"] = json!(0);
    }
    w.cmd(json!({"op":"layout","source":w.id,"screens":map}));
    let epoch = w.view()["layout"]["epoch"].clone();
    for desk in [&w, &m, &a] {
        desk.wait("settled", |v| v["layout"]["epoch"] == epoch);
        desk.live(2);
        desk.drain()
    }
    assert!(w.input(0, 639., 220., 7., 0., 0, false));
    m.event("motion");
    assert!(w.input(1, 0., 0., 0., 0., 1, true));
    assert_eq!(m.event("input")["down"], true);
    if screen_off {
        a.cmd(json!({"op":"screen_off","enabled":true,"wake":true}));
        for desk in [&w, &m] {
            desk.wait("tablet reported screen off", |v| {
                v["devices"]
                    .as_array()
                    .unwrap()
                    .iter()
                    .any(|p| p["id"] == a.id && p["info"]["screen_off"] == true)
            });
        }
    }
    {
        let mut state = a.engine.state.lock();
        state.next_ping = Instant::now() + Duration::from_secs(30);
        // Simulate a frozen app. It cannot accept or initiate a reconnection.
        if screen_off {
            state.suspended = true;
        }
    }
    for desk in [&w, &m] {
        desk.wait("tablet heartbeat expired", |v| {
            v["connection_stats"]["timeouts"].as_u64().unwrap_or(0) > 0
        });
        let view = desk.view();
        let loss = &view["connection_stats"]["last_link"];
        assert_eq!(loss["platform"], "Android");
        assert_eq!(loss["reason"], "未收到设备心跳");
        assert_eq!(loss["on_input_route"], false);
        assert!(loss["age_ms"].is_u64());
        assert_eq!(view["layout"]["epoch"], epoch);
        assert_eq!(view["active"], true);
        if screen_off {
            let devices = view["devices"].as_array().unwrap();
            let sleeping = devices.iter().find(|p| p["id"] == a.id).unwrap();
            assert_eq!(sleeping["detail"], "息屏断连 · 按电源键");
            assert_eq!(sleeping["can_wake"], false);
            assert_eq!(sleeping["ready"], false);
            assert!(!desk.engine.state.lock().can_input(&a.id));
        }
    }
    assert_eq!(w.view()["remote"], true);
    assert!(w.input(1, 0., 0., 0., 0., 1, false));
    assert_eq!(m.event("input")["down"], false);
    a.engine.state.lock().next_ping = Instant::now();
    if screen_off {
        a.cmd(json!({"op":"suspend","enabled":false}));
        a.cmd(json!({"op":"screen_off","enabled":false}));
    }
    for desk in [&w, &m, &a] {
        desk.live(2);
        assert_eq!(desk.view()["layout"]["epoch"], epoch);
    }
    w.wait("tablet ready after return", |_| {
        w.engine.state.lock().can_input(&a.id)
    });
}

#[test]
fn silent_master_pauses_others_and_discards_unpasted_files() {
    let a = Desk::new("Android", 1);
    let m = Desk::new("macOS", 1);
    let w = Desk::new("Windows", 1);
    a.pair(&m);
    a.pair(&w);
    m.pair(&w);
    a.play();
    for d in [&a, &w, &m] {
        d.live(2)
    }
    let file = w._tmp.path().join("unconfirmed.bin");
    fs::write(&file, [1u8, 2]).unwrap();
    w.cmd(json!({"op":"share","to":m.id,"paths":[file],"type":"files"}));
    let offer = m.event("clip_files");
    let t = Instant::now();
    // The transport remains connected. Only application heartbeats stop.
    a.engine.state.lock().next_ping = t + Duration::from_secs(30);
    // A layout acknowledgement can still be in flight after the last
    // heartbeat (for example while another participant disconnects).
    thread::sleep(Duration::from_millis(550));
    {
        use screenweave::model::Message;
        let s = a.engine.state.lock();
        s.broadcast(Message::Ack {
            epoch: s.saved.layout.epoch.clone(),
        });
    }
    for d in [&m, &w] {
        d.wait("lease expired", |v| {
            v["active"] == false && v["transfers"].as_array().unwrap().is_empty()
        });
        assert_eq!(d.view()["layout"]["lead"], a.id);
        assert_eq!(
            d.view()["connection_stats"]["last_link"]["on_input_route"],
            true
        );
        assert_eq!(
            d.view()["devices"]
                .as_array()
                .unwrap()
                .iter()
                .filter(|p| p["online"] == true)
                .count(),
            1
        );
    }
    assert!(t.elapsed() < Duration::from_secs(3));
    assert!(m
        .engine
        .command(json!({"op":"paste","id":offer["id"]}))
        .is_err());
    assert!(!m._tmp.path().join("inbox").exists());
}

#[test]
fn clipboard_policy_changes_preserve_input_and_cancel_stale_files() {
    let a = Desk::new("Windows", 1);
    let b = Desk::new("macOS", 1);
    a.pair(&b);
    a.play();
    a.live(1);
    b.live(1);
    a.drain();
    b.drain();
    let src = a._tmp.path().join("file.bin");
    fs::write(&src, b"original").unwrap();
    a.cmd(json!({"op":"share","to":b.id,"type":"files","paths":[src]}));
    let file = b.event("clip_files");
    assert!(a.input(0, 639., 128., 30., 0., 0, false));
    b.event("motion");
    assert!(a.input(3, 0., 0., 0., 0., 224, true));
    assert_eq!(b.event("input")["code"], 224);
    assert!(a.input(3, 0., 0., 0., 0., 224, false));
    b.wait("key release", |_| b.engine.state.lock().router.rx_seq >= 3);
    b.cmd(json!({"op":"prefs","values":{"clipboard":false}}));
    assert_eq!(b.event("input")["down"], false);
    a.wait("cancel on receiver revoke", |v| {
        v["transfers"].as_array().unwrap().is_empty()
    });
    assert!(b
        .engine
        .command(json!({"op":"paste","id":file["id"]}))
        .is_err());
    assert_eq!(a.view()["remote"], true);
}

/// Isolated longevity fixture. No global input capture or native clipboard access.
/// Set SW_SOAK_SECONDS to shorten this to an explicit smoke test in development.
#[test]
#[ignore = "8-hour, 30-reconnect longevity check"]
fn loopback_longevity() {
    let a = Desk::new("Android", 1);
    let m = Desk::new("macOS", 1);
    let w = Desk::new("Windows", 2);
    a.pair(&m);
    a.pair(&w);
    m.pair(&w);
    a.play();
    let peers = [&a, &m, &w];
    for d in peers {
        d.live(2)
    }
    let seconds = std::env::var("SW_SOAK_SECONDS")
        .ok()
        .and_then(|s| s.parse::<u64>().ok())
        .unwrap_or(8 * 3600);
    let begin = Instant::now();
    let duration = Duration::from_secs(seconds);
    let mut cycles = 0;
    let mut snapshots = 0;
    let mut max_pause = Duration::ZERO;
    let mut max_join = Duration::ZERO;
    println!(
        "process={} duration_s={seconds} isolated_nodes=3 screens=4",
        std::process::id()
    );
    for i in 0..=30 {
        let deadline = begin + duration.mul_f64((i + 1) as f64 / 31.);
        loop {
            for d in peers {
                let v = d.view();
                assert_eq!(v["active"], true);
                assert_eq!(v["layout"]["screens"].as_array().unwrap().len(), 4);
                assert_eq!(
                    v["devices"]
                        .as_array()
                        .unwrap()
                        .iter()
                        .filter(|p| p["ready"] == true)
                        .count(),
                    2
                );
                assert_eq!(v["transfers"], json!([]));
                d.drain();
            }
            snapshots += 1;
            if Instant::now() >= deadline {
                break;
            }
            thread::sleep(
                deadline
                    .saturating_duration_since(Instant::now())
                    .min(Duration::from_secs(5)),
            );
        }
        if i == 30 {
            break;
        }
        let t = Instant::now();
        let master = peers[i % 3];
        let next = peers[(i + 1) % 3];
        master.cmd(json!({"op":"suspend","enabled":true}));
        for d in peers {
            d.wait("all paused", |v| v["active"] == false)
        }
        max_pause = max_pause.max(t.elapsed());
        let t = Instant::now();
        master.cmd(json!({"op":"suspend","enabled":false}));
        for d in peers {
            d.live(2)
        }
        master.cmd(json!({"op":"lead","id":next.id}));
        for d in peers {
            d.wait("joined and switched", |v| {
                v["layout"]["lead"] == next.id
                    && v["layout"]["screens"].as_array().unwrap().len() == 4
            });
            d.live(2);
        }
        max_join = max_join.max(t.elapsed());
        cycles += 1;
        println!("elapsed_s={} reconnects={cycles} samples={snapshots} max_suspend_ms={} max_rejoin_and_switch_ms={}",begin.elapsed().as_secs(),max_pause.as_millis(),max_join.as_millis());
    }
    assert_eq!(cycles, 30);
    println!("PASS elapsed_s={} reconnects={cycles} samples={snapshots} max_suspend_ms={} max_rejoin_and_switch_ms={}",begin.elapsed().as_secs(),max_pause.as_millis(),max_join.as_millis());
}

#[test]
fn undo_changes_only_shared_geometry_and_never_revives_removed_panels() {
    let a = Desk::new("Mac", 2);
    let original = a.view()["layout"]["screens"].clone();
    a.cmd(json!({"op":"place","node":a.id,"id":"1","x":-640,"y":0}));
    assert_eq!(a.view()["can_undo"], true);
    assert_ne!(original, a.view()["layout"]["screens"]);
    a.cmd(json!({"op":"undo_layout"}));
    assert_eq!(original, a.view()["layout"]["screens"]);
    assert_eq!(a.view()["can_undo"], false);
    a.cmd(json!({"op":"place","node":a.id,"id":"1","x":-640,"y":0}));
    a.cmd(json!({"op":"displays","displays":[a.view()["displays"][0]]}));
    assert!(a.engine.command(json!({"op":"undo_layout"})).is_err());
    assert_eq!(a.view()["layout"]["screens"].as_array().unwrap().len(), 1);
}

#[test]
fn recheck_file_copy_without_polling_and_reject_changed_source() {
    let a = Desk::new("Mac", 1);
    let b = Desk::new("Windows", 1);
    a.pair(&b);
    a.play();
    a.live(1);
    b.live(1);
    let path = a._tmp.path().join("源文件.txt");
    fs::write(&path, b"first").unwrap();
    for new_stamp in [832, 831] {
        a.cmd(json!({"op":"share","type":"files","paths":[path],"stamp":831,"to":b.id}));
        let f = b.event("clip_files");
        let id = &f["id"];
        assert_eq!(a.view()["transfers"][0]["bytes"], 0);
        b.cmd(json!({"op":"paste","id":id}));
        assert_eq!(a.event("confirm_file")["id"], *id);
        assert_eq!(a.view()["transfers"][0]["bytes"], 0);
        if new_stamp == 831 {
            fs::write(&path, b"replaced contents").unwrap();
        }
        a.cmd(json!({"op":"confirm_file","id":id,"stamp":new_stamp}));
        b.wait("stale copy cancelled", |v| {
            v["transfers"].as_array().unwrap().is_empty()
        });
        assert_eq!(
            fs::read_dir(b._tmp.path().join("inbox")).unwrap().count(),
            0
        );
    }
    a.cmd(json!({"op":"share","type":"files","paths":[path],"stamp":857,"to":b.id}));
    let id = b.event("clip_files")["id"].clone();
    b.cmd(json!({"op":"paste","id":id}));
    a.event("confirm_file");
    a.cmd(json!({"op":"confirm_file","id":id,"stamp":857}));
    let result = b.event("received");
    assert_eq!(
        fs::read(result["paths"][0].as_str().unwrap()).unwrap(),
        b"replaced contents"
    );
}

#[test]
fn receiver_permission_is_ephemeral_and_never_disables_file_sharing() {
    let a = Desk::new("Windows", 1);
    let b = Desk::new("Android", 1);
    a.pair(&b);
    a.play();
    a.live(1);
    b.live(1);
    assert_eq!(a.view()["can_receive"], false);
    assert_eq!(b.view()["can_receive"], true);
    assert!(a.input(0, 639., 128., 30., 0., 0, false));
    b.event("motion");
    assert!(a.input(3, 0., 0., 0., 0., 224, true));
    b.event("input");
    b.cmd(json!({"op":"receiver_ready","enabled":false}));
    b.event("release");
    a.wait("receiver stopped", |v| {
        v["can_capture"] == false && v["remote"] == false
    });
    assert_eq!(b.view()["prefs"]["control"], true);
    assert!(!a.input(0, 639., 128., 10., 0., 0, false));
    let path = a._tmp.path().join("zero.txt");
    fs::write(&path, b"").unwrap();
    a.cmd(json!({"op":"share","type":"drop","manual":true,"to":b.id,"paths":[path]}));
    assert!(fs::read(b.event("received")["paths"][0].as_str().unwrap())
        .unwrap()
        .is_empty());
    b.cmd(json!({"op":"receiver_ready","enabled":true}));
    a.wait("receiver restored", |v| v["can_capture"] == true);
    assert!(a.input(0, 639., 128., 10., 0., 0, false));
    b.event("motion");
}

#[test]
fn busy_hook_preserves_local_privacy_and_releases_remote_modifiers() {
    let a = Desk::new("Windows", 1);
    let b = Desk::new("Mac", 1);
    a.pair(&b);
    a.play();
    a.live(1);
    b.live(1);
    assert!(a.input(0, 639., 90., 8., 0., 0, false));
    b.event("motion");
    assert!(a.input(3, 0., 0., 0., 0., 225, true));
    b.event("input");
    let lock = a.engine.state.lock();
    assert!(a.input(3, 0., 0., 0., 0., 225, false));
    drop(lock);
    b.event("release");
    a.event("release");
    assert_eq!(a.view()["remote"], false);
    assert_eq!(a.view()["active"], true);
    assert_eq!(b.view()["active"], true);
    assert!(!a.input(3, 0., 0., 0., 0., 4, true));
    assert!(a.input(0, 639., 90., 8., 0., 0, false));
    b.event("motion");
    assert!(a.input(3, 0., 0., 0., 0., 4, true));
    assert_eq!(b.event("input")["code"], 4);
    assert!(a.input(3, 0., 0., 0., 0., 4, false));
    assert_eq!(b.event("input")["down"], false);
}

#[test]
fn busy_hook_returns_a_drag_locally_but_never_resumes_an_emergency_stop() {
    let w = Desk::new("Windows", 1);
    let m = Desk::new("macOS", 1);
    w.pair(&m);
    w.play();
    w.live(1);
    m.live(1);
    let epoch = w.view()["layout"]["epoch"].clone();
    for emergency in [false, true] {
        assert!(w.input(0, 639., 200., 9., 0., 0, false));
        m.event("motion");
        assert!(w.input(1, 0., 0., 0., 0., 1, true));
        assert_eq!(m.event("input")["down"], true);
        w.drain();
        let lock = w.engine.state.lock();
        assert!(w.input(1, 0., 0., 0., 0., 1, false));
        if emergency {
            assert!(w.input(4, 0., 0., 0., 0., 0, false));
        }
        drop(lock);
        m.event("release");
        w.event("release");
        assert_eq!(w.view()["remote"], false);
        if emergency {
            w.wait("emergency pause", |v| v["active"] == false);
            m.wait("peer paused", |v| v["active"] == false);
            assert!(!w.input(0, 639., 200., 9., 0., 0, false));
        } else {
            assert_eq!(w.view()["active"], true);
            assert_eq!(w.view()["layout"]["epoch"], epoch);
            assert_eq!(m.view()["active"], true);
        }
    }
}

#[test]
fn clipboard_recheck_survives_unrelated_switch_and_manual_mode() {
    let a = Desk::new("Windows", 1);
    let b = Desk::new("Mac", 1);
    a.pair(&b);
    a.play();
    a.live(1);
    b.live(1);
    a.drain();
    b.drain();
    let p = a._tmp.path().join("anything.bin");
    fs::write(&p, b"proof").unwrap();
    a.cmd(json!({"op":"share","type":"files","paths":[p],"stamp":1001,"to":b.id}));
    let id = b.event("clip_files")["id"].clone();
    b.cmd(json!({"op":"paste","id":id}));
    a.wait("recheck pending", |v| v["transfers"][0]["started"] == true);
    a.cmd(json!({"op":"prefs","values":{"manual_text":false,"drop":false}}));
    assert_eq!(a.event("confirm_file")["id"], id);
    a.cmd(json!({"op":"confirm_file","id":id,"stamp":1001}));
    assert_eq!(
        fs::read(b.event("received")["paths"][0].as_str().unwrap()).unwrap(),
        b"proof"
    );
}

#[test]
fn partial_downloads_cleanup_on_pause_cancel_and_permission_revocation() {
    let a = Desk::new("Windows", 1);
    let b = Desk::new("Mac", 1);
    a.pair(&b);
    a.play();
    a.live(1);
    b.live(1);
    let file = a._tmp.path().join("large-test.bin");
    fs::File::create(&file)
        .unwrap()
        .set_len(96 * 1024 * 1024)
        .unwrap();
    let dir = b._tmp.path().join("inbox");
    fs::create_dir(&dir).unwrap();
    let old = dir.join("large-test.bin");
    fs::write(&old, b"original").unwrap();
    for mode in ["cancel", "revoke", "pause"] {
        let result = a
            .engine
            .command(json!({"op":"share","type":"drop","manual":true,"to":b.id,"paths":[file]}))
            .unwrap();
        let id = &result["transfer"];
        b.wait("body in flight", |v| {
            v["transfers"][0]["bytes"].as_u64().unwrap_or(0) > 0
        });
        match mode {
            "pause" => a.cmd(json!({"op":"pause","paused":true})),
            "revoke" => b.cmd(json!({"op":"prefs","values":{"drop":false}})),
            _ => b.cmd(json!({"op":"cancel","id":id})),
        }
        for d in [&a, &b] {
            d.wait("transfer stopped", |v| {
                v["transfers"].as_array().unwrap().is_empty()
            })
        }
        b.wait("partial cleanup", |_| {
            fs::read_dir(&dir).unwrap().count() == 1
        });
        assert_eq!(fs::read(&old).unwrap(), b"original");
        assert_eq!(fs::metadata(&file).unwrap().len(), 96 * 1024 * 1024);
        if mode == "revoke" {
            b.cmd(json!({"op":"prefs","values":{"drop":true}}));
            a.wait("allowed again", |v| v["devices"][0]["info"]["drop"] == true);
        }
    }
    a.play();
    a.live(1);
    b.live(1);
    assert!(a.view()["transfers"].as_array().unwrap().is_empty());
    assert!(b.view()["transfers"].as_array().unwrap().is_empty());
}

#[test]
fn batch_transfer_resolves_duplicate_names_and_rejects_links() {
    let a = Desk::new("macOS", 1);
    let b = Desk::new("Android", 1);
    a.pair(&b);
    a.play();
    a.live(1);
    b.live(1);
    let d = a._tmp.path().join("other");
    fs::create_dir(&d).unwrap();
    let one = a._tmp.path().join("同名图像.png");
    let two = d.join("同名图像.png");
    fs::write(&one, b"one").unwrap();
    fs::write(&two, b"two").unwrap();
    let drop = |paths: Value| {
        a.engine
            .command(json!({"op":"share","manual":true,"type":"drop","paths":paths,"to":b.id}))
    };
    assert!(drop(json!([d])).is_err());
    #[cfg(unix)]
    {
        let link = d.join("alias");
        std::os::unix::fs::symlink(&one, &link).unwrap();
        assert!(drop(json!([one, link])).is_err());
    }
    drop(json!([one, two])).unwrap();
    let result = b.event("received");
    let paths = result["paths"].as_array().unwrap();
    assert_eq!(paths.len(), 2);
    assert_ne!(paths[0], paths[1]);
    assert_eq!(fs::read(paths[0].as_str().unwrap()).unwrap(), b"one");
    assert_eq!(fs::read(paths[1].as_str().unwrap()).unwrap(), b"two");
}

#[test]
fn queued_relative_deltas_never_reenter_a_different_edge() {
    let a = Desk::new("Android", 1);
    let b = Desk::new("macOS", 1);
    let w = Desk::new("Windows", 1);
    a.pair(&b);
    a.pair(&w);
    b.pair(&w);
    a.play();
    for d in [&a, &b, &w] {
        d.live(2)
    }
    let mut map = a.view()["layout"]["screens"].clone();
    for row in map.as_array_mut().unwrap() {
        row["x"] = json!(if row["node"] == b.id {
            -640
        } else if row["node"] == w.id {
            640
        } else {
            0
        });
        row["y"] = json!(0);
    }
    a.cmd(json!({"op":"layout","screens":map}));
    for d in [&a, &b, &w] {
        d.wait("arrange", |v| v["layout"]["screens"] == map);
        d.live(2);
        d.drain()
    }
    assert!(a.input(0, 639., 90., 12., 0., 0, false));
    w.event("motion");
    a.wait("entered Windows", |_| {
        a.engine.state.lock().router.pending.is_none()
    });
    assert!(a.input(5, 0., 0., -27., 0., 0, false));
    assert_eq!(a.view()["remote"], false);
    for _ in 0..32 {
        assert!(!a.input(5, 0., 0., -120., 0., 0, false));
    }
    assert_eq!(a.view()["focus"], a.id);
    assert!(!a.view()["remote"].as_bool().unwrap());
    assert!(a.input(0, 0., 200., -25., 0., 0, false));
    b.event("motion");
    assert_eq!(a.view()["focus"], b.id);
}

#[test]
fn screen_off_preserves_tablet_lease_and_nonleader_can_assign_a_third_device() {
    let w = Desk::new("Windows", 2);
    let a = Desk::new("Android", 1);
    let m = Desk::new("macOS", 1);
    w.pair(&a);
    w.pair(&m);
    m.pair(&a);
    w.cmd(json!({"op":"layout","source":w.id}));
    w.play();
    for p in [&w, &a, &m] {
        p.live(2)
    }
    let map = w.view()["layout"]["screens"].clone();
    a.cmd(json!({"op":"screen_off","enabled":true}));
    w.wait("sleep indicated", |v| {
        v["devices"].as_array().unwrap().iter().any(|p| {
            p["id"] == a.id
                && p["info"]["screen_off"] == true
                && p["info"]["control"] == false
                && p["info"]["clipboard"] == false
        })
    });
    assert!(!w.engine.state.lock().can_input(&a.id));
    assert!(!a.view()["can_receive"].as_bool().unwrap());
    assert!(m
        .engine
        .command(json!({"op":"share","type":"text","manual":true,"text":"sleep","to":a.id}))
        .is_err());
    thread::sleep(Duration::from_millis(3000));
    for p in [&w, &a, &m] {
        p.live(2);
        assert_eq!(p.view()["layout"]["screens"], map)
    }
    a.cmd(json!({"op":"screen_off","enabled":false}));
    m.wait("awake", |v| {
        v["devices"]
            .as_array()
            .unwrap()
            .iter()
            .any(|p| p["id"] == a.id && p["info"]["control"] == true)
    });
    m.cmd(json!({"op":"lead","id":a.id}));
    for p in [&w, &a, &m] {
        p.wait("third device appointed", |v| v["layout"]["lead"] == a.id);
        p.live(2)
    }
    a.cmd(json!({"op":"screen_off","enabled":true}));
    thread::sleep(Duration::from_millis(3100));
    for p in [&w, &a, &m] {
        p.live(2);
        assert_eq!(p.view()["layout"]["source"], w.id)
    }
    assert!(w.engine.state.lock().can_input(&m.id));
    a.cmd(json!({"op":"suspend","enabled":true}));
    for p in [&w, &m] {
        p.wait("master actually gone", |v| v["active"] == false);
    }
}
#[test]
fn transient_disconnect_reserves_slot_without_swallowing_input() {
    let w = Desk::new("Windows", 1);
    let a = Desk::new("Android", 1);
    w.pair(&a);
    w.play();
    w.live(1);
    a.live(1);
    let original = w.view()["layout"].clone();
    a.cmd(json!({"op":"suspend","enabled":true}));
    w.wait("radio outage", |v| v["devices"][0]["reconnecting"] == true);
    assert_eq!(w.view()["layout"], original);
    assert!(!w.input(0, 639., 55., 7., 0., 0, false));
    a.cmd(json!({"op":"suspend","enabled":false}));
    w.live(1);
    a.live(1);
    assert_eq!(w.view()["layout"]["screens"], original["screens"]);
    assert!(w.view()["connection_stats"]["resumes"].as_u64().unwrap() > 0);
}
#[test]
fn mapped_side_button_uses_destination_modifiers_and_respects_keyboard_off() {
    let w = Desk::new("Windows", 1);
    let m = Desk::new("macOS", 1);
    w.pair(&m);
    w.play();
    w.live(1);
    m.live(1);
    assert!(!w.input(6, 0., 0., 0., 0., 1, true));
    assert!(w.input(0, 639., 40., 8., 0., 0, false));
    m.event("motion");
    for (action, letter) in [(1, 6), (2, 25)] {
        assert!(w.input(6, 0., 0., 0., 0., action, true));
        assert!(w.input(6, 0., 0., 0., 0., action, false));
        for (hid, down) in [(227, true), (letter, true), (letter, false), (227, false)] {
            let e = m.event("input");
            assert_eq!(e["code"], hid);
            assert_eq!(e["down"], down);
        }
    }
    w.cmd(json!({"op":"layout","keys":false}));
    w.live(1);
    m.live(1);
    assert!(w.input(0, 639., 40., 8., 0., 0, false));
    m.event("motion");
    assert!(!w.input(6, 0., 0., 0., 0., 1, true));
}
#[test]
fn quick_pair_one_code_one_session_and_revoke() {
    let w = Desk::new("Windows", 1);
    let a = Desk::new("Android", 1);
    a.cmd(json!({"op":"pairing","enabled":true}));
    let pin = a.view()["pair_pin"].as_str().unwrap().to_owned();
    assert_eq!(pin.len(), 4);
    w.cmd(json!({"op":"connect","addr":a.addr,"id":a.id}));
    w.wait("PIN supported", |v| v["pending"][0]["quick"] == true);
    w.cmd(json!({"op":"verify_pin","id":a.id,"pin":pin}));
    w.wait("PIN approved", |v| v["devices"][0]["online"] == true);
    a.wait("automatic approval", |v| v["devices"][0]["online"] == true);
    assert_eq!(a.view()["pair_pin"], "");
    assert!(w
        .engine
        .command(json!({"op":"verify_pin","id":a.id,"pin":pin}))
        .is_err());
    assert!(!serde_json::to_string(&w.engine.state.lock().saved)
        .unwrap()
        .contains("pair_pin"));
    a.cmd(json!({"op":"forget","id":w.id}));
    a.wait("standalone leader", |v| {
        v["devices"] == json!([]) && v["is_leader"] == true && v["layout"]["paused"] == true
    });
    assert_eq!(a.view()["layout"]["screens"].as_array().unwrap().len(), 1);
}
#[test]
fn wrong_pin_attempts_are_shared_and_locking_revokes_gate() {
    let a = Desk::new("Android", 1);
    let w = Desk::new("Windows", 1);
    a.cmd(json!({"op":"pairing","enabled":true}));
    let original = a.view()["pair_pin"].as_str().unwrap().to_owned();
    let bad = if original == "0000" { "0001" } else { "0000" };
    w.cmd(json!({"op":"connect","addr":a.addr,"id":a.id}));
    w.wait("pending", |v| v["pending"][0]["quick"] == true);
    assert!(w
        .engine
        .command(json!({"op":"verify_pin","id":a.id,"pin":"12a3"}))
        .is_err());
    for _ in 0..3 {
        w.cmd(json!({"op":"verify_pin","id":a.id,"pin":bad}));
        w.wait("bad code reported", |v| {
            v["pending"][0]["checking"] == false
        });
        a.wait("failure returned", |v| v["pending"][0]["checking"] == false);
        assert_eq!(a.view()["devices"], json!([]));
    }
    assert_eq!(a.view()["pair_pin"], "");
    w.cmd(json!({"op":"verify_pin","id":a.id,"pin":original}));
    w.wait("locked", |v| v["pending"][0]["checking"] == false);
    assert_eq!(w.view()["devices"], json!([]));
    a.cmd(json!({"op":"refresh_pin"}));
    assert_eq!(a.view()["pair_pin"].as_str().unwrap().len(), 4);
    a.cmd(json!({"op":"screen_off","enabled":true}));
    assert_eq!(a.view()["pair_pin"], "");
    assert_eq!(a.view()["pairing"], false);
    assert!(a.engine.command(json!({"op":"refresh_pin"})).is_err());
    w.wait("request gone", |v| v["pending"] == json!([]));
}
#[test]
fn closing_pairing_cancels_half_approved_request() {
    let local = Desk::new("macOS", 1);
    let peer = Desk::new("Windows", 1);
    local.cmd(json!({"op":"pairing","enabled":true}));
    peer.cmd(json!({"op":"connect","addr":local.addr, "id":local.id}));
    local.wait("incoming", |v| v["pending"][0]["id"] == peer.id);
    let code = local.view()["pending"][0]["code"].clone();
    local.cmd(json!({"op":"approve","id":peer.id,"code":code}));
    local.cmd(json!({"op":"pairing","enabled":false}));
    assert_eq!(local.view()["pending"], json!([]));
    peer.wait("approval withdrawn", |v| v["pending"] == json!([]));
    assert_eq!(local.view()["devices"], json!([]));
    assert_eq!(peer.view()["devices"], json!([]));
}

#[test]
fn sleeping_tablet_edge_can_only_request_reconnect_then_a_fresh_authorized_wake() {
    check_sleeping_tablet_edge("Windows");
}

#[test]
fn mac_source_can_reconnect_a_sleeping_android_without_taking_input() {
    check_sleeping_tablet_edge("macOS");
}

fn check_sleeping_tablet_edge(platform: &str) {
    let w = Desk::new(platform, 1);
    let a = Desk::new("Android", 1);
    w.pair(&a);
    w.play();
    w.live(1);
    a.live(1);
    assert_eq!(a.view()["devices"][0]["wake_source"], true);
    assert_eq!(w.view()["devices"][0]["wake_source"], false);
    let hint = "b60a9d07d112eff8";
    let dark =
        |marker: &str| json!({"op":"screen_off","enabled":true,"wake":true,"wake_hint":marker});
    assert!(a.engine.command(dark("invalid")).is_err());
    assert!(w.engine.command(dark(hint)).is_err());
    assert!(!a.view()["screen_off"].as_bool().unwrap());
    for trial in [
        "frozen_live",
        "rejoin",
        "nudge",
        "new_sleep",
        "cancel",
        "timeout",
    ] {
        a.cmd(dark(hint));
        w.wait("hint for this source", |v| {
            v["devices"][0]["info"]["wake_hint"] == hint
        });
        // A frozen receiver cannot process the wake message. Keep the
        // established layout but stop its heartbeat and reconnection.
        {
            let mut frozen = a.engine.state.lock();
            frozen.suspended = true;
            frozen.next_ping = Instant::now() + Duration::from_secs(30);
        }
        let prior_signals = w.view()["connection_stats"]["wake_signals"]
            .as_u64()
            .unwrap();
        if trial == "frozen_live" {
            // A suspended tablet can still look online until the lease
            // expires. The one outward push must cover that gap.
            assert_eq!(w.view()["devices"][0]["can_wake"], true);
            assert!(!w.input(0, 639., 100., 8., 0., 0, false));
            assert_eq!(w.view()["remote"], false);
        }
        w.wait("sleeping peer no longer reachable", |v| {
            v["devices"][0]["reconnecting"] == true
        });
        let view = w.view();
        assert_eq!(view["devices"][0]["can_wake"], false);
        assert_eq!(view["devices"][0]["ready"], false);
        assert_eq!(view["can_capture"], true);
        assert_eq!(view["remote"], false);
        assert!(w
            .engine
            .command(json!({"op":"wake_display","id":a.id}))
            .is_err());
        w.drain();
        a.drain();
        let signals = prior_signals;
        if trial != "frozen_live" {
            assert!(!w.input(1, 639., 100., 0., 0., 1, true));
            assert!(!w.input(0, 639., 100., 8., 0., 0, false));
            assert!(!w.input(1, 639., 100., 0., 0., 1, false));
            thread::sleep(Duration::from_millis(200));
            assert_eq!(w.view()["connection_stats"]["wake_signals"], signals);
            for _ in 0..6 {
                assert!(!w.input(0, 639., 100., 8., 0., 0, false));
            }
        }
        w.wait("one reconnect request", |v| {
            v["connection_stats"]["wake_signals"] == signals + 1
        });
        assert_eq!(w.view()["connection_stats"]["wake_signals"], signals + 1);
        assert_eq!(w.view()["remote"], false);
        if trial == "nudge" {
            // Tangential reports at a clipped edge or a 1 px recoil while
            // Android reconnects must not discard the already announced wake.
            for (x, dx, dy) in [(639., 0., 3.), (639., -1., 2.), (638., 0., -4.)] {
                assert!(!w.input(0, x, 100., dx, dy, 0, false));
                assert_eq!(w.view()["remote"], false);
            }
        }
        if trial == "new_sleep" {
            a.cmd(dark("44ce389374aefec1"));
        }
        if trial == "cancel" {
            assert!(!w.input(0, 520., 100., -30., 0., 0, false));
        }
        if trial == "timeout" {
            thread::sleep(Duration::from_millis(7300));
            assert_eq!(w.view()["devices"][0]["detail"], "未连上 · 按电源键");
            assert_eq!(w.view()["connection_stats"]["wake_signals"], signals + 1);
            assert_eq!(w.view()["remote"], false);
        }
        a.cmd(json!({"op":"suspend","enabled":false}));
        a.cmd(json!({"op":"network_changed"}));
        w.live(1);
        a.live(1);
        if matches!(trial, "frozen_live" | "rejoin" | "nudge") {
            a.event("wake_display");
        }
        thread::sleep(Duration::from_millis(260));
        while let Some(e) = a.engine.wait(0) {
            assert!(!matches!(
                e["kind"].as_str(),
                Some("wake_display" | "input" | "motion" | "native_enter")
            ));
        }
        assert_eq!(w.view()["remote"], false);
        a.cmd(json!({"op":"screen_off","enabled":false}));
        w.wait("ready again", |v| {
            v["devices"][0]["info"]["control"] == true
        });
    }
    assert!(w.input(0, 639., 100., 8., 0., 0, false));
    a.event("motion");
}

fn frozen_pair(platform: &str) -> (Desk, Desk) {
    let source = Desk::new(platform, 1);
    let tablet = Desk::new("Android", 1);
    source.pair(&tablet);
    source.play();
    source.live(1);
    tablet.live(1);
    let marker = "1f2600fedcba9876";
    tablet.cmd(json!({"op":"screen_off","enabled":true,"wake":true,"wake_hint":marker}));
    source.wait("sleep registration", |s| {
        s["devices"][0]["info"]["wake_hint"] == marker && s["devices"][0]["ready"] == true
    });
    {
        let mut frozen = tablet.engine.state.lock();
        frozen.suspended = true;
        frozen.next_ping = Instant::now() + Duration::from_secs(60);
    }
    source.wait("sleeping slot reserved", |v| {
        v["devices"][0]["reconnecting"] == true
    });
    tablet.drain();
    (source, tablet)
}

#[test]
fn sleeping_tablet_survives_desktop_restart_but_checked_edge_intent_does_not() {
    for platform in ["macOS", "Windows"] {
        let (source, tablet) = frozen_pair(platform);
        let map = source.view()["layout"]["screens"].clone();
        assert!(!source.input(0, 639., 200., 12., 0., 0, false));
        source.wait("first edge", |v| v["connection_stats"]["wake_signals"] == 1);
        let source = source.restart();
        let after = source.view();
        assert_eq!(
            after["layout"]["screens"], map,
            "a sleeping panel was dropped on restart"
        );
        assert_eq!(after["devices"][0]["ready"], false);
        assert_eq!(after["can_capture"], true);
        assert_eq!(after["remote"], false);
        thread::sleep(Duration::from_millis(380));
        assert_eq!(source.view()["connection_stats"]["wake_signals"], 0);
        assert!(!source.input(0, 639., 200., 12., 0., 0, false));
        source.wait("fresh gesture after restart", |v| {
            v["connection_stats"]["wake_signals"] == 1
        });
        tablet.cmd(json!({"op":"suspend","enabled":false}));
        tablet.cmd(json!({"op":"connect","addr":source.addr,"id":source.id}));
        source.live(1);
        tablet.live(1);
        tablet.event("wake_display");
        assert_eq!(source.view()["connection_stats"]["rejoined_wakes"], 1);
        assert_eq!(source.view()["remote"], false);
        tablet.cmd(json!({"op":"screen_off","enabled":false}));
        source.wait("tablet awake", |v| {
            v["devices"][0]["info"]["control"] == true
        });
        tablet.engine.state.lock().suspended = true;
        let source = source.restart();
        assert_eq!(
            source.view()["layout"]["screens"].as_array().unwrap().len(),
            1
        );
        assert_eq!(source.view()["can_capture"], false);
    }
}

#[test]
fn sleeping_tablet_can_be_approached_again_after_other_displays_change() {
    let (source, tablet) = frozen_pair("macOS");
    assert!(!source.input(0, 639., 200., 12., 0., 0, false));
    source.wait("first edge", |v| v["connection_stats"]["wake_signals"] == 1);
    let mut displays = source.view()["displays"].clone();
    displays[0]["h"] = json!(500);
    source.cmd(json!({"op":"displays","displays":displays}));
    assert_eq!(
        source.view()["can_capture"],
        true,
        "an unrelated display update lost the sleeping edge"
    );
    assert!(!source.input(0, 639., 200., 12., 0., 0, false));
    source.wait("fresh attempt on new layout", |v| {
        v["connection_stats"]["wake_signals"] == 2
    });
    tablet
        .cmd(json!({"op":"screen_off","enabled":true,"wake":true,"wake_hint":"9999999999999999"}));
    tablet.cmd(json!({"op":"suspend","enabled":false}));
    tablet.cmd(json!({"op":"network_changed"}));
    source.live(1);
    tablet.live(1);
    thread::sleep(Duration::from_millis(300));
    assert_eq!(source.view()["connection_stats"]["rejoined_wakes"], 0);
    while let Some(event) = tablet.engine.wait(0) {
        assert!(!matches!(
            event["kind"].as_str(),
            Some("wake_display" | "input" | "motion" | "native_enter")
        ));
    }
}

#[test]
fn sleeping_tablet_invalid_reservations_never_arm_input_or_a_wake() {
    let (source, tablet) = frozen_pair("macOS");
    let id = &tablet.id;
    let original = source.engine.state.lock().saved.clone();
    assert!(original.tablet_sleep.contains_key(id));
    for problem in [
        "expired",
        "future",
        "bad_marker",
        "paused",
        "role",
        "removed",
        "not_android",
        "no_mouse",
        "missing_screen",
        "guest",
    ] {
        let mut saved = original.clone();
        match problem {
            "expired" => saved.tablet_sleep.get_mut(id).unwrap().expires_at = 1,
            "future" => saved.tablet_sleep.get_mut(id).unwrap().expires_at = u64::MAX,
            "bad_marker" => saved.tablet_sleep.get_mut(id).unwrap().marker = "malformed".into(),
            "paused" => saved.layout.paused = true,
            "role" => saved.layout.source = id.clone(),
            "removed" => {
                saved.trusted.remove(id);
            }
            "not_android" => saved.trusted.get_mut(id).unwrap().os = "Windows".into(),
            "no_mouse" => saved.layout.mouse = false,
            "missing_screen" => saved.layout.screens.retain(|s| s.node != *id),
            "guest" => saved.layout.guests.push(id.clone()),
            _ => unreachable!(),
        }
        let tmp = tempfile::tempdir().unwrap();
        let mut config = source.config.clone();
        config.dir = tmp.path().join("profile");
        config.inbox = tmp.path().join("inbox");
        fs::create_dir_all(&config.dir).unwrap();
        saved.agent_local = false;
        saved
            .trusted
            .values_mut()
            .for_each(|d| d.addr = "127.0.0.1:0".parse().unwrap());
        fs::write(
            config.dir.join("desk-v1.json"),
            serde_json::to_vec(&saved).unwrap(),
        )
        .unwrap();
        let app = Engine::open(config).unwrap();
        assert!(app.state.lock().saved.tablet_sleep.is_empty(), "{problem}");
        assert_ne!(app.view()["can_capture"], true, "{problem}");
        assert!(!app.input(0, 639., 200., 44., 0., 0, false));
        assert_eq!(app.view()["connection_stats"]["wake_signals"], 0);
        drop(app);
    }
    source.cmd(json!({"op":"pause","paused":true}));
    source.play();
    assert!(source.engine.state.lock().saved.tablet_sleep.is_empty());
    assert_eq!(source.view()["can_capture"], false);
    assert!(!source.input(0, 639., 200., 44., 0., 0, false));
}

#[test]
fn sleeping_tablet_expires_without_a_restart_or_geometry_change() {
    let (source, tablet) = frozen_pair("macOS");
    assert_eq!(source.view()["can_capture"], true);
    {
        let mut state = source.engine.state.lock();
        state
            .saved
            .tablet_sleep
            .get_mut(&tablet.id)
            .unwrap()
            .expires_at = 1;
        state.next_ping = Instant::now();
        state.ticks();
    }
    assert_eq!(
        source.view()["can_capture"],
        false,
        "an expired reservation was still armed"
    );
    assert!(!source.input(0, 639., 200., 12., 0., 0, false));
    assert_eq!(source.view()["connection_stats"]["wake_signals"], 0);
}

#[test]
fn sleeping_tablet_idle_dials_are_bounded_but_a_gesture_or_network_change_is_immediate() {
    let (source, tablet) = frozen_pair("macOS");
    let mut s = source.engine.state.lock();
    // No real network request from these simulated scheduler passes.
    s.dialing.clear();
    let try_now = |s: &mut screenweave::state::State| {
        s.next_dial = Instant::now();
        s.ticks().iter().any(|(_, id)| *id == tablet.id)
    };
    // A brief connection followed by freezing must not reset the idle delay.
    for _ in 0..10 {
        assert!(!try_now(&mut s), "repeated idle dial to frozen peer");
    }
    assert!(!s.motion(639., 200., 10., 0.));
    assert!(s.ticks().iter().any(|(_, id)| *id == tablet.id));
    assert!(!try_now(&mut s));
    // Leave the background scheduler parked until we inspect the command.
    s.suspended = true;
    drop(s);
    source.cmd(json!({"op":"network_changed"}));
    let mut s = source.engine.state.lock();
    s.suspended = false;
    assert!(try_now(&mut s));
    assert!(!try_now(&mut s));
}

#[test]
fn a_single_tablet_edge_survives_lease_expiry_before_cleanup_and_a_late_ack() {
    for stale in [true, false] {
        let source = Desk::new("macOS", 1);
        let tablet = Desk::new("Android", 1);
        source.pair(&tablet);
        source.play();
        source.live(1);
        tablet.live(1);
        tablet.cmd(
            json!({"op":"screen_off","enabled":true,"wake":true,"wake_hint":"f123456789abcdef"}),
        );
        source.wait("dark tablet", |v| v["devices"][0]["can_wake"] == true);
        tablet.drain();
        {
            // Hardware can report a single outward motion between two
            // scheduler ticks. No input or wake is permitted yet.
            let mut state = source.engine.state.lock();
            let saved = state.saved.layout.epoch.clone();
            assert!(state.saved.tablet_sleep.contains_key(&tablet.id));
            let link = state.links.get_mut(&tablet.id).unwrap();
            if stale {
                link.alive = Instant::now() - Duration::from_secs(3);
            } else {
                link.ack.clear();
            }
            assert!(!state.can_wake(&tablet.id));
            assert!(!state.motion(639., 200., 13., 0.));
            assert!(!state.router.remote(&state));
            assert!(state.last_wake.is_none());
            let link = state.links.get_mut(&tablet.id).unwrap();
            link.alive = Instant::now();
            link.ack = saved;
        }
        source.wait("revalidated edge", |v| {
            v["connection_stats"]["rejoined_wakes"] == 1
        });
        tablet.event("wake_display");
        assert_eq!(source.view()["remote"], false);
        assert_eq!(source.view()["connection_stats"]["wake_signals"], 0);
    }
}

#[test]
fn mac_edge_wakes_display_without_injecting_or_transferring_focus() {
    verify_remote_wake("macOS");
}
#[test]
fn android_edge_wakes_display_without_injecting_or_transferring_focus() {
    verify_remote_wake("Android");
}
fn verify_remote_wake(os: &str) {
    let w = Desk::new("Windows", 1);
    let m = Desk::new(os, 1);
    w.pair(&m);
    w.play();
    w.live(1);
    m.live(1);
    m.cmd(json!({"op":"screen_off","enabled":true,"wake":true}));
    w.wait("ready to wake", |v| v["devices"][0]["can_wake"] == true);
    assert_eq!(w.view()["can_capture"], true);
    assert_eq!(m.view()["can_receive"], false);
    m.drain();
    for _ in 0..5 {
        assert!(!w.input(0, 639., 90., 12., 0., 0, false));
    }
    assert!(!w.view()["remote"].as_bool().unwrap());
    m.event("wake_display");
    thread::sleep(Duration::from_millis(70));
    while let Some(e) = m.engine.wait(0) {
        assert!(!matches!(
            e["kind"].as_str(),
            Some("wake_display" | "input" | "motion")
        ));
    }
    m.cmd(json!({"op":"screen_off","enabled":true,"wake":false}));
    w.wait("lock screen awake", |v| {
        v["devices"][0]["can_wake"] == false
    });
    assert!(!w.input(0, 639., 90., 12., 0., 0, false));
    m.cmd(json!({"op":"screen_off","enabled":false}));
    w.wait("unlocked", |v| v["devices"][0]["info"]["control"] == true);
    assert!(w.input(0, 639., 90., 12., 0., 0, false));
    m.event("motion");
}
#[test]
fn cycle_gesture_and_android_side_actions_preserve_normal_keyboard() {
    let w = Desk::new("Windows", 1);
    let a = Desk::new("Android", 1);
    w.pair(&a);
    w.play();
    w.live(1);
    a.live(1);
    assert!(w.input(6, 0., 0., 0., 0., 16, true));
    a.event("motion");
    w.wait("tablet focus", |v| v["focus"] == a.id);
    for code in [1, 2, 11, 8] {
        assert!(w.input(6, 0., 0., 0., 0., code, true));
        let e = a.event("input");
        assert_eq!(e["action"], "mouse_action");
        assert_eq!(e["code"], code);
    }
    assert!(w.input(6, 0., 0., 0., 0., 0x10306, true));
    for (key, down) in [
        (224, true),
        (225, true),
        (6, true),
        (6, false),
        (225, false),
        (224, false),
    ] {
        let e = a.event("input");
        assert_eq!(e["action"], "key");
        assert_eq!(e["code"], key);
        assert_eq!(e["down"], down);
    }
    assert!(w.input(3, 0., 0., 0., 0., 6, true));
    assert_eq!(a.event("input")["code"], 6);
    assert!(!w.input(6, 0., 0., 0., 0., 15, true));
    assert!(w.input(3, 0., 0., 0., 0., 6, false));
    a.event("input");
    assert!(w.input(6, 0., 0., 0., 0., 15, true));
    w.wait("returned", |v| v["focus"] == w.id);
}

#[test]
fn named_profiles_follow_the_actual_input_origin_across_handoffs() {
    let a = Desk::new("Windows", 2);
    let b = Desk::new("macOS", 1);
    a.pair(&b);
    a.play();
    a.live(1);
    a.wait("three screens", |v| {
        v["layout"]["screens"].as_array().unwrap().len() == 3
    });
    let original = a.view()["layout"]["screens"].clone();
    let first = a.view()["profiles"]["active"].clone();
    a.cmd(json!({"op":"profile_create","name":"办公桌","origin":a.id}));
    let office = a.view()["profiles"]["active"].clone();
    assert_ne!(first, office);
    assert!(a
        .engine
        .command(json!({"op":"profile_create","name":" 办公桌 "}))
        .is_err());
    assert!(b
        .engine
        .command(json!({"op":"profile_create","name":"未授权"}))
        .is_err());
    let mut modified = original.clone();
    for p in modified.as_array_mut().unwrap() {
        if p["node"] == b.id {
            p["x"] = json!(-640);
            p["y"] = json!(0);
        }
    }
    a.cmd(json!({"op":"layout","screens":modified}));
    assert_eq!(a.view()["can_undo"], true);
    a.cmd(json!({"op":"layout","source":b.id}));
    assert_eq!(a.view()["layout"]["screens"], modified);
    assert_eq!(a.view()["profiles"]["items"].as_array().unwrap().len(), 1);
    assert_eq!(a.view()["can_undo"], false);
    assert!(a
        .engine
        .command(json!({"op":"profile_select","id":first}))
        .is_err());
    assert!(a
        .engine
        .command(json!({"op":"profile_create","origin":a.id,"name":"过期请求"}))
        .is_err());
    a.cmd(json!({"op":"profile_create","name":"床头"}));
    a.cmd(json!({"op":"layout","screens":original}));
    a.cmd(json!({"op":"layout","source":a.id}));
    assert_eq!(a.view()["layout"]["screens"], modified);
    assert_eq!(a.view()["profiles"]["active"], office);
    a.cmd(json!({"op":"profile_rename","id":office,"name":"书房"}));
    // Change the manager, keep the explicit source, then follow the new manager.
    a.cmd(json!({"op":"lead","id":b.id}));
    b.wait("catalog handed over", |v| {
        v["is_leader"] == true
            && v["profiles"]["name"] == "书房"
            && v["layout"]["screens"] == modified
    });
    b.cmd(json!({"op":"layout","source":""}));
    assert_eq!(b.view()["layout"]["screens"], original);
    assert_eq!(b.view()["profiles"]["name"], "床头");
    b.cmd(json!({"op":"lead","id":a.id}));
    a.wait("follow manager", |v| {
        v["is_leader"] == true
            && v["profiles"]["active"] == office
            && v["layout"]["screens"] == modified
    });
    a.cmd(json!({"op":"profile_select","id":first}));
    assert_eq!(a.view()["layout"]["screens"], original);
    a.cmd(json!({"op":"profile_delete","id":office}));
    assert!(a
        .engine
        .command(json!({"op":"profile_delete","id":first}))
        .is_err());
    assert_eq!(a.view()["profiles"]["items"].as_array().unwrap().len(), 1);
}

#[test]
fn migrate_old_positions_and_keep_profiles_after_restart_and_unplug() {
    let tmp = tempfile::tempdir().unwrap();
    let ident = Identity::new().unwrap();
    let me = ident.id().unwrap();
    let one = json!({"id":"left","name":"左","w":600,"h":400});
    let two = json!({"id":"right","name":"右","w":800,"h":400,"x":600});
    let cfg: Config = serde_json::from_value(
        json!({"dir":tmp.path(),"inbox":tmp.path().join("inbox"),"name":"旧版","os":"Windows",
        "identity":ident.encode(),"addr":"127.0.0.1:0","discover":false,"displays":[one,two]}),
    )
    .unwrap();
    let path = tmp.path().join("desk-v1.json");
    fs::write(&path,serde_json::to_vec(&json!({"layout":{"lead":me},"positions":{format!("{me}/left"):[100,-400],format!("{me}/right"):[100,0]}})).unwrap()).unwrap();
    let e = Engine::open(cfg.clone()).unwrap();
    let old = e.view()["layout"]["screens"].clone();
    assert_eq!(old[0]["y"], -400);
    let first = e.view()["profiles"]["active"].clone();
    e.command(json!({"op":"profile_create","name":"上下翻转"}))
        .unwrap();
    let other = e.view()["profiles"]["active"].clone();
    e.command(json!({"op":"place","node":me,"id":"left","x":100,"y":400}))
        .unwrap();
    e.command(json!({"op":"displays","displays":[two]}))
        .unwrap();
    drop(e);
    let e = Engine::open(cfg).unwrap();
    assert_eq!(e.view()["profiles"]["active"], other);
    assert_eq!(e.view()["layout"]["screens"][0]["y"], 400);
    e.command(json!({"op":"profile_select","id":first}))
        .unwrap();
    assert_eq!(e.view()["layout"]["screens"], old);
}

fn temporary_pin(host: &Desk, guest: &Desk, host_requests: bool) {
    host.cmd(json!({"op":"pairing","enabled":true,"temporary":host_requests}));
    guest.cmd(json!({"op":"pairing","enabled":true,"temporary":!host_requests}));
    let pin = guest.view()["pair_pin"].clone();
    host.cmd(json!({"op":"connect","addr":guest.addr,"id":guest.id}));
    for d in [host, guest] {
        d.wait("mutually temporary", |v| {
            v["pending"][0]["temporary"] == true
        })
    }
    host.cmd(json!({"op":"verify_pin","id":guest.id,"pin":pin}));
    for d in [host, guest] {
        d.wait("temporary connected", |v| {
            v["devices"]
                .as_array()
                .unwrap()
                .iter()
                .any(|p| p["temporary"] == true && p["online"] == true)
        });
        d.cmd(json!({"op":"pairing","enabled":false}));
        assert_eq!(d.view()["pair_temporary"], false);
    }
}
fn no_trace(d: &Desk, other: &Desk) {
    d.engine.state.lock().flush().unwrap();
    let data = fs::read_to_string(d._tmp.path().join("profile/desk-v1.json")).unwrap();
    assert!(
        !data.contains(&other.id),
        "temporary ID in persisted settings"
    );
    assert!(
        !data.contains(&other.addr),
        "temporary address in persisted settings"
    );
}
#[test]
fn temporary_guest_never_persists_even_on_a_third_peer_or_while_source() {
    let w = Desk::new("Windows", 1);
    let m = Desk::new("macOS", 1);
    let a = Desk::new("Android", 1);
    w.pair(&m);
    w.cmd(json!({"op":"profile_create","name":"常用"}));
    w.play();
    w.live(1);
    let old = w.view()["layout"]["screens"].clone();
    temporary_pin(&w, &a, false);
    w.live(2);
    m.wait("guest on map", |v| {
        v["layout"]["screens"].as_array().unwrap().len() == 3
    });
    no_trace(&w, &a);
    no_trace(&m, &a);
    no_trace(&a, &w);
    no_trace(&a, &m);
    assert!(w.engine.command(json!({"op":"lead","id":a.id})).is_err());
    assert!(w
        .engine
        .command(json!({"op":"end_guest","id":m.id}))
        .is_err());
    w.cmd(json!({"op":"layout","source":a.id}));
    a.wait("guest as source", |v| v["source"] == true);
    no_trace(&w, &a);
    no_trace(&m, &a);
    no_trace(&a, &w);
    a.cmd(json!({"op":"end_guest","id":w.id}));
    w.wait("restore host", |v| {
        v["devices"].as_array().unwrap().len() == 1
            && v["layout"]["screens"] == old
            && v["profiles"]["name"] == "常用"
    });
    m.wait("guest leaves third map", |v| v["layout"]["screens"] == old);
    a.wait("restore client", |v| {
        v["devices"] == json!([]) && v["is_leader"] == true
    });
    w.live(1);
    m.live(1);
    no_trace(&w, &a);
    no_trace(&m, &a);
    no_trace(&a, &w);
    no_trace(&a, &m);
}

#[test]
fn temporary_lease_expires_and_requires_new_consent() {
    let w = Desk::new("Windows", 1);
    let a = Desk::new("Android", 1);
    temporary_pin(&w, &a, true);
    w.play();
    w.live(1);
    a.live(1);
    assert!(w.view()["devices"][0]["remaining"].as_u64().unwrap() <= 7200);
    w.engine
        .state
        .lock()
        .expire_guests(Instant::now() + Duration::from_secs(7201));
    for d in [&w, &a] {
        d.wait("guest removed", |v| {
            v["devices"] == json!([]) && v["layout"]["screens"].as_array().unwrap().len() == 1
        });
    }
    no_trace(&w, &a);
    no_trace(&a, &w);
    a.cmd(json!({"op":"pairing","enabled":true}));
    w.cmd(json!({"op":"connect","addr":a.addr}));
    a.wait("approval again", |v| {
        v["pending"][0]["temporary"] == false && v["devices"] == json!([])
    });
    a.cmd(json!({"op":"temporary","enabled":true}));
    assert_eq!(a.view()["pending"], json!([]));
    w.wait("stale approval closed", |v| v["pending"] == json!([]));
}

fn radio_socket(d: &Desk, dial: bool) -> (std::net::TcpStream, Value) {
    use std::io::Write;
    let desc = d
        .engine
        .command(json!({"op":"bt_open","dial":dial}))
        .unwrap();
    let port = desc["port"].as_u64().unwrap() as u16;
    let mut bad = std::net::TcpStream::connect(("127.0.0.1", port)).unwrap();
    bad.write_all(&[b'0'; 32]).unwrap();
    drop(bad);
    let mut socket = std::net::TcpStream::connect(("127.0.0.1", port)).unwrap();
    socket.set_nodelay(true).unwrap();
    socket
        .write_all(desc["ticket"].as_str().unwrap().as_bytes())
        .unwrap();
    d.wait("RFCOMM stream", |v| v["bluetooth"] == true);
    assert!(!d
        .view()
        .to_string()
        .contains(desc["ticket"].as_str().unwrap()));
    (socket, desc)
}

fn radio_pipe(
    mut read: std::net::TcpStream,
    mut write: std::net::TcpStream,
) -> std::thread::JoinHandle<()> {
    std::thread::spawn(move || {
        use std::io::{Read, Write};
        let mut data = [0u8; 127]; // arbitrary RFCOMM boundaries, including split headers
        while let Ok(n) = read.read(&mut data) {
            if n == 0
                || write.write_all(&data[..1]).is_err()
                || write.write_all(&data[1..n]).is_err()
            {
                break;
            }
        }
        let _ = write.shutdown(std::net::Shutdown::Both);
        let _ = read.shutdown(std::net::Shutdown::Both);
    })
}

#[test]
fn bluetooth_fragmented_stream_pairs_and_carries_input_without_lan() {
    let w = Desk::new("Windows", 1);
    let m = Desk::new("macOS", 1);
    assert!(w
        .engine
        .command(json!({"op":"bt_open","dial":true}))
        .is_err());
    w.cmd(json!({"op":"pairing","enabled":true}));
    m.cmd(json!({"op":"pairing","enabled":true,"temporary":true}));
    let (server, _desc) = radio_socket(&m, false);
    let (client, desc) = radio_socket(&w, true);
    let t1 = radio_pipe(client.try_clone().unwrap(), server.try_clone().unwrap());
    let t2 = radio_pipe(server, client);
    w.wait("radio PIN", |v| {
        v["pending"][0]["bluetooth"] == true && v["pending"][0]["temporary"] == true
    });
    w.cmd(json!({"op":"verify_pin","id":m.id,"pin":m.view()["pair_pin"]}));
    w.wait("radio accepted", |v| v["devices"][0]["bluetooth"] == true);
    w.play();
    w.live(1);
    m.live(1);
    w.cmd(json!({"op":"pairing","enabled":false}));
    m.cmd(json!({"op":"pairing","enabled":false}));
    w.cmd(json!({"op":"bt_close","instance":"stale"}));
    assert!(w.view()["bluetooth"].as_bool().unwrap());
    no_trace(&w, &m);
    no_trace(&m, &w);
    assert!(w.input(0, 639., 70., 28., 0., 0, false));
    m.event("motion");
    assert!(w.input(6, 0., 0., 0., 0., 1, true));
    assert!(w.input(6, 0., 0., 0., 0., 1, false));
    assert_eq!(m.event("input")["code"], 227);
    w.cmd(json!({"op":"bt_close","instance":desc["instance"]}));
    for d in [&w, &m] {
        d.wait("radio loss revokes guest", |v| {
            v["devices"] == json!([]) && v["bluetooth"] == false
        });
    }
    t1.join().unwrap();
    t2.join().unwrap();
    assert!(!w.view()["remote"].as_bool().unwrap());
}

#[test]
fn invalid_radio_frame_is_rejected_and_can_retry() {
    use std::io::Write;
    let a = Desk::new("Android", 1);
    a.cmd(json!({"op":"pairing","enabled":true}));
    let (mut sock, desc) = radio_socket(&a, false);
    sock.write_all(&[255, 255]).unwrap();
    a.wait("oversize frame closed", |v| v["bluetooth"] == false);
    let (mut sock2, _) = radio_socket(&a, false);
    a.cmd(json!({"op":"bt_close","instance":desc["instance"]}));
    sock2.write_all(&[0, 0]).unwrap();
    a.wait("empty frame closed", |v| v["bluetooth"] == false);
}

fn resolve_peer(d: &Desk, labels: &[(&str, &str)], context: &str, expect_click: Option<usize>) {
    let ev = d.event("agent_scan");
    let items: Vec<_> = labels
        .iter()
        .map(|(key, label)| json!({"key":key,"label":label}))
        .collect();
    let result = d
        .engine
        .command(
            json!({"op":"agent_resolve","request":ev["request"],"context":context,"items":items}),
        )
        .unwrap();
    assert_eq!(result["index"], expect_click.map_or(-1, |n| n as i64));
    if expect_click.is_some() {
        d.cmd(json!({"op":"agent_done","request":ev["request"],"success":true}));
        assert!(d
            .engine
            .command(json!({"op":"agent_done","request":ev["request"],"success":true}))
            .is_err());
    }
}
fn start_agent(d: &Desk, target: &Desk, action: &str, q: &str) -> Value {
    thread::sleep(Duration::from_millis(90));
    d.engine
        .command(json!({"op":"agent_run","id":target.id,"panel":"0","action":action,"query":q}))
        .unwrap()["request"]
        .clone()
}
fn agent_reply(d: &Desk, req: &Value) -> Value {
    d.wait("agent result", |v| {
        v["agent_result"]["request"] == *req && v["agent_result"]["pending"] == false
    });
    d.view()["agent_result"]["result"].clone()
}
#[test]
fn agent_controls_are_default_for_permanent_peers_and_bound_to_the_current_window() {
    let w = Desk::new("Windows", 1);
    let a = Desk::new("Android", 1);
    w.pair(&a);
    w.play();
    w.live(1);
    a.live(1);
    assert_eq!(w.view()["devices"][0]["agent_allowed"], true);
    assert_eq!(a.view()["devices"][0]["agent_allowed"], true);
    assert_eq!(w.view()["agent_local"], true);
    assert_eq!(a.view()["agent_local"], false);
    let list = [
        ("doc-1", "下一页"),
        ("doc-2", "下一页"),
        ("doc-3", "支付"),
        ("doc-4", "返回"),
        ("doc-5", "验证码 123456"),
    ];
    let r = start_agent(&w, &a, "find", "");
    resolve_peer(&a, &list, "阅读器", None);
    let result = agent_reply(&w, &r);
    assert_eq!(result["items"].as_array().unwrap().len(), 3);
    assert!(!result.to_string().contains("doc-"));
    let key = result["items"][1][0].as_str().unwrap();
    let r = start_agent(&w, &a, "click", "下一页");
    resolve_peer(&a, &list, "阅读器", None);
    let choices = agent_reply(&w, &r);
    assert_eq!(choices["ok"], false);
    assert_eq!(choices["items"].as_array().unwrap().len(), 2);
    let r = start_agent(&w, &a, "click", key);
    resolve_peer(&a, &list, "阅读器", Some(1));
    assert_eq!(agent_reply(&w, &r)["ok"], true);
    let r = start_agent(&w, &a, "click", key);
    resolve_peer(&a, &list, "阅读器", None);
    assert_eq!(agent_reply(&w, &r)["ok"], false);
    let r = start_agent(&w, &a, "find", "返");
    resolve_peer(&a, &list, "阅读器", None);
    let result = agent_reply(&w, &r);
    let key = result["items"][0][0].as_str().unwrap();
    let r = start_agent(&w, &a, "click", key);
    resolve_peer(&a, &[("other-window", "返回")], "新窗口", None);
    assert_eq!(agent_reply(&w, &r)["ok"], false);
    let r = start_agent(&w, &a, "click", key);
    resolve_peer(&a, &list, "同一窗口的新标签页", None);
    assert_eq!(agent_reply(&w, &r)["ok"], false);
    let r = start_agent(&w, &a, "find", "");
    resolve_peer(
        &a,
        &[
            ("d1", "1"),
            ("d2", "2"),
            ("d3", "3"),
            ("d4", "4"),
            ("d5", "5"),
            ("d6", "6"),
            ("p", "验证支付"),
        ],
        "阅读器",
        None,
    );
    assert_eq!(agent_reply(&w, &r)["ok"], false);
    let r = start_agent(&w, &a, "click", "返回");
    resolve_peer(&a, &list, "输入支付密码", None);
    assert_eq!(agent_reply(&w, &r)["ok"], false);
    for label in ["Pay now", "登录", "确定", "删除文件", "123456", ""] {
        assert!(w
            .engine
            .command(json!({"op":"agent_run","action":"click","query":label,"id":a.id}))
            .is_err());
    }
    let _r = start_agent(&w, &a, "click", "返回");
    let event = a.event("agent_scan");
    a.cmd(json!({"op":"agent_grant","id":w.id,"enabled":false}));
    assert!(a.engine.command(json!({"op":"agent_resolve","request":event["request"],"items":[{"key":"d","label":"返回"}]})).is_err());
    w.cmd(json!({"op":"pause","paused":true}));
    assert!(w
        .engine
        .command(json!({"op":"agent_run","action":"find","id":a.id}))
        .is_err());
}

#[test]
#[cfg(not(target_os = "android"))]
fn mcp_setup_requires_a_local_desktop_with_an_enabled_unlocked_session() {
    let android = Desk::fresh("Android", 1);
    let host = Desk::fresh("Windows", 1);
    let refused = |desk: &Desk| {
        for op in [
            json!({"op":"mcp_config"}),
            json!({"op":"agent_setup","connect":false}),
        ] {
            assert!(desk.engine.command(op).is_err());
        }
        assert!(!desk._tmp.path().join("profile/Agent").exists());
        assert_eq!(desk.view()["codex"], "");
    };
    refused(&android);
    host.cmd(json!({"op":"screen_off","enabled":true}));
    refused(&host);
    host.cmd(json!({"op":"screen_off","enabled":false}));
    host.cmd(json!({"op":"suspend","enabled":true}));
    refused(&host);
    host.cmd(json!({"op":"suspend","enabled":false}));
    host.cmd(json!({"op":"agent_local","enabled":false}));
    refused(&host);
}

#[test]
fn new_agent_defaults_respect_disabling_before_pairing_revocation_and_reconnect() {
    let w = Desk::fresh("Windows", 1);
    let a = Desk::fresh("Android", 1);
    let m = Desk::fresh("macOS", 1);
    assert_eq!(w.view()["agent_local"], true);
    assert_eq!(m.view()["agent_local"], true);
    assert_eq!(a.view()["agent_local"], false);
    a.cmd(json!({"op":"prefs","values":{"agent_for_new":false}}));
    assert!(!a.view()["pair_hint"].as_str().unwrap().contains("Agent"));
    w.cmd(json!({"op":"agent_local","enabled":false}));
    w.pair(&a);
    w.play();
    w.live(1);
    a.live(1);
    assert_eq!(a.view()["devices"][0]["agent_allowed"], false);
    assert_eq!(w.view()["devices"][0]["agent_ready"], false);
    assert!(w.view()["devices"][0]["agent_note"]
        .as_str()
        .unwrap()
        .contains("允许操作本机"));
    assert!(w
        .engine
        .command(json!({"op":"agent_run","id":a.id,"action":"find"}))
        .is_err());
    assert_eq!(a.view()["devices"][0]["agent_ready"], true);
    assert_eq!(w.view()["devices"][0]["agent_allowed"], true);
    w.cmd(json!({"op":"agent_grant","id":a.id,"enabled":false}));
    a.cmd(json!({"op":"prefs","values":{"agent_for_new":true}}));
    w.cmd(json!({"op":"suspend","enabled":true}));
    w.cmd(json!({"op":"suspend","enabled":false}));
    w.live(1);
    a.live(1);
    assert_eq!(w.view()["devices"][0]["agent_allowed"], false);
    assert_eq!(a.view()["devices"][0]["agent_allowed"], false);
    w.pair(&m);
    w.live(2);
    let devices = w.view()["devices"].as_array().unwrap().clone();
    assert_eq!(
        devices.iter().find(|d| d["id"] == a.id).unwrap()["agent_allowed"],
        false
    );
    assert_eq!(
        devices.iter().find(|d| d["id"] == m.id).unwrap()["agent_allowed"],
        true
    );
    assert_eq!(w.view()["agent_local"], false);
    assert!(!w._tmp.path().join("profile/agent-session.json").exists());
}

#[test]
fn guest_cannot_get_agent_access_and_only_host_can_open_local_adapter() {
    let a = Desk::new("Android", 1);
    let m = Desk::new("macOS", 1);
    temporary_pin(&m, &a, true);
    m.play();
    m.live(1);
    a.live(1);
    for (s, t) in [(&a, &m), (&m, &a)] {
        assert!(s
            .engine
            .command(json!({"op":"agent_grant","id":t.id,"enabled":true}))
            .is_err());
        assert!(s
            .engine
            .command(json!({"op":"agent_run","action":"find","id":t.id}))
            .is_err());
    }
    assert!(a
        .engine
        .command(json!({"op":"agent_local","enabled":true}))
        .is_err());
    let path = m._tmp.path().join("profile/agent-session.json");
    assert!(path.exists());
    assert_eq!(m.view()["devices"][0]["agent_allowed"], false);
    assert_eq!(a.view()["devices"][0]["agent_allowed"], false);
    m.cmd(json!({"op":"agent_local","enabled":false}));
    assert!(!path.exists());
    m.cmd(json!({"op":"agent_local","enabled":true}));
    let info: Value = serde_json::from_slice(&fs::read(&path).unwrap()).unwrap();
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        assert_eq!(
            fs::metadata(&path).unwrap().permissions().mode() & 0o777,
            0o600
        );
    }
    let call = |ticket: &str, op: &str| {
        use std::io::{Read, Write};
        let mut s =
            std::net::TcpStream::connect(("127.0.0.1", info["port"].as_u64().unwrap() as u16))
                .unwrap();
        writeln!(s, "{}", json!({"ticket":ticket,"action":op})).unwrap();
        let mut data = String::new();
        s.read_to_string(&mut data).unwrap();
        data
    };
    assert_eq!(call("invalid", "screens"), "");
    assert_eq!(call("invalid", "input_health"), "");
    let ticket = info["ticket"].as_str().unwrap();
    let health: Value = serde_json::from_str(&call(ticket, "input_health")).unwrap();
    assert_eq!(health["ok"], true);
    assert_eq!(health["input"]["handoffs"], 0);
    assert!(health["last_link"].is_null());
    for (reason, counter) in [
        ("stale", "stale_input_returns"),
        ("physical", "local_click_returns"),
        ("permission", "permission_losses"),
    ] {
        m.cmd(json!({"op":"receiver_ready","enabled":true}));
        for _ in 0..2 {
            m.cmd(json!({"op":"receiver_ready","enabled":false,"reason":reason}));
        }
        let snapshot: Value = serde_json::from_str(&call(ticket, "input_health")).unwrap();
        assert_eq!(snapshot["receiver_ready"], false);
        assert_eq!(snapshot["input"][counter], 1);
    }
    m.cmd(json!({"op":"receiver_ready","enabled":true}));
    assert!(health.as_object().unwrap().values().all(|v| !v.is_string()));
    assert!(health["input"]
        .as_object()
        .unwrap()
        .values()
        .all(Value::is_u64));
    assert_eq!(
        serde_json::from_str::<Value>(&call(ticket, "screens")).unwrap()["screens"],
        json!([])
    );
    assert_eq!(
        serde_json::from_str::<Value>(&call(ticket, "prefs")).unwrap()["ok"],
        false
    );
    m.cmd(json!({"op":"agent_local","enabled":false}));
    assert!(!path.exists());
}

#[test]
fn different_managers_keep_their_own_desks_until_the_user_merges_them() {
    let a = Desk::new("Windows", 1);
    let b = Desk::new("macOS", 1);
    let c = Desk::new("Android", 1);
    let d = Desk::new("Windows", 2);
    a.pair(&b);
    c.pair(&d);
    a.play();
    c.play();
    a.live(1);
    c.live(1);
    let before = a.view()["layout"].clone();
    let other = c.view()["layout"].clone();
    a.pair(&c);
    thread::sleep(Duration::from_millis(380));
    for (p, expected) in [(&a, before), (&c, other)] {
        assert!(p.view()["devices"]
            .as_array()
            .unwrap()
            .iter()
            .all(|d| d["online"] == true));
        assert_eq!(p.view()["connection_stats"]["closed"], 0);
        assert_eq!(p.view()["layout"], expected);
    }
    // Each group can keep using its own keyboard and mouse.
    assert!(a.input(0, 639., 35., 8., 0., 0, false));
    b.event("motion");
}

#[test]
fn only_the_chosen_windows_source_can_enter_a_lit_mac_lock_screen() {
    let w = Desk::new("Windows", 1);
    let m = Desk::new("macOS", 1);
    w.pair(&m);
    w.play();
    w.live(1);
    m.live(1);
    let locked = json!({"op":"screen_off","enabled":true,"locked":true});
    m.cmd(locked.clone());
    w.wait("locked without grant", |v| {
        v["devices"][0]["info"]["locked"] == true
    });
    assert!(!w.input(0, 639., 90., 15., 0., 0, false));
    assert!(m
        .engine
        .command(json!({"op":"login_device","id":w.id}))
        .is_err());
    m.cmd(json!({"op":"screen_off","enabled":false}));
    m.cmd(json!({"op":"login_device","id":w.id}));
    m.cmd(json!({"op":"screen_off","enabled":true,"wake":true,"locked":true}));
    w.wait("wake only", |v| v["devices"][0]["can_wake"] == true);
    assert!(!w.input(0, 639., 90., 15., 0., 0, false));
    m.event("wake_display");
    w.cmd(json!({"op":"layout","keys":false}));
    m.wait("mouse only", |v| v["layout"]["keys"] == false);
    m.cmd(locked);
    w.wait("password UI needs shared keyboard", |v| {
        v["devices"][0]["info"]["locked"] == true
    });
    assert_eq!(m.view()["login_input"], false);
    assert!(!w.input(0, 639., 90., 15., 0., 0, false));
    w.cmd(json!({"op":"layout","keys":true}));
    w.wait("authorized login", |v| {
        v["devices"][0]["info"]["login_session"].is_string() && v["can_capture"] == true
    });
    assert_eq!(m.view()["can_receive"], false);
    assert_eq!(m.view()["login_input"], true);
    m.drain();
    assert!(w.input(0, 639., 90., 15., 0., 0, false));
    assert_eq!(m.event("motion")["login"], true);
    assert!(w.input(3, 0., 0., 0., 0., 4, true));
    let input = m.event("input");
    assert_eq!(input["login"], true);
    assert_eq!(input["adapt"], false);
    assert!(w.input(3, 0., 0., 0., 0., 4, false));
    m.event("input");
    assert!(w
        .engine
        .command(json!({"op":"agent_run","id":m.id,"action":"find"}))
        .is_err());
    assert!(w.engine.command(json!({"op":"read","to":m.id})).is_err());
    assert!(w.input(6, 0., 0., 0., 0., 2, true));
    assert!(w.input(6, 0., 0., 0., 0., 2, false));
    thread::sleep(Duration::from_millis(80));
    while let Some(e) = m.engine.wait(0) {
        assert_ne!(e["kind"], "input")
    }
    m.cmd(json!({"op":"screen_off","enabled":false}));
    w.wait("unlock resets capture", |v| {
        v["remote"] == false && v["devices"][0]["info"]["control"] == true
    });
    assert!(w.input(0, 639., 90., 15., 0., 0, false));
    assert_eq!(m.event("motion")["login"], false);
    for down in [true, false] {
        assert!(w.input(3, 0., 0., 0., 0., 4, down));
        assert_eq!(m.event("input")["manual_key"], m.view()["os"] == "macOS");
    }
    m.cmd(json!({"op":"forget","id":w.id}));
    assert_eq!(m.view()["login_device"], "");
}

#[test]
fn cursor_lock_corners_and_dwell_respect_native_seams_and_panic() {
    let w = Desk::new("Windows", 2);
    let m = Desk::new("macOS", 1);
    w.pair(&m);
    w.play();
    w.live(1);
    m.live(1);
    let scroll = |down| w.input(3, 0., 0., 0., 0., 71, down);
    let edge = |y| w.input(0, 1279., y, 8., 0., 0, false);
    assert_eq!(w.view()["prefs"]["edge_delay_ms"], 0);
    assert!(scroll(true) && scroll(true) && scroll(false));
    assert_eq!(w.view()["cursor_locked"], true);
    assert!(!edge(80.));
    assert_eq!(w.view()["remote"], false);
    assert!(w.input(0, 639., 4., 8., 0., 0, false));
    assert_eq!(w.event("motion")["screen"], "1");
    assert!(scroll(true) && scroll(false));
    assert_eq!(w.view()["cursor_locked"], false);
    assert!(w
        .engine
        .command(json!({"op":"prefs","values":{"edge_delay_ms":1200}}))
        .is_err());
    w.cmd(
        json!({"op":"prefs","values":{"corner_size":16,"edge_delay_ms":110,"scroll_lock":false}}),
    );
    assert!(!scroll(true) && !scroll(false));
    for y in [4., 478.] {
        assert!(!edge(y));
    }
    thread::sleep(Duration::from_millis(165));
    assert_eq!(w.view()["remote"], false);
    assert!(!edge(80.));
    assert!(!w.input(0, 1279., 80., -20., 0., 0, false));
    thread::sleep(Duration::from_millis(165));
    assert_eq!(w.view()["remote"], false);
    assert!(!edge(80.));
    assert_eq!(w.view()["remote"], false);
    w.wait("stationary dwell enters peer", |v| v["focus"] == m.id);
    m.event("motion");
    w.cmd(json!({"op":"cursor_lock","enabled":true}));
    assert!(w.input(5, 0., 0., -80., 0., 0, false));
    thread::sleep(Duration::from_millis(165));
    assert_eq!(w.view()["focus"], m.id);
    assert!(w.input(4, 0., 0., 0., 0., 0, false));
    assert_eq!(w.view()["cursor_locked"], false);
    assert_eq!(w.view()["remote"], false);
}

#[test]
fn dwell_cancelled_by_key_and_never_turns_a_wake_into_login() {
    let w = Desk::new("Windows", 1);
    let m = Desk::new("macOS", 1);
    w.pair(&m);
    w.play();
    w.live(1);
    m.live(1);
    w.cmd(json!({"op":"prefs","values":{"edge_delay_ms":130}}));
    let edge = || w.input(0, 639., 80., 8., 0., 0, false);
    assert!(!edge());
    assert!(!w.input(3, 0., 0., 0., 0., 4, true));
    thread::sleep(Duration::from_millis(195));
    assert_eq!(w.view()["remote"], false);
    m.cmd(json!({"op":"login_device","id":w.id}));
    m.cmd(json!({"op":"screen_off","enabled":true,"wake":true,"locked":true}));
    w.wait("wake", |v| v["devices"][0]["can_wake"] == true);
    assert!(!edge());
    m.cmd(json!({"op":"screen_off","enabled":true,"locked":true}));
    w.wait("login", |v| {
        v["devices"][0]["info"]["login_session"].is_string() && v["can_capture"] == true
    });
    thread::sleep(Duration::from_millis(180));
    assert_eq!(w.view()["remote"], false);
    assert!(!edge());
    w.wait("fresh login dwell", |v| v["focus"] == m.id);
}

#[test]
fn only_the_chosen_windows_source_can_enter_a_lit_android_lock_screen_with_mouse_only() {
    let w = Desk::new("Windows", 1);
    let m = Desk::new("Android", 1);
    w.pair(&m);
    w.play();
    w.live(1);
    m.live(1);
    assert_eq!(m.view()["login_device"], w.id);
    m.cmd(json!({"op":"login_device","id":""}));
    let locked = json!({"op":"screen_off","enabled":true,"locked":true});
    m.cmd(locked.clone());
    w.wait("locked without grant", |v| {
        v["devices"][0]["info"]["locked"] == true
    });
    assert!(!w.input(0, 639., 90., 15., 0., 0, false));
    assert!(m
        .engine
        .command(json!({"op":"login_device","id":w.id}))
        .is_err());
    m.cmd(json!({"op":"screen_off","enabled":false}));
    m.cmd(json!({"op":"login_device","id":w.id}));
    m.cmd(json!({"op":"screen_off","enabled":true,"wake":true,"locked":true}));
    w.wait("wake only", |v| v["devices"][0]["can_wake"] == true);
    assert!(!w.input(0, 639., 90., 15., 0., 0, false));
    m.event("wake_display");
    w.cmd(json!({"op":"layout","keys":false}));
    m.wait("mouse only", |v| v["layout"]["keys"] == false);
    m.cmd(locked);
    w.wait("password UI needs shared keyboard", |v| {
        v["devices"][0]["info"]["locked"] == true
    });
    assert_eq!(m.view()["login_input"], false);
    assert!(!w.input(0, 639., 90., 15., 0., 0, false));
    w.cmd(json!({"op":"layout","keys":true}));
    w.wait("authorized login", |v| {
        v["devices"][0]["info"]["login_session"].is_string() && v["can_capture"] == true
    });
    assert_eq!(m.view()["can_receive"], false);
    assert_eq!(m.view()["login_input"], true);
    m.drain();
    assert!(w.input(0, 639., 90., 15., 0., 0, false));
    assert_eq!(m.event("motion")["login"], true);
    assert!(w.input(3, 0., 0., 0., 0., 4, true));
    assert!(w.input(3, 0., 0., 0., 0., 4, false));
    assert!(w.input(1, 0., 0., 0., 0., 2, true));
    assert!(w.input(1, 0., 0., 0., 0., 2, false));
    for down in [true, false] {
        assert!(w.input(1, 0., 0., 0., 0., 1, down));
        let input = m.event("input");
        assert_eq!(input["action"], "button");
        assert_eq!(input["code"], 1);
        assert_eq!(input["down"], down);
        assert_eq!(input["login"], true);
        assert_eq!(input["login_generation"], m.view()["login_generation"]);
    }
    assert!(w
        .engine
        .command(json!({"op":"agent_run","id":m.id,"action":"find"}))
        .is_err());
    assert!(w.engine.command(json!({"op":"read","to":m.id})).is_err());
    assert!(w.input(6, 0., 0., 0., 0., 2, true));
    assert!(w.input(6, 0., 0., 0., 0., 2, false));
    thread::sleep(Duration::from_millis(80));
    while let Some(e) = m.engine.wait(0) {
        assert_ne!(e["kind"], "input")
    }
    m.cmd(json!({"op":"screen_off","enabled":false}));
    w.wait("unlock resets capture", |v| {
        v["remote"] == false && v["devices"][0]["info"]["control"] == true
    });
    assert!(w.input(0, 639., 90., 15., 0., 0, false));
    assert_eq!(m.event("motion")["login"], false);
    for down in [true, false] {
        assert!(w.input(3, 0., 0., 0., 0., 4, down));
        assert_eq!(m.event("input")["manual_key"], m.view()["os"] == "macOS");
    }
    m.cmd(json!({"op":"forget","id":w.id}));
    assert_eq!(m.view()["login_device"], "");
}

#[test]
fn android_default_mouse_excludes_guests_and_respects_off() {
    let a = Desk::new("Android", 1);
    let guest = Desk::new("Windows", 1);
    temporary_pin(&a, &guest, true);
    assert_eq!(a.view()["login_device"], "");
    a.cmd(json!({"op":"end_guest","id":guest.id}));
    let first = Desk::new("Windows", 1);
    a.pair(&first);
    assert_eq!(a.view()["login_device"], first.id);
    let second = Desk::new("Windows", 1);
    a.pair(&second);
    assert_eq!(a.view()["login_device"], first.id);
    a.cmd(json!({"op":"login_device","id":""}));
    a.cmd(json!({"op":"forget","id":first.id}));
    a.cmd(json!({"op":"forget","id":second.id}));
    let next = Desk::new("Windows", 1);
    a.pair(&next);
    assert_eq!(a.view()["login_device"], "");
}

#[test]
fn first_permanent_pair_is_ready_without_any_settings() {
    let w = Desk::fresh("Windows", 1);
    let a = Desk::fresh("Android", 1);
    assert_eq!(a.view()["prefs"]["control"], false);
    w.pair(&a);
    w.live(1);
    a.live(1);
    for side in [&w, &a] {
        let v = side.view();
        for key in ["control", "clipboard", "text", "image"] {
            assert_eq!(v["prefs"][key], true);
        }
        for key in ["manual_text", "drop", "files"] {
            assert_eq!(v["prefs"][key], false);
        }
    }
    assert_eq!(a.view()["login_device"], w.id);
    assert!(w.input(0, 639., 90., 15., 0., 0, false));
    a.event("motion");
}
#[test]
fn first_pair_respects_pause_preferences_and_guest_boundary() {
    let w = Desk::fresh("Windows", 1);
    let a = Desk::fresh("Android", 1);
    w.cmd(json!({"op":"pause","paused":true}));
    a.cmd(json!({"op":"prefs","values":{"control":false,"clipboard":false}}));
    w.pair(&a);
    assert_eq!(w.view()["active"], false);
    assert_eq!(a.view()["prefs"]["control"], false);
    assert_eq!(a.view()["prefs"]["clipboard"], false);
    let m = Desk::fresh("macOS", 1);
    let guest = Desk::fresh("Windows", 1);
    temporary_pin(&m, &guest, true);
    assert_eq!(m.view()["prefs"]["control"], false);
    assert_eq!(guest.view()["prefs"]["clipboard"], false);
}

#[test]
fn first_pair_preserves_only_the_fields_the_user_changed() {
    let w = Desk::fresh("Windows", 1);
    let a = Desk::fresh("Android", 1);
    w.cmd(json!({"op":"prefs","values":{"manual_text":true,"image":false}}));
    a.cmd(json!({"op":"prefs","values":{"control":false,"files":true}}));
    assert_eq!(w.view()["pair_hint"], "长期配对后共享键鼠、Agent 控制");
    assert_eq!(
        a.view()["pair_hint"],
        "长期配对后共享文字、图片、文件剪贴板"
    );
    w.pair(&a);
    w.live(1);
    a.live(1);
    let left = w.view()["prefs"].clone();
    let right = a.view()["prefs"].clone();
    assert_eq!(left["control"], true);
    assert_eq!(left["clipboard"], true);
    assert_eq!(left["manual_text"], true);
    assert_eq!(left["image"], false);
    assert_eq!(right["control"], false);
    assert_eq!(right["clipboard"], true);
    assert_eq!(right["files"], true);
    assert_eq!(right["manual_text"], false);
    assert!(!w.input(0, 639., 90., 15., 0., 0, false));
}

#[test]
fn click_then_move_never_drags_after_release() {
    for os in ["macOS", "Android"] {
        let w = Desk::new("Windows", 1);
        let peer = Desk::new(os, 1);
        w.pair(&peer);
        w.play();
        w.live(1);
        peer.live(1);
        assert!(w.input(0, 639., 90., 12., 0., 0, false));
        peer.event("motion");
        for _ in 0..12 {
            assert!(w.input(1, 0., 0., 0., 0., 1, true));
            assert!(w.input(1, 0., 0., 0., 0., 1, false));
            assert!(w.input(0, 0., 0., 5., 0., 0, false));
            for wanted in ["down", "up", "move"] {
                let end = Instant::now() + Duration::from_secs(2);
                loop {
                    assert!(Instant::now() < end, "{os} missing {wanted}");
                    let Some(e) = peer.engine.wait(100) else {
                        continue;
                    };
                    let got = match e["kind"].as_str() {
                        Some("motion") => "move",
                        Some("input") if e["action"] == "button" && e["code"] == 1 => {
                            if e["down"] == true {
                                "down"
                            } else {
                                "up"
                            }
                        }
                        _ => continue,
                    };
                    assert_eq!(got, wanted, "{os} unexpected pointer event");
                    break;
                }
            }
        }
        assert!(w.input(1, 0., 0., 0., 0., 1, true));
        assert_eq!(peer.event("input")["down"], true);
        thread::sleep(Duration::from_millis(700));
        assert!(w.input(0, 0., 0., 20., 12., 0, false));
        peer.event("motion");
        assert!(w.input(1, 0., 0., 0., 0., 1, false));
        assert_eq!(peer.event("input")["down"], false);
    }
}
#[test]
fn windows_clipped_bottom_edge_repeats_without_double_motion_or_rearming() {
    let w = Desk::new("Windows", 2);
    let m = Desk::new("macOS", 1);
    w.pair(&m);
    w.play();
    w.live(1);
    m.live(1);
    let mut map = w.view()["layout"]["screens"].clone();
    for panel in map.as_array_mut().unwrap() {
        let mac = panel["node"] == m.id;
        panel["x"] = json!(if mac {
            100
        } else if panel["id"] == "0" {
            0
        } else {
            640
        });
        panel["y"] = json!(if mac { 480 } else { 0 });
    }
    w.cmd(json!({"op":"layout","screens":map,"source":w.id,"mouse":true,"keys":true}));
    w.live(1);
    m.live(1);
    let pressure = || w.input(7, 320., 479., 0., 7., 0, false);
    let ready = || {
        w.wait("handoff settled", |_| {
            w.engine.state.lock().router.pending.is_none()
        })
    };
    // Simulate a pointer already pinned at the last pixel with zero OS delta.
    assert!(!w.input(0, 320., 479., 0., 0., 0, false));
    assert!(!w.input(7, 320., 479., -6., 0., 0, false));
    assert!(!w.input(7, 320., 479., 0., -1., 0, false));
    assert!(!w.input(7, 320., 478., 0., 100., 0, false));
    w.cmd(json!({"op":"cursor_lock","enabled":true}));
    assert!(!pressure());
    w.cmd(json!({"op":"cursor_lock","enabled":false}));
    for cycle in 0..100 {
        if cycle == 17 {
            w.cmd(json!({"op":"pause","paused":true}));
            assert!(!pressure());
            w.play();
            w.live(1);
            m.live(1);
        }
        if cycle == 38 {
            m.cmd(json!({"op":"receiver_ready","enabled":false}));
            w.wait("permissions revoked", |v| v["can_capture"] == false);
            assert!(!pressure());
            m.cmd(json!({"op":"receiver_ready","enabled":true}));
            w.wait("permissions recovered", |v| v["can_capture"] == true);
        }
        w.drain();
        m.drain();
        assert!(pressure(), "missed crossing {cycle}");
        m.event("motion");
        ready();
        let at = w.engine.state.lock().router.position;
        // Queued raw input must never move the destination or switch twice.
        assert!(!pressure());
        assert_eq!(at.y, w.engine.state.lock().router.position.y);
        assert!(w.input(0, 0., 0., 0., -20., 0, false));
        assert_eq!(w.view()["remote"], false);
        assert_eq!(w.event("capture")["enabled"], true);
        assert_eq!(w.event("capture")["enabled"], false);
    }
}

#[test]
fn windows_pointer_must_land_before_ack_and_blocked_entry_releases_only_its_route() {
    let a = Desk::new("macOS", 1);
    let b = Desk::new("Windows", 1);
    a.pair(&b);
    a.play();
    a.live(1);
    b.live(1);
    b.cmd(json!({"op":"receiver_ready","enabled":true,"native_ack":true}));
    let op =
        |name: &str, token: &Value| b.engine.command(json!({"op":name,"token":token})).unwrap();
    for gesture in [false, true] {
        if gesture {
            assert!(a.input(6, 0., 0., 0., 0., 16, true));
        } else {
            assert!(a.input(0, 639., 220., 12., 0., 0, false));
        }
        let request = b.event("native_enter");
        let ticket = &request["token"];
        assert_eq!(request["pointer"], true);
        assert!(request["x"].is_number() && request["y"].is_number());
        assert_eq!(op("native_probe", ticket)["ok"], true);
        let refused = op("native_reject", ticket);
        assert_eq!(refused["ok"], true);
        assert_eq!(refused["edge"], !gesture);
        assert_eq!(op("native_confirm", ticket)["ok"], false);
        assert_eq!(op("native_reject", ticket)["ok"], false);
        a.wait("Windows gave pointer back", |v| v["remote"] == false);
        // One push can produce dozens of HID reports before a window has
        // activated. A state refresh must not let these immediately re-enter.
        b.cmd(json!({"op":"receiver_ready","enabled":false}));
        b.cmd(json!({"op":"receiver_ready","enabled":true}));
        for _ in 0..80 {
            assert!(
                !a.input(0, 639., 220., 12., 0., 0, false),
                "retried rejected entry"
            );
            std::thread::sleep(std::time::Duration::from_millis(2));
        }
        assert_eq!(a.view()["active"], true);
        assert_eq!(b.view()["active"], true);
        assert_eq!(
            a.engine.command(json!({"op":"metrics"})).unwrap()["ack_us"]
                .as_array()
                .unwrap()
                .len(),
            0
        );
        assert_eq!(b.view()["prefs"]["control"], true);
        assert!(!a.view()["message"].as_str().unwrap().is_empty());
        while let Some(e) = b.engine.wait(0) {
            assert!(!matches!(
                e["kind"].as_str(),
                Some("motion" | "input" | "native_enter")
            ));
        }
        a.wait("Windows accepts a fresh crossing", |v| {
            v["can_capture"] == true
        });
    }
    assert!(a.input(0, 639., 220., 12., 0., 0, false));
    let active = b.event("native_enter")["token"].clone();
    assert_eq!(op("native_confirm", &active)["ok"], true);
    a.wait("new entry accepted", |v| v["remote"] == true);
    // A Windows activation gap after a successful landing is local feedback.
    // It must not revoke control or invalidate the existing native lease.
    for result in [
        "target_changed",
        "input_delayed",
        "input_refused",
        "position_mismatch",
        "position_restored",
    ] {
        b.cmd(json!({"op":"pointer_recovery","result":result}));
        assert_eq!(a.view()["remote"], true);
        assert_eq!(b.view()["can_receive"], true);
    }
    assert!(b
        .engine
        .command(json!({"op":"pointer_recovery","result":"unknown"}))
        .is_err());
    assert_eq!(op("native_reject", &active)["edge"], false);
    a.wait("stuck after entry", |v| v["remote"] == false);
    assert_eq!(b.view()["active"], true);
}

#[test]
fn a_temporary_mac_cannot_request_windows_foreground_recovery_or_admin_input() {
    let w = Desk::new("Windows", 1);
    let m = Desk::new("macOS", 1);
    temporary_pin(&w, &m, false);
    w.cmd(json!({"op":"layout","source":m.id}));
    w.play();
    m.wait("guest is source", |v| v["source"] == true);
    m.live(1);
    w.live(1);
    w.cmd(json!({"op":"receiver_ready","enabled":true,"native_ack":true}));
    assert!(m.input(6, 0., 0., 0., 0., 16, true));
    let event = w.event("native_enter");
    assert_eq!(event["paired_pointer"], false);
    let refused = w
        .engine
        .command(json!({"op":"native_reject","token":event["token"]}))
        .unwrap();
    assert_eq!(refused["edge"], false);
}

#[test]
fn blocked_windows_does_not_steal_android_or_replay_input_after_a_desktop_switch() {
    let m = Desk::new("macOS", 1);
    let w = Desk::new("Windows", 2);
    let a = Desk::new("Android", 1);
    m.pair(&w);
    m.pair(&a);
    w.pair(&a);
    m.play();
    for p in [&m, &w, &a] {
        p.live(2);
    }
    let mut map = m.view()["layout"]["screens"].clone();
    for row in map.as_array_mut().unwrap() {
        let (x, y) = if row["node"] == m.id {
            (0, 0)
        } else if row["node"] == a.id {
            (640, 0)
        } else if row["id"] == "0" {
            (0, -480)
        } else {
            (640, -480)
        };
        row["x"] = json!(x);
        row["y"] = json!(y);
    }
    m.cmd(json!({"op":"layout","source":m.id,"screens":map}));
    let epoch = m.view()["layout"]["epoch"].clone();
    for p in [&m, &w, &a] {
        p.wait("same desk", |v| v["layout"]["epoch"] == epoch);
        p.live(2);
        p.drain();
    }
    w.cmd(json!({"op":"receiver_ready","enabled":true,"native_ack":true}));
    assert!(m.input(0, 200., 0., 0., -12., 0, false));
    let e = w.event("native_enter");
    assert_eq!(e["paired_pointer"], true);
    let old = &e["token"];
    assert!(m.input(3, 0., 0., 0., 0., 4, true));
    w.event("input");
    let rejected = w
        .engine
        .command(json!({"op":"native_reject","token":old}))
        .unwrap();
    assert_eq!(
        rejected["edge"], false,
        "a held key disarms automatic window changes"
    );
    m.wait("Mac released", |v| v["remote"] == false);
    m.input(3, 0., 0., 0., 0., 4, false);
    w.cmd(json!({"op":"receiver_ready","enabled":false,"reason":"desktop"}));
    w.drain();
    assert!(!m.input(0, 200., 0., 0., -16., 0, false));
    assert!(m.input(0, 639., 195., 20., 0., 0, false));
    a.event("motion");
    m.wait("Android can still be reached", |v| {
        v["focus"] == a.id && v["remote"] == true
    });
    thread::sleep(Duration::from_millis(1650));
    assert!(
        !m.engine.state.lock().can_input(&w.id),
        "retry timer must not override an unavailable desktop"
    );
    assert!(m.input(3, 0., 0., 0., 0., 5, true));
    assert_eq!(a.event("input")["code"], 5);
    m.input(3, 0., 0., 0., 0., 5, false);
    w.cmd(json!({"op":"receiver_ready","enabled":true}));
    m.wait("desktop back", |_| m.engine.state.lock().can_input(&w.id));
    assert_eq!(
        m.view()["focus"],
        a.id,
        "returning desktop must not steal focus"
    );
    assert!(m.input(0, 639., 195., -200., 0., 0, false));
    m.wait("back on Mac", |v| v["remote"] == false);
    while let Some(e) = w.engine.wait(0) {
        assert!(!matches!(
            e["kind"].as_str(),
            Some("motion" | "native_enter" | "input")
        ));
    }
    assert_eq!(
        w.engine
            .command(json!({"op":"native_confirm","token":old}))
            .unwrap()["ok"],
        false
    );
    assert!(m.input(0, 200., 0., 0., -16., 0, false));
    let new = w.event("native_enter");
    assert_ne!(new["token"], *old);
    assert_eq!(
        w.engine
            .command(json!({"op":"native_confirm","token":new["token"]}))
            .unwrap()["ok"],
        true
    );
    m.wait("fresh Windows crossing", |v| {
        v["focus"] == w.id && v["remote"] == true
    });
}

#[test]
fn mac_native_dispatcher_must_confirm_before_the_source_commits() {
    let a = Desk::new("Windows", 1);
    let b = Desk::new("macOS", 1);
    a.pair(&b);
    a.play();
    a.live(1);
    b.live(1);
    b.cmd(json!({"op":"receiver_ready","enabled":true,"native_ack":true}));
    let confirm = |ticket: &Value| {
        b.engine
            .command(json!({"op":"native_confirm","token":ticket}))
            .unwrap()["ok"]
            == true
    };
    let acknowledgements = || {
        a.engine.command(json!({"op":"metrics"})).unwrap()["ack_us"]
            .as_array()
            .unwrap()
            .len()
    };
    assert!(a.input(0, 639., 90., 8., 0., 0, false));
    let stale = b.event("native_enter")["token"].clone();
    assert!(a.input(1, 0., 0., 0., 0., 1, true));
    assert!(a.input(3, 0., 0., 0., 0., 225, true));
    assert_eq!(acknowledgements(), 0);
    // Do not service the Mac UI, but keep the network and heartbeat alive.
    a.wait("native stall returns Windows control", |v| {
        v["remote"] == false
    });
    assert!(!confirm(&stale));
    assert_eq!(acknowledgements(), 0);
    while let Some(e) = b.engine.wait(0) {
        assert!(!matches!(
            e["kind"].as_str(),
            Some("input" | "motion" | "native_enter")
        ));
    }
    assert!(a.input(0, 639., 90., 8., 0., 0, false));
    let current = b.event("native_enter")["token"].clone();
    assert_ne!(stale, current);
    assert!(!confirm(&stale));
    assert!(confirm(&current));
    assert!(!confirm(&current));
    a.wait("native acknowledgement", |_| acknowledgements() == 1);
    assert_eq!(a.view()["remote"], true);
    b.cmd(json!({"op":"receiver_ready","enabled":false}));
    a.wait("local takeover", |v| {
        v["remote"] == false && v["can_capture"] == false
    });
    assert!(!confirm(&current));
    assert_eq!(b.view()["active"], true);
    assert_eq!(b.view()["prefs"]["control"], true);
    b.cmd(json!({"op":"receiver_ready","enabled":true}));
    a.wait("can reenter", |v| v["can_capture"] == true);
    assert!(a.input(0, 639., 90., 8., 0., 0, false));
    let revoked = b.event("native_enter")["token"].clone();
    b.cmd(json!({"op":"receiver_ready","enabled":false}));
    b.cmd(json!({"op":"receiver_ready","enabled":true}));
    assert!(!confirm(&revoked));
    a.wait("revoked gate releases Windows", |v| v["remote"] == false);
    assert_eq!(acknowledgements(), 1);
}

#[test]
fn busy_local_click_cannot_permanently_block_both_desktop_edges() {
    let w = Desk::new("Windows", 1);
    let m = Desk::new("macOS", 1);
    w.pair(&m);
    w.play();
    w.live(1);
    m.live(1);
    for code in 1..=5 {
        // A hook can legitimately miss a second callback if the state is
        // still busy. The first *processed* motion must reconcile the local
        // button and route it in the same call, with no extra push.
        let first_motion = |held: bool| {
            let start = Instant::now();
            loop {
                let crossed = w.input(0, 639., 133., 7., 0., 0, false);
                let current = w.engine.state.lock().router.buttons.contains(&code);
                if crossed || current == held {
                    assert_eq!(current, held, "button state for {code}");
                    assert_eq!(crossed, !held, "first processed motion for {code}");
                    break;
                }
                assert!(
                    start.elapsed() < Duration::from_secs(1),
                    "stuck button {code}"
                );
                thread::yield_now();
            }
        };
        let mut lock = w.engine.state.lock();
        assert!(!lock.button(code, true));
        assert!(lock.router.buttons.contains(&code));
        assert!(!w.input(1, 0., 0., 0., 0., code, false));
        assert!(!w.input(0, 639., 133., 7., 0., 0, false));
        assert!(lock.router.buttons.contains(&code));
        drop(lock);
        first_motion(false);
        m.event("motion");
        w.cmd(json!({"op":"release"}));
        // When the DOWN was missed instead, do not split a physical drag.
        let lock = w.engine.state.lock();
        assert!(!lock.router.buttons.contains(&code));
        assert!(!w.input(1, 0., 0., 0., 0., code, true));
        assert!(!w.input(0, 639., 133., 7., 0., 0, false));
        drop(lock);
        first_motion(true);
        assert!(!w.input(1, 0., 0., 0., 0., code, false));
        w.cmd(json!({"op":"release"}));
    }
}

#[test]
fn recovered_local_button_never_emits_a_click_or_ends_a_remote_drag() {
    let w = Desk::new("Windows", 1);
    let m = Desk::new("macOS", 1);
    w.pair(&m);
    w.play();
    w.live(1);
    m.live(1);
    assert!(!w.input(1, 0., 0., 0., 0., 1, true));
    assert!(!w.input(1, 0., 0., 0., 0., 2, true));
    assert!(!w.input(0, 639., 133., 10., 0., 0, false));
    assert!(w.input(8, 0., 0., 0., 0., 1, false));
    assert!(!w.input(0, 639., 133., 10., 0., 0, false));
    assert!(w.input(8, 0., 0., 0., 0., 2, false));
    assert!(!w.input(8, 0., 0., 0., 0., 2, false));
    assert!(!w.input(1, 0., 0., 0., 0., 3, true));
    let lock = w.engine.state.lock();
    assert!(!w.input(8, 0., 0., 0., 0., 3, false));
    drop(lock);
    assert!(w.input(0, 639., 133., 10., 0., 0, false));
    m.event("motion");
    assert!(w.input(1, 0., 0., 0., 0., 1, true));
    assert_eq!(m.event("input")["down"], true);
    assert!(!w.input(8, 0., 0., 0., 0., 1, false));
    assert!(w.input(0, 0., 0., -35., 0., 0, false));
    assert_eq!(w.view()["remote"], true);
    assert!(w.input(1, 0., 0., 0., 0., 1, false));
    assert_eq!(m.event("input")["down"], false);
}

#[test]
fn file_inbox_confirmation_is_per_request_and_independent_of_desktop_sharing() {
    let w = Desk::new("Windows", 1);
    let m = Desk::new("macOS", 1);
    w.pair(&m);
    w.play();
    for d in [&w, &m] {
        d.live(1);
        d.cmd(json!({"op":"prefs","values":{"clipboard":false,"files":false,"drop":false}}));
    }
    for (sender, receiver) in [(&w, &m), (&m, &w)] {
        sender.wait("new sender and receiver", |s| {
            s["devices"][0]["file_inbox_note"] == "" && s["devices"][0]["info"]["drop"] == false
        });
        let before = receiver.view()["prefs"].clone();
        let one = sender._tmp.path().join("文档 测试.txt");
        let empty = sender._tmp.path().join("empty.bin");
        fs::write(&one, b"manual file").unwrap();
        fs::write(&empty, b"").unwrap();
        let files = json!([one, empty]);
        let send = |kind: &str, manual: bool| {
            sender.engine.command(
                json!({"op":"share","type":kind,"manual":manual,"to":receiver.id,"paths":files}),
            )
        };
        assert!(send("files", true).is_err());
        assert!(send("drop", true).is_err());
        assert!(send("inbox", false).is_err());
        assert_eq!(sender.view()["devices"][0]["file_send"], "inbox");
        let id = send("inbox", true).unwrap()["transfer"].clone();
        assert_eq!(receiver.event("file_request")["id"], id);
        let job = &receiver.view()["transfers"][0];
        assert_eq!(job["started"], false);
        assert_eq!(job["items"][1]["name"], "empty.bin");
        assert_eq!(job["count"], 2);
        assert!(!job
            .to_string()
            .contains(sender._tmp.path().to_str().unwrap()));
        let inbox = receiver._tmp.path().join("inbox");
        assert!(!inbox.exists());
        for invalid in [
            json!({"op":"paste"}),
            json!({"op":"paste","id":id}),
            json!({"op":"accept_file"}),
            json!({"op":"accept_file","id":"guess"}),
            json!({"op":"accept_file","id":id,"folder":sender._tmp.path()}),
        ] {
            assert!(receiver.engine.command(invalid).is_err());
        }
        assert!(!inbox.exists());
        receiver.cmd(json!({"op":"cancel","id":id}));
        sender.wait("declined", |v| {
            v["transfers"].as_array().unwrap().is_empty()
        });
        assert!(receiver
            .engine
            .command(json!({"op":"accept_file","id":id}))
            .is_err());
        assert!(!inbox.exists());
        let next = send("inbox", true).unwrap()["transfer"].clone();
        assert_ne!(next, id);
        assert_eq!(receiver.event("file_request")["id"], next);
        fs::create_dir_all(&inbox).unwrap();
        let old = inbox.join("文档 测试.txt");
        fs::write(&old, b"do not replace").unwrap();
        let accept = json!({"op":"accept_file","id":next});
        receiver.cmd(accept.clone());
        assert!(receiver.engine.command(accept).is_err());
        let saved = receiver.event("received");
        assert_eq!(saved["type"], "inbox");
        assert_eq!(
            fs::read(saved["paths"][0].as_str().unwrap()).unwrap(),
            b"manual file"
        );
        assert_eq!(fs::read(saved["paths"][1].as_str().unwrap()).unwrap(), b"");
        assert_eq!(fs::read(&old).unwrap(), b"do not replace");
        assert_eq!(fs::read(&one).unwrap(), b"manual file");
        assert_eq!(receiver.view()["prefs"], before);
        sender.wait("done", |v| v["transfers"].as_array().unwrap().is_empty());
    }
}

#[test]
fn file_inbox_never_binds_to_another_request_or_the_clipboard() {
    let w = Desk::new("Windows", 1);
    let m = Desk::new("macOS", 1);
    w.pair(&m);
    w.play();
    w.live(1);
    m.live(1);
    let send = |name: &str, kind: &str| {
        let file = w._tmp.path().join(name);
        fs::write(&file, name).unwrap();
        let req = json!({"op":"share","type":kind,"manual":true,"to":m.id,"paths":[file]});
        w.engine.command(req).unwrap()["transfer"].clone()
    };
    let first = send("first.txt", "inbox");
    let second = send("second.txt", "inbox");
    assert_eq!(m.event("file_request")["id"], first);
    assert_eq!(m.event("file_request")["id"], second);
    let clipboard = send("pasted.txt", "files");
    assert_eq!(m.event("clip_files")["id"], clipboard);
    assert!(m
        .engine
        .command(json!({"op":"accept_file","id":clipboard}))
        .is_err());
    m.cmd(json!({"op":"paste"}));
    assert_eq!(m.event("received")["id"], clipboard);
    // Closing either automatic feature must not consume an explicit offer.
    m.cmd(json!({"op":"prefs","values":{"drop":false,"clipboard":false}}));
    assert_eq!(m.view()["transfers"].as_array().unwrap().len(), 2);
    m.cmd(json!({"op":"accept_file","id":second}));
    assert_eq!(m.event("received")["id"], second);
    let inbox = m._tmp.path().join("inbox");
    assert_eq!(fs::read(inbox.join("second.txt")).unwrap(), b"second.txt");
    assert!(!inbox.join("first.txt").exists());
    // Sender changed the file while waiting. Never deliver newer content
    // under the filename and size the receiver approved.
    fs::write(w._tmp.path().join("first.txt"), b"changed since selection").unwrap();
    m.cmd(json!({"op":"accept_file","id":first}));
    for d in [&m, &w] {
        d.wait("changed offer cancelled", |s| s["transfers"] == json!([]));
    }
    assert!(!inbox.join("first.txt").exists());
    assert_eq!(fs::read_dir(inbox).unwrap().count(), 2);
}

#[test]
fn desktop_menu_only_sends_to_the_clicked_live_connection() {
    let w = Desk::new("Windows", 1);
    let first = Desk::new("macOS", 1);
    let second = Desk::new("macOS", 1);
    w.pair(&first);
    w.pair(&second);
    w.play();
    w.live(2);
    let targets = || w.view()["file_targets"].as_array().unwrap().clone();
    let initial = targets();
    assert_eq!(initial.len(), 2);
    assert_ne!(initial[0]["label"], initial[1]["label"]);
    assert!(initial
        .iter()
        .all(|t| t.get("peer").is_none() && t["folders"] == true));
    let chosen = initial
        .iter()
        .find(|t| t["label"].as_str().unwrap().contains(&second.id[..5]))
        .unwrap();
    let ticket = chosen["ticket"].clone();
    assert_eq!(initial, targets());
    let paper = w._tmp.path().join("综述 A.pdf");
    let folder = w._tmp.path().join("附录");
    fs::write(&paper, b"paper").unwrap();
    fs::create_dir(&folder).unwrap();
    fs::write(folder.join("数据.csv"), b"sample").unwrap();
    // A different peer ID and an automatic-save mode must never override the click.
    let request =
        json!({"op":"send_to","ticket":ticket,"paths":[paper,folder],"to":first.id,"type":"drop"});
    assert!(w
        .engine
        .command(json!({"op":"send_to","paths":[paper],"to":first.id}))
        .is_err());
    assert!(w
        .engine
        .command(json!({"op":"send_to","ticket":"not-a-device","paths":[paper]}))
        .is_err());
    w.cmd(request.clone());
    let offer = second.event("file_request");
    assert!(first.view()["transfers"].as_array().unwrap().is_empty());
    let inbox = second._tmp.path().join("inbox");
    assert!(!inbox.exists());
    second.cmd(json!({"op":"accept_file","id":offer["id"]}));
    second.event("received");
    assert_eq!(fs::read(inbox.join("综述 A.pdf")).unwrap(), b"paper");
    assert_eq!(fs::read(inbox.join("附录/数据.csv")).unwrap(), b"sample");
    second.cmd(json!({"op":"suspend","enabled":true}));
    w.wait("offline target leaves shell menu", |s| {
        s["file_targets"].as_array().unwrap().len() == 1
    });
    assert!(!targets().iter().any(|t| t["ticket"] == ticket));
    assert!(w.engine.command(request.clone()).is_err());
    second.cmd(json!({"op":"suspend","enabled":false}));
    w.live(2);
    w.wait("both file peers reconnected", |s| {
        s["file_targets"].as_array().unwrap().len() == 2
    });
    assert!(!targets().iter().any(|t| t["ticket"] == ticket));
    assert!(w.engine.command(request).is_err());
    assert!(first.view()["transfers"].as_array().unwrap().is_empty());
    assert!(second.view()["transfers"].as_array().unwrap().is_empty());
    w.cmd(json!({"op":"pause","paused":true}));
    assert!(targets().is_empty());
}

#[test]
fn file_inbox_refuses_old_peer_guest_and_stale_requests() {
    let a = Desk::new("Windows", 1);
    let old = Desk::with_file_inbox("macOS", 1, false);
    let file = a._tmp.path().join("pick.txt");
    fs::write(&file, b"sample").unwrap();
    let req =
        |d: &Desk| json!({"op":"share","type":"inbox","manual":true,"to":d.id,"paths":[file]});
    a.pair(&old);
    a.play();
    a.live(1);
    assert!(a.view()["devices"][0]["file_inbox_note"]
        .as_str()
        .unwrap()
        .contains("更新"));
    assert_eq!(a.view()["devices"][0]["file_send"], "");
    assert!(a.engine.command(req(&old)).is_err());
    old.cmd(json!({"op":"prefs","values":{"drop":true}}));
    a.wait("opted in to direct transfer only", |v| {
        v["devices"][0]["file_send"] == "drop"
    });
    assert!(a.engine.command(req(&old)).is_err());
    assert!(a.view()["file_targets"].as_array().unwrap().is_empty());
    assert!(!old._tmp.path().join("inbox").exists());
    let m = Desk::new("macOS", 1);
    let w = Desk::new("Windows", 1);
    w.pair(&m);
    w.play();
    w.live(1);
    m.live(1);
    w.cmd(req(&m));
    let id = m.event("file_request")["id"].clone();
    w.cmd(json!({"op":"pause","paused":true}));
    m.wait("pending offer removed", |v| {
        v["active"] == false && v["transfers"].as_array().unwrap().is_empty()
    });
    w.play();
    m.live(1);
    assert!(m
        .engine
        .command(json!({"op":"accept_file","id":id}))
        .is_err());
    assert!(!m._tmp.path().join("inbox").exists());
    let host = Desk::new("Windows", 1);
    let guest = Desk::new("macOS", 1);
    temporary_pin(&host, &guest, true);
    for d in [&host, &guest] {
        d.cmd(json!({"op":"prefs","values":{"auto_accept_files":true}}));
    }
    host.play();
    host.live(1);
    assert!(host.view()["file_targets"].as_array().unwrap().is_empty());
    assert!(guest.view()["file_targets"].as_array().unwrap().is_empty());
    assert!(host.engine.command(req(&guest)).is_err());
    assert!(guest.engine.command(req(&host)).is_err());
}

#[test]
fn held_buttons_and_file_drags_never_cross_to_another_host() {
    let w = Desk::new("Windows", 1);
    let m = Desk::new("macOS", 1);
    w.pair(&m);
    w.play();
    w.live(1);
    m.live(1);
    for code in 1..=5 {
        assert!(!w.input(1, 0., 0., 0., 0., code, true));
        assert!(!w.input(0, 639., 120., 22., 0., 0, false));
        assert!(!w.input(7, 639., 120., 22., 0., 0, false));
        assert_eq!(w.view()["input_busy"], true);
        assert_eq!(w.view()["remote"], false);
        assert!(!w.input(1, 0., 0., 0., 0., code, false));
    }
    assert!(w.input(0, 639., 120., 10., 0., 0, false));
    m.event("motion");
    w.wait("entered", |_| {
        w.engine.state.lock().router.pending.is_none()
    });
    for code in 1..=5 {
        assert!(w.input(1, 0., 0., 0., 0., code, true));
        assert!(w.input(1, 0., 0., 0., 0., code, true));
        assert_eq!(m.event("input")["down"], true);
        assert!(w.input(0, 0., 120., -70., 0., 0, false));
        assert_eq!(w.view()["remote"], true);
        assert!(w.input(1, 0., 0., 0., 0., code, false));
        assert_eq!(m.event("input")["down"], false);
    }
    assert!(w.input(0, 0., 120., -70., 0., 0, false));
    assert_eq!(w.view()["remote"], false);
    let file = w._tmp.path().join("drag.txt");
    fs::write(&file, b"drag test").unwrap();
    assert!(!w.input(1, 0., 0., 0., 0., 1, true));
    assert!(w
        .engine
        .command(json!({"op":"drag","paths":[file]}))
        .is_err());
    assert!(!w.input(0, 639., 120., 10., 0., 0, false));
    assert!(!w.input(7, 639., 120., 10., 0., 0, false));
    assert!(!w.input(1, 0., 0., 0., 0., 1, false));
    assert_eq!(w.view()["remote"], false);
    assert!(m.view()["transfers"].as_array().unwrap().is_empty());
    assert!(file.exists());
    assert!(!m._tmp.path().join("inbox").exists());
    assert!(w.input(0, 639., 120., 10., 0., 0, false));
    m.event("motion");
}

#[test]
fn active_native_stalls_release_every_platform_without_resetting_the_network() {
    for os in ["macOS", "Android", "Windows"] {
        let a = Desk::new(if os == "Windows" { "macOS" } else { "Windows" }, 1);
        let b = Desk::new(os, 1);
        a.pair(&b);
        a.play();
        a.live(1);
        b.live(1);
        b.cmd(json!({"op":"receiver_ready","enabled":true,"native_ack":true}));
        assert!(a.input(0, 639., 128., 30., 0., 0, false));
        let token = b.event("native_enter")["token"].clone();
        assert_eq!(
            b.engine
                .command(json!({"op":"native_confirm","token":token}))
                .unwrap()["ok"],
            true
        );
        b.event("motion");
        assert!(a.input(1, 0., 0., 0., 0., 1, true));
        b.event("input");
        let probe = b.event("native_poll");
        assert_eq!(probe["token"], token);
        assert_eq!(
            b.engine
                .command(json!({"op":"native_alive","token":token}))
                .unwrap()["ok"],
            true
        );
        assert_eq!(
            b.engine
                .command(json!({"op":"native_alive","token":token}))
                .unwrap()["ok"],
            false
        );
        assert_eq!(a.view()["remote"], true);
        let started = Instant::now();
        b.event("native_poll");
        // Service neither UI nor the second poll. Transport stays healthy.
        a.wait("hung receiver returns focus", |v| v["remote"] == false);
        assert!(started.elapsed() < Duration::from_millis(2400));
        assert_eq!(a.view()["active"], true);
        b.event("release");
        assert_eq!(
            b.engine
                .command(json!({"op":"native_alive","token":token}))
                .unwrap()["ok"],
            false
        );
        a.wait("healthy route is offered again", |v| {
            v["can_capture"] == true
        });
        assert!(a.input(0, 639., 128., 30., 0., 0, false));
        let next = b.event("native_enter")["token"].clone();
        assert_ne!(next, token);
        assert_eq!(
            b.engine
                .command(json!({"op":"native_confirm","token":next}))
                .unwrap()["ok"],
            true
        );
    }
}

#[test]
fn folder_inbox_roundtrip_does_not_archive_or_flatten() {
    let win = Desk::new("Windows", 1);
    let mac = Desk::new("macOS", 1);
    win.pair(&mac);
    win.play();
    for d in [&win, &mac] {
        d.live(1);
        d.cmd(json!({"op":"prefs","values":{"drop":false,"clipboard":false,"files":false}}));
    }
    for (a, b) in [(&win, &mac), (&mac, &win)] {
        a.wait("folder peer", |v| v["devices"][0]["file_folders"] == true);
        let root = a._tmp.path().join("课程.2026");
        let empty = a._tmp.path().join("空文件夹");
        let loose = a._tmp.path().join("清单.md");
        fs::create_dir_all(root.join("复习/空目录")).unwrap();
        fs::create_dir_all(root.join("资料")).unwrap();
        fs::create_dir(&empty).unwrap();
        fs::write(root.join("复习/同名.txt"), b"one").unwrap();
        fs::write(root.join("资料/同名.txt"), b"two").unwrap();
        fs::write(root.join("空文件"), b"").unwrap();
        fs::write(root.join(".hidden"), b"hidden").unwrap();
        for n in 0..135 {
            fs::write(root.join(format!("资料/{n}.bin")), [n as u8]).unwrap();
        }
        fs::write(&loose, b"notes").unwrap();
        let before = (a.view()["prefs"].clone(), b.view()["prefs"].clone());
        let req =
            json!({"op":"share","to":b.id,"type":"inbox","manual":true,"paths":[root,empty,loose]});
        let mut overlapping = req.clone();
        overlapping["paths"] = json!([
            root.join("复习/同名.txt"),
            root,
            empty,
            root.join("复习"),
            loose,
            root,
            loose
        ]);
        a.cmd(overlapping);
        let id = b.event("file_request")["id"].clone();
        let job = b.view()["transfers"][0].clone();
        assert_eq!(job["count"], 3);
        assert_eq!(job["folders"], 2);
        assert_eq!(job["items"][0]["folder"], json!({"files":139,"folders":3}));
        assert_eq!(job["items"][1]["folder"], json!({"files":0,"folders":0}));
        assert!(!job.to_string().contains("同名.txt"));
        assert!(!job.to_string().contains(a._tmp.path().to_str().unwrap()));
        let inbox = b._tmp.path().join("inbox");
        assert!(!inbox.exists());
        b.cmd(json!({"op":"cancel","id":id}));
        a.wait("decline", |v| v["transfers"] == json!([]));
        assert!(!inbox.exists());
        fs::create_dir_all(inbox.join("课程.2026")).unwrap();
        fs::write(inbox.join("课程.2026/原件"), b"untouched").unwrap();
        a.cmd(req.clone());
        let id = b.event("file_request")["id"].clone();
        b.cmd(json!({"op":"accept_file","id":id}));
        let evt = b.event("received");
        assert_eq!(evt["folders"], 2);
        let copy = inbox.join("课程.2026 (1)");
        assert_eq!(
            fs::read(inbox.join("课程.2026/原件")).unwrap(),
            b"untouched"
        );
        assert!(copy.join("复习/空目录").is_dir() && inbox.join("空文件夹").is_dir());
        for (path, expected) in [
            ("复习/同名.txt", "one"),
            ("资料/同名.txt", "two"),
            ("空文件", ""),
            (".hidden", "hidden"),
        ] {
            assert_eq!(fs::read(copy.join(path)).unwrap(), expected.as_bytes());
            assert_eq!(fs::read(root.join(path)).unwrap(), expected.as_bytes());
        }
        assert_eq!(fs::read(inbox.join("清单.md")).unwrap(), b"notes");
        assert_eq!(fs::read(copy.join("资料/134.bin")).unwrap(), [134]);
        assert_eq!(fs::read_dir(inbox).unwrap().count(), 4);
        assert_eq!(
            (a.view()["prefs"].clone(), b.view()["prefs"].clone()),
            before
        );
    }
}

#[test]
fn folder_inbox_cancel_change_and_links_leave_no_artifacts() {
    let w = Desk::new("Windows", 1);
    let m = Desk::new("macOS", 1);
    w.pair(&m);
    w.play();
    w.live(1);
    m.live(1);
    let root = w._tmp.path().join("document");
    fs::create_dir_all(root.join("sub")).unwrap();
    let file = root.join("sub/revision.bin");
    let inbox = m._tmp.path().join("inbox");
    let req = json!({"op":"share","manual":true,"type":"inbox","to":m.id,"paths":[root]});
    for kind in ["drop", "files", "image"] {
        let mut no = req.clone();
        no["type"] = kind.into();
        assert!(w.engine.command(no).is_err());
    }
    #[cfg(unix)]
    {
        let link = root.join("link");
        std::os::unix::fs::symlink(w._tmp.path(), &link).unwrap();
        w.cmd(req.clone());
        w.wait("refuse links", |v| {
            v["transfers"] == json!([]) && v["message"].as_str().unwrap().contains("链接")
        });
        assert_eq!(m.view()["transfers"], json!([]));
        fs::remove_file(link).unwrap();
    }
    for mode in ["changed", "cancel", "pause"] {
        fs::File::create(&file)
            .unwrap()
            .set_len(96 * 1024 * 1024)
            .unwrap();
        w.cmd(req.clone());
        let id = m.event("file_request")["id"].clone();
        if mode == "changed" {
            fs::write(&file, b"changed!").unwrap();
        }
        m.cmd(json!({"op":"accept_file","id":id}));
        if mode != "changed" {
            m.wait("in progress", |v| {
                v["transfers"][0]["bytes"].as_u64().unwrap_or(0) > 0
            });
            if mode == "pause" {
                w.cmd(json!({"op":"pause","paused":true}));
            } else {
                m.cmd(json!({"op":"cancel","id":id}));
            }
        }
        for d in [&m, &w] {
            d.wait("job cancelled", |v| v["transfers"] == json!([]));
        }
        m.wait("no extra files", |_| {
            fs::read_dir(&inbox).unwrap().next().is_none()
        });
        assert!(file.is_file());
    }
}

#[test]
fn auto_accept_files_is_local_opt_in_for_new_requests_only() {
    let w = Desk::new("Windows", 1);
    let m = Desk::new("macOS", 1);
    w.pair(&m);
    w.play();
    for d in [&w, &m] {
        d.live(1);
        assert_eq!(d.view()["prefs"]["auto_accept_files"], false);
        d.cmd(json!({"op":"prefs","values":{"clipboard":false,"files":false,"drop":false}}));
    }
    let inbox = m._tmp.path().join("inbox");
    let send = |name: &str| {
        let file = w._tmp.path().join(name);
        fs::write(&file, name.as_bytes()).unwrap();
        w.engine
            .command(json!({"op":"share","type":"inbox","manual":true,"to":m.id,"paths":[file]}))
            .unwrap()["transfer"]
            .clone()
    };
    // A sender cannot opt the receiving machine in. Legacy preferences
    // deserialize safely, even if direct transfers used to be enabled.
    let old: screenweave::model::Prefs = serde_json::from_value(json!({"drop":true})).unwrap();
    assert!(!old.auto_accept_files && old.drop);
    w.cmd(json!({"op":"prefs","values":{"auto_accept_files":true}}));
    let first = send("等我确认.txt");
    assert_eq!(m.event("file_request")["id"], first);
    assert!(!inbox.exists());
    m.cmd(json!({"op":"prefs","values":{"auto_accept_files":true}}));
    assert!(w.view()["devices"][0]["info"]
        .get("auto_accept_files")
        .is_none());
    let next = send("直接接收.txt");
    assert_eq!(m.event("received")["id"], next);
    assert_eq!(
        fs::read_to_string(inbox.join("直接接收.txt")).unwrap(),
        "直接接收.txt"
    );
    assert!(!inbox.join("等我确认.txt").exists());
    let pending = m.view()["transfers"].clone();
    assert_eq!(pending.as_array().unwrap().len(), 1);
    assert_eq!(pending[0]["id"], first);
    assert_eq!(pending[0]["auto_accepting"], false);
    assert_eq!(pending[0]["started"], false);
    m.cmd(json!({"op":"accept_file","id":first}));
    assert_eq!(m.event("received")["id"], first);
    m.cmd(json!({"op":"prefs","values":{"auto_accept_files":false}}));
    let last = send("不自动接收.txt");
    assert_eq!(m.event("file_request")["id"], last);
    assert!(!inbox.join("不自动接收.txt").exists());
    m.cmd(json!({"op":"cancel","id":last}));
    for flag in ["drop", "clipboard", "files"] {
        assert_eq!(m.view()["prefs"][flag], false);
    }
}

#[test]
fn auto_accept_files_falls_back_if_inbox_unavailable_and_excludes_clipboard() {
    let w = Desk::new("Windows", 1);
    let m = Desk::new("macOS", 1);
    w.pair(&m);
    w.play();
    w.live(1);
    m.live(1);
    let input = w._tmp.path().join("新文件.txt");
    let inbox = m._tmp.path().join("inbox");
    fs::write(&input, b"paper").unwrap();
    fs::write(&inbox, b"occupied").unwrap();
    m.cmd(json!({"op":"prefs","values":{"auto_accept_files":true}}));
    let req =
        |kind: &str| json!({"op":"share","to":m.id,"type":kind,"manual":true,"paths":[input]});
    w.cmd(req("inbox"));
    let event = m.event("file_request");
    assert_eq!(fs::read(&inbox).unwrap(), b"occupied");
    assert_eq!(m.view()["transfers"][0]["auto_accepting"], false);
    fs::remove_file(&inbox).unwrap();
    m.cmd(json!({"op":"accept_file","id":event["id"]}));
    assert_eq!(m.event("received")["id"], event["id"]);
    w.cmd(req("files"));
    let clip = m.event("clip_files");
    assert_eq!(m.view()["transfers"][0]["auto_accepting"], false);
    assert_eq!(m.view()["transfers"][0]["started"], false);
    assert_eq!(fs::read_dir(&inbox).unwrap().count(), 1);
    m.cmd(json!({"op":"cancel","id":clip["id"]}));
    m.cmd(json!({"op":"screen_off","enabled":true}));
    w.wait("receiver unavailable", |s| {
        s["devices"][0]["info"]["screen_off"] == true
    });
    assert!(w.engine.command(req("inbox")).is_err());
    assert_eq!(fs::read_dir(&inbox).unwrap().count(), 1);
}

#[test]
fn television_pairs_from_desktop_without_granting_lock_screen_control() {
    let pc = Desk::fresh("Windows", 1);
    let tv = Desk::configured("Android", 1, true, true);
    assert_eq!(tv.view()["auto_login_mouse"], false);
    tv.cmd(json!({"op":"pairing","enabled":true}));
    let pin = tv.view()["pair_pin"].clone();
    pc.cmd(json!({"op":"connect","addr":tv.addr,"id":tv.id}));
    pc.wait("TV quick pair", |v| v["pending"][0]["quick"] == true);
    pc.cmd(json!({"op":"verify_pin","id":tv.id,"pin":pin}));
    tv.wait("TV receives unlocked only", |v| v["can_receive"] == true);
    assert_eq!(tv.view()["login_device"], "");
    assert_eq!(tv.view()["pair_pin"], "");
    assert_eq!(tv.view()["layout"]["lead"], pc.id);
    let tablet = Desk::fresh("Android", 1);
    assert_eq!(tablet.view()["auto_login_mouse"], true);
}

#[test]
fn mac_at_top_windows_above_does_not_reenter_on_a_reversal_or_queued_motion() {
    let m = Desk::new("macOS", 1);
    let w = Desk::new("Windows", 2);
    m.pair(&w);
    m.play();
    m.live(1);
    w.live(1);
    let mut map = m.view()["layout"]["screens"].clone();
    for row in map.as_array_mut().unwrap() {
        let mac = row["node"] == m.id;
        row["x"] = json!(if mac {
            100
        } else if row["id"] == "0" {
            0
        } else {
            640
        });
        row["y"] = json!(if mac { 480 } else { 0 });
    }
    m.cmd(json!({"op":"layout","screens":map,"source":m.id}));
    m.live(1);
    w.live(1);
    m.drain();
    w.drain();
    let ready = || {
        m.wait("entered windows", |_| {
            m.engine.state.lock().router.pending.is_none()
        })
    };
    // The mouse hits the last pixel, followed by a tiny reversal. Even if
    // samples alternate at the seam, only one focus change should occur.
    assert!(m.input(0, 237., 0., 0., -1., 0, false));
    ready();
    for _ in 0..4 {
        assert!(m.input(5, 0., 0., 0., 3., 0, false));
        assert_eq!(m.view()["focus"], w.id, "seam jitter took the pointer back");
        assert!(m.input(5, 0., 0., 0., -3., 0, false));
    }
    // A deliberate push back must be immediate, without a time lockout.
    assert!(m.input(5, 0., 0., 0., 20., 0, false));
    assert_eq!(m.view()["focus"], m.id);
    assert!(!m.input(5, 0., 0., 0., -60., 0, false));
    assert_eq!(m.view()["focus"], m.id);
    // A fresh push crosses and slow, sustained movement can also return.
    assert!(m.input(0, 237., 0., 0., -1., 0, false));
    ready();
    for _ in 0..13 {
        if m.view()["focus"] == m.id {
            break;
        }
        assert!(m.input(5, 0., 0., 0., 1., 0, false));
    }
    assert_eq!(m.view()["focus"], m.id);
}

#[test]
fn ordinary_mouse_rebound_after_a_fast_landing_does_not_ping_pong_or_skip_a_corner() {
    let m = Desk::new("macOS", 1);
    let w = Desk::new("Windows", 2);
    let a = Desk::new("Android", 1);
    m.pair(&w);
    m.pair(&a);
    w.pair(&a);
    m.play();
    for d in [&m, &w, &a] {
        d.live(2);
    }
    let mut map = m.view()["layout"]["screens"].clone();
    for row in map.as_array_mut().unwrap() {
        let (x, y) = if row["node"] == m.id {
            (0, 0)
        } else if row["node"] == a.id {
            (640, 0)
        } else if row["id"] == "0" {
            (0, -480)
        } else {
            (640, -480)
        };
        row["x"] = json!(x);
        row["y"] = json!(y);
    }
    m.cmd(json!({"op":"layout","screens":map,"source":m.id}));
    for d in [&m, &w, &a] {
        d.wait("layout", |v| v["layout"]["screens"] == map);
        d.live(2);
        d.drain();
    }
    let ready = || {
        m.wait("settled crossing", |_| {
            m.engine.state.lock().router.pending.is_none()
        })
    };
    assert!(m.input(0, 246., 0., 0., -8., 0, false));
    ready();
    // A 7-10 px rebound used to defeat the shallow-landing check. A small
    // pause between HID reports should not make an accidental return valid.
    thread::sleep(Duration::from_millis(195));
    for _ in 0..8 {
        assert!(m.input(5, 0., 0., 0., 9., 0, false));
        assert_eq!(
            m.view()["focus"],
            w.id,
            "single reverse sample bounced to Mac"
        );
        assert!(m.input(5, 0., 0., 0., -9., 0, false));
    }
    assert!(m.input(5, 0., 0., 0., 28., 0, false));
    assert_eq!(m.view()["focus"], m.id);
    // At the three-way junction a small diagonal must not skip the tablet.
    assert!(m.input(0, 639., 3., 4., 0., 0, false));
    ready();
    assert_eq!(m.view()["focus"], a.id);
    assert!(m.input(5, 0., 0., 0., -6., 0, false));
    assert_eq!(m.view()["focus"], a.id, "slid through the corner");
    assert!(m.input(5, 0., 0., 0., -20., 0, false));
    ready();
    assert_eq!(m.view()["focus"], w.id, "a real upward push must work");
    assert!(m.input(5, 0., 0., 0., 60., 0, false));
    ready();
    assert_eq!(m.view()["focus"], a.id);
    // Deliberate horizontal return remains immediate.
    assert!(m.input(5, 0., 0., -75., 0., 0, false));
    assert_eq!(m.view()["focus"], m.id);
}

#[test]
fn switch_latency_local_retreat_does_not_wait_for_native_ack() {
    let m = Desk::new("macOS", 1);
    let w = Desk::new("Windows", 1);
    m.pair(&w);
    m.play();
    m.live(1);
    w.live(1);
    w.cmd(json!({"op":"receiver_ready","enabled":true,"native_ack":true}));
    assert!(m.input(0, 639., 200., 7., 0., 0, false));
    let first = w.event("native_enter");
    assert!(m.engine.state.lock().router.pending.is_some());
    // Jitter is still filtered. A real retreat must work even while the
    // Windows dispatcher hasn't verified the first pointer landing yet.
    assert!(m.input(5, 0., 0., -8., 0., 0, false));
    assert_eq!(m.view()["focus"], w.id);
    assert!(m.input(5, 0., 0., -24., 0., 0, false));
    assert_eq!(
        m.view()["remote"],
        false,
        "retreat swallowed during confirmation"
    );
    assert_eq!(m.event("capture")["enabled"], true);
    assert_eq!(m.event("capture")["enabled"], false);
    assert_eq!(m.event("motion")["warp"], true);
    w.event("release");
    assert_eq!(
        w.engine
            .command(json!({"op":"native_confirm","token":first["token"]}))
            .unwrap()["ok"],
        false
    );
    assert!(!m.input(1, 0., 0., 0., 0., 1, true));
    assert!(!m.input(1, 0., 0., 0., 0., 1, false));
    assert!(m.input(0, 639., 180., 28., 0., 0, false));
    let second = w.event("native_enter");
    assert_ne!(first["token"], second["token"]);
    w.cmd(json!({"op":"native_confirm","token":second["token"]}));
    m.wait("fresh crossing acknowledged", |_| {
        m.engine.state.lock().router.pending.is_none()
    });
    assert_eq!(m.view()["focus"], w.id);
}

#[test]
fn switch_latency_last_position_does_not_wait_for_housekeeping() {
    let m = Desk::new("macOS", 1);
    let a = Desk::new("Android", 1);
    m.pair(&a);
    m.play();
    m.live(1);
    a.live(1);
    // Set up the route under the lock. The 4 ms hook deadline can expire
    // on a busy runner before this test has even started its measurements.
    // The five timed deltas below still use the real input and tail timer.
    assert!(m.engine.state.lock().motion(639., 200., 15., 0.));
    let mut x = a.event("motion")["x"].as_f64().unwrap();
    m.wait("entered tablet", |_| {
        m.engine.state.lock().router.pending.is_none()
    });
    let mut delays = Vec::new();
    for _ in 0..5 {
        // Model a lost last datagram by advancing the receiver's movement
        // watermark past just that packet. A reliable correction is required.
        let next = m.engine.state.lock().router.seq + 1;
        a.engine.state.lock().router.rx_move = next;
        let start = Instant::now();
        assert!(m.input(5, 0., 0., 7., 0., 0, false));
        let event = a.event("motion");
        delays.push(start.elapsed().as_millis());
        x += 7.;
        assert_eq!(event["x"], x);
    }
    delays.sort_unstable();
    eprintln!("lost final movement correction (ms): {delays:?}");
    // Large scheduling allowance for loaded runners, independent of tick phase.
    assert!(
        delays[2] < 90,
        "last movement still waits for a housekeeping tick"
    );
}

#[test]
fn switch_latency_third_screen_cancels_unconfirmed_middle_screen() {
    let m = Desk::new("macOS", 1);
    let w = Desk::new("Windows", 1);
    let a = Desk::new("Android", 1);
    m.pair(&w);
    m.pair(&a);
    w.pair(&a);
    m.play();
    for d in [&m, &w, &a] {
        d.live(2);
    }
    let mut map = m.view()["layout"]["screens"].clone();
    for screen in map.as_array_mut().unwrap() {
        screen["x"] = json!(if screen["node"] == m.id {
            0
        } else if screen["node"] == w.id {
            640
        } else {
            1280
        });
        screen["y"] = json!(0);
    }
    m.cmd(json!({"op":"layout","screens":map,"source":m.id}));
    for d in [&m, &w, &a] {
        d.wait("three-screen row", |v| v["layout"]["screens"] == map);
        d.live(2);
        d.drain();
    }
    w.cmd(json!({"op":"receiver_ready","enabled":true,"native_ack":true}));
    a.cmd(json!({"op":"receiver_ready","enabled":true,"native_ack":true}));
    // One event still cannot skip a screen. A second deliberate move may
    // pass through it even when the middle desktop is busy.
    assert!(m.input(0, 639., 100., 1200., 0., 0, false));
    let request = w.event("native_enter");
    assert_eq!(m.view()["focus"], w.id);
    assert!(m.input(5, 0., 0., 21., 0., 0, false));
    assert_eq!(
        m.view()["focus"],
        a.id,
        "middle screen swallowed the next crossing"
    );
    let current = a.event("native_enter");
    w.event("release");
    assert_eq!(
        w.engine
            .command(json!({"op":"native_confirm","token":request["token"]}))
            .unwrap()["ok"],
        false
    );
    assert!(m.engine.state.lock().router.pending.is_some());
    a.cmd(json!({"op":"native_confirm","token":current["token"]}));
    m.wait("tablet confirmed", |_| {
        m.engine.state.lock().router.pending.is_none()
    });
    assert!(m.input(1, 0., 0., 0., 0., 1, true));
    assert!(m.input(1, 0., 0., 0., 0., 1, false));
    for down in [true, false] {
        assert_eq!(a.event("input")["down"], down);
    }
    while let Some(event) = w.engine.wait(0) {
        assert!(!matches!(
            event["kind"].as_str(),
            Some("input" | "motion" | "native_enter")
        ));
    }
}

#[test]
fn switch_latency_reconciles_once_and_never_replays_to_another_screen() {
    let m = Desk::new("macOS", 1);
    let w = Desk::new("Windows", 1);
    m.pair(&w);
    m.play();
    m.live(1);
    w.live(1);
    w.cmd(json!({"op":"receiver_ready","enabled":true,"native_ack":true}));
    assert!(m.input(0, 639., 200., 14., 0., 0, false));
    let first = w.event("native_enter");
    w.event("motion");
    let seq = {
        // Deliver a matching confirmation between two reports, before the
        // idle timer. Only the final absolute position may be repaired.
        let mut s = m.engine.state.lock();
        let epoch = s.saved.layout.epoch.clone();
        let focus = s.router.focus;
        let seq = s.router.seq;
        w.engine.state.lock().router.rx_move = seq + 3;
        for _ in 0..3 {
            assert!(s.motion(0., 0., 8., 0.));
        }
        s.focus_ack(&w.id, &epoch, focus.wrapping_sub(1));
        assert_eq!(s.router.seq, seq + 3);
        s.focus_ack(&w.id, &epoch, focus);
        assert_eq!(s.router.seq, seq + 4);
        s.focus_ack(&w.id, &epoch, focus);
        assert_eq!(s.router.seq, seq + 4);
        s.router.seq
    };
    assert_eq!(w.event("motion")["x"], first["x"].as_f64().unwrap() + 24.);
    w.cmd(json!({"op":"native_confirm","token":first["token"]}));
    assert!(m.input(5, 0., 0., 9., 0., 0, false));
    assert!(m.input(5, 0., 0., -100., 0., 0, false));
    w.event("release");
    assert_eq!(m.view()["remote"], false);
    thread::sleep(Duration::from_millis(70));
    assert_eq!(m.engine.state.lock().router.seq, seq + 2);
    while let Some(event) = w.engine.wait(0) {
        assert!(!matches!(event["kind"].as_str(), Some("motion" | "input")));
    }
}

#[test]
fn desktop_discovery_only_expedites_the_paired_desktop_and_never_grants_focus() {
    use screenweave::model::{Candidate, Device};
    let mac = Desk::new("macOS", 1);
    let mut s = mac.engine.state.lock();
    let idle = Instant::now() + Duration::from_secs(30);
    s.next_dial = idle;
    let address = "192.168.8.72:48371".parse().unwrap();
    let record = |id: &str| Candidate {
        id: id.into(),
        name: "from mDNS".into(),
        os: "Windows".into(),
        addr: address,
    };
    for (id, os) in [
        ("win", "Windows"),
        ("unrelated", "Windows"),
        ("phone", "Android"),
        ("revoked", "Windows"),
        ("gone", "Windows"),
        ("asleep", "Windows"),
        ("concurrent", "Windows"),
        ("invalid", "Windows"),
    ] {
        s.saved.trusted.insert(
            id.into(),
            Device {
                os: os.into(),
                name: "from pairing".into(),
                addr: "192.168.8.71:48371".parse().unwrap(),
            },
        );
    }
    // Unauthenticated announcements do not override the saved platform,
    // enroll new machines or outlive revocation, withdrawal or suspension.
    for id in ["unknown", "phone", "revoked", "gone"] {
        s.discovered(record(id));
    }
    s.saved.trusted.remove("revoked");
    s.nearby.remove("gone");
    s.discovered(Candidate {
        addr: "203.0.113.10:48371".parse().unwrap(),
        ..record("invalid")
    });
    assert!(s.ticks().is_empty());
    s.discovered(record("asleep"));
    s.suspended = true;
    assert!(s.ticks().is_empty());
    s.suspended = false;
    assert!(s.ticks().is_empty());
    s.dialing.insert(address);
    s.discovered(record("concurrent"));
    assert!(s.ticks().is_empty());
    s.dialing.remove(&address);

    s.discovered(record("win"));
    s.discovered(record("win"));
    assert_eq!(s.ticks(), vec![(address, "win".to_owned())]);
    for _ in 0..100 {
        s.discovered(record("win"));
        assert!(s.ticks().is_empty());
    }
    assert_eq!(s.next_dial, idle, "no retries of unrelated offline devices");
    assert!(!s.can_input("win"));
    assert!(!s.live("win"));
    assert!(!s.saved.trusted.contains_key("unknown"));
    assert_eq!(s.saved.trusted["win"].name, "from pairing");
    assert_eq!(s.saved.trusted["win"].addr.ip().to_string(), "192.168.8.71");
}

#[test]
fn windows_session_legacy_app_hint_is_ignored_without_breaking_the_pair() {
    use screenweave::model::Info;
    let win = Desk::new("Windows", 1);
    win.cmd(json!({"op":"windows_session","locked":true}));
    let info = win.engine.state.lock().info();
    let mut legacy = serde_json::to_value(&info).unwrap();
    assert!(legacy.get("desktop_kvm").is_none());
    for name in ["input-leap", "deskflow", "unknown"] {
        legacy["desktop_kvm"] = json!(name);
        let read: Info = serde_json::from_value(legacy.clone()).unwrap();
        assert_eq!(read, info);
        assert!(read.locked && read.screen_off && !read.control);
    }
    assert!(win
        .engine
        .command(json!({"op":"desktop_kvm","provider":"deskflow"}))
        .is_err());
    assert!(!win.view()["login_input"].as_bool().unwrap());
}

#[test]
fn windows_session_boot_announcement_replaces_one_stale_address_without_giving_focus() {
    use screenweave::model::{Candidate, Device};
    let mac = Desk::new("macOS", 1);
    let mut s = mac.engine.state.lock();
    let idle = Instant::now() + Duration::from_secs(30);
    s.next_dial = idle;
    let old = "192.168.8.71:48371".parse().unwrap();
    let new = "192.168.8.72:48371".parse().unwrap();
    let record = |addr| Candidate {
        id: "win".into(),
        name: "observed".into(),
        os: "Windows".into(),
        addr,
    };
    s.saved.trusted.insert(
        "win".into(),
        Device {
            os: "Windows".into(),
            name: "trusted".into(),
            addr: old,
        },
    );
    s.discovered(record(old));
    assert_eq!(s.ticks(), vec![(old, "win".to_owned())]);
    s.discovered(record(old));
    assert!(
        s.ticks().is_empty(),
        "the same stale announcement is coalesced"
    );
    s.discovered(record("203.0.113.10:48371".parse().unwrap()));
    assert!(s.ticks().is_empty(), "never expedite a non-LAN address");
    s.discovered(record(new));
    assert_eq!(
        s.ticks(),
        vec![(new, "win".to_owned())],
        "fresh desktop address should not wait for the idle timer"
    );
    for n in 0..100 {
        s.discovered(record(if n % 2 == 0 { old } else { new }));
        assert!(
            s.ticks().is_empty(),
            "a repeating announcement cannot start a retry loop"
        );
    }
    assert_eq!(s.next_dial, idle);
    assert_eq!(s.saved.trusted["win"].addr, old);
    assert_eq!(s.saved.trusted["win"].name, "trusted");
    assert!(!s.can_input("win") && !s.live("win"));
}

#[test]
fn windows_return_after_login_requires_a_fresh_edge_on_the_confirmed_layout() {
    use screenweave::model::Candidate;
    let m = Desk::new("macOS", 1);
    let mut w = Desk::new("Windows", 2);
    m.pair(&w);
    m.play();
    m.live(1);
    w.live(1);
    let mut map = m.view()["layout"]["screens"].clone();
    for panel in map.as_array_mut().unwrap() {
        let windows = panel["node"] == w.id;
        panel["x"] = json!(if windows && panel["id"] == "1" {
            640
        } else {
            0
        });
        panel["y"] = json!(if windows { -480 } else { 0 });
    }
    m.cmd(json!({"op":"layout","screens":map,"source":m.id,"mouse":true,"keys":true}));
    w.wait("positioned above Mac", |v| v["layout"]["screens"] == map);
    m.live(1);
    w.live(1);
    {
        // Simulate a stale reverse path. Only the Mac can establish this
        // new QUIC session. Both retain their real paired identities.
        let mut s = w.engine.state.lock();
        s.saved.trusted.get_mut(&m.id).unwrap().addr.set_port(0);
        s.persist();
        s.flush().unwrap();
    }
    w.engine.close();
    m.wait("Windows desktop exited", |v| {
        v["devices"][0]["online"] == false
    });
    {
        let mut s = m.engine.state.lock();
        s.next_dial = Instant::now() + Duration::from_secs(30);
        // The restart lasted longer than the short disconnect reservation.
        s.recovering.remove(&w.id);
        s.rebuild(false);
    }
    assert!(!m.input(0, 310., 0., 0., -8., 0, false));
    assert!(!m.input(3, 0., 0., 0., 0., 4, true));
    assert!(!m.input(3, 0., 0., 0., 0., 4, false));
    assert_eq!(m.view()["remote"], false);
    w.config.receiver_ready = Some(false);
    let w = w.restart();
    let start = Instant::now();
    m.engine.state.lock().discovered(Candidate {
        id: w.id.clone(),
        name: "new record".into(),
        os: "Windows".into(),
        addr: w.addr.parse().unwrap(),
    });
    m.live(1);
    w.live(1);
    println!(
        "desktop discovery to authenticated layout: {} ms",
        start.elapsed().as_millis()
    );
    assert_eq!(m.view()["layout"]["screens"], map);
    assert!(!m.engine.state.lock().can_input(&w.id));
    assert!(m.view()["devices"][0]["desktop_edge"].is_null());
    assert_eq!(m.view()["can_capture"], false);
    assert!(!m.input(0, 310., 0., 0., -8., 0, false));
    assert_eq!(m.view()["remote"], false);
    w.cmd(json!({"op":"receiver_ready","enabled":true,"native_ack":true}));
    m.wait("Windows input available", |_| {
        m.engine.state.lock().can_input(&w.id)
    });
    assert_eq!(m.view()["can_capture"], true);
    assert_eq!(m.view()["remote"], false, "no delayed pointer grab");
    assert_eq!(m.view()["devices"][0]["desktop_edge"], "up");
    m.cmd(json!({"op":"cursor_lock","enabled":true}));
    assert!(m.view()["devices"][0]["desktop_edge"].is_null());
    m.cmd(json!({"op":"cursor_lock","enabled":false}));
    while let Some(v) = w.engine.wait(0) {
        assert!(
            !matches!(
                v["kind"].as_str(),
                Some("native_enter" | "input" | "motion")
            ),
            "offline input replayed"
        );
    }
    assert!(m.input(0, 310., 0., 0., -8., 0, false));
    let enter = w.event("native_enter");
    assert_eq!(enter["paired_pointer"], true);
    assert_eq!(enter["login"], false);
    assert!((0.0..640.0).contains(&enter["x"].as_f64().unwrap()));
    assert!((450.0..480.0).contains(&enter["y"].as_f64().unwrap()));
    let confirmed = w
        .engine
        .command(json!({"op":"native_confirm","token":enter["token"]}))
        .unwrap();
    assert_eq!(confirmed["ok"], true);
    m.wait("first real edge acknowledged", |_| {
        m.engine.state.lock().router.pending.is_none()
    });
    assert_eq!(m.view()["focus"], w.id);
    assert!(m.input(5, 0., 0., 0., 60., 0, false));
    assert_eq!(m.view()["focus"], m.id);
}

#[test]
fn windows_session_lock_returns_capture_and_preserves_the_other_edge() {
    let m = Desk::new("macOS", 1);
    let w = Desk::new("Windows", 2);
    let a = Desk::new("Android", 1);
    m.pair(&w);
    m.pair(&a);
    w.pair(&a);
    m.play();
    for desk in [&m, &w, &a] {
        desk.live(2);
    }
    let mut panels = m.view()["layout"]["screens"].clone();
    for row in panels.as_array_mut().unwrap() {
        let win = row["node"] == w.id;
        row["x"] = json!(if row["node"] == a.id || win && row["id"] == "1" {
            640
        } else {
            0
        });
        row["y"] = json!(if win { -480 } else { 0 });
    }
    m.cmd(json!({"op":"layout","screens":panels,"source":m.id,"mouse":true,"keys":true}));
    let epoch = m.view()["layout"]["epoch"].clone();
    for desk in [&m, &w, &a] {
        desk.wait("same desk", |v| v["layout"]["epoch"] == epoch);
        desk.live(2);
        desk.drain();
    }
    w.cmd(json!({"op":"receiver_ready","enabled":true,"native_ack":true}));
    let connection = m.engine.state.lock().links[&w.id].conn.stable_id();
    let top = || m.input(0, 300., 0., 0., -16., 0, false);
    let peer = |v: &Value| {
        v["devices"]
            .as_array()
            .unwrap()
            .iter()
            .find(|d| d["id"] == w.id)
            .unwrap()
            .clone()
    };
    assert!(top());
    let ticket = w.event("native_enter")["token"].clone();
    assert!(m.input(1, 0., 0., 0., 0., 1, true));
    assert!(m.input(3, 0., 0., 0., 0., 225, true));
    w.event("input");
    w.cmd(json!({"op":"windows_session","locked":true}));
    w.cmd(json!({"op":"windows_session","locked":true}));
    m.wait("Mac regains local pointer", |v| {
        !v["remote"].as_bool().unwrap() && peer(v)["info"]["locked"] == true
    });
    m.event("release");
    let current = m.view();
    let win = peer(&current);
    assert_eq!(current["layout"]["epoch"], epoch);
    assert_eq!(current["focus"], m.id);
    assert_eq!(win["online"], true);
    assert_eq!(win["detail"], "已锁屏 · 等待本机解锁");
    assert_eq!(win["agent_ready"], false);
    assert_eq!(win["can_wake"], false);
    assert_eq!(win["file_send"], "");
    assert!(win["desktop_edge"].is_null());
    for key in [
        "control",
        "clipboard",
        "text",
        "image",
        "files",
        "drop",
        "wake_display",
    ] {
        assert_eq!(win["info"][key], false, "{key}");
    }
    assert!(win["info"]["login_session"].is_null());
    assert!(!w.engine.state.lock().login_receiver());
    assert_eq!(w.view()["login_input"], false);
    assert_eq!(w.view()["session_locked"], true);
    assert_eq!(w.view()["suspended"], false);
    assert_eq!(w.view()["can_receive"], false);
    assert_eq!(w.view()["input_busy"], false);
    assert!(w
        .engine
        .command(json!({"op":"pairing","enabled":true}))
        .is_err());
    assert!(m
        .engine
        .command(json!({"op":"windows_session","locked":true}))
        .is_err());
    assert_eq!(
        w.engine
            .command(json!({"op":"native_confirm","token":ticket}))
            .unwrap()["ok"],
        false
    );
    // An old readiness callback and a generic display change are not an unlock.
    w.cmd(json!({"op":"receiver_ready","enabled":true}));
    assert!(w
        .engine
        .command(json!({"op":"screen_off","enabled":false}))
        .is_err());
    assert_eq!(w.view()["session_locked"], true);
    assert_eq!(w.view()["receiver_ready"], false);
    m.input(1, 0., 0., 0., 0., 1, false);
    m.input(3, 0., 0., 0., 0., 225, false);
    for _ in 0..8 {
        assert!(!top());
    }
    assert!(!m.input(3, 0., 0., 0., 0., 4, true));
    assert!(!m.input(3, 0., 0., 0., 0., 4, false));
    assert!(m.input(0, 639., 220., 20., 0., 0, false));
    a.event("motion");
    assert_eq!(m.view()["focus"], a.id);
    w.cmd(json!({"op":"windows_session","locked":false}));
    w.cmd(json!({"op":"receiver_ready","enabled":true}));
    m.wait("Windows desktop available", |v| {
        peer(v)["desktop_edge"] == "up"
    });
    assert_eq!(
        m.view()["focus"],
        a.id,
        "unlock must not steal the Android pointer"
    );
    assert_eq!(
        m.engine.state.lock().links[&w.id].conn.stable_id(),
        connection
    );
    assert_eq!(m.view()["layout"]["epoch"], epoch);
    while let Some(e) = w.engine.wait(0) {
        assert!(
            !matches!(
                e["kind"].as_str(),
                Some("motion" | "input" | "native_enter" | "capture")
            ),
            "stale input during session change"
        );
    }
    assert!(m.input(5, 0., 0., -70., 0., 0, false));
    assert_eq!(m.view()["focus"], m.id);
    assert!(top());
    let fresh = w.event("native_enter");
    assert_ne!(fresh["token"], ticket);
    assert_eq!(fresh["login"], false);
    assert_eq!(
        w.engine
            .command(json!({"op":"native_confirm","token":fresh["token"]}))
            .unwrap()["ok"],
        true
    );
    m.wait("normal desktop confirmed", |_| {
        m.engine.state.lock().router.pending.is_none()
    });
    assert!(m.input(3, 0., 0., 0., 0., 4, true));
    let key = w.event("input");
    assert_eq!(key["code"], 4);
    assert_eq!(key["down"], true);
    assert!(m.input(3, 0., 0., 0., 0., 4, false));
    assert_eq!(w.event("input")["down"], false);
}

#[test]
fn windows_session_power_resume_does_not_unlock_or_reenable_the_receiver() {
    let m = Desk::new("macOS", 1);
    let w = Desk::new("Windows", 1);
    m.pair(&w);
    m.play();
    m.live(1);
    w.live(1);
    for first_lock in [true, false] {
        let lock = json!({"op":"windows_session","locked":true});
        if first_lock {
            w.cmd(lock.clone());
        }
        w.cmd(json!({"op":"suspend","enabled":true}));
        if !first_lock {
            w.cmd(lock);
        }
        m.wait("real power suspension", |v| {
            v["devices"][0]["online"] == false
        });
        w.cmd(json!({"op":"suspend","enabled":false}));
        m.wait("locked desktop rejoined", |v| {
            v["devices"][0]["online"] == true && v["devices"][0]["info"]["locked"] == true
        });
        assert_eq!(w.view()["session_locked"], true);
        assert_eq!(m.view()["can_capture"], false);
        assert!(!m.input(0, 639., 180., 10., 0., 0, false));
        w.cmd(json!({"op":"windows_session","locked":false}));
        assert!(
            !w.view()["receiver_ready"].as_bool().unwrap(),
            "wait for desktop confirmation"
        );
        w.cmd(json!({"op":"receiver_ready","enabled":true}));
        m.wait("verified normal desktop", |_| {
            m.engine.state.lock().can_input(&w.id)
        });
    }
}

fn login_peer<'a>(v: &'a Value, id: &str) -> &'a Value {
    v["devices"]
        .as_array()
        .unwrap()
        .iter()
        .find(|d| d["id"] == id)
        .expect("paired peer in view")
}

#[test]
fn windows_login_flags_alone_never_open_a_locked_screen() {
    let m = Desk::new("macOS", 1);
    let w = Desk::new("Windows", 1);
    // Only a Windows core can own the login-screen policy.
    assert!(m
        .engine
        .command(json!({"op":"windows_login","enabled":true}))
        .is_err());
    assert!(m
        .engine
        .command(json!({"op":"windows_login_ready","enabled":true}))
        .is_err());
    assert!(w.engine.command(json!({"op":"windows_login"})).is_err());
    assert!(w
        .engine
        .command(json!({"op":"windows_login_ready","enabled":"yes"}))
        .is_err());
    m.pair(&w);
    m.play();
    m.live(1);
    w.live(1);
    w.cmd(json!({"op":"receiver_ready","enabled":true,"native_ack":true}));
    m.wait("normal input ready", |_| {
        m.engine.state.lock().can_input(&w.id)
    });

    // 1. A lock without any login op keeps the legacy lock semantics.
    w.cmd(json!({"op":"windows_session","locked":true}));
    let v = w.view();
    assert_eq!(v["session_locked"], true);
    assert_eq!(v["login_input"], false);
    assert_eq!(v["status"], "已锁屏 · 等待本机解锁");
    assert_eq!(v["receiver_ready"], false);
    w.drain();
    m.wait("legacy lock visible", |v| {
        login_peer(v, &w.id)["info"]["locked"] == true
    });
    let mv = m.view();
    let p = login_peer(&mv, &w.id);
    assert_eq!(p["detail"], "已锁屏 · 等待本机解锁");
    assert!(p["desktop_edge"].is_null());
    assert!(p["info"]["login_session"].is_null());
    assert!(p["info"]["login_input"].is_null());
    assert_eq!(p["info"]["control"], false);
    assert!(!m.engine.state.lock().can_input(&w.id));
    assert!(!m.input(0, 639., 220., 12., 0., 0, false));
    assert!(!m.input(3, 0., 0., 0., 0., 4, true));
    thread::sleep(Duration::from_millis(60));
    while let Some(e) = w.engine.wait(0) {
        assert!(
            !matches!(
                e["kind"].as_str(),
                Some("native_enter" | "input" | "motion")
            ),
            "legacy locked input leaked: {e}"
        );
    }
    w.cmd(json!({"op":"windows_session","locked":false}));
    w.cmd(json!({"op":"receiver_ready","enabled":true}));
    m.wait("normal desktop again", |_| {
        m.engine.state.lock().can_input(&w.id)
    });

    // 2. windows_login alone is only a policy flag: locking stays legacy.
    w.cmd(json!({"op":"windows_login","enabled":true}));
    {
        let s = w.engine.state.lock();
        assert!(s.login_enabled && !s.login_ready && s.receiver_ready);
        assert!(s.login_session.is_empty());
        assert!(!s.windows_login_receiver());
        assert!(!s.windows_login_armed());
    }
    w.cmd(json!({"op":"windows_session","locked":true}));
    let v = w.view();
    assert_eq!(v["session_locked"], true);
    assert_eq!(v["login_input"], false);
    assert_eq!(v["status"], "已锁屏 · 等待本机解锁");
    m.wait("partial flag lock stays legacy", |v| {
        login_peer(v, &w.id)["info"]["locked"] == true
    });
    assert!(login_peer(&m.view(), &w.id)["info"]["login_session"].is_null());
    assert!(!m.engine.state.lock().can_input(&w.id));
    assert!(!m.input(0, 639., 220., 12., 0., 0, false));
    assert!(!m.input(3, 0., 0., 0., 0., 4, true));
    w.cmd(json!({"op":"windows_session","locked":false}));
    w.cmd(json!({"op":"receiver_ready","enabled":true}));
    m.wait("legacy restored", |_| {
        m.engine.state.lock().can_input(&w.id)
    });

    // 3. Ready alone, without the login policy, also never opens.
    w.cmd(json!({"op":"windows_login","enabled":false}));
    w.cmd(json!({"op":"windows_login_ready","enabled":true}));
    {
        let s = w.engine.state.lock();
        assert!(!s.login_enabled && s.login_ready && s.receiver_ready);
        assert!(s.login_session.is_empty());
        assert!(!s.windows_login_receiver());
    }
    w.cmd(json!({"op":"windows_session","locked":true}));
    assert_eq!(w.view()["login_input"], false);
    assert_eq!(w.view()["status"], "已锁屏 · 等待本机解锁");
    m.wait("ready-only lock stays legacy", |v| {
        login_peer(v, &w.id)["info"]["locked"] == true
    });
    assert!(login_peer(&m.view(), &w.id)["info"]["login_session"].is_null());
    assert!(!m.engine.state.lock().can_input(&w.id));
    assert!(!m.input(0, 639., 220., 12., 0., 0, false));
    thread::sleep(Duration::from_millis(60));
    while let Some(e) = w.engine.wait(0) {
        assert!(
            !matches!(
                e["kind"].as_str(),
                Some("native_enter" | "input" | "motion")
            ),
            "legacy locked input leaked: {e}"
        );
    }
}

#[test]
fn windows_login_receiver_routes_only_the_layout_origin_and_revokes_on_unlock() {
    let m = Desk::new("macOS", 1);
    let w = Desk::new("Windows", 1);
    let m2 = Desk::new("macOS", 1);
    let g = Desk::new("macOS", 1);
    m.pair(&w);
    m.pair(&m2);
    w.pair(&m2);
    m.play();
    for desk in [&m, &w, &m2] {
        desk.wait("paired peers ready", |v| {
            v["active"] == true
                && v["devices"].as_array().unwrap().len() == 2
                && v["devices"]
                    .as_array()
                    .unwrap()
                    .iter()
                    .all(|d| d["ready"] == true)
        });
    }
    // Mac, Windows, second Mac in one row. Only the first Mac is the source.
    let mut map = m.view()["layout"]["screens"].clone();
    assert_eq!(map.as_array().unwrap().len(), 3);
    for row in map.as_array_mut().unwrap() {
        let x = if row["node"] == m.id {
            0
        } else if row["node"] == w.id {
            640
        } else {
            1280
        };
        row["x"] = json!(x);
        row["y"] = json!(0);
    }
    m.cmd(json!({"op":"layout","screens":map.clone(),"source":m.id,"mouse":true,"keys":true}));
    let epoch = m.view()["layout"]["epoch"].clone();
    for desk in [&m, &w, &m2] {
        desk.wait("same desk acked", |v| {
            v["layout"]["epoch"] == epoch
                && v["active"] == true
                && v["devices"]
                    .as_array()
                    .unwrap()
                    .iter()
                    .all(|d| d["ready"] == true)
        });
    }
    w.cmd(json!({"op":"receiver_ready","enabled":true,"native_ack":true}));
    m.wait("normal Windows input ready", |_| {
        m.engine.state.lock().can_input(&w.id)
    });
    // A temporary guest is online before the lock and must not survive it.
    temporary_pin(&w, &g, false);
    w.wait("guest online before lock", |v| {
        v["devices"]
            .as_array()
            .unwrap()
            .iter()
            .any(|d| d["id"] == g.id && d["temporary"] == true && d["online"] == true)
    });
    let conn = m.engine.state.lock().links[&w.id].conn.stable_id();
    for desk in [&m, &w, &m2, &g] {
        desk.drain();
    }
    // Login flags are set before the lock, like a desktop that has already
    // connected its elevated helper. While unlocked they only store policy.
    w.cmd(json!({"op":"windows_login","enabled":true}));
    w.cmd(json!({"op":"windows_login_ready","enabled":true}));
    {
        let s = w.engine.state.lock();
        assert!(s.login_enabled && s.login_ready && s.receiver_ready);
        assert!(s.login_session.is_empty());
        assert!(!s.windows_login_receiver());
    }
    assert_eq!(w.view()["login_input"], false);
    assert!(login_peer(&m.view(), &w.id)["info"]["login_input"].is_null());
    assert_eq!(m.engine.state.lock().links[&w.id].conn.stable_id(), conn);

    // Lock: the guest is disconnected, LAN peers stay, login receiver opens.
    w.cmd(json!({"op":"windows_session","locked":true}));
    let generation = w.view()["login_generation"].as_u64().unwrap();
    let wv = w.view();
    assert_eq!(wv["session_locked"], true);
    assert_eq!(wv["login_input"], true);
    assert_eq!(wv["status"], "登录界面 · 允许 Mac 键鼠");
    assert_eq!(wv["can_receive"], false);
    assert_eq!(wv["remote"], false);
    {
        let s = w.engine.state.lock();
        assert!(s.windows_login_armed() && s.windows_login_receiver());
        assert!(!s.login_receiver());
        assert!(s.receiver_ready && s.login_session.len() == 32);
        assert!(s.authorized(&m.id, &s.saved.layout.epoch.clone()));
        // The second Mac is a fully authorized layout member, but it is not
        // the origin, so only the origin check keeps it out of the login mode.
        assert_eq!(s.saved.layout.origin(), m.id);
        assert!(s.authorized(&m2.id, &s.saved.layout.epoch.clone()));
        assert!(s.info().login_input);
        assert!(!s.info().control);
        assert!(!s.links.contains_key(&g.id));
        assert!(s.links.contains_key(&m.id) && s.links.contains_key(&m2.id));
    }
    g.wait("guest disconnected by lock", |v| {
        v["devices"]
            .as_array()
            .unwrap()
            .iter()
            .all(|d| d["online"] == false)
    });
    assert!(!g.input(0, 639., 220., 12., 0., 0, false));
    assert!(!g.input(3, 0., 0., 0., 0., 4, true));
    m.wait("login receiver advertised", |v| {
        let p = login_peer(v, &w.id);
        p["online"] == true
            && p["info"]["login_input"] == true
            && p["info"]["login_session"].is_string()
            && p["info"]["locked"] == true
            && p["info"]["screen_off"] == true
            && p["detail"] == "登录界面 · 可穿屏"
            && p["desktop_edge"] == "right"
    });
    let mv = m.view();
    let wp = login_peer(&mv, &w.id);
    let session = wp["info"]["login_session"].as_str().unwrap().to_owned();
    assert_eq!(session.len(), 32);
    assert!(session.bytes().all(|b| b.is_ascii_hexdigit()));
    for key in [
        "control",
        "clipboard",
        "text",
        "image",
        "files",
        "drop",
        "wake_display",
    ] {
        assert_eq!(wp["info"][key], false, "{key}");
    }
    assert_eq!(mv["login_input"], false);
    assert_eq!(mv["can_capture"], true);
    assert!(m.engine.state.lock().can_input(&w.id));
    // The second, non-source Mac sees the login screen but cannot cross into it.
    m2.wait("second Mac sees login only", |v| {
        let p = login_peer(v, &w.id);
        p["info"]["login_input"] == true
            && p["detail"] == "登录界面 · 需要共享键盘和鼠标"
            && p["desktop_edge"].is_null()
    });
    assert!(!m2.engine.state.lock().can_input(&w.id));
    assert_eq!(m2.view()["can_capture"], false);
    assert!(!m2.input(0, 0., 220., -12., 0., 0, false));
    assert!(!m2.input(3, 0., 0., 0., 0., 4, true));

    // The layout origin Mac crosses over the right edge. Discard the local
    // release that the lock transition itself emitted before login opened.
    w.drain();
    m.drain();
    assert!(m.input(0, 639., 220., 12., 0., 0, false));
    let release = w.event("release");
    assert_eq!(release["login"], true);
    let enter = w.event("native_enter");
    assert_eq!(enter["login"], true);
    assert_eq!(enter["paired_pointer"], false);
    assert_eq!(enter["pointer"], true);
    assert_eq!(enter["login_generation"], generation);
    assert!(enter["x"].is_number() && enter["y"].is_number());
    let token = enter["token"].clone();
    let entering_motion = w.event("motion");
    assert_eq!(entering_motion["login"], true);
    assert_eq!(
        w.engine
            .command(json!({"op":"native_probe","token":token}))
            .unwrap()["ok"],
        true
    );
    assert_eq!(
        w.engine
            .command(json!({"op":"native_confirm","token":token}))
            .unwrap()["ok"],
        true
    );
    m.wait("Mac login entry confirmed", |_| {
        m.engine.state.lock().router.pending.is_none()
    });
    assert_eq!(m.view()["remote"], true);
    assert_eq!(m.view()["focus"], w.id);

    // Movement reaches the Windows login receiver with the login flag.
    assert!(m.input(0, 0., 0., 8., 5., 0, false));
    let moved = w.event("motion");
    assert_eq!(moved["login"], true);
    assert!(moved["x"] != entering_motion["x"] || moved["y"] != entering_motion["y"]);
    assert_eq!(moved["screen"], "0");

    // Full manual keys, including ones outside the Mac lock-screen whitelist.
    for code in [4, 30, 61] {
        assert!(m.input(3, 0., 0., 0., 0., code, true));
        let down = w.event("input");
        assert_eq!(down["action"], "key");
        assert_eq!(down["code"], code);
        assert_eq!(down["down"], true);
        assert_eq!(down["login"], true);
        assert_eq!(down["adapt"], false);
        assert_eq!(down["os"], "macOS");
        assert!(m.input(3, 0., 0., 0., 0., code, false));
        let up = w.event("input");
        assert_eq!(up["action"], "key");
        assert_eq!(up["code"], code);
        assert_eq!(up["down"], false);
        assert_eq!(up["login"], true);
    }
    // Buttons 1..5 (left, right, middle) and the wheel.
    for code in [1, 2, 3, 4, 5] {
        assert!(m.input(1, 0., 0., 0., 0., code, true));
        let down = w.event("input");
        assert_eq!(down["action"], "button");
        assert_eq!(down["code"], code);
        assert_eq!(down["down"], true);
        assert_eq!(down["login"], true);
        assert!(m.input(1, 0., 0., 0., 0., code, false));
        let up = w.event("input");
        assert_eq!(up["action"], "button");
        assert_eq!(up["code"], code);
        assert_eq!(up["down"], false);
        assert_eq!(up["login"], true);
    }
    assert!(m.input(2, 0., 0., 0., 120., 0, false));
    let scroll = w.event("input");
    assert_eq!(scroll["action"], "scroll");
    assert_eq!(scroll["dx"], 0.0);
    assert_eq!(scroll["dy"], 120.0);
    assert_eq!(scroll["login"], true);
    assert!(m.input(2, 0., 0., 0., -40., 0, false));
    let scroll = w.event("input");
    assert_eq!(scroll["action"], "scroll");
    assert_eq!(scroll["dy"], -40.0);
    assert_eq!(scroll["login"], true);

    // Ordinary desktop readiness callbacks cannot clear the login receiver.
    w.cmd(json!({"op":"receiver_ready","enabled":false}));
    assert_eq!(w.view()["login_input"], true);
    assert_eq!(w.view()["session_locked"], true);
    assert_eq!(login_peer(&m.view(), &w.id)["info"]["login_session"], json!(session));
    assert_eq!(m.view()["remote"], true);
    w.cmd(json!({"op":"receiver_ready","enabled":true}));
    assert_eq!(w.view()["login_input"], true);
    assert_eq!(login_peer(&m.view(), &w.id)["info"]["login_session"], json!(session));
    assert_eq!(m.view()["remote"], true);
    assert!(m.input(3, 0., 0., 0., 0., 4, true));
    assert_eq!(w.event("input")["login"], true);
    assert!(m.input(3, 0., 0., 0., 0., 4, false));
    assert_eq!(w.event("input")["login"], true);

    // A non-origin peer replaying the valid login_session is rejected by
    // Windows itself; a wrong session from the origin is rejected as well.
    let epoch = w.view()["layout"]["epoch"].as_str().unwrap().to_owned();
    let ready_for_m2 = {
        let t = Instant::now();
        loop {
            let ok = {
                let s = w.engine.state.lock();
                s.authorized(&m2.id, &s.saved.layout.epoch.clone())
            };
            if ok {
                break true;
            }
            if t.elapsed() > Duration::from_secs(6) {
                break false;
            }
            thread::sleep(Duration::from_millis(12));
        }
    };
    assert!(ready_for_m2, "second Mac link never became authorized");
    w.drain();
    let forged = |session: &str, seq: u64, focus: u64| -> screenweave::model::Input {
        serde_json::from_value(json!({
            "login_session": session, "seq": seq, "focus": focus,
            "action": "key", "screen": "0", "x": 320.0, "y": 240.0,
            "code": 30, "down": true, "dx": 0.0, "dy": 0.0
        }))
        .unwrap()
    };
    w.engine
        .state
        .lock()
        .receive_input(&m2.id, &epoch, forged(&session, 9_000_000, 9_000_000))
        .unwrap();
    w.engine
        .state
        .lock()
        .receive_input(
            &m.id,
            &epoch,
            forged(&"0".repeat(32), 9_000_001, 9_000_001),
        )
        .unwrap();
    w.engine
        .state
        .lock()
        .receive_input(&m.id, &epoch, forged("", 9_000_002, 9_000_002))
        .unwrap();
    thread::sleep(Duration::from_millis(80));
    while let Some(e) = w.engine.wait(0) {
        assert!(
            !matches!(
                e["kind"].as_str(),
                Some("native_enter" | "input" | "motion")
            ),
            "unauthorized login input was injected: {e}"
        );
    }

    // Clipboard, files, Agent and pairing stay unavailable during login.
    assert!(m
        .engine
        .command(json!({"op":"read","to":w.id}))
        .is_err());
    assert!(m
        .engine
        .command(json!({"op":"share","to":w.id,"type":"files","paths":[]}))
        .is_err());
    assert!(m
        .engine
        .command(json!({"op":"share","to":w.id,"type":"text","text":"pin","manual":true}))
        .is_err());
    assert!(w
        .engine
        .command(json!({"op":"read","to":m.id}))
        .is_err());
    assert!(w
        .engine
        .command(json!({"op":"share","to":m.id,"type":"files","paths":[]}))
        .is_err());
    assert!(w
        .engine
        .command(json!({"op":"agent_run","id":m.id,"action":"find"}))
        .is_err());
    assert!(w
        .engine
        .command(json!({"op":"pairing","enabled":true}))
        .is_err());
    assert!(m
        .engine
        .command(json!({"op":"agent_run","id":w.id,"action":"find"}))
        .is_err());

    // Unlock revokes the login session, bumps the generation, keeps links.
    m.drain();
    w.cmd(json!({"op":"windows_session","locked":false}));
    let uv = w.view();
    assert_eq!(uv["session_locked"], false);
    assert_eq!(uv["login_input"], false);
    assert_eq!(uv["login_generation"].as_u64().unwrap(), generation + 1);
    {
        let s = w.engine.state.lock();
        assert!(s.login_enabled && s.login_ready, "flags survive unlock");
        assert!(!s.receiver_ready && s.login_session.is_empty());
        assert!(!s.windows_login_armed() && !s.windows_login_receiver());
    }
    m.wait("unlock releases the Mac", |v| {
        v["remote"] == false
            && login_peer(v, &w.id)["info"]["locked"] == false
            && login_peer(v, &w.id)["info"]["login_input"].is_null()
            && login_peer(v, &w.id)["info"]["login_session"].is_null()
    });
    assert_eq!(m.view()["focus"], m.id);
    assert_eq!(m.engine.state.lock().links[&w.id].conn.stable_id(), conn);
    assert!(m.engine.state.lock().links.contains_key(&w.id));
    w.wait("Windows links stay alive", |v| {
        v["devices"]
            .as_array()
            .unwrap()
            .iter()
            .all(|d| d["online"] == true)
    });
    // The normal desktop receiver resumes only after unlocking.
    w.cmd(json!({"op":"receiver_ready","enabled":true}));
    m.wait("normal desktop resumes", |v| {
        let p = login_peer(v, &w.id);
        p["desktop_edge"] == "right"
            && p["info"]["control"] == true
            && p["info"]["login_input"].is_null()
            && p["info"]["login_session"].is_null()
    });
    assert!(m.engine.state.lock().can_input(&w.id));
    w.drain();
    assert!(m.input(0, 639., 220., 12., 0., 0, false));
    let release = w.event("release");
    assert_eq!(release["login"], false);
    let enter = w.event("native_enter");
    assert_eq!(enter["login"], false);
    assert_eq!(enter["paired_pointer"], true);
    let token = enter["token"].clone();
    assert_eq!(
        w.engine
            .command(json!({"op":"native_confirm","token":token}))
            .unwrap()["ok"],
        true
    );
    m.wait("normal entry confirmed", |_| {
        m.engine.state.lock().router.pending.is_none()
    });
    assert!(m.input(3, 0., 0., 0., 0., 4, true));
    let key = w.event("input");
    assert_eq!(key["code"], 4);
    assert_eq!(key["down"], true);
    assert_eq!(key["login"], false);
    assert_eq!(key["adapt"], true);
    assert!(m.input(3, 0., 0., 0., 0., 4, false));
    assert_eq!(w.event("input")["login"], false);
}

#[test]
fn windows_login_ready_false_or_disable_revokes_while_locked_and_rearms() {
    let m = Desk::new("macOS", 1);
    let w = Desk::new("Windows", 1);
    m.pair(&w);
    m.play();
    m.live(1);
    w.live(1);
    w.cmd(json!({"op":"receiver_ready","enabled":true,"native_ack":true}));
    m.wait("normal input ready", |_| {
        m.engine.state.lock().can_input(&w.id)
    });
    w.cmd(json!({"op":"windows_login","enabled":true}));
    w.cmd(json!({"op":"windows_login_ready","enabled":true}));
    {
        let s = w.engine.state.lock();
        assert!(s.login_enabled && s.login_ready && s.receiver_ready);
        assert!(s.login_session.is_empty());
        assert!(!s.windows_login_receiver());
    }
    assert_eq!(w.view()["login_input"], false);
    assert_eq!(login_peer(&m.view(), &w.id)["info"]["control"], true);
    m.drain();
    w.drain();
    w.cmd(json!({"op":"windows_session","locked":true}));
    let gen1 = w.view()["login_generation"].as_u64().unwrap();
    assert_eq!(w.view()["login_input"], true);
    m.wait("login receiver advertised", |v| {
        let p = login_peer(v, &w.id);
        p["info"]["login_input"] == true
            && p["info"]["login_session"].is_string()
            && p["detail"] == "登录界面 · 可穿屏"
    });
    let session1 = login_peer(&m.view(), &w.id)["info"]["login_session"]
        .as_str()
        .unwrap()
        .to_owned();
    assert!(m.input(0, 639., 220., 12., 0., 0, false));
    let enter = w.event("native_enter");
    assert_eq!(enter["login"], true);
    assert_eq!(enter["login_generation"], gen1);
    assert_eq!(
        w.engine
            .command(json!({"op":"native_confirm","token":enter["token"]}))
            .unwrap()["ok"],
        true
    );
    m.wait("first login entry confirmed", |_| {
        m.engine.state.lock().router.pending.is_none()
    });
    assert!(m.input(3, 0., 0., 0., 0., 4, true));
    assert_eq!(w.event("input")["login"], true);
    assert!(m.input(3, 0., 0., 0., 0., 4, false));
    assert_eq!(w.event("input")["login"], true);

    // windows_login_ready(false) while locked revokes the active session.
    w.cmd(json!({"op":"windows_login_ready","enabled":false}));
    let v = w.view();
    assert_eq!(v["login_input"], false);
    assert_eq!(v["session_locked"], true);
    assert_eq!(v["status"], "已锁屏 · 等待本机解锁");
    assert_eq!(v["login_generation"].as_u64().unwrap(), gen1 + 1);
    {
        let s = w.engine.state.lock();
        assert!(s.login_enabled && !s.login_ready);
        assert!(!s.receiver_ready && s.login_session.is_empty());
        assert!(!s.windows_login_armed() && !s.windows_login_receiver());
        assert!(s.links.contains_key(&m.id), "links stay alive on revoke");
    }
    m.wait("revoked session releases Mac", |v| {
        v["remote"] == false
            && login_peer(v, &w.id)["info"]["login_input"].is_null()
            && login_peer(v, &w.id)["info"]["login_session"].is_null()
            && login_peer(v, &w.id)["online"] == true
    });
    w.drain();
    assert!(!m.input(3, 0., 0., 0., 0., 4, true));
    assert!(!m.input(0, 639., 220., 12., 0., 0, false));
    // A stale ordinary receiver_ready callback cannot open normal reception
    // on a locked Windows session.
    w.cmd(json!({"op":"receiver_ready","enabled":true}));
    let v = w.view();
    assert_eq!(v["receiver_ready"], false);
    assert_eq!(v["login_input"], false);
    assert_eq!(v["session_locked"], true);
    thread::sleep(Duration::from_millis(70));
    while let Some(e) = w.engine.wait(0) {
        assert!(
            !matches!(
                e["kind"].as_str(),
                Some("native_enter" | "input" | "motion")
            ),
            "revoked login received input: {e}"
        );
    }
    assert!(login_peer(&m.view(), &w.id)["info"]["login_session"].is_null());
    assert!(!m.engine.state.lock().can_input(&w.id));

    // Re-arming while still locked creates a fresh login_session.
    w.cmd(json!({"op":"windows_login_ready","enabled":true}));
    let v = w.view();
    assert_eq!(v["login_input"], true);
    assert_eq!(v["login_generation"].as_u64().unwrap(), gen1 + 2);
    m.wait("re-armed login advertised", |v| {
        let p = login_peer(v, &w.id);
        p["info"]["login_input"] == true
            && p["info"]["login_session"].is_string()
            && p["info"]["login_session"] != json!(session1)
            && p["desktop_edge"] == "right"
    });
    let session2 = login_peer(&m.view(), &w.id)["info"]["login_session"]
        .as_str()
        .unwrap()
        .to_owned();
    assert_ne!(session2, session1);
    assert!(m.input(0, 639., 220., 12., 0., 0, false));
    let enter = w.event("native_enter");
    assert_eq!(enter["login"], true);
    let rejected_token = enter["token"].clone();
    // native_reject uses the same login route and releases the Mac.
    let rejected = w
        .engine
        .command(json!({"op":"native_reject","token":rejected_token}))
        .unwrap();
    assert_eq!(rejected["ok"], true);
    assert_eq!(rejected["edge"], true);
    assert_eq!(
        w.engine
            .command(json!({"op":"native_confirm","token":rejected_token}))
            .unwrap()["ok"],
        false
    );
    m.wait("rejected login entry released", |v| v["remote"] == false);
    // After the short pointer block the same login session is re-advertised
    // and a fresh, confirmed native entry works.
    m.wait("pointer block cleared and session re-advertised", |v| {
        let p = login_peer(v, &w.id);
        p["info"]["login_input"] == true && p["info"]["login_session"] == json!(session2)
    });
    assert!(w.engine.state.lock().windows_login_receiver());
    w.drain();
    m.drain();
    assert!(m.input(0, 639., 220., 12., 0., 0, false));
    let enter = w.event("native_enter");
    assert_eq!(enter["login"], true);
    assert_ne!(enter["token"], rejected_token);
    assert_eq!(enter["login_generation"], gen1 + 2);
    let token = enter["token"].clone();
    assert_eq!(
        w.engine
            .command(json!({"op":"native_confirm","token":token}))
            .unwrap()["ok"],
        true
    );
    m.wait("fresh login entry confirmed", |_| {
        m.engine.state.lock().router.pending.is_none()
    });
    assert_eq!(m.view()["remote"], true);

    // windows_login(false) revokes an active session immediately.
    let gen = w.view()["login_generation"].as_u64().unwrap();
    w.cmd(json!({"op":"windows_login","enabled":false}));
    let v = w.view();
    assert_eq!(v["login_input"], false);
    assert_eq!(v["session_locked"], true);
    assert_eq!(v["status"], "已锁屏 · 等待本机解锁");
    assert_eq!(v["login_generation"].as_u64().unwrap(), gen + 1);
    {
        let s = w.engine.state.lock();
        assert!(!s.login_enabled && s.login_ready);
        assert!(!s.receiver_ready && s.login_session.is_empty());
        assert!(!s.windows_login_receiver());
        assert!(s.links.contains_key(&m.id));
    }
    m.wait("disabled login releases Mac", |v| {
        v["remote"] == false
            && login_peer(v, &w.id)["info"]["login_input"].is_null()
            && login_peer(v, &w.id)["info"]["login_session"].is_null()
    });
    // Ready alone cannot reactivate while the policy is disabled.
    w.cmd(json!({"op":"windows_login_ready","enabled":true}));
    assert_eq!(w.view()["login_input"], false);
    assert!(login_peer(&m.view(), &w.id)["info"]["login_session"].is_null());
    assert!(!m.input(3, 0., 0., 0., 0., 4, true));
    // Enabling while already locked activates immediately.
    let gen = w.view()["login_generation"].as_u64().unwrap();
    w.cmd(json!({"op":"windows_login","enabled":true}));
    let v = w.view();
    assert_eq!(v["login_input"], true);
    assert_eq!(v["session_locked"], true);
    assert_eq!(v["login_generation"].as_u64().unwrap(), gen + 1);
    m.wait("re-enabled login advertised", |v| {
        let p = login_peer(v, &w.id);
        p["info"]["login_input"] == true
            && p["info"]["login_session"].is_string()
            && p["info"]["login_session"] != json!(session2)
            && p["desktop_edge"] == "right"
    });
    let session3 = login_peer(&m.view(), &w.id)["info"]["login_session"]
        .as_str()
        .unwrap()
        .to_owned();
    assert_ne!(session3, session1);
    assert_ne!(session3, session2);
    w.drain();
    m.drain();
    assert!(m.input(0, 639., 220., 12., 0., 0, false));
    let enter = w.event("native_enter");
    assert_eq!(enter["login"], true);
    assert_eq!(enter["login_generation"], gen + 1);
    assert_eq!(
        w.engine
            .command(json!({"op":"native_confirm","token":enter["token"]}))
            .unwrap()["ok"],
        true
    );
    m.wait("re-enabled login confirmed", |_| {
        m.engine.state.lock().router.pending.is_none()
    });

    // Unlock revokes but keeps both flags so the next lock is immediate.
    let gen = w.view()["login_generation"].as_u64().unwrap();
    w.cmd(json!({"op":"windows_session","locked":false}));
    assert_eq!(w.view()["login_generation"].as_u64().unwrap(), gen + 1);
    {
        let s = w.engine.state.lock();
        assert!(s.login_enabled && s.login_ready, "flags survive unlock");
        assert!(!s.receiver_ready && s.login_session.is_empty());
        assert!(!s.windows_login_receiver());
    }
    m.wait("unlocked", |v| {
        v["remote"] == false && login_peer(v, &w.id)["info"]["locked"] == false
    });
    w.drain();
    m.drain();
    w.cmd(json!({"op":"windows_session","locked":true}));
    assert_eq!(w.view()["login_input"], true);
    assert_eq!(w.view()["login_generation"].as_u64().unwrap(), gen + 2);
    m.wait("next lock enters login immediately", |v| {
        let p = login_peer(v, &w.id);
        p["info"]["login_input"] == true
            && p["info"]["login_session"].is_string()
            && p["info"]["login_session"] != json!(session3)
            && p["desktop_edge"] == "right"
    });
    let session4 = login_peer(&m.view(), &w.id)["info"]["login_session"]
        .as_str()
        .unwrap()
        .to_owned();
    assert_ne!(session4, session1);
    assert_ne!(session4, session2);
    assert_ne!(session4, session3);
    assert!(m.input(0, 639., 220., 12., 0., 0, false));
    let enter = w.event("native_enter");
    assert_eq!(enter["login"], true);
    assert_eq!(enter["login_generation"], gen + 2);
    assert_eq!(
        w.engine
            .command(json!({"op":"native_confirm","token":enter["token"]}))
            .unwrap()["ok"],
        true
    );
    m.wait("second lock login confirmed", |_| {
        m.engine.state.lock().router.pending.is_none()
    });
}

#[test]
fn windows_login_boot_host_sequence_enters_login_receiver_without_desktop_handshake() {
    use screenweave::model::Candidate;
    let m = Desk::new("macOS", 1);
    let mut w = Desk::new("Windows", 1);
    assert_eq!(w.view()["agent_local"], true);
    m.pair(&w);
    m.play();
    m.live(1);
    w.live(1);
    w.cmd(json!({"op":"receiver_ready","enabled":true,"native_ack":true}));
    m.wait("normal input ready", |_| {
        m.engine.state.lock().can_input(&w.id)
    });
    let old_conn = m.engine.state.lock().links[&w.id].conn.stable_id();
    let screens = m.view()["layout"]["screens"].clone();
    let epoch = m.view()["layout"]["epoch"].clone();
    // Boot/login-screen core: own profile and identity, no desktop receiver
    // handshake, and never a local Agent port even though agent_local is saved.
    w.config.login_host = true;
    w.config.receiver_ready = Some(false);
    let w = w.restart();
    assert_eq!(w.view()["agent_local"], false);
    assert_eq!(w.view()["receiver_ready"], false);
    m.engine.state.lock().discovered(Candidate {
        id: w.id.clone(),
        name: "boot login host".into(),
        os: "Windows".into(),
        addr: w.addr.parse().unwrap(),
    });
    m.wait("Mac reconnected to boot host", |_| {
        let s = m.engine.state.lock();
        s.links
            .get(&w.id)
            .is_some_and(|p| p.conn.stable_id() != old_conn && p.active)
    });
    m.live(1);
    w.live(1);
    m.wait("boot desk restored", |v| {
        v["layout"]["epoch"] == epoch && v["layout"]["screens"] == screens
    });
    w.wait("boot host same desk", |v| v["layout"]["epoch"] == epoch);
    m.drain();
    w.drain();

    // The --console host order: windows_login, windows_login_ready, lock.
    w.cmd(json!({"op":"windows_login","enabled":true}));
    {
        let s = w.engine.state.lock();
        assert!(s.login_enabled && !s.login_ready);
        assert!(!s.receiver_ready && s.login_session.is_empty());
        assert!(!s.windows_login_receiver());
    }
    w.cmd(json!({"op":"windows_login_ready","enabled":true}));
    {
        let s = w.engine.state.lock();
        assert!(s.login_enabled && s.login_ready);
        assert!(!s.receiver_ready, "unlocked flags are only recorded");
        assert!(s.login_session.is_empty());
        assert!(!s.windows_login_armed() && !s.windows_login_receiver());
    }
    let v = w.view();
    assert_eq!(v["login_input"], false);
    assert_eq!(v["session_locked"], false);
    assert_eq!(v["agent_local"], false);
    assert!(login_peer(&m.view(), &w.id)["info"]["login_input"].is_null());

    w.cmd(json!({"op":"windows_session","locked":true}));
    let v = w.view();
    assert_eq!(v["session_locked"], true);
    assert_eq!(v["login_input"], true);
    assert_eq!(v["status"], "登录界面 · 允许 Mac 键鼠");
    {
        let s = w.engine.state.lock();
        assert!(s.receiver_ready && s.login_session.len() == 32);
        assert!(s.windows_login_armed() && s.windows_login_receiver());
        assert!(!s.login_receiver());
        assert!(s.info().login_input);
        assert!(!s.info().control);
    }
    m.wait("boot login advertised", |v| {
        let p = login_peer(v, &w.id);
        p["info"]["login_input"] == true
            && p["info"]["login_session"].is_string()
            && p["desktop_edge"] == "right"
            && p["detail"] == "登录界面 · 可穿屏"
    });
    assert_eq!(m.view()["login_input"], false);
    assert_eq!(m.view()["can_capture"], true);
    w.drain();
    assert!(m.input(0, 639., 220., 12., 0., 0, false));
    let release = w.event("release");
    assert_eq!(release["login"], true);
    let enter = w.event("native_enter");
    assert_eq!(enter["login"], true);
    assert_eq!(enter["paired_pointer"], false);
    assert_eq!(enter["pointer"], true);
    assert!(enter["x"].is_number() && enter["y"].is_number());
    let token = enter["token"].clone();
    assert_eq!(
        w.engine
            .command(json!({"op":"native_probe","token":token}))
            .unwrap()["ok"],
        true
    );
    assert_eq!(
        w.engine
            .command(json!({"op":"native_confirm","token":token}))
            .unwrap()["ok"],
        true
    );
    m.wait("boot login confirmed", |_| {
        m.engine.state.lock().router.pending.is_none()
    });
    assert_eq!(m.view()["remote"], true);
    // PIN digits, Enter, Backspace and right-click/wheel all reach the host.
    for (code, down) in [
        (30, true),
        (30, false),
        (31, true),
        (31, false),
        (42, true),
        (42, false),
        (40, true),
        (40, false),
    ] {
        assert!(m.input(3, 0., 0., 0., 0., code, down));
        let k = w.event("input");
        assert_eq!(k["action"], "key");
        assert_eq!(k["code"], code);
        assert_eq!(k["down"], down);
        assert_eq!(k["login"], true);
        assert_eq!(k["adapt"], false);
    }
    for code in [2, 3] {
        assert!(m.input(1, 0., 0., 0., 0., code, true));
        let b = w.event("input");
        assert_eq!(b["action"], "button");
        assert_eq!(b["code"], code);
        assert_eq!(b["down"], true);
        assert_eq!(b["login"], true);
        assert!(m.input(1, 0., 0., 0., 0., code, false));
        let b = w.event("input");
        assert_eq!(b["action"], "button");
        assert_eq!(b["down"], false);
        assert_eq!(b["login"], true);
    }
    assert!(m.input(2, 0., 0., 0., -60., 0, false));
    let sc = w.event("input");
    assert_eq!(sc["action"], "scroll");
    assert_eq!(sc["dx"], 0.0);
    assert_eq!(sc["dy"], -60.0);
    assert_eq!(sc["login"], true);

    // Sign-in ends the login session; the retained flags open the next one
    // (for example after sign-out) at the very next lock.
    w.cmd(json!({"op":"windows_session","locked":false}));
    {
        let s = w.engine.state.lock();
        assert!(s.login_enabled && s.login_ready);
        assert!(!s.receiver_ready && s.login_session.is_empty());
        assert!(!s.windows_login_receiver());
    }
    m.wait("boot host unlocked", |v| {
        v["remote"] == false && login_peer(v, &w.id)["info"]["locked"] == false
    });
    w.drain();
    m.drain();
    let gen = w.view()["login_generation"].as_u64().unwrap();
    w.cmd(json!({"op":"windows_session","locked":true}));
    assert_eq!(w.view()["login_input"], true);
    assert_eq!(w.view()["login_generation"].as_u64().unwrap(), gen + 1);
    m.wait("second boot lock enters login immediately", |v| {
        let p = login_peer(v, &w.id);
        p["info"]["login_input"] == true
            && p["info"]["login_session"].is_string()
            && p["desktop_edge"] == "right"
    });
    assert!(m.input(0, 639., 220., 12., 0., 0, false));
    let enter = w.event("native_enter");
    assert_eq!(enter["login"], true);
    assert_eq!(enter["login_generation"], gen + 1);
    assert_eq!(
        w.engine
            .command(json!({"op":"native_confirm","token":enter["token"]}))
            .unwrap()["ok"],
        true
    );
    m.wait("second boot login confirmed", |_| {
        m.engine.state.lock().router.pending.is_none()
    });
}
