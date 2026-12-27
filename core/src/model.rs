use crate::geometry::{Display, Screen};
use quinn::Connection;
use serde::{Deserialize, Serialize};
use std::{
    collections::{BTreeMap, HashMap},
    net::SocketAddr,
    path::PathBuf,
    time::Instant,
};
use tokio::sync::mpsc;

pub type Id = String;
pub fn token() -> String {
    hex::encode(rand::random::<[u8; 16]>())
}
pub fn valid_id(id: &str) -> bool {
    id.len() == 64 && id.as_bytes().iter().all(u8::is_ascii_hexdigit)
}
// Public, one-display-sleep correlation value. It conveys no authority.
pub fn valid_wake_hint(value: &str) -> bool {
    value.len() == 16 && value.as_bytes().iter().all(u8::is_ascii_hexdigit)
}
pub fn clean_name(s: &str) -> String {
    s.chars()
        .filter(|c| !c.is_control() && !matches!(c,'\u{202a}'..='\u{202e}'|'\u{2066}'..='\u{2069}'))
        .take(56)
        .collect::<String>()
        .trim()
        .to_owned()
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
#[serde(default)]
pub struct Prefs {
    /// Only active, paired input sources may send input.
    pub control: bool,
    /// Applied once at permanent pairing. Existing grants are independent.
    pub agent_for_new: bool,
    pub clipboard: bool,
    pub text: bool,
    pub image: bool,
    pub files: bool,
    pub drop: bool,
    /// Local policy for new inbox offers only. Never advertised as a peer capability.
    pub auto_accept_files: bool,
    pub manual_text: bool,
    pub adapt_keys: bool,
    pub edge_delay_ms: u16,
    pub corner_size: u16,
    pub scroll_lock: bool,
    pub inbox: PathBuf,
}
impl Default for Prefs {
    fn default() -> Self {
        Self {
            control: false,
            agent_for_new: true,
            clipboard: false,
            text: true,
            image: true,
            files: true,
            drop: false,
            auto_accept_files: false,
            manual_text: true,
            adapt_keys: true,
            edge_delay_ms: 0,
            corner_size: 0,
            scroll_lock: true,
            inbox: PathBuf::new(),
        }
    }
}
impl Prefs {
    pub fn accepts(&self, k: &str, manual: bool) -> bool {
        match k {
            "drop" => self.drop,
            "text" => self.clipboard && self.text && (manual || !self.manual_text),
            "image" => self.clipboard && self.image,
            "files" => self.clipboard && self.files,
            _ => false,
        }
    }
}
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
#[serde(default)]
pub struct Layout {
    pub lead: Id,
    pub source: Id,
    pub target: Id,
    pub paused: bool,
    pub mouse: bool,
    pub keys: bool,
    pub screens: Vec<Screen>,
    pub profile_name: String,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub guests: Vec<Id>,
    pub epoch: String,
}
impl Default for Layout {
    fn default() -> Self {
        Self {
            lead: String::new(),
            source: String::new(),
            target: String::new(),
            paused: true,
            mouse: true,
            keys: true,
            screens: vec![],
            profile_name: String::new(),
            guests: Vec::new(),
            epoch: token(),
        }
    }
}
impl Layout {
    pub fn origin(&self) -> &str {
        if self.source.is_empty() {
            &self.lead
        } else {
            &self.source
        }
    }
}
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct Device {
    pub name: String,
    pub os: String,
    pub addr: SocketAddr,
}
/// A discovery subscription for one Android display sleep. Never persist
/// a pending edge, connection, input, or permission to light the display.
#[derive(Debug, Default, Clone, Serialize, Deserialize)]
#[serde(default)]
pub struct TabletSleep {
    pub marker: String,
    pub expires_at: u64,
}

#[derive(Debug, Default, Clone, Serialize, Deserialize)]
#[serde(default)]
pub struct Saved {
    // Missing fields on upgrades must never enable new sharing.
    pub first_pair_defaults: bool,
    pub first_pair_overrides: std::collections::BTreeSet<String>,
    pub first_pair_start: bool,
    pub login_device: Id,
    // An explicit off or a forgotten source must survive future pairing.
    pub login_mouse_configured: bool,
    pub agent_allowed: std::collections::BTreeSet<Id>,
    pub agent_local: bool,
    pub trusted: BTreeMap<Id, Device>,
    #[serde(skip_serializing_if = "BTreeMap::is_empty")]
    pub tablet_sleep: BTreeMap<Id, TabletSleep>,
    pub prefs: Prefs,
    pub layout: Layout,
    pub positions: HashMap<String, (i32, i32)>,
    pub profiles: crate::profiles::Catalog,
    pub name: String,
}
impl Saved {
    // Preview and commit the same settings. Explicit choices include writing
    // the current value, e.g. turning off a switch before the first pairing.
    pub fn paired_prefs(&self) -> Prefs {
        let mut p = self.prefs.clone();
        if self.first_pair_defaults && self.trusted.is_empty() {
            let configured = &self.first_pair_overrides;
            if !configured.contains("control") {
                p.control = true;
            }
            if !configured.contains("clipboard") {
                p.clipboard = true;
            }
            if !configured.contains("manual_text") {
                p.manual_text = false;
            }
            if !configured.contains("files") {
                p.files = false;
            }
        }
        p
    }
}
#[derive(Clone, Serialize, Deserialize, Default)]
#[serde(default)]
pub struct Config {
    pub dir: PathBuf,
    pub inbox: PathBuf,
    pub name: String,
    pub os: String,
    pub addr: String,
    pub identity: String,
    pub displays: Vec<Display>,
    pub discover: Option<bool>,
    pub receiver_ready: Option<bool>,
    /// Receiving-only TV builds do not set up remote lock-screen control.
    pub television: bool,
    /// Only front ends that can show and accept one pending offer opt in.
    pub file_inbox: bool,
    /// Boot/login-screen host core. Never publishes a local Agent port.
    #[serde(default)]
    pub login_host: bool,
}
#[derive(Clone, Debug, Serialize, Deserialize)]
pub struct Hello {
    pub version: u16,
    #[serde(default)]
    pub temporary: Option<bool>,
    #[serde(default)]
    pub remembered: bool,
    #[serde(default)]
    pub quick: bool,
    pub name: String,
    pub os: String,
}
#[derive(Clone, Debug, Serialize, Deserialize, PartialEq)]
pub struct Info {
    #[serde(default)]
    pub locked: bool,
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub login_session: String,
    #[serde(default)]
    pub agent: bool,
    // Capability and consent are independent. Older peers only advertise
    // capability and still make their own authorization decision on receipt.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub agent_granted: Option<bool>,
    pub displays: Vec<Display>,
    pub lead: Id,
    #[serde(default)]
    pub screen_off: bool,
    #[serde(default)]
    pub can_handoff: bool,
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub file_inbox: bool,
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub file_folders: bool,
    #[serde(default)]
    pub mouse_actions: bool,
    #[serde(default)]
    pub wake_display: bool,
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub wake_hint: String,
    // A short-lived denial on this peer only. No window name or title.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub pointer_blocked: bool,
    /// Windows login screen can receive manual keyboard and mouse input from
    /// the current layout source. It never enables clipboard, files or Agent.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub login_input: bool,
    pub control: bool,
    pub halted: bool,
    pub clipboard: bool,
    pub manual_text: bool,
    pub text: bool,
    pub image: bool,
    pub files: bool,
    pub drop: bool,
}
impl Info {
    pub fn allows(&self, k: &str, manual: bool) -> bool {
        !self.halted
            && match k {
                "inbox" => manual && self.file_inbox && !self.locked && !self.screen_off,
                "drop" => self.drop,
                "image" => self.image && self.clipboard,
                "files" => self.files && self.clipboard,
                "text" => self.text && self.clipboard && (manual || !self.manual_text),
                _ => false,
            }
    }
}
#[derive(Clone, Debug, Serialize, Deserialize, PartialEq)]
pub struct Item {
    pub name: String,
    pub size: u64,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub folder: Option<Folder>,
}
#[derive(Clone, Debug, Default, Serialize, Deserialize, PartialEq)]
pub struct Folder {
    pub files: u32,
    pub folders: u32,
}
#[derive(Clone, Debug, Serialize, Deserialize)]
pub struct Offer {
    pub id: String,
    pub kind: String,
    pub items: Vec<Item>,
    pub manual: bool,
}
#[derive(Clone, Debug, Serialize, Deserialize)]
pub struct Input {
    // Missing on older peers and deliberately absent for device shortcuts.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub edge_entry: bool,
    // Older peers and generated shortcut chords never opt into secure typing.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub manual_key: bool,
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub login_session: String,
    pub seq: u64,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub after_button: Option<u64>,
    pub focus: u64,
    pub action: String,
    pub screen: String,
    pub x: f64,
    pub y: f64,
    pub code: i32,
    pub down: bool,
    pub dx: f64,
    pub dy: f64,
}
#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(tag = "t", rename_all = "snake_case")]
pub enum Message {
    Agent {
        epoch: String,
        request: String,
        panel: String,
        click: bool,
        query: String,
    },
    AgentResult {
        epoch: String,
        request: String,
        reply: crate::assistant::Reply,
    },
    Hello(Hello),
    PinStart {
        data: Vec<u8>,
    },
    PinReply {
        data: Vec<u8>,
        proof: Vec<u8>,
    },
    PinFinish {
        proof: Vec<u8>,
    },
    PinFailed,
    Approve {
        lead: Id,
    },
    Reject,
    Info(Info),
    Layout(Layout),
    Ack {
        epoch: String,
    },
    Heartbeat {
        epoch: String,
    },
    Handover {
        layout: Layout,
        #[serde(default, skip_serializing_if = "BTreeMap::is_empty")]
        profiles: crate::profiles::Catalog,
    },
    RequestLead,
    SelectLead {
        epoch: String,
        target: Id,
    },
    RequestLayout,
    WakeDisplay {
        epoch: String,
    },
    Identify,
    Input {
        epoch: String,
        event: Input,
    },
    FocusAck {
        epoch: String,
        focus: u64,
    },
    ShareTo {
        epoch: String,
        to: Id,
    },
    Text {
        epoch: String,
        value: String,
        manual: bool,
    },
    Offer {
        epoch: String,
        offer: Offer,
    },
    Get {
        epoch: String,
        id: String,
    },
    Cancel {
        epoch: String,
        id: String,
    },
    Done {
        epoch: String,
        id: String,
        ok: bool,
    },
    // Compatibility with old peers. Never arm an input handoff for a file.
    DragTarget {},
    Exit,
}
pub struct Link {
    #[cfg(not(target_os = "android"))]
    pub file_menu_nonce: String,
    pub conn: Connection,
    pub bluetooth: bool,
    pub temporary: bool,
    pub expires: Option<Instant>,
    pub out: mpsc::Sender<Message>,
    pub dev: Device,
    pub code: String,
    pub quick: bool,
    pub exchange: Option<crate::pairing::Exchange>,
    pub preferred: bool,
    pub outbound: bool,
    pub approved: bool,
    pub accepted: bool,
    pub active: bool,
    pub info: Option<Info>,
    pub ack: String,
    pub remote_lead: Id,
    pub opened: Instant,
    pub alive: Instant,
}
impl Link {
    pub fn send(&self, m: Message) -> bool {
        if self.out.try_send(m).is_ok() {
            true
        } else {
            self.conn.close(1u32.into(), b"retry");
            false
        }
    }
    pub fn close(&self) {
        self.conn.close(0u32.into(), b"closed")
    }
}
#[derive(Clone, Debug, Serialize)]
pub struct Candidate {
    pub id: String,
    pub name: String,
    pub os: String,
    pub addr: SocketAddr,
}
