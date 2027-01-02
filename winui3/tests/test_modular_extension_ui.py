"""Offline P12 settings-page extension preflight checks.

These checks inspect source, XAML and Python syntax only. They do not compile
or execute Yomori.
"""

import ast
import re
import unittest
import xml.etree.ElementTree as ET
from pathlib import Path

if __package__:
    from ._csharp_checks import method, read_csharp, statements
else:
    from _csharp_checks import method, read_csharp, statements


WINUI = Path(__file__).resolve().parents[1]
VIEWS = WINUI / "src/Yomori.App/Views"
SETTINGS_XAML = VIEWS / "SettingsPage.xaml"
SETTINGS_CODE = VIEWS / "SettingsPage.xaml.cs"
SETTINGS_NUMERIC = VIEWS / "SettingsPage.NumericInput.cs"
EXTENSIONS = VIEWS / "SettingsPage.Extensions.cs"

X_NS = "http://schemas.microsoft.com/winfx/2006/xaml"
SCAN_GUARD = "if (!IsCurrentLoad(generation) || sequence != _extensionPreflightScanSequence) return;"
UNLOAD_ISSUE = ("SettingsPage.Unloaded must invalidate the load, cancel permission review "
                "and reset extension and RDP state in order")
FORBIDDEN_CARD_WORDS = ("安装", "启用", "应用", "更新", "卸载", "加载", "确认升级", "自动选择")


def compact(text):
    return re.sub(r"\s+", " ", text).strip()


def method_or_issue(code, name, issues):
    try:
        return compact(method(code, name))
    except AssertionError as error:
        issues.append(str(error))
        return ""


def registry_entry_issues(extension, page):
    issues = []
    combined = compact(extension + "\n" + page)
    if len(re.findall(r"\bnew\s+ExtensionCandidateRegistry\s*\(", combined)) != 1:
        issues.append("ExtensionCandidateRegistry must be constructed exactly once in SettingsPage code")
    if len(re.findall(r"\.Scan\s*\(", combined)) != 1:
        issues.append("ExtensionCandidateRegistry.Scan must be called exactly once in SettingsPage code")

    scan = method_or_issue(extension, "ScanExtensionPreflightAsync", issues)
    if "new ExtensionCandidateRegistry(" not in scan:
        issues.append("the sole registry must be constructed inside ScanExtensionPreflightAsync")
    if ".Scan(scanToken)" not in scan:
        issues.append("the sole Scan call must be inside ScanExtensionPreflightAsync")
    if "await Task.Run(" not in scan:
        issues.append("ScanExtensionPreflightAsync must run the scan through Task.Run")

    page_compact = compact(extension)
    for handler, target in (
        ("OnPickExtensionDirectory", "PickExtensionDirectoryAsync"),
        ("OnRescanExtensionPreflight", "RescanExtensionPreflightAsync"),
    ):
        pattern = rf"private void {handler}\([^)]*\) => _ = {target}\(\);"
        if not re.search(pattern, page_compact):
            issues.append(f"{handler} must only delegate to {target}")
    return issues


def read_only_issues(extension, page):
    issues = []
    extension_compact = compact(extension)
    page_compact = compact(page)

    if re.search(r"\bVM\s*\.", extension_compact):
        issues.append("extension preflight must not access MainViewModel")
    if re.search(r"\bVM\s*\.\s*(?:Config|RdpSettings)\b", page_compact):
        issues.append("SettingsPage code-behind must not access VM.Config or VM.RdpSettings")
    if "new FolderPicker" in extension_compact or "PickSingleFolderAsync" in extension_compact:
        issues.append("directory selection must use DialogHelper.PickFolderAsync, not a page-owned picker")
    if "DialogHelper.PickFolderAsync()" not in extension_compact:
        issues.append("directory selection must call DialogHelper.PickFolderAsync")

    forbidden = (
        (r"\.\s*Check\s*\(", "registry Check API"),
        (r"\.\s*Confirm\s*\(", "registry Confirm API"),
        (r"\b(?:Install|InstallAsync|EnableExtension|ActivateExtension|LoadExtension|LoadFrom|Assembly\.Load)\b",
         "extension lifecycle API"),
        (r"\b(?:SaveConfig|TrySave\w*)\s*\(", "configuration save API"),
        (r"\b(?:File|Directory)\s*\.\s*(?:Write|Append|Create|Delete|Move|Copy|Read|Open|Enumerate)\b",
         "file-system write/read API"),
        (r"\bFileStream\b", "direct file stream"),
    )
    for pattern, label in forbidden:
        if re.search(pattern, extension_compact):
            issues.append(f"extension preflight must not use {label}")
    return issues


