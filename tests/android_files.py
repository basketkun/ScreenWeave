"""File picker and folder round trip. Dedicated, blank English API 36 AVD only.

The AVD must be named SWFilesQA, with a 1440x900 screen and 200 dpi. Install
the release APK and open its welcome page. No accessibility or wake test.
"""
import hashlib
import os
import sys
import time
from pathlib import Path
from android_tablet import adb, click, label, pair, shell, tap, tree, verify_emulator, xy
from mac_windows import ask, wait, spawn, read

DEST = '/sdcard/Documents/SWInbox'
SRC = '/sdcard/Documents/SWSource'

def contents(path):
    hashes = shell("cd "+path+" && find . -type f -exec sha256sum '{}' +")
    files = {line[68:]:line[:64] for line in hashes.splitlines()}
    dirs = shell("cd "+path+" && find . -mindepth 1 -type d")
    return {**files, **{n[2:]:None for n in dirs.splitlines()}}

def save_preview():
    preview=os.environ.get('SW_FILE_PREVIEW')
    if preview:
        Path(preview).write_bytes(adb('exec-out','screencap','-p'))

def choose_tree(name, step):
    nodes=tree()
    step(nodes)
    click(name)
    click('USE THIS FOLDER')
    nodes=tree()
    assert any('access files in '+name in n.get('text','') for n in nodes)
    click('ALLOW',nodes)

