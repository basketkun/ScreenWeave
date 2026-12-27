"""Package only reviewed source paths and the platform builds, without local profiles."""
from pathlib import Path
from zipfile import ZipFile, ZIP_DEFLATED, ZIP_STORED
import argparse, hashlib, json, os, plistlib, re, subprocess, sys, tempfile

cli=argparse.ArgumentParser(description=__doc__)
cli.add_argument('--mac-source-only', action='store_true',
                 help='Build a preview containing macOS source, with no macOS binary.')
args=cli.parse_args()

root=Path(__file__).resolve().parents[1]
os.chdir(root)
subprocess.run([sys.executable, "scripts/check-public.py"], check=True)
d=root/'dist'
d.mkdir(exist_ok=True)
version=re.search(r'(?m)^version = "([0-9.]+)"$',Path('core/Cargo.toml').read_text())[1]
mac='ScreenWeave-macOS-arm64.zip'
setup='ScreenWeave-Setup.exe'
windows='ScreenWeave-Windows-x64.zip'
android='ScreenWeave-Android-arm64.apk'
tv='ScreenWeave-Android-TV.apk'
targets=[setup,windows,android,tv]
if not args.mac_source_only:
    targets.insert(0,mac)
elif (d/mac).exists() or (d/'屏间.app').exists():
    raise ValueError('Use a clean preview staging directory without Mac binaries')
for f in targets:
    if not (d/f).is_file() or (d/f).is_symlink() or (d/f).stat().st_size<1_000_000:
        raise ValueError('Missing or invalid release artifact: '+f)
source='ScreenWeave-Source.zip'
bundle='ScreenWeave-'+version+('-preview' if args.mac_source_only else '')+'.zip'

def validate_member(name):
    path=Path(name)
    if path.is_absolute() or '..' in path.parts or '\\' in name or ':' in name:
        raise ValueError('Invalid archive member')
    if path.name.lower() in {'desk-v1.json','mouse-profiles.json','local.properties','.env','.ds_store','adbkey','adbkey.pub',
                      'agent-session.json','nicknames.json','agent-foreground.lock','screenweave-mcp.json',
                      'screenweave-vscode.json','screenweave-entry.json'} or path.name.startswith('._'):
        raise ValueError('Private data is not distributable')
    if path.suffix.lower() in {'.pfx','.jks','.keystore','.key','.p12','.pem','.log','.pdb','.pyc','.mobileprovision'}:
        raise ValueError('Private build artifact')
    if set(path.parts).intersection({'.git','.gradle','.idea','.build','__pycache__'}):
        raise ValueError('Local folder is not distributable')

def make_zip(name,pairs):
    dst=d/name
    temp=dst.with_suffix('.zip.part')
    with ZipFile(temp,'w') as zipped:
        present=set()
        for path,arc in pairs:
            validate_member(arc)
            if arc in present or path.is_symlink() or not path.is_file():
                raise ValueError('Invalid entry '+arc)
            present.add(arc)
            zipped.write(path,arc,compress_type=ZIP_STORED if path.suffix in {'.zip','.apk','.png','.exe'} else ZIP_DEFLATED)
    with ZipFile(temp) as zipped:
        if len(zipped.namelist())<3 or zipped.testzip() is not None:
            raise ValueError('Corrupt archive '+name)
    temp.replace(dst)

def check_build_paths(data,name):
    # Cached dependencies may have been built before RUSTC_WRAPPER was set.
    # Check the actual payload, including Windows UTF-16 resources.
    folded=data.lower()
    for prefix in (b'/users/', b'/volumes/', b'/home/', b'/private/var/folders/', b':\\users\\', b':/users/'):
        if prefix in folded or prefix.decode().encode('utf-16le') in folded:
            raise ValueError('Local build path in '+name+'. Rebuild in a fresh CARGO_TARGET_DIR with scripts/env.sh.')

