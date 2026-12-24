//! Clipboard policy is based on explicit actions and focus changes. Never
//! simulate a copy/paste shortcut, watch keystrokes, or periodically rewrite
//! a clipboard. WeType can remain the sole automatic text synchronizer.
use sha2::{Digest, Sha256};
use std::collections::VecDeque;
use std::time::{Duration, Instant};
#[derive(Default)]
pub struct Recent {
    remote: VecDeque<([u8; 32], Instant)>,
    sent: VecDeque<(String, [u8; 32], Instant)>,
}
pub fn digest(k: &str, b: &[u8]) -> [u8; 32] {
    let mut h = Sha256::new();
    h.update(k.as_bytes());
    h.update([0]);
    h.update(b);
    h.finalize().into()
}
impl Recent {
    pub fn received(&mut self, hash: [u8; 32]) -> bool {
        self.trim();
        if self.remote.iter().any(|(d, _)| *d == hash) {
            return false;
        }
        self.remote.push_back((hash, Instant::now()));
        true
    }
    pub fn should_send(&mut self, to: &str, hash: [u8; 32], manual: bool) -> bool {
        self.trim();
        if !manual
            && (self.remote.iter().any(|(d, _)| *d == hash)
                || self.sent.iter().any(|(id, d, _)| id == to && *d == hash))
        {
            return false;
        }
        self.sent.push_back((to.into(), hash, Instant::now()));
        true
    }
    fn trim(&mut self) {
        let age = Duration::from_secs(45);
        while self.remote.len() >= 64
            || self
                .remote
                .front()
                .is_some_and(|(_, time)| time.elapsed() > age)
        {
            self.remote.pop_front();
        }
        while self.sent.len() >= 64
            || self
                .sent
                .front()
                .is_some_and(|(_, _, time)| time.elapsed() > age)
        {
            self.sent.pop_front();
        }
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    use crate::model::Prefs;
    #[test]
    fn wetype_manual_text_allows_image_file_independently() {
        let mut prefs = Prefs {
            clipboard: true,
            drop: true,
            ..Default::default()
        };
        assert!(!prefs.accepts("text", false));
        assert!(prefs.accepts("text", true));
        assert!(prefs.accepts("image", false) && prefs.accepts("files", false));
        prefs.clipboard = false;
        assert!(!prefs.accepts("text", true));
        assert!(prefs.accepts("drop", false));
    }
    #[test]
    fn external_history_rewrites_do_not_echo() {
        let mut recent = Recent::default();
        let t = digest("text", "正在输入 中文🙂".as_bytes());
        assert!(recent.received(t));
        assert!(!recent.received(t));
        assert!(!recent.should_send("mac", t, false));
        assert!(recent.should_send("mac", t, true));
        let other = digest("text", b"another");
        assert!(recent.should_send("tab", other, false));
        assert!(!recent.should_send("tab", other, false));
        assert!(recent.should_send("pc", other, false));
    }
}
