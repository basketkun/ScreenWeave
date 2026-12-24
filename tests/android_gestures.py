"""Exercise real Android View events. Requires a dedicated 1440 x 900 emulator,
a running desk with control allowed, and the Add Device dialog open.
Only the emulator receives input. No desktop hooks or clipboard APIs are used.
--native-recovery explicitly opts a disposable AVD into its test Shizuku manager.
Start Shizuku v13 in that same AVD first. The test stops only the separate
ScreenWeave mouse worker to simulate a lost Binder while retaining the link.
--native-sleep uses the same setup, then checks actual screen broadcasts.
"""
import os, re, sys, time, subprocess
from android_tablet import verify_emulator, click, label, tree, shell, screenshot, tap, xy
from mac_windows import ask, read, wait, spawn
from three_systems import pair_android

def worker():
    return shell("pidof local.screenweave:mouse || true")


def native_test_panel():
    verify_emulator()
    assert shell('pidof shizuku_server || true'), 'start Shizuku on the test AVD'
    items = tree()
    y = xy(label('原生鼠标',items))[1]
    switch = next(n for n in items if n.get('checkable')=='true' and abs(xy(n)[1]-y)<42)
    probe = xy(label('测试鼠标',items))
    time.sleep(.9)
    if switch.get('checked') != 'true':
        tap(*xy(switch))
        confirm = xy(label('继续授权'))
        time.sleep(.85)
        tap(*confirm)
        time.sleep(1)
        manager = 'moe.shizuku.privileged.api/moe.shizuku.manager.authorization.RequestPermissionActivity'
        if manager in shell('dumpsys activity activities |grep topResumedActivity'):
            popup = tree()
            assert label('Allow 屏间 to access Shizuku?',popup) is not None
            time.sleep(1)
            click('Allow all the time',popup)
            time.sleep(1)
            if not worker():
                # UIAutomator may restart the accessibility service between
                # the initial request and the manager returning the grant.
                verify_emulator()
                tap(*xy(switch))
                time.sleep(.7)
                tap(*confirm)
    verify_emulator()
    time.sleep(1.3)
    assert worker().isdigit(), 'native worker did not start'
    tap(*probe)


def exercise_recovery(send, button):
    # The AVD and tested app must both still match. Never signal a host
    # process, the Shizuku manager, or an arbitrary PID.
    verify_emulator()
    old = worker()
    assert old.isdigit()
    assert shell(f'ps -p {old} -o NAME |tail -1') == 'local.screenweave:mouse'
    shell(f'kill -TERM {old}')
    time.sleep(.15)
    assert not worker()
    # One continuous fallback drag must outlive the native rebind. A new
    # mouse click and native scroll then prove that routing recovered.
    button(True)
    for _ in range(95):
        send(0,1,0)
        time.sleep(.017)
    restored = worker()
    assert restored.isdigit() and restored != old
    button(False)
    time.sleep(.4)
    button(True)
    time.sleep(.08)
    button(False)
    time.sleep(.24)
    send(2,dy=1)
    time.sleep(.5)
    status = next(n.get('text') for n in tree() if '单击 ' in n.get('text',''))
    print('View after worker interruption',status)
    assert '鼠标' in status and '单击 1' in status and '拖动 1' in status and '取消 0' in status
    assert re.search(r'垂直 +1\.0',status)
    print('PASS fallback drag across actual Shizuku worker restart, no ghost tap, native click and scroll')


def exercise_sleep(peer, tablet, send, button):
    def state(v, dark):
        return any(d['id']==tablet and d['ready'] and (d['info'] or {}).get('screen_off')==dark
                   and (d['info'] or {}).get('control')!=dark for d in v['devices'])
    original = worker()
    assert original.isdigit()
    for _ in range(3):
        verify_emulator()
        try:
            shell('input keyevent KEYCODE_SLEEP')
            wait(peer, lambda v: state(v, True), 'tablet input blocked while dark')
            time.sleep(1.8)
            dark_worker = worker()
        finally:
            shell('input keyevent KEYCODE_WAKEUP')
            shell('wm dismiss-keyguard')
        wait(peer, lambda v: state(v, False), 'tablet input restored')
        time.sleep(.6)
        assert dark_worker == original and worker() == original, 'working native service discarded on sleep'
    verify_emulator()
    assert ask(peer, 'state')['remote'] is False
    send(0,721,0)
    time.sleep(.4)
    button(True)
    time.sleep(.08)
    button(False)
    time.sleep(.3)
    send(2,dy=1)
    time.sleep(.5)
    status = next(n.get('text') for n in tree() if '单击 ' in n.get('text',''))
    print('View after three sleep cycles',status)
    assert '鼠标' in status and '单击 1' in status and '取消 0' in status and '垂直 1.0' in status
    ask(peer, 'pause', paused=True)
    for _ in range(25):
        if not worker(): break
        time.sleep(.15)
    assert not worker(), 'explicit pause must release the worker'
    print('PASS same worker across sleep, blocked while dark, native click and scroll, explicit pause released')
    ask(peer, 'pause', paused=False)
    wait(peer, lambda v: state(v, False) and v['active'], 'resume after explicit pause')
    for _ in range(40):
        if worker(): break
        time.sleep(.2)
    assert worker().isdigit() and worker() != original
    verify_emulator()
    click('完成')
    click('设备与权限')
    for _ in range(5):
        items = tree()
        if any(n.get('text') == '退出共享服务' for n in items): break
        shell('input swipe 1040 802 1040 285 350')
    time.sleep(1)
    assert worker().isdigit()
    click('退出共享服务', items)
    for _ in range(25):
        if not worker(): break
        time.sleep(.15)
    assert not worker() and '.DeskService' not in shell('dumpsys activity services local.screenweave')
    print('PASS sharing exit released the new worker while accessibility stayed enabled')


