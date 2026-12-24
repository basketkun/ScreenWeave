//! Bridge Storage Access Framework descriptors to the same LocalSend streams
//! as desktop files. The bridge object is created by the local picker. URIs,
//! open descriptors and document-provider tokens never enter the protocol.
use super::*;
use jni::{
    objects::{GlobalRef, JObject, JValue},
    JNIEnv, JavaVM,
};
use std::{os::fd::FromRawFd, time::UNIX_EPOCH};

pub(crate) struct Documents {
    vm: JavaVM,
    bridge: GlobalRef,
    output: bool,
}
impl Documents {
    pub(crate) fn attach(
        env: &mut JNIEnv<'_>,
        bridge: JObject<'_>,
        output: bool,
    ) -> Result<Arc<Self>> {
        ensure!(!bridge.is_null(), "未选择文件");
        Ok(Arc::new(Self {
            vm: env.get_java_vm()?,
            bridge: env.new_global_ref(bridge)?,
            output,
        }))
    }

    // Android owns the URI grants. Only the caller of detachFd owns the
    // returned descriptor. Close it exactly once, also on cancellation.
    async fn open(
        self: &Arc<Self>,
        path: &Path,
        directory: bool,
    ) -> Result<Option<tokio::fs::File>> {
        let bridge = self.clone();
        let key = path.to_str().context("文件名不可用")?.to_owned();
        tokio::task::spawn_blocking(move || {
            let mut env = bridge.vm.attach_current_thread()?;
            let key = env.new_string(key)?;
            let fd = env
                .call_method(
                    bridge.bridge.as_obj(),
                    "open",
                    "(Ljava/lang/String;Z)I",
                    &[JValue::Object(&key), JValue::Bool(directory.into())],
                )?
                .i()?;
            ensure!(fd >= 0, "文件不可读写或已变化");
            if directory {
                return Ok(None);
            }
            // SAFETY: DocumentBatch.open returns a freshly detached, owned fd.
            let file = unsafe { fs::File::from_raw_fd(fd) };
            Ok(Some(tokio::fs::File::from_std(file)))
        })
        .await?
    }
    pub(super) async fn file(self: &Arc<Self>, path: &Path) -> Result<tokio::fs::File> {
        self.open(path, false).await?.context("文件不可用")
    }
    pub(super) async fn directory(self: &Arc<Self>, path: &Path) -> Result<()> {
        self.open(path, true).await?;
        Ok(())
    }
    pub(super) async fn publish(self: &Arc<Self>, items: &[Item]) -> Result<()> {
        let names = serde_json::to_string(&items.iter().map(|i| &i.name).collect::<Vec<_>>())?;
        let bridge = self.clone();
        tokio::task::spawn_blocking(move || {
            let mut env = bridge.vm.attach_current_thread()?;
            let names = env.new_string(names)?;
            ensure!(
                env.call_method(
                    bridge.bridge.as_obj(),
                    "publish",
                    "(Ljava/lang/String;)Z",
                    &[JValue::Object(&names)]
                )?
                .z()?,
                "接收目录无法保存文件"
            );
            Ok(())
        })
        .await?
    }
}
impl Drop for Documents {
    fn drop(&mut self) {
        // discard() queues cleanup of unpublished roots only. Never wait on
        // Android provider I/O under the shared input lock.
        if self.output {
            if let Ok(mut env) = self.vm.attach_current_thread() {
                let _ = env.call_method(self.bridge.as_obj(), "discard", "()V", &[]);
            }
        }
    }
}

#[derive(serde::Deserialize)]
struct Node {
    name: String,
    size: Option<u64>,
    modified: Option<u64>,
    #[serde(default)]
    children: Vec<Node>,
}
impl Node {
    fn mtime(&self) -> Option<SystemTime> {
        UNIX_EPOCH.checked_add(Duration::from_millis(self.modified?))
    }
}

