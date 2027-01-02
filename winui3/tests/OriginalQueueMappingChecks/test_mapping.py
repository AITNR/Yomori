"""Offline source contracts plus fixture integrity. No executable or real data access."""
from pathlib import Path
from xml.etree import ElementTree
import json
import re
import unittest


HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]


def read(path):
    return path.read_text(encoding='utf-8-sig')


def source(module, file):
    return read(ROOT / 'src' / ('Yomori.' + module) / (file + '.cs'))


def ordered(text, *parts):
    index = 0
    for part in parts:
        index = text.index(part, index) + len(part)


class StartupMapping(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.tx = source('Host', 'HostMigrationTransaction')
        cls.discovery = source('Host', 'HostMigrationDiscovery')
        cls.queue = source('Host', 'HostMigrationQueue')
        cls.conversion = source('Host', 'HostMigrationConversion')
        cls.front = source('App', 'HostMigration')
        cls.ui = source('App', 'HostMigrationDialog.Queue')
        cls.fixture = read(HERE / 'Program.cs')

    def test_original_window_before_bind_without_file_import(self):
        ordered(source('App', 'App.xaml'), 'HostMigration.ResolveAsync(', 'Session.Bind(', 'Session.StartAsync(')
        ordered(self.front, 'request.Action == "map"', 'result.State == "map-review"', 'ConfirmQueueAsync(',
                'confirmation == ContentDialogResult.Primary', 'Action = "select", QueueProof = result.Preview',
                'EditQueueAsync(', 'edit.Cancel', 'Action = "preview-map"', 'decision.Action == "select"',
                'NeedsMapping == true', 'Action = "map"')
        ordered(self.ui, 'target.SelectedIndex = -1', 'choices[view.Rows[rows.SelectedIndex].Row]',
                'choices.Remove(', 'ContentDialogResult.Primary', 'new MigrationQueuePlan(', 'ConfirmQueueAsync(', '返回修改')
        self.assertIn('choices.Count == view.Rows.Length', self.ui)
        self.assertNotRegex(self.ui + self.queue, r'PickOpenFileAsync|ImportSelected|ResolveStartupQueue|\.LoadFor(?:Startup|Workspace)\(')
        self.assertIn('ImportHistoricalQueueAsync(editor, picker, decisions)', source('App', 'Views/TaskWorkspacePage.Library'))

    def test_identity_only_and_nonidentity_diagnostics(self):
        ordered(self.discovery, 'ValidateQueue(raw)', 'CalendarImport.Preview(', '!preview.OtherConflict',
                '!preview.RuleShapeConflict', 'CanMapQueue(', 'blocked == null && pending == 0 && proxyReadable')
        ordered(self.queue, 'invalid ? raw.DeepClone()', 'ValidateQueue(validation)', 'duplicates', 'daily.Runs.Values')
        calendar = source('App', 'Services/CalendarImport')
        ordered(calendar, 'convertedQueues = ConvertLegacyQueues(', 'SameSlots(document.Daily.Where(',
                'comparison = document.Copy()', 'comparison.Daily.RemoveAll(', 'CompareLegacyRules(comparison',
                'ignoreTaskIds: true', 'report.RunDiffs.Count > 0', 'OtherConflict = other')
        self.assertIn('if (weekSame && legacyDaily is { Count: > 0 })', calendar)
        self.assertIn('!result.CanRetire || result.RuleDifferences', self.queue)
        self.assertNotRegex(self.queue, r'Conflicts\.(Any|Contains)|\.Summary|\.Name\s*==|\.DisplayName\s*==')

    def test_bounded_authenticated_preview_no_writes(self):
        ordered(self.tx, 'request.Queue.Source != request.Choice', 'Length: > 0 and <= MaxQueueRows',
                'if (pending != null) throw Changed()', 'return ReviewQueue(', 'using var legacy = Freeze()')
        ordered(self.queue, 'TaskEditorWire.Limit', 'RequireLosslessSource(v2', 'RequireLosslessSource(v1',
                'QueueKey(', 'plan.SourceHash != ids.SourceHash', 'plan.Revision != ids.Revision', 'plan.Day != day',
                'choice.Row != ids.Rows[i].Row', 'targets.TryGetValue(', 'LegacyQueueIdentity.Apply(',
                'ValidateQueue(raw)', 'ProjectHistoricalQueue(raw)', 'CalendarImport.Preview(', 'Fingerprint(expected)')
        ordered(self.queue, 'WithHistory(Discover(manual))', 'inventory.Preview != request.Preview',
                'NeedsMapping: true, Selectable: true, Pending: 0', 'LeavesUnresolvedProxy(', 'ReadQueue(origin.Path',
                'Digest(origin.Path', 'QueueView(input', 'ProjectQueue(input', 'QueueProof(inventory')
        self.assertNotRegex(self.queue, r'File\.(Write|Move|Delete|Copy)|\.Upgrade\(|Directory.CreateDirectory|\bSeal\(')

    def test_seal_after_locked_recalculation_and_no_replay_changes(self):
        ordered(self.tx, 'selected.View.NeedsMapping != (request.Queue != null)', 'using var gate',
                'using var bindingLock', 'using var locks', 'current = WithHistory(Discover(manual))',
                'current.Preview != request.Preview', 'current.Day != scan!.Day', 'old?.View.Pending > 0',
                'ConfirmQueue(request, current, selected)', 'Queue = approved', 'Digest(selected.Path',
                'Save(pending, first: true)', 'Publish(pending, locks')
        ordered(self.queue, 'inventory.Preview, origin.View.Choice, origin.Digest, inventory.Day, plan, Result = result.Digest',
                'private static ApprovedQueue? ConfirmQueue', 'ProjectQueue(ReadQueue(origin.Path', 'request.QueueProof != proof')
        self.assertIn('WhenWritingNull)] public ApprovedQueue? Queue', self.tx)
        self.assertIn('WhenWritingDefault)] bool NeedsMapping = false', source('Contracts', 'HostMigration'))
        ordered(self.tx, 'if (request.Action == "revert"', 'return Revert(', 'CheckPublished(job);',
                'verified.View.Pending != 0', 'completed.bin', 'File.Delete(Pending)')

    def test_staging_and_legacy_replay(self):
        ordered(self.queue, '"captured"', 'explicit-row-mappings.json', 'SameCapture(source', '"V1Hash"', '"V2Hash"')
        ordered(self.conversion, 'CopyChecked(Path.Combine(origin.Path, Config), config)', 'CopyRecovery(',
                'ChannelRemovalFiles.Recover(config)', 'job.Queue.Plan.Source != origin.View.Choice',
                'ProjectQueue(ReadQueue(candidate', 'projection?.Digest != job.Queue?.ResultDigest',
                'LegacyQueueRetirement.Upgrade(config, job.Day)', 'choices: projection.Decisions, startupMapping: true',
                'Fingerprint(after) != projection.Digest', 'before.Runs.Any(', 'before.Library.Any(', 'before.Bindings.Any(',
                'data["CalendarMode"] = false', 'check.View.Pending != 0')
        ordered(source('App', 'Services/LegacyQueueRetirement'), 'journal.Stage != "captured"',
                'startupMapping && map.Bytes != null', 'AtomicWrite(mapPath', 'startupMapping && preview.RuleDifferences',
                'store.SaveGuardedImport(', 'Stage = "verified"', 'Stage = "complete"')
        self.assertNotIn('Upgrade(origin.', self.conversion)

    def test_synthetic_fixture_and_counterexamples(self):
        old, existing = [json.loads(body) for body in re.findall(r'const string \w+ = """(.*?)""";', self.fixture, re.S)]
        self.assertEqual([0, 2], [i for i, task in enumerate(old['tasks']) if task['task_kind'] == 'script'])
        self.assertEqual(old['tasks'][0]['name'], old['tasks'][2]['name'])
        self.assertNotEqual(old['tasks'][0]['script_path'], old['tasks'][2]['script_path'])
        self.assertEqual(['chosen'], [item['Id'] for item in existing['Library'] if not item.get('Archived')])
        self.assertEqual([7, 12], [existing['Revision'], old['tasks'][1]['wait_seconds']])
        for case in ('ExplicitAndReadOnly', 'RejectBadInput', 'Conflicts', 'Recovery', 'SourcesAndLegacyJournal',
                     'ExistingHostAndPreviousBinding', 'UnmappedEnvelope'):
            self.assertIn(case + '();', self.fixture.split('private static void Main()')[1])
        self.assertIn('f.Stamp() == before', self.fixture)
        self.assertIn('"frozen", "converted", "prepared", "published", "bound"', self.fixture)
        self.assertIn('binding.Matches(id)', self.fixture)
        self.assertIn('!pending.ContainsKey("Queue")', self.fixture)
        self.assertNotRegex(self.fixture, r'Process\.Start|GetFolderPath|LoadForStartup|HttpClient|Registry\.')

    def test_ci_unique_no_args_separate_outputs(self):
        ci = read(ROOT / 'tools/ci_checks.ps1')
        projects = ci.split('foreach ($project in @(', 1)[1].split(')) {', 1)[0]
        self.assertEqual(projects.count("'OriginalQueueMappingChecks'"), 1)
        ordered(ci, "if ($project -eq 'HostSessionChecks')", '} else {',
                'dotnet run --project "winui3/tests/$project/$project.csproj" --configuration Release\n',
                "if ($project -eq 'HostMigrationChecks')", 'HostMigrationChecks/bin/Release/net8.0-windows/Yomori.Host.dll')
        self.assertIn('private static void Main()', self.fixture)
        outputs = set()
        for key in ('HostMigrationChecks', HERE.name):
            project = HERE.parent / key / (key + '.csproj')
            xml = ElementTree.parse(project)
            self.assertEqual(xml.findtext('.//AssemblyName'), 'Yomori.Host')
            self.assertFalse(any(xml.find('.//' + field) is not None for field in ('OutputPath', 'BaseOutputPath', 'BaseIntermediateOutputPath')))
            outputs.add(project.parent / 'bin/Release' / xml.findtext('.//TargetFramework') / 'Yomori.Host.dll')
        self.assertEqual(len(outputs), 2)


if __name__ == '__main__':
    unittest.main()
