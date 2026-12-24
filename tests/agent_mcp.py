"""End-to-end stdio + two isolated loopback peers. No desktop input, pairing, or model."""
from pathlib import Path
from unittest.mock import MagicMock, patch
import json
import runpy
import os
import shutil
import subprocess
import sys
import tempfile

from mac_windows import ask, read, spawn, wait


def exported_command(caller, root):
    def refuse(fmt):
        try:
            ask(caller, 'mcp_config', format=fmt)
        except RuntimeError:
            return
        raise AssertionError('unexpected MCP export')

    refuse('http')
    ask(caller, 'agent_local', enabled=False)
    refuse('json')
    assert not (root/'Agent').exists()
    ask(caller, 'agent_local', enabled=True)
    before = ask(caller, 'state')['codex']
    generic = json.loads(ask(caller, 'mcp_config')['text'])
    code = json.loads(ask(caller, 'mcp_config', format='vscode')['text'])
    entry = json.loads(ask(caller, 'mcp_config', format='entry')['text'])
    assert generic == {'mcpServers': {'screenweave': entry}}
    assert code == {'servers': {'screenweave': {'type': 'stdio', **entry}}}
    assert set(entry) == {'command', 'args'} and Path(entry['command']).is_absolute()
    assert Path(entry['command']).samefile(shutil.which('uv'))
    script = root/'Agent'/'screenweave_mcp.py'
    assert entry['args'] == ['run', '--locked', '--script', str(script)]
    for path in (script, script.with_suffix('.py.lock')):
        assert path.read_bytes() == (Path('agent')/path.name).read_bytes()
    assert ask(caller, 'state')['codex'] == before
    assert (root/'agent-session.json').stat().st_mode & 0o077 == 0
    print('PASS MCP export, VS Code and entry, no session data in client settings')
    return entry


