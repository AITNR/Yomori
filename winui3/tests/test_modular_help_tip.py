"""Offline HelpTip source/XAML contracts. Actual popup latency needs WinUI acceptance."""
from collections import Counter
from pathlib import Path
import unittest
import xml.etree.ElementTree as ET

if __package__:
    from ._csharp_checks import method, read_csharp
else:
    from _csharp_checks import method, read_csharp

VIEWS = Path(__file__).resolve().parents[1] / "src/Yomori.App/Views"
CODE = read_csharp(VIEWS / "Controls/HelpTip.xaml.cs")
BUTTON = ET.parse(VIEWS / "Controls/HelpTip.xaml").find("{*}Button")


class HelpTipChecks(unittest.TestCase):
    def test_only_settings_uses_hover_and_all_tips_have_content(self):
        counts = Counter()
        for page in VIEWS.rglob("*.xaml"):
            for tip in ET.parse(page).iterfind(".//{*}HelpTip"):
                counts[page.name] += 1
                expected = "true" if page.name == "SettingsPage.xaml" else "false"
                self.assertEqual(tip.get("ShowOnHover", "false").lower(), expected, page)
                for field in ("Title", "Body"):
                    self.assertTrue(tip.get(field, "").strip(), (page, field))
        self.assertEqual(counts, {"SettingsPage.xaml": 41, "ChannelsPage.xaml": 5,
                                  "DailyOrchestrationPage.xaml": 1, "HomePage.xaml": 3,
                                  "LogsPage.xaml": 1, "StatsPage.xaml": 1, "TasksPage.xaml": 5})

    def test_skydive_shares_the_developer_card_and_keeps_its_help_inline(self):
        page = ET.parse(VIEWS / "SettingsPage.xaml")
        section = page.find(".//{*}StackPanel[@Tag='developer']")
        card, = section.findall("{*}Border")
        row, divider, diagnostics = list(card.find("{*}StackPanel"))[:3]
        self.assertEqual(divider.get("Style"), "{StaticResource YomoriRowDividerStyle}")
        self.assertIsNotNone(diagnostics.find("{*}ToggleSwitch[@Toggled='OnDeveloperModeToggled']"))
        toggle, = page.findall(".//{*}ToggleSwitch[@Toggled='OnSkydiveEnabledToggled']")
        self.assertIs(toggle, row.find("{*}ToggleSwitch"))
        self.assertEqual(toggle.get("IsOn"), "{x:Bind VM.SkySettings.Enabled, Mode=OneWay}")
        label = row.find("{*}StackPanel[@Orientation='Horizontal']")
        tip, = label.findall("{*}HelpTip")
        self.assertEqual(tip.get("Title"), label.find("{*}TextBlock").get("Text"))
        self.assertEqual(tip.get("Title"), toggle.get("AutomationProperties.Name"))
        self.assertIn("关闭将停止共享、麦克风和控制", tip.get("Body"))
        self.assertNotIn(tip.get("Body"), [node.get("Text") for node in section.iterfind(".//{*}TextBlock")])

    def test_manual_preview_has_a_non_hit_test_owner_and_restores_click_mode(self):
        self.assertEqual(BUTTON.get("ToolTipService.ToolTip"), "点击查看说明")
        self.assertIsNotNone(BUTTON.find("{*}Button.Flyout/{*}Flyout"))
        self.assertEqual(BUTTON.find("{*}TextBlock").get("{http://schemas.microsoft.com/winfx/2006/xaml}Name"),
                         "PreviewOwner")
        self.assertIn("if (value == ShowOnHover) return;", CODE)
        self.assertIn("ToolTipService.SetToolTip(TriggerButton, null)", CODE)
        self.assertNotIn("ToolTipService.SetToolTip(TriggerButton, _tip)", CODE)
        self.assertIn("PreviewOwner.IsHitTestVisible = false", CODE)
        self.assertIn("PlacementTarget = TriggerButton", CODE)
        self.assertIn("ToolTipService.SetToolTip(PreviewOwner, _tip)", CODE)
        restore = CODE[CODE.index("TriggerButton.Click -= OnActivateHelp"):]
        self.assertIn("ToolTipService.SetToolTip(PreviewOwner, null)", restore)
        self.assertIn('ToolTipService.SetToolTip(TriggerButton, "点击查看说明")', restore)
        self.assertIn("TriggerButton.Flyout = _details", restore)

    def test_only_current_mouse_entry_can_open_once(self):
        self.assertEqual(BUTTON.get("PointerEntered"), "OnPointerEntered")
        self.assertIsNone(BUTTON.get("PointerMoved"))
        enter = method(CODE, "OnPointerEntered")
        for guard in ("_tip is null", "PointerDeviceType.Mouse", "_previewTimer is not null", "_tip.IsOpen"):
            self.assertLess(enter.index(guard), enter.index("DispatcherQueue.CreateTimer()"))
        self.assertIn("_previewTimer.Interval = TimeSpan.FromMilliseconds(250)", enter)
        self.assertIn("_previewTimer.IsRepeating = false", enter)
        self.assertLess(enter.index("Tick += OnPreviewTick"), enter.index("_previewTimer.Start()"))
        tick = method(CODE, "OnPreviewTick")
        self.assertTrue(tick.startswith("if (!ReferenceEquals(timer, _previewTimer)) return;"))
        for guard in ("_details.IsOpen", "!TriggerButton.IsLoaded", "!TriggerButton.IsPointerOver",
                      "TriggerButton.XamlRoot", "Visibility.Visible", "IsNullOrWhiteSpace(Title)",
                      "IsNullOrWhiteSpace(Body)"):
            self.assertLess(tick.index(guard), tick.index("tip.IsOpen = true"))
        self.assertIn('FailureLog.Write("help-tip.open-preview", error', tick)

    def test_exit_cancel_collapse_and_unload_release_pending_or_open_preview(self):
        self.assertEqual(BUTTON.get("PointerExited"), "OnPointerExited")
        self.assertIn("PointerCanceledEvent", method(CODE, "HelpTip"))
        self.assertIn("OnPointerExited(sender, e)", method(CODE, "HelpTip"))
        for callback in ("OnPointerExited", "OnHelpUnloaded", "OnPreviewVisibilityChanged"):
            self.assertIn("ClosePreview();", method(CODE, callback))
        self.assertIn("VisualTreeHelper.GetParent(node)", method(CODE, "OnPointerEntered"))
        self.assertIn("RegisterPropertyChangedCallback(VisibilityProperty, OnPreviewVisibilityChanged)", CODE)
        self.assertIn("Visibility.Collapsed", method(CODE, "OnPreviewVisibilityChanged"))
        close = method(CODE, "ClosePreview")
        self.assertLess(close.index("_previewTimer = null"), close.index("timer.Stop()"))
        self.assertIn("timer.Tick -= OnPreviewTick", close)
        self.assertIn("UnregisterPropertyChangedCallback(VisibilityProperty, token)", close)
        self.assertIn("_visibilityWatch.Clear()", close)
        self.assertIn("_tip.IsOpen = false", close)
        for op in ("+=", "-="):
            self.assertEqual(CODE.count(f"Unloaded {op} OnHelpUnloaded"), 1)
            self.assertEqual(CODE.count(f"TriggerButton.Click {op} OnActivateHelp"), 1)

    def test_mouse_does_not_pin_details_keyboard_and_touch_keep_original_flyout(self):
        self.assertIn("PreviewKeyDown += (_, _) => _mouseClick = false", CODE)
        activate = method(CODE, "OnActivateHelp")
        self.assertIn("if (_mouseClick) { _mouseClick = false; return; }", activate)
        self.assertIn("ClosePreview(); _details.ShowAt(TriggerButton);", activate)
        sync = method(CODE, "SyncText")
        for fragment in ('"{Title}\\n{Body}"', "TextWrapping.Wrap", "MaxWidth = 308",
                         "AutomationProperties.SetHelpText", "AutomationProperties.SetName"):
            self.assertIn(fragment, sync)
