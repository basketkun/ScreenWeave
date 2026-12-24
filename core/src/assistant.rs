//! Named, foreground-only actions. The target owns the native accessibility
//! nodes. Only short, non-editable action labels leave the device. No generic
//! key, script, screenshot, clipboard or coordinate operation is accepted.
use crate::{
    model::{clean_name, token, Id, Message},
    state::State,
};
use anyhow::{ensure, Context, Result};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::{
    collections::{HashMap, HashSet, VecDeque},
    hash::{DefaultHasher, Hash, Hasher},
    time::{Duration, Instant},
};

const DEADLINE: Duration = Duration::from_secs(7);
const REF_AGE: Duration = Duration::from_secs(90);
const MAX_ROWS: usize = 36;

#[derive(Clone, Debug, Serialize, Deserialize, Default)]
pub struct Reply {
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub items: Vec<(String, String)>,
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub note: String,
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub more: bool,
    pub ok: bool,
}
impl Reply {
    fn error(text: &str) -> Self {
        Self {
            note: text.into(),
            ..Default::default()
        }
    }
    fn checked(&self) -> bool {
        self.note.len() <= 320
            && self.items.len() <= MAX_ROWS
            && self
                .items
                .iter()
                .all(|(r, t)| valid_ref(r) && allowed_label(t))
    }
}
#[derive(Clone, Debug, Deserialize, PartialEq)]
struct Item {
    // key is never serialized onto the network. It identifies the native
    // foreground window and element for a second scan before a ref click.
    key: String,
    label: String,
}
struct Snapshot {
    panel: String,
    context: u64,
    created: Instant,
    refs: HashMap<String, Item>,
}
struct Incoming {
    peer: Id,
    epoch: String,
    request: String,
    panel: String,
    query: String,
    click: bool,
    resolving: bool,
    start: Instant,
}
struct Outgoing {
    peer: Id,
    request: String,
    epoch: String,
    start: Instant,
    external: bool,
    result: Option<Reply>,
}
#[derive(Default)]
pub struct Assistant {
    incoming: Option<Incoming>,
    outgoing: Option<Outgoing>,
    cache: HashMap<Id, Snapshot>,
    recent: VecDeque<Instant>,
}
fn valid_ref(v: &str) -> bool {
    v.len() == 13 && v.starts_with('@') && v.as_bytes()[1..].iter().all(u8::is_ascii_hexdigit)
}
fn protected(text: &str) -> bool {
    let lower: String = text
        .chars()
        .filter(|c| c.is_alphanumeric())
        .flat_map(char::to_lowercase)
        .collect();
    const UNSAFE: &[&str] = &[
        "付款",
        "支付",
        "转账",
        "汇款",
        "下单",
        "扣款",
        "余额",
        "银行卡",
        "收款",
        "打赏",
        "购买",
        "订阅",
        "充值",
        "交易",
        "签约",
        "确认订单",
        "结算",
        "订单确认",
        "银行卡号",
        "安全码",
        "扫码付",
        "身份核验",
        "checkout",
        "wiretransfer",
        "fundtransfer",
        "debitcard",
        "enteryourpin",
        "securitycode",
        "twofactor",
        "passkey",
        "verificationrequired",
        "提现",
        "红包",
        "刷脸",
        "密码",
        "验证码",
        "口令",
        "密钥",
        "登录",
        "登陆",
        "授权",
        "隐私",
        "指纹",
        "面容",
        "解锁",
        "本人验证",
        "允许",
        "权限",
        "身份验证",
        "钥匙串",
        "远程控制",
        "共享屏幕",
        "无障碍",
        "辅助功能",
        "删除",
        "清空",
        "抹掉",
        "格式化",
        "卸载",
        "恢复出厂",
        "永久移除",
        "移到废纸篓",
        "注销",
        "提交订单",
        "转出",
        "发布",
        "发送",
        "发帖",
        "安装",
        "同意",
        "运行命令",
        "paynow",
        "payment",
        "purchase",
        "checkout",
        "transfermoney",
        "placeorder",
        "buy",
        "subscribe",
        "billing",
        "creditcard",
        "passcode",
        "password",
        "passwd",
        "onetimecode",
        "verificationcode",
        "login",
        "signin",
        "oauth",
        "approve",
        "authorize",
        "allow",
        "privilege",
        "permission",
        "security",
        "credential",
        "keychain",
        "unlock",
        "erase",
        "delete",
        "removeaccount",
        "uninstall",
        "factoryreset",
        "grant",
        "send",
        "publish",
        "install",
        "确认付款",
        "确认支付",
        "pay",
        "transferfunds",
        "wallet",
        "banking",
        "authenticate",
        "faceid",
        "touchid",
        "admin",
        "sudo",
        "screenweave",
        "屏间",
    ];
    UNSAFE.iter().any(|word| lower.contains(word))
        || matches!(
            lower.as_str(),
            "确认"
                | "确定"
                | "同意"
                | "继续"
                | "是"
                | "好"
                | "接受"
                | "接收文件"
                | "接收"
                | "拒收"
                | "确认操作"
                | "ok"
                | "yes"
                | "accept"
                | "continue"
                | "confirm"
                | "submit"
                | "agree"
                | "proceed"
        )
}
fn allowed_label(label: &str) -> bool {
    !label.is_empty()
        && label.chars().count() <= 56
        && clean_name(label) == label
        && !protected(label)
        && !label.contains('@')
        && !label.contains("://")
        && !label
            .split(|c: char| !c.is_numeric())
            .any(|n| n.chars().count() >= 4)
}
impl Assistant {
    pub fn clear(&mut self) {
        self.incoming = None;
        self.outgoing = None;
        self.cache.clear();
    }
    pub fn remove(&mut self, id: &str) {
        if self.incoming.as_ref().is_some_and(|r| r.peer == id) {
            self.incoming = None;
        }
        if self.outgoing.as_ref().is_some_and(|r| r.peer == id) {
            self.outgoing = None;
        }
        self.cache.remove(id);
    }
    pub fn expire(&mut self) -> bool {
        self.cache.retain(|_, s| s.created.elapsed() < REF_AGE);
        if self
            .incoming
            .as_ref()
            .is_some_and(|r| r.start.elapsed() >= DEADLINE)
        {
            self.incoming = None;
        }
        if let Some(r) = &mut self.outgoing {
            if r.start.elapsed() >= REF_AGE {
                self.outgoing = None;
                return true;
            }
            if r.result.is_none() && r.start.elapsed() >= DEADLINE {
                r.result = Some(Reply::error("操作超时，请检查目标窗口，避免重复点击"));
                return true;
            }
        }
        false
    }
    pub fn status(&self) -> Value {
        let Some(r) = &self.outgoing else {
            return Value::Null;
        };
        if r.external {
            return Value::Null;
        }
        json!({"id":r.peer,"request":r.request,"pending":r.result.is_none(),"result":r.result})
    }
}
impl State {
    pub fn grant_agent(&mut self, id: &str, enabled: bool) -> Result<()> {
        ensure!(
            self.saved.trusted.contains_key(id) && !self.guest(id),
            "只允许长期配对的设备"
        );
        self.assistant.remove(id);
        if enabled {
            ensure!(
                self.saved.prefs.control
                    && self.receiver_ready
                    && !self.screen_off
                    && !self.local_stop(),
                "请先开启接收键鼠并完成系统授权"
            );
            self.saved.agent_allowed.insert(id.to_owned());
        } else {
            self.saved.agent_allowed.remove(id);
        }
        self.persist();
        self.tell(id, Message::Info(self.info()));
        Ok(())
    }
    // The UI, the local adapter and command dispatch use one eligibility
    // check. The receiving device separately checks its live policy again.
    pub(crate) fn agent_target(
        &self,
        id: &str,
    ) -> std::result::Result<&crate::model::Info, &'static str> {
        if id == self.me || self.guest(id) {
            return Err("只支持长期配对的其他设备");
        }
        if self.screen_off {
            return Err("请先解锁本机");
        }
        if !self.live(id) {
            return Err("离线，等待设备重新连接");
        }
        let i = self
            .links
            .get(id)
            .and_then(|link| link.info.as_ref())
            .ok_or("正在连接")?;
        if i.screen_off || i.locked {
            return Err("请点亮并解锁这台设备");
        }
        if self.local_stop() || self.saved.layout.paused {
            return Err("请先恢复共享");
        }
        if i.halted {
            return Err("请在这台设备上恢复共享");
        }
        if !self.authorized(id, &self.saved.layout.epoch) {
            return Err("等待主设备同步屏幕排列");
        }
        if !i.agent {
            return Err("请更新这台设备上的屏间");
        }
        if !i.control {
            return Err("请在这台设备上开启接收键鼠并完成系统授权");
        }
        if i.agent_granted == Some(false) {
            return Err("请在对方的「Agent → 允许操作本机」中开启这台设备");
        }
        Ok(i)
    }
    pub fn run_agent(&mut self, v: &Value, external: bool) -> Result<Value> {
        let peer = v["id"].as_str().context("请指定设备")?;
        let panel = v["panel"].as_str().unwrap_or_default();
        let query = v["query"].as_str().unwrap_or_default().trim();
        let click = match v["action"].as_str() {
            Some("click") => true,
            Some("find") => false,
            _ => anyhow::bail!("仅支持查找与点击"),
        };
        ensure!(
            query.len() <= 224
                && (!click || !query.is_empty())
                && !query.chars().any(char::is_control),
            "请填写简短、完整的控件名称或编号"
        );
        ensure!(
            !click || valid_ref(query) || allowed_label(query),
            "敏感、含隐私或无法识别的控件请在目标设备手动操作"
        );
        let epoch = self.saved.layout.epoch.clone();
        let i = self.agent_target(peer).map_err(anyhow::Error::msg)?;
        ensure!(
            panel.is_empty() || i.displays.iter().any(|d| d.id == panel),
            "屏幕已变化，请重选"
        );
        self.assistant.expire();
        ensure!(
            !self
                .assistant
                .outgoing
                .as_ref()
                .is_some_and(|r| r.result.is_none()),
            "请等上一步完成"
        );
        let request = token();
        ensure!(
            self.tell(
                peer,
                Message::Agent {
                    epoch: epoch.clone(),
                    request: request.clone(),
                    panel: panel.into(),
                    click,
                    query: query.into()
                }
            ),
            "连接已断开"
        );
        self.assistant.outgoing = Some(Outgoing {
            peer: peer.into(),
            request: request.clone(),
            epoch,
            start: Instant::now(),
            external,
            result: None,
        });
        self.events.changed();
        Ok(json!({"ok":true,"request":request}))
    }
    pub fn agent_result(&self, request: &str) -> Result<Value> {
        let out = self
            .assistant
            .outgoing
            .as_ref()
            .filter(|r| r.request == request)
            .context("操作已取消或连接发生变化")?;
        Ok(json!({"pending":out.result.is_none(),"result":out.result}))
    }
    fn allowed_agent(&self, id: &str, epoch: &str) -> bool {
        self.saved.agent_allowed.contains(id)
            && !self.guest(id)
            && self.saved.prefs.control
            && self.receiver_ready
            && !self.screen_off
            && self.authorized(id, epoch)
            && self.links[id]
                .info
                .as_ref()
                .is_some_and(|i| i.agent && !i.screen_off)
    }
    pub fn accept_agent(
        &mut self,
        id: &str,
        epoch: String,
        request: String,
        panel: String,
        click: bool,
        query: String,
    ) {
        if request.len() != 32
            || !request.as_bytes().iter().all(u8::is_ascii_hexdigit)
            || epoch != self.saved.layout.epoch
        {
            return;
        }
        let reject = |s: &Self, why: &str| {
            s.tell(
                id,
                Message::AgentResult {
                    epoch: epoch.clone(),
                    request: request.clone(),
                    reply: Reply::error(why),
                },
            );
        };
        if !self.allowed_agent(id, &epoch) {
            reject(self, "请在对方的「Agent → 允许操作本机」中开启这台设备");
            return;
        }
        if query.len() > 224
            || query.chars().any(char::is_control)
            || (click && !(valid_ref(&query) || allowed_label(&query)))
            || (!panel.is_empty() && !self.displays.iter().any(|d| d.id == panel))
        {
            reject(self, "请在目标设备手动完成敏感操作，或重新选择有效控件");
            return;
        }
        // Allow a lookup immediately followed by a click. A minimum interval
        // between commands made fast local MCP clients retry normal actions.
        let now = Instant::now();
        let recent = &mut self.assistant.recent;
        while recent
            .front()
            .is_some_and(|t| now.duration_since(*t) >= Duration::from_secs(1))
        {
            recent.pop_front();
        }
        if self.assistant.incoming.is_some() || recent.len() >= 12 {
            reject(self, "目标正在处理上一步，请稍后再试");
            return;
        }
        recent.push_back(now);
        self.events
            .send(json!({"kind":"agent_scan","request":request,"panel":panel}));
        self.assistant.incoming = Some(Incoming {
            peer: id.into(),
            epoch,
            request,
            panel,
            query,
            click,
            resolving: false,
            start: Instant::now(),
        });
    }
    fn reply_agent(&mut self, job: Incoming, reply: Reply) {
        if self.allowed_agent(&job.peer, &job.epoch) {
            self.tell(
                &job.peer,
                Message::AgentResult {
                    epoch: job.epoch,
                    request: job.request,
                    reply,
                },
            );
        }
    }
    pub fn resolve_agent(&mut self, v: &Value) -> Result<Value> {
        let job = self
            .assistant
            .incoming
            .as_ref()
            .filter(|j| !j.resolving && v["request"] == j.request)
            .context("操作已过期")?;
        ensure!(
            job.start.elapsed() < DEADLINE && self.allowed_agent(&job.peer, &job.epoch),
            "授权或共享状态已变化"
        );
        let items: Vec<Item> =
            serde_json::from_value(v["items"].clone()).context("控件列表错误")?;
        ensure!(
            items.len() <= 256
                && items
                    .iter()
                    .all(|e| e.key.len() <= 512 && e.label.len() <= 1024),
            "控件数据过多"
        );
        let job = self.assistant.incoming.take().unwrap();
        let done = json!({"ok":true,"index":-1});
        let context = v["context"].as_str().unwrap_or_default();
        // A payment or PIN keypad can appear in a generically titled host
        // window. Do not expose its digits or authorize unrelated-looking keys.
        let keypad = items
            .iter()
            .filter(|e| e.label.len() == 1 && e.label.as_bytes()[0].is_ascii_digit())
            .count()
            >= 6;
        if v["protected"] == true
            || protected(context)
            || (keypad && items.iter().any(|e| protected(&e.label)))
        {
            self.assistant.cache.remove(&job.peer);
            self.reply_agent(job, Reply::error("受保护窗口或敏感操作，请在本机手动完成"));
            return Ok(done);
        }
        let mut eligible = items
            .iter()
            .enumerate()
            .filter(|(_, e)| !e.key.is_empty() && allowed_label(&e.label));
        let mut fingerprint = DefaultHasher::new();
        context.hash(&mut fingerprint);
        let context = fingerprint.finish();
        let q = job.query.to_lowercase();
        if job.click {
            let by_ref = valid_ref(&q);
            let seen = self
                .assistant
                .cache
                .get(&job.peer)
                .filter(|s| {
                    s.panel == job.panel && s.context == context && s.created.elapsed() < REF_AGE
                })
                .and_then(|s| s.refs.get(&q));
            let hits: Vec<_> = eligible
                .clone()
                .filter(|(_, e)| {
                    if by_ref {
                        Some(*e) == seen
                    } else {
                        e.label.to_lowercase() == q
                    }
                })
                .collect();
            if by_ref && hits.len() != 1 {
                self.reply_agent(job, Reply::error("页面已变化，请重新查看"));
                return Ok(done);
            }
            if hits.len() == 1 {
                let index = hits[0].0;
                self.assistant.cache.clear();
                self.assistant.incoming = Some(Incoming {
                    resolving: true,
                    ..job
                });
                return Ok(json!({"ok":true,"index":index}));
            }
        }
        let previous = self.assistant.cache.remove(&job.peer).filter(|s| {
            s.panel == job.panel && s.context == context && s.created.elapsed() < REF_AGE
        });
        let mut refs = HashMap::new();
        let mut used = HashSet::new();
        let mut reply = Reply {
            ok: !job.click,
            ..Default::default()
        };
        for (_, item) in eligible
            .by_ref()
            .filter(|(_, e)| e.label.to_lowercase().contains(&q))
        {
            if !used.insert((&item.key, &item.label)) {
                continue;
            }
            if reply.items.len() == MAX_ROWS {
                reply.more = true;
                break;
            }
            let r = previous
                .as_ref()
                .and_then(|s| s.refs.iter().find(|(_, old)| *old == item))
                .map(|(r, _)| r.clone())
                .unwrap_or_else(|| format!("@{}", &token()[..12]));
            refs.insert(r.clone(), item.clone());
            reply.items.push((r, item.label.clone()));
        }
        reply.more |= v["more"] == true;
        if reply.items.is_empty() {
            reply.note = "没有找到匹配的按钮".into()
        } else if job.click {
            reply.note = "未点击，请从下方选择".into()
        }
        self.assistant.cache.insert(
            job.peer.clone(),
            Snapshot {
                panel: job.panel.clone(),
                context,
                created: Instant::now(),
                refs,
            },
        );
        self.reply_agent(job, reply);
        Ok(done)
    }
    pub fn finish_agent(&mut self, v: &Value) -> Result<()> {
        let j = self
            .assistant
            .incoming
            .as_ref()
            .filter(|j| j.resolving && v["request"] == j.request)
            .context("点击请求已失效")?;
        ensure!(
            j.start.elapsed() < DEADLINE && self.allowed_agent(&j.peer, &j.epoch),
            "授权或共享状态已变化"
        );
        let ok = v["success"] == true;
        let job = self.assistant.incoming.take().unwrap();
        self.reply_agent(
            job,
            if ok {
                Reply {
                    ok: true,
                    note: "已点击".into(),
                    ..Default::default()
                }
            } else {
                Reply::error("窗口已变化或不支持点击，请重新查找")
            },
        );
        Ok(())
    }
    pub fn receive_agent(&mut self, id: &str, epoch: &str, request: &str, reply: Reply) {
        if self.screen_off || self.guest(id) || !self.authorized(id, epoch) || !reply.checked() {
            return;
        }
        if let Some(r) = self.assistant.outgoing.as_mut().filter(|r| {
            r.peer == id
                && r.epoch == epoch
                && r.request == request
                && r.result.is_none()
                && r.start.elapsed() < DEADLINE
        }) {
            r.result = Some(reply);
            self.events.changed();
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn sensitive_controls_stay_local() {
        for key in [
            "确 认 付 款",
            "Pay now",
            "验证码 123456",
            "授权",
            "1234",
            "登录",
            "DELETE",
            "确定",
            "Send",
            "同 意",
            "https://domain.test",
            "a@example.com",
            "Admin access",
            "接收文件",
            "拒收",
        ] {
            assert!(!allowed_label(key), "{key}");
        }
        for key in ["下一页", "返回", "播放", "Search", "Skylight"] {
            assert!(allowed_label(key), "{key}");
        }
    }
}