def settings_unload_in_order(page):
    # Only a direct subscription in the constructor counts. Other partials also
    # subscribe to Unloaded, and changing sections can cancel a review separately.
    try:
        ctor = statements(method(page, "SettingsPage"))
    except AssertionError:
        return False
    handlers = [s for s in ctor if re.match(r"Unloaded\s*\+=", s)]
    return len(handlers) == 1 and handlers[0].startswith(
        "Unloaded += (_, __) => { _unloaded = true; _loadGeneration++; "
        "App.Session.CancelPermissionReview(); ResetExtensionPreflightOnUnload(); "
        "ResetRdpBackendSelection(); ResetRdpUninstallReview();")


def async_ui_issues(extension, page):
    issues = []
    scan = method_or_issue(extension, "ScanExtensionPreflightAsync", issues)
    expected_entry = "var generation = _loadGeneration; var sequence = ++_extensionPreflightScanSequence;"
    if not scan.startswith(expected_entry):
        issues.append("ScanExtensionPreflightAsync must capture load generation and scan sequence before awaits")
    if "await Task.Run(" not in scan:
        issues.append("scan must run in Task.Run")
    background = re.findall(
        r"await Task\.Run\((?:async )?\(\) => \{(.*?)\}\)\.ConfigureAwait\(false\);", scan)
    if len(background) != 1:
        issues.append("scan must use one background Task.Run block")
    elif any(token in background[0] for token in (
        "ExtensionPickFolderButton", "ExtensionRescanButton", "ExtensionPreflightBar",
        "ExtensionPreflightList", "IsEnabled", "Children", "Visibility",
    )):
        issues.append("background scan block must not touch UI controls")
    if ("await s_extensionScanGate.WaitAsync(scanToken).ConfigureAwait(false); try { "
            "scanToken.ThrowIfCancellationRequested();" not in scan or
            "return registry.Scan(scanToken); } finally { s_extensionScanGate.Release(); }" not in scan):
        issues.append("cancelled or unloaded scans must release the global worker gate before new IO")
    if ".ConfigureAwait(false); RunOnUi(DispatcherQueue, () =>" not in scan:
        issues.append("scan result must return to UI through RunOnUi")

    callbacks = re.findall(r"RunOnUi\(DispatcherQueue, \(\) => \{ (.*?) \}\);", scan)
    if len(callbacks) != 3:
        issues.append(f"expected three RunOnUi scan writebacks, found {len(callbacks)}")
    for index, callback in enumerate(callbacks):
        if not callback.startswith(SCAN_GUARD):
            issues.append(f"RunOnUi callback {index + 1} lacks the generation/sequence guard")

    if "RenderExtensionPreflightSnapshot(scanRoot, result);" not in scan:
        issues.append("scan result must render only after the guarded UI writeback")
    if "_extensionPreflightDisplayedSnapshot = result;" not in scan:
        issues.append("scan result must publish the immutable snapshot on the UI thread")

    reset = method_or_issue(extension, "ResetExtensionPreflightOnUnload", issues)
    if "_extensionPreflightScanSequence++;" not in reset or "_extensionPreflightBusy = false;" not in reset:
        issues.append("unload must invalidate in-flight scans and clear busy state")
    sync = method_or_issue(extension, "SyncExtensionPreflightView", issues)
    if "_extensionPreflightScanSequence++;" not in sync or "SetExtensionPreflightBusy(false, scanning: false);" not in sync:
        issues.append("page load must restore buttons and invalidate older scan callbacks")

    page_compact = compact(page)
    if not settings_unload_in_order(page):
        issues.append(UNLOAD_ISSUE)
    if "RefreshTaskLogModelSettings(); SyncExtensionPreflightView();" not in page_compact:
        issues.append("Loaded snapshot sync must restore the extension preflight view")
    return issues


