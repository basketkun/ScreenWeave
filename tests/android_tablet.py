"""Tablet UI and JNI smoke test for a dedicated, fresh Android emulator only.

The emulator must be running ScreenWeave, on the add-device dialog, with a
1440 x 900 display at 200 dpi. The peer exposes simulated screens and no OS hooks.
"""
import os, pathlib, re, time, sys, subprocess, xml.etree.ElementTree as ET
from mac_windows import ROOT, spawn, ask, wait, read
ADB=os.getenv('SW_ADB','adb')
SERIAL=os.environ['SW_AVD']
if not re.fullmatch(r'(emulator-55\d\d|127\.0\.0\.1:55\d\d)',SERIAL):
    raise RuntimeError('Use a dedicated local emulator')
def adb(*args):
    return subprocess.check_output([ADB,'-P',os.getenv('SW_ADB_PORT','5037'),'-s',SERIAL,*args],timeout=24)
def shell(cmd):
    return adb('shell',cmd).decode().strip()
def verify_emulator():
    if not __debug__ or shell("getprop ro.kernel.qemu") != "1":
        raise RuntimeError("Run only on a dedicated emulator with assertions enabled")
    assert '1440x900' in shell("wm size")
    assert 'local.screenweave' in shell("dumpsys activity activities |grep ResumedActivity |head -1")
def tree():
    for _ in range(4):
        xml=shell('f=$(mktemp /data/local/tmp/sw-ui.XXXXXX) || exit 1; uiautomator dump "$f" >/dev/null 2>&1; if test -s "$f"; then cat "$f"; fi; rm -f "$f"')
        try:
            nodes=list(ET.fromstring(xml).iter('node'))
            if nodes:return nodes
        except ET.ParseError:pass
        time.sleep(.4)
    raise RuntimeError('Emulator UI did not settle')
def xy(el):
    x,y,r,b=map(int,re.findall(r'\d+',el.get('bounds')))
    return (x+r)//2,(y+b)//2
def tap(x,y):
    shell(f'input tap {x} {y}')
    time.sleep(.34)
def label(text,nodes=None):
    nodes=nodes or tree()
    n=next((n for n in nodes if n.get('text')==text),None)
    if n is None: raise RuntimeError('missing UI control '+text)
    return n
def click(text,nodes=None):
    tap(*xy(label(text,nodes)))
def screenshot(tag):
    folder=ROOT/'.build/preview';folder.mkdir(exist_ok=True,parents=True)
    (folder/('avd-'+tag+'.png')).write_bytes(adb('exec-out','screencap','-p'))
def submit_field(text,items):
    # On Android 9 the blinking cursor can prevent uiautomator from going idle.
    # The software keyboard is closed and the form is back at its original size.
    if shell('getprop ro.build.version.sdk')=='28':
        shell('input keyevent KEYCODE_TAB')
        time.sleep(.2)
        click(text,items)
    else:
        click(text)
def complete_pair(p,pending,items):
    assert pending['os']=='Android'
    if pending.get('quick') and any(n.get('text')=='配对' for n in items):
        if os.getenv('SW_COMPARE_CODES')!='1':
            code=ask(p,'state').get('pair_pin')
            if not code:
                ask(p,'refresh_pin')
                code=ask(p,'state')['pair_pin']
            assert re.fullmatch(r'[0-9]{4}',code)
            field=next(n for n in items if n.get('class')=='android.widget.EditText')
            tap(*xy(field))
            shell('input text '+code)
            time.sleep(.35)
            if 'mInputShown=true' in shell('dumpsys input_method | grep mInputShown'):
                shell('input keyevent 4');time.sleep(.4)
            submit_field('配对',items)
            wait(p,lambda v: not v['pair_pin'] and any(d['id']==pending['id'] for d in v['devices']),'one-use PIN acceptance')
            print('PASS four-digit pairing and PIN invalidation',flush=True)
            return
        click('改用双端核对',items)
        items=tree()
    pin=next(n.get('text').replace(" ","") for n in items if re.fullmatch(r'\d{4} +\d{4}',n.get('text','')))
    assert pending['code']==pin
    click('数字一致，配对',items)
    ask(p,'approve',id=pending['id'],code=pin)
    print('PASS manual comparison on both devices',flush=True)
def pair(p,peer):
    items=tree()
    label('按地址连接',items)
    field=next(n for n in items if n.get('class')=='android.widget.EditText')
    tap(*xy(field))
    port=peer['addr'].split(':')[-1]
    shell(f'input text 10.0.2.2:{port}')
    time.sleep(.3)
    if 'mInputShown=true' in shell('dumpsys input_method | grep mInputShown'):
        shell('input keyevent 4')
    submit_field('按地址连接',items)
    pending=wait(p,lambda v:len(v['pending'])==1,'Android QUIC request')['pending'][0]
    assert pending['name']==shell('getprop ro.product.model')
    complete_pair(p,pending,tree())
    v=wait(p,lambda v:len(v['devices'])==1 and v['devices'][0]['info'] and len(v['layout']['screens'])==3,'tablet display layout')
    assert not v['is_leader'] and v['layout']['lead']==pending['id']
    print('PASS Android as controller, 2 Mac test screens and 1 Android screen',flush=True)
    click('完成')
    return pending['id']
def run():
    verify_emulator()
    os.environ.update(SW_TWO_DISPLAYS='1',SW_PEER_NAME='Mac · 测试桌面',SW_BIND='127.0.0.1:0')
    p=spawn([sys.executable,'tests/peer.py',os.getenv('SW_TEST_LIB','target/aarch64-apple-darwin/release/libscreenweave.dylib')])
    try:
        peer=read(p)
        phone=pair(p,peer)
        v=wait(p,lambda v:v['active'] and v['devices'][0]['ready'],'enable')
        assert v['devices'][0]['info']['clipboard'] and not v['devices'][0]['info']['drop']
        assert not v['devices'][0]['info']['manual_text']
        print('PASS first permanent pair starts sharing, automatic clipboard, no automatic file delivery',flush=True)
        time.sleep(.55);screenshot('paired')
        print('MAP',[(s['id'],s['x'],s['y'],s['w'],s['h']) for s in v['layout']['screens']],flush=True)
        if '--inspect' in sys.argv:
            import json
            while True:
                s=input('test peer> ')
                if s=='stop':break
                try:
                    cmd=json.loads(s);op=cmd.pop('op')
                    if cmd.get('to')=='tablet':cmd['to']=phone
                    res=ask(p,op,**cmd)
                    if op=='state':
                        res=dict(status=res['status'],source=res['source'],leader=res['is_leader'],screens=[(x['id'],x['x'],x['y'],x['w'],x['h'])for x in res['layout']['screens']],
                                 tablet=[(d['online'],d['ready'],d['info'])for d in res['devices']],transfers=res['transfers'])
                    print(res,flush=True)
                except Exception as e: print(e,flush=True)
        else:
            click('暂停共享')
            wait(p,lambda v:not v['active'],'pause')
            print('PASS tablet pause',flush=True)
    finally:
        if p.poll() is None:
            p.stdin.write('{"op":"exit"}\n');p.stdin.flush();p.wait(timeout=6)
if __name__=='__main__':run()
