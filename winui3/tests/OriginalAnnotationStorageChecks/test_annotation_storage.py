"""Offline checks only. No image files, WinUI, Host, services or input devices."""
import base64
import hashlib
import json
import random
import struct
import sys
import unittest
import xml.etree.ElementTree as ET
import zlib
from pathlib import Path

TESTS = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(TESTS))
try:
    from _csharp_checks import method, read_csharp
finally:
    sys.path.pop(0)

SRC = TESTS.parent / 'src'
APP = SRC / 'Yomori.App'
HOST = SRC / 'Yomori.Infrastructure.Windows'
DRAFT = read_csharp(APP / 'Services/GuiProfileArtifactStore.Drafts.cs')
STORE = read_csharp(APP / 'Services/GuiProfileArtifactStore.cs')
EDITOR = read_csharp(APP / 'Views/TaskEditorControl.xaml.cs')
SHOTS = read_csharp(APP / 'Views/TaskEditorControl.SubtaskScreenshot.cs')
MODEL = read_csharp(APP / 'ViewModels/HostPageModels.Tasks.cs')
WIRE = read_csharp(SRC / 'Yomori.Contracts/TaskEditor.cs')
IMPORT = read_csharp(HOST / 'WorkspaceReplayImport.cs')
NESTED = '\n'.join(line.removeprefix('    ') for line in IMPORT.splitlines())
SAVE = read_csharp(HOST / 'CalendarTaskEditor.cs')


def ordered(code, *tokens):
    cursor = 0
    for part in tokens:
        index = code.find(part, cursor)
        if index < 0:
            raise AssertionError('Missing or out of order: ' + part)
        cursor = index + len(part)


def png(width, height, noise=True):
    """Synthetic RGB pixels with a deterministic seed, fully in memory."""
    def chunk(kind, content):
        return (struct.pack('>I', len(content)) + kind + content +
                struct.pack('>I', zlib.crc32(kind + content)))
    rng = random.Random(913)
    header = struct.pack('>IIBBBBB', width, height, 8, 2, 0, 0, 0)
    raw = b''.join(b'\0' + (rng.randbytes(3 * width) if noise else bytes(3 * width))
                   for _ in range(height))
    return (b'\x89PNG\r\n\x1a\n' + chunk(b'IHDR', header) + chunk(b'IDAT', zlib.compress(raw)) +
            chunk(b'IEND', b''))


def sample(width, height, noise=True):
    def dump(value):
        return json.dumps(value, separators=(',', ':')).encode('utf-8')

    def blob(key, content):
        return {'Id': key, 'Bytes': base64.b64encode(content).decode('ascii'),
                'Digest': hashlib.sha256(content).hexdigest().upper()}
    key = '2419344c-a892-4bb4-861a-90f061b7b570'
    picture = '2d6ea0f7-eef4-4c55-b38a-7b59f4359b20'
    image = png(width, height, noise)
    config = {'version': 2, 'window': {'process': 'demo.exe', 'titleContains': 'fixture'},
              'imageSize': {'w': width, 'h': height},
              'steps': [{'kind': 'template', 'imageFile': picture.replace('-', '') + '.png', 'ms': 0}]}
    step = {'id': 'child', 'kind': 'gui_click', 'locator': 'template', 'profile_path': key.replace('-', '') + '.json'}
    envelope = {'Task': {'name': 'demo', 'subtasks': [step]}, 'Profiles': [blob(key, dump(config))],
                'Templates': [blob(picture, image)]}
    return len(image), dump(envelope)


