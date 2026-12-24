//! Desktop-only MCP setup. Nothing here is reachable over the local agent port
//! or the network protocol. A status check never installs or changes anything.
use crate::state::State;
use anyhow::{ensure, Context, Result};
use serde_json::{json, Value};
use std::{
    env, fs,
    io::Write,
    path::{Path, PathBuf},
    process::{Command, Output, Stdio},
    time::{Duration, Instant},
};

const ADAPTER: &str = "screenweave_mcp.py";
const SCRIPT: &[u8] = include_bytes!("../../agent/screenweave_mcp.py");
const LOCK: &[u8] = include_bytes!("../../agent/screenweave_mcp.py.lock");

fn tool(name: &str) -> Option<PathBuf> {
    let file = format!("{name}{}", env::consts::EXE_SUFFIX);
    let mut dirs = Vec::new();
    if let Some(home) = env::var_os(if cfg!(windows) { "USERPROFILE" } else { "HOME" }) {
        let home = PathBuf::from(home);
        dirs.extend([home.join(".local/bin"), home.join(".cargo/bin")]);
    }
    if cfg!(target_os = "macos") {
        if name == "codex" {
            dirs.extend([
                PathBuf::from("/Applications/ChatGPT.app/Contents/Resources/codex-cli/CodexCLI.app/Contents/MacOS"),
                PathBuf::from("/Applications/Codex.app/Contents/Resources"),
            ]);
        }
        dirs.extend([
            PathBuf::from("/opt/homebrew/bin"),
            PathBuf::from("/usr/local/bin"),
        ]);
    }
    dirs.extend(env::split_paths(&env::var_os("PATH").unwrap_or_default()));
    dirs.into_iter()
        .filter(|d| d.is_absolute())
        .map(|d| d.join(&file))
        .find(|p| p.is_file())
}

fn run(program: &Path, args: &[&str], dir: &Path, wait: u64) -> Result<Output> {
    let mut cmd = Command::new(program);
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        cmd.creation_flags(0x08000000);
    }
    let mut child = cmd
        .args(args)
        .current_dir(dir)
        .stdin(Stdio::null())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped())
        .spawn()?;
    let until = Instant::now() + Duration::from_secs(wait);
    while child.try_wait()?.is_none() {
        if Instant::now() >= until {
            let _ = child.kill();
            let _ = child.wait();
            anyhow::bail!("助手响应超时");
        }
        std::thread::sleep(Duration::from_millis(40));
    }
    Ok(child.wait_with_output()?)
}

fn managed_file(path: &Path, contents: &[u8]) -> Result<()> {
    // Never replace a locally customized adapter or a symlink.
    if let Ok(meta) = path.symlink_metadata() {
        ensure!(
            meta.is_file() && meta.len() == contents.len() as u64 && fs::read(path)? == contents,
            "已保留现有文件"
        );
        return Ok(());
    }
    let mut options = fs::OpenOptions::new();
    options.create_new(true).write(true);
    #[cfg(unix)]
    {
        use std::os::unix::fs::OpenOptionsExt;
        options.mode(0o600);
    }
    let mut out = options.open(path)?;
    if let Err(e) = out.write_all(contents).and_then(|_| out.sync_all()) {
        drop(out);
        let _ = fs::remove_file(path);
        return Err(e.into());
    }
    Ok(())
}

fn install_adapter(dir: &Path) -> Result<()> {
    fs::create_dir_all(dir)?;
    ensure!(dir.symlink_metadata()?.is_dir(), "适配器目录异常");
    managed_file(&dir.join(format!("{ADAPTER}.lock")), LOCK)?;
    managed_file(&dir.join(ADAPTER), SCRIPT)
}

fn arguments(script: &str) -> [&str; 4] {
    ["run", "--locked", "--script", script]
}

#[derive(Clone, Copy, serde::Deserialize)]
#[serde(rename_all = "lowercase")]
enum Format {
    Json,
    Vscode,
    Entry,
}

fn document(format: Format, launcher: &str, script: &str) -> Value {
    let mut entry = json!({"command":launcher, "args":arguments(script)});
    match format {
        Format::Json => json!({"mcpServers":{"screenweave":entry}}),
        Format::Vscode => {
            entry["type"] = json!("stdio");
            json!({"servers":{"screenweave":entry}})
        }
        Format::Entry => entry,
    }
}

