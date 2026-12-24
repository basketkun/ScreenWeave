"""Verify one MCP request changes a tab in AOSP DeskClock. Dedicated AVD only.

Start on the add-device sheet with accessibility enabled, as in android_tablet.
Run with the same official SDK as the adapter. No desktop hooks or live profile.
Pass --codex to also verify the app's one-action setup and Codex app-server
against a second real tab. The first tool call in each client must be click.
"""
import asyncio
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import time

from mcp import ClientSession, StdioServerParameters
from mcp.client.stdio import stdio_client
from android_tablet import shell, tree, verify_emulator
from mac_windows import ask, read, spawn, wait
from three_systems import pair_android


async def verify(caller, profile, tablet, home, codex_env=None):
    local = Path(home) / 'Library/Application Support/ScreenWeave'
    if codex_env is None:
        local.parent.mkdir(parents=True)
        local.symlink_to(profile, target_is_directory=True)
    assert local.resolve() == profile.resolve()
    # Start directly from the generic configuration delivered by the app.
    # This branch must work in a clean profile with no Codex registration.
    entry = json.loads(ask(caller, 'mcp_config')['text'])['mcpServers']['screenweave']
    assert Path(entry['args'][-1]) == profile/'Agent'/'screenweave_mcp.py'
    (local / 'Agent/nicknames.json').write_text(json.dumps({'P1':tablet}))
    uv = entry['command']
    assert Path(uv).samefile(shutil.which('uv'))
    env = dict(HOME=str(home), PATH=os.environ['PATH'])
    for key, command in [('UV_CACHE_DIR', 'cache'), ('UV_PYTHON_INSTALL_DIR', 'python')]:
        env[key] = subprocess.check_output([uv, command, 'dir'], text=True).strip()
    server = StdioServerParameters(command=uv, args=entry['args'], env=env)

    def ready(v):
        return v['active'] and len(v['devices']) == 1 and v['devices'][0]['agent_ready']

    verify_emulator()
    component = shell('cmd package resolve-activity --brief -a android.intent.action.MAIN '
                      '-c android.intent.category.LAUNCHER com.android.deskclock |tail -1')
    assert re.fullmatch(r'com.android.deskclock/[a-zA-Z0-9.]+', component)
    assert 'Status: ok' in shell('am start -W -a android.intent.action.MAIN '
                                '-c android.intent.category.LAUNCHER -n '+component)

    def available_tabs():
        return {n.get('content-desc') for n in tree()
                if n.get('package') == 'com.android.deskclock' and n.get('clickable') == 'true'
                and n.get('content-desc') in {'Alarm','Clock','Stopwatch','Timer'}}

    def choose(tabs):
        return next(t for t in ['Clock','Stopwatch','Timer'] if t in tabs)

    def assert_selected(before, target):
        time.sleep(.6)
        after = available_tabs()
        # An empty tree, crashed activity or vanished control isn't a pass.
        assert len(before) == len(after) == 3
        assert target in before and before - after == {target} and len(after - before) == 1
        return after

    tabs = available_tabs()
    time.sleep(.9)  # Android temporarily suspends accessibility during a UI dump.
    wait(caller, ready, 'AVD agent ready')
    if codex_env is not None:
        from agent_codex import codex_call
        target = choose(tabs)
        result = codex_call(home,codex_env,'click',{'device':'P1','target':target})
        assert result == {'ok':True}, result
        tabs = assert_selected(tabs, target)
        print('PASS first Codex tool call changed Android DeskClock tab',target)
        time.sleep(.9)
        wait(caller, ready, 'reader restored after Codex tab switch')
    target = choose(tabs)
    async with stdio_client(server) as (r,w):
        async with ClientSession(r,w) as client:
            await client.initialize()
            result = await client.call_tool('click', {'device':'P1','target':target})
            answer = json.loads(result.content[0].text)
            assert answer == {'ok':True}, answer
            assert_selected(tabs, target)
            print('PASS first-call nickname click changed Android DeskClock tab',target)
            time.sleep(.9)
            wait(caller, ready, 'reader restored')
            # A protected window must refuse an otherwise ordinary action.
            shell('am start -W -n local.screenweave/.MainActivity')
            time.sleep(.8)
            verify_emulator()
            result = await client.call_tool('click', {'device':'P1','target':'键盘与鼠标'})
            note = json.loads(result.content[0].text)
            assert result.is_error and note.get('ok') is False and '受保护' in note.get('note',''), note
            print('PASS protected foreground refused without a click')


def paired(peer, me):
    tablet = pair_android(peer,'10.0.2.2')
    wait(peer, lambda v: len(v['layout']['screens']) == 2, 'paired screen layout')
    if not ask(peer,'state')['is_leader']:
        ask(peer,'lead',id=me['id'])
    wait(peer, lambda v: v['is_leader'], 'test peer became leader')
    ask(peer,'pause',paused=False)
    wait(peer, lambda v: v['devices'][0]['agent_ready'], 'allowed on the Android fixture')
    return tablet


def run():
    verify_emulator()
    assert sys.platform == 'darwin'
    os.environ.update(SW_BIND='127.0.0.1:0', SW_PEER_NAME='Agent fixture')
    if sys.argv[1:] == ['--codex']:
        from agent_codex import codex_desktop
        with codex_desktop() as (peer, me, profile, home, env):
            asyncio.run(verify(peer, profile, paired(peer, me), home, env))
        return
    if sys.argv[1:]:
        raise SystemExit('usage: python3 tests/android_agent.py [--codex]')
    lib = Path(os.environ.get('CARGO_TARGET_DIR','target')) / 'aarch64-apple-darwin/release/libscreenweave.dylib'
    peer = spawn([sys.executable,'tests/peer.py',str(lib)])
    try:
        me = read(peer)
        profile = Path(me['prefs']['inbox']).parent / 'profile'
        tablet = paired(peer, me)
        with tempfile.TemporaryDirectory(prefix='sw-avd-mcp-') as home:
            asyncio.run(verify(peer,profile,tablet,home))
    finally:
        peer.stdin.close()
        peer.wait(timeout=6)


if __name__ == '__main__':
    run()
