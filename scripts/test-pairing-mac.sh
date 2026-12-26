#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")/.."
if [[ "$#" == 1 && "${1:-}" == --local ]]; then
  identity="$(cat "$HOME/Library/Application Support/ScreenWeave/Signing/identity.sha1")"
else
  identity="${MAC_SIGN_ID:?Set the code signing certificate fingerprint}"
fi
[[ "$identity" =~ ^[0-9a-fA-F]{40}$ ]] || exit 2
mkdir -p .build
root=$(mktemp -d "$PWD/.build/ScreenWeave-Pairing.XXXXXXXX")
before=$(security list-keychains -d user | shasum -a 256)
first="$root/Before.app"
second="$root/After.app"
client=Contents/MacOS/PairingTest
service=Contents/XPCServices/local.screenweave.pairing-test.pairing.xpc
function clean_pairing_fixture() {
  if [[ -e "$root/fixture-only.keychain" || -e "$root/fixture-only.keychain-db" ]]; then
    "$first/$client" remove
  fi
  test "$before" = "$(security list-keychains -d user | shasum -a 256)"
  [[ "$root" == "$PWD/.build/ScreenWeave-Pairing."* ]] && rm -rf "$root"
}
trap clean_pairing_fixture EXIT
function sign_fixture_client() {
  codesign -f -s "$identity" --options runtime --timestamp=none "$1"
  codesign --verify --strict --deep "$1"
}
function build_fixture_client() {
  local app="$1" revision="$2" previous="$3"
  mkdir -p "$app/Contents/MacOS"
  cat > "$app/Contents/Info.plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<plist version="1.0"><dict>
<key>CFBundleIdentifier</key><string>local.screenweave.pairing-test</string>
<key>CFBundleExecutable</key><string>PairingTest</string>
<key>CFBundleName</key><string>PairingTest</string>
<key>CFBundlePackageType</key><string>APPL</string>
<key>CFBundleVersion</key><string>$revision</string>
<key>LSUIElement</key><true/>
</dict></plist>
EOF
  swiftc -O -whole-module-optimization -target arm64-apple-macosx14.0 -swift-version 5 \
    -D SW_PAIRING_FIXTURE -module-name "PairingTest$revision" macOS/Pairing.swift macOS/PairingClient.swift \
    tests/pairing-mac/{Fixture,main}.swift -o "$app/$client"
  bash scripts/build-pairing.sh "$app" "$identity" "$previous" --fixture
  sign_fixture_client "$app"
}
build_fixture_client "$first" 1 ""
"$first/$client" create
build_fixture_client "$second" 2 "$first"
if cmp -s "$first/$client" "$second/$client"; then exit 1; fi
diff -qr "$first/$service" "$second/$service"
"$second/$client" read
"$second/$client" read
"$first/$client" read
# Same certificate, different identifier in each direction.
bad="$root/WrongClient.app"
ditto "$second" "$bad"
/usr/libexec/PlistBuddy -c 'Set :CFBundleIdentifier local.screenweave.unrelated' "$bad/Contents/Info.plist"
sign_fixture_client "$bad"
"$bad/$client" wrong-client
bad="$root/WrongService.app"
ditto "$second" "$bad"
codesign -f -s "$identity" --options runtime --timestamp=none --identifier local.screenweave.invalid "$bad/$service"
sign_fixture_client "$bad"
"$bad/$client" reject
echo 'PASS same pairing helper across client releases, two silent restarts, rollback and both signature checks'
