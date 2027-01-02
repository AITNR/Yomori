"""Offline source contracts. Counterexamples mutate strings in memory, never the checkout."""
from pathlib import Path
import re
import unittest


TESTS = Path(__file__).resolve().parents[1]
SRC = TESTS.parent / 'src'


def read(path):
    return path.read_text(encoding='utf-8-sig')


def ordered(text, *tokens):
    start = 0
    for token in tokens:
        offset = text.find(token, start)
        if offset < 0:
            raise AssertionError(f'Missing or misplaced: {token}')
        start = offset + len(token)


class SourcePreview(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.ui = read(SRC / 'Yomori.App/HostMigrationDialog.cs')
        cls.driver = read(TESTS / 'check_workspace_ui.ps1')

    def check_dialog(self, ui):
        ui = re.sub(r'//[^\n]*', '', ui)
        ordered(ui, 'if (result.State == "choose") return await ChooseAsync(root, result);',
                'ChooseAsync(XamlRoot root, MigrationResult result)', 'var sources = result.Sources ?? [];',
                'bool multiple = sources.Length > 1;', 'while (true)',
                'multiple ? "查看来源差异" : "确认并准备切换"', 'dialog.IsPrimaryButtonEnabled = false;',
                'int checkedIndex = -1;', 'if (!multiple)', 'checkedIndex = i;',
                'dialog.IsPrimaryButtonEnabled = source.Selectable;', 'continue;', 'int index = i;',
                'IsEnabled = source.Selectable', 'SetAutomationId(option, $"MigrationSource{index + 1}")',
                'SetName(option, source.Location)', 'option.Checked +=', 'checkedIndex = index;',
                'var action = await DialogHelper.ShowAsync(dialog);',
                'if (action == ContentDialogResult.Secondary) return ("folder", null);',
                'int selected = checkedIndex;',
                'if (action != ContentDialogResult.Primary || selected < 0 || !sources[selected].Selectable) return ("cancel", null);',
                'if (multiple)', 'var confirmation = await PreviewAsync(root, sources, selected);',
                'if (confirmation == ContentDialogResult.Secondary) continue;',
                'if (confirmation != ContentDialogResult.Primary) return ("cancel", null);',
                'return ("select", sources[selected].Choice);')
        self.assertEqual(ui.count('"select"'), 1)
        self.assertEqual(ui.count('.Choice'), 1)
        self.assertNotRegex(ui, r'\.(Preview|Target)\b|MigrationRequest|InvokeAsync|\b(File|Directory|LocalPipe|Process)\.')
        ordered(ui, 'PreviewAsync(XamlRoot root, MigrationSource[] sources, int selected)',
                'var main = sources[selected];', '主来源 · {main.Location}',
                '只接入来源 {selected + 1}。其余 {sources.Length - 1} 份原件保留在原处，不合并、不覆盖。',
                '只对照摘要', '无法判断完整内容是否一致', '数量相同也可能是不同记录', '通道名已脱敏，可能重名',
                '下一计划只对照时刻', 'Describe(main,', 'for (int i = 0; i < sources.Length; i++)',
                'if (i == selected) continue;', 'var other = sources[i];',
                'Describe(other, $"保留原件 {i + 1} · {other.Location}", main)', 'Paragraph(Reminder)',
                'dialog.Title = "核对来源差异"', 'dialog.PrimaryButtonText = "确认并准备切换"',
                'dialog.SecondaryButtonText = "返回重选"', 'dialog.CloseButtonText = "取消"',
                'return DialogHelper.ShowAsync(dialog);')
        self.assertNotRegex(ui, r'\.Distinct\(|\.GroupBy\(|\.Where\(|\.Except\(')
        ordered(ui, 'main == other ? "数量相同"', '主来源多 {main - other}', '主来源少 {other - main}',
                'source.LastUsed.LocalDateTime', '此来源不可选', '!source.Selectable && source.Next == "无"',
                '均未知', 'else if (main == null)', 'main.Channels.SequenceEqual(source.Channels, StringComparer.Ordinal)',
                'string.Join("、", source.Channels)', 'main.Next == source.Next', '{main.Next} / 原件 {source.Next}',
                'Paragraph(source.Details)')
        for label, field in [('任务', 'Tasks'), ('脱敏通道', 'Channels.Length'), ('已有认领', 'Claims'), ('未决', 'Pending')]:
            ordered(ui, f'Counts("{label}", main.{field}, source.{field},')

    def check_probe(self, script):
        probe = script.partition("if ($Mode -in @('preview','review')) {")[2].partition("} elseif ($Mode -eq 'revert') {")[0]
        ordered(probe, "'eligibility.json'", '$fixture.head -cne $env:GITHUB_SHA', '$fixture.run -ne [long]$env:GITHUB_RUN_ID',
                "$fixture.role -cnotin 'previous','upgrade-source','none'", "$multiple = $root -ne $installed -or $fixture.role -cne 'none'",
                "'%USERPROFILE%'", "$location = '原程序 · ' + $location", "if ($Mode -eq 'preview')", "Wait-Control '找回原数据'",
                'Check-Desktop', 'if ($multiple)', "Wait-Control '查看来源差异' 'Button' -DisabledOK", '[ControlType]::RadioButton',
                '$_.Current.ProcessId -eq $Frontend', "-cmatch '^MigrationSource[1-9][0-9]*$'",
                '[string]::Equals($_.Current.Name, $location, [StringComparison]::Ordinal)',
                'if ($radios.Count -lt 2 -or $source.Count -ne 1 -or !$source[0].Current.IsEnabled) { throw',
                '$retained = @(', '$selection = $source[0].GetCurrentPattern', '$selection.Select()',
                'if (!$selection.Current.IsSelected) { throw', "Invoke-Control '查看来源差异'", 'if ($multiple)',
                "Wait-Control '核对来源差异'", "Wait-Control ('主来源 · ' + $location) 'Text'", "Wait-Control '返回重选' 'Button'",
                "Wait-Control '取消' 'Button'", "$lines -cnotcontains '任务 0 项，已有认领 1 条，未决 0 条'",
                r"$lines -cmatch '^已有认领\s+主来源 1 条 / 原件 [0-9]+ 条'", "-cmatch '^保留原件 [1-9][0-9]* · .+'", 'if (!$others.Count) { throw',
                'if ($others.Count -ne $radios.Count - 1) { throw', 'if ($others -cnotcontains $label) { throw',
                '只接入来源 $number。其余 $($others.Count) 份原件保留在原处，不合并、不覆盖。',
                "else { $null = Wait-Control $location 'Text' }", "Wait-Control '确认并准备切换' 'Button'",
                "if ($Mode -eq 'review')", "Invoke-Control '确认并准备切换'", "Wait-Control '核对接回的数据'",
                "Wait-Control '任务 0 项，已有认领 1 条，未决 0 条'", "Wait-Control '确认并保持暂停' 'Button'")
        self.assertEqual(probe.count("Invoke-Control '确认并准备切换'"), 1)
        self.assertNotRegex(probe, r'\$radios\[|Select-Object -First|if \(\$radios.Count\)|\.Name.StartsWith|\bcatch\b')

    def test_selection_and_summary(self):
        self.check_dialog(self.ui)

    def test_host_ticket_and_other_states(self):
        ordered(read(SRC / 'Yomori.App/HostMigration.cs'), 'ResolveAsync(', 'await HostMigrationDialog.AskAsync(root, result)',
                'decision.Action == "cancel"', 'decision.Action == "folder"', 'decision.Action, folder, decision.Choice,',
                'decision.Action == "inspect" ? null : result.Preview')
        ordered(read(SRC / 'Yomori.Host/HostMigrationDiscovery.cs'), '[], 0, 0, 0, "无",', 'false);',
                'Mask(channel.Name)', '"无已排定时刻"', 'channels.Select(c => Channel(c, id))')
        ordered(read(SRC / 'Yomori.Host/HostMigrationTransaction.cs'), 'scan = Discover(manual);',
                'request.Preview != scan.Preview', 's.View.Choice == request.Choice && s.View.Selectable',
                'selected == null || selected.Empty', 'current.Preview != request.Preview')
        ordered(self.ui, 'case "rollback-preview":', 'case "rollback-prepared":', '"rollback-release" : "rollback-prepare"',
                '"rollback-verify"', 'case "review":', 'case "recover":', '"accept" : "continue"', 'result.CanRevert', '"revert"')

    def test_driver_separates_preview_from_commit(self):
        self.check_probe(self.driver)
        ordered(read(TESTS / 'check_workspace_ui.py'), "probe(ui, workspace, 'preview')", 'unbound()',
                "probe(ui, workspace, 'review')", 'check_review(data, binding)', "probe(reopened, target, 'revert')", 'check_reverted(')

    def test_probe_patterns_match_displayed_rows(self):
        # Exercise the patterns in the driver, independently of the spelling checks above.
        probe = self.driver.split("if ($Mode -in @('preview','review')) {")[1].split("} elseif ($Mode -eq 'revert') {")[0]
        option, claim, retained = map(re.compile, re.findall(r"-cmatch '([^']+)'", probe))
        self.assertTrue(option.fullmatch('MigrationSource12'))
        self.assertFalse(option.fullmatch('MigrationSource0'))
        self.assertFalse(option.fullmatch('OtherRadio12'))
        self.assertTrue(claim.search('已有认领    主来源 1 条 / 原件 0 条（主来源多 1 条）'))
        self.assertTrue(claim.search('已有认领    主来源 1 条 / 原件 1 条（数量相同）'))
        self.assertFalse(claim.search('已有认领    主来源 11 条 / 原件 0 条'))
        self.assertFalse(claim.search('任务 0 项，已有认领 1 条，未决 0 条'))
        self.assertTrue(retained.fullmatch('保留原件 2 · 原程序 · 示例 目录'))
        self.assertFalse(retained.fullmatch('主来源 · 原程序 · 示例 目录'))
        self.assertFalse(retained.fullmatch('保留原件 2 · '))

    def reject_mutations(self, check, source, changes):
        for old, new in changes:
            with self.subTest(unexpected=new):
                self.assertIn(old, source)
                with self.assertRaises(AssertionError):
                    check(source.replace(old, new, 1))

    def test_reject_unsafe_selection_or_misleading_comparison(self):
        self.reject_mutations(self.check_dialog, self.ui, [
            ('if (multiple)', 'if (false)'), ('!sources[selected].Selectable', 'false'),
            ('var confirmation = await', 'return ("select", sources[0].Choice); var confirmation = await'),
            ('Secondary) continue;', 'Secondary) break;'), ('confirmation !=', 'confirmation =='),
            ('sources[selected].Choice', 'sources[0].Choice'), ('if (i == selected)', 'if (!sources[i].Selectable)'),
            ('other.Location', 'other.Choice'), ('main.Claims, source.Claims', 'main.Claims, main.Claims'),
            ('数量相同"', '内容相同"'), ('均未知', '均为零'), ('main.Next == source.Next', 'true'),
            ('main.Channels.SequenceEqual(source.Channels, StringComparer.Ordinal)', 'main.Channels.Length == source.Channels.Length'),
            ('var main = sources[selected];', 'File.WriteAllText(path, data); var main = sources[selected];'),
        ])

    def test_reject_first_radio_prefix_missing_or_wrong_preview(self):
        self.reject_mutations(self.check_probe, self.driver, [
            ("$root -ne $installed -or $fixture.role -cne 'none'", '$radios.Count -gt 0'),
            ('[string]::Equals($_.Current.Name, $location, [StringComparison]::Ordinal)', '$_.Current.Name.StartsWith($location)'),
            ('$source.Count -ne 1', '$source.Count -eq 0'), ('!$source[0].Current.IsEnabled', '$false'),
            ('$source[0].GetCurrentPattern', '$radios[0].GetCurrentPattern'),
            ("Invoke-Control '查看来源差异'", "Invoke-Control '确认并准备切换'"),
            ("Wait-Control '核对来源差异'", '0'), ("'主来源 · ' + $location", "'主来源 · 错误目录'"),
            ("$lines -cnotcontains", "$lines -contains"), ("^已有认领", "^错误摘要"),
            ('if (!$others.Count)', 'if ($false)'), ('$others -cnotcontains $label', '$false'),
            ("if ($Mode -eq 'review')", 'if ($true)'),
        ])


if __name__ == '__main__':
    unittest.main()
