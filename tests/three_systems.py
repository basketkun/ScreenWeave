"""Interactive lab for two native desktop libraries and a dedicated Android emulator.

Run with no existing pairings on the emulator, app in foreground on "添加设备".
Desktop peers use synthetic panels and never touch the real keyboard or clipboard.
"""
from android_tablet import ADB, SERIAL, verify_emulator, tree, xy, tap, shell, click, label, screenshot, complete_pair, submit_field
from mac_windows import ask, read, wait, spawn, endpoint, HOST, REMOTE
import json, os, re, socket, subprocess, sys, time

def address(p):
    return p['addr'].rsplit(':',1)[1]

def frozen_edge(origin, tablet, marker):
    """Opt-in test. Resume the QA emulator explicitly, never claim DNS-SD
    itself revived the suspended virtual machine or a particular vendor OS."""
    import pty, select
    port = int(SERIAL.split(':')[-1].split('-')[-1])
    if SERIAL.startswith('127.0.0.1:'):
        port -= 1
    assert 5554 <= port <= 5598 and port % 2 == 0
    console = [ADB,'-P',os.getenv('SW_ADB_PORT','5037'),'-s',f'emulator-{port}','emu','avd']
    def avd(command):
        result = subprocess.check_output(console+[command],text=True,timeout=6)
        assert 'OK' in result
        return result.strip().splitlines()[0]
    ident = shell('getprop ro.boot.qemu.avd_name')
    assert ident and shell('getprop ro.kernel.qemu') == '1' and avd('name') == ident
    assert 'running' in avd('status') and 'mWakefulness=Awake' not in shell('dumpsys power')
    master, slave = pty.openpty()
    browser = subprocess.Popen(['/usr/bin/dns-sd','-B','_swwake._udp.','local.'],
                               stdout=slave,stderr=slave,stdin=subprocess.DEVNULL)
    os.close(slave)
    try:
        try:
            avd('stop')
            def disconnected(v):
                return any(d['id']==tablet and d['reconnecting'] and not d['online']
                           and not d['can_wake'] for d in v['devices'])
            v = wait(origin,disconnected,'frozen tablet lost its heartbeat',seconds=10)
            before = v['connection_stats']['rejoined_wakes']
            assert not v['remote'] and not ask(origin,'test_input',args=[0,639,220,12,0,0,0])
            until = time.monotonic()+3.5
            data = b''
            while time.monotonic()<until and b'sw-'+marker.encode()+b'-' not in data:
                if select.select([master],[],[],.1)[0]:
                    data += os.read(master,8192)
            assert any(b'Add' in line and b'sw-'+marker.encode()+b'-' in line for line in data.splitlines())
            assert not ask(origin,'state')['remote']
        finally:
            if avd('name')==ident:
                avd('start')
        wait(origin,lambda v:v['connection_stats']['rejoined_wakes']==before+1 and not v['remote'],
             'fresh authorized wake after emulator resumed')
        print('PASS desktop edge announced over mDNS, matching rejoin without capture',flush=True)
    finally:
        browser.terminate()
        browser.wait(timeout=4)
        os.close(master)

def pair_android(p,host):
    items=tree()
    field=next(n for n in items if n.get('class')=='android.widget.EditText')
    tap(*xy(field))
    shell('input text '+host+':'+address(ask(p,'state')))
    time.sleep(.45)
    if 'mInputShown=true' in shell('dumpsys input_method | grep mInputShown'):
        shell('input keyevent 4');time.sleep(.45)
    submit_field('按地址连接',items)
    pending=wait(p,lambda v:len(v['pending'])==1,'Android connection')['pending'][0]
    complete_pair(p,pending,tree())
    wait(p,lambda v:any(d['id']==pending['id'] and d['info'] for d in v['devices']),'Android approval')
    click('完成')
    return pending['id']

