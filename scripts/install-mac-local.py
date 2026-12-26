"""Install the locally signed Mac app at one path, retaining a verified backup."""
import argparse
from datetime import datetime, timezone
import os
from pathlib import Path
import plistlib
import re
import subprocess
import tempfile
import time
import zipfile

SCRIPTS = Path(__file__).resolve().parent
SUPPORT = Path.home() / 'Library/Application Support/ScreenWeave'
TARGET = Path.home() / 'Applications/屏间.app'


def identity():
    pin = (SUPPORT / 'Signing/identity.sha1').read_text().strip().upper()
    if not re.fullmatch('[0-9A-F]{40}', pin):
        raise ValueError('本机签名证书指纹无效')
    listing = subprocess.check_output(['security', 'find-identity', '-v', '-p', 'codesigning'], text=True)
    if not re.search(r'\)\s+' + pin + r'\s+"', listing.upper()):
        raise ValueError('未找到原签名身份，请核对登录钥匙串')
    return pin


def run(*args):
    subprocess.run(args, check=True)


def verify(app):
    if app.is_symlink() or not app.is_dir():
        raise ValueError('安装目标必须是屏间应用目录')
    data = plistlib.loads((app / 'Contents/Info.plist').read_bytes())
    if data['CFBundleIdentifier'] != 'local.screenweave.mac' or data['CFBundleExecutable'] != 'ScreenWeave':
        raise ValueError('应用标识与屏间不符')
    run('codesign', '--verify', '--deep', '--strict', app)
    return data['CFBundleVersion']


def signed(app, pin):
    run('bash', SCRIPTS / 'check-mac-update.sh', app)
    run('codesign', '--verify', '--strict', '-R=identifier "local.screenweave.mac" and certificate leaf = H"' + pin + '"', app)


def instances():
    rows = subprocess.check_output(['ps', '-axo', 'pid=,comm='], text=True).splitlines()
    return {int(pid): path for row in rows if row.endswith('/Contents/MacOS/ScreenWeave')
            for pid, path in [row.strip().split(None, 1)]}


def check_idle():
    if str(TARGET / 'Contents/MacOS/ScreenWeave') in instances().values():
        raise ValueError('当前版本仍在共享，已保留原安装')


def candidate_report(app, *args, timeout=12):
    with tempfile.TemporaryDirectory() as tmp:
        report = Path(tmp) / 'access'
        report.touch(mode=0o600)
        subprocess.run(['/usr/bin/open', '-n', '-g', '-W', '--stdout', report, app, '--args', *args],
                       check=True, timeout=timeout)
        return report.read_text().split()


def check_access(app, *, confirm_identity=False):
    status = candidate_report(app, '--permissions-status', '--update-preflight')
    if 'ready=true' not in status:
        raise ValueError('新版本的系统权限尚未生效，已保留当前共享')
    if 'identity_ready=true' in status:
        return
    # Only an explicit foreground upgrade may ask once. A missing or invalid
    # identity, an old app, or a noninteractive update must never prompt.
    denied = 'identity_status=-25293' in status or 'identity_status=-25308' in status
    if not (confirm_identity and denied and 'identity_ready=false' in status):
        raise ValueError('新版尚不能在后台读取原配对身份，已保留当前共享')
    print('请核对 macOS 窗口中的「屏间配对」和原配对身份。选「始终允许」后，沿用同一组件的更新可继续读取。取消将保留当前版本。', flush=True)
    if 'identity_confirmed=true' not in candidate_report(app, '--confirm-existing-identity', timeout=180):
        raise ValueError('未确认读取旧配对，已保留当前共享')
    # An allow-once decision can expire when this candidate exits. Check two
    # new, silent processes before asking the old application to quit.
    check_access(app)
    check_access(app)


