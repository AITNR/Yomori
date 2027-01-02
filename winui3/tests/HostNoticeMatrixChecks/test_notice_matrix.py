"""A14 offline counterexamples. No Host, agent or OS delivery here."""
from collections import Counter
from itertools import product
from pathlib import Path
import re
import unittest
import xml.etree.ElementTree as ET

HERE = Path(__file__).resolve().parent
WINUI = HERE.parents[1]
CHANNELS = ('', 'east', 'west')
BATCHES = ('a' * 32, 'b' * 32)


def expected(local, remote, channel, batch):
    for run in BATCHES:
        for target in CHANNELS:
            if (remote if target else local):
                for index in (1, 2):
                    yield f'{run}/task/{target}/{index}'
            if channel:
                yield f'{run}/channel/{target}'
        if batch:
            yield f'{run}/batch'


def verify(keys, sent, stored, snapshots):
    # A set or a grand total would erase evidence of replays and substitutions.
    if Counter(sent) != Counter(('host', key) for key in keys):
        raise ValueError('delivery')
    if Counter(key for key, _, _ in stored) != Counter(keys):
        raise ValueError('inbox')
    if len({uid for _, uid, _ in stored}) != len(stored):
        raise ValueError('identity')
    if any(Counter(rows) != Counter(stored) for rows in snapshots):
        raise ValueError('projection')


class SyntheticEvidence(unittest.TestCase):
    def setUp(self):
        self.keys = list(expected(True, True, True, True))
        self.sent = [('host', key) for key in self.keys]
        self.rows = [(key, str(i), i == 0) for i, key in enumerate(self.keys)]

    def test_all_switches_and_receiver_lifetimes(self):
        seen = set()
        for switches in product((False, True), repeat=4):
            local, remote, channel, batch = switches
            keys = list(expected(*switches))
            self.assertEqual(len(keys), 2 * (2 * local + 4 * remote + 3 * channel + batch))
            for mode in ('absent', 'attached', 'reconnect'):
                with self.subTest(switches=switches, mode=mode):
                    sent = [row for row in self.sent if row[1] in keys]
                    rows = [row for row in self.rows if row[0] in keys]
                    views = {'absent': [], 'attached': [rows], 'reconnect': [rows, rows[::-1]]}[mode]
                    verify(keys, sent, rows, views)
                    seen.add((switches, mode))
        self.assertEqual(len(seen), 48)

    def test_each_missing_or_repeated_delivery_fails(self):
        for i, event in enumerate(self.sent):
            for sent in (self.sent[:i] + self.sent[i + 1:], self.sent + [event]):
                with self.subTest(event=event, size=len(sent)), self.assertRaisesRegex(ValueError, 'delivery'):
                    verify(self.keys, sent, self.rows, [])

    def test_equal_totals_cannot_mask_wrong_type_target_index_or_batch(self):
        for other in (1, 2, 3, 9, 10):
            with self.subTest(other=other), self.assertRaisesRegex(ValueError, 'delivery'):
                verify(self.keys, [self.sent[other]] + self.sent[1:], self.rows, [])

    def test_local_and_remote_inversion_fails(self):
        for local in (False, True):
            keys = list(expected(local, not local, False, False))
            swapped = [('host', key) for key in expected(not local, local, False, False)]
            with self.assertRaisesRegex(ValueError, 'delivery'):
                verify(keys, swapped, [], [])

    def test_no_notifications_when_disabled_and_no_second_sender(self):
        with self.assertRaisesRegex(ValueError, 'delivery'):
            verify([], self.sent[:1], [], [])
        for source in ('agent', 'ui'):
            with self.assertRaisesRegex(ValueError, 'delivery'):
                verify(self.keys, [(source, self.keys[0])] + self.sent[1:], self.rows, [])

    def test_reconnect_replay_missing_row_changed_id_or_lost_read_fails(self):
        with self.assertRaisesRegex(ValueError, 'delivery'):
            verify(self.keys, self.sent * 2, self.rows, [self.rows, self.rows])
        for view in (self.rows[1:], self.rows * 2, [(self.keys[0], 'changed', True)] + self.rows[1:],
                     [(self.keys[0], '0', False)] + self.rows[1:]):
            with self.assertRaisesRegex(ValueError, 'projection'):
                verify(self.keys, self.sent, self.rows, [self.rows, view])

    def test_storage_loss_and_reused_id_fail(self):
        with self.assertRaisesRegex(ValueError, 'inbox'):
            verify(self.keys, self.sent, self.rows[1:], [])
        with self.assertRaisesRegex(ValueError, 'identity'):
            verify(self.keys, self.sent, [(self.keys[0], '1', True)] + self.rows[1:], [])


