//! A guest is scoped to one approved connection. Never turn a reconnect,
//! a cached address or an old approval into another guest session.
use crate::{model::Saved, profiles::remove_device, state::State};
use anyhow::{ensure, Result};
use std::{
    borrow::Cow,
    collections::HashSet,
    time::{Duration, Instant},
};
pub const LIMIT: Duration = Duration::from_secs(2 * 60 * 60);

impl State {
    pub fn set_guest_mode(&mut self, temporary: bool) -> Result<()> {
        ensure!(
            self.pairing && !self.screen_off && !self.suspended,
            "请先打开添加设备"
        );
        if self.pair_temporary != temporary {
            // A displayed code and any approval buttons must belong to one mode.
            self.pairing_open(false)?;
            self.pair_temporary = temporary;
            self.pairing_open(true)?;
        }
        Ok(())
    }
    pub fn guest(&self, id: &str) -> bool {
        self.links.get(id).is_some_and(|p| p.temporary)
    }
    pub fn end_guest(&mut self, id: &str) -> Result<()> {
        let conn = self
            .links
            .get(id)
            .filter(|p| p.active && p.temporary)
            .map(|p| p.conn.stable_id());
        ensure!(conn.is_some(), "这不是临时连接");
        self.disconnected(id, conn.unwrap(), "临时连接已结束");
        Ok(())
    }
    pub fn expire_guests(&mut self, now: Instant) {
        let expired: Vec<_> = self
            .links
            .iter()
            .filter(|(_, p)| p.expires.is_some_and(|end| end <= now))
            .map(|(id, p)| (id.clone(), p.conn.stable_id()))
            .collect();
        for (id, conn) in expired {
            self.disconnected(&id, conn, "临时连接已到期");
        }
    }
    pub fn durable_settings(&self) -> Cow<'_, Saved> {
        let mut guests: HashSet<_> = self
            .links
            .iter()
            .filter(|(_, p)| p.active && p.temporary)
            .map(|(id, _)| id.clone())
            .collect();
        let mut saved = Cow::Borrowed(&self.saved);
        let l = &saved.layout;
        if guests.contains(&l.lead)
            || guests.contains(l.origin())
            || self.guest_base.is_some()
                && !self.leader()
                && !self.saved.trusted.contains_key(&l.lead)
        {
            if let Some(base) = &self.guest_base {
                let d = saved.to_mut();
                d.layout.clone_from(&base.layout);
                d.positions.clone_from(&base.positions);
                d.profiles.clone_from(&base.profiles);
            }
        }
        // Other followers can see a guest on the manager's map without ever
        // pairing with it. A remote map must never erase local trusted peers.
        let from_map: Vec<_> = saved
            .layout
            .guests
            .iter()
            .filter(|id| **id != self.me && !saved.trusted.contains_key(*id))
            .cloned()
            .collect();
        if !saved.layout.guests.is_empty() {
            saved.to_mut().layout.guests.clear()
        }
        guests.extend(from_map);
        for id in guests {
            let d = saved.to_mut();
            d.trusted.remove(&id);
            strip(d, &id);
        }
        saved
    }
    pub fn finish_guest(&mut self, id: &str) {
        self.reset();
        self.transfers.forget(id);
        self.recovering.remove(id);
        self.sleeping_peers.remove(id);
        self.saved.trusted.remove(id);
        let restore = self.saved.layout.lead == id
            || self.saved.layout.origin() == id
            || (!self.leader() && !self.saved.trusted.contains_key(&self.saved.layout.lead));
        if restore {
            if let Some(base) = &self.guest_base {
                self.saved.layout.clone_from(&base.layout);
                self.saved.positions.clone_from(&base.positions);
                if !self.leader() && !self.saved.trusted.contains_key(&self.saved.layout.lead) {
                    self.saved.layout.lead = self.me.clone();
                    self.saved.layout.source.clear();
                    self.saved.layout.paused = true;
                }
            }
            self.lead_ready = self.leader();
            self.undo = None;
        }
        strip(&mut self.saved, id);
        if !self.links.values().any(|p| p.temporary && p.active) {
            self.guest_base = None;
        }
        if !self.closed {
            if self.leader() {
                if restore {
                    let _ = self.load_arrangement();
                }
                self.rebuild(true);
            } else {
                self.tell(
                    &self.saved.layout.lead,
                    crate::model::Message::RequestLayout,
                );
            }
            self.broadcast(crate::model::Message::Info(self.info()));
        }
        self.persist();
        self.notify("临时连接已结束，已移除本次配对");
    }
}
fn strip(d: &mut Saved, id: &str) {
    d.tablet_sleep.remove(id);
    let l = &mut d.layout;
    l.guests.retain(|g| g != id);
    l.screens.retain(|s| s.node != id);
    if l.source == id {
        l.source.clear();
        l.paused = true;
        l.profile_name.clear();
    }
    if l.target == id {
        l.target.clear();
    }
    let prefix = format!("{id}/");
    d.positions.retain(|key, _| !key.starts_with(&prefix));
    remove_device(&mut d.profiles, id);
}
