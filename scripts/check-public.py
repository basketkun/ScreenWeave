"""Check the explicit publication list and the reviewed screenshots before packaging."""
import hashlib
import re
import sys
import zlib
from pathlib import Path

root = Path(__file__).resolve().parents[1]
manifest = (root/'scripts/release-files.txt').read_text().splitlines()
approved = dict(line.split('  ',1)[::-1] for line in (root/'scripts/preview-checksums.txt').read_text().splitlines())
if len(manifest)!=len(set(manifest)) or set(approved)!={f for f in manifest if f.startswith('docs/previews/')}:
    sys.exit('Inconsistent publication manifest')
upstream=root/'core/src/transfer/localsend'
notices=(root/'docs/THIRD-PARTY-LICENSES.txt').read_text()
if 'LocalSend contributors / Apache-2.0' not in notices or (upstream/'LICENSE').read_text().strip() not in notices:
    sys.exit('Refresh LocalSend attribution with scripts/notices.py')
actual = {f.relative_to(root).as_posix() for f in (root/'docs/previews').rglob('*') if f.is_file() or f.is_symlink()}
if actual != set(approved):
    sys.exit('Unexpected or missing public preview')
for name in manifest:
    path=root/name
    if (Path(name).is_absolute() or '..' in Path(name).parts or not path.is_file()
            or any(p.is_symlink() for p in (path,*path.parents) if p != root and root in p.parents)
            or not path.resolve().is_relative_to(root)
            or set(Path(name).parts) & {'.git','.build','dist','target','.env','.idea'}
            or path.name.lower() in {'desk-v1.json','mouse-profiles.json','local.properties','agent-session.json',
                             'nicknames.json','agent-foreground.lock','screenweave-mcp.json',
                             'screenweave-vscode.json','screenweave-entry.json'}
            or path.suffix.lower() in {'.log','.p12','.pfx','.jks','.keystore','.pem','.key','.mobileprovision','.apk','.exe','.dll'}):
        sys.exit('Unexpected file: '+name)
    data=path.read_bytes()
    if name in approved:
        if hashlib.sha256(data).hexdigest()!=approved[name]:
            sys.exit('Recheck changed screenshot before publication: '+name)
        pos=8
        if data[:8]!=b'\x89PNG\r\n\x1a\n':
            sys.exit('Invalid image: '+name)
        while pos<len(data):
            end=pos+12+int.from_bytes(data[pos:pos+4],'big')
            chunk=data[pos+4:pos+8]
            if (chunk not in {b'IHDR',b'IDAT',b'PLTE',b'tRNS',b'sRGB',b'gAMA',b'IEND'} or end>len(data)
                    or zlib.crc32(data[pos+4:end-4])!=int.from_bytes(data[end-4:end],'big')):
                sys.exit('Unexpected metadata or invalid PNG: '+name)
            pos=end
        if data[-8:-4]!=b'IEND':
            sys.exit('Unterminated image: '+name)
    if re.search(rb'-----BEGIN (?:RSA |EC |OPENSSH )?PRIVATE KEY-----|gh[pousr]_[a-zA-Z0-9]{30,}|github_pat_[A-Za-z0-9_]{50,}|(?:/U[s]ers/|/h[o]me/|[A-Za-z]:\\Users\\)[^/\\\s]{2,}[/\\]',data):
        sys.exit('Check possible personal path or credential in '+name)
print('PASS reviewed files:',len(manifest),'public previews:',len(approved))
