"""Repeat edge crossings with the virtual USB mouse of a dedicated Android emulator.

Use after pairing a trusted test desktop with control permission. The Android
screen must have an attached neighbor on the chosen edge. For the result, tap
设备权限 > 穿屏响应 > 查看 in the application. No host devices are accessed.
"""
from android_tablet import ADB, SERIAL, shell
import json, os, subprocess, time

def capture():
    line=shell('dumpsys input | grep "^  Pointer Capture:"')
    if not line:raise RuntimeError('Cannot inspect emulator capture state')
    return any(word in line for word in ('Enabled','RELATIVE'))

def run():
    assert shell('getprop ro.kernel.qemu')=='1'
    assert shell('wm size').splitlines()[0].endswith('1440x900')
    assert 'local.screenweave' in shell('dumpsys activity activities |grep ResumedActivity |head -1')
    assert '屏间' in shell('dumpsys accessibility | grep "Bound services"'), 'Enable the test accessibility service first'
    count=int(os.getenv('SW_CROSSINGS',100))
    direction=int(os.getenv('SW_EDGE',-1))
    assert direction in (1,-1) and 1<=count<=250
    cmd=[ADB,'-P',os.getenv('SW_ADB_PORT','5037'),'-s',SERIAL,'shell','-T','uinput','-']
    p=subprocess.Popen(cmd,stdin=subprocess.PIPE,text=True)
    def send(v):
        p.stdin.write(json.dumps(v)+'\n')
        p.stdin.flush()
    def motion(delta,n):
        for _ in range(n):
            send(dict(id=6,command='inject',events=[2,0,delta,0,0,0]))
            time.sleep(.009)
    def want(enabled):
        for _ in range(7):
            if capture()==enabled:return True
            time.sleep(.065)
        return False
    try:
        send(dict(id=6,command='register',name='ScreenWeave edge fixture',vid=18,pid=167,bus='usb',
            configuration=[dict(type=100,data=[1,2]),dict(type=101,data=[272,273,274]),dict(type=102,data=[0,1,6,8])]))
        time.sleep(.95)
        assert 'ScreenWeave edge fixture' in shell('dumpsys input')
        assert not capture()
        for i in range(count):
            # Stop the movement soon after entering or exiting each screen.
            # An unbounded continued swipe would reach the far opposite edge.
            for _ in range(10):
                motion(23*direction,7)
                if capture():break
            assert want(True),f'entry {i+1} failed'
            for _ in range(12):
                motion(-32*direction,6)
                if not capture():break
            assert want(False),f'return {i+1} failed'
            if (i+1)%10==0 or i+1==count:print(f'PASS {i+1} crossings and returns',flush=True)
            time.sleep(.61)
    finally:
        p.stdin.close()
        p.wait(timeout=8)
if __name__=='__main__':run()
