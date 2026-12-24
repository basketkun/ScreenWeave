//! Single-use, short-lived pairing. Use RustCrypto's SPAKE2 implementation.
//! Only protocol messages and channel-bound confirmations go on the wire.
//! The four digits are never encoded in a Hello, discovery record or Saved.
use crate::model::{Link, Message};
use crate::state::State;
use anyhow::{ensure, Context, Result};
use rand::{rngs::OsRng, Rng};
use ring::hmac;
use spake2::{Ed25519Group, Identity, Password, Spake2};
use std::time::{Duration, Instant};

const WINDOW: Duration = Duration::from_secs(90);
const MAX_TRIES: u8 = 3;

pub struct Code {
    digits: String,
    deadline: Instant,
    remaining: u8,
}
impl Code {
    fn new() -> Self {
        Self {
            digits: format!("{:04}", OsRng.gen_range(0..10000)),
            deadline: Instant::now() + WINDOW,
            remaining: MAX_TRIES,
        }
    }
    fn current(&self) -> bool {
        Instant::now() < self.deadline
    }
}
pub enum Exchange {
    Initiator(Box<Spake2<Ed25519Group>>),
    Responder(hmac::Key),
}

fn confirmation(key: &hmac::Key, link: &Link, role: u8, proof: Option<&[u8]>) -> Result<Vec<u8>> {
    let mut context = [0u8; 33];
    link.conn
        .export_keying_material(
            &mut context[1..],
            b"EXPORTER-ScreenWeave-quick-pair-v1",
            b"",
        )
        .map_err(|_| anyhow::anyhow!("无法验证此次连接"))?;
    context[0] = role;
    if let Some(tag) = proof {
        hmac::verify(key, &context, tag).map_err(|_| anyhow::anyhow!("配对码不正确"))?;
        Ok(Vec::new())
    } else {
        Ok(hmac::sign(key, &context).as_ref().to_vec())
    }
}
fn finish(spake: Spake2<Ed25519Group>, msg: &[u8]) -> Result<hmac::Key> {
    ensure!(msg.len() == 33, "配对请求无效");
    let secret = spake
        .finish(msg)
        .map_err(|_| anyhow::anyhow!("配对请求无效"))?;
    Ok(hmac::Key::new(hmac::HMAC_SHA256, &secret))
}

