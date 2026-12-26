"""Sandboxed interoperability fixture. No capture, injection or OS clipboard APIs."""
import sys, os, json, ctypes, tempfile, time, pathlib, hashlib, shutil, statistics, math
P=pathlib.Path
lib=ctypes.CDLL(str(P(sys.argv[1]).resolve()))
lib.sw_call.argtypes=[ctypes.c_uint64,ctypes.c_char_p];lib.sw_call.restype=ctypes.c_void_p
lib.sw_wait.argtypes=[ctypes.c_uint64,ctypes.c_uint32];lib.sw_wait.restype=ctypes.c_void_p
lib.sw_free.argtypes=[ctypes.c_void_p];lib.sw_free.restype=None
lib.sw_input.argtypes=[ctypes.c_uint64,ctypes.c_int32]+[ctypes.c_double]*4+[ctypes.c_int32]*2
lib.sw_input.restype=ctypes.c_int32
def decode(p):
    if not p:return None
    try:return json.loads(ctypes.string_at(p))
    finally:lib.sw_free(p)
handle=0
def call(**kwargs):
    v=decode(lib.sw_call(handle,json.dumps(kwargs).encode()))
    if v and 'error'in v:raise RuntimeError(v['error'])
    return v
def answer(v):print(json.dumps(v,ensure_ascii=True),flush=True)
def state():return call(op='state')
def sha(path):
    h=hashlib.sha256()
    with path.open('rb') as f:
        for chunk in iter(lambda:f.read(1024*1024),b''):h.update(chunk)
    return h.hexdigest()
def drain():
    while decode(lib.sw_wait(handle,0)):pass
def cross_series(req):
    n=req.get('repeat',100)
    side=req['side']
    x=639 if side==1 else 0
    drain()
    values=[]
    guarded=0
    for _ in range(n):
        before=len(call(op='metrics')['ack_us'])
        # Each lap returns shallowly and immediately reverses. One 7px
        # report can now be correctly filtered as a bounce. Keep measuring
        # the same physical pressure, including that first report. A second
        # report in the same direction must cross with no timer or retry.
        if not lib.sw_input(handle,0,x,220,side*7,0,0,0):
            assert not state()['remote'], 'filtered reversal changed ownership'
            guarded+=1
            assert lib.sw_input(handle,0,x,220,side*7,0,0,0)==1, 'sustained push blocked'
        until=time.monotonic()+2
        while time.monotonic()<until:
            measured=call(op='metrics')['ack_us']
            if len(measured)>before:break
            time.sleep(.001)
        else:raise TimeoutError('focus was not acknowledged')
        values.append(measured[-1])
        assert lib.sw_input(handle,0,x,220,-side*18,0,0,0)==1
        assert not state()['remote'], 'real reversal did not return the pointer'
        drain()
        time.sleep(.009)
    assert not state()['remote']
    return dict(n=n,guarded=guarded,median_ms=round(statistics.median(values)/1000,3),
                p95_ms=round(sorted(values)[math.ceil(n*.95)-1]/1000,3),max_ms=round(max(values)/1000,3))
