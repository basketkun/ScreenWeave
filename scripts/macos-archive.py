"""Store a signed app in UTF-8 without Finder extended attributes."""
import sys, zipfile
from pathlib import Path
app,archive = map(Path,sys.argv[1:])
with zipfile.ZipFile(archive,'w',compression=zipfile.ZIP_DEFLATED,compresslevel=9) as zipped:
    for path in sorted(app.rglob('*')):
        if not path.is_file() or path.name=='.DS_Store' or path.name.startswith('._'):continue
        if path.is_symlink():raise ValueError('unexpected symlink in app')
        zipped.write(path,path.relative_to(app.parent).as_posix())
