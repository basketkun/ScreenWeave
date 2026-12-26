//! Narrow, owned FFI boundary. No platform stores a borrowed Rust pointer.
use crate::{engine::Engine, security::Identity};
use anyhow::{Context, Result};
use parking_lot::Mutex;
use serde_json::{json, Value};
use std::{
    collections::HashMap,
    ffi::{c_char, CStr, CString},
    panic::{catch_unwind, AssertUnwindSafe},
    sync::{Arc, OnceLock},
};
pub(crate) fn engines() -> &'static Mutex<HashMap<u64, Arc<Engine>>> {
    static ENGINES: OnceLock<Mutex<HashMap<u64, Arc<Engine>>>> = OnceLock::new();
    ENGINES.get_or_init(Default::default)
}
fn get(h: u64) -> Option<Arc<Engine>> {
    engines().lock().get(&h).cloned()
}
fn call(h: u64, s: &str) -> Result<Value> {
    let v: Value = serde_json::from_str(s)?;
    Ok(match v["op"].as_str().unwrap_or_default() {
        #[cfg(feature = "idle-fixture")]
        "idle_fixture" => crate::idle_fixture::open(std::path::Path::new(
            v["dir"].as_str().context("fixture dir")?,
        ))?,
        "update_feed" if h == 0 => crate::updates::check(&v)?,
        "identity" => json!({"identity":Identity::new()?.encode()}),
        "open" => {
            let e = Arc::new(Engine::open(serde_json::from_value(v)?)?);
            let handle = rand::random::<u64>() & 0x001f_ffff_ffff_ffff;
            let handle = handle.max(1);
            engines().lock().insert(handle, e);
            json!({"handle":handle})
        }
        "close" => {
            let e = engines().lock().remove(&h);
            if let Some(e) = e {
                e.close()
            }
            json!({"ok":true})
        }
        _ => get(h).context("服务未启动")?.command(v)?,
    })
}
pub fn run(h: u64, s: &str) -> String {
    let r = catch_unwind(AssertUnwindSafe(|| call(h, s)));
    match r {
        Ok(Ok(v)) => v,
        Ok(Err(e)) => json!({"error":format!("{e:#}")}),
        Err(_) => json!({"error":"操作未完成"}),
    }
    .to_string()
}
fn c_string(s: String) -> *mut c_char {
    CString::new(s).map_or(std::ptr::null_mut(), CString::into_raw)
}
/// # Safety
/// request must be a valid, NUL-terminated UTF-8 buffer for this call.
#[no_mangle]
pub unsafe extern "C" fn sw_call(h: u64, request: *const c_char) -> *mut c_char {
    if request.is_null() {
        return std::ptr::null_mut();
    }
    c_string(run(h, CStr::from_ptr(request).to_str().unwrap_or_default()))
}
#[no_mangle]
pub extern "C" fn sw_wait(h: u64, ms: u32) -> *mut c_char {
    get(h)
        .and_then(|e| e.wait(ms.into()))
        .map_or(std::ptr::null_mut(), |v| c_string(v.to_string()))
}
// The last captured move is consumed even if it returned home. macOS
// must not recenter its hidden pointer again before the queued local warp.
#[cfg(target_os = "macos")]
#[no_mangle]
pub extern "C" fn sw_mouse_captured(h: u64) -> i32 {
    get(h).is_some_and(|e| e.mouse_captured()) as i32
}
#[no_mangle]
pub extern "C" fn sw_input(
    h: u64,
    kind: i32,
    x: f64,
    y: f64,
    dx: f64,
    dy: f64,
    code: i32,
    down: i32,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        get(h).is_some_and(|e| e.input(kind, x, y, dx, dy, code, down != 0))
    }))
    .unwrap_or(false) as i32
}
/// # Safety
/// ptr is either NULL or a buffer returned by sw_call/sw_wait, freed once.
#[no_mangle]
pub unsafe extern "C" fn sw_free(ptr: *mut c_char) {
    if !ptr.is_null() {
        drop(CString::from_raw(ptr))
    }
}

#[cfg(target_os = "android")]
mod android {
    use super::*;
    use jni::{
        objects::{JClass, JObject, JString},
        sys::{jdouble, jint, jlong, jstring},
        JNIEnv,
    };
    #[no_mangle]
    pub extern "system" fn Java_local_screenweave_Native_call(
        mut env: JNIEnv,
        _: JClass,
        h: jlong,
        input: JString,
    ) -> jstring {
        let Ok(s) = env.get_string(&input) else {
            return std::ptr::null_mut();
        };
        let result = run(h as u64, &String::from(s));
        env.new_string(result)
            .map_or(std::ptr::null_mut(), |s| s.into_raw())
    }
    #[no_mangle]
    pub extern "system" fn Java_local_screenweave_Native_documents(
        mut env: JNIEnv,
        _: JClass,
        h: jlong,
        input: JString,
        bridge: JObject,
    ) -> jstring {
        let result = catch_unwind(AssertUnwindSafe(|| -> Result<Value> {
            use crate::transfer::android::{request, Documents};
            let engine = get(h as u64).context("服务未启动")?;
            let data = String::from(env.get_string(&input)?);
            let v: Value = serde_json::from_str(&data)?;
            let docs = if bridge.is_null() {
                None
            } else {
                Some(Documents::attach(&mut env, bridge, v["op"] == "receive")?)
            };
            request(&engine, v, docs)
        }));
        let reply = match result {
            Ok(Ok(v)) => v,
            Ok(Err(err)) => json!({"error":err.to_string()}),
            Err(_) => json!({"error":"传输未完成"}),
        };
        env.new_string(reply.to_string())
            .map_or(std::ptr::null_mut(), |s| s.into_raw())
    }
    #[no_mangle]
    pub extern "system" fn Java_local_screenweave_Native_waitEvent(
        env: JNIEnv,
        _: JClass,
        h: jlong,
        ms: jint,
    ) -> jstring {
        get(h as u64)
            .and_then(|e| e.wait(ms.clamp(0, 30000) as u64))
            .and_then(|v| env.new_string(v.to_string()).ok())
            .map_or(std::ptr::null_mut(), |s| s.into_raw())
    }
    #[no_mangle]
    pub extern "system" fn Java_local_screenweave_Native_input(
        _: JNIEnv,
        _: JClass,
        h: jlong,
        k: jint,
        x: jdouble,
        y: jdouble,
        dx: jdouble,
        dy: jdouble,
        code: jint,
        down: jint,
    ) -> jint {
        sw_input(h as u64, k, x, y, dx, dy, code, down)
    }
}
