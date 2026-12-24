#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")/.."
source scripts/env.sh
export MACOSX_DEPLOYMENT_TARGET=14.0 CARGO_TARGET_DIR="$PWD/.build/qa-target"
cargo build --release --locked --features idle-fixture --lib --target aarch64-apple-darwin
files=()
for f in macOS/*.swift; do if [[ "$f" != macOS/main.swift ]];then files+=("$f");fi;done
swiftc -swift-version 5 -target arm64-apple-macosx14.0 -O -whole-module-optimization -module-name ScreenWeaveBench -import-objc-header core/include/screenweave.h "${files[@]}" tests/idle-mac/main.swift "$CARGO_TARGET_DIR/aarch64-apple-darwin/release/libscreenweave.a" -framework AppKit -framework Security -framework SystemConfiguration -framework CoreFoundation -framework CoreGraphics -framework Carbon -framework IOKit -o .build/idle-mac
exec .build/idle-mac "$@"