def cancel_reuse_issues(extension):
    issues = []
    picker = method_or_issue(extension, "PickExtensionDirectoryAsync", issues)
    scan = method_or_issue(extension, "ScanExtensionPreflightAsync", issues)

    if picker.count("DialogHelper.PickFolderAsync()") != 1:
        issues.append("picker flow must call DialogHelper.PickFolderAsync exactly once")
    cancel = ("if (string.IsNullOrWhiteSpace(directory)) "
              "{ SetExtensionPreflightBusy(false, scanning: false); return; }")
    if cancel not in picker:
        issues.append("cancel must preserve current display/root and restore the buttons")
    if "RenderExtensionPreflight" in picker or "_extensionPreflightDisplayedRoot =" in picker:
        issues.append("picker flow must not replace the displayed root or result")
    if 'FailureLog.Write("settings.extension-preflight-picker", error, correlation);' not in picker:
        issues.append("picker exceptions must be written to FailureLog")
    if "ShowExtensionPreflightDiagnostic(correlation);" not in picker:
        issues.append("picker exceptions must show the diagnostic id")

    for token in (
        "var previous = SameExtensionRoot(_extensionPreflightDisplayedRoot, scanRoot) ? _extensionPreflightDisplayedSnapshot : null;",
        "var trace = CreateExtensionTraceSink(); var registry = new ExtensionCandidateRegistry( new ExtensionPackageReader(scanRoot, CreateExtensionManifestValidator(), trace), previous);",
        "return registry.Scan(scanToken);",
    ):
        if token not in scan:
            issues.append(f"missing registry reuse rule: {token}")
    if 'FailureLog.Write("settings.extension-preflight-scan", error, correlation);' not in scan:
        issues.append("scan exceptions must be written to FailureLog")
    if "ShowExtensionPreflightDiagnostic(correlation);" not in scan:
        issues.append("scan exceptions must show the diagnostic id")
    if "_extensionPreflightDisplayedRoot = scanRoot;" not in scan:
        issues.append("successful scan must update the displayed root")
    if "_extensionPreflightDisplayedSnapshot = result;" not in scan:
        issues.append("successful scan must preserve an immutable result snapshot")
    if "RenderExtensionPreflightSnapshot(scanRoot, result);" not in scan:
        issues.append("successful scan must render the new snapshot")
    return issues


def render_snapshot_issues(extension, projection):
    issues = []
    view = method_or_issue(projection, "BuildExtensionPreflightView", issues)
    failed = method_or_issue(projection, "BuildFailedExtensionRow", issues)
    row = method_or_issue(extension, "BuildExtensionPreflightRow", issues)
    unselected = method_or_issue(extension, "RenderExtensionPreflightUnselected", issues)

    render = method_or_issue(extension, "RenderExtensionPreflightSnapshot", issues)
    if "var view = BuildExtensionPreflightView(snapshot, hostVersion);" not in render or "foreach (var row in view.Rows)" not in render:
        issues.append("the WinUI view must render the same classifier exercised by LogChecks")
    for token in (
        "rootFailure is null && candidates.Length == 1",
        "Accepted: true",
        "!snapshot.Failures.ContainsKey(id)",
        "candidates.Length > 1",
        '同一扩展 ID 存在多个候选包，请先确认版本。',
        "snapshot.Confirmed.GetValueOrDefault(id)",
        "if (rootFailure is not null)",
        "旧快照不视为本次通过",
        "candidate.ExtensionId is null",
        "ExtensionPreflightRowStatus.Unrecognized",
        "ExtensionPreflightViewStatus.Empty",
        "所选目录中没有可检查的扩展包。",
    ):
        if token not in view:
            issues.append(f"snapshot classification missing: {token}")

    if ("ExtensionPreflightRowStatus.FailedWithRetainedSnapshot : "
        "ExtensionPreflightRowStatus.Failed") not in failed:
        issues.append("failed rows must distinguish retained same-ID snapshots from failures without one")
    if "ExtensionPreflightRowStatus.Passed" not in view:
        issues.append("current pass must remain a distinct status")

    if "InfoBarSeverity.Informational" not in unselected or "尚未选择扩展目录" not in unselected:
        issues.append("unselected directory must remain an informational hint")

    for label in ("目录", "旧快照目录", "版本", "宿主", "能力", "资源", "资源内容", "别名：", "字段："):
        if label not in row:
            issues.append(f"row rendering missing field: {label}")
    return issues


