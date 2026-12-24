//! Each keyboard/mouse origin owns its own named arrangements. Only the
//! current leader edits them. A normal layout announcement carries the name
//! and active screens, never the library of inactive arrangements.
use crate::{
    geometry::{check, reconcile, Display, Screen},
    model::{clean_name, token, valid_id, Id},
    state::State,
};
use anyhow::{ensure, Context, Result};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::collections::{BTreeMap, HashMap, HashSet};

pub type Catalog = BTreeMap<Id, Profiles>;
type Slots = BTreeMap<String, (i32, i32, i32, i32)>;
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct Profile {
    id: String,
    name: String,
    // Width and height let us retain adjoining edges after a rotation.
    // Legacy positions for unplugged panels have no known dimensions yet.
    slots: Slots,
}
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct Profiles {
    active: String,
    items: Vec<Profile>,
}
const MAX_PROFILES: usize = 16;
const MAX_BYTES: usize = 620_000;

fn valid_name(s: &str) -> bool {
    !s.is_empty() && s.chars().count() <= 32 && clean_name(s) == s
}
impl Profiles {
    fn new(slots: Slots) -> Self {
        let active = token();
        Self {
            active: active.clone(),
            items: vec![Profile {
                id: active,
                name: "默认排列".into(),
                slots,
            }],
        }
    }
    fn current(&self) -> &Profile {
        self.items
            .iter()
            .find(|p| p.id == self.active)
            .expect("validated active arrangement")
    }
}
pub fn validate(catalog: &Catalog) -> Result<()> {
    ensure!(
        serde_json::to_vec(catalog)?.len() <= MAX_BYTES,
        "屏幕方案过多，请先删除不用的方案"
    );
    for (node, set) in catalog {
        ensure!(
            valid_id(node) && (1..=MAX_PROFILES).contains(&set.items.len()),
            "屏幕方案列表无效"
        );
        let mut ids = HashSet::new();
        let mut names = HashSet::new();
        for p in &set.items {
            ensure!(
                p.id.len() == 32
                    && p.id.as_bytes().iter().all(u8::is_ascii_hexdigit)
                    && ids.insert(&p.id)
                    && valid_name(&p.name)
                    && names.insert(&p.name),
                "屏幕方案标识或名称无效"
            );
            for (key, &(x, y, w, h)) in &p.slots {
                ensure!(
                    key.split_once('/').is_some_and(|(node, id)| valid_id(node)
                        && !id.is_empty()
                        && id.len() <= 220)
                        && x.unsigned_abs() <= 2_000_000
                        && y.unsigned_abs() <= 2_000_000
                        && ((w == 0 && h == 0)
                            || (32..=65536).contains(&w) && (32..=65536).contains(&h)),
                    "屏幕方案坐标无效"
                );
            }
        }
        ensure!(ids.contains(&set.active), "当前屏幕方案不存在");
    }
    Ok(())
}
pub fn remove_device(catalog: &mut Catalog, id: &str) {
    catalog.remove(id);
    let prefix = format!("{id}/");
    for set in catalog.values_mut() {
        for p in &mut set.items {
            p.slots.retain(|key, _| !key.starts_with(&prefix));
        }
    }
}