check_build_paths((d/setup).read_bytes(),setup)
for name in (n for n in targets if n!=setup):
    with ZipFile(d/name) as zipped:
        if zipped.testzip() is not None:raise ValueError('Corrupt '+name)
        members=zipped.namelist()
        if len(set(members))!=len(members):raise ValueError('Duplicate entries in '+name)
        for member in members:
            validate_member(member)
            if member.lower().endswith(('.dll','.exe','.so','.dex','/macos/screenweave')):
                check_build_paths(zipped.read(member),name+'/'+member)
        if name in (mac,windows,android,tv):
            notice={mac:'屏间.app/Contents/Resources/',windows:'',android:'assets/',tv:'assets/'}[name]+'THIRD-PARTY-LICENSES.txt'
            if notice not in members or zipped.read(notice)!=(root/'docs/THIRD-PARTY-LICENSES.txt').read_bytes():
                raise ValueError('Missing or stale third-party notices in '+name)
        if name==mac:
            info=plistlib.loads(zipped.read('屏间.app/Contents/Info.plist'))
            if info['CFBundleShortVersionString']!=version:raise ValueError('Mac version mismatch')
            # Check the archived app itself, even when artifacts came from another build host.
            with tempfile.TemporaryDirectory() as tmp:
                zipped.extractall(tmp)
                app=Path(tmp)/'屏间.app'
                (app/'Contents/MacOS/ScreenWeave').chmod(0o755)
                previous=os.environ.get('MAC_PREVIOUS_APP')
                subprocess.run(['bash','scripts/check-mac-update.sh',str(app)]+([previous] if previous else []),check=True)
        if name==windows:
            if set(zipped.namelist())!={'DOTNET-NOTICES.txt','THIRD-PARTY-LICENSES.txt','screenweave.dll','ScreenWeave.Desktop.dll','ScreenWeave.Desktop.exe',
                    'ScreenWeave.Bluetooth.exe','ScreenWeave.Desktop.runtimeconfig.json','ScreenWeave.Desktop.deps.json'}:
                raise ValueError('Unexpected Windows payload')
            libraries=json.loads(zipped.read('ScreenWeave.Desktop.deps.json'))['libraries']
            if 'ScreenWeave.Desktop/'+version not in libraries:
                raise ValueError('Windows version mismatch')
            cfg=json.loads(zipped.read('ScreenWeave.Desktop.runtimeconfig.json'))['runtimeOptions']
            fx={f['name']: f['version'] for f in cfg.get('includedFrameworks', [])}
            desktop=fx.get('Microsoft.WindowsDesktop.App','')
            if ('framework' in cfg or 'frameworks' in cfg or cfg.get('tfm')!='net10.0'
                    or not re.fullmatch(r'10\.0\.\d+',desktop)
                    or fx.get('Microsoft.NETCore.App')!=desktop
                    or any(f'runtimepack.{f}.Runtime.win-x64/{desktop}' not in libraries
                           for f in ('Microsoft.NETCore.App','Microsoft.WindowsDesktop.App'))):
                raise ValueError('Expected self-contained Windows x64 desktop runtime')
            notices=zipped.read('DOTNET-NOTICES.txt').decode('utf-8-sig')
            if not all(phrase in notices for phrase in (f'Microsoft.WindowsDesktop.App {desktop} / win-x64',
                         f'Microsoft.NETCore.App {desktop} / win-x64','MIT License','.NET Runtime uses third-party')):
                raise ValueError('Missing or stale .NET license notices')
        if name in (android,tv):
            expected={'arm64-v8a':(2,183)}
            if name==tv:expected['armeabi-v7a']=(1,40)
            engines={'lib/'+abi+'/libscreenweave.so' for abi in expected}
            if not {'AndroidManifest.xml','classes.dex'}.issubset(members) or {
                    f for f in members if f.endswith('/libscreenweave.so')} != engines:
                raise ValueError('Unexpected Android engines in '+name)
            for abi,(bits,machine) in expected.items():
                with zipped.open('lib/'+abi+'/libscreenweave.so') as lib:
                    header=lib.read(20)
                if not header.startswith(b'\x7fELF'+bytes((bits,1))) or int.from_bytes(header[18:20],'little')!=machine:
                    raise ValueError('Wrong engine architecture in '+name+' '+abi)
if (d/windows).read_bytes() not in (d/setup).read_bytes():
    raise ValueError('Installer differs from portable build')

# Paths are deliberately explicit. Adding a file to a working tree must
# never automatically promote it to a public source archive.
manifest=Path('scripts/release-files.txt')
paths=[Path(name) for name in manifest.read_text().splitlines() if name]
for path in paths:
    validate_member(path.as_posix())
    if not path.resolve().is_relative_to(root) or any(x.is_symlink() for x in (path,*path.parents)):
        raise ValueError('Source symlink')
    if path.suffix.lower() in {'.so','.dll','.dylib','.exe','.apk','.zip'}:
        raise ValueError('Compiled file in source tree')
for path in (manifest,Path('Android/gradle/wrapper/gradle-wrapper.jar'),Path('core/src/pairing.rs')):
    if path not in paths:raise ValueError('Incomplete manifest')
# Catch the same formatting failures as Core checks before creating a source archive.
if subprocess.run(["cargo", "fmt", "--all", "--", "--check"], cwd=root).returncode:
    sys.exit("Rust formatting check failed. Run cargo fmt --all before packaging.")
make_zip(source,[(p,'ScreenWeave/'+str(p)) for p in paths])
mac_step = ('本次预览提供 macOS 源码。解压 ScreenWeave-Source.zip 后查看 docs/BUILD.md。'
            if args.mac_source_only else '解压 ScreenWeave-macOS-arm64.zip，使用同一签名来源的应用更新。')
