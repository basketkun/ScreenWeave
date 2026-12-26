#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")/.."
source scripts/env.sh
export MACOSX_DEPLOYMENT_TARGET=14.0 CARGO_TARGET_DIR="$PWD/.build/qa-target"
cargo build --release --locked --features idle-fixture --lib --target aarch64-apple-darwin
swiftc -swift-version 5 -target arm64-apple-macosx14.0 -O -whole-module-optimization -module-name ScreenWeaveClipboardTests -import-objc-header core/include/screenweave.h macOS/Support.swift macOS/Pairing.swift macOS/PairingClient.swift macOS/Clipboard.swift tests/clipboard-mac/main.swift "$CARGO_TARGET_DIR/aarch64-apple-darwin/release/libscreenweave.a" -framework AppKit -framework Security -framework SystemConfiguration -framework CoreFoundation -framework CoreGraphics -framework Carbon -framework IOKit -o .build/mac-clipboard-tests
exec .build/mac-clipboard-tests
