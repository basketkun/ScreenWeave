//! The OS owns the paired RFCOMM channel. A one-shot, loopback-only stream
//! carries length-prefixed QUIC packets to it. The native apps only copy
//! bytes. Certificate checks, comparison, consent and leases stay in one place.
use crate::{
    model::token,
    network::{self, Shared},
    state::State,
};
use anyhow::{ensure, Context, Result};
use quinn::Endpoint;
use serde_json::{json, Value};
use std::{
    net::{Ipv4Addr, SocketAddr},
    time::Duration,
};
use tokio::{
    io::{AsyncReadExt, AsyncWriteExt},
    net::{TcpListener, TcpStream, UdpSocket},
    sync::oneshot,
    time::timeout,
};

const MAX_PACKET: usize = 4096;
pub struct Bridge {
    pub addr: SocketAddr,
    pub ready: bool,
    instance: String,
    // Dropping the sender cancels both halves, including blocked reads.
    _stop: oneshot::Sender<()>,
}
impl State {
    pub(crate) fn bluetooth_peer(&self, addr: SocketAddr) -> bool {
        self.bridge
            .as_ref()
            .is_some_and(|b| b.ready && b.addr == addr)
    }
    pub(crate) fn close_bridge(&mut self, instance: Option<&str>) {
        let Some(b) = &self.bridge else { return };
        if instance.is_some_and(|id| id != b.instance) {
            return;
        }
        let addr = b.addr;
        self.bridge = None;
        let links: Vec<_> = self
            .links
            .iter()
            .filter(|(_, p)| p.bluetooth && p.conn.remote_address() == addr)
            .map(|(id, p)| (id.clone(), p.conn.stable_id()))
            .collect();
        for (id, num) in links {
            self.disconnected(&id, num, "蓝牙链路已关闭");
        }
        self.events.changed();
    }
}

pub fn open(state: Shared, ep: Endpoint, dial: bool) -> Result<Value> {
    let bind = (Ipv4Addr::LOCALHOST, 0);
    let tcp = std::net::TcpListener::bind(bind)?;
    tcp.set_nonblocking(true)?;
    let listener = TcpListener::from_std(tcp)?;
    let port = listener.local_addr()?.port();
    let udp = std::net::UdpSocket::bind(bind)?;
    let addr = udp.local_addr()?;
    let mut s = state.lock();
    ensure!(
        s.pairing && !s.closed && !s.screen_off && !s.suspended,
        "请先打开添加设备"
    );
    ensure!(s.bridge.is_none(), "蓝牙直连正在使用，请先断开");
    ensure!(
        s.addr.ip().is_unspecified() || s.addr.ip().is_loopback(),
        "当前网络绑定不支持蓝牙直连"
    );
    udp.connect((Ipv4Addr::LOCALHOST, s.addr.port()))?;
    udp.set_nonblocking(true)?;
    let udp = UdpSocket::from_std(udp)?;
    let (stop, stopped) = oneshot::channel();
    let instance = token();
    let secret = token();
    let reply = json!({"ok":true,"port":port,"ticket":secret,"instance":instance});
    s.bridge = Some(Bridge {
        addr,
        ready: false,
        instance: instance.clone(),
        _stop: stop,
    });
    s.events.changed();
    drop(s);
    tokio::spawn(async move {
        let relay = async {
            let stream =
                timeout(Duration::from_secs(10), authenticate(listener, &secret)).await??;
            {
                let mut s = state.lock();
                let bridge = s
                    .bridge
                    .as_mut()
                    .filter(|b| b.instance == instance)
                    .context("蓝牙连接已取消")?;
                bridge.ready = true;
                s.events.changed();
            }
            if dial {
                network::dial(state.clone(), ep, addr, None, true)?;
            }
            forward(stream, udp).await
        };
        tokio::select! {_ = stopped=>return, _ = relay=>{}}
        let mut s = state.lock();
        s.close_bridge(Some(&instance));
    });
    Ok(reply)
}
async fn authenticate(listener: TcpListener, secret: &str) -> Result<TcpStream> {
    loop {
        let (mut stream, from) = listener.accept().await?;
        if !from.ip().is_loopback() {
            continue;
        }
        let mut ticket = [0u8; 32];
        if matches!(
            timeout(Duration::from_millis(800), stream.read_exact(&mut ticket)).await,
            Ok(Ok(_))
        ) && ticket == secret.as_bytes()
        {
            stream.set_nodelay(true)?;
            return Ok(stream);
        }
    }
}
async fn forward(mut tcp: TcpStream, udp: UdpSocket) -> Result<()> {
    let (mut reader, mut writer) = tcp.split();
    let from_radio = async {
        let mut data = [0u8; MAX_PACKET];
        loop {
            let n = reader.read_u16().await? as usize;
            ensure!((1..=MAX_PACKET).contains(&n), "蓝牙数据包大小不正确");
            reader.read_exact(&mut data[..n]).await?;
            udp.send(&data[..n]).await?;
        }
        #[allow(unreachable_code)]
        Ok::<(), anyhow::Error>(())
    };
    let to_radio = async {
        let mut frame = [0u8; MAX_PACKET + 3];
        loop {
            let n = udp.recv(&mut frame[2..]).await?;
            ensure!((1..=MAX_PACKET).contains(&n), "蓝牙数据包大小不正确");
            frame[..2].copy_from_slice(&(n as u16).to_be_bytes());
            writer.write_all(&frame[..n + 2]).await?;
        }
        #[allow(unreachable_code)]
        Ok::<(), anyhow::Error>(())
    };
    tokio::select! {r=from_radio=>r,r=to_radio=>r}
}
