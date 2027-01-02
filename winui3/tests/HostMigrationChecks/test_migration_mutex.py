"""Check startup dispatch without launching a process or acquiring a mutex."""
import re
import unittest
from pathlib import Path


SRC = Path(__file__).resolve().parents[2] / 'src'


def read(file):
    return (SRC / 'Yomori.Host' / file).read_text(encoding='utf-8-sig')


class MigrationMutexTests(unittest.TestCase):
    def test_busy_is_only_thrown_for_an_existing_named_mutex(self):
        tx = read('HostMigrationTransaction.cs')
        freeze = tx.split('private Mutex Freeze()', 1)[1].split('\n    }', 1)[0]
        self.assertRegex(' '.join(freeze.split()),
                         r'^\{ var mutex = new Mutex\(false, MutexName, out bool created\); '
                         r'if \(created\) return mutex; mutex.Dispose\(\); throw new MigrationMutexBusy\(\);$')
        self.assertIn(r'@"Local\Yomori.MainWindow"', tx)
        self.assertIn('lease.Add(Freeze());', tx)
        self.assertEqual(sum(p.read_text(encoding='utf-8-sig').count('new MigrationMutexBusy(')
                             for p in (SRC / 'Yomori.Host').glob('*.cs')), 1)

    def test_pipe_keeps_the_migration_conflict_contract(self):
        mode = read('HostMigrationMode.cs')
        self.assertIn('class MigrationMutexBusy() : MigrationConflict(', mode)
        self.assertIn('class MigrationConflict(string message) : Exception(message)', mode)
        self.assertIn('MigrationConflict conflict => conflict.Message', mode)
        self.assertNotIn('sealed class MigrationConflict(', mode)

    def test_only_busy_and_original_sharing_violation_map_to_four(self):
        # Model the actual top-level catch order and return values from Program.cs.
        program = read('Program.cs')
        clauses = re.findall(r'^catch \((\w+)(?: \w+)?\)(.*?)\{[^\n]*?return (\d+); \}', program, re.M)
        self.assertEqual(len(clauses), len(re.findall(r'^catch\b', program, re.M)))
        self.assertEqual([name for name, _, _ in clauses], ['MigrationMutexBusy', 'IOException', 'Exception'])
        self.assertEqual(clauses[1][1].strip(), 'when ((ex.HResult & 0xffff) == 32)')
        for kind, code, expected in [('MigrationMutexBusy', 0, 4), ('IOException', 32, 4),
                                     ('MigrationConflict', 0, 5), ('MigrationConflict', 32, 5),
                                     ('UnauthorizedAccessException', 5, 5), ('InvalidDataException', 0, 5),
                                     ('IOException', 33, 5), ('IOException', 5, 5)]:
            with self.subTest(kind=kind, code=code):
                result = next(int(value) for name, guard, value in clauses
                              if name in (kind, 'Exception') and (not guard.strip() or code == 32))
                self.assertEqual(result, expected)
        frontend = (SRC / 'Yomori.App/ViewModels/HostSession.Windows.cs').read_text(encoding='utf-8-sig')
        self.assertIn('if (process.ExitCode == 4) return await AttachExistingAsync(', frontend)


if __name__ == '__main__':
    unittest.main()
