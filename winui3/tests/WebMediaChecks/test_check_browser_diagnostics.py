"""Offline regression checks for WebMediaChecks failure diagnostics."""
import importlib.util
import os
import tempfile
import unittest
from contextlib import redirect_stdout
from io import StringIO
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

HERE = Path(__file__).resolve().parent
TEST_ROOT = Path(os.environ.get('YOMORI_BUILD_TEST_ROOT') or tempfile.gettempdir())


def load_check():
    spec = importlib.util.spec_from_file_location('media_check_diagnostics', HERE / 'check_browser.py')
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


class CheckBrowserDiagnosticsTests(unittest.TestCase):
    def setUp(self):
        TEST_ROOT.mkdir(parents=True, exist_ok=True)
        self.module = load_check()
        self.scratch = tempfile.TemporaryDirectory(dir=TEST_ROOT, prefix='webmedia-diagnostics-')
        self.archive = Path(self.scratch.name) / 'archive'
        self.module.ROOT = TEST_ROOT
        self.module.w4.ARCHIVE = self.archive

    def tearDown(self):
        self.scratch.cleanup()

    def test_physical_private_interface_requires_exactly_one_address_offline(self):
        cases = (
            ([], None),
            (['192.168.50.7'], '192.168.50.7'),
            (['192.168.50.7', '10.20.30.40'], None),
        )
        for addresses, expected in cases:
            with self.subTest(addresses=addresses):
                output = '\n'.join(addresses) + ('\n' if addresses else '')
                with patch.object(self.module.subprocess, 'run',
                                  return_value=SimpleNamespace(stdout=output)), \
                     patch.object(self.module.w4, 'private_interfaces', return_value=addresses):
                    if expected is None:
                        with self.assertRaises(self.module.w4.Failure) as raised:
                            self.module.physical_private_interface()
                        self.assertEqual(str(raised.exception),
                                         'need exactly one preferred physical private IPv4')
                    else:
                        self.assertEqual(self.module.physical_private_interface(), expected)

    def test_main_returns_nonzero_and_redacts_failure_text(self):
        sentinel = 'DIAG_SENTINEL_SHOULD_NOT_LEAK'

        def fail_with_sentinel():
            raise self.module.w4.Failure(sentinel)

        self.module.physical_private_interface = fail_with_sentinel
        with patch.object(self.module.subprocess, 'run', return_value=SimpleNamespace()), \
             redirect_stdout(StringIO()):
            status = self.module.main()

        report = (self.archive / 'result.log').read_text(encoding='utf-8')
        self.assertEqual(status, 1)
        self.assertIn('FAIL line ', report)
        self.assertIn('Failure', report)
        self.assertNotIn(sentinel, report)
        self.assertNotIn('PASS', report)


if __name__ == '__main__':
    unittest.main()