class ProductionBoundaries(unittest.TestCase):
    def test_original_ui_switches_match_the_host_command_keys(self):
        model = (WINUI / 'src/Yomori.App/ViewModels/HostPageModels.Settings.cs').read_text(encoding='utf-8-sig')
        for toggle, key in (('NotifyLocalTaskDone', 'notify_local_task_done'),
                            ('NotifyOnTaskDone', 'task-notices'), ('NotifyOnChannelDone', 'channel-notices')):
            self.assertRegex(model, rf'SettingKey\.{toggle}\s*=>\s*"{key}"')
        self.assertRegex(model, r'SettingKey\.NotifyOnAllDone\s*=>\s*null')
        self.assertRegex(model, r'new\("settings",\s*Guid\.NewGuid\(\),\s*basis\.Settings\.Revision,\s*Enabled:\s*command\.Value\)')

    def test_host_and_frontend_sources_are_linked(self):
        main = ET.parse(HERE / 'HostNoticeMatrixChecks.csproj')
        projects = {Path(node.get('Include')).name for node in main.findall('.//ProjectReference')}
        self.assertEqual(projects, {'Yomori.Host.csproj', 'Projection.csproj'})
        view = ET.parse(HERE / 'Projection/Projection.csproj')
        names = {Path(node.get('Include')).name for node in view.findall('.//Compile')}
        self.assertTrue({'HostPageModels.HistoryNotifications.cs', 'HostPageModels.HistoryReader.cs',
                         'NotificationCenter.cs'} <= names)
        ci = (WINUI / 'tools/ci_checks.ps1').read_text(encoding='utf-8-sig')
        self.assertEqual(ci.count("'HostNoticeMatrixChecks'"), 1)

    def test_host_command_does_not_opt_in_to_agent_notifications(self):
        source = (WINUI / 'src/Yomori.Infrastructure.Windows/WorkspaceAgent.cs').read_text(encoding='utf-8-sig')
        server = (WINUI / 'src/Yomori.App/Services/AgentSessionServer.cs').read_text(encoding='utf-8-sig')
        gateway = (WINUI / 'src/Yomori.App/Services/AgentSessionGateway.cs').read_text(encoding='utf-8-sig')
        self.assertIn('new CommandFrame', source)
        self.assertIn('_server.SendCommand(command', source)
        for flag in ('NotifyOnTaskDone', 'NotifyOnAllDone'):
            for assignment in re.findall(rf'\b{flag}\s*=\s*([^,;}}]+)', source + '\n' + server):
                self.assertEqual(assignment.strip(), 'false')
            self.assertRegex(gateway, rf'\b{flag}\s*=\s*false\s*,')

    def test_rust_compatibility_flags_are_input_only(self):
        files = {p: p.read_text(encoding='utf-8-sig') for p in (WINUI / 'agent-rs/src').rglob('*.rs')}
        proto = WINUI / 'agent-rs/src/proto.rs'
        for flag in ('notify_on_task_done', 'notify_on_all_done'):
            hits = [(path, line.strip()) for path, text in files.items() for line in text.splitlines()
                    if re.search(rf'\b{flag}\b', line) and not line.lstrip().startswith('//')]
            self.assertEqual(hits, [(proto, f'{flag}: bool,')])
        for text in files.values():
            self.assertNotRegex(text, r'\b(?:ToastNotificationManager|ToastNotifier|Shell_NotifyIcon[AW]?)\b')


if __name__ == '__main__':
    unittest.main()