def run():
    verify_emulator()
    os.environ.update(SW_BIND='127.0.0.1:0',SW_PEER_NAME='Mouse fixture')
    dylib=os.getenv('SW_TEST_LIB','target/aarch64-apple-darwin/release/libscreenweave.dylib')
    p=spawn([sys.executable,'tests/peer.py',dylib])
    try:
        me=read(p)['id']
        target=pair_android(p,'10.0.2.2')
        time.sleep(.6)
        v=ask(p,'state')
        if not v['is_leader']:
            ask(p,'lead',id=me)
        v=wait(p,lambda v:v['is_leader'] and len(v['layout']['screens'])==2,'lead transfer')
        ask(p,'pause',paused=False)
        screens=v['layout']['screens']
        for s in screens:
            s.update(x=0 if s['node']==me else 640,y=0)
        ask(p,'layout',screens=screens,source=me,mouse=True)
        click('键盘与鼠标')
        time.sleep(.45)
        click('更多设置 · 侧键与切屏')
        for _ in range(5):
            if any(n.get('text')=='测试鼠标' for n in tree()):break
            shell('input swipe 1080 740 1080 390 300');time.sleep(.4)
        time.sleep(.4)
        assert sys.argv[1:] in ([], ['--native-recovery'], ['--native-sleep'])
        native = len(sys.argv) == 2
        if native:
            native_test_panel()
        else:
            click('测试鼠标')
        time.sleep(.7)
        v=wait(p,lambda v:v['devices'][0]['ready'] and (v['devices'][0]['info'] or {}).get('control'),'accessibility and input permission')
        print('Paired on a synthetic desk, real Android View ready',flush=True)
        def send(kind=0,dx=0,dy=0,code=0,pressed=False):
            assert ask(p,'test_input',args=[kind,639,440,dx,dy,code,int(pressed)]), (kind,code)
        def button(down,code=1):send(1,code=code,pressed=down)
        if '--native-sleep' in sys.argv:
            exercise_sleep(p,target,send,button)
            return
        send(0,721,0)
        time.sleep(.35)
        if native:
            exercise_recovery(send, button)
            return
        screenshot('test-hover')
        button(True)
        time.sleep(.8)
        screenshot('test-still-held')
        button(False)
        time.sleep(.17)
        for _ in range(3):
            button(True);time.sleep(.045);button(False)
            send(0,22,0)  # No pause between release and movement.
            time.sleep(.075)
        time.sleep(.15)
        screenshot('test-rapid')
        # Dumping the accessibility tree here interrupts the active service on
        # some emulators. Read once after the final release.
        button(True)
        time.sleep(.04)
        for i in range(45):
            send(0,4,1);time.sleep(.009)
        screenshot('test-dragging')
        button(False)
        time.sleep(.15)
        for i in range(15):
            send(2,dy=.1);time.sleep(.008)
        time.sleep(.22)
        for i in range(20):
            send(2,dx=.08);time.sleep(.009)
        time.sleep(.3)
        screenshot('test-wheel')
        button(True,2);time.sleep(.04);button(False,2)
        time.sleep(.85)
        screenshot('test-secondary')
        items=tree()
        status=next((n.get('text') for n in items if '单击 'in n.get('text','')),None)
        print('View result',status)
        assert status
        matches=[int(re.search(word+r'\s+(\d+)',status)[1]) for word in ['单击','长按','拖动','取消']]
        assert matches[0]==3 and matches[1]==2 and matches[2]==3 and matches[3]==0,matches
        print('PASS live long press, rapid clicks, drag, vertical/horizontal scroll, secondary click')
    finally:
        if p.poll() is None:
            try:
                p.stdin.write('{"op":"exit"}\n');p.stdin.flush();p.wait(timeout=6)
            except Exception:p.terminate()

if __name__=='__main__':run()