def test_stdio(caller, target, source, dest, home):
    ask(caller, 'connect', addr=dest['addr'], id=dest['id'])
    pending = lambda v: len(v['pending']) == 1
    left = wait(caller, pending, 'outgoing approval')['pending'][0]
    right = wait(target, pending, 'incoming approval')['pending'][0]
    assert left['code'] == right['code']
    for peer, other in [(caller, left), (target, right)]:
        ask(peer, 'approve', id=other['id'], code=other['code'])
    wait(caller, lambda v: v['devices'] and v['devices'][0]['info'], 'authentication')
    ask(caller, 'pause', paused=False)
    for peer in (caller, target):
        wait(peer, lambda v: v['active'] and v['devices'][0]['ready'], 'layout')
    root = Path(source['prefs']['inbox']).parent / 'profile'
    private = Path(home) / 'Library/Application Support/ScreenWeave'
    private.parent.mkdir(parents=True)
    private.symlink_to(root, target_is_directory=True)
    # Nicknames are scoped to a previously paired ID. They are local to the
    # caller and must never appear as credentials or stable IDs in model output.
    entry = exported_command(caller, root)
    (private / 'Agent/nicknames.json').write_text(json.dumps({'P1': dest['id'], 'offline': 'gone'}))
    assert source['agent_local'] and dest['agent_local']
    assert ask(target, 'state')['devices'][0]['agent_allowed']
    assert (private / 'agent-session.json').stat().st_mode & 0o077 == 0
    # Run the command returned to an independent MCP client. Only the test
    # profile uses a temporary home, so uv can reuse its SDK and interpreter.
    uv = shutil.which('uv')
    if not uv:
        raise SystemExit('Install uv to test the locked MCP adapter')
    env = {**os.environ, 'HOME': home}
    for key, command in [('UV_CACHE_DIR', 'cache'), ('UV_PYTHON_INSTALL_DIR', 'python')]:
        env[key] = subprocess.check_output([uv, command, 'dir'], text=True).strip()
    def launch():
        return subprocess.Popen([entry['command'], *entry['args']], cwd=home,
                                env=env, stdin=subprocess.PIPE,
                                stdout=subprocess.PIPE, text=True, encoding='utf-8')

    adapter = launch()
    serial = 0

    def send(method, **params):
        nonlocal serial
        serial += 1
        adapter.stdin.write(json.dumps(dict(jsonrpc='2.0', id=serial, method=method, params=params))+'\n')
        adapter.stdin.flush()

    def tool(name, **args):
        send('tools/call', name=name, arguments=args)

    def response(client=None, request_id=None):
        data = read(client or adapter)
        assert data['id'] == (request_id or serial)
        return data['result']

    def payload():
        text = response()['content'][0]['text']
        assert source['id'] not in text and dest['id'] not in text and 'ticket' not in text
        return json.loads(text), len(text.encode())

    def resolve(items, index=-1):
        req = ask(target, 'event', kind='agent_scan')
        assert req and req['panel'] == 'A'
        result = ask(target, 'agent_resolve', request=req['request'], items=items, context='Reader')
        assert result['index'] == index
        if index >= 0:
            ask(target, 'agent_done', request=req['request'], success=True)

    def initialize():
        send('initialize', protocolVersion='2025-11-25', capabilities={}, clientInfo=dict(name='screenweave-qa', version='1'))
        assert response()['protocolVersion'] == '2025-11-25'
        adapter.stdin.write(json.dumps(dict(jsonrpc='2.0', method='notifications/initialized'))+'\n')
        adapter.stdin.flush()
        send('tools/list')
        assert [t['name'] for t in response()['tools']] == ['screens', 'find', 'click']

    try:
        initialize()
        # One model call. No prior screens/find action, and no guessed
        # coordinate. All three selectors below must reach the intended panel.
        tool('click', device='P1', target='下一页')
        resolve([dict(key='next',label='下一页')],0)
        assert payload()[0] == {'ok': True}
        tool('screens')
        panels, _ = payload()
        ref = panels['screens'][0][0]
        assert ref == 's1'
        for args in ({}, {'device':'offline'}, {'device':'unpaired'}, {'device':'P1','screen':ref}, {'screen':'P1'}, {'screen':'s42'}):
            tool('click', target='下一页', **args)
            blocked, _ = payload()
            assert blocked['ok'] is False and 'screens' not in blocked
            if args.get('device') == 'offline':
                assert '解锁' in blocked['note'] and '重名' not in blocked['note']
        tool('find', device='MAC', query='下一页')
        resolve([dict(key='next',label='下一页')])
        by_name, _ = payload()
        tool('click', device=' p１ ', target=next(iter(by_name['items'])))
        resolve([dict(key='next',label='下一页')],0)
        assert payload()[0]['ok']
        print('PASS first-call device action, nickname, OS name, panel and unknown-target refusal')
        ask(target, 'agent_grant', id=source['id'], enabled=False)
        wait(caller, lambda v: v['devices'][0]['info']['agent_granted'] is False, 'revoke reached caller')
        tool('click', device='P1', target='下一页')
        blocked, _ = payload()
        assert blocked['ok'] is False and '授权' in blocked['note'] and 'screens' not in blocked
        tool('find', screen=ref)
        assert payload()[0]['ok'] is False
        ask(target, 'agent_grant', id=source['id'], enabled=True)
        wait(caller, lambda v: v['devices'][0]['info']['agent_granted'] is True, 'regrant reached caller')
        tool('screens')
        restored = payload()[0]['screens'][0][0]
        assert restored != ref
        ref = restored
        rows = [dict(key='local-'+str(i), label='阅读工具 '+str(i)) for i in range(28)]
        rows += [dict(key='sensitive', label='付款'), dict(key='hidden', label='验证码 123456')]
        tool('find', screen=ref)
        resolve(rows)
        original, full = payload()
        assert len(original['items']) == 28 and 'local-' not in str(original)
        assert all(k.startswith('@') and len(k) <= 3 for k in original['items'])
        assert '付款' not in str(original) and '验证码' not in str(original)
        tool('find', screen=ref)
        resolve(rows)
        automatic, repeated_size = payload()
        assert automatic == dict(rev=original['rev'], unchanged=True)
        assert full <= 750 and repeated_size <= 40
        tool('find', screen=ref, since=original['rev'])
        resolve(rows)
        same, minimal = payload()
        assert same == dict(rev=original['rev'], unchanged=True) and minimal < full // 4
        rows[3]['label'] = '下一页'
        tool('find', screen=ref)
        resolve(rows)
        changes, delta = payload()
        assert list(changes['add'].values()) == ['下一页'] and len(changes['drop']) == 1 and delta <= 80
        ref3 = next(iter(changes['add']))
        tool('find', screen=ref, since='')
        resolve(rows)
        fresh, _ = payload()
        assert len(fresh['items']) == 28 and fresh['items'][ref3] == '下一页'
        tool('click', screen=ref, target=changes['drop'][0])
        assert payload()[0]['ok'] is False
        tool('click', screen=ref, target=ref3)
        resolve(rows, 3)
        assert payload()[0]['ok']
        tool('click', screen=ref, target=ref3)
        assert payload()[0]['ok'] is False
        # Duplicate labels must return compact, distinct choices. Stale local
        # aliases must never be forwarded or remapped by the next scan.
        rows[4]['label'] = '下一页'
        tool('click', screen=ref, target='下一页')
        resolve(rows)
        choices, _ = payload()
        assert not choices['ok'] and list(choices['items'].values()) == ['下一页']*2
        assert ref3 not in choices['items']
        tool('click', screen=ref, target=list(choices['items'])[1])
        resolve(rows, 4)
        assert payload()[0]['ok']
        # Two independent assistants share one foreground slot on an older
        # desktop. Hold the first query open while the second client starts.
        first = adapter
        # Start outside the target's 12 requests/second burst window.
        assert not ask(target, 'event', kind='agent_scan', timeout=1.02)
        other = adapter = launch()
        try:
            initialize()
            adapter = first
            tool('find', device='P1', query='第一项')
            first_id = serial
            scan = ask(target, 'event', kind='agent_scan')
            assert scan, payload()[0]
            adapter = other
            tool('click', device='P1', target='下一页')
            blocked, _ = payload()
            assert not blocked['ok'] and '未发送' in blocked['note']
            tool('find', device='P1', query='第二项')
            assert not ask(target, 'event', kind='agent_scan', timeout=0.16)
            pair = [dict(key='a', label='第一项'), dict(key='b', label='第二项')]
            ask(target, 'agent_resolve', request=scan['request'], items=pair, context='Reader')
            one = json.loads(response(first, first_id)['content'][0]['text'])
            assert list(one['items'].values()) == ['第一项']
            resolve(pair)
            assert list(payload()[0]['items'].values()) == ['第二项']
            assert not ask(target, 'event', kind='agent_scan', timeout=0.12)
            print('PASS two MCP clients receive their own lookup, competing click never sent')
        finally:
            adapter = first
            other.stdin.close()
            other.wait(timeout=10)
        tool('find', screen=ref, query='阅读工具 7')
        resolve(rows)
        single, _ = payload()
        assert list(single['items'].values()) == ['阅读工具 7']
        # A desktop restart rotates the session ticket. Never reuse a target
        # selected in the previous session, even if its screen is still online.
        ask(caller, 'agent_local', enabled=False)
        ask(caller, 'agent_local', enabled=True)
        tool('click', screen=ref, target=next(iter(single['items'])))
        assert payload()[0]['ok'] is False
        tool('screens')
        next_ref = payload()[0]['screens'][0][0]
        assert next_ref != ref
        ref = next_ref
        tool('click', screen=ref, target='立即支付')
        assert payload()[0]['ok'] is False
        tool('click', screen=ref, target='下一页', x='2')
        assert payload()[0]['ok'] is False
        ask(caller, 'agent_local', enabled=False)
        assert not (private / 'agent-session.json').exists()
        tool('screens')
        assert payload()[0]['ok'] is False
        print(f'PASS MCP loopback, grant, scan, click, stale/unsafe denial, revoke. UTF-8 bytes: full={full}, same={minimal}, changed={delta}')
    finally:
        adapter.stdin.close()
        adapter.wait(timeout=10)