(d/'快速开始.md').write_text(f"""# 屏间 {version} · 快速开始

**随时收回键鼠**　Windows 按 Ctrl + Alt + Esc，Mac 按 Control + Option + Esc。也可以从托盘或菜单栏暂停共享。

## 选好要安装的文件

- **Windows x64**　安装包和便携包均自带 .NET，无需单独下载安装。推荐运行 ScreenWeave-Setup.exe，按需选择开机自启。之后也能在「键盘与鼠标」里更改。使用便携版时，将 ZIP 完整解压到新目录，再打开 ScreenWeave.Desktop.exe。要操作管理员应用，首页选「持续允许」并在本机确认键鼠组件，同一版本重开自动恢复。也可选「仅本次」。系统确认框仍由你在 Windows 本机处理。
- **Android 9+ · ARM64**　安装 ScreenWeave-Android-arm64.apk。首次打开点「去开启无障碍」，在系统里开启「屏间 · 共享键鼠」，返回后开始配对。让鼠标移到安卓，点选普通文本框后直接打字。更新时若系统提示签名冲突，请保留原应用与配对信息。
- **Android TV 7+ · 32 位和 64 位 ARM**　安装 ScreenWeave-Android-TV.apk。用遥控器按确定开启无障碍，返回电视上的屏间，在电脑输入电视显示的四位码。
- **Apple Silicon Mac · macOS 14+**　{mac_step}

安装前核对下载来源和 SHA256SUMS.txt。Windows 包未做 Authenticode 签名，安卓使用开发证书。用 PowerShell 运行 `Get-FileHash .\\ScreenWeave-Setup.exe -Algorithm SHA256` 可查看安装包摘要。下载其他文件时换成对应文件名。

## 第一次穿屏

1. 两端接入同一可信局域网，打开「添加设备」。在连接键鼠的电脑上选择对端，输入对端显示的四位配对码。系统权限提示请在本机处理。
2. 在「屏幕排列」里拖动屏幕，让相邻边贴齐。松开鼠标按键，将指针移过相接的边缘。键盘会跟随鼠标切换。
3. 新安装首次长期配对默认共享键鼠、文字和图片。接收键鼠的新增长期配对默认允许 Agent 查看并操作普通控件，可在「设备与权限」逐台关闭。

## 发送文件或文件夹

选好文献和文件夹，在文件管理器中右键点设备名即可发出请求。默认由接收方核对后点接收。

- Windows 安装版和受管试用版选「发送到 → 屏间 · 设备名」。Windows 11 可能要先点「显示更多选项」。便携版不改系统菜单。
- Mac 新版应用在主程序和扩展使用同一 Apple 团队签名并启用访达扩展后，可选「屏间发送到 设备名」。也可用「服务 → 通过屏间发送…」，在指针旁点设备。
- 仅显示可确认接收请求的在线设备。连接变化后请重新右键，屏间不会自动换到其他设备。

要免去逐次确认，在接收设备的「文件传输 → 接收设置」打开「自动接收文件」。默认关闭，只对长期配对设备之后发来的文件和文件夹生效。旧请求继续等待确认。请先核对配对列表和保存位置。

两台长期配对的设备保持在线并解锁，在「文件传输」中找到对方，点「选文件」或「选文件夹」。电脑也可把内容拖入屏间窗口中的设备行。手动接收时，请在 10 分钟内核对并接收。无需开启剪贴板。文件夹保留层级，不打包，原件留在发送端，重名另存。旧版的「直接发送」仅限普通文件，会自动保存。按住鼠标不能跨设备拖文件。

## 让助手操作设备

在运行助手的电脑上打开「Agent → 复制 MCP 配置」，将 screenweave 条目添加到支持本机 stdio 的客户端。已有其他服务时保留原配置。第一次接入需要 [uv](https://docs.astral.sh/uv/getting-started/installation/)。然后就可以说“帮我点安卓上的‘下一页’”。普通穿屏不需要接入助手。

完整包和源码中的 docs/使用指南.md 介绍了升级、设备授权、故障恢复和使用边界。
""",encoding='utf-8')
def checksum(path,name):return hashlib.sha256(path.read_bytes()).hexdigest()+'  '+name+'\n'
deliver=[(d/n,n) for n in targets+[source,'快速开始.md']]
# Keep every reviewed license at its original path so README links work offline.
bundle_docs = {'README.md', 'README_zh.md', 'CHANGELOG.md', 'SECURITY.md', 'CONTRIBUTING.md'}
inside = deliver + [
    (p, p.as_posix()) for p in paths
    if p.as_posix() in bundle_docs or p.parts[0] in {'docs', 'agent'} or p.name == 'LICENSE'
]
hashpath=d/'SHA256SUMS.txt'
hashpath.write_text(''.join(checksum(p,n) for p,n in inside))
make_zip(bundle,[(p,'ScreenWeave/'+n) for p,n in inside+[(hashpath,'SHA256SUMS.txt')]])
hashpath.write_text(''.join(checksum(p,n) for p,n in deliver+[(d/bundle,bundle)]))
print('PASS',len(paths),'reviewed source paths;',bundle,(d/bundle).stat().st_size,'bytes')
