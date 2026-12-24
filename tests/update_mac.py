"""No live app, keychain item, profile or network is touched by these tests."""
import importlib.util
from pathlib import Path
import subprocess
import unittest
import tempfile
from unittest.mock import patch

script = Path(__file__).resolve().parents[1] / 'scripts/install-mac-local.py'
spec = importlib.util.spec_from_file_location('mac_installer', script)
installer = importlib.util.module_from_spec(spec)
spec.loader.exec_module(installer)


class UpdateTests(unittest.TestCase):
    def preflight(self, output, *, accepted=False):
        candidate = Path('candidate.app')
        calls = []

        def launch(args, *, check, timeout):
            self.assertTrue(check and 0 < timeout <= 12)
            self.assertEqual(args[-4:], [candidate, '--args', '--permissions-status', '--update-preflight'])
            self.assertIn('-W', args)
            calls.append('probe')
            if isinstance(output, Exception):
                raise output
            args[args.index('--stdout') + 1].write_text(output)

        with patch.object(installer.subprocess, 'run', side_effect=launch), \
                patch.object(installer, 'retire_running', side_effect=lambda: calls.append('quit') or True):
            if accepted:
                self.assertTrue(installer.prepare_update(candidate))
                self.assertEqual(calls, ['probe', 'quit'])
            else:
                with self.assertRaises((ValueError, subprocess.TimeoutExpired)):
                    installer.prepare_update(candidate)
                self.assertEqual(calls, ['probe'])

    def test_denied_missing_timeout_and_legacy_candidates_never_close_live_app(self):
        for output in ['', 'ready=true', 'ready=false identity_ready=true',
                       'identity_status=-25308\nready=true identity_ready=false',
                       subprocess.TimeoutExpired('open', 12)]:
            with self.subTest(output=output):
                self.preflight(output)

    def test_ready_candidate_reaches_idle_check(self):
        self.preflight('ready=true identity_ready=true\n', accepted=True)

    def test_only_temporary_sibling_is_unregistered_even_when_consent_is_missing(self):
        with tempfile.TemporaryDirectory() as root:
            target = Path(root) / '屏间.app'
            target.mkdir()
            temporary = Path(root) / '.screenweave-stage' / target.name
            temporary.mkdir(parents=True)
            with patch.object(installer, 'TARGET', target), \
                    patch.object(installer.Path, 'is_file', return_value=True), \
                    patch.object(installer.subprocess, 'run') as command, \
                    patch.object(installer, 'check_access', side_effect=ValueError('defer')), \
                    patch.object(installer, 'retire_running') as retire:
                installer.forget_temporary_service(target)
                installer.forget_temporary_service(Path(root) / 'unrelated' / target.name)
                command.assert_not_called()
                with self.assertRaises(ValueError):
                    installer.prepare_update(temporary)
                command.assert_called_once()
                self.assertEqual(command.call_args.args[0][-2:], ['-u', temporary])
                retire.assert_not_called()

    def test_late_start_requires_acknowledgement(self):
        for report in ['update-ready', 'update-failed', '']:
            with self.subTest(report=report):
                def launch(*args):
                    args[args.index('--stdout') + 1].write_text(report)
                with patch.object(installer, 'run', side_effect=launch), \
                        patch.object(installer, 'instances', return_value={}), \
                        patch.object(installer.time, 'sleep'):
                    if report == 'update-ready':
                        installer.launch_updated()
                    else:
                        with self.assertRaises(ValueError):
                            installer.launch_updated()


if __name__ == '__main__':
    unittest.main()
