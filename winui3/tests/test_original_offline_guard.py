"""Offline collection fixtures. Never invoke the build lane or run fixture bodies."""
import contextlib
import io
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch


TOOLS = Path(__file__).resolve().parents[1] / 'tools'
with patch.object(sys, 'path', [str(TOOLS), *sys.path]):
    import ci_offline_guard as guard


CASE = '''
import unittest
class Example(unittest.TestCase):
    def test_example(self):
        raise AssertionError('collection must not run tests')
'''
MAIN = '''
if __name__ == '__main__':
    unittest.main()
'''
PATTERN = 'test_original_*.py'


class OfflineGuardTests(unittest.TestCase):
    def setUp(self):
        self.root = Path(self.enterContext(tempfile.TemporaryDirectory())) / 'offline 检查'
        self.root.mkdir()

    def fixture(self, source, name='test_original_collection_fixture.py'):
        path = self.root / name
        path.write_text(source, encoding='utf-8')
        self.addCleanup(sys.modules.pop, path.stem, None)
        return path

    def test_direct_collects_without_running_and_restores_runner(self):
        script = self.fixture(CASE + '''
if __name__ == '__main__':
    import sys
    if sys.argv[1:]:
        raise SystemExit(7)
    else:
        unittest.main(verbosity=2)
''', 'check_fixture.py')
        before = sys.argv, sys.path, unittest.TextTestRunner.run, sys.modules['__main__']
        self.assertEqual(guard.check(script), 1)
        self.assertEqual((sys.argv, sys.path, unittest.TextTestRunner.run, sys.modules['__main__']), before)

    def test_discoverable_class_is_insufficient_for_direct_execution(self):
        script = self.fixture(CASE)
        self.assertEqual(guard.check(self.root, PATTERN), 1)
        with self.assertRaisesRegex(guard.CollectionError, 'missing __main__'):
            guard.check(script)

    def test_exit_zero_or_unreached_runner_fails_even_with_success_text(self):
        for statement in ('raise SystemExit(0)', 'print("Ran 1 test in 0.001s")', 'pass'):
            with self.subTest(statement=statement):
                script = self.fixture(CASE + MAIN.replace('unittest.main()', statement))
                err = io.StringIO()
                with contextlib.redirect_stderr(err), contextlib.redirect_stdout(io.StringIO()):
                    self.assertEqual(guard.main([str(script)]), 1)
                self.assertIn(script.name, err.getvalue())
                self.assertIn('unittest', err.getvalue())

    def test_empty_runner_and_load_tests_returning_no_cases_fail(self):
        for source in ('import unittest', CASE + '''
def load_tests(loader, tests, pattern):
    return unittest.TestSuite()
'''):
            with self.subTest(source=source), self.assertRaisesRegex(guard.CollectionError, 'zero runnable'):
                guard.check(self.fixture(source + MAIN))

    def test_script_filters_are_applied_before_counting(self):
        filtered = MAIN.replace('unittest.main()', "unittest.main(argv=['fixture', '-k', 'no_match'])")
        before = unittest.defaultTestLoader.testNamePatterns
        with self.assertRaisesRegex(guard.CollectionError, 'zero runnable'):
            guard.check(self.fixture(CASE + filtered))
        self.assertIs(unittest.defaultTestLoader.testNamePatterns, before)
        self.assertEqual(guard.check(self.fixture(CASE + MAIN)), 1)

    def test_skipped_only_suite_is_not_runnable(self):
        skipped = CASE.replace('class Example', "@unittest.skip('fixture')\nclass Example")
        with self.assertRaisesRegex(guard.CollectionError, 'zero runnable'):
            guard.check(self.fixture(skipped + MAIN))

    def test_discovery_rejects_no_files_and_one_empty_file_among_others(self):
        with self.assertRaisesRegex(guard.CollectionError, 'no files'):
            guard.check(self.root, PATTERN)
        self.fixture(CASE)
        empty = self.fixture('import unittest', 'test_original_empty_guard.py')
        with self.assertRaisesRegex(guard.CollectionError, empty.name):
            guard.check(self.root, PATTERN)

    def test_discovery_load_errors_do_not_count_as_tests(self):
        script = self.fixture('raise ImportError("fixture module error")')
        with self.assertRaisesRegex(guard.CollectionError, script.stem):
            guard.check(self.root, PATTERN)

    def test_discovery_does_not_accept_successful_exit_from_load_tests(self):
        self.fixture(CASE + '''
def load_tests(loader, tests, pattern):
    raise SystemExit(0)
''')
        with self.assertRaisesRegex(guard.CollectionError, 'exit 0 during discovery'):
            guard.check(self.root, PATTERN)

    def test_guard_and_real_runs_share_the_offline_list_and_discovery_pattern(self):
        ci = (TOOLS / 'ci_checks.ps1').read_text(encoding='utf-8-sig')
        lines = [line.strip() for line in ci.splitlines()]
        commands = [
            'foreach ($entry in $offline) {',
            'python -X utf8 -B winui3/tools/ci_offline_guard.py "winui3/tests/$entry"',
            f"python -X utf8 -B winui3/tools/ci_offline_guard.py winui3/tests --pattern '{PATTERN}'",
            'foreach ($suite in $offline) {',
            'python -X utf8 -B "winui3/tests/$suite"',
            f"python -X utf8 -B -m unittest discover -s winui3/tests -p '{PATTERN}'",
        ]
        self.assertEqual([line for line in lines if line in commands], commands)
        for command in commands:
            if command.startswith('python '):
                self.assertTrue(lines[lines.index(command) + 1].startswith('if ($LASTEXITCODE -ne 0) { throw '))


if __name__ == '__main__':
    unittest.main()
