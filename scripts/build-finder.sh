#!/bin/bash
# Called after the host has been signed once, so the group uses the actual
# signer. Personal builds without an Apple Team ID keep the native Service.
set -euo pipefail
app="$1"
identity="$2"
stage="$3"
team=$(codesign -dv --verbose=4 "$app" 2>&1 | sed -n 's/^TeamIdentifier=//p')
group=""
if [[ "$team" =~ ^[A-Z0-9]{10}$ ]];then
  group="$team.screenweave"
elif [[ "$identity" != "-" ]];then
  echo "Finder Sync requires an Apple Team ID. Using the Finder Service menu."
  exit 0
fi

ext="$app/Contents/PlugIns/ScreenWeaveFinder.appex"
# Compile the test extension outside the launched host. Leave no Finder
# advertisement beside QA binaries, including when previewing old builds.
if [[ "$identity" == - ]]; then ext="$stage/ScreenWeaveFinder.appex"; fi
mkdir -p "$ext/Contents/MacOS"
cp macOS/FinderExtension/Info.plist "$ext/Contents/Info.plist"
python3 - "$app" "$ext" "$stage" "$group" <<'PY'
import plistlib,sys
from pathlib import Path
app,ext,stage=map(Path,sys.argv[1:4])
group=sys.argv[4]
version=None
for bundle,name in [(app,'host'),(ext,'finder')]:
    path=bundle/'Contents/Info.plist'
    info=plistlib.loads(path.read_bytes())
    current=(info['CFBundleVersion'],info['CFBundleShortVersionString'])
    if version and version!=current:raise SystemExit("Finder extension version mismatch")
    version=current
    entitlements={}
    if name=='finder':entitlements['com.apple.security.app-sandbox']=True
    if group:
        info['ScreenWeaveFinderGroup']=group
        entitlements['com.apple.security.application-groups']=[group]
        path.write_bytes(plistlib.dumps(info))
    (stage/(name+'.entitlements')).write_bytes(plistlib.dumps(entitlements))
PY
bin="$ext/Contents/MacOS/ScreenWeaveFinder"
swiftc -file-prefix-map "$PWD=screenweave" -debug-prefix-map "$HOME=/build/user" \
  -swift-version 5 -target arm64-apple-macosx14.0 -O -whole-module-optimization \
  -application-extension -parse-as-library -module-name ScreenWeaveFinder \
  -framework FinderSync -framework AppKit -framework Security -Xlinker -e -Xlinker _NSExtensionMain \
  macOS/FileMenu.swift macOS/FinderChannel.swift macOS/FinderExtension/FinderSync.swift -o "$bin"
xcrun strip -S -x "$bin"
codesign --force --sign "$identity" --timestamp=none --entitlements "$stage/finder.entitlements" "$ext"
codesign --force --sign "$identity" --timestamp=none --entitlements "$stage/host.entitlements" "$app"
codesign --verify --strict --deep "$ext"
if [[ "$identity" == - ]];then
  python3 - "$app" <<'PYTEST'
import plistlib,sys
from pathlib import Path
app=Path(sys.argv[1])
info=plistlib.loads((app/'Contents/Info.plist').read_bytes())
if 'NSServices' in info or info['CFBundleIdentifier']!='local.screenweave.mac.qa' or list(app.rglob('*.appex')):
    raise SystemExit("Test app must never advertise a real Finder action")
print("PASS test host has no Finder registration")
PYTEST
fi
echo 'PASS Finder Sync bundle, host version and nested signature'