def run():
    verify_emulator()
    assert adb('emu','avd','name').decode().splitlines()[0]=='SWFilesQA'
    assert shell('getprop ro.build.version.sdk')=='36'
    assert shell("test ! -e "+DEST+" && test ! -e "+SRC+" && test ! -e /sdcard/Documents/test.txt && echo empty")=='empty'
    click('开始连接')
    buttons=tree()
    if any('notifications?' in n.get('text','') for n in buttons):
        click('DON’T ALLOW',buttons)
    click('＋  添加设备')
    os.environ.update(SW_TWO_DISPLAYS='1',SW_PEER_NAME='Mac · 测试桌面',SW_BIND='127.0.0.1:0')
    p=spawn([sys.executable,'tests/peer.py',os.environ['SW_TEST_LIB']])
    try:
        peer=read(p)
        phone=pair(p,peer)
        wait(p,lambda v:v['active'] and v['devices'][0]['file_folders'],'file inbox')
        ask(p,'prefs',values={'clipboard':False,'drop':False})
        before=ask(p,'state')['prefs']
        assert shell("settings get secure enabled_accessibility_services") in ('null','')
        shell("mkdir -p "+DEST+" "+SRC+"/unit/blank "+SRC+"/course; cd "+SRC+
              "; echo test123 >unit/data.txt; echo test456 >course/data.txt; touch empty.bin; "
              "dd if=/dev/zero of=unit/sample.bin bs=1048576 count=12 2>/dev/null; echo loose >../test.txt")
        def settled():
            return wait(p,lambda v:not v['transfers'],'complete',45)
        def offer():
            targets=ask(p,'state')['file_targets']
            assert len(targets)==1 and targets[0]['folders']
            key=ask(p,'folder_sample',ticket=targets[0]['ticket'])['transfer']
            wait(p,lambda v:any(j['id']==key and not j['preparing'] for j in v['transfers']),'folder offer')
            time.sleep(.35)
            return key
        def take():
            incoming=wait(p,lambda v:any(j['direction']=='in' for j in v['transfers']),'incoming')['transfers'][0]
            assert not incoming['started'] and incoming['bytes']==0
            ask(p,'accept_file',id=incoming['id'])
            got=ask(p,'event',kind='received',timeout=40)
            assert got and got['id']==incoming['id']
            settled()
        offer()
        buttons=tree()
        click('文件传输  1',buttons)
        nodes=tree()
        assert not any('请打开「文件传输」' in n.get('text','') for n in nodes)
        label('课件.2026',nodes)
        assert any('140 个文件' in n.get('text','') for n in nodes)
        save_preview()
        accept=xy(label('接收',nodes))
        click('拒收',nodes)
        settled()
        assert not contents(DEST)
        offer()
        tap(*accept)
        assert '已接收' in settled()['message']
        label('空文件夹')
        click('更改…')
        choose_tree('SWInbox',lambda nodes:click('Documents',nodes))
        source=ask(p,'tree',source=True)
        assert len(source)==146 and not contents(DEST)
        offer()
        tap(*accept)
        assert '已接收' in settled()['message'] and contents(DEST)==source
        print('PASS Mac to Android 146 entries, SHA-256, default and SAF targets, badge, decline, no accessibility',flush=True)
        key=offer()
        tap(*accept)
        job=wait(p,lambda v:any(t['bytes']>0 for t in v['transfers']),'active')['transfers'][0]
        ask(p,'cancel',id=key)
        settled()
        # The sender settles before the SAF provider finishes removing its
        # partial tree. Wait for cleanup before opening any paths for hashing.
        for _ in range(50):
            if not shell("cd "+DEST+" && find . -maxdepth 1 -name '.sw-*.part'"):break
            time.sleep(.1)
        else:
            raise AssertionError("cancelled transfer left a partial root")
        assert contents(DEST)==source
        print('PASS cancelled with',job['bytes'],'bytes in flight, no extra file or leftover',flush=True)
        def auto_receive(enabled):
            nodes=tree()
            _,y=xy(label('自动接收文件',nodes))
            switches=[n for n in nodes if n.get('checkable')=='true' and abs(xy(n)[1]-y)<55
                      and xy(n)[0]>xy(label('自动接收文件',nodes))[0]]
            assert len(switches)==1 and switches[0].get('checked')==str(not enabled).lower()
            tap(*xy(switches[0]))
            changed=tree()
            assert any(n.get('checkable')=='true' and n.get('bounds')==switches[0].get('bounds')
                       and n.get('checked')==str(enabled).lower() for n in changed)
        auto_receive(True)
        # Do not rely on an observable waiting state. Small transfers can
        # finish before the UI gets its next frame.
        targets=ask(p,'state')['file_targets']
        ask(p,'folder_sample',ticket=targets[0]['ticket'])
        assert '已接收' in settled()['message']
        auto_receive(False)
        offer()
        click('拒收')
        settled()
        print('PASS Android automatic receive to selected SAF folder, toggle off restores manual confirmation',flush=True)
        more={k.replace('课件.2026','课件.2026 (1)').replace('空文件夹','空文件夹 (1)').replace('清单.md','清单 (1).md'):v for k,v in source.items()}
        assert contents(DEST)=={**source,**more} and ask(p,'tree',source=True)==source
        click('选文件夹…')
        choose_tree('SWSource',lambda nodes:click('Documents',nodes))
        expected={'SWSource/'+k:v for k,v in contents(SRC).items()}
        expected['SWSource']=None
        take()
        assert ask(p,'tree')==expected
        click('选文件…')
        click('Documents')
        click('test.txt')
        take()
        expected['test.txt']=hashlib.sha256(b'loose\n').hexdigest()
        assert ask(p,'tree')==expected
        click('选文件…')
        click('test.txt')
        job=wait(p,lambda v:len(v['transfers'])==1,'change before approval')['transfers'][0]
        shell("echo 'longer' >>/sdcard/Documents/test.txt")
        ask(p,'accept_file',id=job['id'])
        settled()
        assert ask(p,'tree')==expected
        assert ask(p,'state')['prefs']==before
        print('PASS Android to Mac picker, 12 MiB nested folder, zero bytes, same names, changed source, preferences',flush=True)
    finally:
        if p.poll() is None:
            p.stdin.write('{"op":"exit"}\n')
            p.stdin.flush()
            p.wait(timeout=6)

if __name__=='__main__':
    run()
