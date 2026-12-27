//! Small ordered QUIC control stream, latest-only pointer datagrams and
//! independently backpressured, low-priority streams for large transfers.
use crate::{
    model::*,
    security::{self, local_addr},
    state::State,
    transfer,
};
use anyhow::{ensure, Context, Result};
use mdns_sd::{ServiceDaemon, ServiceEvent, ServiceInfo};
use parking_lot::Mutex;
use quinn::{Connection, Endpoint, RecvStream, SendStream};
use std::{
    collections::HashMap,
    net::{IpAddr, SocketAddr},
    sync::Arc,
    time::{Duration, Instant},
};
use tokio::{sync::mpsc, time::timeout};

pub type Shared = Arc<Mutex<State>>;
const SERVICE: &str = "_swdesk._udp.local.";
const CONNECT: Duration = Duration::from_secs(5);
const CONTROL_LIMIT: usize = 1024 * 1024;
pub fn local_addresses(bind: SocketAddr) -> Vec<String> {
    if !bind.ip().is_unspecified() {
        return vec![bind.to_string()];
    }
    let mut ips: Vec<_> = if_addrs::get_if_addrs()
        .unwrap_or_default()
        .into_iter()
        .filter(|i| !i.is_loopback())
        .map(|i| SocketAddr::new(i.ip(), bind.port()))
        .filter(|a| local_addr(*a))
        .map(|a| a.to_string())
        .collect();
    ips.sort();
    ips.dedup();
    ips
}
pub struct Discovery {
    daemon: ServiceDaemon,
    fullname: String,
}
impl Drop for Discovery {
    fn drop(&mut self) {
        let _ = self.daemon.unregister(&self.fullname);
        let _ = self.daemon.shutdown();
    }
}
pub fn discover(state: Shared) -> Result<Discovery> {
    let daemon = ServiceDaemon::new()?;
    let (name, os, id, port) = {
        let s = state.lock();
        (
            s.saved.name.clone(),
            s.os.clone(),
            s.me.clone(),
            s.addr.port(),
        )
    };
    let key = format!("sw-{}", &id[..16]);
    let host = format!("{key}.local.");
    let props = HashMap::from([
        ("id".to_string(), id.clone()),
        ("name".to_string(), name),
        ("os".to_string(), os),
    ]);
    let info = ServiceInfo::new(SERVICE, &key, &host, "", port, props)?.enable_addr_auto();
    let fullname = info.get_fullname().to_owned();
    daemon.register(info)?;
    let rx = daemon.browse(SERVICE)?;
    tokio::spawn(async move {
        let mut records = HashMap::<String, String>::new();
        while let Ok(evt) = rx.recv_async().await {
            let mut s = state.lock();
            if s.closed {
                break;
            }
            match evt {
                ServiceEvent::ServiceResolved(v) => {
                    let Some(peer) = v
                        .get_property_val_str("id")
                        .filter(|i| valid_id(i) && *i != id)
                    else {
                        continue;
                    };
                    let name = clean_name(v.get_property_val_str("name").unwrap_or("附近设备"));
                    let os = clean_name(v.get_property_val_str("os").unwrap_or("其他"));
                    let addrs = v.get_addresses_v4();
                    let known = s.saved.trusted.get(peer).map(|d| d.addr.ip());
                    let addr = addrs
                        .into_iter()
                        .map(|ip| SocketAddr::new(IpAddr::V4(ip), v.get_port()))
                        .filter(|a| local_addr(*a) && !a.ip().is_loopback())
                        // A desktop can announce VPN, virtual switch and LAN addresses
                        // together. Prefer the last authenticated IP when still offered.
                        .min_by_key(|a| (Some(a.ip()) != known, a.ip()));
                    if let Some(addr) = addr {
                        if s.nearby.len() >= 64 && !s.nearby.contains_key(peer) {
                            continue;
                        }
                        records.insert(v.get_fullname().to_string(), peer.into());
                        s.discovered(Candidate {
                            id: peer.into(),
                            name,
                            os,
                            addr,
                        });
                    }
                }
                ServiceEvent::ServiceRemoved(_, key) => {
                    if let Some(peer) = records.remove(&key) {
                        s.nearby.remove(&peer);
                        s.events.changed()
                    }
                }
                _ => {}
            }
        }
    });
    Ok(Discovery { daemon, fullname })
}
async fn write_frame(tx: &mut SendStream, v: &Message) -> Result<()> {
    let bytes = serde_json::to_vec(v)?;
    ensure!(bytes.len() <= CONTROL_LIMIT, "控制消息过大");
    tx.write_all(&(bytes.len() as u32).to_be_bytes()).await?;
    tx.write_all(&bytes).await?;
    Ok(())
}
async fn read_frame(rx: &mut RecvStream, max: usize) -> Result<Message> {
    let mut buf = [0; 4];
    rx.read_exact(&mut buf).await?;
    let len = u32::from_be_bytes(buf) as usize;
    ensure!((2..=max).contains(&len), "控制帧长度错误");
    let mut bytes = vec![0; len];
    rx.read_exact(&mut bytes).await?;
    Ok(serde_json::from_slice(&bytes)?)
}
async fn hello(
    conn: &Connection,
    out: bool,
    local: Hello,
) -> Result<(SendStream, RecvStream, Hello)> {
    let (mut tx, mut rx) = if out {
        conn.open_bi().await?
    } else {
        conn.accept_bi().await?
    };
    tx.set_priority(100)?;
    write_frame(&mut tx, &Message::Hello(local)).await?;
    let Message::Hello(h) = read_frame(&mut rx, 2048).await? else {
        anyhow::bail!("协议不匹配")
    };
    ensure!(h.version == 1, "需要升级对端应用");
    Ok((tx, rx, h))
}
fn add_link(
    state: &Shared,
    conn: &Connection,
    id: &str,
    code: String,
    hello: (Hello, bool),
    out: bool,
    explicit: bool,
) -> Result<mpsc::Receiver<Message>> {
    let mut s = state.lock();
    let (h, requested) = hello;
    ensure!(!s.closed && !s.suspended && s.me != id, "本机不可连接");
    let known = s.saved.trusted.contains_key(id);
    let bluetooth = s.bluetooth_peer(conn.remote_address());
    ensure!(!s.guest(id), "已有临时连接，请先结束该连接");
    ensure!(
        known || requested == s.pair_temporary,
        "配对方式已更改，需重新连接"
    );
    if requested && h.temporary.is_none() {
        s.notify("对端版本不支持临时配对，请先升级对端");
        anyhow::bail!("对端不支持临时配对");
    }
    let temporary = requested || h.temporary == Some(true);
    if temporary && (known || h.remembered) {
        s.notify("已有长期配对，无法直接转为临时连接");
        anyhow::bail!("已有长期配对");
    }
    ensure!(
        known || (!s.screen_off && (s.pairing || explicit)),
        "请先在对方打开添加设备"
    );
    ensure!(
        s.links.len() < 40 && (known || s.links.values().filter(|p| !p.active).count() < 6),
        "待配对设备数量达到上限"
    );
    let preferred = (s.me.as_str() < id) == out;
    if let Some(p) = s.links.get(id) {
        // Resolve simultaneous reconnects by the same certificate ordering at both
        // ends. Never replace a pending user-approved comparison code.
        ensure!(
            (!p.bluetooth && bluetooth && known)
                || (bluetooth == p.bluetooth
                    && !p.preferred
                    && preferred
                    && (known || !p.active && !p.approved)),
            "此设备已连接"
        );
        let old = p.conn.stable_id();
        s.disconnected(id, old, "连接已替换");
    }
    let (sender, queue) = mpsc::channel(512);
    let link = Link {
        #[cfg(not(target_os = "android"))]
        file_menu_nonce: token(),
        conn: conn.clone(),
        bluetooth,
        temporary,
        expires: None,
        out: sender,
        dev: Device {
            name: clean_name(&h.name),
            os: clean_name(&h.os),
            addr: conn.remote_address(),
        },
        code,
        quick: h.quick,
        exchange: None,
        preferred,
        outbound: out,
        approved: known,
        accepted: false,
        active: false,
        info: None,
        ack: String::new(),
        remote_lead: String::new(),
        opened: Instant::now(),
        alive: Instant::now(),
    };
    if known {
        link.send(Message::Approve {
            lead: s.saved.layout.lead.clone(),
        });
    }
    s.links.insert(id.into(), link);
    s.events.changed();
    Ok(queue)
}
fn process(state: &Shared, id: &str, num: usize, m: Message, datagram: bool) -> Result<()> {
    let mut s = state.lock();
    ensure!(
        s.links.get(id).is_some_and(|p| p.conn.stable_id() == num),
        "连接已更改"
    );
    if datagram && !matches!(&m,Message::Input{event,..}if event.action=="move") {
        return Ok(());
    }
    s.on_control(id, m)
}
async fn session(
    state: Shared,
    conn: Connection,
    out: bool,
    expect: Option<String>,
    explicit: bool,
) -> Result<()> {
    let (id, code) = security::remote(&conn)?;
    if let Some(expected) = expect {
        ensure!(id == expected, "对端身份已变化，请重新确认")
    }
    let num = conn.stable_id();
    let local = {
        let s = state.lock();
        Hello {
            version: 1,
            temporary: Some(s.pair_temporary && !s.saved.trusted.contains_key(&id)),
            remembered: s.saved.trusted.contains_key(&id),
            quick: true,
            name: s.saved.name.clone(),
            os: s.os.clone(),
        }
    };
    let requested = local.temporary.unwrap_or(false);
    let (mut tx, mut rx, h) = timeout(CONNECT, hello(&conn, out, local)).await??;
    let mut queue = add_link(&state, &conn, &id, code, (h, requested), out, explicit)?;
    // Keep the ordered reader running independently. Cancelling read_exact
    // mid-frame on arrival of a pointer datagram would corrupt framing.
    let write_loop = async {
        while let Some(m) = queue.recv().await {
            write_frame(&mut tx, &m).await?
        }
        Ok::<_, anyhow::Error>(())
    };
    let read_loop = async {
        loop {
            let active = state.lock().links.get(&id).is_some_and(|p| p.active);
            let m = read_frame(&mut rx, if active { CONTROL_LIMIT } else { 2048 }).await?;
            process(&state, &id, num, m, false)?;
        }
        #[allow(unreachable_code)]
        Ok::<_, anyhow::Error>(())
    };
    let movement = async {
        loop {
            let d = conn.read_datagram().await?;
            if d.len() <= 1400 {
                if let Ok(m) = serde_json::from_slice(&d) {
                    process(&state, &id, num, m, true)?
                }
            }
        }
        #[allow(unreachable_code)]
        Ok::<_, anyhow::Error>(())
    };
    let bulk = async {
        loop {
            let stream = conn.accept_uni().await?;
            ensure!(
                state
                    .lock()
                    .links
                    .get(&id)
                    .is_some_and(|p| p.active && p.conn.stable_id() == num),
                "未授权传输"
            );
            transfer::receive_stream(state.clone(), id.clone(), num, stream);
        }
        #[allow(unreachable_code)]
        Ok::<_, anyhow::Error>(())
    };
    let result = tokio::select! {r=write_loop=>r,r=read_loop=>r,r=movement=>r,r=bulk=>r};
    {
        let mut s = state.lock();
        let reason = match conn.close_reason() {
            Some(quinn::ConnectionError::ApplicationClosed(_)) => "对方关闭连接",
            Some(quinn::ConnectionError::TimedOut) => "网络超时",
            Some(quinn::ConnectionError::LocallyClosed) => "本机关闭连接",
            Some(_) => "网络连接关闭",
            None => "数据流中断",
        };
        s.disconnected(&id, num, reason);
    }
    result
}
pub fn dial(
    state: Shared,
    ep: Endpoint,
    addr: SocketAddr,
    expected: Option<String>,
    explicit: bool,
) -> Result<()> {
    ensure!(local_addr(addr), "仅支持局域网 IPv4 地址");
    {
        let mut s = state.lock();
        ensure!(addr != s.addr && !s.closed, "无法连接本机");
        if !s.dialing.insert(addr) {
            return Ok(());
        }
    }
    tokio::spawn(async move {
        let r = async {
            let c = timeout(CONNECT, ep.connect(addr, "screenweave.local")?).await??;
            state.lock().dialing.remove(&addr);
            session(state.clone(), c, true, expected, explicit).await
        }
        .await;
        let mut s = state.lock();
        s.dialing.remove(&addr);
        if r.is_err() && explicit && !s.closed && !s.links.values().any(|p| p.dev.addr == addr) {
            s.notify("连接已结束。请核对地址，并在两端打开「添加设备」")
        }
    });
    Ok(())
}
// Reuse the existing mDNS daemon. Android's system NSD service can deliver
// this even when the app's own QUIC reader is no longer being scheduled.
// No peer name, address to dial, key or input is read from a discovery record.
fn announce_wake(daemon: &ServiceDaemon, port: u16, marker: &str) -> Result<()> {
    ensure!(valid_wake_hint(marker), "无效的息屏重连标记");
    let instance = format!("sw-{}-{}", marker, &token()[..8]);
    let mut service = ServiceInfo::new(
        "_swwake._udp.local.",
        &instance,
        &format!("{instance}.local."),
        "",
        port,
        None,
    )?
    .enable_addr_auto();
    // A fresh random instance has no stable name to defend. Do not add
    // probing delay to an edge gesture.
    service.set_requires_probe(false);
    let name = service.get_fullname().to_owned();
    daemon.register(service)?;
    let daemon = daemon.clone();
    tokio::spawn(async move {
        tokio::time::sleep(Duration::from_secs(3)).await;
        let _ = daemon.unregister(&name);
    });
    Ok(())
}
pub fn start(state: Shared, ep: Endpoint, discovery: Option<&Discovery>) {
    let publisher = discovery.map(|d| d.daemon.clone());
    let listener = ep.clone();
    let s = state.clone();
    let permits = Arc::new(tokio::sync::Semaphore::new(48));
    tokio::spawn(async move {
        while let Some(incoming) = listener.accept().await {
            if !local_addr(incoming.remote_address()) || s.lock().closed {
                incoming.refuse();
                continue;
            }
            let Ok(permit) = permits.clone().try_acquire_owned() else {
                incoming.refuse();
                continue;
            };
            let state = s.clone();
            tokio::spawn(async move {
                let _permit = permit;
                if let Ok(Ok(c)) = timeout(CONNECT, incoming).await {
                    let _ = session(state, c, false, None, false).await;
                }
            });
        }
    });
    tokio::spawn(async move {
        let mut tick = tokio::time::interval(Duration::from_millis(160));
        tick.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Skip);
        loop {
            tick.tick().await;
            let (todo, hint, port) = {
                let mut s = state.lock();
                if s.closed {
                    break;
                }
                (s.ticks(), s.poll_wake_attempt(), s.addr.port())
            };
            if let (Some(daemon), Some(marker)) = (&publisher, hint) {
                let _ = announce_wake(daemon, port, &marker);
            }
            for (addr, id) in todo {
                let _ = dial(state.clone(), ep.clone(), addr, Some(id), false);
            }
        }
    });
}
pub fn parse_addr(s: &str) -> Result<SocketAddr> {
    let s = s.trim();
    let parsed = if s.contains(':') {
        s.parse().context("地址格式应为 192.168.1.2:48371")?
    } else {
        SocketAddr::new(s.parse().context("请输入局域网 IPv4 地址")?, security::PORT)
    };
    ensure!(local_addr(parsed), "只能连接局域网地址");
    Ok(parsed)
}
