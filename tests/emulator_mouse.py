"""Synthetic relative mouse for the private Android emulator. No host input APIs."""
import json, sys, subprocess, os, time
from android_tablet import ADB, SERIAL, shell
assert shell('getprop ro.kernel.qemu')=='1'
cmd=[ADB,'-P',os.getenv('SW_ADB_PORT','5037'),'-s',SERIAL,'shell','-T','uinput','-']
p=subprocess.Popen(cmd,stdin=subprocess.PIPE,text=True)
def send(v):
    p.stdin.write(json.dumps(v)+'\n')
    p.stdin.flush()
def inject(ev):
    send(dict(id=1,command='inject',events=ev+[0,0,0]))
try:
    send(dict(id=1,command='register',name='ScreenWeave emulator test mouse',vid=18,pid=167,bus='usb',
        configuration=[dict(type=100,data=[1,2]),dict(type=101,data=[272,273,274,275,276]),dict(type=102,data=[0,1,6,8])]))
    time.sleep(1)
    assert 'ScreenWeave emulator test mouse' in shell("dumpsys input")
    print("registered simulated USB mouse on dedicated emulator",flush=True)
    for item in sys.stdin:
        if item.strip()=='stop':break
        delta=json.loads(item)
        for n in range(delta.get('n',1)):
            if 'btn' in delta:
                inject([1,delta['btn'],int(delta['down'])])
            elif 'scroll' in delta:
                inject([2,8,delta['scroll']])
            else:inject([2,0,delta.get('x',0),2,1,delta.get('y',0)])
            time.sleep(delta.get('ms',15)*.001)
        time.sleep(.12)
        print(shell('dumpsys input |grep -E "^  Pointer Capture:|Current Window with Pointer Capture"'),flush=True)
finally:
    p.stdin.close();p.wait(timeout=5)