def run():
    local='--loopback' in sys.argv
    recovery='--wake-recovery' in sys.argv
    if recovery and (local or '--bench' not in sys.argv or sys.platform!='darwin'):
        raise SystemExit('Use --bench --wake-recovery on a Mac with a dedicated AVD and Windows test host')
    if not HOST and not local:raise SystemExit("Set SW_WINDOWS_HOST or choose --loopback for two isolated native test peers")
    verify_emulator()
    target=os.getenv('CARGO_TARGET_DIR','target')
    native=[sys.executable,'tests/peer.py',os.path.join(target,'aarch64-apple-darwin/release/libscreenweave.dylib')]
    if local:
        os.environ.update(SW_BIND='127.0.0.1:0',SW_PEER_NAME='测试桌面 A')
        print('Isolated topology: w and m are two macOS test peers, a is the Android emulator.',flush=True)
    else:
        subprocess.run(['scp','-q','tests/peer.py',os.path.join(target,'x86_64-pc-windows-gnullvm/release/screenweave.dll'),HOST+':'+REMOTE+'/'],check=True)
    peers={'m':spawn(native + (['--test-discovery'] if recovery else []))}
    if local:os.environ['SW_PEER_NAME']='测试桌面 B'
    discovery=' --test-discovery' if recovery else ''
    peers['w']=spawn(native if local else ['ssh','-o','BatchMode=yes',HOST,'python -u '+REMOTE+'/peer.py '+REMOTE+'/screenweave.dll'+discovery])
    win,mac=peers['w'],peers['m']
    try:
        data={k:read(v) for k,v in peers.items()}
        ids={k:d['id'] for k,d in data.items()}
        ask(win,'connect',addr=('127.0.0.1' if local else endpoint())+':'+address(data['m']),id=ids['m'])
        a,b=[wait(p,lambda v:len(v['pending'])==1,'two desktops')['pending'][0] for p in [win,mac]]
        assert a['code']==b['code'] and a['id']==ids['m'] and b['id']==ids['w']
        for p,r in [(win,a),(mac,b)]:ask(p,'approve',id=r['id'],code=r['code'])
        for p in [win,mac]:wait(p,lambda v:v['devices'] and v['devices'][0]['info'],'desktop pair')
        print('PASS isolated desktop pairing' if local else 'PASS Windows + Mac pair')
        if local:winip='10.0.2.2'
        else:
            dest=next(row.split()[1] for row in subprocess.check_output(['ssh','-G',HOST],text=True,stderr=subprocess.DEVNULL).splitlines() if row.startswith('hostname '))
            winip=socket.gethostbyname(dest)
        def connect(k):
            tablet=pair_android(peers[k],winip if k=='w' else '10.0.2.2')
            assert ids.setdefault('a',tablet)==tablet
            print('PASS Android +',k,'pair')
        def setup():
            ask(win,'pause',paused=False)
            for p in [win,mac]:
                wait(p,lambda v:len(v['devices'])==2 and len(v['layout']['screens'])==3 and all(d['ready'] for d in v['devices']),'three platforms ready')
            print('PASS three peer-to-peer connections ready')
        def arrange(source,order):
            v=ask(win,'state')
            screens=v['layout']['screens']
            x=0
            for key in order:
                s=next(s for s in screens if s['node']==ids[key])
                s['x']=x;s['y']=0
                x+=s['w']
            ask(win,'layout',source=ids[source],screens=screens)
            rev=ask(win,'state')['layout']['epoch']
            for p in [win,mac]:wait(p,lambda v:v['layout']['epoch']==rev and all(d['ready'] for d in v['devices']),'settled')
        def bench():
            for source,target in [('w','m'),('m','w'),('m','a'),('w','a')]:
                order=source+target+next(k for k in ids if k not in (source,target))
                arrange(source,order)
                if target in peers:ask(peers[target],'drain')
                result=ask(peers[source],'bench',side=1)
                if target in peers:ask(peers[target],'drain')
                print('PASS',source,'to',target,result,flush=True)
            arrange('a','maw')
        def state():
            for name,p in peers.items():
                v=ask(p,'state')
                print(name,v['status'],'origin',v['source'],'screens',[(list(ids.keys())[list(ids.values()).index(s['node'])],s['x'],s['y'])for s in v['layout']['screens']if s['node'] in ids.values()],'peers',[(d['os'],d['online'],d['ready'],[k for k in ('control','drop','clipboard')if(d['info']or{}).get(k)])for d in v['devices']])
        try:
            connect('w')
            click("＋  添加设备")
            connect('m')
            time.sleep(.8)
            setup();state()
            if '--bench' in sys.argv:
                if recovery:
                    ask(win,'pairing',enabled=False)
                bench()
                # This branch only runs after verify_emulator() and exercises
                # the real screen broadcasts. Never issue a device unlock on a host.
                def tablet_is_dark(v,dark):
                    return any(d['id']==ids['a'] and d['ready'] and (d['info'] or {}).get('screen_off')==dark
                               and (d['info'] or {}).get('control')!=dark for d in v['devices'])
                # A power-key wake only tests resuming the link. Exercise the
                # real edge path too, from each desktop, with no host hooks.
                def marker(v):
                    return next(((d['info'] or {}).get('wake_hint','') for d in v['devices'] if d['id']==ids['a']),'')
                previous = ''
                for cycle,source in enumerate(('w','m','w')):
                    arrange(source,source+'a'+('m' if source=='w' else 'w'))
                    origin=peers[source]
                    verify_emulator()
                    try:
                        shell('input keyevent KEYCODE_SLEEP')
                        for p in [win,mac]:
                            wait(p,lambda v:tablet_is_dark(v,True) and v['active'] and len(v['layout']['screens'])==3,'retained dark tablet')
                        wait(origin,lambda v:any(d['id']==ids['a'] and d['can_wake'] for d in v['devices']),'edge wake advertised')
                        v=wait(origin,lambda v:bool(marker(v)),'system discovery registered on Android')
                        assert re.fullmatch('[0-9a-f]{16}',marker(v)) and marker(v)!=previous
                        previous=marker(v)
                        assert not marker(ask(peers['m' if source=='w' else 'w'],'state'))
                        print('PASS only the current source received a fresh sleep marker',source,flush=True)
                        time.sleep(2.2)
                        assert 'mWakefulness=Awake' not in shell('dumpsys power')
                        if recovery and cycle in (1,2):
                            frozen_edge(origin,ids['a'],previous)
                        else:
                            assert not ask(origin,'test_input',args=[0,639,220,12,0,0,0])
                        deadline=time.monotonic()+5
                        while 'mWakefulness=Awake' not in shell('dumpsys power'):
                            if time.monotonic()>deadline:
                                raise AssertionError('edge did not light the emulator display')
                            time.sleep(.1)
                        assert not ask(origin,'state')['remote'], 'wake must not capture input'
                        print('PASS',source,'edge lit emulator display without taking focus',flush=True)
                    finally:
                        if 'mWakefulness=Awake' not in shell('dumpsys power'):
                            shell('input keyevent KEYCODE_WAKEUP')
                        shell('wm dismiss-keyguard')
                    for p in [win,mac]:
                        wait(p,lambda v:tablet_is_dark(v,False) and not marker(v),'tablet ready after wake')
                    time.sleep(.6)
                print('PASS three sleep/wake cycles without reopening the app')
                return
        except Exception as exc:
            if '--bench' in sys.argv:raise
            print('Setup stopped at',str(exc)[:160])
        while True:
            s=input('three> ').strip()
            if s=='stop':break
            try:
                if s=='state':state()
                elif s=='setup':setup()
                elif s=='bench':bench()
                elif s.startswith('pair '):connect(s.split()[1])
                elif s.startswith('arrange '):arrange(*s.split()[1:])
                else:
                    k,msg=s.split(' ',1);cmd=json.loads(msg);op=cmd.pop('op')
                    for field in ('to','id','source'):
                        if cmd.get(field) in ids:cmd[field]=ids[cmd[field]]
                    print(str(ask(peers[k],op,**cmd))[:450])
            except Exception as exc:print(str(exc)[:210])
    finally:
        for p in peers.values():
            if p.poll() is None:
                try:p.stdin.write('{"op":"exit"}\n');p.stdin.flush();p.wait(timeout=5)
                except Exception:p.terminate()
if __name__=='__main__':run()
