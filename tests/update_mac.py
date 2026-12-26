"""No live app, keychain item, profile or network is touched by these tests."""
import importlib.util
from pathlib import Path
import plistlib
import subprocess
import unittest
import tempfile
from unittest.mock import patch

script = Path(__file__).resolve().parents[1] / 'scripts/install-mac-local.py'
spec = importlib.util.spec_from_file_location('mac_installer', script)
installer = importlib.util.module_from_spec(spec)
spec.loader.exec_module(installer)


class UpdateTests(unittest.TestCase):
    def test_pairing_service_shares_login_session_and_keeps_its_own_identifier(self):
        # The default XPC audit session cannot show a login-keychain prompt.
        # Test the shipping plist even on CI runners without a GUI or certificate.
        mac = script.parents[1] / 'macOS'
        host = plistlib.loads((mac / 'Info.plist').read_bytes())
        helper = plistlib.loads((mac / 'Pairing/Info.plist').read_bytes())
        self.assertEqual(helper['CFBundleIdentifier'], host['CFBundleIdentifier'] + '.pairing')
        self.assertEqual(helper['CFBundleIdentifier'], 'local.screenweave.mac.pairing')
        self.assertEqual(helper['CFBundleExecutable'], 'ScreenWeavePairing')
        self.assertEqual(helper['CFBundlePackageType'], 'XPC!')
        self.assertEqual(helper['XPCService']['ServiceType'], 'Application')
        self.assertIs(helper['XPCService'].get('JoinExistingSession'), True)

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
                installer.prepare_update(candidate)
                self.assertEqual(calls, ['probe'])
            else:
                with self.assertRaises((ValueError, subprocess.TimeoutExpired)):
                    installer.prepare_update(candidate)
                self.assertEqual(calls, ['probe'])

    def test_denied_missing_timeout_and_legacy_candidates_never_close_live_app(self):
        for output in ['', 'ready=true', 'ready=false identity_ready=true',
                       'identity_status=-25308\nready=true identity_ready=false',
                       'identity_status=-25293\nready=true identity_ready=false',
                       subprocess.TimeoutExpired('open', 12)]:
            with self.subTest(output=output):
                self.preflight(output)

    def test_ready_candidate_passes_without_an_interactive_request(self):
        self.preflight('ready=true identity_ready=true\n', accepted=True)

    def test_interactive_update_checks_the_existing_identity_once_then_two_fresh_launches(self):
        # Simulate an app which can read the old identity only until it quits.
        ready = 'ready=true identity_ready=true'
        denied = 'identity_status=-25293 ready=true identity_ready=false'
        allowed = 'identity_confirmed=true'
        for replies, accepted, requests in [
            ([ready], True, 0),
            ([denied, allowed, ready, ready], True, 1),
            ([denied.replace('-25293', '-25308'), allowed, ready, ready], True, 1),
            ([denied, 'identity_confirmed=false'], False, 1),
            ([denied, allowed, denied], False, 1),
            ([denied, allowed, ready, denied], False, 1),
            ([denied.replace('-25293', '-25300')], False, 0),
            ([denied.replace('ready=true', 'ready=false')], False, 0),
            (['ready=true'], False, 0),
        ]:
            outputs = iter(replies)
            calls = []

            def launch(args, *, check, timeout):
                consent = args[-1] == '--confirm-existing-identity'
                self.assertTrue(check and 0 < timeout <= (180 if consent else 12))
                self.assertIn('-W', args)
                calls.append('confirm' if consent else 'check')
                args[args.index('--stdout') + 1].write_text(next(outputs))

            with self.subTest(replies=replies), patch.object(installer.subprocess, 'run', side_effect=launch), \
                    patch.object(installer, 'retire_running') as retire, patch('builtins.print'):
                def prepare():
                    installer.prepare_update(Path('candidate.app'), confirm_identity=True)

                if accepted:
                    prepare()
                else:
                    with self.assertRaises(ValueError):
                        prepare()
                self.assertEqual(calls, ['check'] + (['confirm'] if requests else [])
                                 + ['check'] * (len(replies) - 1 - requests))
                retire.assert_not_called()

    def test_install_never_retires_the_old_app_or_creates_a_backup_after_failed_preflight(self):
        with tempfile.TemporaryDirectory() as root:
            home = Path(root)
            target = home / '屏间.app'
            target.mkdir()
            candidate = home / 'new.app'
            candidate.mkdir()
            with patch.object(installer, 'TARGET', target), patch.object(installer, 'SUPPORT', home), \
                    patch.object(installer, 'identity', return_value='pin'), patch.object(installer, 'signed'), \
                    patch.object(installer, 'verify', side_effect=lambda app: '30' if app == target else '31'), \
                    patch.object(installer.subprocess, 'check_output', return_value='ok'), \
                    patch.object(installer, 'run') as command, patch.object(installer.os, 'umask'), \
                    patch.object(installer, 'prepare_update', side_effect=ValueError('defer')) as preflight, \
                    patch.object(installer, 'retire_running') as retire:
                with self.assertRaisesRegex(ValueError, 'defer'):
                    installer.install(candidate, activate=True, confirm_identity=True)
                preflight.assert_called_once()
                self.assertTrue(preflight.call_args.kwargs['confirm_identity'])
                retire.assert_not_called()
                self.assertTrue(target.is_dir())
                self.assertFalse(any('-c' in call.args for call in command.call_args_list))

    def test_confirmation_is_not_available_on_a_first_install(self):
        with patch.object(installer, 'identity') as signature, self.assertRaises(ValueError):
            installer.install(Path('new.app'), confirm_identity=True)
        signature.assert_not_called()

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
