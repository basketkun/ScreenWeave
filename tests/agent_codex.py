"""Check the product's setup and Codex's own MCP loader with disposable profiles.

No model turn, real desktop input or personal Codex settings are used. This
test requires the installed Codex CLI and the locked Python SDK in uv's cache.
"""
from contextlib import contextmanager
import json
import os
from pathlib import Path
import queue
import shutil
import subprocess
import sys
import tempfile
import threading

from mac_windows import ask, read, wait


def codex_call(home, env, tool, arguments):
    # Only the disposable, app-created configuration belongs in this fixture.
    assert env['HOME'] == str(home) and env['CODEX_HOME'] == str(home/'.codex')
    proc = subprocess.Popen(['codex','app-server'],cwd=home,env=env,
                            stdin=subprocess.PIPE,stdout=subprocess.PIPE,
                            stderr=subprocess.DEVNULL,text=True,bufsize=1)
    answers=queue.Queue()

    def consume():
        for line in proc.stdout:
            try:
                value=json.loads(line)
            except ValueError:
                continue
            if 'id' in value and 'method' not in value:
                answers.put(value)

    def send(n,method,params):
        msg=dict(method=method,params=params)
        if n:
            msg.update(id=n)
        proc.stdin.write(json.dumps(msg)+'\n')
        proc.stdin.flush()
        if not n:
            return
        reply=answers.get(timeout=27)
        assert reply.get('id')==n and 'result' in reply, (method,reply.get('error',{}).get('code'))
        return reply['result']

    threading.Thread(target=consume,daemon=True).start()
    try:
        send(1,'initialize',dict(clientInfo=dict(name='screenweave_test',title='ScreenWeave Test',version='1'),
                                 capabilities=dict(experimentalApi=True)))
        send(None,'initialized',{})
        info=send(2,'mcpServerStatus/list',dict(serverName='screenweave',limit=5))
        server=next(x for x in info['data'] if x['name']=='screenweave')
        assert sorted(server['tools']) == ['click','find','screens']
        assert 'device' in server['tools']['click']['inputSchema']['properties']
        print('PASS Codex app-server loaded three named-target tools')
        thread=send(3,'thread/start',dict(ephemeral=True,cwd=str(home)))
        result=send(4,'mcpServer/tool/call',dict(server='screenweave',threadId=thread['thread']['id'],
                                                tool=tool,arguments=arguments))
        assert not result.get('isError')
        return json.loads(result['content'][0]['text'])
    finally:
        proc.stdin.close()
        try:
            proc.wait(timeout=5)
        except subprocess.TimeoutExpired:
            proc.terminate()
            proc.wait(timeout=5)


@contextmanager
def codex_desktop():
    if sys.platform != 'darwin' or not __debug__:
        raise RuntimeError('Use macOS with assertions enabled')
    uv, codex=shutil.which('uv'),shutil.which('codex')
    assert uv and codex
    with tempfile.TemporaryDirectory(prefix='screenweave-codex-') as folder:
        home=Path(folder)
        config=home/'.codex/config.toml'
        config.parent.mkdir(mode=0o700)
        env=dict(os.environ)
        for name in list(env):
            if name.startswith(('CODEX_', 'OPENAI_')):
                del env[name]
        for key, name in [('UV_CACHE_DIR','cache'),('UV_PYTHON_INSTALL_DIR','python')]:
            env[key]=subprocess.check_output([uv,name,'dir'],text=True).strip()
            # Codex intentionally filters child process variables. Its MCP
            # child sees the temporary HOME, without the two UV_* overrides.
            # Resolve uv's defaults there so the offline test never needs
            # a second Python download for the same locked adapter.
            defaults = {'PATH':env['PATH'], 'HOME':str(home)}
            target = Path(subprocess.check_output([uv,name,'dir'],env=defaults,text=True).strip())
            target.relative_to(home)
            target.parent.mkdir(parents=True,exist_ok=True)
            if Path(env[key]).is_dir():
                target.symlink_to(env[key],target_is_directory=True)
        env.update(HOME=str(home),CODEX_HOME=str(config.parent),SW_BIND='127.0.0.1:0',
                   UV_OFFLINE='1',PATH=os.pathsep.join([str(Path(codex).parent),str(Path(uv).parent),env['PATH']]))
        lib=Path(os.environ.get('CARGO_TARGET_DIR','target'))/'aarch64-apple-darwin/release/libscreenweave.dylib'
        peer=subprocess.Popen([sys.executable,'tests/peer.py',str(lib)],env=env,text=True,
                              stdin=subprocess.PIPE,stdout=subprocess.PIPE)
        try:
            state=read(peer)
            profile=Path(state['prefs']['inbox']).parent/'profile'
            public=home/'Library/Application Support/ScreenWeave'
            public.parent.mkdir(parents=True)
            public.symlink_to(profile,target_is_directory=True)
            def setup(connect):
                ask(peer,'agent_setup',connect=connect)
                v=wait(peer,lambda v:v['codex'] not in ('','checking','connecting'),'local setup',35)
                return v['codex']
            assert setup(False)=='available'
            assert not config.exists() and not (profile/'Agent').exists()
            assert setup(True)=='ready'
            original=config.read_bytes()
            assert setup(True)=='ready' and config.read_bytes()==original
            assert (profile/'Agent/screenweave_mcp.py').read_bytes()==Path('agent/screenweave_mcp.py').read_bytes()
            print('PASS no setup changes on browse, one-action installation, idempotent reconnect')
            yield peer, state, profile, home, env
            disabled=original.replace(b'[mcp_servers.screenweave]',b'[mcp_servers.screenweave]\nenabled = false')
            assert disabled!=original
            config.write_bytes(disabled)
            assert setup(True)=='disabled' and config.read_bytes()==disabled
            print('PASS explicit client disable preserved')
        finally:
            peer.stdin.close()
            peer.wait(timeout=6)


def run():
    with codex_desktop() as (_, _, _, home, env):
        assert codex_call(home,env,'screens',{})['screens']==[]
        print('PASS Codex tool call reached exactly the isolated desk')


if __name__=='__main__':
    run()