/// A local, explicit copy action. Never launch a client, write client
/// preferences, or include the session ticket or network address.
pub(crate) fn mcp_config(dir: &Path, format: Option<&Value>) -> Result<Value> {
    let format = match format {
        Some(f) => serde_json::from_value(f.clone()).context("请选择支持的 MCP 配置格式")?,
        None => Format::Json,
    };
    let Some(uv) = tool("uv") else {
        return Ok(json!({"ok":false, "reason":"no_uv"}));
    };
    let target = dir.join("Agent");
    let adapter = target.join(ADAPTER);
    let config = document(
        format,
        uv.to_str().context("启动路径无效")?,
        adapter.to_str().context("适配器路径无效")?,
    );
    install_adapter(&target)
        .context("无法准备 MCP 组件，请检查屏间的 Agent 文件夹，已有文件已保留")?;
    Ok(json!({"ok":true, "text":serde_json::to_string_pretty(&config)?}))
}

fn configured(value: &Value, uv: &str, script: &str) -> &'static str {
    let io = &value["transport"];
    if value["enabled"] == false {
        return "disabled";
    }
    if io["command"] == uv && io["args"] == json!(arguments(script)) {
        "ready"
    } else {
        "custom"
    }
}

fn inspect(codex: &Path, uv: &str, script: &str, dir: &Path) -> Result<&'static str> {
    let status = run(codex, &["mcp", "get", "screenweave", "--json"], dir, 6)?;
    if !status.status.success() {
        ensure!(
            String::from_utf8_lossy(&status.stderr).contains("No MCP server named 'screenweave'"),
            "无法读取 Codex 设置"
        );
        return Ok("available");
    }
    let value: Value = serde_json::from_slice(&status.stdout)?;
    let state = configured(&value, uv, script);
    Ok(
        if state == "ready"
            && (!Path::new(script).is_file() || !Path::new(&format!("{script}.lock")).is_file())
        {
            "repair"
        } else {
            state
        },
    )
}

fn setup(dir: &Path, connect: bool) -> Result<&'static str> {
    let Some(codex) = tool("codex") else {
        return Ok("no_codex");
    };
    let Some(uv) = tool("uv") else {
        return Ok("no_uv");
    };
    let target = dir.join("Agent");
    let adapter = target.join(ADAPTER);
    let script = adapter.to_str().context("路径无效")?;
    let launcher = uv.to_str().context("路径无效")?;
    let before = inspect(&codex, launcher, script, dir)?;
    if !connect || !matches!(before, "available" | "repair") {
        return Ok(before);
    }
    if install_adapter(&target).is_err() {
        return Ok("custom");
    }
    // Install and import the locked SDK only after a local user action. No
    // device is queried and no model request is made by the preflight.
    let mut check_args = arguments(script).to_vec();
    check_args.push("--check");
    let check = run(&uv, &check_args, dir, 60)?;
    ensure!(
        check.status.success()
            && String::from_utf8_lossy(&check.stdout).trim() == "screenweave-ready",
        "适配器不可用"
    );
    if before == "available" {
        let now = inspect(&codex, launcher, script, dir)?;
        if now != "available" {
            return Ok(now);
        }
        let mut args = vec!["mcp", "add", "screenweave", "--", launcher];
        args.extend(arguments(script));
        let r = run(&codex, &args, dir, 10)?;
        ensure!(r.status.success(), "接入失败");
    }
    inspect(&codex, launcher, script, dir)
}