impl PreparedFiles {
    // Kotlin walks each user-granted tree in the service's file executor, not
    // on the activity, input or network threads. Only metadata crosses JNI.
    pub(crate) fn documents(value: Value, bridge: Arc<Documents>) -> Result<Self> {
        let roots: Vec<Node> = serde_json::from_value(value)?;
        ensure!(
            (1..=MAX_ITEMS).contains(&roots.len()),
            "一次可选 1 至 128 项"
        );
        let mut items = vec![];
        let mut local = vec![];
        for (index, root) in roots.into_iter().enumerate() {
            let mtime = root.mtime().unwrap_or(UNIX_EPOCH);
            ensure!(safe_name(&root.name), "文件名不适合跨平台传输");
            let mut item = Item {
                name: root.name,
                size: root.size.unwrap_or(0),
                folder: root.size.is_none().then(Folder::default),
            };
            let mut tree = Vec::new();
            for child in root.children {
                let counts = item.folder.as_mut().context("目录清单无效")?;
                let modified = child.mtime();
                let entry = folder::Entry {
                    name: child.name,
                    size: child.size,
                    modified,
                };
                entry.relative()?;
                counts.add(entry.size)?;
                item.size = item
                    .size
                    .checked_add(entry.size.unwrap_or(0))
                    .context("文件夹过大")?;
                tree.push(entry);
            }
            if let Some(ref counts) = item.folder {
                let mut check = folder::Receiver::new(counts, item.size);
                for entry in &tree {
                    check.next(entry)?;
                }
                check.finish()?;
            }
            items.push(item);
            local.push(Local {
                path: PathBuf::from(index.to_string()),
                mtime,
                tree: tree.into(),
            });
        }
        Ok(Self {
            items,
            local,
            documents: Some(bridge),
        })
    }
}

/// Only reachable by the in-process Android bridge. Never accept a URI or
/// descriptor from an incoming message. All policy checks remain in State.
pub(crate) fn request(
    engine: &crate::Engine,
    mut request: Value,
    bridge: Option<Arc<Documents>>,
) -> Result<Value> {
    let kind = request["type"].as_str().context("缺少文件类型")?.to_owned();
    let op = request["op"].as_str().context("缺少操作")?.to_owned();
    if op == "share" {
        ensure!(
            matches!(kind.as_str(), "files" | "inbox" | "drop"),
            "仅限文件"
        );
        let files =
            PreparedFiles::documents(request["roots"].take(), bridge.context("未选择文件")?)?;
        let mut state = engine.state.lock();
        ensure!(
            !state.closed && request["epoch"] == state.saved.layout.epoch,
            "本次交接已过期"
        );
        let to = request["to"].as_str().context("未指定接收设备")?;
        let key = state.offer_files(
            to,
            &kind,
            files,
            request["manual"].as_bool().unwrap_or(false),
        )?;
        if let Some(stamp) = request["stamp"].as_u64() {
            state.bind_clipboard(&key, stamp);
        }
        return Ok(json!({"ok":true,"transfer":key}));
    }
    ensure!(
        op == "receive" && matches!(kind.as_str(), "inbox" | "files" | "drop"),
        "无效的接收操作"
    );
    let id = request["id"].as_str().context("请选择请求")?;
    let mut state = engine.state.lock();
    let auto = request.get("auto_ticket");
    if let Some(ticket) = auto {
        ensure!(
            kind == "inbox" && ticket.as_str().is_some_and(|t| state.auto_pending(id, t)),
            "自动接收请求已失效"
        );
    }
    let j = state
        .transfers
        .incoming
        .get_mut(id)
        .context("文件请求已失效")?;
    ensure!(!j.started && j.offer.kind == kind, "文件请求已变化");
    j.documents = bridge;
    if let Err(err) = state.fetch(id, None, &kind) {
        if let Some(j) = state.transfers.incoming.get_mut(id) {
            j.documents = None;
        }
        if auto.is_some() {
            state.request_confirmation(id, Some("无法自动接收，请检查接收文件夹后手动接收"));
        }
        return Err(err);
    }
    Ok(json!({"ok":true}))
}
