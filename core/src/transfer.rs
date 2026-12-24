//! The receiver pulls a short-lived, session-bound manifest. File contents
//! never go on the control stream or travel via the layout coordinator.
#[cfg(target_os = "android")]
pub(crate) mod android;
#[cfg(not(target_os = "android"))]
mod desktop;
mod folder;
mod localsend;
use crate::{clip, model::*, network::Shared, state::State};
use anyhow::{bail, ensure, Context, Result};
use serde_json::{json, Value};
use sha2::{Digest, Sha256};
use std::sync::Arc;
use std::{
    collections::HashMap,
    fs,
    path::{Path, PathBuf},
    time::{Duration, Instant, SystemTime},
};
use tokio::{
    io::{AsyncReadExt, AsyncWriteExt},
    sync::mpsc,
};
const MAX_IMAGE: u64 = 32 * 1024 * 1024;
const MAX_ITEMS: usize = 128;
const HEADER: usize = 32;
const CHUNK: usize = 64 * 1024;
const MAX_DESCRIPTOR: usize = 8192;

#[derive(Clone)]
pub struct Local {
    pub path: PathBuf,
    pub mtime: SystemTime,
    tree: Arc<[folder::Entry]>,
}
/// Stat the selected files once, away from the input lock. The sender
/// checks the same size and modification date again just before streaming.
pub struct PreparedFiles {
    #[cfg(target_os = "android")]
    documents: Option<Arc<android::Documents>>,
    items: Vec<Item>,
    local: Vec<Local>,
}
impl PreparedFiles {
    pub(crate) fn read(paths: Vec<PathBuf>) -> Result<Self> {
        ensure!(
            (1..=MAX_ITEMS).contains(&paths.len()),
            "请一次选择 1 至 128 个文件或文件夹"
        );
        let mut items = vec![];
        let mut local = vec![];
        for path in paths {
            let meta = fs::symlink_metadata(&path).context("来源文件不可读")?;
            ensure!(
                path.is_absolute() && folder::regular(&meta),
                "不能发送链接、重解析点或特殊文件"
            );
            let name = path
                .file_name()
                .and_then(|n| n.to_str())
                .context("文件名无效")?
                .to_owned();
            ensure!(safe_name(&name), "文件名不适合跨平台传输");
            items.push(Item {
                name,
                size: if meta.is_dir() { 0 } else { meta.len() },
                folder: meta.is_dir().then(Folder::default),
            });
            local.push(Local {
                path,
                mtime: meta.modified()?,
                tree: Arc::default(),
            });
        }
        // A picker can return the same item twice or both a folder and
        // a descendant. Keep the first occurrence of each outermost root.
        // Compare actual paths, so equal names in different folders survive.
        if local.len() > 1 {
            let paths = local
                .iter()
                .map(|src| fs::canonicalize(&src.path))
                .collect::<std::io::Result<Vec<_>>>()?;
            let keep = |i: usize| {
                !paths.iter().enumerate().any(|(j, parent)| {
                    if paths[i] == *parent {
                        j < i
                    } else {
                        paths[i].starts_with(parent)
                    }
                })
            };
            (items, local) = items
                .into_iter()
                .zip(local)
                .enumerate()
                .filter_map(|(i, pair)| keep(i).then_some(pair))
                .unzip();
        }
        Ok(Self {
            items,
            local,
            #[cfg(target_os = "android")]
            documents: None,
        })
    }
}
#[derive(Clone)]
pub struct Job {
    #[cfg(target_os = "android")]
    documents: Option<Arc<android::Documents>>,
    offer: Offer,
    // Set once from the authenticated peer's capabilities, never from a
    // received file name or the type of device selected in the UI.
    descriptors: bool,
    peer: Id,
    epoch: String,
    local: Vec<Local>,
    dest: Option<PathBuf>,
    created: Instant,
    started: bool,
    // A local, one-use decision. A sender-supplied transfer id cannot
    // authorize a later job while the receiving volume is being checked.
    auto_ticket: Option<String>,
    preparing: Option<Arc<()>>,
    stream: bool,
    bytes: u64,
    total: u64,
    last_update: Instant,
    clipboard_stamp: Option<u64>,
}
#[derive(Default)]
pub struct Transfers {
    outgoing: HashMap<String, Job>,
    incoming: HashMap<String, Job>,
}
impl Transfers {
    pub fn invalidate(&mut self) {
        self.outgoing.clear();
        self.incoming.clear();
    }
    pub fn forget(&mut self, id: &str) {
        self.incoming.retain(|_, j| j.peer != id);
        self.outgoing.retain(|_, j| j.peer != id);
    }
    pub fn summary(&self) -> Value {
        let mut rows = Vec::new();
        for (direction, jobs) in [("in", &self.incoming), ("out", &self.outgoing)] {
            for j in jobs.values() {
                rows.push(json!({"id":j.offer.id,"peer":j.peer,"direction":direction,"type":j.offer.kind,"name":j.offer.items[0].name,
                "preparing":j.preparing.is_some(),"auto_accepting":j.auto_ticket.is_some(),"folders":j.offer.items.iter().filter(|i| i.folder.is_some()).count(),
                "count":j.offer.items.len(),"bytes":j.bytes,"total":j.total,"started":j.started,
                "items":if j.offer.kind=="inbox" && !j.started && j.auto_ticket.is_none() {Some(&j.offer.items)} else {None}}))
            }
        }
        Value::Array(rows)
    }
    pub fn pending(&self) -> Option<String> {
        self.incoming
            .iter()
            .find(|(_, j)| j.offer.kind == "files" && !j.started)
            .map(|(id, _)| id.clone())
    }
}
fn safe_name(name: &str) -> bool {
    use localsend::filename::{is_valid, Rules};
    // Keep room for the collision suffix, disallow direction controls in
    // confirmation cards and cover console aliases beyond the shared rules.
    if name.len() > 240
        || !is_valid(name, Rules::Universal)
        || name
            .chars()
            .any(|c| matches!(c,'\u{202a}'..='\u{202e}'|'\u{2066}'..='\u{2069}'))
    {
        return false;
    }
    let stem = name.split('.').next().unwrap_or("").trim_end();
    !matches!(
        stem.to_ascii_uppercase().as_str(),
        "CONIN$" | "CONOUT$" | "COM0" | "LPT0"
    ) && (stem.is_empty() || is_valid(stem, Rules::Universal))
}
fn validate(o: &Offer) -> Result<u64> {
    ensure!(
        o.id.len() == HEADER && o.id.bytes().all(|c| c.is_ascii_hexdigit()),
        "无效传输编号"
    );
    ensure!(
        (matches!(o.kind.as_str(), "files" | "drop" | "image") || (o.kind == "inbox" && o.manual))
            && (1..=MAX_ITEMS).contains(&o.items.len()),
        "请一次选择 1 至 128 个文件或文件夹"
    );
    let mut total = 0u64;
    let mut entries = 0;
    for i in &o.items {
        if let Some(dir) = &i.folder {
            ensure!(o.kind == "inbox" && o.manual, "请在文件传输页发送文件夹");
            entries += dir.len();
            ensure!(
                entries <= folder::ENTRY_LIMIT && (dir.files > 0 || i.size == 0),
                "文件夹清单无效或过大"
            );
        }
        ensure!(safe_name(&i.name), "文件名不适合跨平台传输");
        total = total.checked_add(i.size).context("文件大小无效")?;
    }
    if o.kind == "image" {
        ensure!(
            o.items.len() == 1 && total <= MAX_IMAGE && total > 0,
            "剪贴板图片过大或无效"
        )
    }
    Ok(total)
}
fn job(
    peer: &str,
    epoch: String,
    offer: Offer,
    local: Vec<Local>,
    folder_peer: bool,
) -> Result<Job> {
    let total = validate(&offer)?;
    Ok(Job {
        peer: peer.into(),
        epoch,
        descriptors: folder_peer && offer.kind == "inbox",
        offer,
        local,
        dest: None,
        #[cfg(target_os = "android")]
        documents: None,
        created: Instant::now(),
        started: false,
        auto_ticket: None,
        preparing: None,
        stream: false,
        bytes: 0,
        total,
        last_update: Instant::now(),
        clipboard_stamp: None,
    })
}
impl State {
    pub(crate) fn folder_peer(&self, peer: &str) -> bool {
        self.file_inbox
            && !self.guest(peer)
            && self
                .links
                .get(peer)
                .and_then(|p| p.info.as_ref())
                .is_some_and(|i| i.file_inbox && i.file_folders)
    }
    /// A single decision for the device card and the final send.
    /// The file checkbox alone does not enable clipboard synchronization.
    pub(crate) fn file_route(&self, to: &str, kind: &str) -> Result<(), &'static str> {
        if self.locked || self.screen_off {
            return Err("请先解锁本机");
        }
        if self.local_stop() || self.saved.layout.paused {
            return Err("请先恢复共享");
        }
        if !self.live(to) {
            return Err("对方离线，等待重新连接");
        }
        let i = self
            .links
            .get(to)
            .and_then(|p| p.info.as_ref())
            .ok_or("等待连接就绪")?;
        if i.locked || i.screen_off {
            return Err("请先在对方设备上亮屏并解锁");
        }
        if i.halted {
            return Err("对方已暂停共享");
        }
        if !self.authorized(to, &self.saved.layout.epoch) {
            return Err("等待主设备和两端连接就绪");
        }
        let p = &self.saved.prefs;
        match kind {
            "inbox" if self.guest(to) => Err("文件中转仅限长期配对的设备"),
            "inbox" if !i.file_inbox && self.links[to].dev.os == "Android" => {
                Err("仅支持文件直传。电脑需允许「旧版直传」，平板需允许接收文件")
            }
            "inbox" if !self.file_inbox || !i.file_inbox => {
                Err("对方暂不支持文件中转，请更新桌面端屏间")
            }
            "drop" if self.file_inbox && i.file_inbox => {
                Err("请在「文件传输」里发送，由对方确认接收")
            }
            "drop" if !p.drop && !i.drop => Err("两端都未开启「旧版直传」"),
            "drop" if !p.drop => Err("本机未开启「旧版直传」"),
            "drop" if !i.drop => Err("对方未开启「旧版直传」"),
            "files" if !p.clipboard && !i.clipboard => Err("两端都未开启「同步剪贴板」"),
            "files" if !p.clipboard => Err("本机未开启「同步剪贴板」"),
            "files" if !i.clipboard => Err("对方未开启「同步剪贴板」"),
            "files" if !p.files => Err("本机「剪贴板」未勾选「文件」"),
            "files" if !i.files => Err("对方「剪贴板」未勾选「文件」"),
            "files" | "drop" | "inbox" if self.can_share(to, kind, true) => Ok(()),
            _ => Err("当前无法传输文件"),
        }
    }

    pub fn can_share(&self, to: &str, k: &str, manual: bool) -> bool {
        !self.screen_off
            && self.authorized(to, &self.saved.layout.epoch)
            && (if k == "inbox" {
                self.file_inbox && manual && !self.locked && !self.guest(to)
            } else {
                self.saved.prefs.accepts(k, manual)
            })
            && self.links[to].info.as_ref().is_some_and(|i| {
                // A legacy direct offer cannot bypass confirmation between
                // inbox-capable desktops, even with both old flags set.
                i.allows(k, manual)
                    && (k != "drop" || (manual && !(self.file_inbox && i.file_inbox)))
            })
    }
    pub fn ask_clipboard(&self, to: &str, manual: bool) {
        let kinds: Vec<_> = ["text", "image", "files"]
            .into_iter()
            .filter(|kind| self.can_share(to, kind, manual))
            .collect();
        if !kinds.is_empty() {
            self.events.send(json!({"kind":"read_clipboard","to":to,"manual":manual,"allow":kinds,"epoch":self.saved.layout.epoch}))
        }
    }
    pub fn text(&mut self, to: &str, text: &str, manual: bool) -> Result<()> {
        ensure!(
            self.can_share(to, "text", manual),
            "两端需开启文字同步，兼容模式请使用手动发送"
        );
        ensure!(
            !text.is_empty() && text.len() <= 128 * 1024,
            "文字为空或超过 128 KiB"
        );
        if self
            .recent
            .should_send(to, clip::digest("text", text.as_bytes()), manual)
        {
            ensure!(
                self.tell(
                    to,
                    Message::Text {
                        epoch: self.saved.layout.epoch.clone(),
                        value: text.into(),
                        manual
                    }
                ),
                "对方已离线"
            );
            if manual {
                self.notify("已发送文字")
            }
        }
        Ok(())
    }
    pub(crate) fn check_offer(&self, to: &str, kind: &str, manual: bool) -> Result<()> {
        if matches!(kind, "inbox" | "drop") {
            ensure!(manual, "请在屏间中选择要发送的文件");
        }
        if matches!(kind, "drop" | "files" | "inbox") {
            self.file_route(to, kind).map_err(anyhow::Error::msg)?;
        } else {
            ensure!(
                self.can_share(to, kind, manual),
                "请确认两端均允许这类传输且主设备在线"
            );
        }
        Ok(())
    }
    pub(crate) fn offer_files(
        &mut self,
        to: &str,
        kind: &str,
        files: PreparedFiles,
        manual: bool,
    ) -> Result<String> {
        self.check_offer(to, kind, manual)?;
        #[cfg(target_os = "android")]
        let documents = files.documents;
        let (items, local) = (files.items, files.local);
        let id = token();
        let epoch = self.saved.layout.epoch.clone();
        let offer = Offer {
            id: id.clone(),
            kind: kind.into(),
            items,
            manual,
        };
        let folders = offer.items.iter().any(|i| i.folder.is_some());
        if folders {
            ensure!(kind == "inbox" && manual, "请在「文件传输」里选择文件夹");
            ensure!(
                self.folder_peer(to),
                "对方的屏间暂不支持文件夹，请更新后再发"
            );
        }
        let mut j = job(
            to,
            epoch.clone(),
            offer.clone(),
            local,
            self.folder_peer(to),
        )?;
        if kind == "files" {
            self.transfers
                .outgoing
                .retain(|_, v| v.peer != to || v.started || v.offer.kind != "files")
        }
        ensure!(self.transfers.outgoing.len() < 16, "发送队列已满");
        #[cfg(target_os = "android")]
        let folders = {
            j.documents = documents;
            folders && j.documents.is_none()
        };
        if folders {
            // Keep scanning off the UI/control threads. Dropping the job
            // (cancel, pause, disconnect or expiry) stops the traversal.
            let keep = Arc::new(());
            let alive = Arc::downgrade(&keep);
            j.preparing = Some(keep);
            let selection = PreparedFiles {
                #[cfg(target_os = "android")]
                documents: None,
                items: offer.items,
                local: std::mem::take(&mut j.local),
            };
            self.transfers.outgoing.insert(id.clone(), j);
            let handle = self.handle.clone();
            let key = id.clone();
            tokio::task::spawn_blocking(move || {
                let result = folder::scan(selection, alive);
                if let Some(h) = handle.upgrade() {
                    let mut s = h.lock();
                    if let Err(e) = s.folder_ready(&key, result) {
                        s.transfers.outgoing.remove(&key);
                        s.notify(&e.to_string());
                    }
                }
            });
            self.events.changed();
            return Ok(id);
        }
        self.transfers.outgoing.insert(id.clone(), j);
        if !self.tell(to, Message::Offer { epoch, offer }) {
            self.transfers.outgoing.remove(&id);
            bail!("文件发送失败")
        }
        if kind == "inbox" {
            self.notify("已发出请求，等待对方接收")
        } else {
            self.events.changed();
        }
        Ok(id)
    }
    fn folder_ready(&mut self, id: &str, result: Result<PreparedFiles>) -> Result<()> {
        let Some(job) = self.transfers.outgoing.get(id) else {
            return Ok(());
        };
        if job.preparing.is_none() {
            return Ok(());
        }
        let files = result?;
        let peer = job.peer.clone();
        let epoch = job.epoch.clone();
        ensure!(
            self.authorized(&peer, &epoch) && self.folder_peer(&peer),
            "连接已变化，请重新选择文件夹"
        );
        self.check_offer(&peer, "inbox", true)?;
        let j = self.transfers.outgoing.get_mut(id).unwrap();
        j.offer.items = files.items;
        j.total = validate(&j.offer)?;
        j.local = files.local;
        j.preparing = None;
        j.created = Instant::now();
        j.last_update = j.created;
        let offer = j.offer.clone();
        ensure!(
            self.tell(&peer, Message::Offer { epoch, offer }),
            "无法发送文件夹请求"
        );
        self.notify("已发出请求，等待对方接收");
        Ok(())
    }
    pub fn bind_clipboard(&mut self, id: &str, stamp: u64) {
        if let Some(j) = self
            .transfers
            .outgoing
            .get_mut(id)
            .filter(|j| j.offer.kind == "files")
        {
            j.clipboard_stamp = Some(stamp);
        }
    }
    /// A paste request is the only reason to check a clipboard file again.
    /// This avoids both periodic clipboard reads and granting stale manifests.
    pub fn confirm_file(&mut self, id: &str, current: Option<u64>) {
        let Some(j) = self.transfers.outgoing.get(id) else {
            return;
        };
        if !j.started || j.stream {
            return;
        }
        let (peer, epoch) = (j.peer.clone(), j.epoch.clone());
        if j.clipboard_stamp != current
            || !self.authorized(&peer, &epoch)
            || !self.can_share(&peer, &j.offer.kind, j.offer.manual)
        {
            self.cancel_job(id);
            self.notify("剪贴板已变化或无法确认，原文件传输已取消");
            return;
        }
        let j = self.transfers.outgoing.get_mut(id).unwrap();
        j.stream = true;
        j.last_update = Instant::now();
        let j = j.clone();
        let conn = self.links[&peer].conn.clone();
        self.events.changed();
        if let Some(h) = self.handle.upgrade() {
            tokio::spawn(async move {
                let result = watch_job(&h, &j, true, send_job(&h, &conn, &j)).await;
                if result.is_err() {
                    let mut s = h.lock();
                    if s.transfers.outgoing.contains_key(&j.offer.id) {
                        s.cancel_job(&j.offer.id);
                        s.notify("传输已停止，文件变化或对方断开")
                    }
                }
            });
        }
    }
    pub(crate) fn fetch(
        &mut self,
        id: &str,
        folder: Option<PathBuf>,
        expected: &str,
    ) -> Result<()> {
        let j = self
            .transfers
            .incoming
            .get(id)
            .context(if expected == "inbox" {
                "文件请求已失效，请对方重新发送"
            } else {
                "复制内容已失效"
            })?;
        ensure!(j.offer.kind == expected, "请在「文件传输」中确认对应的请求");
        ensure!(
            !j.started && self.can_share(&j.peer, &j.offer.kind, j.offer.manual),
            "对方已离线或权限已关闭"
        );
        let dest = if j.offer.kind == "image" {
            self.dir.join("images")
        } else {
            folder.unwrap_or_else(|| self.saved.prefs.inbox.clone())
        };
        #[cfg(target_os = "android")]
        let external = j.documents.is_some();
        #[cfg(not(target_os = "android"))]
        let external = false;
        let canonical = if external {
            None
        } else {
            Some(Self::receive_directory(dest, j.total)?)
        };
        self.start_fetch(id, canonical)
    }
    fn receive_directory(dest: PathBuf, total: u64) -> Result<PathBuf> {
        ensure!(dest.is_absolute(), "请选择接收目录");
        fs::create_dir_all(&dest).context("无法创建接收目录")?;
        let canonical = fs::canonicalize(dest).context("接收目录不可用")?;
        ensure!(canonical.is_dir(), "接收位置不是文件夹");
        ensure!(
            fs2::available_space(&canonical)? >= total.saturating_add(16 * 1024 * 1024),
            "可用空间不足"
        );
        Ok(canonical)
    }
    fn start_fetch(&mut self, id: &str, canonical: Option<PathBuf>) -> Result<()> {
        let j = self.transfers.incoming.get(id).context("文件请求已失效")?;
        ensure!(
            !j.started
                && self.authorized(&j.peer, &j.epoch)
                && self.can_share(&j.peer, &j.offer.kind, j.offer.manual)
                && j.created.elapsed() <= Duration::from_secs(600),
            "请求已失效或接收权限已关闭"
        );
        let (peer, epoch) = (j.peer.clone(), j.epoch.clone());
        ensure!(
            self.tell(
                &peer,
                Message::Get {
                    epoch,
                    id: id.into()
                }
            ),
            "来源已离线"
        );
        let j = self.transfers.incoming.get_mut(id).unwrap();
        j.auto_ticket = None;
        j.dest = canonical;
        j.started = true;
        j.last_update = Instant::now();
        self.events.changed();
        Ok(())
    }
    fn request_confirmation(&mut self, id: &str, reason: Option<&str>) {
        let Some(job) = self.transfers.incoming.get_mut(id) else {
            return;
        };
        if job.started || job.offer.kind != "inbox" {
            return;
        }
        job.auto_ticket = None;
        self.events
            .send(json!({"kind":"file_request","id":id,"from":job.peer}));
        self.notify(reason.unwrap_or("有文件待接收，请打开「文件传输」"));
        self.events.changed();
    }
    fn auto_allowed(&self, peer: &str) -> bool {
        self.saved.prefs.auto_accept_files
            && self.saved.trusted.contains_key(peer)
            && self.file_route(peer, "inbox").is_ok()
    }
    fn auto_pending(&self, id: &str, ticket: &str) -> bool {
        self.transfers.incoming.get(id).is_some_and(|j| {
            j.auto_ticket.as_deref() == Some(ticket)
                && j.offer.kind == "inbox"
                && j.offer.manual
                && !j.started
                && self.auto_allowed(&j.peer)
                && self.saved.layout.epoch == j.epoch
        })
    }
    fn new_inbox_request(&mut self, id: String, peer: &str) {
        if !self.auto_allowed(peer) {
            self.request_confirmation(&id, None);
            return;
        }
        let ticket = token();
        let job = self.transfers.incoming.get_mut(&id).unwrap();
        job.auto_ticket = Some(ticket.clone());
        // Android must resolve the selected SAF tree with the local platform
        // adapter. A stale callback must not turn into a manual acceptance.
        #[cfg(target_os = "android")]
        self.events
            .send(json!({"kind":"auto_file","id":id,"ticket":ticket}));
        #[cfg(not(target_os = "android"))]
        {
            let total = job.total;
            let inbox = self.saved.prefs.inbox.clone();
            let handle = self.handle.clone();
            // Removable or network-backed folders can block. Do not hold
            // the keyboard/mouse routing lock while checking the volume.
            tokio::task::spawn_blocking(move || {
                let directory = Self::receive_directory(inbox, total);
                let Some(shared) = handle.upgrade() else {
                    return;
                };
                let mut state = shared.lock();
                if !state.auto_pending(&id, &ticket) {
                    return;
                }
                if let Err(err) = directory.and_then(|path| state.start_fetch(&id, Some(path))) {
                    state.request_confirmation(
                        &id,
                        Some(&format!("无法自动接收，{err}。请检查接收位置后手动接收")),
                    );
                }
            });
        }
    }
    pub fn revoke_transfers(&mut self, peer: &str) {
        let ids: Vec<_> = self
            .transfers
            .incoming
            .iter()
            .chain(self.transfers.outgoing.iter())
            .filter(|(_, j)| {
                j.peer == peer
                    && self
                        .links
                        .get(peer)
                        .and_then(|l| l.info.as_ref())
                        .is_none_or(|i| !i.allows(&j.offer.kind, j.offer.manual))
            })
            .map(|(id, _)| id.clone())
            .collect();
        for id in ids {
            self.cancel_job(&id)
        }
    }
    pub fn cancel_job(&mut self, id: &str) {
        if let Some(j) = self
            .transfers
            .incoming
            .remove(id)
            .or_else(|| self.transfers.outgoing.remove(id))
        {
            if j.preparing.is_some() {
                self.events.changed();
                return;
            }
            self.tell(
                &j.peer,
                Message::Cancel {
                    epoch: j.epoch,
                    id: id.into(),
                },
            );
            self.events.changed()
        }
    }
    pub fn expire_transfers(&mut self) {
        let mut expired = vec![];
        for (id, j) in self
            .transfers
            .incoming
            .iter()
            .chain(self.transfers.outgoing.iter())
        {
            if (!j.started && j.created.elapsed() > Duration::from_secs(600))
                || (j.started && j.last_update.elapsed() > Duration::from_secs(40))
            {
                expired.push(id.clone())
            }
        }
        for id in expired {
            if let Some(j) = self
                .transfers
                .incoming
                .get(&id)
                .or_else(|| self.transfers.outgoing.get(&id))
            {
                if j.offer.kind == "inbox" {
                    self.notify(if j.started {
                        "文件传输超时，请重新发送"
                    } else {
                        "文件请求已过期，请重新发送"
                    });
                }
            }
            self.cancel_job(&id)
        }
    }
    fn supersede_clipboard(&mut self) {
        let old: Vec<_> = self
            .transfers
            .incoming
            .iter()
            .filter(|(_, q)| q.offer.kind == "image" || (q.offer.kind == "files" && !q.started))
            .map(|(id, _)| id.clone())
            .collect();
        for stale in old {
            self.cancel_job(&stale)
        }
    }
    pub fn on_transfer(&mut self, from: &str, m: Message) -> Result<()> {
        match m {
            Message::Text {
                epoch,
                value,
                manual,
            } => {
                if !self.authorized(from, &epoch)
                    || !self.can_share(from, "text", manual)
                    || value.is_empty()
                    || value.len() > 128 * 1024
                {
                    return Ok(());
                }
                if self.recent.received(clip::digest("text", value.as_bytes())) || manual {
                    self.supersede_clipboard();
                    self.events.send(json!({"kind":"clip_text","text":value,"manual":manual,"epoch":epoch,"from":from}))
                }
            }
            // Ignore file-edge messages from older desktops without tearing down input.
            Message::DragTarget { .. } => {}
            Message::Offer { epoch, offer } => {
                if !self.authorized(from, &epoch)
                    || !self.can_share(from, &offer.kind, offer.manual)
                {
                    return Ok(());
                }
                if offer.items.iter().any(|i| i.folder.is_some())
                    && (offer.kind != "inbox" || !self.folder_peer(from))
                {
                    self.tell(
                        from,
                        Message::Cancel {
                            epoch,
                            id: offer.id,
                        },
                    );
                    return Ok(());
                }
                let j = job(
                    from,
                    epoch.clone(),
                    offer.clone(),
                    vec![],
                    self.folder_peer(from),
                )?;
                if self.transfers.incoming.contains_key(&offer.id)
                    || self.transfers.outgoing.contains_key(&offer.id)
                {
                    return Ok(());
                }
                if self.transfers.incoming.len() >= 16 {
                    self.tell(
                        from,
                        Message::Cancel {
                            epoch,
                            id: offer.id,
                        },
                    );
                    return Ok(());
                }
                let id = offer.id.clone();
                if offer.kind == "files" || offer.kind == "image" {
                    self.supersede_clipboard()
                }
                if offer.kind == "image" {
                    // Compare against the local clipboard as it was before the download.
                    self.events
                        .send(json!({"kind":"clip_begin","from":from,"id":id,"epoch":epoch}));
                }
                self.transfers.incoming.insert(id.clone(), j);
                if offer.kind == "inbox" {
                    self.new_inbox_request(id, from);
                } else if offer.kind == "files" {
                    self.events.send(json!({"kind":"clip_files","id":id,"items":offer.items,"from":from,"epoch":epoch}));
                    self.notify("文件已就绪，粘贴后开始接收")
                } else if cfg!(target_os = "android") && offer.kind == "drop" {
                    self.events.send(json!({"kind":"direct_file","id":id}));
                } else if let Err(e) = self.fetch(&id, None, &offer.kind) {
                    self.cancel_job(&id);
                    self.notify(&e.to_string())
                }
                self.events.changed()
            }
            Message::Get { epoch, id } => {
                if !self.authorized(from, &epoch) {
                    return Ok(());
                }
                let Some(j) = self.transfers.outgoing.get(&id) else {
                    return Ok(());
                };
                if j.started
                    || j.preparing.is_some()
                    || j.peer != from
                    || j.epoch != epoch
                    || !self.can_share(from, &j.offer.kind, j.offer.manual)
                {
                    return Ok(());
                }
                let j = self.transfers.outgoing.get_mut(&id).unwrap();
                j.started = true;
                j.last_update = Instant::now();
                if j.clipboard_stamp.is_some() {
                    self.events
                        .send(json!({"kind":"confirm_file","id":id,"epoch":epoch}));
                } else {
                    self.confirm_file(&id, None)
                }
            }
            Message::Cancel { epoch, id } => {
                if self.authorized(from, &epoch) {
                    for jobs in [&mut self.transfers.incoming, &mut self.transfers.outgoing] {
                        if let Some(j) = jobs.get(&id).filter(|j| j.peer == from) {
                            self.note = match j.offer.kind.as_str() {
                                "inbox" if !j.started => "文件请求已被对方取消或拒收",
                                "inbox" | "drop" => "对方取消了文件传输",
                                _ => "对方取消了传输或复制内容已变化",
                            }
                            .into();
                            jobs.remove(&id);
                        }
                    }
                    self.events.changed()
                }
            }
            Message::Done { epoch, id, ok }
                if self.authorized(from, &epoch)
                    && self
                        .transfers
                        .outgoing
                        .get(&id)
                        .is_some_and(|j| j.peer == from && j.started) =>
            {
                self.transfers.outgoing.remove(&id);
                self.notify(if ok {
                    "对方已接收"
                } else {
                    "接收失败，原文件已保留"
                })
            }
            _ => {}
        }
        Ok(())
    }
}
fn progress(h: &Shared, j: &Job, out: bool, n: u64) -> Result<()> {
    let mut s = h.lock();
    ensure!(
        s.authorized(&j.peer, &j.epoch) && s.can_share(&j.peer, &j.offer.kind, j.offer.manual),
        "会话已暂停"
    );
    let jobs = if out {
        &mut s.transfers.outgoing
    } else {
        &mut s.transfers.incoming
    };
    let current = jobs.get_mut(&j.offer.id).context("已取消")?;
    current.bytes = n;
    if current.last_update.elapsed() > Duration::from_millis(300) {
        current.last_update = Instant::now();
        s.events.transfer_progress(&j.offer.id, n);
    }
    Ok(())
}
// Keep cancellation responsive even while flow control or a silent peer has
// stalled read_exact/write_all. Dropping the future drops staged files too.
async fn watch_job<T>(
    h: &Shared,
    j: &Job,
    out: bool,
    transfer: impl std::future::Future<Output = Result<T>>,
) -> Result<T> {
    tokio::pin!(transfer);
    loop {
        tokio::select! {
            result=&mut transfer=>return result,
            _=tokio::time::sleep(Duration::from_millis(125))=>{
                let s=h.lock();
                let jobs=if out{&s.transfers.outgoing}else{&s.transfers.incoming};
                ensure!(jobs.contains_key(&j.offer.id)&&s.authorized(&j.peer,&j.epoch)&&s.can_share(&j.peer,&j.offer.kind,j.offer.manual),"传输已取消");
            }
        }
    }
}
async fn check_source(path: &Path, dir: bool, modified: SystemTime, size: u64) -> Result<()> {
    let meta = tokio::fs::symlink_metadata(path).await?;
    ensure!(
        folder::regular(&meta)
            && meta.is_dir() == dir
            && meta.modified()? == modified
            && (dir || meta.len() == size),
        "来源文件或文件夹已变化"
    );
    Ok(())
}
struct Writer<'a> {
    h: &'a Shared,
    job: &'a Job,
    stream: quinn::SendStream,
    next_id: u64,
    written: u64,
}
impl Writer<'_> {
    // LocalSend's file descriptor travels only after acceptance. The existing
    // authenticated QUIC stream carries it instead of a second HTTP service.
    async fn descriptor(
        &mut self,
        name: &str,
        size: Option<u64>,
        modified: SystemTime,
    ) -> Result<()> {
        let dto = localsend::FileDto {
            id: self.next_id.to_string(),
            file_name: name.to_owned(),
            file_type: if size.is_some() {
                "application/octet-stream"
            } else {
                "inode/directory"
            }
            .into(),
            size: size.unwrap_or(0),
            metadata: size
                .filter(|_| modified != SystemTime::UNIX_EPOCH)
                .and_then(|_| localsend::FileMetadata::modified_only(modified)),
            preview: None,
            sha256: None, // one-pass checksum follows the bytes
        };
        let data = serde_json::to_vec(&dto)?;
        ensure!(data.len() <= MAX_DESCRIPTOR, "文件清单中的路径过长");
        self.stream.write_u16(data.len() as u16).await?;
        self.stream.write_all(&data).await?;
        self.next_id += 1;
        Ok(())
    }
    async fn file(&mut self, path: &Path, modified: SystemTime, size: u64) -> Result<()> {
        #[cfg(target_os = "android")]
        if let Some(docs) = &self.job.documents {
            let mut f = docs.file(path).await?;
            let hash = self.send_bytes(&mut f, size).await?;
            self.stream.write_all(&hash.finalize()).await?;
            return Ok(());
        }
        check_source(path, false, modified, size).await?;
        let mut opts = tokio::fs::OpenOptions::new();
        opts.read(true);
        #[cfg(any(target_os = "macos", target_os = "linux", target_os = "android"))]
        opts.custom_flags(rustix::fs::OFlags::NOFOLLOW.bits() as i32);
        #[cfg(windows)]
        opts.custom_flags(windows_sys::Win32::Storage::FileSystem::FILE_FLAG_OPEN_REPARSE_POINT);
        let mut f = opts.open(path).await?;
        let meta = f.metadata().await?;
        ensure!(
            folder::regular(&meta)
                && meta.is_file()
                && meta.len() == size
                && meta.modified()? == modified,
            "来源文件已变化"
        );
        let hash = self.send_bytes(&mut f, size).await?;
        let meta = f.metadata().await?;
        ensure!(
            meta.len() == size && meta.modified()? == modified,
            "来源文件已更改"
        );
        self.stream.write_all(&hash.finalize()).await?;
        Ok(())
    }
    async fn send_bytes(&mut self, f: &mut tokio::fs::File, size: u64) -> Result<Sha256> {
        let (tx, mut chunks) = mpsc::channel(localsend::FILE_CHANNEL_CAPACITY);
        let read = localsend::read_file_into_sender(f, size, tx);
        let forward = async {
            let mut hash = Sha256::new();
            let mut left = size;
            while let Some(chunk) = chunks.recv().await {
                let n = chunk.len() as u64;
                left = left.checked_sub(n).context("来源文件已变大")?;
                hash.update(&chunk);
                progress(self.h, self.job, true, self.written)?;
                self.stream.write_chunk(chunk).await?;
                self.written += n;
            }
            ensure!(left == 0, "来源文件已变小");
            Ok::<_, anyhow::Error>(hash)
        };
        let ((), hash) = tokio::try_join!(read, forward)?;
        Ok(hash)
    }
    async fn source_dir(&self, path: &Path, modified: SystemTime) -> Result<()> {
        #[cfg(target_os = "android")]
        if let Some(docs) = &self.job.documents {
            return docs.directory(path).await;
        }
        check_source(path, true, modified, 0).await
    }
    async fn folder(&mut self, src: &Local) -> Result<()> {
        self.source_dir(&src.path, src.mtime).await?;
        for child in src.tree.iter() {
            progress(self.h, self.job, true, self.written)?;
            let path = src.path.join(child.relative()?);
            let modified = child.modified.unwrap_or(SystemTime::UNIX_EPOCH);
            self.descriptor(&child.name, child.size, modified).await?;
            if let Some(size) = child.size {
                self.file(&path, modified, size).await?;
            } else {
                self.source_dir(&path, modified).await?;
            }
        }
        // Detect added/removed children before the receiver publishes the root.
        for child in src.tree.iter().filter(|e| e.size.is_none()) {
            self.source_dir(
                &src.path.join(child.relative()?),
                child.modified.unwrap_or(SystemTime::UNIX_EPOCH),
            )
            .await?;
        }
        self.source_dir(&src.path, src.mtime).await
    }
}
async fn send_job(h: &Shared, conn: &quinn::Connection, j: &Job) -> Result<()> {
    let mut stream = conn.open_uni().await?;
    stream.set_priority(-10)?;
    stream.write_all(j.offer.id.as_bytes()).await?;
    let mut out = Writer {
        h,
        job: j,
        stream,
        next_id: 0,
        written: 0,
    };
    for (item, src) in j.offer.items.iter().zip(&j.local) {
        progress(h, j, true, out.written)?;
        if item.folder.is_some() {
            out.folder(src).await?
        } else {
            if j.descriptors {
                out.descriptor(&item.name, Some(item.size), src.mtime)
                    .await?;
            }
            out.file(&src.path, src.mtime, item.size).await?
        }
    }
    ensure!(out.written == j.total, "内容长度与清单不符");
    progress(h, j, true, out.written)?;
    out.stream.finish()?;
    Ok(())
}
// Android denies hard links in an ordinary application sandbox. Publish the
// verified file by a same-directory no-replace rename, never by check-then-write.
#[cfg(any(target_os = "android", target_os = "macos", target_os = "linux"))]
fn publish(tmp: &Path, to: &Path) -> std::io::Result<()> {
    use rustix::fs::{renameat_with, RenameFlags, CWD};
    renameat_with(CWD, tmp, CWD, to, RenameFlags::NOREPLACE).map_err(Into::into)
}
#[cfg(target_os = "windows")]
fn publish(tmp: &Path, to: &Path) -> std::io::Result<()> {
    use std::os::windows::ffi::OsStrExt;
    let wide = |p: &Path| {
        p.as_os_str()
            .encode_wide()
            .chain(Some(0))
            .collect::<Vec<_>>()
    };
    let src = wide(tmp);
    let dst = wide(to);
    // SAFETY: the buffers are NUL-terminated and live through the synchronous call.
    // MoveFileW fails if dst exists, including on exFAT where links are unavailable.
    let ok =
        unsafe { windows_sys::Win32::Storage::FileSystem::MoveFileW(src.as_ptr(), dst.as_ptr()) };
    if ok == 0 {
        Err(std::io::Error::last_os_error())
    } else {
        Ok(())
    }
}
#[cfg(not(any(
    target_os = "android",
    target_os = "macos",
    target_os = "linux",
    target_os = "windows"
)))]
fn publish(tmp: &Path, to: &Path) -> std::io::Result<()> {
    fs::hard_link(tmp, to)
}
fn png_bounds(data: &[u8]) -> bool {
    if data.len() < 33 || !data.starts_with(b"\x89PNG\r\n\x1a\n\x00\x00\x00\rIHDR") {
        return false;
    }
    let width = u32::from_be_bytes(data[16..20].try_into().unwrap()) as u64;
    let height = u32::from_be_bytes(data[20..24].try_into().unwrap()) as u64;
    (1..=32768).contains(&width) && (1..=32768).contains(&height) && width * height <= 64_000_000
}
/// Atomic, no-clobber commit. The private temporary is always on the same
/// filesystem, and is deleted on error, cancellation, or task shutdown.
fn commit(tmp: &Path, dir: &Path, name: &str) -> Result<PathBuf> {
    ensure!(safe_name(name), "不安全的文件名");
    let p = Path::new(name);
    let is_dir = tmp.is_dir();
    let stem = if is_dir {
        name
    } else {
        p.file_stem().and_then(|s| s.to_str()).unwrap_or(name)
    };
    let ext = p
        .extension()
        .filter(|_| !is_dir)
        .and_then(|s| s.to_str())
        .map(|s| format!(".{s}"))
        .unwrap_or_default();
    for n in 0..10000 {
        let path = dir.join(if n == 0 {
            name.to_owned()
        } else {
            format!("{stem} ({n}){ext}")
        });
        match publish(tmp, &path) {
            Ok(()) => return Ok(path),
            Err(e)
                if e.kind() == std::io::ErrorKind::AlreadyExists
                    || fs::symlink_metadata(&path).is_ok() =>
            {
                continue
            }
            Err(e) => return Err(e).context("目录不支持安全提交，请选择本机接收文件夹"),
        }
    }
    bail!("同名文件过多")
}
struct Reader<'a> {
    h: &'a Shared,
    job: &'a Job,
    stream: &'a mut quinn::RecvStream,
    buffer: Vec<u8>,
    next_id: u64,
    read: u64,
}
impl Reader<'_> {
    async fn descriptor(&mut self) -> Result<folder::Entry> {
        let len = self.stream.read_u16().await? as usize;
        ensure!((1..=MAX_DESCRIPTOR).contains(&len), "文件信息长度无效");
        self.stream.read_exact(&mut self.buffer[..len]).await?;
        let dto: localsend::FileDto = serde_json::from_slice(&self.buffer[..len])?;
        let entry = folder::Entry::from_descriptor(dto, self.next_id)?;
        self.next_id += 1;
        Ok(entry)
    }
    async fn file(&mut self, path: &Path, size: u64, modified: Option<SystemTime>) -> Result<()> {
        let open = || async {
            #[cfg(target_os = "android")]
            if let Some(docs) = &self.job.documents {
                return docs.file(path).await;
            }
            Ok::<_, anyhow::Error>(
                tokio::fs::OpenOptions::new()
                    .write(true)
                    .create_new(true)
                    .open(path)
                    .await?,
            )
        };
        let file = open().await?;
        let (tx, chunks) = mpsc::channel(localsend::UPLOAD_CHANNEL_CAPACITY);
        let write = localsend::write_file_from_receiver(file, size, chunks, modified);
        let receive = async {
            let mut left = size;
            let mut sha = Sha256::new();
            while left > 0 {
                let n = left.min(CHUNK as u64) as usize;
                let chunk = if self.job.offer.kind == "image" && self.read == 0 {
                    // A QUIC chunk can be shorter than the PNG header.
                    let mut header = [0u8; 33];
                    ensure!(left >= 33, "图片格式或尺寸无效");
                    self.stream.read_exact(&mut header).await?;
                    ensure!(png_bounds(&header), "图片格式或尺寸无效");
                    bytes::Bytes::copy_from_slice(&header)
                } else {
                    // QUIC can return a separate fragment for each packet.
                    // Assemble a bounded write first, so the shared input state
                    // and the async file writer are touched once per 64 KiB.
                    let mut block = vec![0u8; n];
                    self.stream
                        .read_exact(&mut block)
                        .await
                        .context("文件接收不完整")?;
                    bytes::Bytes::from(block)
                };
                progress(self.h, self.job, false, self.read)?;
                left -= chunk.len() as u64;
                self.read += chunk.len() as u64;
                sha.update(&chunk);
                tx.send(chunk).await.context("接收端写入失败")?;
            }
            drop(tx);
            let mut checksum = [0u8; 32];
            self.stream.read_exact(&mut checksum).await?;
            ensure!(checksum[..] == sha.finalize()[..], "文件校验失败");
            Ok::<_, anyhow::Error>(())
        };
        tokio::try_join!(write, receive)?;
        Ok(())
    }
    async fn directory(&self, path: &Path) -> Result<()> {
        #[cfg(target_os = "android")]
        if let Some(docs) = &self.job.documents {
            return docs.directory(path).await;
        }
        Ok(tokio::fs::create_dir(path).await?)
    }
    async fn folder(&mut self, root: &Path, counts: &Folder, total: u64) -> Result<()> {
        let mut tree = folder::Receiver::new(counts, total);
        for _ in 0..counts.len() {
            progress(self.h, self.job, false, self.read)?;
            let entry = self.descriptor().await?;
            let path = root.join(tree.next(&entry)?);
            if let Some(size) = entry.size {
                self.file(&path, size, entry.modified).await?
            } else {
                self.directory(&path).await?;
            }
        }
        tree.finish()
    }
}
async fn receive_job(h: &Shared, stream: &mut quinn::RecvStream, j: &Job) -> Result<Vec<PathBuf>> {
    let stage = if let Some(dir) = &j.dest {
        // One set of bytes, on the destination volume. Rename complete roots
        // into place. TempDir removes unfinished files on error or cancellation.
        let mut staging = tempfile::Builder::new();
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            staging.permissions(fs::Permissions::from_mode(0o700));
        }
        Some(staging.prefix(".sw-").suffix(".part").tempdir_in(dir)?)
    } else {
        None
    };
    #[cfg(target_os = "android")]
    ensure!(stage.is_some() || j.documents.is_some(), "请选择接收目录");
    #[cfg(not(target_os = "android"))]
    ensure!(stage.is_some(), "请选择接收目录");
    let mut reader = Reader {
        h,
        job: j,
        stream,
        buffer: vec![0u8; MAX_DESCRIPTOR],
        next_id: 0,
        read: 0,
    };
    for (n, item) in j.offer.items.iter().enumerate() {
        progress(h, j, false, reader.read)?;
        let path = stage
            .as_ref()
            .map(|d| d.path())
            .unwrap_or(Path::new(""))
            .join(n.to_string());
        if let Some(counts) = &item.folder {
            reader.directory(&path).await?;
            reader.folder(&path, counts, item.size).await?;
        } else {
            let modified = if j.descriptors {
                let entry = reader.descriptor().await?;
                ensure!(
                    entry.name == item.name && entry.size == Some(item.size),
                    "文件与接收清单不符"
                );
                entry.modified
            } else {
                None
            };
            reader.file(&path, item.size, modified).await?;
        }
    }
    ensure!(
        reader.read == j.total && reader.stream.read(&mut [0u8; 1]).await?.is_none(),
        "文件长度与清单不符"
    );
    progress(h, j, false, reader.read)?;
    #[cfg(target_os = "android")]
    if let Some(documents) = &j.documents {
        documents.publish(&j.offer.items).await?;
        return Ok(j
            .offer
            .items
            .iter()
            .map(|item| PathBuf::from(&item.name))
            .collect());
    }
    let dir = j.dest.as_ref().context("接收目录不可用")?;
    let stage = stage.context("接收目录不可用")?;
    let mut result = vec![];
    for (n, item) in j.offer.items.iter().enumerate() {
        let s = h.lock();
        ensure!(
            s.authorized(&j.peer, &j.epoch) && s.transfers.incoming.contains_key(&j.offer.id),
            "已取消"
        );
        let name = if j.offer.kind == "image" {
            format!("{}.png", j.offer.id)
        } else {
            item.name.clone()
        };
        result.push(commit(&stage.path().join(n.to_string()), dir, &name)?);
    }
    Ok(result)
}
pub fn receive_stream(h: Shared, peer: String, num: usize, mut rx: quinn::RecvStream) {
    tokio::spawn(async move {
        let mut id = [0; HEADER];
        if !matches!(
            tokio::time::timeout(Duration::from_secs(5), rx.read_exact(&mut id)).await,
            Ok(Ok(_))
        ) {
            return;
        }
        let Ok(id) = String::from_utf8(id.to_vec()) else {
            return;
        };
        let j = {
            let mut s = h.lock();
            if !s
                .links
                .get(&peer)
                .is_some_and(|l| l.conn.stable_id() == num)
            {
                return;
            }
            let Some(j) = s.transfers.incoming.get_mut(&id) else {
                return;
            };
            if j.peer != peer || !j.started || j.stream {
                return;
            }
            j.stream = true;
            j.last_update = Instant::now();
            j.clone()
        };
        let result = watch_job(&h, &j, false, receive_job(&h, &mut rx, &j)).await;
        let mut s = h.lock();
        if !s
            .transfers
            .incoming
            .get(&id)
            .is_some_and(|live| live.created == j.created && live.peer == peer)
        {
            if j.offer.kind == "image" {
                if let Ok(paths) = result {
                    for path in paths {
                        let _ = fs::remove_file(path);
                    }
                }
            }
            return;
        }
        s.transfers.incoming.remove(&id);
        s.tell(
            &peer,
            Message::Done {
                epoch: j.epoch.clone(),
                id: id.clone(),
                ok: result.is_ok(),
            },
        );
        match result {
            Ok(paths) if j.offer.kind == "image" => {
                s.events
                    .send(json!({"kind":"clip_image","id":id,"path":paths[0],"from":peer,"epoch":j.epoch}));
                s.events.changed()
            }
            Ok(paths) => {
                let folders = j.offer.items.iter().filter(|i| i.folder.is_some()).count();
                s.events.send(json!({"kind":"received","paths":paths,"external":j.dest.is_none(),"folders":folders,"type":j.offer.kind,"id":id,"from":peer}));
                s.notify(&format!("已接收 {} 项", paths.len()))
            }
            Err(_) => s.notify("传输未完成，请检查空间、权限及连接"),
        }
    });
}
impl State {
    pub fn clear_disabled(&mut self, old: &Prefs) {
        let p = self.saved.prefs.clone();
        let cancel: Vec<_> = self
            .transfers
            .incoming
            .iter()
            .chain(self.transfers.outgoing.iter())
            .filter(|(_, j)| {
                (j.offer.kind != "inbox" && !p.accepts(&j.offer.kind, j.offer.manual))
                    || old.inbox != p.inbox
            })
            .map(|(id, _)| id.clone())
            .collect();
        for id in cancel {
            self.cancel_job(&id)
        }
        // Opting in never retroactively accepts a waiting offer. Turning
        // it off revokes every queued decision, even if turned back on.
        if old.auto_accept_files && !p.auto_accept_files {
            let pending: Vec<_> = self
                .transfers
                .incoming
                .iter()
                .filter(|(_, j)| j.auto_ticket.is_some())
                .map(|(id, _)| id.clone())
                .collect();
            for id in pending {
                self.request_confirmation(&id, None);
            }
        }
        if old.clipboard != p.clipboard
            || old.files != p.files
            || old.image != p.image
            || old.text != p.text
            || old.manual_text != p.manual_text
            || old.inbox != p.inbox
        {
            self.events
                .send(json!({"kind":"invalidate","clipboard_only":true}));
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn reject_invalid_image_dimensions() {
        let mut h =
            *b"\x89PNG\r\n\x1a\n\x00\x00\x00\rIHDR\x00\x00\x00\x20\x00\x00\x00\x10abcdefghi";
        assert!(png_bounds(&h));
        h[16] = 255;
        assert!(!png_bounds(&h));
        assert!(!png_bounds(&h[0..12]));
    }
    #[test]
    fn path_safety() {
        for n in [
            "..",
            "../a",
            "..\\a",
            "/abs",
            ":alt",
            "NUL",
            "con.txt",
            "a.",
            "a\u{202e}exe",
        ] {
            assert!(!safe_name(n), "{n}")
        }
        assert!(safe_name("我 📄.docx"))
    }
    #[test]
    fn keeps_old_file() {
        let d = tempfile::tempdir().unwrap();
        let dir = d.path();
        let p = dir.join("file.txt");
        fs::write(&p, b"old").unwrap();
        let tmp = dir.join(".partial");
        fs::write(&tmp, b"new").unwrap();
        let dest = commit(&tmp, dir, "file.txt").unwrap();
        assert_eq!(dest, dir.join("file (1).txt"));
        assert_eq!(fs::read(p).unwrap(), b"old");
        assert_eq!(fs::read(dest).unwrap(), b"new");
    }
}
