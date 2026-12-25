"""Pair an isolated Android TV emulator from a synthetic desktop with a D-pad.

Use a fresh TV APK with accessibility enabled, pairing screen open, no other
devices. Like android_tablet.py this refuses to interact with a physical device.
"""
from android_tablet import adb, shell, tree
from mac_windows import ask, read, spawn, wait
import os, re, socket, sys, time


def key(code):
    shell('input keyevent '+str(code))
    time.sleep(.32)


def setup():
    if not __debug__ or shell('getprop ro.kernel.qemu')!='1':
        raise RuntimeError('Use a dedicated local emulator')
    assert 'local.screenweave/.Television' in shell('dumpsys package local.screenweave')
    assert 'local.screenweave/' in shell('dumpsys activity activities | grep ResumedActivity | head -1')
    assert 'local.screenweave/.InputService' in shell('settings get secure enabled_accessibility_services')
    assert any(n.get('text')=='用电脑添加这台电视' for n in tree())
    for _ in range(3):
        key(20)
    key(23)
    assert any(n.get('text')=='国内加速' for n in tree()),'Update settings not reachable by D-pad'
    key(4)
    for _ in range(6):
        key(19)
    key(23)
    nodes=tree()
    pin=next(n.get('text') for n in nodes if re.fullmatch(r'[0-9]{4}',n.get('text','')))
    addr=next(n.get('text') for n in nodes if '按地址连接' in n.get('text',''))
    return pin,int(addr.rsplit(':',1)[1])


def run():
    pin,port=setup()
    with socket.socket(socket.AF_INET,socket.SOCK_DGRAM) as udp:
        udp.bind(('127.0.0.1',0))
        local=udp.getsockname()[1]
    os.environ.update(SW_BIND='127.0.0.1:0',SW_PEER_NAME='QA Desktop',SW_PEER_OS='Windows')
    assert 'OK' in adb('emu','redir','add',f'udp:{local}:{port}').decode()
    peer=None
    try:
        peer=spawn([sys.executable,'tests/peer.py',os.environ['SW_TEST_LIB']])
        me=read(peer)['id']
        ask(peer,'connect',addr=f'127.0.0.1:{local}')
        pending=wait(peer,lambda v:len(v['pending'])==1,'TV pairing')['pending'][0]
        assert pending['os']=='Android' and pending['quick']
        ask(peer,'verify_pin',id=pending['id'],pin=pin)
        v=wait(peer,lambda v:v['is_leader'] and len(v['layout']['screens'])==2 and v['devices'][0]['ready'] and (v['devices'][0]['info'] or {}).get('control'),'TV permission')
        assert v['active'] and v['layout']['keys'] and v['layout']['mouse']
        screens=v['layout']['screens']
        for s in screens:
            s.update(x=0 if s['node']==me else 640,y=0)
        ask(peer,'layout',screens=screens,source=me,mouse=True,keys=True)
        time.sleep(.8)
        # UIAutomator temporarily disconnects other accessibility services.
        # Wait for the TV to advertise control again before crossing.
        labels=[n.get('text','') for n in tree()]
        assert any(t.startswith('已连接') for t in labels),[t for t in labels if t in ('共享已暂停','等待电脑连接','用电脑添加这台电视','QA Desktop')]
        wait(peer,lambda v:v['active'] and v['devices'][0]['ready'] and (v['devices'][0]['info'] or {}).get('control'),'TV after UI inspection')
        time.sleep(.85)
        assert ask(peer,'test_input',args=[0,639,440,724,0,0,0])
        wait(peer,lambda v:v['remote'],'TV native handoff')
        print('PASS D-pad update dialog, one-time PIN, PC-led pairing and pointer entry')
        ask(peer,'release')
        time.sleep(.6)
        assert not ask(peer,'state')['remote']
        key(20)
        assert any(n.get('focused')=='true' for n in tree()),'TV remote lost focus after sharing'
        print('PASS control returned, local D-pad remains usable')
    finally:
        adb('emu','redir','del',f'udp:{local}')
        if peer:
            peer.stdin.close()
            peer.wait(timeout=8)


if __name__=='__main__':
    run()