def test_device_names():
    adapter = runpy.run_path('agent/screenweave_mcp.py')
    # Tool definitions travel in the model context. Keep the named shortcut
    # and the old screen selector in the same three small tools.
    tools = adapter['TOOLS']
    assert [tool['name'] for tool in tools] == ['screens', 'find', 'click']
    for tool in tools[1:]:
        schema = tool['inputSchema']
        assert {'device', 'screen'} <= set(schema['properties'])
        assert not {'device', 'screen'}.intersection(schema['required'])
    assert len(adapter['compact'](tools).encode('utf-8')) <= 1500
    choose = adapter['by_name']
    main = dict(id='desktop',panel='main',name='Office',os='Windows')
    second = dict(main,panel='side')
    other = dict(main,id='other')
    assert choose([main,second],'Windows',{}) == ('desktop','')
    tablet = dict(id='tablet', panel='builtin', name='Tablet', os='Android')
    assert '重名' in choose([main,other],'Office',{})['note']
    panels = [['s1','Office','A'],['s2','Office','B'],['s3','Tablet','C']]
    conflict = choose([main,other,tablet],'pc',{},panels)
    assert not conflict['ok'] and '重名' in conflict['note'] and conflict['screens'] == panels[:2]
    assert '变化' in choose([other],'Windows',{})['note']  # previous peer left
    assert '解锁' in choose([main],'Office',{'office':'other'})['note']
    assert '解锁' in choose([main],'P1',{'p1':'disconnected'})['note']
    assert '设备名' in choose([main],'',{})['note']
    assert '没找到' in choose([main],'Off',{})['note']
    assert choose([main,tablet],' 安卓 ',{}) == ('tablet','builtin')
    assert choose([tablet],' ｐ１ ',{'p1':'tablet'}) == ('tablet','builtin')
    assert '变化' in choose([main],'P1',{'p1':'desktop'})['note']
    assert '变化' in choose([main,tablet],'Windows',{'windows':'tablet'})['note']
    execute = adapter['execute']
    with patch.dict(execute.__globals__, aliases=lambda:{'p1':'tablet'},
                    call=MagicMock(return_value=dict(ok=True,screens=[dict(main,display='A')]))):
        for op, args in [('find',{}),('click',dict(target='下一页'))]:
            call = execute.__globals__['call']
            call.reset_mock()
            unavailable = execute(op, dict(device='P1',**args))
            assert not unavailable['ok'] and '解锁' in unavailable['note'] and 'screens' not in unavailable
            call.assert_called_once_with('screens')
    print('PASS offline and changed targets blocked, only matching screens on ambiguity')

    # A peer may close its IPC connection while locking. An unanswered
    # click is indeterminate and must not be retried or retain old targets.
    call = adapter['call']
    sock = MagicMock()
    sock.makefile.return_value.__enter__.return_value.read.return_value = b''
    with patch.dict(call.__globals__, SESSION='fixture'), \
         patch.object(Path,'read_text',return_value='{"ticket":"fixture","port":1}'), \
         patch.object(adapter['socket'],'create_connection') as connect:
        connect.return_value.__enter__.return_value = sock
        for op, hint in [('click','勿重复点击'),('find','解锁'),('screens','解锁')]:
            adapter['SCREENS']['s1'] = ('desktop','main')
            adapter['VIEWS'][('desktop','main')] = {}
            sock.sendall.reset_mock()
            failure = call(op)
            sock.sendall.assert_called_once()
            assert not failure['ok'] and hint in failure['note']
            assert not adapter['SCREENS'] and not adapter['VIEWS']
    print('PASS lost responses invalidate aliases and never replay a click')


