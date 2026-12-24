"""Exercise the release gates with disposable fixtures and no platform SDKs."""
from hashlib import sha256
import json
from pathlib import Path
import posixpath
import re
from shutil import copyfile
from subprocess import run
import sys
from tempfile import TemporaryDirectory
from urllib.parse import unquote
from zipfile import ZipFile

ROOT = Path(__file__).resolve().parents[1]
MANIFEST = 'scripts/release-files.txt'
WIN = 'ScreenWeave-Windows-x64.zip'
SETUP = 'ScreenWeave-Setup.exe'
APK = 'ScreenWeave-Android-arm64.apk'
MAC = 'ScreenWeave-macOS-arm64.zip'
PREVIEW = '--mac-source-only'
FILL = bytes(1_000_001)
VERSION = re.search(r'(?m)^version = "([0-9.]+)"$', (ROOT/'core/Cargo.toml').read_text())[1]


def package(*args, error=None):
    result = run([sys.executable, 'scripts/package.py', *args], cwd=work,
                 capture_output=True, text=True)
    detail = result.stdout + result.stderr
    if error is None:
        assert result.returncode == 0, detail
    else:
        assert result.returncode and error in detail, detail


def windows(marker=b'', version=VERSION, notices=True):
    with ZipFile(out/WIN, 'w') as archive:
        archive.writestr('screenweave.dll', FILL + marker)
        if notices:
            archive.write(work/'docs/THIRD-PARTY-LICENSES.txt','THIRD-PARTY-LICENSES.txt')
        for suffix in ('Desktop.dll', 'Desktop.exe', 'Bluetooth.exe', 'Desktop.runtimeconfig.json'):
            archive.writestr('ScreenWeave.' + suffix, b'fixture')
        archive.writestr('ScreenWeave.Desktop.deps.json', json.dumps({
            'libraries': {'ScreenWeave.Desktop/' + version: {}}
        }))
    (out/SETUP).write_bytes(b'MZ' + (out/WIN).read_bytes())


def android(marker=b''):
    with ZipFile(out/APK, 'w') as archive:
        archive.writestr('AndroidManifest.xml', b'fixture')
        archive.write(work/'docs/THIRD-PARTY-LICENSES.txt','assets/THIRD-PARTY-LICENSES.txt')
        archive.writestr('classes.dex', b'fixture')
        archive.writestr('lib/arm64-v8a/libscreenweave.so', FILL + marker)


def digests(data, read, expected):
    entries = [line.split('  ', 1) for line in data.decode().splitlines()]
    assert len(entries) == len(expected) and {n for _, n in entries} == expected
    for digest, name in entries:
        assert digest == sha256(read(name)).hexdigest(), name


def check_docs(archive):
    names = set(archive.namelist())
    missing = set()
    for name in names:
        if not name.endswith('.md'):
            continue
        for link in re.findall(r'\]\(([^)]+)\)', archive.read(name).decode()):
            if link.startswith(('#', 'https:', 'http:', 'mailto:')):
                continue
            dest = unquote(link.split('#', 1)[0])
            if posixpath.normpath(posixpath.join(posixpath.dirname(name), dest)) not in names:
                missing.add((name, dest))
    assert not missing, sorted(missing)


with TemporaryDirectory() as folder:
    work = Path(folder)
    files = (ROOT/MANIFEST).read_text().splitlines()
    for name in files:
        (work/name).parent.mkdir(parents=True, exist_ok=True)
        copyfile(ROOT/name, work/name)
    out = work/'dist'
    out.mkdir()
    windows()
    android()
    package(error='Missing or invalid release artifact: ' + MAC)
    (out/MAC).touch()
    package(PREVIEW, error='clean preview staging directory')
    (out/MAC).unlink()
    android(b'/Users/' + b'fixture/.cargo/registry')
    package(PREVIEW, error='Local build path in ' + APK)
    android()
    windows(notices=False)
    package(PREVIEW, error='Missing or stale third-party notices in ' + WIN)
    windows(version='0.0.0')
    package(PREVIEW, error='Windows version mismatch')
    windows(('D:' + '\\USERS\\fixture\\src').encode('utf-16le'))
    package(PREVIEW, error='Local build path in ')
    windows()
    (out/SETUP).write_bytes(FILL)
    package(PREVIEW, error='Installer differs from portable build')
    windows()
    exported = 'agent/ScreenWeave-MCP.json'
    (work/exported).write_text('{}')
    (work/MANIFEST).write_text('\n'.join(files + [exported]) + '\n')
    package(PREVIEW, error='Unexpected file: ' + exported)
    copyfile(ROOT/MANIFEST, work/MANIFEST)
    package(PREVIEW)
    prefix = 'ScreenWeave/'
    with ZipFile(out/'ScreenWeave-Source.zip') as source:
        assert set(source.namelist()) == {prefix + name for name in files}
        check_docs(source)
    bundle, = out.glob('ScreenWeave-*-preview.zip')
    hashes = 'SHA256SUMS.txt'
    outer = {SETUP, WIN, APK, 'ScreenWeave-Source.zip', '快速开始.md', bundle.name}
    digests((out/hashes).read_bytes(), lambda n: (out/n).read_bytes(), outer)
    with ZipFile(bundle) as archive:
        assert all(n.startswith(prefix) for n in archive.namelist())
        check_docs(archive)
        for license_path in ('LICENSE', 'core/src/transfer/localsend/LICENSE'):
            assert archive.read(prefix + license_path) == (work/license_path).read_bytes(), license_path
        inner = {n[len(prefix):] for n in archive.namelist()} - {hashes}
        assert MAC not in inner and (outer - {bundle.name}) <= inner
        digests(archive.read(prefix + hashes), lambda n: archive.read(prefix + n), inner)

print('PASS full release requires Mac, preview isolation, path and config gates, installer match, source and checksums')
