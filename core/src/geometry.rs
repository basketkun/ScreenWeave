//! Mapping between native logical pixels and the user's shared desk.
//! System coordinates never change when a user rearranges shared screens.
use anyhow::{bail, ensure, Result};
use serde::{Deserialize, Serialize};
use std::collections::{HashMap, HashSet};

#[derive(Clone, Debug, Serialize, Deserialize, PartialEq)]
#[serde(default)]
pub struct Display {
    pub id: String,
    pub name: String,
    pub x: i32,
    pub y: i32,
    pub w: i32,
    pub h: i32,
    pub pixels_w: i32,
    pub pixels_h: i32,
    pub scale: f64,
    pub rotation: i32,
    pub primary: bool,
    pub mirrors: Vec<String>,
    pub ambiguous: bool,
}
impl Default for Display {
    fn default() -> Self {
        Self {
            id: String::new(),
            name: String::new(),
            x: 0,
            y: 0,
            w: 0,
            h: 0,
            pixels_w: 0,
            pixels_h: 0,
            scale: 1.,
            rotation: 0,
            primary: false,
            mirrors: vec![],
            ambiguous: false,
        }
    }
}
pub fn validate_displays(ds: &[Display]) -> Result<()> {
    ensure!(ds.len() <= 32, "显示器数量过多");
    let mut ids = HashSet::new();
    for d in ds {
        ensure!(
            !d.id.is_empty() && d.id.len() <= 220 && d.name.len() <= 256 && ids.insert(&d.id),
            "显示器标识重复或缺失"
        );
        ensure!(
            (64..=65536).contains(&d.w)
                && (64..=65536).contains(&d.h)
                && d.x.unsigned_abs() <= 1_000_000
                && d.y.unsigned_abs() <= 1_000_000
                && d.scale.is_finite()
                && d.scale > 0.
                && d.scale <= 16.,
            "显示器尺寸无效"
        );
        ensure!(
            d.mirrors.len() <= 32 && d.mirrors.iter().all(|m| m.len() <= 256),
            "镜像列表无效"
        );
    }
    Ok(())
}

#[derive(Clone, Debug, Serialize, Deserialize, PartialEq, Eq)]
pub struct Screen {
    pub node: String,
    pub id: String,
    pub x: i32,
    pub y: i32,
    pub w: i32,
    pub h: i32,
}
// Keep the exact one-third limit for both boundary hits and UI hints.
fn corner_thirds(length: i32, margin: u16) -> i32 {
    (3 * i32::from(margin)).min(length)
}
impl Screen {
    pub fn right(&self) -> i32 {
        self.x + self.w
    }
    pub fn bottom(&self) -> i32 {
        self.y + self.h
    }
    pub fn contains(&self, x: f64, y: f64) -> bool {
        x >= self.x as f64
            && x < self.right() as f64
            && y >= self.y as f64
            && y < self.bottom() as f64
    }
    pub fn conflicts(&self, s: &Self) -> bool {
        self.x < s.right() && self.y < s.bottom() && self.right() > s.x && self.bottom() > s.y
    }
    pub fn adjacent(&self, s: &Self) -> bool {
        ((self.x == s.right() || self.right() == s.x) && self.y < s.bottom() && self.bottom() > s.y)
            || ((self.y == s.bottom() || self.bottom() == s.y)
                && self.x < s.right()
                && self.right() > s.x)
    }
    /// A direction suitable for a UI hint. A corner alone or a whole
    /// segment inside the excluded corners must not promise a crossing.
    pub(crate) fn shared_edge(&self, target: &Self, corner: u16) -> Option<(i32, &'static str)> {
        if !self.adjacent(target) {
            return None;
        }
        let span = |lo: i32, length: i32, other: i32, end: i32| {
            let guard = corner_thirds(length, corner);
            (3 * (lo + length) - guard).min(3 * end) - (3 * lo + guard).max(3 * other)
        };
        let (length, direction) = if self.right() == target.x || self.x == target.right() {
            (
                span(self.y, self.h, target.y, target.bottom()),
                if self.right() == target.x {
                    "right"
                } else {
                    "left"
                },
            )
        } else {
            (
                span(self.x, self.w, target.x, target.right()),
                if self.bottom() == target.y {
                    "down"
                } else {
                    "up"
                },
            )
        };
        (length > 0).then_some((length, direction))
    }
    pub fn same(&self, n: &str, i: &str) -> bool {
        self.node == n && self.id == i
    }
    pub fn logical(&self, d: &Display, x: f64, y: f64) -> Point {
        Point {
            x: self.x as f64 + (x - d.x as f64) * self.w as f64 / d.w as f64,
            y: self.y as f64 + (y - d.y as f64) * self.h as f64 / d.h as f64,
        }
    }
    pub fn native(&self, d: &Display, p: Point) -> Point {
        Point {
            x: d.x as f64
                + ((p.x - self.x as f64) * d.w as f64 / self.w as f64).clamp(0., (d.w - 1) as f64),
            y: d.y as f64
                + ((p.y - self.y as f64) * d.h as f64 / self.h as f64).clamp(0., (d.h - 1) as f64),
        }
    }
    pub fn clamp(&self, p: Point) -> Point {
        Point {
            x: p.x.clamp(self.x as f64, self.right() as f64 - 0.01),
            y: p.y.clamp(self.y as f64, self.bottom() as f64 - 0.01),
        }
    }
}
#[derive(Clone, Copy, Debug, PartialEq, Default)]
pub struct Point {
    pub x: f64,
    pub y: f64,
}
#[derive(Clone, Copy, Debug)]
pub struct Passage {
    pub index: usize,
    pub point: Point,
    pub crossed: bool,
}