def test_claude(lib):
    """Exercise an independent client's loader without a model call or user profile."""
    uv, claude = shutil.which('uv'), shutil.which('claude')
    if not (uv and claude and __debug__):
        raise SystemExit('Requires uv, Claude Code and Python assertions')
    with tempfile.TemporaryDirectory(prefix='sw-mcp-client-') as tmp:
        home = Path(tmp).resolve()
        # No Codex PATH, client login variables, real HOME or project settings.
        env = dict(HOME=str(home), PATH='/usr/bin:/bin:/usr/sbin:/sbin',
                   SW_BIND='127.0.0.1:0', UV_OFFLINE='1', LANG='en_US.UTF-8',
                   CLAUDE_CONFIG_DIR=str(home/'.claude'), DISABLE_AUTOUPDATER='1',
                   CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC='1', NO_COLOR='1')
        (home/'.local/bin').mkdir(parents=True)
        (home/'.local/bin/uv').symlink_to(uv)
        for key, name in [('UV_CACHE_DIR', 'cache'), ('UV_PYTHON_INSTALL_DIR', 'python')]:
            env[key] = subprocess.check_output([uv, name, 'dir'], text=True).strip()
        peer = subprocess.Popen([sys.executable, 'tests/peer.py', str(lib)], env=env,
                                stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True)
        try:
            profile = Path(read(peer)['prefs']['inbox']).parent/'profile'
            public = home/'Library/Application Support/ScreenWeave'
            public.parent.mkdir(parents=True)
            public.symlink_to(profile, target_is_directory=True)
            config = json.loads(ask(peer, 'mcp_config')['text'])
            entry = config['mcpServers']['screenweave']
            assert entry['command'] == str(home/'.local/bin/uv')
            assert not (home/'.claude').exists() and not (home/'.codex').exists()

            def run(*args):
                return subprocess.run([claude, 'mcp', *args], cwd=home, env=env, check=True,
                                      capture_output=True, text=True, timeout=35).stdout

            run('add-json', '--scope', 'local', 'screenweave', json.dumps(entry))
            info = run('get', 'screenweave')
            assert 'Connected' in info and 'stdio' in info and not (home/'.codex').exists()
            print('PASS Claude Code loaded the standard MCP entry in an isolated profile')
        finally:
            peer.stdin.close()
            peer.wait(timeout=6)


def main():
    if sys.platform != 'darwin':
        raise SystemExit('Run on macOS with the release dylib')
    test_device_names()
    os.environ['SW_BIND'] = '127.0.0.1:0'
    os.environ.pop('SW_TWO_DISPLAYS', None)
    lib = Path(os.environ.get('CARGO_TARGET_DIR', 'target'))/'aarch64-apple-darwin/release/libscreenweave.dylib'
    if sys.argv[1:] == ['--claude']:
        test_claude(lib)
        return
    args = [sys.executable, 'tests/peer.py', str(lib)]
    peers = [spawn(args), spawn(args)]
    try:
        with tempfile.TemporaryDirectory(prefix='sw-mcp-') as home:
            test_stdio(*peers, *[read(peer) for peer in peers], home)
    finally:
        for peer in peers:
            peer.stdin.close()
            peer.wait(timeout=4)


if __name__ == '__main__':
    if sys.argv[1:] == ['--selectors']:
        test_device_names()
    elif sys.argv[1:] in ([], ['--claude']):
        main()
    else:
        raise SystemExit('usage: python3 tests/agent_mcp.py [--selectors | --claude]')