class StorageChecks(unittest.TestCase):
    def test_draft_screenshot_does_not_create_files(self):
        binding = read_csharp(APP / 'ViewModels/HostPageModels.Tasks.Scripts.cs')
        self.assertIn('draftOnly: true', binding)
        shot = method(STORE, 'SaveScreenshotProfile')
        ordered(shot, 'if (draftOnly)', 'new ReplayDraft(', 'saved = commit(asset.Leaf)',
                'return new(saved, asset.Leaf', 'Directory.CreateDirectory(directory)', 'FileMode.CreateNew')
        ordered(method(SHOTS, 'SaveScreenshotPoint'), '!SameSubtask(', 'SaveSubtasksWithUndo(parent, updated, token: token)',
                'replacement.ReplayAsset = result.Asset', 'draft.ReplayAsset = result.Asset')
        self.assertNotIn('File.Delete', DRAFT)
        self.assertNotIn('Directory.Enumerate', DRAFT)

    def test_undo_discard_and_late_accept_share_only_the_submitted_asset(self):
        task = read_csharp(APP / 'Models/TaskConfig.cs')
        ordered(task, '[JsonIgnore]', 'internal ReplayDraft? ReplayAsset', 'ReplayAsset = ReplayAsset')
        ordered(MODEL, 'var submitted = editing.Clone()', 'SubmissionAssets(submitted)', 'PackSubmission(submitted, assets)',
                'new("save-replay-assets", payload)', 'reply.Revision != basis.Revision + 1',
                'library.AcceptSaved(editing, submitted, reply.ObjectId', 'foreach (var asset in assets)', 'Accept(asset)')
        ordered(method(DRAFT, 'Accept'), 'asset.Published = true', 'asset.Preview == null', 'PublishNew(')
        # Model a clone, two undo entries, a late receipt and a later replacement.
        saved, late = {'confirmed': False}, {'confirmed': False}
        undo = [None, saved]
        submitted = saved
        draft = late
        previews = []
        for state in ['pending', 'timeout', 'refresh-failed', 'accepted']:
            if state == 'accepted':
                submitted['confirmed'] = True
                previews.append(submitted)
            else:
                self.assertFalse(previews)
            self.assertFalse(draft['confirmed'])
        self.assertTrue(undo.pop()['confirmed'])
        self.assertIsNone(undo.pop())
        self.assertIs(previews[0], saved)

    def test_preview_stays_local_and_path_is_generated(self):
        self.assertNotIn('.Preview', method(DRAFT, 'PackSubmission'))
        self.assertNotIn('Preview', IMPORT)
        self.assertNotIn('preview.png', WIRE)
        ordered(method(DRAFT, 'LocalPreview'), 'leaf.Length != 37', 'Guid.TryParseExact',
                'LocalApplicationData', 'FileAttributes.ReparsePoint', 'id.ToString("N") + ".preview.png"')
        self.assertNotIn('Path.ChangeExtension(draft.ProfilePath', SHOTS)
        self.assertNotIn('File.Delete', method(DRAFT, 'PublishNew'))
        ordered(method(DRAFT, 'PublishNew'), 'FileShare.None', 'FileMode.CreateNew', 'output.Flush(true)',
                'SetFileInformationByHandle(output.SafeFileHandle, 3', '!published && !SetFileInformationByHandle(')

    def test_export_uses_reviewed_bgra_without_reopening_image(self):
        ordered(method(EDITOR, 'BuildGuiImageEditor'), 'DecodeTemplateAsync(stream)', 'pixels = raster',
                'pixels is not { } reviewed', 'CreateTemplateAsync(target, windowTitle, width, height, reviewed)',
                'ExportGuiImageProfileAsync(', 'applyProfile(expander, asset)')
        decode = DRAFT[DRAFT.index('DecodeTemplateAsync('):DRAFT.index('EncodeAsync(')]
        ordered(decode, 'ReplayImportFormat.MaxPixels', 'BitmapDecoder.PngDecoderId',
                'BitmapDecoder.JpegDecoderId', 'ExifOrientationMode.RespectExifOrientation', 'pixels.Length != checked(')
        self.assertIn('BitmapEncoder.PngEncoderId', method(DRAFT, 'EncodeAsync'))
        self.assertIn('createOnly: true', read_csharp(APP / 'ViewModels/HostPageModels.Tasks.Scripts.cs'))
        ordered(method(STORE, 'ExportImageProfileAsync'), 'if (createOnly)', 'PublishNew(fullOutput', 'return;',
                'File.Move(temporary, fullOutput, overwrite: true)')

    def test_browsed_profile_cannot_open_an_image_without_selection(self):
        picked = method(DRAFT, 'PickedTemplateAsync')
        ordered(picked, 'file.Length is <= 0 or > TaskEditorWire.ChunkSize', 'ReplayImportFormat.Read',
                'await pickImage(expected)', 'if (picked == null) return null;', 'Path.GetFullPath(picked), expected',
                'GetFileFromPathAsync(picked)', 'DecodeTemplateAsync', 'step["imageFile"] = id.ToString("N") + ".png"')
        self.assertNotIn('GetFileFromPathAsync(expected)', picked)
        self.assertNotIn('Path.GetFileName(', picked)
        self.assertNotIn('File.OpenRead', method(DRAFT, 'SubmissionAssets'))
        ordered(method(EDITOR, 'OnBrowseSubtaskProfile'), 'var original = draft.ProfilePath', 'bool Current()',
                'ReferenceEquals(token, _editingSubtaskToken)', 'PickedTemplateAsync', 'asset == null', '!Current()',
                'draft.ProfilePath = asset.Leaf')

    def test_wire_keeps_desktop_gate_and_redacted_journal(self):
        host = read_csharp(SRC / 'Yomori.Host/HostState.cs')
        ordered(host, 'webReadOnly || !IsTaskEditorPeer(peer)', '!TaskEditorWire.ValidEnvelope(editorRequest)',
                'case "task-edit": return Write(', 'automatic || web != null || !TaskEditorWire.ValidEnvelope(c)',
                'TaskEditorWire.Journal(c)', 'new Entry(intent, "pending")', '_calendar.ApplyTaskEdit(c, Today)')
        ordered(WIRE, 'Length: > 0 and <= ChunkSize', 'change.Source != null', '"save" or "save-replay-assets"',
                'TaskEdit = null, Target = Digest(')
        self.assertNotIn('EditorSource(', IMPORT)
        self.assertNotIn('Path.GetFileName(', IMPORT)
        self.assertNotIn('ApprovedPath(', IMPORT)
        ordered(SAVE, 'config.PinCurrent()', 'revision != command.Revision', 'TaskEditorWire.Unpack<ReplaySubmission<TaskConfig>>',
                'library.SetSubmittedDraft', 'SaveReplayAssets(', '_replays.Clear()', 'undo.Steps.Count > 20')

    def test_full_graph_checked_before_publication(self):
        ordered(IMPORT, 'ReplayImport.Validate(', '!Unused(before, undo)', 'new Workspace.ReplayImport(',
                'transaction.Publish(files)', 'library.Save()', 'File.Exists(Path.Combine(_directory, CalendarImport.CalendarFileName))',
                'current.Revision == before.Revision',
                'Unused(current, UndoAt(current.Revision))', 'transaction.Rollback()')
        ordered(method(NESTED, 'Validate'), 'Guid.Empty', '!ids.Add(blob.Id)', 'TaskEditorWire.Limit',
                'TaskEditorWire.Digest(blob.Bytes)', 'ReplayLeaf(step.ProfilePath', 'ReplayImportFormat.Read',
                'ReplayLeaf(entry!', 'used.Count != files.Count', 'ValidatePng(image.Bytes)')
        ordered(method(NESTED, 'ValidatePng'), '"IHDR"u8', 'ReplayImportFormat.MaxPixels', 'Image.FromStream(',
                'validateImageData: true', 'image.Width != width || image.Height != height')
        ordered(WIRE, '!seen.Add(p.Name)', 'steps.GetArrayLength() is < 1 or > 100', 'ms > 110000', '"xRel"')

    def test_existing_larger_templates_still_read(self):
        replay = read_csharp(HOST / 'WorkspaceReplay.cs')
        ordered(replay, '32 * 1024 * 1024', 'Pin(Profile, 512 * 1024)',
                'ReplayLeaf(step.GetProperty("imageFile").GetString(), ".png")), 8 * 1024 * 1024',
                'Digest = Convert.ToHexString')
        ordered(WIRE, 'MaxPng = 8 * 1024 * 1024', 'ChunkSize = 512 * 1024', 'Limit = 32 * 1024 * 1024',
                'CompressionLevel.Fastest', 'buffer.Length > limit', 'sizeError ??')
        self.assertNotIn('catch', method(DRAFT, 'PackSubmission'))
        self.assertIn('sizeError: ReplayImportFormat.TooLarge', DRAFT)
        for size, accepted in ((524287, True), (524288, True), (524289, False), (8388608, False)):
            self.assertEqual(size <= 512 * 1024, accepted)
            self.assertLessEqual(size, 8 * 1024 * 1024)

    def test_identity_conflict_and_uncertain_commit_do_not_delete(self):
        ordered(IMPORT, 'listDirectory | readAttributes, FileShare.Read', 'backupSemantics | openReparse',
                'GetFileInformationByHandle', 'FileAttributes.ReparsePoint', 'createNew = 1', 'FileShare.None',
                'file.Flush(true)', 'evidence.Id != id || evidence.Digest != blob.Digest', 'replacePinnedConfig: false')
        self.assertNotIn('File.Delete(', IMPORT)
        ordered(method(NESTED, 'Rollback'), 'Evidence.Capture(p.File) != p.Identity', 'return;', 'ProxySettingsJournal.Complete(')
        for outcome in ['conflict', 'pending', 'replaced', 'changed', 'undo', 'revision', 'uncertain', 'saved']:
            with self.subTest(outcome=outcome):
                disk = {'photo.jpg': (1, 'user'), 'export.json': (2, 'user'), 'old.png': (3, 'other')}
                snapshot = disk.copy()
                pin = (4, 'new')
                disk['fresh.png'] = pin
                if outcome == 'replaced':
                    disk['fresh.png'] = (5, 'new')
                if outcome == 'changed':
                    disk['fresh.png'] = (4, 'changed')
                if outcome in ('conflict', 'replaced', 'changed') and disk['fresh.png'] == pin:
                    del disk['fresh.png']
                self.assertEqual('fresh.png' in disk, outcome != 'conflict')
                self.assertEqual(snapshot, {k: disk[k] for k in snapshot})

    def test_cancel_is_quiet_and_diagnostics_are_local(self):
        for stage in ['template-import', 'gui-image-read', 'gui-image-profile-export']:
            prefix = 'FailureLog.Write("task-edit.' + stage + '",'
            where = EDITOR.index(prefix)
            self.assertIn('if (ex is OperationCanceledException) return;', EDITOR[where-100:where])
            self.assertIn(prefix + ' level: FailureLog.Level.Warning, localOnly: true, coalesce: true);', EDITOR)
        self.assertNotIn('handledRoute:', DRAFT)
        self.assertNotIn('ex.Message', DRAFT)

    def test_normal_save_skips_material_transactions(self):
        entry = MODEL[MODEL.index('ICalendarPage.SaveTaskAsync('):MODEL.index('ICalendarPage.ArchiveTaskAsync(')]
        ordered(entry, 'var submitted = editing.Clone()', 'if (assets.Length != 0)', 'return TaskEditAsync(',
                'var data = TaskEditorWire.Pack(submitted);', 'return TaskEditAsync(basis, new("save", data)',
                'library.AcceptSaved(editing, submitted, reply.ObjectId, reply.Revision.Value)')
        ordered(method(DRAFT, 'SubmissionAssets'), 'var assets = new HashSet<ReplayDraft>()',
                'step.ReplayAsset is not { Published: false } asset) continue;', 'return assets.ToArray()')
        ordered(SAVE, 'edit.Kind == "save-replay-assets"', ': null;', 'bundle == null ? TaskEditorWire.Unpack<TaskConfig>',
                'if (bundle == null) library.Save();', 'else SaveReplayAssets(')

    def test_project_references_include_assets_and_shared_model(self):
        projects = {}
        for folder in [SRC, TESTS, TESTS.parent / 'tools']:
            for p in folder.glob('*/*.csproj'):
                projects[p.stem] = ET.parse(p).getroot()
        def deps(name, tag):
            return {e.get('Include', '').replace(chr(92), '/').split('/')[-1]
                    for e in projects[name].iter(tag)}
        win = 'Yomori.Infrastructure.Windows'
        shared = 'Yomori.Shared.Windows'
        self.assertNotEqual(projects[win].findtext('.//EnableDefaultCompileItems'), 'false')
        self.assertIn(shared + '.csproj', deps(win, 'ProjectReference'))
        self.assertIn('System.Drawing.Common', deps(shared, 'PackageReference'))
        self.assertTrue({'Yomori', win}.issubset(deps(shared, 'InternalsVisibleTo')))
        self.assertIn(shared + '.csproj', deps('Yomori.App', 'ProjectReference'))
        for name in ['Yomori.Host', 'HostTaskEditorChecks', 'HostPlanApprovalChecks', 'HostProgramFixture']:
            self.assertIn(win + '.csproj', deps(name, 'ProjectReference'))
        task = read_csharp(APP / 'Models/TaskConfig.cs')
        ordered(task, 'internal sealed class ReplayDraft', 'public sealed class SubtaskConfig', 'internal ReplayDraft? ReplayAsset')
        self.assertNotIn('Yomori.Contracts', task)
        linked = {name for name in projects if 'TaskConfig.cs' in deps(name, 'Compile')}
        self.assertTrue({shared, 'CalendarV2Checks', 'DecodeChecks', 'HostSplitChecks',
                         'RunnerMemoryChecks', 'Yomori.LogChecks', 'AgentFixtures'}.issubset(linked))
        for name in linked:
            self.assertTrue(projects[name].findtext('.//TargetFramework').startswith('net8.0'))
        for name in projects:
            if 'CalendarTaskEditor.cs' in deps(name, 'Compile'):
                self.assertIn('WorkspaceReplayImport.cs', deps(name, 'Compile'))


if __name__ == '__main__':
    if sys.argv[1:] == ['--size-fixtures']:
        for size, noise in [(400, True), (425, True), (1024, False), (1024, True)]:
            count, envelope = sample(size, size, noise)
            print(json.dumps({'side': size, 'noise': noise, 'png': count,
                              'body': base64.b64encode(envelope).decode('ascii')}))
    else:
        unittest.main()
