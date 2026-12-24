//! Per-launch loopback endpoint for a local stdio MCP adapter. Only enabled on desktop.
//! Deliberately exposes three read/click operations, never the FFI command bus.
use crate::{model::token, network::Shared, state::State};
use anyhow::{ensure, Context, Result};
use serde_json::{json, Value};
use std::{fs, io::Write, net::Ipv4Addr, path::PathBuf, sync::Arc, time::Duration};
use tokio::{
    io::{AsyncBufReadExt, AsyncReadExt, AsyncWriteExt, BufReader},
    net::{TcpListener, TcpStream},
    sync::{oneshot, Semaphore},
    time::{sleep, timeout},
};

pub struct LocalPort {
    path: PathBuf,
    _stop: oneshot::Sender<()>,
    ticket: String,
}
impl Drop for LocalPort {
    fn drop(&mut self) {
        let _ = fs::remove_file(&self.path);
    }
}
impl State {
    pub fn enable_agent_port(&mut self, enable: bool) -> Result<()> {
        ensure!(self.os != "Android", "仅桌面端支持外部 Agent");
        if enable && self.agent_port.is_none() {
            let listener = std::net::TcpListener::bind((Ipv4Addr::LOCALHOST, 0))?;
            listener.set_nonblocking(true)?;
            let listener = TcpListener::from_std(listener)?;
            let port = listener.local_addr()?.port();
            let ticket = token();
            let path = self.dir.join("agent-session.json");
            let temp = self.dir.join(format!("agent-{}.tmp", token()));
            let mut opts = fs::OpenOptions::new();
            opts.write(true).create_new(true);
            #[cfg(unix)]
            {
                use std::os::unix::fs::OpenOptionsExt;
                opts.mode(0o600);
            }
            let publish = || -> Result<()> {
                let mut f = opts.open(&temp)?;
                f.write_all(&serde_json::to_vec(&json!({"ticket":ticket,"port":port}))?)?;
                drop(f);
                fs::rename(&temp, &path)?;
                Ok(())
            };
            if let Err(e) = publish() {
                let _ = fs::remove_file(temp);
                return Err(e);
            }
            let (stop, mut shutdown) = oneshot::channel();
            self.agent_port = Some(LocalPort {
                path,
                ticket,
                _stop: stop,
            });
            let weak = self.handle.clone();
            tokio::spawn(async move {
                let permits = Arc::new(Semaphore::new(4));
                loop {
                    tokio::select! {
                        _=&mut shutdown=>break,
                        result=listener.accept()=>{
                            let Ok((stream,addr))=result else{break};
                            if !addr.ip().is_loopback(){continue}
                            let Ok(permit)=permits.clone().try_acquire_owned() else{continue};
                            let Some(state)=weak.upgrade() else{break};
                            tokio::spawn(async move {
                                let _permit=permit;
                                let _=timeout(Duration::from_secs(10),serve(state,stream)).await;
                            });
                        }
                    }
                }
            });
        }
        if !enable {
            self.agent_port = None;
            self.assistant.clear();
        }
        self.saved.agent_local = enable;
        self.persist();
        Ok(())
    }
}
async fn serve(state: Shared, mut io: TcpStream) -> Result<()> {
    let mut line = String::new();
    timeout(
        Duration::from_secs(2),
        BufReader::new(&mut io).take(4097).read_line(&mut line),
    )
    .await??;
    ensure!(line.len() <= 4096 && line.ends_with('\n'), "请求无效");
    let v: Value = serde_json::from_str(&line)?;
    let ticket = v["ticket"].as_str().context("未启用")?;
    let authorized = |s: &State| {
        !s.closed
            && !s.local_stop()
            && !s.screen_off
            && s.agent_port.as_ref().is_some_and(|p| p.ticket == ticket)
    };
    ensure!(authorized(&state.lock()), "接口不可用");
    let call = async {
        match v["action"].as_str() {
            // Local support check. Never expose it as an agent command to a peer.
            Some("input_health") => {
                let s = state.lock();
                ensure!(authorized(&s), "接口已关闭");
                Ok(json!({"ok":true, "active":s.ready(), "source":s.source(),
                    "locked":s.router.cursor_locked, "remote":s.router.remote(&s),
                    "input":s.input_health, "disconnects":s.dropped_links,
                    "heartbeat_timeouts":s.lost_heartbeats, "last_link":s.last_link_status(),
                    "receiver_ready":s.receiver_ready && !s.screen_off, "resumes":s.resumes}))
            }
            Some("screens") => {
                let s = state.lock();
                ensure!(authorized(&s), "接口已关闭");
                let mut rows = vec![];
                for (id, p) in &s.links {
                    let Ok(i) = s.agent_target(id) else { continue };
                    for d in &i.displays {
                        rows.push(json!({"id":id,"name":p.dev.name,"os":p.dev.os,"panel":d.id,"display":d.name}));
                    }
                }
                Ok::<_, anyhow::Error>(json!({"ok":true,"screens":rows}))
            }
            Some("find" | "click") => {
                let request = {
                    let mut s = state.lock();
                    ensure!(authorized(&s), "接口不可用");
                    s.run_agent(&v, true)?["request"]
                        .as_str()
                        .unwrap()
                        .to_string()
                };
                loop {
                    sleep(Duration::from_millis(35)).await;
                    let s = state.lock();
                    ensure!(authorized(&s), "接口已关闭");
                    let response = s.agent_result(&request)?;
                    if response["pending"] == false {
                        break Ok(response["result"].clone());
                    }
                }
            }
            _ => anyhow::bail!("不支持此操作"),
        }
    };
    let answer = call
        .await
        .unwrap_or_else(|e| json!({"ok":false,"note":e.to_string()}));
    io.write_all(&serde_json::to_vec(&answer)?).await?;
    io.shutdown().await?;
    Ok(())
}
