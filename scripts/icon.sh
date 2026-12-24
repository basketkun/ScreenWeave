#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")/.."
mkdir -p .build/AppIcon.iconset
swift scripts/Icon.swift .build/AppIcon.iconset
in=.build/AppIcon.iconset/icon_512x512@2x.png
for n in 16 32 128 256 512;do
    sips -z "$n" "$n" "$in" --out ".build/AppIcon.iconset/icon_${n}x${n}.png" >/dev/null
    if [[ "$n" != 512 ]];then
        sips -z "$((2*n))" "$((2*n))" "$in" --out ".build/AppIcon.iconset/icon_${n}x${n}@2x.png" >/dev/null
    fi
done
iconutil -c icns .build/AppIcon.iconset -o .build/AppIcon.icns
python3 - <<'PY'
from pathlib import Path
import struct,shutil
p=Path('.build/AppIcon.iconset')
assets=[]
for n in (16,32,64,128,256):
    name=('icon_32x32@2x.png' if n==64 else 'icon_%dx%d.png'%(n,n))
    assets.append((n,(p/name).read_bytes()))
h=struct.pack('<HHH',0,1,len(assets))
pos=6+len(assets)*16
for n,a in assets:
    h+=struct.pack('<BBBBHHII',n%256,n%256,0,0,1,32,len(a),pos)
    pos+=len(a)
Path('Windows/app.ico').write_bytes(h+b''.join(b for n,b in assets))
dest=Path('Android/app/src/main/res/drawable-nodpi')
dest.mkdir(parents=True,exist_ok=True)
shutil.copyfile(p/'icon_256x256.png',dest/'ic_launcher.png')
PY
