//! Optional test fixture. The production builds leave this entire module out.
//! Every socket is loopback-only, with random identities scoped to a private
//! temporary directory. No system keyboard, mouse or clipboard access.
use crate::{
    engine::Engine,
    geometry::Display,
    model::{token, Config},
    security::Identity,
};
use anyhow::{ensure, Result};
use serde_json::{json, Value};
use std::{
    path::Path,
    sync::Arc,
    thread,
    time::{Duration, Instant},
};

fn desk(base: &Path, name: &str, displays: usize) -> Result<Engine> {
    let dir = base.join(token());
    let e = Engine::open(Config {
        inbox: dir.join("inbox"),
        dir,
        addr: "127.0.0.1:0".into(),
        discover: Some(false),
        receiver_ready: None,
        television: false,
        login_host: false,
        file_inbox: name == "Windows" || name == "macOS",
        identity: Identity::new()?.encode(),
        name: name.into(),
        os: name.into(),
        displays: (0..displays)
            .map(|i| Display {
                id: i.to_string(),
                name: format!("Panel {i}"),
                x: 1440 * i as i32,
                w: 1440,
                h: 960,
                pixels_w: 1440,
                pixels_h: 960,
                primary: i == 0,
                ..Default::default()
            })
            .collect(),
    })?;
    e.command(json!({"op":"prefs","values":{"control":true,"clipboard":true,"drop":true}}))?;
    Ok(e)
}
fn wait(e: &Engine, f: impl Fn(&Value) -> bool) -> Result<Value> {
    let t = Instant::now();
    while t.elapsed() < Duration::from_secs(5) {
        let v = e.view();
        if f(&v) {
            return Ok(v);
        }
        thread::sleep(Duration::from_millis(8));
    }
    anyhow::bail!("isolated benchmark connection timed out")
}
fn pair(a: &Engine, b: &Engine) -> Result<()> {
    let av = a.view();
    let bv = b.view();
    b.command(json!({"op":"pairing","enabled":true}))?;
    a.command(json!({"op":"connect","addr":bv["addr"],"id":bv["id"]}))?;
    let p = wait(a, |v| v["pending"][0]["id"] == bv["id"])?;
    let q = wait(b, |v| v["pending"][0]["id"] == av["id"])?;
    ensure!(
        p["pending"][0]["code"] == q["pending"][0]["code"],
        "test identities"
    );
    for (e, v) in [(a, p), (b, q)] {
        e.command(
            json!({"op":"approve","id":v["pending"][0]["id"],"code":v["pending"][0]["code"]}),
        )?;
    }
    wait(a, |v| {
        v["devices"]
            .as_array()
            .unwrap()
            .iter()
            .any(|d| d["id"] == bv["id"] && d["info"].is_object())
    })?;
    b.command(json!({"op":"pairing","enabled":false}))?;
    Ok(())
}
pub fn open(base: &Path) -> Result<Value> {
    let engines = ["macOS", "Windows", "Android"]
        .into_iter()
        .map(|name| desk(base, name, if name == "Windows" { 2 } else { 1 }))
        .collect::<Result<Vec<_>>>()?;
    let e = &engines;
    for (a, b) in [(0, 1), (0, 2), (1, 2)] {
        pair(&e[a], &e[b])?;
    }
    e[0].command(json!({"op":"pause","paused":false}))?;
    for d in &engines {
        wait(d, |v| {
            v["active"] == true
                && v["layout"]["screens"].as_array().unwrap().len() == 4
                && v["devices"]
                    .as_array()
                    .unwrap()
                    .iter()
                    .all(|p| p["ready"] == true)
        })?;
        while d.wait(0).is_some() {}
    }
    let mut handles = vec![];
    let mut registry = crate::ffi::engines().lock();
    for e in engines {
        let h = (rand::random::<u64>() & 0x001f_ffff_ffff_ffff).max(1);
        registry.insert(h, Arc::new(e));
        handles.push(h);
    }
    Ok(json!({"handles":handles}))
}
