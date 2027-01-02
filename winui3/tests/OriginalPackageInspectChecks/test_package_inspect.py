"""T11 offline source and mutation checks. No Host, network, or installed scripts required."""
from pathlib import Path
import sys
import unittest
from xml.etree import ElementTree

TESTS = Path(__file__).resolve().parents[1]
SRC = TESTS.parent / 'src'
APP = SRC / 'Yomori.App'
MODELS = APP / 'ViewModels'
VIEWS = APP / 'Views'
INFRA = SRC / 'Yomori.Infrastructure.Windows'
sys.path.insert(0, str(TESTS))
try:
    from _csharp_checks import method, read_csharp
finally:
    sys.path.pop(0)


def ordered(body, *steps):
    start = 0
    for step in steps:
        index = body.find(step, start)
        if index < 0:
            raise AssertionError(f'Missing or out of order: {step}')
        start = index + len(step)


def check_ui(body):
    ordered(body, 'LibraryBusy', 'LibraryOwner?.CanEditLibrary != true', 'EditorTask is not { } task',
            'ScriptRunsOnRemoteHost(task)', 'FindScriptProject(task, library)', 'ScriptTransferGate.TryEnter()',
            'var original = task.ScriptPath;', 'var projectId = project.Id;', '_scriptTransfer = transfer;',
            '!transfer.IsCancellationRequested', 'ReferenceEquals(transfer, _scriptTransfer)',
            'CanSetScriptPath(task, channelId, generation)', 'LibraryEnvironment == environment',
            '!ScriptRunsOnRemoteHost(task)', 'task.ScriptPath == original', 'library.Rev == revision',
            'ReferenceEquals(library, LaunchPresetStore.Library)', 'project.Id == projectId',
            'ReferenceEquals(project, FindScriptProject(task, library))')
    ordered(body, 'ConfirmEntryAsync(', '!CurrentTarget()) return null;', 'Tag = entry', 'Text = entry',
            'list.SelectedIndex = entries.Count == 1 ? 0 : -1;', 'IsPrimaryButtonEnabled = list.SelectedIndex >= 0',
            'list.SelectionChanged +=', 'await DialogHelper.ShowAsync(dialog)', '!CurrentTarget()) return null;',
            'result == ContentDialogResult.Primary ? (list.SelectedItem as ListViewItem)?.Tag as string : null;',
            'await VM.InspectPackageAsync(projectId, ConfirmEntryAsync, transfer.Token)',
            '!await DialogHelper.ToUiThreadAsync(window) || path == null || !CurrentTarget()) return;',
            'SetCatalogScriptPath(task, library, project, path);', 'finally', 'ReferenceEquals(transfer, _scriptTransfer)',
            '_scriptTransfer = null;', '_scriptTransferTask = null;')
    if body.count('SetCatalogScriptPath(') != 1 or 'return entries[' in body:
        raise AssertionError('Binding must follow explicit consent even for one result')
    for forbidden in ('ManagePackageAsync(', 'TransferScriptAsync(', 'OpenScriptDownloadPage(', 'ChooseScriptEntryAsync(',
                      'CreateDraft(', 'SaveTaskAsync(', 'Process.Start(', 'task.ScriptPath = ', 'ScriptPreferMirrorChyan'):
        if forbidden in body:
            raise AssertionError(forbidden)


def check_inspection(body):
    ordered(body, 'TaskCheck(TaskCurrentBasis().Revision)', 'await CheckPackageProjectAsync(basis, project, ct)',
            'new Command("package-inspect", Guid.NewGuid(), basis.Revision, project, Enabled: true, Version: basis.Version);',
            'await RunPackageAsync(basis, command, null, ct)', 'ct.ThrowIfCancellationRequested()',
            'result.Phase != "installed-check"',
            'result.Programs is not { Length: > 0 } programs', 'await ReadPackageEntriesAsync(result, ct)',
            'ct.ThrowIfCancellationRequested()', 'entries.Length != programs.Length', 'TaskCheck(basis.Revision) != basis',
            'await confirm(Array.AsReadOnly(entries))', 'if (path == null) return null;', 'ct.ThrowIfCancellationRequested()',
            '!entries.Contains(path, StringComparer.Ordinal)', 'TaskCheck(basis.Revision) != basis',
            'await ReadPackageEntriesAsync(result, ct)', 'ct.ThrowIfCancellationRequested()',
            'TaskCheck(basis.Revision) != basis', '!entries.SequenceEqual(current, StringComparer.Ordinal)', 'return path;')
    if body.count('new Command(') != 1 or body.count('return path;') != 1:
        raise AssertionError('Only one inspect request and one confirmed result are allowed')


class PackageInspectChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.page = read_csharp(VIEWS / 'TaskEditorControl.ScriptCatalog.cs')
        cls.ui = method(cls.page, 'OnInspectScriptPackage')
        cls.model = read_csharp(MODELS / 'HostPageModels.Tasks.Packages.cs')
        # The common source helper expects a visibility modifier on block-bodied members.
        explicit = cls.model.replace('    async Task<', '    private async Task<')
        cls.inspect = method(explicit, 'ITaskPage.InspectPackageAsync')
        cls.manage = method(explicit, 'ITaskPage.ManagePackageAsync')

    def test_original_editor_routes_existing_project_to_host(self):
        name = '{http://schemas.microsoft.com/winfx/2006/xaml}Name'
        root = ElementTree.parse(VIEWS / 'TaskEditorControl.xaml')
        card, = [e for e in root.iter() if e.get(name) == 'ScriptSummaryCard']
        controls = {e.get(name): e.get('Click') for e in card.iter()}
        self.assertEqual(controls['ScriptInspectButton'], 'OnInspectScriptPackage')
        self.assertEqual(controls['ScriptFolderButton'], 'OnChooseScriptDirectory')
        self.assertEqual(controls['ScriptPackageButton'], 'OnManageScriptPackage')
        ordered(method(self.page, 'RefreshScriptSummary'), 'FindScriptProject(task, library)',
                'ScriptInspectButton.Visibility = remote ? Visibility.Collapsed : Visibility.Visible;',
                'ScriptInspectButton.IsEnabled = canManage && !remote;')
        self.assertIn('ITaskPage VM => App.TaskPage;', read_csharp(VIEWS / 'TaskEditorControl.xaml.cs'))
        self.assertIn('ITaskPage TaskPage => PageModels;', read_csharp(APP / 'App.xaml.cs'))
        self.assertIn('class HostPageModels : ITaskPage', read_csharp(MODELS / 'HostPageModels.Tasks.cs'))
        signature = 'InspectPackageAsync(string project, Func<IReadOnlyList<string>, Task<string?>> confirm, CancellationToken ct)'
        self.assertIn('Task<string?> ' + signature, ' '.join(read_csharp(MODELS / 'PageContracts.cs').split()))
        self.assertIn('Task<string?> ITaskPage.' + signature, ' '.join(self.model.split()))

    def test_single_and_multiple_entries_require_explicit_original_draft_consent(self):
        check_ui(self.ui)
        ordered(self.page, 'bool CanSetScriptPath(', 'IsCurrentPage(generation) && VM.CanEdit && IsEditorTarget(task)',
                'task.IsScriptTask && task.ChannelId == channelId;')
        self.assertIn('ReferenceEquals(task, EditorTask)', read_csharp(VIEWS / 'TaskEditorControl.LibraryEditor.cs'))
        self.assertIn('ScriptSetup.Bind(task, path, primary, log, library.Rev);', method(self.page, 'SetCatalogScriptPath'))

    def test_managed_lookup_before_network_keeps_proxy_guard(self):
        check_inspection(self.inspect)
        catalog = method(self.model, 'CheckPackageProjectAsync')
        ordered(catalog, 'new("catalog", Name: project, Offset: offset)', 'basis != TaskCurrentBasis()',
                'catalog.Position.Epoch != basis.Epoch', 'item.Id == project', 'if (!catalog.More)', 'offset + items.Length')
        start = method(read_csharp(INFRA / 'WorkspacePackages.cs'), 'Start')
        ordered(start, 'config.CheckCurrent();', 'command.Method is "update-check" or "update-download" ? null :',
                'p.Id == command.Target', 'var network = config.Network;', 'if (project == null)',
                'UpdateService.CheckAsync(', 'return; } var entries =',
                'SelectedEntries(workspace, project, selected)', 'entries.Where(e => e.Managed)',
                'if (command.Method == "package-inspect")', 'Phase = "installed-check"', 'Programs = programs',
                'return; } if (!install)', 'ScriptPackageTransfer.ResolveAsync(')
        self.assertNotIn('ScriptPackageTransfer.', start.split('return; } if (!install)', 1)[0])
        self.assertIn('if (selected == null) return Installed(root, project);',
                      method(read_csharp(INFRA / 'WorkspacePackages.TaskEditor.cs'), 'SelectedEntries'))
        self.assertIn('RequireProxyReady();', method(read_csharp(INFRA / 'WorkspaceConfiguration.cs'), 'CheckCurrent'))
        flow = self.ui + self.inspect + catalog + method(self.model, 'RunPackageAsync') + method(self.model, 'ReadPackageEntriesAsync')
        for forbidden in ('package-check', 'package-install', 'installed-entry', 'update-check', 'grant-',
                          'ManagePackageAsync(', 'DownloadAsync(', 'CheckAsync(', 'ResolveAsync(', 'OpenUrl(',
                          'GetSource(', 'DownloadPage(', 'HttpClient', 'StartAsync(', 'TaskWriteAsync('):
            self.assertNotIn(forbidden, flow)

    def test_same_receipt_revision_and_paths_are_rechecked(self):
        check_inspection(self.inspect)
        run = method(self.model, 'RunPackageAsync')
        ordered(run, 'ct.ThrowIfCancellationRequested()', '_session.SendForEpochAsync(command, basis.Epoch)',
                'basis != TaskCurrentBasis()', 'reply.Position.Epoch != basis.Epoch', 'p.Operation != command.Operation',
                'p.Project != command.Target', '!_session.HasPending', 'catch (OperationCanceledException)',
                'p.Operation == command.Operation', 'new("package-cancel", Instance: command.Operation', 'basis.Epoch',
                'finally { _session.SetDraft("tasks.package", false); }')
        reader = method(self.model, 'ReadPackageEntriesAsync')
        for field in ('Operation', 'Project', 'Phase'):
            self.assertEqual(reader.count(f'Current?.Package?.{field} != package.{field}'), 2)
        ordered(reader, 'Target: "package"', 'Instance: package.Operation', 'reply.Position.Epoch != basis.Epoch',
                'basis != TaskCurrentBasis()', 'reply.Revision != basis.Revision', 'payload.Version != basis.Version',
                'payload.Digest != TaskEditorWire.Digest(payload.Bytes)', 'TaskEditorWire.Unpack<string[]>',
                '!Path.IsPathFullyQualified(p)')
        host = method(read_csharp(SRC / 'Yomori.Host/HostState.TaskEditor.cs'), 'ReadTaskEditor')
        ordered(host, 'command.Target == "package"', 'command.Instance != package.Operation', '"installed-check"',
                '.Select(_workspace.ProgramPath)', 'TaskEditorWire.Pack(paths)')

    def test_update_remains_bound_to_original_entry_and_preview(self):
        ordered(method(self.page, 'TransferScriptAsync'), 'var original = task.ScriptPath;',
                'var selected = update ? original : null;', 'task.ScriptPath == original',
                'VM.ManagePackageAsync(project.Id, selected, null,', 'result.Phase == "preview"',
                'VM.ManagePackageAsync(project.Id, selected, result,', 'if (!update && result.Phase')
        ordered(self.manage, 'new TaskPackagePreview(basis, preview.Operation, project, selected)',
                'preview == null ? "package-check" : "package-install"', 'Instance: preview?.Operation',
                'new("installed-entry", Source: selected)', 'RunPackageAsync(basis, command, progress, ct)',
                '_taskPackagePreview = new(basis, command.Operation, project, selected)')

    def test_reject_unsafe_mutations(self):
        for body, check, old, new in [
            (self.ui, check_ui, 'var list =', 'if (entries.Count == 1) return entries[0]; var list ='),
            (self.ui, check_ui, 'result == ContentDialogResult.Primary', 'true'),
            (self.ui, check_ui, 'task.ScriptPath == original', 'true'),
            (self.ui, check_ui, 'LibraryEnvironment == environment', 'true'),
            (self.ui, check_ui, 'path == null || !CurrentTarget()', 'path == null'),
            (self.inspect, check_inspection, 'package-inspect', 'package-check'),
            (self.inspect, check_inspection, 'installed-check', 'preview'),
            (self.inspect, check_inspection, 'var current = await ReadPackageEntriesAsync(result, ct)', 'var current = entries'),
        ]:
            with self.subTest(mutated=old):
                self.assertIn(old, body)
                with self.assertRaises(AssertionError):
                    check(body.replace(old, new, 1))


if __name__ == '__main__':
    unittest.main()