pub fn check(map: &[Screen]) -> Result<bool> {
    ensure!(map.len() <= 128, "屏幕数量过多");
    for (i, s) in map.iter().enumerate() {
        ensure!(
            !s.id.is_empty()
                && !s.node.is_empty()
                && s.id.len() <= 220
                && s.node.len() <= 80
                && s.x.unsigned_abs() <= 2_000_000
                && s.y.unsigned_abs() <= 2_000_000
                && (32..=65536).contains(&s.w)
                && (32..=65536).contains(&s.h),
            "屏幕坐标或大小不正确"
        );
        for t in &map[..i] {
            ensure!(!s.same(&t.node, &t.id), "屏幕重复");
            ensure!(!s.conflicts(t), "屏幕不能重叠，请将边缘靠齐");
        }
    }
    if map.is_empty() {
        return Ok(true);
    }
    let mut seen = vec![false; map.len()];
    seen[0] = true;
    let mut q = vec![0];
    while let Some(i) = q.pop() {
        for (j, t) in map.iter().enumerate() {
            if !seen[j] && map[i].adjacent(t) {
                seen[j] = true;
                q.push(j)
            }
        }
    }
    Ok(seen.into_iter().all(|x| x))
}
/// Align a freely dragged display to the nearest edge, including partial overlaps.
/// Very small gaps snap automatically. Larger gaps are allowed but reported by check().
pub fn place(map: &mut [Screen], node: &str, id: &str, x: i32, y: i32, snap: i32) -> Result<bool> {
    let Some(i) = map.iter().position(|s| s.same(node, id)) else {
        bail!("屏幕已离线")
    };
    let old = map[i].clone();
    let mut a = old.clone();
    a.x = x.clamp(-1_900_000, 1_900_000);
    a.y = y.clamp(-1_900_000, 1_900_000);
    let mut options = Vec::new();
    let threshold = snap.clamp(0, 800);
    for (j, t) in map.iter().enumerate() {
        if i == j {
            continue;
        }
        for left in [t.right(), t.x - a.w] {
            let delta = (left - a.x).abs();
            if delta <= threshold && a.y < t.bottom() && a.bottom() > t.y {
                let mut b = a.clone();
                b.x = left;
                if (b.y - t.y).abs() <= threshold / 2 {
                    b.y = t.y
                } else if (b.bottom() - t.bottom()).abs() <= threshold / 2 {
                    b.y = t.bottom() - b.h
                }
                options.push((delta, b));
            }
        }
        for top in [t.bottom(), t.y - a.h] {
            let delta = (top - a.y).abs();
            if delta <= threshold && a.x < t.right() && a.right() > t.x {
                let mut b = a.clone();
                b.y = top;
                if (b.x - t.x).abs() <= threshold / 2 {
                    b.x = t.x
                } else if (b.right() - t.right()).abs() <= threshold / 2 {
                    b.x = t.right() - b.w
                }
                options.push((delta, b));
            }
        }
    }
    options.sort_by_key(|v| v.0);
    options.push((i32::MAX, a));
    for (_, b) in options {
        if map
            .iter()
            .enumerate()
            .all(|(j, s)| i == j || !b.conflicts(s))
        {
            map[i] = b;
            return check(map);
        }
    }
    bail!("屏幕不能重叠，请拖到空白位置或靠近另一块屏幕的边缘")
}