impl State {
    fn snapshot(&self) -> Slots {
        let mut slots = Slots::new();
        for (key, &(x, y)) in &self.saved.positions {
            if key
                .split_once('/')
                .is_some_and(|(node, id)| valid_id(node) && !id.is_empty() && id.len() <= 220)
                && x.unsigned_abs() <= 2_000_000
                && y.unsigned_abs() <= 2_000_000
            {
                slots.insert(key.clone(), (x, y, 0, 0));
            }
        }
        for s in &self.saved.layout.screens {
            slots.insert(format!("{}/{}", s.node, s.id), (s.x, s.y, s.w, s.h));
        }
        slots
    }
    pub(crate) fn save_arrangement(&mut self) {
        let origin = self.saved.layout.origin().to_owned();
        let mut slots = self.snapshot();
        if let Some(set) = self.saved.profiles.get(&origin) {
            for (k, v) in &mut slots {
                if v.2 == 0 {
                    if let Some(old) = set.current().slots.get(k) {
                        v.2 = old.2;
                        v.3 = old.3;
                    }
                }
            }
        }
        let old = self.saved.profiles.get(&origin).cloned();
        let set = self
            .saved
            .profiles
            .entry(origin.clone())
            .or_insert_with(|| Profiles::new(Slots::new()));
        let p = set.items.iter_mut().find(|p| p.id == set.active).unwrap();
        p.slots = slots;
        self.saved.layout.profile_name.clone_from(&p.name);
        if serde_json::to_vec(&self.saved.profiles).map_or(true, |b| b.len() > MAX_BYTES) {
            if let Some(prev) = old {
                self.saved.profiles.insert(origin, prev);
            } else {
                self.saved.profiles.remove(&origin);
            }
            self.notify("方案库已满，本次仅保存当前排列。请删除不用的方案");
        }
    }
    pub(crate) fn profile_view(&self) -> Value {
        let l = &self.saved.layout;
        let Some(set) = self
            .saved
            .profiles
            .get(l.origin())
            .filter(|_| self.leader())
        else {
            return json!({"origin": l.origin(), "name":l.profile_name,"active":"","items":[]});
        };
        let items: Vec<Value> = set
            .items
            .iter()
            .map(|p| json!({"id":p.id,"name":p.name}))
            .collect();
        json!({"origin":l.origin(),"name":set.current().name,"active":set.active,"items":items})
    }
    /// Limit restoration to panels we can actually control. Keep the other
    /// slots for reconnect, and let reconcile place genuinely new panels.
    pub(crate) fn load_arrangement(&mut self) -> Result<()> {
        self.undo = None;
        let Some(set) = self.saved.profiles.get(self.saved.layout.origin()) else {
            // First use of this source inherits what the user can see.
            return Ok(());
        };
        let p = set.current();
        let mut old = Vec::new();
        let mut nodes = BTreeMap::<Id, Vec<Display>>::new();
        let positions: HashMap<_, _> = p
            .slots
            .iter()
            .map(|(key, &(x, y, _, _))| (key.clone(), (x, y)))
            .collect();
        for panel in &self.saved.layout.screens {
            let key = format!("{}/{}", panel.node, panel.id);
            let (x, y) = if let Some(&(x, y, w, h)) = p.slots.get(&key) {
                if w > 0 {
                    old.push(Screen {
                        x,
                        y,
                        w,
                        h,
                        ..panel.clone()
                    });
                }
                (x, y)
            } else {
                (panel.x, panel.y)
            };
            nodes.entry(panel.node.clone()).or_default().push(Display {
                id: panel.id.clone(),
                x,
                y,
                w: panel.w,
                h: panel.h,
                ..Display::default()
            });
        }
        let mut screens = reconcile(&old, &nodes.into_iter().collect::<Vec<_>>(), &positions);
        screens.sort_by(|a, b| (&a.node, &a.id).cmp(&(&b.node, &b.id)));
        check(&screens)?;
        self.saved.positions = positions;
        self.saved.layout.screens = screens;
        self.saved.layout.profile_name.clone_from(&p.name);
        Ok(())
    }
    pub(crate) fn edit_profile(&mut self, op: &str, v: &Value) -> Result<()> {
        ensure!(self.leader(), "请在主设备上管理屏幕方案");
        let origin = self.saved.layout.origin().to_owned();
        ensure!(
            v.get("origin").is_none() || v["origin"] == origin,
            "键鼠来源已切换，请重试"
        );
        let mut set = self
            .saved
            .profiles
            .get(&origin)
            .context("当前方案尚未就绪")?
            .clone();
        let id = v["id"].as_str().unwrap_or_default();
        let name = v["name"].as_str().unwrap_or_default().trim();
        if op == "profile_create" || op == "profile_rename" {
            ensure!(valid_name(name), "请输入 1 至 32 个字符的方案名");
            ensure!(
                !set.items
                    .iter()
                    .any(|p| p.name == name && (op == "profile_create" || p.id != id)),
                "此来源已有同名方案"
            );
        }
        match op {
            "profile_create" => {
                ensure!(
                    set.items.len() < MAX_PROFILES,
                    "每台来源设备最多保存 16 套排列"
                );
                let mut p = set.current().clone();
                p.id = token();
                p.name = name.into();
                set.active.clone_from(&p.id);
                set.items.push(p);
            }
            "profile_rename" => {
                set.items
                    .iter_mut()
                    .find(|p| p.id == id)
                    .context("方案不存在")?
                    .name = name.into()
            }
            "profile_select" => {
                ensure!(set.items.iter().any(|p| p.id == id), "方案不存在");
                if set.active == id {
                    return Ok(());
                }
                set.active = id.into();
            }
            "profile_delete" => {
                ensure!(set.items.len() > 1, "每台来源设备至少保留一套排列");
                let idx = set
                    .items
                    .iter()
                    .position(|p| p.id == id)
                    .context("方案不存在")?;
                set.items.remove(idx);
                if set.active == id {
                    set.active.clone_from(&set.items[0].id)
                }
            }
            _ => anyhow::bail!("未知的方案操作"),
        }
        let prev = self.saved.profiles.insert(origin.clone(), set).unwrap();
        let switched = self.saved.profiles[&origin].active != prev.active;
        if let Err(e) = validate(&self.saved.profiles).and_then(|_| {
            if switched {
                self.load_arrangement()
            } else {
                Ok(())
            }
        }) {
            self.saved.profiles.insert(origin, prev);
            return Err(e);
        }
        self.update_layout();
        self.notify("屏幕方案已保存");
        Ok(())
    }
}
