"""Derive Finder metadata from the signed host before the final signing pass."""
from pathlib import Path
import plistlib
import sys

host, finder, stage = map(Path, sys.argv[1:4])
group = sys.argv[4]
template = Path(__file__).resolve().parents[1] / 'macOS/FinderExtension/Info.plist'
host_path = host / 'Contents/Info.plist'
host_info = plistlib.loads(host_path.read_bytes())
finder_info = plistlib.loads(template.read_bytes())
for key in ('CFBundleShortVersionString', 'CFBundleVersion'):
    if not isinstance(host_info.get(key), str) or not host_info[key]:
        raise SystemExit('Missing Mac host ' + key)
    finder_info[key] = host_info[key]

for name, info in [('host', host_info), ('finder', finder_info)]:
    entitlements = {}
    if name == 'finder':
        entitlements['com.apple.security.app-sandbox'] = True
    if group:
        info['ScreenWeaveFinderGroup'] = group
        entitlements['com.apple.security.application-groups'] = [group]
    (stage / (name + '.entitlements')).write_bytes(plistlib.dumps(entitlements))
if group:
    host_path.write_bytes(plistlib.dumps(host_info))
(finder / 'Contents/Info.plist').write_bytes(plistlib.dumps(finder_info))
