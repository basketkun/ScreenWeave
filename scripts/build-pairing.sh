#!/bin/bash
# Build before the final outer signature. Keep a previously authorized helper
# byte-for-byte when its sources and the signing identity are unchanged.
set -euo pipefail
app="$1"
identity="$2"
previous="$3"
name=local.screenweave.mac.pairing
sources=(macOS/Pairing.swift macOS/Pairing/Item.swift macOS/Pairing/main.swift)
extra=()
if [[ "$#" == 4 && "$4" == --fixture ]]; then
  name=local.screenweave.pairing-test.pairing
  extra=(-D SW_PAIRING_FIXTURE)
  sources+=(tests/pairing-mac/Fixture.swift)
elif [[ "$#" != 3 ]]; then
  exit 2
fi
relative="Contents/XPCServices/$name.xpc"
bundle="$app/$relative"
plist="$bundle/Contents/Info.plist"
digest=$(shasum -a 256 macOS/Pairing/Info.plist "${sources[@]}" | shasum -a 256 | cut -d' ' -f1)
[[ "$digest" =~ ^[0-9a-f]{64}$ && ! -e "$bundle" && ! -L "$bundle" ]] || exit 1
mkdir -p "$app/Contents/XPCServices"
old="$previous/$relative"
if [[ -n "$previous" && "$identity" =~ ^[0-9a-fA-F]{40}$ && -d "$old" ]]; then
  [[ ! -L "$previous" && ! -L "$previous/Contents/XPCServices" && ! -L "$old" ]]
  codesign --verify --strict --deep -R="identifier \"${name%.pairing}\" and certificate leaf = H\"$identity\"" "$previous"
  codesign --verify --strict -R="identifier \"$name\" and certificate leaf = H\"$identity\"" "$old"
  if [[ "$(/usr/libexec/PlistBuddy -c 'Print :ScreenWeaveSource' "$old/Contents/Info.plist")" == "$digest" ]]; then
    ditto "$old" "$bundle"
    codesign --verify --strict "$bundle"
    cmp "$old/Contents/MacOS/ScreenWeavePairing" "$bundle/Contents/MacOS/ScreenWeavePairing"
    echo 'PASS unchanged signed pairing service reused'
    exit 0
  fi
fi
mkdir -p "$bundle/Contents/MacOS"
cp macOS/Pairing/Info.plist "$plist"
/usr/libexec/PlistBuddy -c "Set :CFBundleIdentifier $name" -c "Add :ScreenWeaveSource string $digest" "$plist"
bin="$bundle/Contents/MacOS/ScreenWeavePairing"
swiftc -file-prefix-map "$PWD=screenweave" -debug-prefix-map "$HOME=/build/user" \
  -swift-version 5 -target arm64-apple-macosx14.0 -O -whole-module-optimization \
  -module-name ScreenWeavePairing ${extra[@]+"${extra[@]}"} "${sources[@]}" -o "$bin"
xcrun strip -S -x "$bin"
codesign --force --sign "$identity" --timestamp=none --options runtime "$bundle"
codesign --verify --strict "$bundle"