def forget_temporary_service(staged):
    # Only this installer's temporary sibling can be unregistered. Never reset
    # the system database or change which services the user chose to enable.
    parent = staged.parent
    if (parent.parent != TARGET.parent or not parent.name.startswith('.screenweave-')
            or staged.name != TARGET.name or parent.is_symlink() or staged.is_symlink()):
        return
    tool = Path('/System/Library/Frameworks/CoreServices.framework/Frameworks/'
                'LaunchServices.framework/Support/lsregister')
    if tool.is_file() and staged.is_dir():
        try:
            subprocess.run([tool, '-u', staged], check=False, timeout=5,
                           stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        except (OSError, subprocess.TimeoutExpired):
            pass  # The staging directory is also removed by TemporaryDirectory.


def prepare_update(staged, *, confirm_identity=False):
    try:
        check_access(staged, confirm_identity=confirm_identity)
    finally:
        forget_temporary_service(staged)


def retire_running():
    running = instances()
    if not running:
        return False
    if len(running) != 1 or next(iter(running.values())) != str(TARGET / 'Contents/MacOS/ScreenWeave'):
        raise ValueError('其他位置的屏间仍在运行，保持原有共享')
    pid = next(iter(running))
    previous = plistlib.loads((TARGET / 'Contents/Info.plist').read_bytes())
    if previous.get('ScreenWeaveIdleUpdate') is not True:
        raise ValueError('运行中的版本尚不支持空闲更新')
    marker = SUPPORT / f'update-{pid}.request'
    # Only a verified copy at the stable path may receive a normal Quit.
    # The running app rechecks its own focus, transfers and lock state.
    swift = '''import AppKit
let args = CommandLine.arguments
guard let pid = Int32(args[1]), let app = NSRunningApplication(processIdentifier: pid),
      app.bundleIdentifier == "local.screenweave.mac",
      app.bundleURL?.standardizedFileURL.path == args[2], app.terminate() else { exit(2) }
'''
    with marker.open('x'):
        try:
            subprocess.run(['/usr/bin/swift', '-e', swift, str(pid), str(TARGET)], timeout=10, check=True)
            for _ in range(40):
                if pid not in instances():
                    return True
                time.sleep(.1)
            raise ValueError('键鼠或文件仍在使用，已推迟更新')
        finally:
            marker.unlink(missing_ok=True)


def launch_updated():
    with tempfile.TemporaryDirectory() as tmp:
        report = Path(tmp) / 'ready'
        report.touch()
        run('/usr/bin/open', '-n', '-g', '--stdout', report, TARGET, '--args', '--background', '--updated')
        for _ in range(100):
            lines = report.read_text().splitlines()
            if 'update-ready' in lines:
                return
            if 'update-failed' in lines and str(TARGET / 'Contents/MacOS/ScreenWeave') not in instances().values():
                raise ValueError('新版启动条件发生变化，恢复原安装')
            time.sleep(.1)
        raise ValueError('尚未收到新版准备就绪的确认')


def install(candidate, migrate=False, activate=False, *, confirm_identity=False):
    if confirm_identity and not activate:
        raise ValueError('仅同签名原位升级可请求确认读取原配对身份')
    os.umask(0o077)
    pin = identity()
    build = verify(candidate)
    signed(candidate, pin)
    if TARGET.is_symlink() or candidate.resolve() == TARGET.resolve():
        raise ValueError('安装路径不可为符号链接或构建输出目录')
    if activate:
        if migrate or not TARGET.exists():
            raise ValueError('空闲切换仅适用于原位置的同签名版本')
        signed(TARGET, pin)
    else:
        check_idle()
    TARGET.parent.mkdir(parents=True, exist_ok=True)
    backups = SUPPORT / 'Previous Builds'
    backups.mkdir(mode=0o700, parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=TARGET.parent, prefix='.screenweave-') as tmp:
        staged = Path(tmp) / TARGET.name
        previous = Path(tmp) / 'previous.app'
        run('/usr/bin/ditto', candidate, staged)
        signed(staged, pin)
        if TARGET.exists():
            old_build = verify(TARGET)
            details = subprocess.check_output(['codesign', '-dv', TARGET], stderr=subprocess.STDOUT, text=True)
            if migrate and 'Signature=adhoc' in details.splitlines():
                print('首次从临时签名迁移，需要用户在系统设置中确认新身份。')
            else:
                signed(TARGET, pin)
                run('bash', SCRIPTS / 'check-mac-update.sh', staged, TARGET)
                if int(build) < int(old_build):
                    raise ValueError('不允许意外降级')
            if activate:
                # Do not leave a duplicate backup on a denied preflight.
                prepare_update(staged, confirm_identity=confirm_identity)
            stamp = datetime.now(timezone.utc).strftime('%Y%m%d-%H%M%S-%f')
            backup = backups / ('ScreenWeave-' + stamp + '.zip')
            run('/usr/bin/ditto', '-c', '-k', '--keepParent', TARGET, backup)
            with zipfile.ZipFile(backup) as archive:
                if archive.testzip() is not None:
                    raise ValueError('旧版备份未通过校验')
            # ditto can store non-ASCII bundle names without ZIP's UTF-8 bit.
            # Verify the actual restored bundle with the native extractor.
            restored = Path(tmp) / 'restore'
            run('/usr/bin/ditto', '-x', '-k', backup, restored)
            if verify(restored / TARGET.name) != old_build:
                raise ValueError('无法恢复原版本')
        elif activate:
            raise ValueError('原安装位置已变化，已取消更新')
        restart = retire_running() if activate else False
        try:
            check_idle()
            if TARGET.exists():
                TARGET.rename(previous)
            staged.rename(TARGET)
            signed(TARGET, pin)
            if verify(TARGET) != build:
                raise ValueError('安装版本不符')
            if activate:
                launch_updated()
        except BaseException as failure:
            # Do not mask the launch error or claim a rollback when a late
            # process still owns this path. Its verified backup stays on disk.
            if str(TARGET / 'Contents/MacOS/ScreenWeave') in instances().values():
                raise RuntimeError('运行中的屏间未退出，未覆盖其安装。旧版备份已保留') from failure
            if not staged.exists() and TARGET.exists():
                TARGET.rename(staged)
            if previous.exists() and not TARGET.exists():
                previous.rename(TARGET)
            if restart and TARGET.exists():
                run('/usr/bin/open', '-g', TARGET, '--args', '--background')
            raise
    print('屏间已安装，构建号', build)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--migrate-adhoc', action='store_true', help='仅首次从临时签名版迁移')
    parser.add_argument('--activate', action='store_true', help='同签名版本在空闲时自动接手并核验启动')
    parser.add_argument('--confirm-identity', action='store_true', help='手动升级时，必要时由 macOS 请求一次原配对身份确认')
    parser.add_argument('app', type=Path, nargs='?', default=SCRIPTS.parent / '.build/local-signed/屏间.app')
    args = parser.parse_args()
    try:
        install(args.app, args.migrate_adhoc, args.activate, confirm_identity=args.confirm_identity)
    except ValueError as error:
        parser.exit(1, str(error) + '\n')