def dispatch(req):
    op=req.get('op')
    if op=='cost_sample':
        import resource
        usage=resource.getrusage(resource.RUSAGE_SELF)
        return (usage.ru_utime+usage.ru_stime,usage.ru_maxrss/1048576)
    if op=='cost_create':
        batch=root/'selection'/'set'
        batch.mkdir(parents=True)
        if req['case']=='bulk':
            with (batch/'paper.pdf').open('wb') as f:
                block=bytes(range(256))*4096
                for _ in range(192):f.write(block)
        elif req['case']=='small':
            for i in range(640):(batch/str(i)).write_bytes(b'x'*2048)
        else:raise ValueError('unknown benchmark')
        return True
    if op=='cost_offer':
        target,=state()['file_targets']
        return call(op='send_to',ticket=target['ticket'],paths=[str(root/'selection'/'set')])
    if op=='cost_receive':
        deadline=time.monotonic()+90
        refreshed=0
        while time.monotonic()<deadline:
            e=decode(lib.sw_wait(handle,250))
            if e and e['kind']=='received':return refreshed,e['id']
            if e and e['kind']=='changed':
                state()
                refreshed+=1
        raise TimeoutError('transfer benchmark')
    if op=='drain':drain();return True
    if op=='bench':return cross_series(req)
    if op=='prepare':
        n=req['mib'];assert 0<n<=4352 and shutil.disk_usage(root).free>(n+1024)*1024*1024
        sample=root/'large-文件.bin'
        block=bytes(range(256))*4096
        with sample.open('wb') as f:
            for _ in range(n):f.write(block)
        sig=sha(sample)
        call(op='share',type=req.get('type','files'),manual=True,paths=[str(sample)],to=req['to'],
             epoch=state()['layout']['epoch'])
        return sig
    if op=='sample':
        filename='sample-桌面.bin'
        (root/filename).write_bytes(bytes(range(256))*int(req.get('blocks',8192)))
        return call(op='share',type=req['type'],manual=True,paths=[str(root/filename)],to=req['to'],
                    epoch=req.get('epoch',state()['layout']['epoch']))
    if op=='folder_sample':
        selection=root/'selection'
        course=selection/'课件.2026'
        empty=selection/'空文件夹'
        note=selection/'清单.md'
        if not selection.exists():
            (course/'A'/'空目录').mkdir(parents=True)
            (course/'B').mkdir()
            empty.mkdir()
            note.write_text('test',encoding='utf-8')
            for leaf in ('A','B'):(course/leaf/'同名.txt').write_text(leaf,encoding='utf-8')
            (course/'0.bin').touch()
            (course/'.hidden').write_bytes(b'hidden')
            for file in (note,course/'A'/'同名.txt',course/'0.bin'):
                os.utime(file,(1609459200,1609459200))
            for i in range(135):(course/'B'/f'{i}.txt').write_bytes(bytes([i]))
            block=bytes(range(256))*4096
            with (course/'A'/'large data.bin').open('wb') as f:
                for _ in range(64):f.write(block)
        paths=[str(course/'A'/'同名.txt'),str(course),str(empty),str(note),str(course),str(note)]
        if 'ticket' in req:
            return call(op='send_to', ticket=req['ticket'], paths=paths)
        return call(op='share',type='inbox',manual=True,to=req['to'],epoch=state()['layout']['epoch'],paths=paths)
    if op=='mtimes':
        base=root/('selection' if req.get('source') else 'inbox')
        return [int((base/p).stat().st_mtime) for p in ('清单.md','课件.2026/A/同名.txt','课件.2026/0.bin')]
    if op=='inbox_has_folder_items':
        # Cancellation can unlink a part file between directory enumeration and hashing.
        # Check names (including hidden parts) until cleanup, then verify the entire tree.
        return any(not p.name.startswith(('sample-','large-文件')) for p in (root/'inbox').iterdir())
    if op=='tree':
        base=root/('selection' if req.get('source') else 'inbox')
        return {p.relative_to(base).as_posix():None if p.is_dir() else sha(p)
                for p in base.rglob('*') if not p.name.startswith(('sample-','large-文件'))}
    if op=='verify':
        files=[f for f in (root/'inbox').glob('*') if not f.name.startswith('.')]
        return [sha(f) for f in files]
    if op=='event':
        until=time.monotonic()+req.get('timeout',3)
        while time.monotonic()<until:
            e=decode(lib.sw_wait(handle,100))
            if e and e['kind']==req['kind']:return e
        return None
    if op=='test_input':
        return lib.sw_input(handle,*req['args'])
    return call(**req)
with tempfile.TemporaryDirectory(prefix='sw-test-') as tmp:
    root=P(tmp).resolve()
    platform=os.environ.get("SW_PEER_OS",'Windows' if os.name=='nt' else 'macOS')
    t=call(op='identity')
    panels=[dict(id='A',name='Test Panel',x=0,y=0,w=640,h=480,primary=True)]
    if os.environ.get('SW_TWO_DISPLAYS'):
        panels=[dict(id='A',name='主显示器',x=0,y=0,w=1440,h=900,pixels_w=2880,pixels_h=1800,scale=2,primary=True),
                dict(id='B',name='纵向显示器',x=1440,y=-130,w=720,h=1160,pixels_w=1440,pixels_h=2320,rotation=90,scale=2)]
    h=call(op='open',name=os.environ.get('SW_PEER_NAME','Test '+platform),os=platform,dir=str(root/'profile'),inbox=str(root/'inbox'),addr=os.environ.get('SW_BIND','0.0.0.0:0'),
           discover='--test-discovery' in sys.argv[2:],file_inbox='--legacy-files' not in sys.argv[2:],identity=t['identity'],displays=panels)
    handle=h['handle']
    try:
        call(op='pairing',enabled=True)
        call(op='prefs',values={'control':True,'clipboard':True,'drop':True})
        answer(state())
        for line in sys.stdin:
            try:
                req=json.loads(line)
                if req['op']=='exit':break
                answer(dispatch(req))
            except Exception as e:answer({'error':str(e)})
    finally:call(op='close')
