//! Local, ephemeral Finder / Explorer destinations. A captured menu action
//! belongs to exactly one live link, one layout and one displayed recipient.
use super::*;
use serde::Serialize;
use unicode_normalization::UnicodeNormalization;

#[derive(Serialize)]
pub(crate) struct FileTarget {
    #[serde(skip)]
    peer: Id,
    ticket: String,
    label: String,
    folders: bool,
}

fn label(name: &str) -> String {
    // One label on both desktops. It must also be safe as a .lnk leaf name.
    let text: String = clean_name(name)
        .nfkc()
        .filter(|c| !c.is_control() && !matches!(c, '\u{200b}'..='\u{200f}' | '\u{feff}'))
        .map(|c| {
            if r#"<>:"/\|?*%〔〕"#.contains(c) {
                ' '
            } else {
                c
            }
        })
        .take(40)
        .collect();
    let text = text
        .trim_matches(['.', ' '])
        .split_whitespace()
        .collect::<Vec<_>>()
        .join(" ");
    if text.is_empty() {
        "设备".to_owned()
    } else {
        text
    }
}

impl State {
    pub(crate) fn file_targets(&self) -> Vec<FileTarget> {
        let mut result = Vec::new();
        let mut labels = HashMap::new();
        // Reserve names for all paired devices, including the offline ones.
        for (id, device) in &self.saved.trusted {
            if self.guest(id) || !valid_id(id) {
                continue;
            }
            let base = label(&device.name);
            labels
                .entry(base.to_lowercase())
                .or_insert_with(Vec::new)
                .push(id);
        }
        for (id, device) in &self.saved.trusted {
            if !valid_id(id) || self.file_route(id, "inbox").is_err() {
                continue;
            }
            let Some(link) = self.links.get(id) else {
                continue;
            };
            let mut name = label(&device.name);
            let Some(group) = labels.get(&name.to_lowercase()) else {
                continue;
            };
            if group.len() > 1 {
                let n = (5..=id.len())
                    .find(|n| {
                        group
                            .iter()
                            .all(|other| *other == id || other[..*n] != id[..*n])
                    })
                    .unwrap_or(id.len());
                name = format!("{name}〔{}〕", &id[..n]);
            }
            let folders = self.folder_peer(id);
            let mut hash = Sha256::new();
            hash.update(&link.file_menu_nonce);
            hash.update(self.saved.layout.epoch.as_bytes());
            hash.update([u8::from(folders)]);
            hash.update(name.as_bytes());
            result.push(FileTarget {
                peer: id.clone(),
                ticket: hex::encode(&hash.finalize()[..16]),
                label: name,
                folders,
            });
        }
        result.sort_by_cached_key(|target| target.label.to_lowercase());
        result
    }

    pub(crate) fn file_recipient(&self, ticket: &str) -> Result<Id> {
        self.file_targets()
            .into_iter()
            .find(|item| item.ticket == ticket)
            .map(|item| item.peer)
            .context("设备已离线或连接已变化，未发送。请重新打开右键菜单。")
    }
}

#[test]
fn shell_labels_are_plain_filename_components() {
    assert_eq!(label("  ../a:b*?＜Ｃ＞% \u{202e} "), "a b C");
    assert_eq!(label("..\\.."), "设备");
    assert_eq!(label("资料 & 摘要"), "资料 & 摘要");
    assert!(label(&"书".repeat(80)).chars().count() <= 40);
}
