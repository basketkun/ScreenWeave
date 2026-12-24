#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")/.."
host="${SW_WINDOWS_HOST:?Windows SSH host alias is required}"
remote="${SW_IDLE_DIR:-AppData/Local/Temp/ScreenWeave-isolated-bench}"
[[ "$remote" =~ ^[a-zA-Z0-9_./-]+$ && "$remote" != *..* ]] || exit 2
source scripts/env.sh
export CARGO_TARGET_DIR="$PWD/.build/qa-target"
cargo build --locked --release --lib --features idle-fixture --target x86_64-pc-windows-gnullvm
COPYFILE_DISABLE=1 tar -czf .build/bench.tgz --exclude='*.dll' --exclude='*/bin' --exclude='*/obj' Windows tests/idle-win scripts/test-idle-win.ps1
ssh -o BatchMode=yes "$host" "powershell.exe -NoProfile -NonInteractive -Command \"New-Item -ItemType Directory -Path '$remote' -Force | Out-Null\""
scp -q .build/bench.tgz "$CARGO_TARGET_DIR/x86_64-pc-windows-gnullvm/release/screenweave.dll" "$host:$remote/"
flag=""
if [[ "${1:-}" == --quick ]];then flag="-Quick";fi
if [[ "${1:-}" == --clipboard ]];then flag="-ClipboardProbe";fi
ssh -o BatchMode=yes -o ServerAliveInterval=30 "$host" "cmd /d /c \"cd /d $remote && tar -xzf bench.tgz && copy /y screenweave.dll Windows\\screenweave.dll >nul && powershell.exe -ExecutionPolicy Bypass -NoProfile -NonInteractive -File scripts/test-idle-win.ps1 $flag\""