/// Hit the first boundary on the segment, never just the end display. Limit one
/// hand-off per native event, so an accelerated flick cannot skip an intervening host.
pub fn advance(
    map: &[Screen],
    idx: usize,
    start: Point,
    dx: f64,
    dy: f64,
    allowed: impl Fn(&str) -> bool,
) -> Passage {
    advance_guarded(map, idx, start, dx, dy, 0, allowed)
}

/// Apply the corner exclusion at the actual point of intersection, even
/// when an accelerated mouse delta ends well past the shared edge.
pub fn advance_guarded(
    map: &[Screen],
    idx: usize,
    start: Point,
    dx: f64,
    dy: f64,
    corner: u16,
    allowed: impl Fn(&str) -> bool,
) -> Passage {
    let s = &map[idx];
    let start = s.clamp(start);
    let (dx, dy) = if dx.is_finite() && dy.is_finite() {
        (dx, dy)
    } else {
        (0., 0.)
    };
    let end = Point {
        x: start.x + dx,
        y: start.y + dy,
    };
    let stay = Passage {
        index: idx,
        point: s.clamp(end),
        crossed: false,
    };
    if s.contains(end.x, end.y) {
        return stay;
    }
    let tx = if dx > 0. {
        (s.right() as f64 - start.x) / dx
    } else if dx < 0. {
        (s.x as f64 - start.x) / dx
    } else {
        f64::INFINITY
    };
    let ty = if dy > 0. {
        (s.bottom() as f64 - start.y) / dy
    } else if dy < 0. {
        (s.y as f64 - start.y) / dy
    } else {
        f64::INFINITY
    };
    let t = tx.min(ty);
    if !(0.0..=1.000001).contains(&t) {
        return stay;
    }
    let x = start.x + dx * t;
    let y = start.y + dy * t;
    for (j, n) in map.iter().enumerate() {
        if idx == j || !allowed(&n.node) {
            continue;
        }
        let side = tx <= ty
            && ((dx > 0. && n.x == s.right()) || (dx < 0. && n.right() == s.x))
            && y >= n.y.max(s.y) as f64
            && y < n.bottom().min(s.bottom()) as f64;
        let vertical = ty <= tx
            && ((dy > 0. && n.y == s.bottom()) || (dy < 0. && n.bottom() == s.y))
            && x >= n.x.max(s.x) as f64
            && x < n.right().min(s.right()) as f64;
        if side || vertical {
            if corner > 0 && n.node != s.node {
                let near_end = |p: f64, lo: i32, hi: i32| {
                    let guard = f64::from(corner_thirds(hi - lo, corner)) / 3.;
                    p - f64::from(lo) < guard || f64::from(hi) - p <= guard
                };
                if (side && near_end(y, s.y, s.bottom()))
                    || (vertical && near_end(x, s.x, s.right()))
                {
                    return stay;
                }
            }
            let mut p = n.clamp(end);
            // A small inset prevents a rounded native position from immediately
            // bouncing back across the seam.
            if side {
                p.x = if dx > 0. {
                    p.x.max(n.x as f64 + 1.)
                } else {
                    p.x.min(n.right() as f64 - 2.)
                }
            }
            if vertical {
                p.y = if dy > 0. {
                    p.y.max(n.y as f64 + 1.)
                } else {
                    p.y.min(n.bottom() as f64 - 2.)
                }
            }
            return Passage {
                index: j,
                point: p,
                crossed: true,
            };
        }
    }
    stay
}
/// A panel whose logical size changes (rotation, DPI, new mode) is the anchor
/// of its existing connected component. Walk the old seams, translating each
/// adjoining display island. Disconnected screens retain their own coordinates.
fn keep_seams(old: &[Screen], devices: &[(String, Vec<Display>)]) -> Vec<Screen> {
    let mut updated = old.to_vec();
    let mut anchors = vec![];
    let mut live = vec![false; old.len()];
    for (i, before) in old.iter().enumerate() {
        let Some(d) = devices
            .iter()
            .find(|(id, _)| id == &before.node)
            .and_then(|(_, ds)| ds.iter().find(|d| d.id == before.id))
        else {
            continue;
        };
        live[i] = true;
        if before.w != d.w || before.h != d.h {
            anchors.push(i)
        }
        updated[i].w = d.w;
        updated[i].h = d.h;
    }
    let mut seen = vec![false; old.len()];
    for root in anchors {
        if seen[root] {
            continue;
        }
        seen[root] = true;
        let mut queue = std::collections::VecDeque::from([root]);
        while let Some(i) = queue.pop_front() {
            let a = &old[i];
            let current = updated[i].clone();
            for (j, b) in old.iter().enumerate() {
                if seen[j] || !live[j] || !a.adjacent(b) {
                    continue;
                }
                let mut n = updated[j].clone();
                // Preserve the offset from the same leading / trailing edge;
                // shrink an offset only if it would leave no usable overlap.
                let offset =
                    |p: i32, size: i32, q: i32, other: i32, new_size: i32, new_other: i32| {
                        if p == q {
                            0
                        } else if p + size == q + other {
                            new_size - new_other
                        } else {
                            (q - p).clamp(1 - new_other, new_size - 1)
                        }
                    };
                if a.right() == b.x || b.right() == a.x {
                    n.x = if a.right() == b.x {
                        current.right()
                    } else {
                        current.x - n.w
                    };
                    n.y = current.y + offset(a.y, a.h, b.y, b.h, current.h, n.h);
                } else {
                    n.y = if a.bottom() == b.y {
                        current.bottom()
                    } else {
                        current.y - n.h
                    };
                    n.x = current.x + offset(a.x, a.w, b.x, b.w, current.w, n.w);
                }
                seen[j] = true;
                updated[j] = n;
                queue.push_back(j)
            }
        }
    }
    updated
}
/// Preserve user positions for every currently identified physical display.
/// Remember unplugged screens outside the live map. The first group of screens of
/// each new device follows its OS coordinates, including negative origins.
pub fn reconcile(
    old: &[Screen],
    devices: &[(String, Vec<Display>)],
    saved: &HashMap<String, (i32, i32)>,
) -> Vec<Screen> {
    let old = keep_seams(old, devices);
    let mut result = vec![];
    let mut todo = vec![];
    for (node, displays) in devices {
        let min_x = displays.iter().map(|d| d.x).min().unwrap_or(0);
        let min_y = displays.iter().map(|d| d.y).min().unwrap_or(0);
        let base = old.iter().find(|s| s.node == *node).and_then(|s| {
            displays
                .iter()
                .find(|d| d.id == s.id)
                .map(|d| (s.x - d.x, s.y - d.y))
        });
        for d in displays {
            let pos = old
                .iter()
                .find(|s| s.same(node, &d.id))
                .map(|s| (s.x, s.y))
                .or_else(|| {
                    if d.ambiguous {
                        None
                    } else {
                        saved.get(&format!("{node}/{}", d.id)).copied()
                    }
                });
            let mut s = Screen {
                node: node.clone(),
                id: d.id.clone(),
                x: 0,
                y: 0,
                w: d.w,
                h: d.h,
            };
            if let Some((x, y)) = pos {
                s.x = x;
                s.y = y;
                if !result.iter().any(|t| s.conflicts(t)) {
                    result.push(s);
                    continue;
                }
            }
            todo.push((s, d.x, d.y, min_x, min_y, base));
        }
    }
    let mut origins = HashMap::new();
    for (mut s, x, y, min_x, min_y, base) in todo {
        let right = result.iter().map(Screen::right).max().unwrap_or(0);
        let (ox, oy) = *origins
            .entry(s.node.clone())
            .or_insert(base.unwrap_or((right - min_x, -min_y)));
        s.x = x + ox;
        s.y = y + oy;
        if result.iter().any(|t| s.conflicts(t)) {
            s.x = right;
            s.y = 0
        }
        result.push(s)
    }
    result
}
#[cfg(test)]
mod tests {
    use super::*;
    fn screen(n: &str, id: &str, x: i32, y: i32) -> Screen {
        Screen {
            node: n.into(),
            id: id.into(),
            x,
            y,
            w: 100,
            h: 80,
        }
    }
    #[test]
    fn desktop_hint_respects_all_four_edges_and_excluded_corners() {
        let mac = screen("m", "1", -100, -80);
        for (x, y, expected) in [
            (-100, -160, Some("up")),
            (-100, 0, Some("down")),
            (-200, -80, Some("left")),
            (0, -80, Some("right")),
            (0, 0, None),
            (-110, -50, None),
            (-8, -160, None),
        ] {
            let target = screen("w", "1", x, y);
            assert_eq!(mac.shared_edge(&target, 12).map(|e| e.1), expected);
        }
        let sliver = screen("w", "2", -8, -160);
        assert_eq!(mac.shared_edge(&sliver, 0), Some((24, "up")));
        assert!(mac
            .shared_edge(&screen("w", "1", -100, -160), 500)
            .is_some());
    }
    fn three() -> Vec<Screen> {
        vec![
            screen("windows", "1", -100, 0),
            screen("mac", "1", 0, 0),
            screen("windows", "2", 100, 0),
        ]
    }
    #[test]
    fn rotation_keeps_adjacent_displays_and_separate_island() {
        let old = vec![
            screen("w", "1", -100, 0),
            screen("a", "1", 0, 0),
            screen("w", "2", 100, 10),
            screen("m", "1", 200, 10),
            screen("b", "1", 500, 0),
        ];
        let build = |w, h| {
            ["w", "a", "m", "b"]
                .iter()
                .map(|n| {
                    let panels = old
                        .iter()
                        .filter(|s| &s.node == n)
                        .map(|s| Display {
                            id: s.id.clone(),
                            w: if *n == "a" { w } else { s.w },
                            h: if *n == "a" { h } else { s.h },
                            ..Default::default()
                        })
                        .collect();
                    (n.to_string(), panels)
                })
                .collect::<Vec<_>>()
        };
        let rotated = reconcile(&old, &build(80, 100), &HashMap::new());
        let pos = |m: &[Screen], n: &str, id: &str| {
            m.iter()
                .find(|s| s.same(n, id))
                .map(|s| (s.x, s.y))
                .unwrap()
        };
        assert_eq!(pos(&rotated, "w", "2"), (80, 10));
        assert_eq!(pos(&rotated, "m", "1"), (180, 10));
        assert_eq!(pos(&rotated, "w", "1"), (-100, 0));
        assert_eq!(pos(&rotated, "b", "1"), (500, 0));
        let restored = reconcile(&rotated, &build(100, 80), &HashMap::new());
        for s in &old {
            assert_eq!(pos(&restored, &s.node, &s.id), (s.x, s.y))
        }
    }
    #[test]
    fn fast_flick_stops_at_first_neighbor_both_ways() {
        let m = three();
        for (i, x, sign) in [(0, -33., 1.), (2, 160., -1.)] {
            let hit = advance(&m, i, Point { x, y: 45. }, 450. * sign, 10., |_| true);
            assert_eq!(hit.index, 1);
            assert!(hit.crossed);
            assert!(m[1].contains(hit.point.x, hit.point.y))
        }
    }
    #[test]
    fn only_shared_edge_can_cross() {
        let mut m = three();
        m[1].y = 40;
        for (y, expect) in [(10., 0), (39.9, 0), (40., 1), (77., 1)] {
            assert_eq!(
                advance(&m, 0, Point { x: -1., y }, 12., 0., |_| true).index,
                expect
            )
        }
        assert!(!advance(&m, 0, Point { x: -1., y: 65. }, 22., 0., |n| n != "mac").crossed);
        m[1].y = 80;
        assert!(!advance(&m, 0, Point { x: -1., y: 79. }, 3., 3., |_| true).crossed)
    }
    #[test]
    fn overlapping_and_unreachable() {
        let mut m = three();
        assert!(check(&m).unwrap());
        assert!(place(&mut m, "mac", "1", -2, 0, 6).unwrap());
        assert_eq!(m[1].x, 0);
        assert!(place(&mut m, "mac", "1", -29, 5, 2).is_err());
        assert!(!place(&mut m, "mac", "1", 400, 0, 6).unwrap());
    }
    #[test]
    fn native_coordinates_round_trip() {
        let d = Display {
            x: -2160,
            y: -124,
            w: 2160,
            h: 3840,
            rotation: 90,
            scale: 1.5,
            ..Default::default()
        };
        let s = screen("pc", "display", -120, 73);
        let p = s.native(&d, s.logical(&d, -998., 23.));
        assert!((p.x + 998.).abs() < 0.001 && (p.y - 23.).abs() < 0.001);
    }
    #[test]
    fn reconnect_preserves_both_monitors() {
        let d = |id: &str, x| Display {
            id: id.into(),
            name: "same".into(),
            x,
            y: 0,
            w: 100,
            h: 80,
            ..Default::default()
        };
        let m = three();
        let saved = m
            .iter()
            .map(|s| (format!("{}/{}", s.node, s.id), (s.x, s.y)))
            .collect();
        let map = reconcile(
            &m[..2],
            &[
                ("windows".into(), vec![d("2", 100), d("1", 0)]),
                ("mac".into(), vec![d("1", 0)]),
            ],
            &saved,
        );
        for s in &m {
            assert!(map.contains(s))
        }
    }
}
