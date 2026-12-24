"""Use with two isolated peer.py processes. Staging and SSH destination are explicit."""
from pathlib import Path
import hashlib,json,os,socket,subprocess,sys,time
ROOT=Path(__file__).resolve().parents[1]
os.chdir(ROOT)
HOST=os.environ.get('SW_WINDOWS_HOST','')
REMOTE=os.environ.get('SW_REMOTE_DIR','AppData/Local/Temp/ScreenWeave-build')
def spawn(args):
    return subprocess.Popen(args,stdin=subprocess.PIPE,stdout=subprocess.PIPE,text=True,encoding='utf-8',bufsize=1)
def read(p):
    line=p.stdout.readline()
    if not line:raise RuntimeError(f'fixture exited ({p.poll()})')
    return json.loads(line)
def ask(p,op,**kwargs):
    p.stdin.write(json.dumps(dict(op=op,**kwargs))+'\n');p.stdin.flush();r=read(p)
    if isinstance(r,dict) and 'error' in r:raise RuntimeError(r['error'])
    return r
def wait(p,check,what,seconds=9):
    t=time.monotonic()
    while time.monotonic()-t<seconds:
        v=ask(p,'state')
        if check(v):return v
        time.sleep(.04)
    raise RuntimeError(f'{what}, last state {v["status"]} {v["message"]}')
def endpoint():
    dest=next(row.split()[1] for row in subprocess.check_output(['ssh','-G',HOST],text=True,stderr=subprocess.DEVNULL).splitlines()if row.startswith('hostname '))
    with socket.socket(socket.AF_INET,socket.SOCK_DGRAM) as s:
        s.connect((socket.gethostbyname(dest),22))
        return s.getsockname()[0]
def file_inbox(mac,win,a,b):
    # Keep the original mixed profile. Enabling every feature in peer.py used
    # to mask a disabled file picker and both directions of failed transfers.
    for p in (mac,win):
        ask(p,'prefs',values={'clipboard':False,'files':True,'drop':p is mac})
    profiles={}
    for p in (mac,win):
        v=wait(p,lambda x:x['devices'][0].get('file_send')=='inbox'
            and x['devices'][0]['info']['drop']==(p is win)
            and not x['devices'][0]['info']['clipboard'],'mixed file profile')
        d=v['devices'][0]
        assert d['file_direct_note'] and d['file_paste_note'] and not d['file_inbox_note']
        profiles[p]=v['prefs']
    for sender,receiver,target in [(win,mac,a),(mac,win,b)]:
        before=sorted(ask(receiver,'verify'))
        state=ask(sender,'state')
        req=dict(to=target['id'],epoch=state['layout']['epoch'])
        for blocked in ('drop','files'):
            try:ask(sender,'sample',type=blocked,**req)
            except RuntimeError as exc:assert str(exc)==state['devices'][0]['file_'+('direct' if blocked=='drop' else 'paste')+'_note'], str(exc)
            else:raise AssertionError('disabled transfer was permitted')
        for decision in ('cancel','accept_file'):
            offer=ask(sender,'sample',type=state['devices'][0]['file_send'],**req)
            event=ask(receiver,'event',kind='file_request')
            assert event and event['id']==offer['transfer']
            pending=ask(receiver,'state')['transfers']
            assert len(pending)==1 and pending[0]['type']=='inbox' and not pending[0]['started']
            assert pending[0]['items']==[{'name':'sample-桌面.bin','size':2097152}]
            assert not ask(receiver,'event',kind='clip_files',timeout=.15)
            assert sorted(ask(receiver,'verify'))==before
            ask(receiver,decision,id=event['id'])
            if decision=='accept_file':
                got=ask(receiver,'event',kind='received',timeout=20)
                assert got and got['type']=='inbox' and got['id']==event['id']
                before.append(hashlib.sha256(bytes(range(256))*8192).hexdigest())
            for p in (receiver,sender):
                assert wait(p,lambda x:not x['transfers'],'file inbox completion')['prefs']==profiles[p]
            assert sorted(ask(receiver,'verify'))==sorted(before)
        print(target['os'],'inbox, mixed settings, decline / accept, no clipboard, no settings changes, 2 MiB SHA-256 PASS',flush=True)
        if '--inbox-load' in sys.argv:
            source=b if sender is win else a
            ask(win,'layout',source=source['id'])
            epoch=ask(win,'state')['layout']['epoch']
            for p in (receiver,sender):
                v=wait(p,lambda x:x['layout']['epoch']==epoch and x['devices'][0]['file_send']=='inbox','new file session')
                assert v['prefs']==profiles[p]
            screens=ask(sender,'state')['layout']['screens']
            side=1 if next(row['x'] for row in screens if row['node']==source['id'])==0 else -1
            ask(receiver,'drain')
            mib=256
            digest=ask(sender,'prepare',type='inbox',to=target['id'],mib=mib)
            event=ask(receiver,'event',kind='file_request')
            assert event and not ask(receiver,'state')['transfers'][0]['started']
            assert sorted(ask(receiver,'verify'))==sorted(before)
            start=time.monotonic()
            ask(receiver,'accept_file',id=event['id'])
            wait(receiver,lambda v:any(t['bytes']>0 for t in v['transfers']),'inbox starts',15)
            loaded=ask(sender,'bench',side=side)
            received=ask(receiver,'event',kind='received',timeout=90)
            assert received and received['type']=='inbox' and received['id']==event['id']
            elapsed=time.monotonic()-start
            assert sorted(ask(receiver,'verify'))==sorted(before+[digest])
            for p in (receiver,sender):
                assert wait(p,lambda x:not x['transfers'],'large file completion')['prefs']==profiles[p]
            print(source['os'],f'{mib} MiB confirmed inbox SHA-256 PASS, elapsed {elapsed:.2f}s, simultaneous synthetic handoffs',loaded,flush=True)