impl State {
    pub fn pairing_open(&mut self, enabled: bool) -> Result<()> {
        if enabled {
            ensure!(!self.suspended && !self.screen_off, "请先解锁本机");
            if !self.pairing {
                self.pair_code = Some(Code::new());
            }
        } else {
            self.pair_temporary = false;
            self.clear_pin();
            // Cancel pending manual approvals as well. Remove them synchronously so a
            // queued reply cannot activate a new peer after the sheet closes.
            self.links.retain(|id, link| {
                if link.active || self.saved.trusted.contains_key(id) {
                    return true;
                }
                link.close();
                false
            });
        }
        self.pairing = enabled;
        self.events.changed();
        Ok(())
    }
    fn clear_pin(&mut self) {
        self.pair_code = None;
        for link in self.links.values_mut() {
            link.exchange = None;
        }
    }
    pub fn expire_pin(&mut self) {
        if self.pair_code.as_ref().is_some_and(|p| !p.current()) {
            self.clear_pin();
            self.events.changed();
        }
    }
    pub fn refresh_pin(&mut self) -> Result<()> {
        ensure!(
            self.pairing && !self.screen_off && !self.suspended,
            "请先打开添加设备"
        );
        self.clear_pin();
        self.pair_code = Some(Code::new());
        self.events.changed();
        Ok(())
    }
    pub fn pin_display(&self) -> &str {
        self.pair_code
            .as_ref()
            .filter(|c| c.current() && c.remaining != 0)
            .map(|c| c.digits.as_str())
            .unwrap_or("")
    }
    pub fn approve(&mut self, id: &str) -> Result<()> {
        let lead = if self.saved.trusted.is_empty() {
            String::new()
        } else {
            self.saved.layout.lead.clone()
        };
        let link = self.links.get_mut(id).context("配对请求已过期")?;
        ensure!(
            !link.active && !link.approved && !self.screen_off && !self.suspended,
            "配对请求已过期"
        );
        link.approved = true;
        link.exchange = None;
        ensure!(link.send(Message::Approve { lead }), "对方已断开");
        self.activate(id)?;
        self.events.changed();
        Ok(())
    }
    pub fn verify_pin(&mut self, id: &str, digits: &str) -> Result<()> {
        ensure!(!self.screen_off && !self.suspended, "请先解锁本机");
        ensure!(
            digits.len() == 4 && digits.as_bytes().iter().all(u8::is_ascii_digit),
            "请输入四位数字"
        );
        let link = self.links.get_mut(id).context("连接已结束")?;
        ensure!(
            link.quick
                && link.outbound
                && !link.active
                && !link.approved
                && !link.accepted
                && link.exchange.is_none()
                && link.opened.elapsed() < WINDOW,
            "请重新连接，或改用两端核对"
        );
        let (spake, data) = Spake2::<Ed25519Group>::start_a(
            &Password::new(digits.as_bytes()),
            &Identity::new(self.me.as_bytes()),
            &Identity::new(id.as_bytes()),
        );
        link.exchange = Some(Exchange::Initiator(Box::new(spake)));
        ensure!(link.send(Message::PinStart { data }), "对方已离线");
        self.events.changed();
        Ok(())
    }
    pub fn pin_message(&mut self, id: &str, m: Message) -> Result<()> {
        let link = self.links.get_mut(id).context("连接已结束")?;
        ensure!(
            link.quick
                && !link.active
                && !link.approved
                && !self.screen_off
                && !self.suspended
                && link.opened.elapsed() < WINDOW,
            "请重新连接"
        );
        match m {
            Message::PinStart { data } => {
                ensure!(
                    !link.outbound && self.pairing && !link.accepted && link.exchange.is_none(),
                    "配对已开始"
                );
                let Some(pin) = self
                    .pair_code
                    .as_mut()
                    .filter(|c| c.current() && c.remaining > 0)
                else {
                    link.send(Message::PinFailed);
                    self.notify("四位码已过期或尝试次数已用完，请刷新");
                    return Ok(());
                };
                pin.remaining -= 1;
                let (spake, reply) = Spake2::<Ed25519Group>::start_b(
                    &Password::new(pin.digits.as_bytes()),
                    &Identity::new(id.as_bytes()),
                    &Identity::new(self.me.as_bytes()),
                );
                let key = finish(spake, &data)?;
                let proof = confirmation(&key, link, b'B', None)?;
                link.exchange = Some(Exchange::Responder(key));
                link.send(Message::PinReply { data: reply, proof });
                self.events.changed()
            }
            Message::PinReply { data, proof } => {
                let Some(Exchange::Initiator(spake)) = link.exchange.take() else {
                    anyhow::bail!("验证已失效")
                };
                let key = finish(*spake, &data)?;
                if confirmation(&key, link, b'B', Some(&proof)).is_err() {
                    link.send(Message::PinFailed);
                    self.notify("配对码不正确，请查看对方当前的四位码");
                    return Ok(());
                }
                let proof = confirmation(&key, link, b'A', None)?;
                ensure!(link.send(Message::PinFinish { proof }), "对方已离线");
                self.approve(id)?
            }
            Message::PinFinish { proof } => {
                let Some(Exchange::Responder(key)) = link.exchange.take() else {
                    anyhow::bail!("验证已失效")
                };
                ensure!(
                    self.pairing && self.pair_code.as_ref().is_some_and(Code::current),
                    "四位码已过期"
                );
                if confirmation(&key, link, b'A', Some(&proof)).is_err() {
                    link.send(Message::PinFailed);
                    self.notify("未能验证配对码");
                    return Ok(());
                }
                self.clear_pin();
                self.approve(id)?
            }
            Message::PinFailed => {
                link.exchange = None;
                self.notify("配对未完成，请核对数字或刷新对方的四位码")
            }
            _ => anyhow::bail!("配对操作无效"),
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn four_digits_and_deadline() {
        let mut gate = Code::new();
        assert!(
            gate.current()
                && gate.digits.len() == 4
                && gate.digits.as_bytes().iter().all(u8::is_ascii_digit)
        );
        gate.deadline = Instant::now();
        assert!(!gate.current());
    }
}
