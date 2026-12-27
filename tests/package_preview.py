"""Exercise the release gates with disposable fixtures and no platform SDKs."""
from hashlib import sha256
import json
from pathlib import Path
import plistlib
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
TV = 'ScreenWeave-Android-TV.apk'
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


def windows(marker=b'', version=VERSION, notices=True, bundled=True, runtime_notice=True):
    with ZipFile(out/WIN, 'w') as archive:
        archive.writestr('screenweave.dll', FILL + marker)
        if notices:
            archive.write(work/'docs/THIRD-PARTY-LICENSES.txt','THIRD-PARTY-LICENSES.txt')
        for suffix in ('Desktop.dll', 'Desktop.exe', 'Bluetooth.exe'):
            archive.writestr('ScreenWeave.' + suffix, b'fixture')
        names = ('Microsoft.NETCore.App', 'Microsoft.WindowsDesktop.App')
        runtime = '10.0.16'
        libraries = {'ScreenWeave.Desktop/' + version: {}}
        if bundled:
            libraries.update({f'runtimepack.{name}.Runtime.win-x64/{runtime}': {} for name in names})
        archive.writestr('ScreenWeave.Desktop.deps.json', json.dumps({'libraries': libraries}))
        archive.writestr('ScreenWeave.Desktop.runtimeconfig.json', json.dumps({'runtimeOptions': {
            'tfm': 'net10.0', ('includedFrameworks' if bundled else 'frameworks'): [
                {'name': name, 'version': runtime} for name in names]}}))
        notice = '\n'.join(f'{name} {runtime} / win-x64' for name in names)
        notice += '\nMIT License\n.NET Runtime uses third-party libraries'
        archive.writestr('DOTNET-NOTICES.txt', notice if runtime_notice else 'stale')
    (out/SETUP).write_bytes(b'MZ' + (out/WIN).read_bytes())


def android(marker=b'', arm32=True, wrong_arch=False):
    def elf(bits, machine):
        return b'\x7fELF' + bytes((bits, 1)) + bytes(12) + machine.to_bytes(2, 'little') + FILL + marker
    for name in (APK, TV):
        with ZipFile(out/name, 'w') as archive:
            archive.writestr('AndroidManifest.xml', b'fixture')
            archive.write(work/'docs/THIRD-PARTY-LICENSES.txt','assets/THIRD-PARTY-LICENSES.txt')
            archive.writestr('classes.dex', b'fixture')
            archive.writestr('lib/arm64-v8a/libscreenweave.so', elf(2, 183))
            if name == TV and arm32:
                archive.writestr('lib/armeabi-v7a/libscreenweave.so', elf(2, 183) if wrong_arch else elf(1, 40))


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


def check_finder_versions(work):
    # Exercise the shipping metadata step without an Apple signing identity.
    template = plistlib.loads((work/'macOS/FinderExtension/Info.plist').read_bytes())
    assert not {'CFBundleShortVersionString', 'CFBundleVersion'}.intersection(template)
    for group in ['', 'ABCDEFGHIJ.screenweave']:
        with TemporaryDirectory() as tmp:
            stage = Path(tmp)
            host, finder = stage/'Test.app', stage/'Finder.appex'
            for bundle in [host, finder]:
                (bundle/'Contents').mkdir(parents=True)
            info = plistlib.loads((work/'macOS/Info.plist').read_bytes())
            info.update(CFBundleVersion='114', CFBundleShortVersionString='1.2.3')
            (host/'Contents/Info.plist').write_bytes(plistlib.dumps(info))
            run([sys.executable, work/'scripts/finder-info.py', host, finder, stage, group], check=True)
            ext = plistlib.loads((finder/'Contents/Info.plist').read_bytes())
            assert ext['CFBundleVersion'] == '114' and ext['CFBundleShortVersionString'] == '1.2.3'
            assert ext['NSExtension'] == template['NSExtension']
            assert ext['CFBundleIdentifier'] != info['CFBundleIdentifier']
            for bundle, role in [(host, 'host'), (finder, 'finder')]:
                meta = plistlib.loads((bundle/'Contents/Info.plist').read_bytes())
                rights = plistlib.loads((stage/(role+'.entitlements')).read_bytes())
                assert rights.get('com.apple.security.app-sandbox', False) == (role == 'finder')
                assert rights.get('com.apple.security.application-groups', []) == ([group] if group else [])
                assert meta.get('ScreenWeaveFinderGroup', '') == group
    print('PASS Finder extension follows the host build and preserves signing groups')


with TemporaryDirectory() as folder:
    work = Path(folder)
    files = (ROOT/MANIFEST).read_text().splitlines()
    for name in files:
        (work/name).parent.mkdir(parents=True, exist_ok=True)
        copyfile(ROOT/name, work/name)
    check_finder_versions(work)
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
    android(arm32=False)
    package(PREVIEW, error='Unexpected Android engines in ' + TV)
    android(wrong_arch=True)
    package(PREVIEW, error='Wrong engine architecture in ' + TV)
    android()
    windows(notices=False)
    package(PREVIEW, error='Missing or stale third-party notices in ' + WIN)
    windows(bundled=False)
    package(PREVIEW, error='Expected self-contained Windows x64 desktop runtime')
    windows(runtime_notice=False)
    package(PREVIEW, error='Missing or stale .NET license notices')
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
    source_file = work/'core/tests/mesh.rs'
    clean = source_file.read_bytes()
    source_file.write_bytes(clean + b'\nfn  unformatted_release_fixture( ){ }\n')
    package(PREVIEW, error='Rust formatting check failed')
    assert not (out/'ScreenWeave-Source.zip').exists()
    source_file.write_bytes(clean)
    package(PREVIEW)
    assert '无需单独下载安装' in (out/'快速开始.md').read_text()
    assert TV in (out/'快速开始.md').read_text()
    prefix = 'ScreenWeave/'
    with ZipFile(out/'ScreenWeave-Source.zip') as source:
        assert set(source.namelist()) == {prefix + name for name in files}
        check_docs(source)
    bundle, = out.glob('ScreenWeave-*-preview.zip')
    hashes = 'SHA256SUMS.txt'
    outer = {SETUP, WIN, APK, TV, 'ScreenWeave-Source.zip', '快速开始.md', bundle.name}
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