def folder_inbox(mac,win,a,b):
    for sender,receiver,target in [(win,mac,a),(mac,win,b)]:
        before=[ask(p,'state')['prefs'] for p in (sender,receiver)]
        assert ask(sender,'state')['devices'][0]['file_folders']
        assert not ask(receiver,'tree')
        expected=None
        for attempt in ('decline','cancel','accept','same-name'):
            ask(receiver,'drain')
            menu=ask(sender,'state')['file_targets']
            assert len(menu)==1 and menu[0]['folders'] and len(menu[0]['ticket'])==32
            reply=ask(sender,'folder_sample',ticket=menu[0]['ticket'])
            key=reply['transfer']
            offer=ask(receiver,'event',kind='file_request',timeout=15)
            assert offer and offer['id']==key
            row=ask(receiver,'state')['transfers'][0]
            assert row['folders']==2 and row['count']==3 and not row['started']
            assert row['items'][0]['folder']=={'files':140,'folders':3}
            assert row['items'][1]['folder']=={'files':0,'folders':0}
            assert '同名.txt' not in str(row)
            if expected is None:
                expected=ask(sender,'tree',source=True)
                assert len(expected)==146 and '课件.2026/A/空目录' in expected
            if attempt!='same-name':assert not ask(receiver,'tree')
            if attempt=='decline':ask(receiver,'cancel',id=key)
            else:
                ask(receiver,'accept_file',id=key)
                if attempt=='cancel':
                    wait(receiver,lambda s:any(j['bytes']>0 for j in s['transfers']),'active folder')
                    ask(receiver,'cancel',id=key)
                else:
                    received=ask(receiver,'event',kind='received',timeout=25)
                    assert received and received['id']==key and received['folders']==2
            for p in (sender,receiver):wait(p,lambda s:not s['transfers'],'folder settled',15)
            if attempt in ('cancel','decline'):
                deadline=time.monotonic()+5
                while ask(receiver,'inbox_has_folder_items') and time.monotonic()<deadline:time.sleep(.05)
                assert not ask(receiver,'tree')
            elif attempt=='accept':
                assert ask(receiver,'tree')==expected
                assert ask(receiver,'mtimes')==ask(sender,'mtimes',source=True)==[1609459200]*3
            else:
                more={k.replace('课件.2026','课件.2026 (1)').replace('空文件夹','空文件夹 (1)').replace('清单.md','清单 (1).md'):v for k,v in expected.items()}
                assert ask(receiver,'tree')=={**expected,**more}
            assert ask(sender,'tree',source=True)==expected
            assert [ask(p,'state')['prefs'] for p in (sender,receiver)]==before
        # Reuse the same menu ticket path with a receiver-only policy.
        # The sender never selects, learns or overrides the policy.
        assert not before[1]['auto_accept_files']
        ask(receiver,'prefs',values={'auto_accept_files':True})
        try:
            ask(receiver,'drain')
            menu=ask(sender,'state')['file_targets']
            assert len(menu)==1 and menu[0]['folders']
            key=ask(sender,'folder_sample',ticket=menu[0]['ticket'])['transfer']
            received=ask(receiver,'event',kind='received',timeout=30)
            assert received and received['id']==key and received['folders']==2
            for p in (sender,receiver):wait(p,lambda s:not s['transfers'],'automatic folder completion')
            third={k.replace('课件.2026','课件.2026 (2)').replace('空文件夹','空文件夹 (2)').replace('清单.md','清单 (2).md'):v for k,v in expected.items()}
            assert ask(receiver,'tree')=={**expected,**more,**third}
            assert ask(sender,'tree',source=True)==expected
        finally:
            ask(receiver,'prefs',values={'auto_accept_files':False})
        assert [ask(p,'state')['prefs'] for p in (sender,receiver)]==before
        print(target['os'],'PASS automatic receive, new folder from menu, SHA-256, collisions, no extra copy, back to manual',flush=True)
        print(target['os'],'PASS nested folder, menu ticket, 140 files + loose file, 64 MiB, SHA-256, empty directories, modification times, overlapping selections, decline, cancel, collision, no archive or leftovers',flush=True)