def host_version_issues(extension):
    issues = []
    version = method_or_issue(extension, "ReadExtensionHostVersion", issues)
    validator = method_or_issue(extension, "CreateExtensionManifestValidator", issues)

    if "typeof(SettingsPage).Assembly.GetName().Version" not in version:
        issues.append("host version must come from the numeric assembly version")
    normalized_version = re.search(
        r"new Version\(\s*Math\.Max\(version\?\.Major \?\? 0, 0\),\s*"
        r"Math\.Max\(version\?\.Minor \?\? 0, 0\),\s*"
        r"Math\.Max\(version\?\.Build \?\? 0, 0\)\)",
        version)
    if normalized_version is None:
        issues.append("host version must normalize to Major.Minor.Build with three numeric parts")
    if "Revision" in version:
        issues.append("host version must not keep a fourth revision component")
    if "UpdateService" in compact(extension):
        issues.append("extension preflight must not depend on UpdateService version text")

    for token in (
        "BuiltInCatalog.Default.Descriptions",
        "new ExtensionManifest( ExtensionKind.BuiltIn, descriptor.AdapterId, hostVersion, "
        "ExtensionContract.Major, hostVersion, [\"log.adapter\"], [], []))",
    ):
        if token not in validator:
            issues.append(f"built-in manifest mapping differs from ExtensionManifestChecks: {token}")
    return issues


def xaml_card_issues(xaml):
    issues = []
    try:
        root = ET.fromstring(xaml)
    except ET.ParseError as error:
        return [f"invalid SettingsPage.xaml: {error}"]

    def named(element, name):
        return element.attrib.get(f"{{{X_NS}}}Name") == name

    sections = [element for element in root.iter() if named(element, "Section_environment")]
    if len(sections) != 1:
        issues.append("Section_environment must exist exactly once")
    if sections and not any(named(element, "ExtensionPreflightCard") for element in sections[0].iter()):
        issues.append("ExtensionPreflightCard must be inside the environment preflight section")

    cards = [element for element in root.iter() if named(element, "ExtensionPreflightCard")]
    if len(cards) != 1:
        issues.append("ExtensionPreflightCard must exist exactly once")
        return issues
    card = cards[0]

    required_names = {
        "ExtensionPreflightRootText",
        "ExtensionPreflightProgress",
        "ExtensionPickFolderButton",
        "ExtensionRescanButton",
        "ExtensionPreflightBar",
        "ExtensionPreflightList",
    }
    for name in required_names:
        if not any(named(element, name) for element in card.iter()):
            issues.append(f"card is missing {name}")

    buttons = [element for element in card.iter() if element.tag.rsplit("}", 1)[-1] == "Button"]
    if len(buttons) != 2:
        issues.append(f"card must contain exactly two buttons, found {len(buttons)}")
    if {element.attrib.get("Content") for element in buttons} != {"选择目录", "重新扫描"}:
        issues.append("card buttons must be exactly 选择目录 and 重新扫描")
    if {element.attrib.get("Click") for element in buttons} != {
        "OnPickExtensionDirectory",
        "OnRescanExtensionPreflight",
    }:
        issues.append("card buttons must only delegate to picker and rescan handlers")

    interactive = {
        "Button", "HyperlinkButton", "ToggleSwitch", "CheckBox", "RadioButton",
        "ComboBox", "AppBarButton", "MenuFlyoutItem", "SplitButton",
    }
    found = [element.tag.rsplit("}", 1)[-1] for element in card.iter()
             if element.tag.rsplit("}", 1)[-1] in interactive]
    if len(found) != 2 or any(tag != "Button" for tag in found):
        issues.append(f"card exposes unexpected interactive controls: {found}")

    visible = []
    for element in card.iter():
        visible.extend(value for value in element.attrib.values())
        if element.text:
            visible.append(element.text)
        if element.tail:
            visible.append(element.tail)
    visible_text = " ".join(visible)
    for word in FORBIDDEN_CARD_WORDS:
        if word in visible_text:
            issues.append(f"card contains forbidden action wording: {word}")
    return issues


