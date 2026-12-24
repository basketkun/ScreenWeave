"""Upgrade a disposable emulator from 0.3.2, beginning on its add-device dialog.

Use the same 1440 x 900 AVD as android_tablet.py, with the input service already
enabled. Pass a locally built, same-signer release APK. No real tablet is used.
"""
import argparse
import os
from pathlib import Path
import re
import sys
import time

from android_tablet import adb, click, shell, tap, tree, verify_emulator, xy
from mac_windows import ask, read, spawn, wait
from three_systems import pair_android

LAUNCH = ('am start -W -a android.intent.action.MAIN -c android.intent.category.LAUNCHER '
          '-n local.screenweave/.MainActivity')


def version():
    return int(re.search(r'versionCode=(\d+)\b', shell('dumpsys package local.screenweave'))[1])


def run(apk):
    verify_emulator()
    if not __debug__ or version() != 5 or not apk.is_file():
        raise RuntimeError('Expected the 0.3.2 fixture, a release APK and active Python assertions')
    os.environ.update(SW_BIND='127.0.0.1:0', SW_PEER_NAME='Migration fixture')
    lib = Path(os.getenv('CARGO_TARGET_DIR', 'target')) / 'aarch64-apple-darwin/release/libscreenweave.dylib'
    peer = spawn([sys.executable, 'tests/peer.py', str(lib)])
    try:
        me = read(peer)
        tablet = pair_android(peer, '10.0.2.2')
        click('设备权限')
        items = tree()
        label = next(n for n in items if n.get('text') == '接收键鼠')
        switch = next(n for n in items if n.get('checkable') == 'true' and abs(xy(label)[1]-xy(n)[1]) < 42)
        if switch.get('checked') != 'true':
            tap(*xy(switch))
        if any(n.get('text') == '开启共享' for n in items):
            click('开启共享', items)
        if ask(peer, 'state')['is_leader']:
            ask(peer, 'pause', paused=False)

        def ready(v):
            devices = v['devices']
            return (v['active'] and len(devices) == 1 and devices[0]['id'] == tablet
                    and devices[0]['ready'] and (devices[0]['info'] or {}).get('control')
                    and len(v['layout']['screens']) == 2)

        wait(peer, ready, 'old release ready')
        services = shell('settings get secure enabled_accessibility_services')
        assert 'local.screenweave' in services
        verify_emulator()
        result = adb('install', '-r', str(apk))
        assert b'Success' in result and version() >= 13
        # A cached ready flag is not evidence that the upgraded APK came back.
        wait(peer, lambda v: not v['devices'][0]['ready'], 'old transport closed', 14)
        shell(LAUNCH)
        live = wait(peer, ready, 'upgraded receiver reconnected', 18)
        assert shell('settings get secure enabled_accessibility_services') == services
        assert '.DeskService' in shell('dumpsys activity services local.screenweave')
        print('PASS upgraded without pairing again, same displays and accessibility selection')
        click('Agent')
        labels = {n.get('text') for n in tree()}
        assert {'让电脑上的助手操作这台设备','允许操作本机','macOS · 未允许','新设备权限'} <= labels, labels
        # A pre-Agent profile stays ungranted. UIAutomator can itself briefly
        # pause accessibility, so verify the durable consent separately.
        assert live['devices'][0]['info'].get('agent_granted') is False
        assert '新配对设备允许 Agent' not in labels
        click('新设备权限')
        assert any(n.get('text') == '新配对设备允许 Agent' for n in tree())
        if not live['is_leader']:
            ask(peer, 'lead', id=me['id'])
        layout = wait(peer, lambda v: v['is_leader'] and len(v['layout']['screens']) == 2, 'lead transfer')
        ask(peer, 'pause', paused=False)
        panels = layout['layout']['screens']
        for screen in panels:
            screen.update(x=0 if screen['node'] == me['id'] else 640, y=0)
        ask(peer, 'layout', screens=panels, source=me['id'], mouse=True)
        wait(peer, lambda v: ready(v) and v['source'] and v['can_capture'], 'new native receiver')
        sample = ask(peer, 'bench', side=1, repeat=12)
        assert sample['n'] == 12
        print('PASS 12 post-upgrade handoffs', sample)
        # The current release remembers whether the service was running.
        # Replace it with the same signed package while another app is in front.
        verify_emulator()
        old_pid = shell('pidof local.screenweave')
        closed = ask(peer,'state')['connection_stats']['closed']
        shell('input keyevent KEYCODE_HOME')
        assert b'Success' in adb('install','-r',str(apk))
        for _ in range(32):
            if '.DeskService' in shell('dumpsys activity services local.screenweave'):
                break
            time.sleep(.35)
        else:
            raise AssertionError('previously active service not restored')
        assert shell('pidof local.screenweave') != old_pid
        assert 'local.screenweave/' not in shell('dumpsys activity activities | grep -m1 topResumedActivity')
        # The killed process cannot send a final goodbye. Wait for a new
        # live transport, not the old ready bit inside the heartbeat lease.
        live = wait(peer, lambda v: v['connection_stats']['closed'] > closed and ready(v)
                    and v['can_capture'], 'new transport after package replacement', 23)
        print('PASS new transport, closures',live['connection_stats']['closed']-closed,flush=True)
        assert ask(peer,'bench',side=1,repeat=5)['n'] == 5
        print('PASS active service resumed after upgrade without changing foreground or pairing')
        shell(LAUNCH)
        time.sleep(.7)
        # An idle, sleeping tablet can be updated without waking the user.
        # Only the disposable AVD is put to sleep and woken here.
        verify_emulator()
        old_pid = shell('pidof local.screenweave')
        try:
            shell('input keyevent KEYCODE_HOME')
            shell('input keyevent KEYCODE_SLEEP')
            def dark(v):
                return any(d['id']==tablet and d['ready'] and (d['info'] or {}).get('screen_off')
                           and not d['info'].get('control') for d in v['devices'])
            before = wait(peer, dark, 'input blocked before sleeping update')['connection_stats']['closed']
            assert b'Success' in adb('install','-r',str(apk))
            wait(peer, lambda v: v['connection_stats']['closed'] > before and dark(v),
                 'new transport, still dark', 24)
            assert '.DeskService' in shell('dumpsys activity services local.screenweave')
            assert shell('pidof local.screenweave') != old_pid
            assert 'mWakefulness=Awake' not in shell('dumpsys power')
            assert not shell('pidof local.screenweave:mouse || true')
            assert shell('settings get secure enabled_accessibility_services') == services
        finally:
            shell('input keyevent KEYCODE_WAKEUP')
            shell('wm dismiss-keyguard')
        wait(peer, lambda v: ready(v) and v['can_capture'], 'upgraded tablet awake')
        assert ask(peer,'bench',side=1,repeat=5)['n'] == 5
        print('PASS sleeping update kept display dark, restored input only on wake, 5 handoffs')
        shell(LAUNCH)
        time.sleep(.7)
        click('设备与权限')
        for _ in range(5):
            items = tree()
            if any(n.get('text') == '退出共享服务' for n in items):
                break
            shell('input swipe 1040 802 1040 285 350')
        click('退出共享服务', items)
        assert any(n.get('text') == '开始连接' for n in tree())
        verify_emulator()
        assert b'Success' in adb('install','-r',str(apk))
        time.sleep(2)
        assert '.DeskService' not in shell('dumpsys activity services local.screenweave')
        print('PASS explicit exit survives package replacement')
        shell('am force-stop local.screenweave')
        shell(LAUNCH)
        time.sleep(1.5)
        assert any(n.get('text') == '开始连接' for n in tree())
        assert '.DeskService' not in shell('dumpsys activity services local.screenweave')
        print('PASS explicit service exit survives launcher reopen')
    finally:
        peer.stdin.close()
        peer.wait(timeout=6)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('apk', type=Path)
    run(parser.parse_args().apk)
