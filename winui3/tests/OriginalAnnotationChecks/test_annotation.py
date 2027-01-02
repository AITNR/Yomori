"""T09 offline checks using only source text and in-memory fixtures."""
import math
import ntpath
from pathlib import Path
import sys
import unittest

TESTS = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(TESTS))
try:
    from _csharp_checks import method, read_csharp
finally:
    sys.path.pop(0)

WIN = TESTS.parent
APP = WIN / 'src/Yomori.App'
HOST = WIN / 'src/Yomori.Infrastructure.Windows'
REPLAY = (WIN / 'tools/GuiReplay.ps1').read_text(encoding='utf-8-sig')


def ordered(source, *parts):
    offset = 0
    for part in parts:
        pos = source.find(part, offset)
        if pos < 0:
            raise AssertionError(f'Missing or out of order: {part}')
        offset = pos + len(part)


class AnnotationChecks(unittest.TestCase):
    def test_leaf_examples_without_assuming_what_the_editor_exports(self):
        # Synthetic names only. File import and draft cleanup are separate workstreams.
        for name, ext, accepted in [(r'C:\app\gui_profiles\mark.json', '.json', False),
                                    (r'C:\ws\scripts\item.json', '.json', False), ('item.json', '.json', True),
                                    (r'..\art\tile.png', '.png', False), ('tile.jpg', '.png', False),
                                    ('tile.png', '.png', True)]:
            with self.subTest(name=name):
                self.assertEqual(ntpath.basename(name) == name and name.endswith(ext), accepted)

    def test_undo_does_not_prove_an_asset_is_unreferenced(self):
        created = {'auto.json', 'auto.preview.png'}
        for saved, history, removable in [(True, False, set()), (False, True, set()), (False, False, created)]:
            # The draft no longer refers to the pair. Other owners can still need it.
            remaining = ({'auto.json'} if saved else set()) | ({'auto.json'} if history else set())
            self.assertEqual(set() if 'auto.json' in remaining else created, removable)

    def test_reopened_window_is_selected_again_in_the_current_process(self):
        capture = read_csharp(APP / 'Services/SubtaskWindowCapture.cs')
        ordered(method(capture, 'PickAndCaptureAsync'), 'var target = FindTarget(',
                'frame.ContentSize.Width != size.Width', 'FindTarget(title, size, correlation) != target')
        ordered(method(capture, 'FindTarget'), 'string.Equals(text.ToString(), title,', 'matches.Count != 1')
        ordered(REPLAY, '$launcher.StartTime.ToUniversalTime().Ticks -ne $WorkspaceStarted',
                '$launcher.SessionId -ne $owner.SessionId', 'function Find-Window',
                '$w.Current.ProcessId -ne $WorkspaceProcess', '$w.Current.Name.IndexOf($titleContains,',
                'if ($null -ne $matched) { throw', '$window = Find-Window $title $proc')
        # Given visible windows, identical executable and nonzero HWND. Exact title becomes a substring.
        def unique_title(windows):
            found = [title for pid, title in windows if pid == 2 and 'Editor' in title]
            return found[0] if len(found) == 1 else None

        old, new, other = (1, 'Editor'), (2, 'Editor'), (2, 'Editor Settings')
        self.assertEqual(unique_title([old, new]), 'Editor')
        self.assertIsNone(unique_title([old, new, other]))
        self.assertEqual(unique_title([old, other]), 'Editor Settings')

    def test_channel_dispatch_checks_current_generation_and_pinned_profile(self):
        environment = method(read_csharp(APP / 'Views/TaskWorkspacePage.Library.cs'), 'ChooseEnvironmentAsync')
        ordered(environment, '_form.EditingLibraryGroup', 'return;', '_form.LibraryEnvironment =')
        calendar = read_csharp(HOST / 'LocalCalendar.cs')
        ordered(calendar, 'ResolvePaths(doc, item, channel)', 'DescribeReplay(item, child, channel)',
                '!_replays.Contains(replay)', 'Fingerprint: replay.Digest')
        dispatch = method(read_csharp(HOST / 'WorkspaceAgent.cs'), 'ExecuteAsync')
        ordered(dispatch, 'var generation = work.Generation!',
                'if (Check(work.Channel) != generation) return new("failed"', '!CanReplay(generation)',
                'new Workspace.ReplayFiles(', 'if (files.Digest != child.Fingerprint) return new("failed"',
                'ProfilePath = files.Profile', 'WorkspaceReplayDigest = files.Digest')

    def test_offset_scale_and_resize_after_initial_probe(self):
        capture = read_csharp(APP / 'Services/SubtaskWindowCapture.cs')
        ordered(capture, 'CaptureBounds.Left - WindowBounds.Left + x * CaptureBounds.Width',
                'CaptureBounds.Top - WindowBounds.Top + y * CaptureBounds.Height')
        ordered(read_csharp(WIN / 'tools/GuiLocatorMath.cs'), 'windowX + windowWidth * Clamp01(xRel)',
                'windowY + windowHeight * Clamp01(yRel)')
        block = REPLAY.split("if ($Mode -eq 'annotated') {")[1].split("if ($Mode -eq 'template') {")[0]
        ordered(REPLAY, 'function Assert-AnnotatedAspect', 'if ($drift -gt 0.02)', 'if ($WorkspaceProcess) { throw')
        ordered(block, 'Assert-AnnotatedAspect $probe', 'foreach ($step', 'Start-Sleep',
                '$geometry = Get-ImageGeometry $useWindowRect', '$rect = $geometry.Bounds',
                'Assert-AnnotatedAspect $rect $markedW $markedH', '::TryResolveAnnotated(',
                'Invoke-ImageClick $geometry', '::Floor($x)')
        # 1024x512 outer rect, cropped 1008x504 frame, then 150% on a negative-origin monitor.
        x, y = (8 + .25 * 1008) / 1024, (0 + .75 * 504) / 512

        def project(left, top, width, height):
            if abs((width / height) / (1024 / 512) - 1) > .02:
                return None
            return math.floor(left + x * width), math.floor(top + y * height)

        self.assertEqual(project(100, 50, 1024, 512), (360, 428))
        self.assertEqual(project(-1600, -100, 1536, 768), (-1210, 467))
        self.assertIsNone(project(-1600, -100, 1280, 768))

    def test_template_center_after_move_can_miss_inside_same_window(self):
        block = REPLAY.split("if ($Mode -eq 'template') {")[1].split('foreach ($act')[0]
        ordered(block, '$geometry = Get-ImageGeometry $false', '$rect = $geometry.Bounds',
                '$desktop = $geometry.Desktop', 'CopyFromScreen(', '::TryMatchBounds(', 'if (-not $found)',
                'exit 3', '$clickX = $sx + $mx + [int][Math]::Floor($mw / 2)', 'Invoke-ImageClick $geometry')
        old_center = 100 + 200 + 40 // 2
        moved_origin = 180
        self.assertTrue(moved_origin <= old_center < moved_origin + 800)
        self.assertFalse(moved_origin + 200 <= old_center < moved_origin + 240)

    def test_geometry_and_target_checked_before_both_inputs(self):
        guards = REPLAY.split('function Get-ImageGeometry')[1].split('function Get-AnnotatedBounds')[0]
        ordered(guards, 'Find-Window $title $proc', 'NativeWindowHandle -ne $targetHwnd',
                'ProcessId -ne $imageOwnerPid', '::Compare($current, $window)', 'Assert-WorkspaceTarget',
                '::GetDpiForWindow($targetHwnd)', 'Get-AnnotatedBounds $current $targetHwnd $useWindowRect',
                '::VirtualScreen', '$dpi -eq 0', '::PidOf($targetHwnd) -ne $imageOwnerPid',
                '::GetForegroundWindow() -ne $targetHwnd', 'function Assert-ClickPoint',
                'Get-ImageGeometry $expected.UseWindowRect', '-not $now.Bounds.Equals($expected.Bounds)',
                '$now.Dpi -ne $expected.Dpi', '-not $now.Desktop.Equals($expected.Desktop)',
                '-not $now.Desktop.Contains($x, $y)', '$x -ge $now.Bounds.Right', '$y -ge $now.Bounds.Bottom',
                '::RootAt($x, $y) -ne $targetHwnd', 'throw', 'function Invoke-ImageClick',
                'Assert-ClickPoint $geometry $x $y', '::MoveCursor(', 'Start-Sleep',
                'Assert-ClickPoint $geometry $x $y', '::CursorAt(', 'throw', 'try {', '::LEFTDOWN',
                'finally {', '::LEFTUP')
        ordered(REPLAY, 'function Get-AnnotatedBounds', 'if (-not $useWindowRect)',
                '$element.Current.BoundingRectangle', '::GetPhysicalWindowRect($hwnd)')

    def test_change_before_move_or_before_press_cancels_remaining_input(self):
        # A pure event trace. A same-window translation or a DPI-only change can retain the hit owner.
        original = dict(window=11, process=2, started=5, owner=11, foreground=11, unique=True,
                        bounds=(100, 0, 800, 600), dpi=96, desktop=(-800, 0, 2400, 900))

        def trace(before_move, before_down, cursor=True):
            if before_move != original:
                return []
            if before_down != original or not cursor:
                return ['move']
            return ['move', 'down', 'up']

        self.assertEqual(trace(original, original), ['move', 'down', 'up'])
        self.assertEqual(trace(original, original, cursor=False), ['move'])
        for change in (dict(window=12), dict(process=3), dict(started=6), dict(owner=12),
                       dict(foreground=12), dict(unique=False), dict(bounds=(180, 0, 800, 600)),
                       dict(bounds=(100, 0, 1200, 900)), dict(dpi=144), dict(desktop=(0, 0, 1600, 900))):
            with self.subTest(change=change):
                changed = dict(original, **change)
                self.assertEqual(trace(changed, original), [])
                self.assertEqual(trace(original, changed), ['move'])

    def test_workspace_uia_resolves_again_and_rejects_coordinate_fallback(self):
        ordered(REPLAY, 'function Resolve-ByPath', 'Same-Step $window $path[0]', '$matches.Count -ne 1',
                '$cur.Current.ProcessId -ne $WorkspaceProcess', 'function Invoke-Element',
                '$again = Resolve-ByPath $window $path', '::Compare($again, $el)', 'Assert-WorkspaceTarget',
                '::GetForegroundWindow() -ne $targetHwnd', '$pattern.Invoke()', 'foreach ($act in $doc.actions)',
                '$patternUsed = Invoke-Element $el', 'if ($WorkspaceProcess) { throw', 'Click-Point $x $y')


if __name__ == '__main__':
    unittest.main()
