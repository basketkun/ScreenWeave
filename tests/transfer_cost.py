"""macOS loopback benchmark. Fresh process pair per trial, no UI or personal data."""
import argparse
import json
import os
from pathlib import Path
import shutil
import statistics
import sys
import tempfile
import time
from mac_windows import ask, read, spawn, wait


def run(library, case):
    peers = []
    try:
        for _ in range(2):
            peers.append(spawn([sys.executable, 'tests/peer.py', str(library)]))
        sender, receiver = peers
        read(sender)
        remote = read(receiver)
        ask(sender, 'connect', addr=remote['addr'], id=remote['id'])
        for peer in peers:
            entry = wait(peer, lambda s: len(s['pending']) == 1, 'pairing')['pending'][0]
            ask(peer, 'approve', id=entry['id'], code=entry['code'])
        wait(sender, lambda s: s['devices'] and s['devices'][0]['info'], 'connected')
        ask(sender, 'pause', paused=False)
        for peer in peers:
            wait(peer, lambda s: s.get('file_targets'), 'eligible destination')
        ask(sender, 'cost_create', case=case)
        for peer in peers:
            ask(peer, 'drain')
        before = [ask(peer, 'cost_sample') for peer in peers]
        start = time.monotonic()
        job = ask(sender, 'cost_offer')['transfer']
        request = ask(receiver, 'event', kind='file_request', timeout=10)
        assert request and request['id'] == job
        ask(receiver, 'accept_file', id=job)
        refreshes, key = ask(receiver, 'cost_receive')
        seconds = time.monotonic() - start
        after = [ask(peer, 'cost_sample') for peer in peers]
        assert key == job
        # File creation and independent SHA-256 verification are outside the timing.
        tree = ask(sender, 'tree', source=True)
        assert len(tree) == (2 if case == 'bulk' else 641)
        assert ask(receiver, 'tree') == tree
        return dict(wall_s=round(seconds, 3),
                    cpu_s=round(sum(end[0]-begin[0] for begin, end in zip(before, after)), 3),
                    sender_peak_mib=round(after[0][1], 2),
                    receiver_peak_mib=round(after[1][1], 2), refreshes=refreshes)
    finally:
        for peer in peers:
            if peer.poll() is None:
                peer.stdin.close()
                peer.wait(timeout=10)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('library', type=Path)
    parser.add_argument('--baseline', type=Path)
    parser.add_argument('--runs', type=int, default=5)
    args = parser.parse_args()
    if sys.platform != 'darwin' or args.runs < 1 or sys.flags.optimize:
        parser.error('requires macOS, assertions and at least one trial')
    if shutil.disk_usage(tempfile.gettempdir()).free < 1024**3:
        parser.error('at least 1 GiB of free temporary space is required')
    os.environ['SW_BIND'] = '127.0.0.1:0'
    builds = [('current', args.library.resolve(strict=True))]
    if args.baseline:
        builds.insert(0, ('baseline', args.baseline.resolve(strict=True)))
    for case in ('bulk', 'small'):
        results = {name: [] for name, _ in builds}
        for i in range(args.runs):
            for name, lib in (builds if i % 2 == 0 else reversed(builds)):
                sample = run(lib, case)
                results[name].append(sample)
                print(case, name, i + 1, json.dumps(sample), flush=True)
        for name, samples in results.items():
            medians = {k: statistics.median(row[k] for row in samples) for k in samples[0]}
            print(case, name, 'median', json.dumps(medians), flush=True)


if __name__ == '__main__':
    main()