def main():
    if not HOST:raise SystemExit("Set SW_WINDOWS_HOST to your own Windows SSH alias")
    subprocess.run(['scp','-q','tests/peer.py',os.path.join(os.getenv('CARGO_TARGET_DIR','target'),'x86_64-pc-windows-gnullvm/release/screenweave.dll'),HOST+':'+REMOTE+'/'],check=True)
    mac=spawn([sys.executable,'tests/peer.py',os.path.join(os.getenv('CARGO_TARGET_DIR','target'),'aarch64-apple-darwin/release/libscreenweave.dylib')])
    win=spawn(['ssh','-o','BatchMode=yes',HOST,'python -u '+REMOTE+'/peer.py '+REMOTE+'/screenweave.dll'])
    try:
        a=read(mac);b=read(win)
        addr=endpoint()+':'+a['addr'].split(':')[-1]
        print('isolated native libraries loaded on Mac and Windows',flush=True)
        ask(win,'connect',addr=addr,id=a['id'])
        pending=lambda x:len(x['pending'])==1
        pa=wait(mac,pending,'Mac waiting for connection')['pending'][0]
        pb=wait(win,pending,'Windows waiting for connection')['pending'][0]
        assert pa['code']==pb['code'] and pa['id']==b['id'] and pb['id']==a['id']
        for p,other in [(mac,pa),(win,pb)]:ask(p,'approve',id=other['id'],code=other['code'])
        wait(win,lambda x:x['devices'] and x['devices'][0]['info'],'two-way authentication')
        ask(win,'pause',paused=False)
        for p in (mac,win):wait(p,lambda x:x['active'] and x['devices'][0]['ready'],'layout convergence')
        print('matched TLS channel binding, pair and unpause PASS',flush=True)
        for sender,receiver,target in [(mac,win,b),(win,mac,a)]:
            assert not ask(sender,'state')['prefs']['manual_text']
            assert not ask(sender,'state')['prefs']['files']
            ask(sender,'share',to=target['id'],type='text',text='Automatic · '+target['os'])
            assert ask(receiver,'event',kind='clip_text')['text']=='Automatic · '+target['os']
        print('first pair automatic text in both directions PASS',flush=True)
        for p in (mac,win):
            ask(p,'prefs',values={'manual_text':True,'files':True})
        for p in (mac,win):
            wait(p,lambda x:x['devices'][0]['info']['manual_text'] and x['devices'][0]['info']['files'],'manual mode and file clipboard')
        for sender,receiver,target in [(mac,win,b),(win,mac,a)]:
            req=dict(to=target['id'],type='text',text='Test 测试 · 123')
            try:ask(sender,'share',**req)
            except RuntimeError:pass
            else:raise AssertionError('automatic text should be off')
            ask(sender,'share',**req,manual=True)
            assert ask(receiver,'event',kind='clip_text')['text']==req['text']
            ask(sender,'sample',type='files',to=target['id'])
            ready=ask(receiver,'event',kind='clip_files');assert ready
            assert ask(receiver,'verify')==[]
            ask(receiver,'paste',id=ready['id'])
            assert ask(receiver,'event',kind='received',timeout=20)
            assert ask(receiver,'verify')==[hashlib.sha256(bytes(range(256))*8192).hexdigest()]
            try:ask(sender,'sample',type='drop',to=target['id'])
            except RuntimeError as exc:assert '确认接收' in str(exc)
            else:raise AssertionError('direct transfer bypassed desktop confirmation')
            assert len(ask(receiver,'verify'))==1
            print(target['os'],'manual text, 2 MiB lazy paste, SHA-256, direct-save bypass refused PASS',flush=True)
        for sender,receiver,source in [(win,mac,b),(mac,win,a)]:
            ask(win,'layout',source=source['id'])
            rev=ask(win,'state')['layout']['epoch']
            for p in (mac,win):wait(p,lambda v:v['layout']['epoch']==rev and v['devices'][0]['ready'],'source change')
            m=ask(sender,'state')['layout']['screens']
            dx=12 if next(row['x']for row in m if row['node']==source['id'])==0 else -12
            if sender is win:
                # Simulate a local app switching focus on a button down and
                # swallowing its up. Do not send a click to either real OS.
                for button in range(1, 6):
                    assert not ask(sender,'test_input',args=[1,0,0,0,0,button,1])
                    assert not ask(sender,'test_input',args=[0,639 if dx>0 else 0,200,dx,0,0,0])
                    assert ask(sender,'state')['input_busy']
                    assert ask(sender,'test_input',args=[8,0,0,0,0,button,0])
                    assert not ask(sender,'state')['input_busy']
                assert not ask(receiver,'event',kind='input',timeout=.15)
                print('Windows five missing local releases repaired without peer clicks PASS',flush=True)
            assert ask(sender,'test_input',args=[0,639 if dx>0 else 0,200,dx,0,0,0])
            assert ask(receiver,'event',kind='motion')
            assert ask(sender,'test_input',args=[3,0,0,0,0,4,1])
            assert ask(receiver,'event',kind='input')['code']==4
            assert ask(sender,'test_input',args=[3,0,0,0,0,4,0])
            assert ask(receiver,'event',kind='input')['down']==False
            assert ask(sender,'test_input',args=[0,0,0,-dx*2,0,0,0])
            print(source['os'],'synthetic edge, movement, key event PASS (no OS hooks)',flush=True)
            ask(receiver,'drain')
            baseline=ask(sender,'bench',side=1 if dx>0 else -1)
            print(source['os'],'to peer, idle channel acknowledgements',baseline,flush=True)
            ask(receiver,'drain')
            if '--stress' in sys.argv or '--oversize' in sys.argv:
                mib=4097 if '--oversize' in sys.argv else 1024
                dest=a if sender is win else b
                expected=ask(sender,'prepare',mib=mib,to=dest['id'])
                offer=ask(receiver,'event',kind='clip_files')
                assert offer and offer['items'][0]['size']==mib*1024**2
                time.sleep(60)
                known=ask(receiver,'state')['transfers']
                assert len(known)==1 and not known[0]['started'] and known[0]['bytes']==0
                start=time.monotonic()
                ask(receiver,'paste',id=offer['id'])
                wait(receiver,lambda v:any(t['bytes']>0 for t in v['transfers']),'large transfer starts',15)
                loaded=ask(sender,'bench',side=1 if dx>0 else -1)
                assert ask(receiver,'event',kind='received',timeout=180)
                elapsed=time.monotonic()-start
                hashes=ask(receiver,'verify')
                assert len(hashes)==3 and expected in hashes
                print(source['os'],f'{mib} MiB, metadata only 60 s, receive and SHA-256 PASS',round(elapsed,2),'s',round(mib/elapsed,2),'MiB/s',flush=True)
                print(source['os'],'under load',loaded,'delta p95_ms',round(loaded['p95_ms']-baseline['p95_ms'],3),flush=True)
                ask(receiver,'drain')
        file_inbox(mac,win,a,b)
        folder_inbox(mac,win,a,b)
        ask(win,'pause',paused=True)
        wait(mac,lambda v:not v['active'],'explicit pause')
        print('master pause PASS',flush=True)
    finally:
        for p in [mac,win]:
            if p.poll()is None:
                try:p.stdin.write('{"op":"exit"}\n');p.stdin.flush();p.wait(timeout=4)
                except Exception:p.terminate()
if __name__=='__main__':main()