def p10_p11_issues(xaml, page):
    issues = []
    for text in (
        "只按原始日志错误规则触发截图。模型辅助识别仅用于日志整理和异常展示，不决定是否截图。同一组连续报错只拍一次。",
        "在耗时统计中展示模型整理的异常点与日志详情。模型不触发或决定「日志报错时截图」；是否截图只由原始日志错误规则决定。",
    ):
        if text not in xaml:
            issues.append("P10 screenshot semantics copy was regressed")
    page_compact = compact(page)
    if not settings_unload_in_order(page):
        issues.append(UNLOAD_ISSUE)
    for token in (
        "var generation = ++_loadGeneration;",
        "SyncSettingsSnapshot();",
        "ThemeBox.IsEnabled = BackdropBox.IsEnabled = true;",
        "SubmitSpecialSettingAsync(sender, SpecialSettingKey.DeveloperMode)",
        "VM.ApplySpecialSettingAsync(command)",
        "RestoreSettingToggle(",
        "IsCurrentLoad(generation)",
    ):
        if token not in page_compact:
            issues.append(f"P11 lifecycle/save rollback token missing: {token}")

    for control, theme in (("Theme", "true"), ("Backdrop", "false")):
        handler = method_or_issue(page, f"On{control}Changed", issues)
        if (f"_unloaded || !IsLoaded || !{control}Box.IsEnabled" not in handler or
                f"await SaveAppearanceAsync(item, theme: {theme});" not in handler):
            issues.append(f"{control} must submit only active user selections to the matching Host setting")

    save = method_or_issue(page, "SaveAppearanceAsync", issues)
    for token in (
        "var generation = _loadGeneration;",
        "selector.IsEnabled = false;",
        "theme ? await VM.TrySaveThemeAsync(item.Key, correlation) : await VM.TrySaveBackdropAsync(item.Key, correlation)",
        "catch (Exception error)", "saved = false;",
        "if (!IsCurrentLoad(generation)) return;",
        "var prior = _syncing; _syncing = true;",
        "var actual = VM.CaptureSettingsUiSnapshot();",
        "saved &= actual.Theme == item.Key;",
        "ThemeBox.SelectedIndex = IndexOfItem(AppConfig.ThemeItems, actual.Theme);",
        "ApplyTheme(actual.Theme); if (!IsCurrentLoad(generation)) return;",
        "var backdrop = WindowBackdrops.Normalize(actual.Backdrop);",
        "saved &= backdrop == item.Key;",
        "BackdropBox.SelectedIndex = IndexOfItem(WindowBackdrops.Items, backdrop);",
        "App.MainWindow?.ApplyBackdrop(); UpdateBackdropUi();",
        "ShowSaveStatus(saved, saved ? null : correlation);",
        "finally { _syncing = prior; if (IsCurrentLoad(generation)) selector.IsEnabled = true; }",
    ):
        _, found, save = save.partition(token)
        if not found:
            issues.append(f"appearance save or rollback missing or out of order: {token}")
            break

    special = method_or_issue(page, "SubmitSpecialSettingAsync", issues)
    if (special.count("if (!IsCurrentLoad(generation)) return; SyncSpecialSettings();") != 2 or
            "if (actual.Revision != result.Snapshot.Revision || actual.RequestId != result.Snapshot.RequestId) return;" not in special):
        issues.append("special settings must resync on failure and discard superseded results")
    return issues


class ExtensionPreflightUiTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.extension = read_csharp(EXTENSIONS)
        cls.projection = read_csharp(VIEWS.parent / "Modules/Extensions/ExtensionPreflightProjection.cs")
        cls.page = "\n".join(read_csharp(path) for path in (SETTINGS_CODE, SETTINGS_NUMERIC))
        cls.xaml = SETTINGS_XAML.read_text(encoding="utf-8-sig")

    def test_python_sources_parse(self):
        for path in (Path(__file__), WINUI / "tests/_csharp_checks.py"):
            ast.parse(path.read_text(encoding="utf-8-sig"), filename=str(path))

    def test_registry_has_one_entry_and_buttons_only_delegate(self):
        self.assertEqual(registry_entry_issues(self.extension, self.page), [])

    def test_page_remains_read_only_and_does_not_write_configuration(self):
        self.assertEqual(read_only_issues(self.extension, self.page), [])

    def test_scan_uses_generation_sequence_task_run_and_ui_writeback(self):
        self.assertEqual(async_ui_issues(self.extension, self.page), [])

    def test_cancel_preserves_view_and_same_root_reuses_registry(self):
        self.assertEqual(cancel_reuse_issues(self.extension), [])

    def test_cancel_bounds_background_scan_and_preserves_committed_view(self):
        scan = compact(method(self.extension, "ScanExtensionPreflightAsync"))
        self.assertIn("EndExtensionPreflightScan(cancel: true); _extensionPreflightScanCancellation = new CancellationTokenSource();", scan)
        self.assertIn("var scanToken = _extensionPreflightScanCancellation.Token;", scan)
        self.assertIn("catch (OperationCanceledException) when (scanToken.IsCancellationRequested)", scan)
        self.assertIn(SCAN_GUARD + " EndExtensionPreflightScan(cancel: false); _extensionPreflightDisplayedRoot = scanRoot;", scan)
        self.assertNotIn("_extensionPreflightRegistry", self.extension)
        for name in ("SyncExtensionPreflightView", "ResetExtensionPreflightOnUnload"):
            self.assertIn("_extensionPreflightScanSequence++; EndExtensionPreflightScan(cancel: true);",
                          compact(method(self.extension, name)))
        rescan = compact(method(self.extension, "RescanExtensionPreflightAsync"))
        self.assertIn("++_extensionPreflightScanSequence; EndExtensionPreflightScan(cancel: true); SetExtensionPreflightBusy(false, scanning: false);", rescan)
        self.assertIn("if (cancel) source.Cancel(); source.Dispose();", compact(method(self.extension, "EndExtensionPreflightScan")))
        self.assertIn('ExtensionRescanButton.Content = busy && scanning ? "取消扫描" : "重新扫描";',
                      compact(method(self.extension, "SetExtensionPreflightBusy")))

    def test_worker_gate_rejects_io_overlap_and_always_releases(self):
        self.assertIn("private static readonly SemaphoreSlim s_extensionScanGate = new(1, 1);",
                      self.extension)
        original = self.extension
        for old, replacement in (
            ("await s_extensionScanGate.WaitAsync(scanToken).ConfigureAwait(false);", ""),
            ("finally { s_extensionScanGate.Release(); }", "finally { }"),
            ("scanToken.ThrowIfCancellationRequested();", ""),
        ):
            with self.subTest(old=old):
                self.assertNotEqual(original, original.replace(old, replacement, 1))
                self.assertTrue(async_ui_issues(original.replace(old, replacement, 1), self.page))

    def test_snapshot_states_and_fields_are_rendered_distinctly(self):
        self.assertEqual(render_snapshot_issues(self.extension, self.projection), [])

    def test_host_version_and_builtin_manifests_match_contract(self):
        self.assertEqual(host_version_issues(self.extension), [])

    def test_card_contains_only_two_read_only_actions(self):
        self.assertEqual(xaml_card_issues(self.xaml), [])

    def test_p10_copy_and_p11_lifecycle_are_preserved(self):
        self.assertEqual(p10_p11_issues(self.xaml, self.page), [])

    def test_mutations_are_rejected(self):
        mutations = []

        extra_registry = self.page + "\nprivate void Extra() { var x = new ExtensionCandidateRegistry(null!); }"
        mutations.append(("second registry entry", registry_entry_issues(self.extension, extra_registry)))

        config_write = self.extension + '\nprivate void Extra() { VM.Config.Theme = "dark"; }'
        mutations.append(("config write", read_only_issues(config_write, self.page)))

        missing_guard = self.extension.replace(
            SCAN_GUARD, "if (!IsCurrentLoad(generation)) return;", 1)
        mutations.append(("missing scan guard", async_ui_issues(missing_guard, self.page)))

        # The first cancellation in the file belongs to the developer section.
        # Mutate the unload callback itself and check both consumers specifically.
        head, event, tail = self.page.partition("Unloaded += (_, __) =>")
        self.assertTrue(event)
        cancel = "App.Session.CancelPermissionReview();"
        reset = "ResetExtensionPreflightOnUnload();"
        for old, new in (
            ("_unloaded = true;", "_unloaded = false;"),
            ("_loadGeneration++;", ""),
            (reset, ""),
            ("_loadGeneration++;", "_loadGeneration++; return;"),
            (cancel, ""),
            (cancel, cancel + " return;"),
            (cancel, cancel + " throw new InvalidOperationException();"),
            (cancel, "if (!_unloaded) " + cancel),
            (cancel, "DispatcherQueue.TryEnqueue(() => { " + cancel + " });"),
            (cancel, "}; Unloaded += (_, __) => { " + cancel),
            (cancel, cancel + " ResetStartupPreference();"),
            (reset, "_loadGeneration++; " + reset),
        ):
            with self.subTest(unload=old, replacement=new):
                changed = head + event + tail.replace(old, new, 1)
                self.assertNotEqual(changed, self.page)
                self.assertEqual(async_ui_issues(self.extension, changed), [UNLOAD_ISSUE])
                self.assertEqual(p10_p11_issues(self.xaml, changed), [UNLOAD_ISSUE])

        cancel_failure = re.sub(
            r"if \(string\.IsNullOrWhiteSpace\(directory\)\)\s*"
            r"\{\s*SetExtensionPreflightBusy\(false, scanning: false\);\s*return;\s*\}",
            'if (string.IsNullOrWhiteSpace(directory)) '
            '{ RenderExtensionPreflightUnselected("失败"); return; }',
            self.extension, count=1)
        mutations.append(("cancel clears display", cancel_reuse_issues(cancel_failure)))

        conflict_pass = self.projection.replace("candidates.Length == 1 &&", "candidates.Length >= 1 &&", 1)
        mutations.append(("conflict treated as pass", render_snapshot_issues(self.extension, conflict_pass)))

        root_pass = self.projection.replace("rootFailure is null && candidates.Length == 1 &&",
                                           "candidates.Length == 1 &&", 1)
        mutations.append(("root failure treated as pass", render_snapshot_issues(self.extension, root_pass)))

        update_version = self.extension.replace(
            "typeof(SettingsPage).Assembly.GetName().Version",
            "UpdateService.CurrentVersion", 1)
        mutations.append(("suffixed update version", host_version_issues(update_version)))

        forbidden_button = self.xaml.replace('Content="重新扫描"', 'Content="加载扩展"', 1)
        mutations.append(("forbidden card action", xaml_card_issues(forbidden_button)))

        regressed_copy = self.xaml.replace("只按原始日志错误规则触发截图", "模型确认后截图", 1)
        mutations.append(("P10 screenshot copy regression",
                          p10_p11_issues(regressed_copy, self.page)))

        for label, old, new in (
            ("synchronous theme save", "await VM.TrySaveThemeAsync(", "VM.TrySaveTheme("),
            ("synchronous backdrop save", "await VM.TrySaveBackdropAsync(", "VM.TrySaveBackdrop("),
            ("stale completion", "if (!IsCurrentLoad(generation)) return;", ""),
            ("apply unconfirmed theme", "ApplyTheme(actual.Theme);", "ApplyTheme(item.Key);"),
            ("lost backdrop rollback", "BackdropBox.SelectedIndex = IndexOfItem(WindowBackdrops.Items, backdrop);", ""),
            ("leave selector disabled", "selector.IsEnabled = true;", ""),
        ):
            head, signature, tail = self.page.partition("private async Task SaveAppearanceAsync(")
            self.assertTrue(signature)
            changed = head + signature + tail.replace(old, new, 1)
            self.assertNotEqual(changed, self.page, label)
            mutations.append((label, p10_p11_issues(self.xaml, changed)))

        for label, issues in mutations:
            with self.subTest(mutation=label):
                self.assertTrue(issues, f"mutation was not rejected: {label}")
        self.assertGreaterEqual(len(mutations), 5)


if __name__ == "__main__":
    unittest.main()