pub(crate) fn presentation(status: &str, enabled: bool) -> Value {
    let (title, note, action) = if !enabled {
        (
            "本机接口已关闭",
            "开启后，只有已配对且授权的设备可供助手操作。",
            "开启接口",
        )
    } else {
        match status {
            "ready" => (
                "已接入 Codex",
                "在 Codex 里直接说出设备和按钮。若旧对话还没看到屏间，请在 Codex 刷新 MCP 服务。",
                "重新检查",
            ),
            "available" => (
                "连接 Codex",
                "使用本机接口，首次连接会准备所需组件。助手可查看已授权设备的按钮名称并点击。",
                "连接 Codex",
            ),
            "repair" => ("需要补齐连接组件", "会保留已有配对和权限。", "修复连接"),
            "checking" => ("正在检查 Codex", "只检查本机配置，不会操作设备。", ""),
            "connecting" => ("正在连接 Codex", "首次连接可能需要下载组件。", ""),
            "disabled" => (
                "已在 Codex 中停用",
                "如需恢复，请在 Codex 的 MCP 设置中启用 screenweave。",
                "重新检查",
            ),
            "custom" => (
                "已保留自定义配置",
                "检测到其他版本或路径。请在 Codex 的 MCP 设置中核对 screenweave。",
                "重新检查",
            ),
            "no_codex" => (
                "本机未找到 Codex",
                "其他助手可使用上方的 MCP 配置，无需安装 Codex。",
                "重新检查",
            ),
            "no_uv" => (
                "需要安装 uv",
                "用它准备助手连接组件。安装完毕后重新检查即可。",
                "安装 uv",
            ),
            "error" => (
                "未能确认接入状态",
                "请确认 Codex 可正常使用。首次连接需要网络，已有配置会保留。",
                "重新检查",
            ),
            _ => (
                "快捷接入 Codex",
                "使用 Codex 时可直接检查并连接。",
                "检查 Codex",
            ),
        }
    };
    json!({"title":title,"note":note,"action":action,"connect":enabled && matches!(status,"available"|"repair")})
}

impl State {
    pub(crate) fn ensure_agent_setup(&self) -> Result<()> {
        ensure!(
            matches!(self.os.as_str(), "macOS" | "Windows") && self.agent_port.is_some(),
            "请先开启本机 Agent 接口"
        );
        ensure!(
            !self.screen_off && !self.locked && !self.local_stop(),
            "请先解锁并恢复共享"
        );
        Ok(())
    }
    pub(crate) fn check_codex(&mut self, connect: bool) -> Result<()> {
        self.ensure_agent_setup()?;
        if matches!(self.codex, "checking" | "connecting") {
            return Ok(());
        }
        self.codex = if connect { "connecting" } else { "checking" };
        self.events.changed();
        let weak = self.handle.clone();
        let dir = self.dir.clone();
        tokio::task::spawn_blocking(move || {
            let status = setup(&dir, connect).unwrap_or("error");
            if let Some(s) = weak.upgrade() {
                let mut s = s.lock();
                s.codex = status;
                s.events.changed();
            }
        });
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn mcp_export_escapes_paths_and_has_no_client_or_device_state() {
        let uv = r#"C:\例 子\uv.exe"#;
        let script = r#"C:\另一个用户\Agent (local)\screenweave_mcp.py"#;
        let entry = json!({"command":uv,"args":["run","--locked","--script",script]});
        assert_eq!(document(Format::Entry, uv, script), entry);
        let generic = document(Format::Json, uv, script);
        let decoded: Value = serde_json::from_str(&generic.to_string()).unwrap();
        assert_eq!(decoded, json!({"mcpServers":{"screenweave":entry}}));
        let mut vscode = entry;
        vscode["type"] = json!("stdio");
        assert_eq!(
            document(Format::Vscode, uv, script),
            json!({"servers":{"screenweave":vscode}})
        );
        let dir = tempfile::tempdir().unwrap();
        for bad in [json!("remote"), json!(false), Value::Null] {
            assert!(mcp_config(dir.path(), Some(&bad)).is_err());
        }
        assert!(!dir.path().join("Agent").exists());
    }
    #[test]
    fn existing_or_disabled_client_is_never_replaced() {
        let mut entry = json!({"enabled":true,"transport":{"command":"uv","args":["run","--locked","--script","my agent.py"]}});
        assert_eq!(configured(&entry, "uv", "my agent.py"), "ready");
        assert_eq!(configured(&entry, "uv", "other.py"), "custom");
        entry["enabled"] = false.into();
        assert_eq!(configured(&entry, "uv", "my agent.py"), "disabled");
    }
    #[test]
    fn bundled_adapter_is_repeatable_and_protects_user_edits() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("Agent");
        install_adapter(&path).unwrap();
        install_adapter(&path).unwrap();
        fs::write(path.join(ADAPTER), b"custom").unwrap();
        assert!(install_adapter(&path).is_err());
        assert_eq!(fs::read(path.join(ADAPTER)).unwrap(), b"custom");
    }
}
