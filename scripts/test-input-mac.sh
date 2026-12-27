#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")/.."
source scripts/env.sh
export MACOSX_DEPLOYMENT_TARGET=14.0 CARGO_TARGET_DIR="$PWD/.build/qa-target"
cargo build --release --locked --features idle-fixture --lib --target aarch64-apple-darwin
swiftc -swift-version 5 -target arm64-apple-macosx14.0 -O -whole-module-optimization \
  -D SW_INPUT_TEST -module-name ScreenWeaveInputTests -import-objc-header core/include/screenweave.h \
  macOS/{Agent,Bluetooth,Support,Pairing,PairingClient,Pairing/Item,Clipboard,FileMenu,FileService,FinderChannel,Keys,DeskPower,MasterGesture,PointerMotion,LoginHID,WindowsLogin,Input,Store}.swift tests/input-mac/main.swift \
  "$CARGO_TARGET_DIR/aarch64-apple-darwin/release/libscreenweave.a" \
  -framework AppKit -framework Security -framework SystemConfiguration -framework CoreFoundation \
  -framework CoreGraphics -framework Carbon -framework IOBluetooth -framework Network -framework IOKit -o .build/mac-input-tests
codesign --force --sign - --identifier local.screenweave.tests .build/mac-input-tests
exec .build/mac-input-tests
