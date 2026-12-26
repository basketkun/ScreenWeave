#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")/.."
source scripts/env.sh
export MACOSX_DEPLOYMENT_TARGET=14.0
if [[ "${1:-}" == --test-only && $# == 1 ]]; then
  out=.build/mac-test
  identity=-
elif [[ "${1:-}" == --local && $# == 1 ]]; then
  out=.build/local-signed
  pin="$HOME/Library/Application Support/ScreenWeave/Signing/identity.sha1"
  [[ -r "$pin" ]] || { echo '未设定本机签名证书指纹，请先完成本机签名配置。' >&2; exit 2; }
  identity=$(cat "$pin")
  [[ "$identity" =~ ^[0-9A-Fa-f]{40}$ ]] || { echo '本机签名证书指纹无效。' >&2; exit 2; }
elif [[ $# == 0 && -n "${MAC_SIGN_ID:-}" && "$MAC_SIGN_ID" != "-" ]]; then
  out="${SW_OUT:-dist}"
  identity="$MAC_SIGN_ID"
else
  echo '请指定稳定的 MAC_SIGN_ID。仅做隔离测试时使用 --test-only。' >&2
  exit 2
fi
mkdir -p .build
stage=$(mktemp -d .build/mac-sign.XXXXXXXX)
trap 'rm -rf "$stage"' EXIT

if [[ ! -f .build/AppIcon.icns ]];then bash scripts/icon.sh;fi
if [[ "${SKIP_CORE:-}" != 1 ]];then cargo build --release --locked --lib --target aarch64-apple-darwin;fi
app="$stage/屏间.app"
mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources" .build
cp docs/THIRD-PARTY-LICENSES.txt "$app/Contents/Resources/"
cp macOS/Info.plist "$app/Contents/Info.plist"
# Launch Services discovers even unsigned helper apps inside a hidden build
# directory. Remove production registrations before *any* invocation.
if [[ "$identity" == - ]]; then
  /usr/libexec/PlistBuddy -c 'Delete :NSServices' -c 'Set :CFBundleIdentifier local.screenweave.mac.qa' \
    -c 'Set :CFBundleName ScreenWeaveQA' -c 'Set :CFBundleDisplayName ScreenWeaveQA' "$app/Contents/Info.plist"
fi
if [[ -f .build/AppIcon.icns ]];then cp .build/AppIcon.icns "$app/Contents/Resources/";fi
swiftc -file-prefix-map "$PWD=screenweave" -debug-prefix-map "$HOME=/build/user" -swift-version 5 -target arm64-apple-macosx14.0 -O -whole-module-optimization -module-name ScreenWeave -import-objc-header core/include/screenweave.h macOS/*.swift "${CARGO_TARGET_DIR:-target}/aarch64-apple-darwin/release/libscreenweave.a" -framework AppKit -framework Security -framework SystemConfiguration -framework CoreFoundation -framework CoreGraphics -framework Carbon -framework IOBluetooth -framework Network -framework IOKit -o "$app/Contents/MacOS/ScreenWeave"
xcrun strip -S -x "$app/Contents/MacOS/ScreenWeave"
previous="${MAC_PREVIOUS_APP:-$out/屏间.app}"
if [[ "${1:-}" == --local && -z "${MAC_PREVIOUS_APP:-}" && -d "$HOME/Applications/屏间.app" ]]; then
  previous="$HOME/Applications/屏间.app"
fi
bash scripts/build-pairing.sh "$app" "$identity" "$previous"
codesign --force --sign "$identity" --timestamp=none --options runtime "$app"
bash scripts/build-finder.sh "$app" "$identity" "$stage"
codesign --verify --strict --deep "$app"
if [[ "$identity" != - ]]; then
  if [[ -e "$previous" || -n "${MAC_PREVIOUS_APP:-}" ]]; then
    bash scripts/check-mac-update.sh "$app" "$previous"
  else
    bash scripts/check-mac-update.sh "$app"
  fi
fi
# Starting an .app from the staging area can make its service visible in
# Finder before installation. Exercise the same executable outside the bundle.
cp "$app/Contents/MacOS/ScreenWeave" "$stage/ScreenWeaveSelfTest"
cmp "$app/Contents/MacOS/ScreenWeave" "$stage/ScreenWeaveSelfTest"
"$stage/ScreenWeaveSelfTest" --self-test
mkdir -p "$out"
if [[ -e "$out/屏间.app" ]]; then
  [[ -d "$out/屏间.app" && ! -L "$out/屏间.app" && -f "$out/屏间.app/Contents/MacOS/ScreenWeave" ]] || exit 2
  mv "$out/屏间.app" "$stage/previous.app"
fi
if ! mv "$app" "$out/屏间.app"; then
  if [[ -d "$stage/previous.app" ]]; then mv "$stage/previous.app" "$out/屏间.app"; fi
  exit 1
fi
if [[ "$identity" != - && "${1:-}" != --local ]]; then
  python3 scripts/macos-archive.py "$out/屏间.app" "$out/ScreenWeave-macOS-arm64.zip"
fi
