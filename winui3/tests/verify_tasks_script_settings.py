"""Regression checks for the task library, calendar and legacy TasksPage.

This script is intentionally read-only and needs no build or running application:

    python winui3/tests/verify_tasks_script_settings.py
"""

from __future__ import annotations

import re
import sys
from pathlib import Path
from xml.etree import ElementTree as ET


ROOT = Path(__file__).resolve().parents[2]
APP = ROOT / "winui3" / "src" / "Yomori.App"
VIEWS = APP / "Views"
XAML_NAME = "{http://schemas.microsoft.com/winfx/2006/xaml}Name"
GROUP_KEYS = ("script", "log", "subtask", "host")


def read_text(path: Path) -> str:
    return path.read_text(encoding="utf-8-sig")


def require(condition: object, message: str) -> None:
    if not condition:
        raise AssertionError(message)


def collapse_ws(text: str) -> str:
    return " ".join(text.split())


def _csharp_char_end(source: str, start: int) -> int:
    length = len(source)
    index = start + 1
    while index < length:
        char = source[index]
        if char == "\\" and index + 1 < length:
            index += 2
            continue
        if char == "'":
            return index + 1
        if char in "\r\n":
            return index
        index += 1
    return length


def _csharp_regular_string_end(
    source: str, start: int, *, interpolated: bool, verbatim: bool, holes=None
) -> int:
    length = len(source)
    index = start
    while index < length:
        char = source[index]
        if verbatim:
            if char == '"':
                if index + 1 < length and source[index + 1] == '"':
                    index += 2
                    continue
                return index + 1
        else:
            if char == "\\" and index + 1 < length:
                index += 2
                continue
            if char == '"':
                return index + 1
        if interpolated:
            if char == "{":
                if index + 1 < length and source[index + 1] == "{":
                    index += 2
                    continue
                index = _csharp_interpolation_end(source, index + 1, 1, holes)
                continue
            if char == "}":
                if index + 1 < length and source[index + 1] == "}":
                    index += 2
                    continue
                index += 1
                continue
        index += 1
    return length


def _csharp_interpolation_end(source: str, start: int, dollars: int, holes=None) -> int:
    length = len(source)
    index = start
    paren = bracket = brace = 0
    while index < length:
        if source.startswith("//", index):
            end = source.find("\n", index + 2)
            index = length if end < 0 else end
            continue
        if source.startswith("/*", index):
            end = source.find("*/", index + 2)
            index = length if end < 0 else end + 2
            continue
        char = source[index]
        string_end = (
            _csharp_string_end(source, index)
            if char in '@$"'
            else None
        )
        if string_end is not None:
            index = string_end
            continue
        if char == "'":
            index = _csharp_char_end(source, index)
            continue
        if char == "(":
            paren += 1
        elif char == ")":
            paren = max(0, paren - 1)
        elif char == "[":
            bracket += 1
        elif char == "]":
            bracket = max(0, bracket - 1)
        elif char == "{":
            brace += 1
        elif char == "}":
            if brace > 0:
                brace -= 1
            elif paren == 0 and bracket == 0:
                run = 1
                while index + run < length and source[index + run] == "}":
                    run += 1
                if run >= dollars:
                    if holes is not None:
                        holes.append((start, index))
                    return index + dollars
                index += run
                continue
        elif char == ":" and paren == 0 and bracket == 0 and brace == 0:
            previous = index - 1
            while previous >= start and source[previous].isspace():
                previous -= 1
            following = index + 1
            while following < length and source[following].isspace():
                following += 1
            if not (previous >= start and source[previous] == ":") and not (
                following < length and source[following] == ":"
            ):
                if holes is not None:
                    holes.append((start, index))
                end = index + 1
                while end < length:
                    if source[end] == "}":
                        run = 1
                        while end + run < length and source[end + run] == "}":
                            run += 1
                        if dollars <= 1:
                            return end + 1
                        if run >= dollars:
                            return end + dollars
                        end += run
                        continue
                    end += 1
                return length
        index += 1
    return length


def _csharp_raw_string_end(source: str, start: int, quote_count: int, dollars: int, holes=None) -> int:
    length = len(source)
    index = start
    while index < length:
        char = source[index]
        if char == '"':
            end = index
            while end < length and source[end] == '"':
                end += 1
            if end - index >= quote_count:
                return end
            index = end
            continue
        if dollars and char == "{":
            end = index
            while end < length and source[end] == "{":
                end += 1
            if end - index >= dollars:
                index = _csharp_interpolation_end(source, end, dollars, holes)
                continue
            index = end
            continue
        index += 1
    return length


def _csharp_string_end(source: str, start: int, holes=None) -> int | None:
    length = len(source)
    index = start
    dollars = 0
    verbatim = False
    if source[index] == "@":
        if index + 1 < length and source[index + 1] == '"':
            verbatim = True
            quote = index + 1
        elif index + 2 < length and source[index + 1] == "$" and source[index + 2] == '"':
            verbatim = True
            dollars = 1
            quote = index + 2
        else:
            return None
    elif source[index] == "$":
        while index < length and source[index] == "$":
            dollars += 1
            index += 1
        if index < length and source[index] == "@":
            if dollars != 1:
                return None
            verbatim = True
            index += 1
        if index >= length or source[index] != '"':
            return None
        quote = index
    elif source[index] == '"':
        quote = index
    else:
        return None
    if verbatim:
        return _csharp_regular_string_end(
            source, quote + 1, interpolated=dollars > 0, verbatim=True, holes=holes
        )
    run = quote
    while run < length and source[run] == '"':
        run += 1
    quote_count = run - quote
    if quote_count >= 3:
        return _csharp_raw_string_end(source, run, quote_count, dollars, holes)
    return _csharp_regular_string_end(
        source, quote + 1, interpolated=dollars > 0, verbatim=False, holes=holes
    )


def mask_csharp(source: str, *, keep_strings: bool = False, keep_interpolations: bool = False) -> str:
    """Mask comments and literals while preserving offsets and newlines."""
    chars = list(source)
    length = len(source)
    index = 0

    def hide(start: int, end: int, *, preserve_strings: bool = False) -> None:
        if keep_strings and preserve_strings:
            return
        for cursor in range(start, end):
            if chars[cursor] not in "\r\n":
                chars[cursor] = " "

    while index < length:
        if source.startswith("//", index):
            end = source.find("\n", index)
            if end < 0:
                end = length
            hide(index, end)
            index = end
            continue
        if source.startswith("/*", index):
            end = source.find("*/", index + 2)
            end = length if end < 0 else end + 2
            hide(index, end)
            index = end
            continue
        if source[index] == "'":
            end = _csharp_char_end(source, index)
            hide(index, end, preserve_strings=True)
            index = end
            continue
        holes = [] if keep_interpolations and not keep_strings else None
        end = (
            _csharp_string_end(source, index, holes)
            if source[index] in '@$"'
            else None
        )
        if end is not None:
            if source.startswith("u8", end) and (
                end + 2 >= length or not (source[end + 2].isalnum() or source[end + 2] == "_")
            ):
                end += 2
            hide(index, end, preserve_strings=True)
            for left, right in holes or ():
                # Keep executable expressions, not nested literals or format text.
                chars[left:right] = mask_csharp(source[left:right], keep_interpolations=True)
            index = end
            continue
        index += 1
    return "".join(chars)


def matching_delimiter(masked: str, start: int, opening: str, closing: str) -> int:
    depth = 0
    for index in range(start, len(masked)):
        if masked[index] == opening:
            depth += 1
        elif masked[index] == closing:
            depth -= 1
            if depth == 0:
                return index
    return -1


def locate_method(
    source: str, name: str, *, require_body: bool = False
) -> tuple[str, int, int, int, int]:
    masked = mask_csharp(source)
    for match in re.finditer(r"\b" + re.escape(name) + r"\s*\(", masked):
        boundary = max(
            masked.rfind(";", 0, match.start()),
            masked.rfind("{", 0, match.start()),
            masked.rfind("}", 0, match.start()),
        )
        prefix = masked[boundary + 1 : match.start()]
        if not re.search(r"\b(?:private|internal|public|protected)\b", prefix):
            continue
        open_paren = masked.find("(", match.end() - 1)
        close_paren = matching_delimiter(masked, open_paren, "(", ")")
        if close_paren < 0:
            continue
        declaration_start = boundary + 1
        while declaration_start < match.start() and masked[declaration_start].isspace():
            declaration_start += 1
        if not require_body:
            return source, declaration_start, close_paren, -1, -1
        cursor = close_paren + 1
        while cursor < len(masked):
            if masked[cursor] == ";":
                break
            if masked.startswith("=>", cursor):
                break
            if masked[cursor] == "{":
                end = matching_delimiter(masked, cursor, "{", "}")
                require(end >= 0, f"{name}: unbalanced method body")
                return source, declaration_start, close_paren, cursor, end
            cursor += 1
    raise AssertionError(f"method {name} was not found")


def method_signature(source: str, name: str) -> str:
    _, start, close_paren, _, _ = locate_method(source, name)
    return collapse_ws(source[start : close_paren + 1])


def method_body(source: str, name: str) -> str:
    _, _, _, brace_start, brace_end = locate_method(source, name, require_body=True)
    return source[brace_start : brace_end + 1]


def method_code(source: str, name: str) -> str:
    return collapse_ws(mask_csharp(method_body(source, name), keep_strings=True))


def require_in_order(text: str, *tokens: str, where: str) -> None:
    cursor = -1
    for token in tokens:
        position = text.find(token, cursor + 1)
        require(position >= 0, f"{where}: missing `{token}`")
        cursor = position


def element_descends_from(node: ET.Element, ancestor: ET.Element, parents: dict) -> bool:
    current = node
    while current in parents:
        current = parents[current]
        if current is ancestor:
            return True
    return False


def test_xaml_keeps_orchestration_and_adds_inline_settings() -> None:
    root = ET.parse(VIEWS / "TasksPage.xaml").getroot()
    named: dict[str, ET.Element] = {}
    parents: dict[ET.Element, ET.Element] = {}
    for parent in root.iter():
        for child in parent:
            parents[child] = parent
            name = child.get(XAML_NAME)
            if name:
                named[name] = child

    required_controls = {
        "ChannelColumn",
        "QueueColumn",
        "DetailColumn",
        "ChannelPane",
        "QueuePane",
        "DetailPane",
        "ScopeList",
        "TaskList",
        "AddTaskButton",
        "AddSubtaskMenuItem",
        "MoveChannelButton",
        "TaskNameBox",
        "TimeoutBox",
        "TimeoutActionBox",
        "TimeoutActionHint",
        "BasicSection",
        "JudgeSection",
        "AdvancedRoot",
        "AdvancedSection",
        "LogSection",
        "ScriptPathBox",
        "ArgsBox",
        "WaitModeBox",
        "ExternalLogViewBox",
        "ExternalLogEncodingBox",
        "WindowKeywordsBox",
        "SubtaskFormHost",
        "SubtaskKindBox",
        "SubtaskScriptPathRow",
        "SubtaskDelayBox",
        "SubtaskArgsBox",
        "SubtaskScreenshotPanel",
        "SubtaskScreenshotButton",
        "SubtaskProfilePanel",
        "SettingsHeader",
        "SettingsBack",
        "SettingsHome",
        "SettingsTaskPicker",
        "SettingsOverview",
        "LaunchCard",
        "AccountCard",
        "PlanCard",
        "HostCard",
        "SettingsSteps",
        "TaskTiming",
        "OpenSettingsButton",
    }
    missing = sorted(name for name in required_controls if name not in named)
    require(not missing, f"TasksPage.xaml lost required controls: {missing}")

    require(
        named["OpenSettingsButton"].get("Click") == "OnOpenScriptSettings",
        "quick settings must open the same-page script settings surface",
    )
    require(
        named["SettingsTaskPicker"].get("SelectionChanged") == "OnSettingsTaskChanged",
        "script settings task picker must go through the leave-confirm handler",
    )
    require(
        named["SettingsBack"].get("Click") == "OnSettingsBack",
        "settings header must keep the explicit back handler",
    )
    require(
        named["AddSubtaskMenuItem"].get("Click") == "OnAddSubtaskClick",
        "subtask menu entry must remain on the orchestration page",
    )
    require(
        parents.get(named["SettingsHeader"]) is named["DetailPane"],
        "settings header must stay fixed above the scrolling content",
    )
    require(
        parents.get(named["DetailScrollViewer"]) is named["DetailPane"],
        "settings scroll viewer must remain a sibling of the fixed header",
    )
    for child_name in ("SettingsBack", "SettingsHome", "SettingsTaskPicker"):
        require(
            element_descends_from(named[child_name], named["SettingsHeader"], parents),
            f"{child_name} must stay in the fixed settings header",
        )
    require(
        element_descends_from(named["OpenSettingsButton"], named["TaskTiming"], parents),
        "quick settings must expose the detail entry",
    )
    require(
        named["SettingsOverview"] in list(named["DetailContent"]),
        "settings overview must use the same detail scroll area",
    )
    xaml = read_text(VIEWS / "TasksPage.xaml")
    for removed in ("MasGroupHost", "MasDetails", "MasPluginCardTemplate", "MAS 插件中心"):
        require(removed not in xaml, f"TasksPage.xaml must not keep MAS-only surface `{removed}`")
    require("LegacyTaskNotice" in named, "TasksPage.xaml must keep the generic legacy task notice")

    tags = {node.get("Tag") for node in root.iter()}
    require(
        {"TaskGrip", "SubtaskBody", "SubtaskGrip", "SubtaskRow"} <= tags,
        "task and subtask drag/reorder markup must be preserved",
    )

def test_same_page_layout_is_full_width() -> None:
    settings = read_text(VIEWS / "TasksPage.ScriptSettings.cs")
    page = read_text(VIEWS / "TasksPage.xaml.cs")
    require(
        "public sealed partial class TasksPage" in settings,
        "TasksPage.ScriptSettings.cs must extend the existing TasksPage partial class",
    )

    open_signature = method_signature(settings, "OpenScriptSettings")
    require(
        re.search(
            r"\bOpenScriptSettings\s*\(\s*TaskConfig\s+task\s*,\s*string\?\s+group\s*=\s*null\s*\)",
            open_signature,
        ),
        "OpenScriptSettings must accept TaskConfig and optional group",
    )
    for name in ("SaveScriptSettingsDraftAsync", "TryLeaveScriptSettingsAsync"):
        locate_method(settings, name)

    open_code = method_code(settings, "OpenScriptSettings")
    require_in_order(
        open_code,
        "if (TaskCompatibilityGuard.IsLegacyMasTask(task))",
        "LegacyTaskNotice.IsOpen = true;",
        "return;",
        where="OpenScriptSettings legacy guard",
    )
    for token in (
        "task.IsScriptTask",
        "LegacyTasks.ScopeTasks.Contains(task)",
        "ReferenceEquals(LegacyTasks.SelectedTask, task)",
        "CommitPendingFormEdits()",
        "_settingsTask = task",
        "_settingsChannel = task.ChannelId",
        "ApplySettingsLayout()",
    ):
        require(token in open_code, f"OpenScriptSettings must retain `{token}`")
    require_in_order(
        open_code,
        "_settingsTask = task;",
        "if (group is not null) EnterSettingsGroup(group);",
        where="OpenScriptSettings",
    )

    layout = method_code(settings, "ApplySettingsLayout")
    require("ChannelPane.Visibility" in layout and "QueuePane.Visibility" in layout,
            "settings mode must hide the channel and queue panes")
    require(
        re.search(r"Grid\.SetColumn\(\s*DetailPane\s*,\s*open\s*\?\s*0\s*:\s*2\s*\)", layout),
        "settings mode must move DetailPane to column 0",
    )
    require(
        re.search(r"Grid\.SetColumnSpan\(\s*DetailPane\s*,\s*open\s*\?\s*3\s*:\s*1\s*\)", layout),
        "settings mode must expand DetailPane across all three columns",
    )

    narrow = method_code(page, "SetNarrowLayout")
    branch = re.search(r"if \(_settingsTask is not null\) \{(.*?)return;", narrow)
    require(branch is not None, "SetNarrowLayout must keep the full-width settings branch")
    require(
        "ChannelColumn.Width = QueueColumn.Width = new GridLength(0)" in branch.group(1)
        and "DetailColumn.Width = new GridLength(1, GridUnitType.Star)" in branch.group(1),
        "narrow layout must give the active settings page the full width",
    )


def test_entry_points_and_legacy_task_guards() -> None:
    settings = read_text(VIEWS / "TasksPage.ScriptSettings.cs")
    catalog = read_text(VIEWS / "TasksPage.ScriptCatalog.cs")
    page = read_text(VIEWS / "TasksPage.xaml.cs")
    library_editor = read_text(VIEWS / "TasksPage.LibraryEditor.cs")

    on_open = method_code(settings, "OnOpenScriptSettings")
    require(
        re.search(r"\bOpenScriptSettings\(\s*task\s*\)", on_open),
        "the detail menu entry must call OpenScriptSettings(TaskConfig, string? = null)",
    )

    focus_name = method_code(page, "FocusTaskName")
    require(
        "TaskCompatibilityGuard.IsLegacyMasTask(script)" in focus_name
        and
        'OpenScriptSettings(script, "script")' in focus_name,
        "manual add must skip legacy tasks and open ordinary scripts in the script group",
    )
    added = catalog.find("RecordAddedTask(task)")
    opened = catalog.find('OpenScriptSettings(task, "script")')
    require(
        added >= 0 and opened > added,
        "catalog add must open settings only after the real task is created",
    )

    require(
        'PrimaryButtonText = "保存加密配置"' not in settings,
        "the old MAS editor dialog must not return; inline groups own the save button",
    )
    for removed in (
        VIEWS / "TasksPage.Mas.cs",
        VIEWS / "TasksPage.MasDraft.cs",
        VIEWS / "TasksPage.MasPluginCenter.cs",
        VIEWS / "MasPluginCard.cs",
    ):
        require(not removed.exists(), f"MAS-only view source must stay removed: {removed.name}")

    edit_library = method_code(library_editor, "EditLibraryGroup")
    require_in_order(
        edit_library,
        "if (TaskCompatibilityGuard.IsLegacyMasTask(task))",
        "LibraryOwner.ShowLegacyTaskNotice();",
        "return;",
        where="EditLibraryGroup legacy guard",
    )

    back = method_code(settings, "OnSettingsBack")
    require_in_order(
        back,
        'if (_settingsGroup is null) await TryLeaveScriptSettingsAsync();',
        "else await ReturnToOverviewAsync();",
        where="OnSettingsBack",
    )


def test_settings_group_routes_and_legacy_isolation() -> None:
    settings = read_text(VIEWS / "TasksPage.ScriptSettings.cs")

    sync = method_code(settings, "SyncSettingsSections")
    titles = re.search(r"SettingsGroupTitle\.Text\s*=\s*_settingsGroup switch \{(.*?)\};", sync)
    require(titles is not None, "settings group title routing was not found")
    for group in GROUP_KEYS:
        require(f'"{group}"' in titles.group(1), f"group title routing lost `{group}`")
    for removed in ('"account"', '"plan"'):
        require(removed not in titles.group(1), f"group title routing must not keep `{removed}`")
    for token in (
        '_settingsGroup == "host"',
        '_settingsGroup == "script"',
        '_settingsGroup == "log"',
        '_settingsGroup == "subtask"',
        "var legacy = TaskCompatibilityGuard.IsLegacyMasTask(task);",
        "TaskTimeoutSettings.Visibility = Show(!legacy);",
        "OpenSettingsButton.Visibility = Show(!open && !legacy);",
    ):
        require(token in sync, f"SyncSettingsSections must retain `{token}`")
    for removed in ("MasGroupHost", "MasPlugin", "ShowMasGroupAsync"):
        require(removed not in sync, f"SyncSettingsSections must not keep MAS branch `{removed}`")

    cards = method_code(settings, "OnSettingsCardClick")
    require(
        re.search(
            r'sender == LaunchCard \? "script" : sender == HostCard \? "host"\s*'
            r': sender == AccountCard \? "log" : "subtask"',
            cards,
        ),
        "overview must route launch, log, subtask and host cards to ordinary groups",
    )

    enter = method_code(settings, "EnterSettingsGroup")
    require_in_order(
        enter,
        "if (_changingSettings || _settingsTask is not { } task || !IsSettingsTarget(task)) return;",
        "_settingsGroup = group;",
        "SyncSettingsSections(task);",
        where="EnterSettingsGroup",
    )
    require("ShowMasGroupAsync" not in enter and "MasGroupHost" not in enter,
            "EnterSettingsGroup must not retain MAS group loading")

    target = method_code(settings, "IsSettingsTarget")
    require_in_order(
        target,
        "if (TaskCompatibilityGuard.IsLegacyMasTask(task) || !task.IsScriptTask) return false;",
        "LibraryOwner is not null",
        "LegacyTasks.Tasks.Contains(task) && LegacyTasks.ScopeTasks.Contains(task)",
        where="IsSettingsTarget",
    )
    picker = method_code(settings, "RefreshSettingsTaskPicker")
    require(
        "LegacyTasks.ScopeTasks.Where(t => t.IsScriptTask && !TaskCompatibilityGuard.IsLegacyMasTask(t))" in picker,
        "the settings task picker must exclude legacy MAS tasks",
    )


def test_draft_leave_save_and_navigation_guards() -> None:
    settings = read_text(VIEWS / "TasksPage.ScriptSettings.cs")
    page = read_text(VIEWS / "TasksPage.xaml.cs")
    main_window = read_text(VIEWS / "MainWindow.xaml.cs")
    main_settings = read_text(VIEWS / "MainWindow.ScriptSettings.cs")

    finish = method_code(settings, "FinishSettingsEditAsync")
    require_in_order(
        finish,
        "if (_changingSettings) return Task.FromResult(false);",
        "if (!CommitPendingFormEdits()) return Task.FromResult(false);",
        "if (!FlushTaskToggles() || !FlushScopeToggles()) return Task.FromResult(false);",
        "ClearSubtaskEditState();",
        "return Task.FromResult(true);",
        where="FinishSettingsEditAsync",
    )
    require("MasDraft" not in finish and "MasGroupHost" not in finish,
            "FinishSettingsEditAsync must not keep MAS draft cleanup")

    leave = method_code(settings, "TryLeaveScriptSettingsAsync")
    require_in_order(
        leave,
        "if (_settingsTask is null) return !HasScriptSettingsDraft || await FinishSettingsEditAsync();",
        "if (!await FinishSettingsEditAsync()) return false;",
        "CloseSettingsView();",
        "FocusSettings(OpenSettingsButton, _quickScroll);",
        where="TryLeaveScriptSettingsAsync",
    )

    target = method_code(settings, "IsSettingsTarget")
    for token in (
        "TaskCompatibilityGuard.IsLegacyMasTask(task)",
        "!task.IsScriptTask",
        "LibraryOwner is not null",
        "ReferenceEquals(EditorTask, task)",
        "LegacyTasks.Tasks.Contains(task)",
        "LegacyTasks.ScopeTasks.Contains(task)",
        "ReferenceEquals(LegacyTasks.SelectedTask, task)",
        "task.ChannelId == _settingsChannel",
    ):
        require(token in target, f"settings target check lost `{token}`")

    switch_task = method_code(settings, "OnSettingsTaskChanged")
    require_in_order(
        switch_task,
        "if (!await FinishSettingsEditAsync())",
        "LegacyTasks.SelectedTask = target;",
        where="OnSettingsTaskChanged",
    )
    require(
        "target.ChannelId != _settingsChannel" in switch_task,
        "task switching must stay inside the original channel",
    )
    require(
        "IsSettingsTarget(current)" in switch_task and "!target.IsScriptTask" in switch_task,
        "task switching must re-check the target and exclude legacy MAS tasks",
    )

    manual_save = method_code(page, "OnManualSaveClicked")
    require_in_order(
        manual_save,
        "if (LibraryOwner is not null) { await LibraryOwner.SaveLibraryAsync(); return; }",
        "if (!await SaveScriptSettingsDraftAsync()) return;",
        "if (VM.SaveConfig()) return;",
        where="OnManualSaveClicked",
    )
    require("savingMas" not in manual_save and "HasMasDraft" not in manual_save,
            "manual save must not retain the MAS draft special case")

    leave_guard = method_code(main_settings, "GuardScriptSettingsLeaveAsync")
    require(
        "await tasksPage.TryLeaveScriptSettingsAsync()" in leave_guard,
        "MainWindow leave guard must call TryLeaveScriptSettingsAsync",
    )
    save_guard = method_code(main_settings, "GuardScriptSettingsSaveAsync")
    require(
        "await tasksPage.SaveScriptSettingsDraftAsync()" in save_guard,
        "MainWindow start guard must await SaveScriptSettingsDraftAsync",
    )
    navigate_after = method_code(main_settings, "NavigateToAfterScriptSettingsAsync")
    require_in_order(
        navigate_after,
        "await GuardScriptSettingsLeaveAsync(tasksPage)",
        "ReferenceEquals(ContentFrame.Content, tasksPage)",
        "NavigateToCore(tag, animate);",
        where="NavigateToAfterScriptSettingsAsync",
    )
    before_close = method_code(main_settings, "TryLeaveScriptSettingsBeforeCloseAsync")
    require(
        "await GuardScriptSettingsLeaveAsync(tasksPage!)" in before_close,
        "window close must run the same cancellable draft check",
    )

    close_request = method_code(main_window, "HandleCloseRequestAsync")
    require_in_order(
        close_request,
        "await TryLeaveScriptSettingsBeforeCloseAsync()",
        "CloseDecision.Decide",
        where="HandleCloseRequestAsync",
    )


def test_settings_task_picker_avoids_selection_reentrancy() -> None:
    settings = read_text(VIEWS / "TasksPage.ScriptSettings.cs")
    page = read_text(VIEWS / "TasksPage.xaml.cs")
    picker_mutation = re.compile(
        r"SettingsTaskPicker\s*\.\s*(?:"
        r"Items\s*\.\s*(?:Clear|Add|Insert|RemoveAt|Remove)\s*\(|"
        r"ItemsSource\s*=)"
    )

    def masked_method(source: str, name: str) -> str:
        return collapse_ws(mask_csharp(method_body(source, name)))

    def method_block(text: str, marker: str, where: str) -> str:
        start = text.find(marker)
        require(start >= 0, f"{where}: missing `{marker}`")
        open_brace = text.find("{", start + len(marker))
        require(open_brace >= 0, f"{where}: missing block after `{marker}`")
        close_brace = matching_delimiter(text, open_brace, "{", "}")
        require(close_brace >= 0, f"{where}: unbalanced block after `{marker}`")
        return text[open_brace : close_brace + 1]

    handler = masked_method(settings, "OnSettingsTaskChanged")
    require(
        not picker_mutation.search(handler),
        "OnSettingsTaskChanged must not clear or rebuild SettingsTaskPicker.Items",
    )
    require(
        "RefreshSettingsTaskPicker(" not in handler,
        "OnSettingsTaskChanged must not call RefreshSettingsTaskPicker during SelectionChanged",
    )

    rollback = method_block(
        handler,
        "if (!await FinishSettingsEditAsync())",
        "OnSettingsTaskChanged rollback",
    )
    require(
        "DispatcherQueue.TryEnqueue(" in rollback
        and "SelectSettingsTaskPickerItem(current);" in rollback,
        "failed task switch must defer restoring the original picker selection",
    )
    require(
        not picker_mutation.search(rollback),
        "failed task switch must not rebuild picker Items",
    )

    invalid_target = method_block(
        handler,
        "if (!IsSettingsTarget(current)",
        "OnSettingsTaskChanged invalid target",
    )
    require_in_order(
        invalid_target,
        "DispatcherQueue.TryEnqueue(",
        "CloseSettingsView();",
        where="OnSettingsTaskChanged invalid target",
    )
    require(
        not picker_mutation.search(invalid_target),
        "invalid task target must not rebuild picker Items",
    )

    header = masked_method(settings, "SyncSettingsHeader")
    require(
        not picker_mutation.search(header),
        "SyncSettingsHeader must not mutate SettingsTaskPicker.Items",
    )
    require(
        "SettingsTaskPicker.Items" not in header
        and "SettingsTaskPicker.SelectedItem" not in header,
        "SyncSettingsHeader must not touch picker Items or SelectedItem",
    )

    select = masked_method(settings, "SelectSettingsTaskPickerItem")
    require(
        not picker_mutation.search(select),
        "SelectSettingsTaskPickerItem must not rebuild picker Items",
    )
    require(
        "SettingsTaskPicker.SelectedItem = selected;" in select,
        "SelectSettingsTaskPickerItem must restore the existing selected item",
    )
    require(
        "if (ReferenceEquals(SettingsTaskPicker.SelectedItem, selected)) return;" in select,
        "SelectSettingsTaskPickerItem must skip assigning the same selected item",
    )

    refresh = masked_method(settings, "RefreshSettingsTaskPicker")
    require(
        "if (SettingsTaskPicker.IsDropDownOpen)" in refresh,
        "RefreshSettingsTaskPicker must preserve the open-dropdown guard",
    )
    require(
        "_settingsTaskPickerRefreshPending = true;" in refresh
        and "_settingsTaskPickerRefreshPending = false;" in refresh,
        "RefreshSettingsTaskPicker must maintain the pending refresh marker",
    )
    require_in_order(
        refresh,
        "SettingsTaskPicker.Items.Clear();",
        "SettingsTaskPicker.Items.Add(entry);",
        where="RefreshSettingsTaskPicker",
    )

    _, _, _, refresh_open, refresh_close = locate_method(
        settings, "RefreshSettingsTaskPicker", require_body=True
    )
    for path in sorted(VIEWS.glob("TasksPage*.cs")):
        masked = mask_csharp(read_text(path))
        matches = list(picker_mutation.finditer(masked))
        if path.name == "TasksPage.ScriptSettings.cs":
            require(
                matches,
                "RefreshSettingsTaskPicker must own SettingsTaskPicker Items Clear/Add",
            )
            for match in matches:
                require(
                    refresh_open <= match.start() <= refresh_close,
                    "SettingsTaskPicker.Items may only be rebuilt inside RefreshSettingsTaskPicker",
                )
        else:
            require(
                not matches,
                f"{path.name} must not rebuild SettingsTaskPicker.Items",
            )

    for method_name in ("OpenScriptSettings", "ReturnToOverviewAsync"):
        code = masked_method(settings, method_name)
        require_in_order(
            code,
            "RefreshSettingsTaskPicker(task);",
            "SyncSettingsHeader(task);",
            where=method_name,
        )

    property_changed = masked_method(page, "OnViewModelPropertyChanged")
    scope_case = re.search(
        r"case nameof\(PageChange\.ScopeTasks\):(.*?)\bbreak;",
        property_changed,
        re.S,
    )
    require(scope_case is not None, "OnViewModelPropertyChanged lost its ScopeTasks branch")
    require(
        "RefreshSettingsTaskPicker(current);" in scope_case.group(1),
        "ScopeTasks changes must refresh SettingsTaskPicker outside SelectionChanged",
    )

    root = ET.parse(VIEWS / "TasksPage.xaml").getroot()
    picker = next(
        (node for node in root.iter() if node.get(XAML_NAME) == "SettingsTaskPicker"),
        None,
    )
    require(picker is not None, "TasksPage.xaml lost SettingsTaskPicker")
    require(
        picker.get("DropDownClosed") == "OnSettingsTaskPickerDropDownClosed",
        "SettingsTaskPicker must handle DropDownClosed for pending refreshes",
    )

    dropdown_closed = masked_method(settings, "OnSettingsTaskPickerDropDownClosed")
    require(
        "if (!_settingsTaskPickerRefreshPending) return;" in dropdown_closed,
        "DropDownClosed handler must ignore refreshes when none are pending",
    )
    require_in_order(
        dropdown_closed,
        "DispatcherQueue.TryEnqueue(",
        "RefreshSettingsTaskPicker(task);",
        where="OnSettingsTaskPickerDropDownClosed",
    )


def test_keyboard_selftest_and_existing_controls_remain() -> None:
    page = read_text(VIEWS / "TasksPage.xaml.cs")

    keydown = method_code(page, "OnTasksPageKeyDown")
    settings_branch = re.search(
        r"if \(_settingsTask is not null\) \{(.*?)\breturn;",
        keydown,
        re.S,
    )
    require(settings_branch is not None, "settings mode must isolate queue shortcuts")
    require(
        "VirtualKey.Escape" in settings_branch.group(1)
        and "OnSettingsBack" in settings_branch.group(1)
        and "VirtualKey.Delete" not in settings_branch.group(1),
        "Escape must return through the settings leave check without forwarding queue shortcuts",
    )

    preview = method_code(page, "OnTasksPagePreviewKeyDown")
    preview_guard = preview.find("if (LibraryOwner is not null || _settingsTask is not null ||")
    preview_undo = preview.find("UndoLastTaskEdit()")
    require(
        0 <= preview_guard < preview_undo,
        "settings mode must disable task-queue undo shortcuts",
    )

    selftest = method_code(page, "RunPersistenceSelfTestAsync")
    for token in (
        "page1.SettingsOverview.Visibility",
        "page1.QueuePane.Visibility",
        "page1.EnterSettingsGroup(\"script\")",
        "page1.EnterSettingsGroup(\"log\")",
        "page1.EnterSettingsGroup(\"host\")",
        "page1.LogSection.Visibility",
        "page1.TaskTiming.Visibility",
        "page1.AdvancedRoot.IsExpanded = true",
        "page1.WindowKeywordsBox.Text",
        "TaskCompatibilityGuard.IsLegacyMasTask(task)",
    ):
        require(token in selftest, f"existing in-app UI selftest lost `{token}`")


def test_task_workspace_navigation_and_events() -> None:
    nav = ET.parse(VIEWS / "MainWindow.xaml").getroot()
    tags = [item.get("Tag") for item in nav.iter() if item.tag.endswith("}NavigationViewItem")]
    window = read_text(VIEWS / "MainWindow.xaml.cs")
    for tag in ("task-library", "daily-orchestration", "tasks"):
        require(tags.count(tag) == 1, f"navigation item missing or duplicated: {tag}")
    for tag in ("weekly-orchestration", "date-orchestration"):
        require(tags.count(tag) == 0, f"calendar scope must stay in the single page, not nav: {tag}")
    for tag in ("task-library", "daily-orchestration", "weekly-orchestration", "date-orchestration"):
        require(f'case "{tag}":' in window, f"missing page route for {tag}")
    require("ContentFrame.Navigate(typeof(Views.TaskWorkspacePage), tag)" in window,
            "the independent library workspace route is lost")
    require(window.count("ContentFrame.Navigate(typeof(Views.DailyOrchestrationPage))") >= 1,
            "the original single orchestration page route is missing")
    require("ContentFrame.Navigate(typeof(Views.DailyOrchestrationPage), tag)" in window,
            "calendar scope routes must target the original single page")
    require("Views.DailyOrchestrationPage.RuleRoutePrefix" in window,
            "task library references must route back to the restored page")
    require("ContentFrame.Navigate(typeof(Views.TasksPage))" in window, "legacy queue route lost")
    require("internal static bool Supports(string tag) => tag is LibraryTag;" in read_text(VIEWS / "TaskWorkspacePage.xaml.cs"),
            "only the task library may claim workspace navigation")
    old_page = read_text(VIEWS / "DailyOrchestrationPage.xaml.cs")
    old_channels = read_text(VIEWS / "DailyOrchestrationPage.Channels.cs")
    old_plan = read_text(VIEWS / "DailyOrchestrationPage.Plan.cs")
    old_xaml_text = read_text(VIEWS / "DailyOrchestrationPage.xaml")
    old_sources = "\n".join((old_page, old_channels, old_plan, read_text(VIEWS / "DailyOrchestrationPage.Motion.cs")))
    for forbidden in ("VM.DailyPlans", "VM.PreviewDailyPlan", "VM.StartDailyPlanAsync", "VM.DailyScripts()"):
        require(forbidden not in old_sources,
                f"restored page still uses legacy data path: {forbidden}")
    for token in ("VM.CreateCalendarEditor()", "VM.PreviewCalendarSlotStart(",
                  "VM.StartCalendarSlotAsync("):
        require(token in old_page, f"restored page must use V2 calendar path: {token}")
    require("VM.PreviewCalendarSlotDetail(saved, slot, id)" not in old_page,
            "manual run preview must resolve the whole slot, not isolated channels")
    require("_document.Library" in old_channels and "CalendarTaskBlockedReason(" in old_channels,
            "restored page must schedule tasks from the new task library")
    for token in ("CalendarModeSwitch", "SlotStrip", "OnAddSlot", "OnEditSlot",
                  "ImportNotice", "OnImportLegacy", "OnAddWait", "OnFinish", "OnEntryNameClick", "OnEntryEnabledToggled"):
        require(token in old_xaml_text, f"restored page lacks V2 plan control or entry: {token}")
    for token in ("OnCalendarModeToggled", "SetMode(active)", "WaitSeconds", "WaitTiming",
                  "SelectedSlot(", "ApplySelectedSlot(", "ApplySlots("):
        require(token in old_plan, f"restored page V2 plan editor missing `{token}`")
    require("new CalendarEntry().WaitSeconds" in old_plan and "WaitSeconds = 30" in old_channels,
            "new task and wait entries must share the V2 wait default")
    dispatch = read_text(APP / "Application/Scheduling/CalendarDispatch.cs")
    require("CalendarStore.IsOccupied(runs, new CalendarRun" not in dispatch and
            "if (automatic)" in dispatch and
            "legacy.Runs is not null && legacy.Runs.ContainsKey(DailyCalendar.Key(day))" in dispatch and
            "ResolveCalendarSlot(doc, slot, channelId, checkedTargets: null, policy: policy)" in dispatch,
            "manual preview must not filter dispatch history; automatic dispatch keeps legacy occupancy checks")
    resolve_signature = method_signature(dispatch, "ResolveCalendarSlot")
    require("DateOnly" not in resolve_signature and "day" not in resolve_signature,
            "private ResolveCalendarSlot must not retain an unused day parameter")
    require(re.search(r"\bDateOnly\s+day\b", method_signature(dispatch, "PreviewCalendarSlotStart")),
            "PreviewCalendarSlotStart must keep its day parameter")
    require("if (HasRuns(saved, Key))" not in old_page,
            "whole-day run history must not block other channels or slots")
    require("已停用，本次执行将跳过" in old_channels and "entry.Enabled && !string.IsNullOrWhiteSpace(entry.TaskId)" in old_page,
            "disabled entries must be explicit and excluded from active counts")
    require('ApplyCalendarBinding(checkedTask, taskId, normalizedChannel, targetKey,' in read_text(APP / "Application/Scheduling/CalendarDispatch.cs"),
            "task preflight must apply the target channel binding")
    imports = read_text(APP / "Application/Scheduling/CalendarImportCommands.cs")
    binding = read_text(APP / "ViewModels/MainViewModel.CalendarImport.cs")
    require_in_order(method_code(old_plan, "ImportLegacyAsync"), "!EditorCurrent()",
                     "VM.Imports.Preview(ImportPolicy.EmptyOnly, include.IsOn, editor.Document.Revision)",
                     "await DialogHelper.ShowAsync(confirm)", "preview.Confirm(accepted, EditorCurrent,", "ReadCurrent()",
                     "ImportResult.Stale", "ImportResult.RefreshFailed", where="guarded calendar import")
    require_in_order(method_code(imports, "Preview"), "current.Revision != expectedRevision.Value",
                     "policy == ImportPolicy.EmptyOnly", "CalendarImport.HasAnyRules(current)", "!HasData(legacy, source)",
                     "CalendarImport.Preview(", "Commit(policy, current.Revision, preview.Document", where="import preview")
    require_in_order(method_code(imports, "Confirm"), "Interlocked.Exchange(ref _consumed, 1)",
                     "accepted ? commit(editorCurrent, reloadPage) : ImportResult.Cancelled", where="one-shot confirmation")
    commit = method_code(imports, "Commit")
    require_in_order(commit, "!editorCurrent() || !idle()", "latest.Revision != revision", "policy == ImportPolicy.EmptyOnly",
                     "CalendarImport.HasAnyRules(latest)", "backup();", "!editorCurrent() || !idle()", "!saveImport(draft, revision)",
                     "refreshClock()", "reloadPage()", "ImportResult.RefreshFailed", where="shared calendar commit")
    require(commit.count("backup();") == commit.count("saveImport(") == 1 and
            "BackupCalendarImport, CalendarPlans.SaveImport" in binding and "CalendarImport.Backup(" in binding and
            "!IsRunning && !StartPending && !_dailyStarting" in binding and "RefreshCalendarClock();" in binding and
            "配置已变化，请重新预览导入" in old_plan, "shared import needs one guarded backup/save and a real clock refresh")
    require_in_order(method_code(read_text(APP / "Services/CalendarStore.cs"), "SaveCore"),
                     "AcquireLock()", "current = Read()", "current.Revision != expectedRevision", "Write(next)", where="import lock")
    require("从旧版导入任务与日历" in read_text(VIEWS / "TaskWorkspacePage.xaml") and
            'Click="OnImport"' in read_text(VIEWS / "TaskWorkspacePage.xaml"),
            "the legacy import entry must remain visible from task settings")
    require('tag is "weekly-orchestration" or "date-orchestration" or "legacy-calendar"' in window and
            '? "daily-orchestration"' in window and
            'var orchestrationRoute = calendarRuleRoute ||' in window and
            '_currentTag = orchestrationRoute ? "daily-orchestration" : tag;' in window,
            "weekly/date routes must normalize the sidebar selection and cached tag to the single orchestration item")
    require("_pendingRoute = null;" in old_page and "if (IsLoaded)" in old_page and
            "if (_ready) _ = SwitchTo(scope, day, animate: false);" in old_page and
            "else { _scope = scope; _day = day; ReadCurrent(); }" in old_page,
            "cached orchestration page must consume or clear route parameters consistently")
    require("!_conflict && !History && _editor is not null" in old_plan and
            "if (History)" in old_plan and "ResetCalendarModeSwitch();" in old_plan,
            "history-only views must keep the global calendar mode switch disabled")
    for token in ("InvalidBeforeConnectWaitCount", "连接前等待位置受限", "IsFirstEnabledEntry(entries, n)",
                  "连接前等待不在启用首项"):
        require(token in old_channels, f"before-connect wait placement guard missing `{token}`")
    for token in ("IsFirstEnabledEntry(currentEntries, targetIndex)", "连接前等待位置无效",
                  "if (waitEnabled && waitTiming == WaitTimings.BeforeConnect)", "existing?.Enabled ?? true"):
        require(token in old_plan, f"wait editor must preserve disabled entries and guard re-enabling: {token}")
    require("daily-plan.restore-rollback" in old_page and "_editor.Undo();" in old_page and
            "原草稿已保留，请稍后重试或重新读取" in old_page,
            "restore-inheritance save failure must roll back and keep the prior draft editable")
    import_text = read_text(APP / "Services/CalendarImport.cs")
    for token in ("var hasLegacyData = hasLegacyCalendarRules || rows.Count > 0",
                  "if (document.Migrated || hasLegacyData)",
                  "没有可导入的旧版任务或日历，未设置迁移标记"):
        require(token in import_text, f"empty legacy import must not mark migrated: `{token}`")
    require("internal bool HasLegacyImportData()" in imports and "legacy.Week.Any(HasChannels)" in imports and
            "(legacy.Days?.Count ?? 0) > 0" in imports and "(legacy.Runs?.Count ?? 0) > 0" in imports and
            "!task.IsFinishTask" in imports and "DailyPlans.Read, () => Tasks, CaptureImportScopes" in binding,
            "legacy import availability must inspect real legacy calendar/tasks, not only an empty V2 document")
    require("VM.Imports.CanOffer(_editor.Document)" in old_plan and "!VM.Imports.HasLegacyImportData()" in old_plan and
            "!CalendarImport.HasAnyRules(document) && HasLegacyImportData()" in imports and
            "未检测到旧版任务或日历规则，未修改任何文件" in old_plan,
            "restored page must show and accept legacy import only when legacy data exists")
    require("if (!VM.Imports.HasLegacyImportData())" in read_text(VIEWS / "TaskWorkspacePage.Library.cs"),
            "task settings import entry must also reject empty legacy imports before preview")
    require("Tag=\"calendar-rule:daily\"" in read_text(VIEWS / "TaskWorkspacePage.xaml"),
            "task settings menu must open the restored daily rule")
    old_root = ET.parse(VIEWS / "DailyOrchestrationPage.xaml").getroot()
    for element in old_root.iter():
        for event, handler in element.attrib.items():
            if event.split("}")[-1] in ("Click", "Toggled", "SelectionChanged", "DateChanged", "PointerPressed",
                                        "PointerMoved", "PointerReleased", "PointerCaptureLost", "PointerCanceled", "Loaded", "Unloaded",
                                        "PreviewKeyDown", "SizeChanged", "ViewChanged", "TextChanged"):
                require(re.search(rf"\bvoid\s+{re.escape(handler)}\s*\(", old_sources) is not None,
                        f"restored page XAML handler missing: {handler}")
    page = ET.parse(VIEWS / "TaskWorkspacePage.xaml").getroot()
    sources = "\n".join(read_text(p) for p in VIEWS.glob("TaskWorkspacePage*.cs"))
    for element in page.iter():
        for event in ("Click", "KeyDown", "SizeChanged", "TextChanged"):
            handler = element.get(event)
            if handler:
                require(re.search(rf"\bvoid\s+{re.escape(handler)}\s*\(", sources) is not None,
                        f"workspace XAML handler missing: {handler}")
    require("Views.ITaskDraftPage" in read_text(VIEWS / "MainWindow.ScriptSettings.cs"),
            "exit and navigation guards must cover both editors")


def test_restored_orchestration_draft_guards() -> None:
    page = read_text(VIEWS / "DailyOrchestrationPage.xaml.cs")
    plan = read_text(VIEWS / "DailyOrchestrationPage.Plan.cs")
    main_window = read_text(VIEWS / "MainWindow.xaml.cs")
    main_settings = read_text(VIEWS / "MainWindow.ScriptSettings.cs")
    require("public sealed partial class DailyOrchestrationPage : Page, ITaskDraftPage" in page,
            "restored orchestration page must join the shared ITaskDraftPage guards")
    for token in ("internal bool HasScriptSettingsDraft", "internal async Task<bool> SaveScriptSettingsDraftAsync()",
                  "internal async Task<bool> TryLeaveScriptSettingsAsync()",
                  "bool ITaskDraftPage.HasScriptSettingsDraft",
                  "Task<bool> ITaskDraftPage.SaveScriptSettingsDraftAsync()",
                  "Task<bool> ITaskDraftPage.TryLeaveScriptSettingsAsync()"):
        require(token in plan, f"restored page draft guard missing `{token}`")
    pending = re.search(r"private\s+bool\s+HasPendingDraft\s*=>\s*(.*?);", plan, re.S)
    require(pending is not None, "restored page pending draft property missing")
    for token in ("_ready", "_busy", "_conflict", "_editor?.IsDirty == true"):
        require(token in pending.group(1), f"pending draft detection missing `{token}`")
    save_draft = method_code(plan, "SaveScriptSettingsDraftAsync")
    require_in_order(save_draft, "if (!HasPendingDraft) return true;", "if (_conflict) return false;",
                     "return await SaveAsync();", where="start save guard")
    leave = method_code(plan, "TryLeaveScriptSettingsAsync")
    require_in_order(
        leave,
        "DialogHelper.ShowMessageAsync(",
        '"继续编辑", CanSave ? "保存" : null, "放弃"',
        "if (result == ContentDialogResult.Primary)",
        "if (_conflict) return false;",
        "return await SaveAsync();",
        "if (result != ContentDialogResult.Secondary) return false;",
        "_editor.Reload();",
        "Render();",
        "return true;",
        where="restored page leave guard",
    )
    require("await DialogHelper.ShowMessageAsync(" in leave and
            "保存失败、发生冲突或取消时会保留当前草稿" in leave,
            "leave prompt must state that failures keep the draft")
    require("FailureLog.Write(\"daily-plan.discard\", error);" in leave,
            "failed discard reload must keep the draft and report the error")
    save = method_code(page, "SaveAsync")
    for token in ("IsSaveConflict(error)", "if (conflict) _conflict = true;",
                  "_document = _editor.Document;", "Inform(conflict ? \"保存冲突\" : \"保存失败\""):
        require(token in save, f"save failure must keep the draft and report `{token}`")
    require("new CalendarEditor" not in save and "_editor = null" not in save,
            "save failure must never replace the unsaved editor draft")
    require("if (keepDraft && _editor is not null && _editor.IsDirty)" in method_code(page, "ReadCurrent") and
            "当前草稿已保留，请修复文件后重试" in page,
            "read/conflict failure during keepDraft must preserve the open draft")
    require("tasksPage = ContentFrame?.Content as Views.ITaskDraftPage;" in main_settings and
            "await tasksPage.TryLeaveScriptSettingsAsync()" in main_settings and
            "await tasksPage.SaveScriptSettingsDraftAsync()" in main_settings,
            "navigation, close and start must reuse the shared ITaskDraftPage guards")
    require("await TryLeaveScriptSettingsBeforeCloseAsync()" in method_code(main_window, "HandleCloseRequestAsync"),
            "window close must run draft leave guard")
    require("TryGetScriptSettingsDraftTasksPage(out var tasksPage)" in method_code(main_window, "OnTrayStartStop") and
            "StartAfterSavingScriptSettingsAsync(tasksPage!" in method_code(main_window, "OnTrayStartStop"),
            "tray start retains the existing draft guard")
    require("GuardScriptSettingsSaveAsync" in read_text(VIEWS / "MainWindow.CalendarHeader.cs"),
            "global calendar start retains the existing draft guard")
    require_in_order(method_code(main_window, "NavigateTo"),
                     "if (TryGetScriptSettingsDraftTasksPage(out var tasksPage))",
                     "NavigateToAfterScriptSettingsAsync(tasksPage!, tag, animate);",
                     where="navigation guard")


def test_library_owns_editor_target() -> None:
    adapter = read_text(VIEWS / "TasksPage.LibraryEditor.cs")
    library = read_text(VIEWS / "TaskWorkspacePage.Library.cs")
    catalog = read_text(VIEWS / "TasksPage.ScriptCatalog.cs")
    require("LibraryOwner is null ? LegacyTasks.SelectedTask : LibraryOwner.Draft" in adapter,
            "the library must never fall through to the legacy selection")
    require("internal Task AddLibraryTaskAsync() => ShowScriptCatalogAsync();" in adapter,
            "the library new-task entry must use the ordinary script picker")
    require('ScriptSetup.NewScript(project, "")' in catalog
            and 'LibraryOwner.CreateDraft(project is null ? new TaskConfig { Name = "" } : ScriptSetup.NewScript(project, ""), true);' in catalog,
            "the ordinary script catalog must support independent creation")
    require("ShowMasPluginCenterAsync" not in adapter and "ShowMasPluginCenterAsync" not in catalog,
            "the library must not keep a MAS plugin-center entry")
    for forbidden in ("VM.SelectedTask =", "VM.AddTaskRelativeToSelection(", "LegacyTasks.SelectedTask =", "LegacyTasks.AddTaskRelativeToSelection(", "VM.SaveConfig(", "VM.Start("):
        require(forbidden not in library, f"library touched the legacy queue via {forbidden}")
    importing = method_code(library, "ImportAsync")
    require_in_order(importing, "LeaveLibraryAsync()", "!EditorCurrent()", "VM.Imports.Preview(ImportPolicy.Merge, include.IsOn)",
                     "preview.Confirm(accepted, EditorCurrent,", "_calendar.Reload()", "_library.Reload()", "RenderPage()",
                     "ImportResult.Stale", "ImportResult.RefreshFailed", where="calendar import")
    require("VM.BackupCalendarImport()" not in importing and "VM.SaveCalendarImport(" not in library and
            library.count("VM.BackupCalendarImport()") == 2, "only explicit backup and pre-restore may back up outside import")
    require_in_order(method_code(library, "PersistDraft"), "_library.Save()", "VM.RefreshCalendarClock()",
                     where="library save")


def test_new_task_catalog_uses_the_visible_dialog_root() -> None:
    workspace = read_text(VIEWS / "TaskWorkspacePage.Library.cs")
    workspace_page = read_text(VIEWS / "TaskWorkspacePage.xaml.cs")
    adapter = read_text(VIEWS / "TasksPage.LibraryEditor.cs")
    catalog = read_text(VIEWS / "TasksPage.ScriptCatalog.cs")
    new_task = method_code(workspace, "NewTaskAsync")
    require('ActionButton("新建任务", () => { ShowNewTaskMenu();' in workspace
            and 'new MenuFlyoutItem { Text = "Yomori 适配" }' in workspace
            and 'Text = "MAS 插件中心"' not in workspace
            and "await _form.AddLibraryTaskAsync();" in new_task
            and "internal Task AddLibraryTaskAsync() => ShowScriptCatalogAsync();" in adapter,
            "the task-library menu must only open the ordinary script picker without showing the editor")
    require("FormSlot.Visibility = Visibility.Collapsed;" in method_code(workspace, "ShowOverview")
            and "FormSlot.Visibility" not in new_task,
            "opening the picker must not depend on showing the editor")
    require("await ShowScriptCatalogAsync();" in catalog,
            "the legacy queue must continue to use the same script picker")

    picker = method_code(catalog, "ShowScriptCatalogAsync")
    require_in_order(picker,
                     "var dialogRoot = (LibraryOwner is { } owner ? owner.XamlRoot : XamlRoot) ?? window.Content?.XamlRoot;",
                     'if (dialogRoot is null) { FailureLog.Write("script-catalog.no-xaml-root"',
                     "return;", "var viewport = dialogRoot.Size;",
                     "Math.Clamp(viewport.Height - 252, 165, 364)",
                     "Math.Clamp(viewport.Width - 96, 240, 660)", "XamlRoot = dialogRoot,",
                     "await DialogHelper.ShowAsync(dialog);",
                     where="script picker root, dimensions and display")
    require("XamlRoot.Size" not in picker,
            "the picker must not directly read the hidden editor root")
    for token in ("搜索游戏、脚本或框架", "没有你的脚本？手动添加",
                  "ScriptSetup.NewScript(project", "LibraryOwner.CreateDraft("):
        require(token in picker, f"ordinary script picker lost `{token}`")
    for removed in ("MasCatalog", "ShowMasPluginCenterAsync", "OnManageMasComponents",
                    "OnChangeMasProgram", "browsingMas"):
        require(removed not in catalog, f"script picker must not retain MAS market path `{removed}`")
    require("TryEnqueue(ShowNewTaskMenu)" in workspace_page,
            "returning from queue creation must reopen the same task entry menu")
    require('Template)Resources["ScriptCatalogItemsPanel"]' in catalog,
            "ordinary script cards must keep the shared script grid")



def test_calendar_editor_and_start_are_separate() -> None:
    calendar = read_text(VIEWS / "TaskWorkspacePage.Calendar.cs")
    queues = read_text(VIEWS / "TaskWorkspacePage.Queues.cs")
    save = method_code(calendar, "SaveCalendarAsync")
    require_in_order(save, "_calendar.Save()", "VM.RefreshCalendarClock()", where="calendar save")
    require("StartCalendarSlotAsync(" not in save, "saving must never dispatch tasks")
    start = method_code(calendar, "StartAsync")
    require_in_order(start, "!IsToday", "!_calendar.Document.CalendarMode", "_calendar.IsDirty",
                     "current.Revision != revision", "VM.PreviewCalendarSlotStart(", "channelId: channel",
                     "await Ask(", "VM.StartCalendarSlotAsync(",
                     where="explicit calendar start")
    require("CalendarStore.IsOccupied" not in start and "已派发，将跳过" not in start
            and "已有派发记录" not in start,
            "task workspace start must not filter channels by historical dispatch occupancy")
    require("VM.ScopeTasks" not in queues and "VM.SelectedScope" not in queues,
            "calendar task choices must be independent of the legacy queue")
    for token in ("_calendar.Document.Library", "VM.CalendarTargetKey(", "AcceptDrop(", "WaitAsync(", "FinishAsync("):
        require(token in queues, f"calendar queue controls lost {token}")


def test_workspace_mode_refresh_and_manual_rerun_preview() -> None:
    window = method_code(read_text(VIEWS / "MainWindow.xaml.cs"), "SwitchWorkspaceAsync")
    require_in_order(window, "workspace.SwitchPageAsync", "_currentTag = tag", "SyncWallpaperVeilAndRunBar()", "UpdateCurrentChannelButton()", where="workspace navigation")
    home = method_code(read_text(VIEWS / "HomePage.xaml.cs"), "RefreshTaskListsAndCta")
    require_in_order(home, "ShowCalendarTasks()", "return;", "HeroStartLabel.Text", "DrawerTasksLabel.Text", "ToolTipService.SetToolTip", where="legacy home restoration")
    start = method_code(read_text(VIEWS / "TaskWorkspacePage.Calendar.cs"), "StartAsync")
    require_in_order(start, "VM.PreviewCalendarSlotStart(", "channelId: channel", "preview.ReadyChannels == 0",
                     "await Ask(", "VM.StartCalendarSlotAsync(", where="manual rerun confirmation")
    require("CalendarStore.IsOccupied" not in start and "remaining" not in start
            and "已有派发记录" not in start and "已派发，将跳过" not in start,
            "task workspace must not skip already-dispatched channels")


def test_legacy_tasks_stay_visible_and_guarded() -> None:
    guard = read_text(APP / "Models/TaskCompatibilityGuard.cs")
    predicate = re.search(
        r"public\s+static\s+bool\s+IsLegacyMasTask\s*\(TaskConfig\?\s+task\)\s*=>\s*(.*?);",
        mask_csharp(guard),
        re.S,
    )
    require(predicate is not None, "TaskCompatibilityGuard.IsLegacyMasTask was not found")
    predicate_text = collapse_ws(predicate.group(1))
    for token in ("task.MasPlugin", "task.MasCommunityHash", "task.MasProfileJson", "string.IsNullOrEmpty"):
        require(token in predicate_text, f"legacy detection lost `{token}`")
    for forbidden in ("Name", "ScriptPath", "Directory", "AUTO-MAS"):
        require(forbidden not in predicate_text, f"legacy detection must not guess from `{forbidden}`")

    task_config = read_text(APP / "Models/TaskConfig.cs")
    for key in ('[JsonPropertyName("mas_plugin")]',
                '[JsonPropertyName("mas_community_hash")]',
                '[JsonPropertyName("mas_profile_json")]'):
        require(key in task_config, f"TaskConfig must keep compatibility key {key}")
    for removed in ("ReadMasProfileJson", "SetMasProfileJson", "BindMas", "SynchronizeMasScriptRoot",
                    "ProtectedData", "ProtectedMemory"):
        require(removed not in task_config, f"TaskConfig must not retain `{removed}`")

    for folder in (APP / "Models", APP / "Services", APP / "Views"):
        leftovers = sorted(path.name for path in folder.glob("Mas*.cs"))
        require(not leftovers, f"MAS-only C# files remain in {folder.name}: {leftovers}")

    library = read_text(VIEWS / "TaskWorkspacePage.Library.cs")
    require("if (_filter == \"script\" && (legacy || !task.IsScriptTask)) continue;" in library,
            "only the ordinary script filter may exclude legacy tasks from the default list")
    require("var subtitle = legacy ? TaskCompatibilityGuard.LegacyMasUnavailableLabel" in library,
            "the default task list must label legacy tasks as unavailable")
    require_in_order(
        method_code(library, "OpenGroup"),
        "if (TaskCompatibilityGuard.IsLegacyMasTask(Draft))",
        "ShowLegacyTaskNotice();",
        "return;",
        where="OpenGroup legacy guard",
    )
    require("duplicate.IsEnabled = false;" in library
            and "旧 MAS 任务副本会保留旧字段，仍不可执行" in library,
            "duplicating a legacy task must be disabled with a compatibility explanation")
    require("if (open && !TaskCompatibilityGuard.IsLegacyMasTask(task))" in library,
            "new drafts must not open the script editor for legacy tasks")

    queues = read_text(VIEWS / "TaskWorkspacePage.Queues.cs")
    require("TaskCompatibilityGuard.LegacyMasUnavailableLabel" in queues
            and "TaskCompatibilityGuard.ReasonFor(task)" in queues,
            "calendar queues must show the generic legacy unavailable reason")
    require("!TaskCompatibilityGuard.IsLegacyMasTask(x.Task)" in queues,
            "calendar queue task choices must exclude legacy tasks")
    require('entry.TaskId == "" || legacy ? null : "环境覆盖"' in queues,
            "legacy queue entries must not expose ordinary script environment overrides")

    catalog = read_text(VIEWS / "TasksPage.ScriptCatalog.cs")
    summary = method_code(catalog, "RefreshScriptSummary")
    require_in_order(
        summary,
        "if (task is not null && TaskCompatibilityGuard.IsLegacyMasTask(task))",
        "ScriptSummaryCard.Visibility = Visibility.Collapsed;",
        "LegacyScriptPathRow.Visibility = Visibility.Collapsed;",
        "return;",
        where="RefreshScriptSummary legacy guard",
    )

    page = read_text(VIEWS / "TasksPage.xaml.cs")
    require("LegacyTaskNotice.IsOpen = task is not null && TaskCompatibilityGuard.IsLegacyMasTask(task);" in page,
            "TasksPage must show the generic legacy notice from the selected task")
    require("task.IsScriptTask && !TaskCompatibilityGuard.IsLegacyMasTask(task)" in method_code(page, "UpdatePathValidation"),
            "legacy tasks must not enter ordinary script path validation")
    require("if (task.IsScriptTask && !TaskCompatibilityGuard.IsLegacyMasTask(task))" in method_code(page, "SyncForm"),
            "legacy tasks must not load ordinary launch argument presets")

    settings = read_text(VIEWS / "TasksPage.ScriptSettings.cs")
    sync = method_code(settings, "SyncSettingsSections")
    for token in ("TaskTimeoutSettings.Visibility = Show(!legacy);",
                  "OpenSettingsButton.Visibility = Show(!open && !legacy);"):
        require(token in sync, f"legacy tasks must not expose ordinary script editing via `{token}`")
    require("!TaskCompatibilityGuard.IsLegacyMasTask(t)" in method_code(settings, "RefreshSettingsTaskPicker"),
            "legacy tasks must not appear in the ordinary script settings picker")

    xaml = read_text(VIEWS / "TasksPage.xaml")
    require('x:Name="LegacyTaskNotice"' in xaml
            and 'Title="当前版本无法执行（旧 MAS 任务）"' in xaml,
            "TasksPage.xaml must keep the generic legacy task notice")
    for removed in ("MAS 插件中心", "MasGroupHost", "MasDetails", "MasPluginCardTemplate"):
        require(removed not in xaml, f"TasksPage.xaml must not keep MAS-only surface `{removed}`")
    require("MAS 插件中心" not in read_text(VIEWS / "TaskWorkspacePage.Library.cs")
            and "MAS 插件" not in read_text(VIEWS / "TaskWorkspacePage.xaml"),
            "the task library must not keep MAS-only menus or filters")


def test_header_calendar_start() -> None:
    window = read_text(VIEWS / "MainWindow.xaml.cs")
    header = read_text(VIEWS / "MainWindow.CalendarHeader.cs")
    route = method_code(window, "OnStartClicked")
    require_in_order(route, "_headerStarting", "_legacyPageStarting", "!VM.CanStart",
                     "StartTodayFromHeaderAsync();", where="calendar click isolation")
    for token in ("VM.Start()", "StartLegacyTasks", "StartScopeAsync", "CalendarModeActive", "_currentTag"):
        require(token not in route, f"all pages' header start is calendar-only: {token}")
    start = method_code(header, "StartTodayFromHeaderAsync")
    require_in_order(start, "_headerStarting = true", "var executionScope = _headerExecutionScope", "HeaderSelection(today)",
                     "_headerExecutionScope == executionScope", "GuardScriptSettingsSaveAsync",
                     "VM.ReadCalendar()", "planner.HeaderRevision == doc.Revision", "if (!StillCurrent())",
                     "executionScope == CalendarExecutionScope.Date ? selection?.Slot : null",
                     "CalendarHeaderTarget.Choose", "PreviewCalendarSlotStart", "executionScope: executionScope",
                     "VM.StartCalendarSlotAsync", "channelId: null", "automatic: false", "stillCurrent: StillCurrent",
                     "executionScope: executionScope", "finally", "_headerStarting = false", where="guarded header dispatch")
    for token in ("NavigateTo(", "ShowToday(", "VM.Start()", "ShowAsync(", "StartLegacyTasks("):
        require(token not in start, f"header cannot fall back to navigation, dialog or legacy path: {token}")
    vm = read_text(APP / "Application/Scheduling/CalendarDispatch.cs")
    require_in_order(method_code(vm, "StartCalendarSlotAsync"), "Task.WhenAll", "effects.OnOwner",
                     "!stillCurrent()", "CompleteCalendarStart", where="recheck intent after remote preflight")
    require_in_order(method_code(vm, "CompleteCalendarStart"), "ValidateCalendarStart", "TryClaimMany",
                     where="validate date and revision before claiming a channel")
    complete = method_code(vm, "CompleteCalendarStart")
    preview = method_code(vm, "PreviewCalendarSlotStart")
    resolve = method_code(vm, "ResolveCalendarSlot")
    require("CalendarStore.IsOccupied" not in preview and "DailyPlans.Read" not in preview
            and "legacy.Runs" not in preview and "今天已派发，将跳过" not in preview,
            "manual preview must not filter historical dispatch occupancy")
    require("CalendarStore.IsOccupied" not in resolve and "今天已派发，将跳过" not in resolve,
            "shared slot resolution must not filter historical dispatch occupancy")
    require_in_order(complete, "if (automatic)", "DailyPlanDocument legacy",
                     "CalendarCoordinator.TryClaimMany(CalendarPlans, candidates, expectedRevision, automatic)",
                     where="only automatic dispatch keeps legacy history checks")
    require("allowHistoricalRepeat: !automatic" in method_code(
            read_text(APP / "Services/CalendarCoordinator.cs"), "TryClaimMany<T>"),
            "only manual dispatch bypasses historical occupancy")
    board = read_text(VIEWS / "DailyOrchestrationPage.xaml.cs")
    require("CalendarStore.IsOccupied" not in board
            and "PreviewCalendarSlotStart(saved, slot, _day)" in board
            and "StartCalendarSlotAsync(_day, slot.Id, saved.Revision)" in board,
            "orchestration page manual rerun must preview and dispatch without history filtering")
    require_in_order(start, "PreviewCalendarSlotStart", "StartCalendarSlotAsync", "automatic: false",
                     where="header manual rerun uses the same entry point")
    choose = method_code(read_text(APP / "Services/CalendarHeaderTarget.cs"), "Choose")
    coordinator = read_text(APP / "Services/CalendarCoordinator.cs")
    validate = method_code(coordinator, "ValidateCalendarStart")
    require("doc.ResolveForExecution(today, executionScope)" in choose and
            "doc.ResolveForExecution(day, executionScope)" in validate and "doc.Resolve(day)" not in validate,
            "preview and actual dispatch resolve the identical execution source")
    begin = method_code(vm, "StartCalendarSlotAsync")
    require_in_order(begin, "if (automatic || policy != ChannelLaunchPolicy.CalendarConnect)", "executionScope = CalendarExecutionScope.Date",
                     "ValidateCalendarStart", "executionScope, out var slot", "CompleteCalendarStart",
                     "checkedTargets, policy, executionScope", where="captured source through both validations")
    require("executionScope, out var slot" in complete and "RdpSettings.ClientMode, executionScope" in complete,
            "final plan resolution and auto-connect context retain actual source")
    for source in ("Views/DailyOrchestrationPage.xaml.cs", "Views/TaskWorkspacePage.Calendar.cs",
                   "ViewModels/MainViewModel.CalendarClock.cs"):
        text = read_text(APP / source)
        require("StartCalendarSlotAsync(" in text and "executionScope:" not in text and "_headerExecutionScope" not in text,
                f"{source} must keep original effective-date dispatch")


def test_header_auto_connect_policy() -> None:
    vm = read_text(APP / "Application/Scheduling/CalendarDispatch.cs")
    header = read_text(VIEWS / "MainWindow.CalendarHeader.cs")
    core = read_text(APP / "ViewModels/MainViewModel.cs")
    connect = read_text(APP / "ViewModels/MainViewModel.CalendarAutoConnect.cs")
    require_in_order(method_code(header, "StartTodayFromHeaderAsync"), "ChannelLaunchPolicy.CalendarConnect",
                     "preview.CandidateChannels", "policy: ChannelLaunchPolicy.CalendarConnect",
                     where="explicit header only policy")
    require_in_order(method_code(vm, "StartCalendarSlotAsync"), "if (automatic || policy !=", "ResolveCalendarSlot",
                     "CheckCalendarTargetAsync", "CompleteCalendarStart", where="offline eligibility still preflights")
    require_in_order(method_code(vm, "CompleteCalendarStart"), "TryClaimMany", "new CalendarLaunchContext",
                     "effects.StartScheduledBatch(execution, policy, contexts)", "effects.AddDailyScopes(execution, policy, contexts)",
                     where="claim before connection, both batch paths")
    require_in_order(method_code(core, "RunChannelCoreAsync"), "WaitAbortableAsync", "CalendarChannelPreparation.PrepareAsync",
                     "CurrentGeneration", "CalendarLaunchIssue(session, calendar, requireOnline: true)",
                     "calendar.MayHaveSent = true", "WriteRemoteCommand", "ConfirmCommandAcceptedAsync", "policy != ChannelLaunchPolicy.Normal",
                     where="wait, online, generation, command, no extra preview")
    require("PromptLogoffAndReconnectAsync" not in connect and "EnsureChannelAgentsAsync" not in connect,
            "manual calendar startup must not repair or log off accounts")


def test_calendar_entry_switches_and_scope_menu() -> None:
    board = read_text(VIEWS / "DailyOrchestrationPage.xaml.cs")
    channels = read_text(VIEWS / "DailyOrchestrationPage.Channels.cs")
    plan = read_text(VIEWS / "DailyOrchestrationPage.Plan.cs")
    xml = read_text(VIEWS / "DailyOrchestrationPage.xaml")
    row = xml.split('x:Key="ScriptLine"', 1)[1].split("</DataTemplate>", 1)[0]
    for token in ('Toggled="OnEntryEnabledToggled"', 'Click="OnEntryNameClick"', 'Click="OnRemove"',
                  'PointerPressed="OnGripPressed"', 'IsOn="{x:Bind EntryEnabled, Mode=OneWay}"',
                  'AutomationProperties.AutomationId="{x:Bind ToggleId}"'):
        require(token in row, f"missing independent row control: {token}")
    require(not any(t in row for t in ("OnMoveUp", "OnMoveDown", "OnEditEntry")), "removed buttons stay removed")
    require_in_order(method_code(channels, "OnEntryEnabledToggled"), "!Editable || _busy", "IsCurrentEntry",
                     "CanSetEnabled", "Edit(", "EntryMatches", "entry.Enabled = next", "RenderPlanBar",
                     where="validate before editing the current row")
    require("BindingAsync(row.Id, row.Channel)" in plan and "EditWaitAsync(row.Channel" in plan,
            "name targets wait settings or channel environment")
    require("仅等待" in board and "全部停用，本时段跳过" in channels, "separate configured and enabled counts")
    window = read_text(VIEWS / "MainWindow.xaml.cs")
    opening = method_code(window, "OnCurrentChannelFlyoutOpening")
    require_in_order(opening, "VM.ChannelScopes.Where", "enabledScopeIds = scopes.Select",
                     "AddCalendarScopeChoice(CalendarExecutionScope.Date)", "AddCalendarScopeChoice(CalendarExecutionScope.Weekly)",
                     "AddCalendarScopeChoice(CalendarExecutionScope.Daily)", "AddSkydiveChoice();", "foreach (var scope in scopes)", "EnumerateChannelMenuEntries()",
                     where="three independent modes before channel and screen groups")
    menu = method_code(window, "AddCalendarScopeChoice")
    require_in_order(menu, "CurrentChannelFlyout.Hide()", "ReferenceEquals", "_headerStarting",
                     "if (_headerExecutionScope == scope) return;", "_headerExecutionScope = scope;", "UpdateCurrentChannelButton()",
                     where="only update the manual execution source")
    for token in ("NavigateTo", "SwitchScopeFromHeaderAsync", "SwitchTo(", "StartToday", "GuardScriptSettings",
                  "VM.SelectedScope", "SetMode(", "SaveAsync"):
        require(token not in menu, f"selecting execution source must not change the page or start/save anything: {token}")
    require("_headerExecutionScope" not in board and "RefreshPlannerHeader" not in board and "SwitchScopeFromHeaderAsync" not in board,
            "editor view and manual execution source must remain independent")
    require("generation != _channelFlyoutGeneration" in menu and "origin is not FrameworkElement { IsLoaded: true }" in menu and
            "_scriptSettingsTransitionActive" in menu and "_legacyPageStarting" in menu,
            "reject stale, unloaded or concurrent menu callbacks")



def test_plan_header_and_flyout() -> None:
    window = read_text(VIEWS / "MainWindow.xaml.cs")
    guard = read_text(VIEWS / "MainWindow.ScriptSettings.cs")
    require("HeaderCenterCapsule.Visibility =" not in window and "CurrentChannelButton.Visibility =" not in window,
            "navigation or periodic refresh must not hide the plan-page channel switch")
    visible = method_code(window, "SyncHeaderRunVisibility")
    require("HeaderSubpageRunGroup.Visibility = _headerDrive ? Visibility.Collapsed : Visibility.Visible;" in visible and
            "HeaderDriveGroup.Visibility = _headerDrive ? Visibility.Visible : Visibility.Collapsed;" in visible,
            "one title capsule must switch between Drive and calendar, never both")
    drive = read_text(VIEWS / "MainWindow.SkydiveHeader.cs")
    header_xml = read_text(VIEWS / "MainWindow.xaml")
    settings_xml = read_text(VIEWS / "SettingsPage.xaml")
    require_in_order(header_xml, 'x:Name="DriveTargetButton"', 'x:Name="DriveCommand"', 'x:Name="DriveSend"', 'x:Name="DriveMic"', 'x:Name="DriveStart"',
                     where="one compact target, text, microphone, play/pause row")
    voice = read_text(APP / 'Services' / 'SkydiveVoice.cs')
    live = read_text(APP / 'Services' / 'SkydiveLive.cs')
    require('control.InitialDraftCurrent =' in drive and 'control.QueuedDraftCurrent =' in drive and
            'InitialSubmitted' not in live + drive + voice and 'control.Progress' in drive,
            'the initial draft must not be cleared on session creation')
    require_in_order(live, 'string? initialText = drive?.Bound != null',
                     'drive!.Control.BeginInitial(initialText)', 'string? task = drive?.Input != null',
                     "await Send('P'", 'drive!.Control.InitialDraftCurrent?.Invoke()',
                     'backend.ExchangeNativeAsync(engine, offer.Body, task, token, CheckBeforeSend)',
                     "await Commit('V'", 'textStart.Published(lastVideo, stamp)', 'drive.Control.Ready()',
                     'textStart.Begin(now)', 'if (!VideoReadyForText())', 'await WriteTextAsync()',
                     "!= 'i'", 'drive.Control.Sent(instructionId)', 'round.Published(true, lastInstruction)',
                     where='empty ordinary bootstrap, then one typed write after real video and RTC readiness')
    flow = read_text(APP / 'Services' / 'SkyFlow.cs')
    require_in_order(live, 'async Task<string?> WriteTextAsync()', 'await requireAccount(token)', 'await writer.WaitAsync(token)',
                     'check();', 'textStart.TryWrite(', 'target.Server.CommitObservation(', 'send.WriteAsync(packet, token)',
                     where='only take text after account, writer and final UI checks')
    require_in_order(flow, 'Waiting && !Ready(flow, now, utcMs)', '!control.DraftCurrent', 'control.TakeInstruction()',
                     'type = "input.text.append"', 'beginWrite(packet)', where='one video-gated text packet')
    require((flow + live).count('type = "input.text.append"') == 1 and 'textStart.Gap()' in live and
            'drive.Control.WaitForFrame(keepUnsent: !round.Active && !externalText)' in live and
            'drive.Control.Sending ||' in live and 'QueueText(text)' in method_code(voice, 'BeginInitial'),
            'first text shares the typed writer and rechecks readiness at write time')
    require('control.Pause()' in drive and 'control.Resume()' in drive and 'control.ToggleMic(' in drive and
            'Voice.Mute()' in method_code(voice, 'ToggleMic') and 'Voice.Enable()' in method_code(voice, 'PublishedVideo') and
            'PreparingMic' in drive and 'Voice.Enable()' not in drive and
            'x:Name="SkyVoiceEnabled"' in settings_xml and 'x:Name="SkyMicrophone"' in settings_xml,
            "real microphone and pause controls must stay wired")
    require(all(x not in header_xml for x in ('x:Name="DriveChannel"', 'x:Name="DriveModel"')) and
            'x:Name="DriveChoices"' in header_xml and 'x:Name="SkyRealtimeModel"' in settings_xml and 'x:Name="SkyTask"' in settings_xml,
            "window picker stays flat, settings own templates and model")
    header_session = read_text(APP / 'Application/Skydive/HeaderSession.cs')
    require_in_order(header_session, 'PrepareHeaderAsync(', 'validate();', 'SkyWindowChoices.Restriction(',
                     'SkydiveEngine.Validate(', 'await RequireWorkspaceAsync(ct)', 'validate();', 'await device()',
                     'validate();', 'await PreviewAsync(', 'validate();', 'if (!CanDrive)', 'AttachControl(generation,',
                     where='authorization and identity rechecks before control transfer')
    require("ReadCatalogAsync" not in drive and "SkyWindowChoices.Restriction(" in drive and "DriveSession.PrepareHeaderAsync(" in drive,
            "picker must not require a model catalog and must reject unpaired input")
    require('CodexWindow.Desktop(t)' in drive and 'VM.SkyMainChannel' in drive and 'if (!CanDrive)' in header_session
            and 'SkyControlEnabled' in settings_xml and 'SkyExternalEnabled' in settings_xml
            and 'if (_external != null || !config.VoiceEnabled) return null' in drive
            and 'new SkyRunControl(selected?.Id)' in header_session and 'SkyRefreshInputs' in settings_xml
            and 'devices.Length == 1' not in drive, 'default desktop, explicit microphone and no external microphone')
    require_in_order(drive, 'OrderByDescending', 'VM.SkyMainChannel', 'VM.CodexTargetFor(c.Id)',
                     'MonitorAvailableAsync(t,', 'if (!Eligible()', 'VM.CodexTargetFor(c.Id) != t', 'CodexWindow.Desktop(t)',
                     where='default requires a read-only single-monitor check and the original generation')
    require('!ReferenceEquals(window, Chosen)' in drive and 'DriveScopeLabel' in header_xml and
            'VM.CodexTargetFor(window.Target.Channel) != window.Target' in drive and 'DriveTargetFlyout.Hide();' in drive,
            'retain exact clicked target, visible desktop/window scope and close on selection')
    picker = header_xml.split('x:Name="DriveTargetFlyout"', 1)[1].split('</Flyout>', 1)[0]
    require('DriveChoices' in picker and not any(x in picker for x in ('<Button ', '<ToggleSwitch', '<Image', 'DriveConsent', 'DriveArm'))
            and 'DriveTargetFlyout.ShowAt' not in drive and '_driveArmed' not in drive and 'await StartDriveAsync(selected)' in drive,
            'picker is selection only, Start is the single authorization gesture')
    require('_pausedLocally = true; control.Pause()' in drive and '_pausedLocally = false; control.Resume()' in drive,
            "local pause must not authorize an external resume")
    require('DriveCommand.TextCompositionStarted' in drive and 'DriveCommand.TextCompositionEnded' in drive and
            'DriveCommand.KeyDown' in drive and 'e.KeyStatus.WasKeyDown' in drive and
            'DriveSend.Click += (_, _) => SendDriveText()' in drive and 'control.SubmitLocal(' in drive and
            '_draftVersion == _sentVersion' in drive and 'string instruction = DriveCommand.Text.Trim()' in drive and
            'ReferenceEquals(window, Chosen)' in drive,
            "local console must support IME-safe explicit send, draft retention and empty launch")
    require('DriveCommand.Visibility = waiting ? Visibility.Collapsed' not in drive and
            'DriveProgress" Grid.Column="1"' in header_xml and 'DriveCommand" Grid.Column="2"' in header_xml and
            'DriveSend" Grid.Column="3"' in header_xml and 'VerticalContentAlignment="Center"' in header_xml,
            "status must not replace the live draft or overlap the send button")
    choose_drive = method_code(drive, "AddSkydiveChoice")
    toolbar = method_code(read_text(VIEWS / 'RdpSurfaceCell.Toolbar.cs'), 'OnToolbarMenuOpening')
    contracts = read_text(APP / 'ViewModels' / 'SkydivePageContracts.cs')
    require_in_order(contracts, 'IWindowShell.SkyMainChannel => Config.Window.SurfaceMainChannel',
                     'ISurfaceCell.CaptureSkydiveAccess()', 'var access = Config.Skydive;',
                     'ReferenceEquals(access, Config.Skydive) && access.Enabled', where='identity-bound toolbar permission')
    require_in_order(toolbar, 'var access = VM.CaptureSkydiveAccess()', 'if (access())', 'if (access()) CodexRequested?.Invoke',
                     where='reject stale toolbar entries')
    gate = read_text(VIEWS / 'SettingsPage.Skydive.cs')
    settings_page = read_text(VIEWS / 'SettingsPage.xaml.cs')
    require('!VM.SkySettings.Enabled' in choose_drive and '!VM.SkySettings.Enabled' in method_code(drive, 'StartDriveAsync') and
            'SkyConfig.Enabled' in method_code(gate, 'EnterSkydive') and 'SkyConfig.Enabled' in method_code(gate, 'OnNavigatedTo') and
            'SkyConfig.Enabled' in method_code(settings_page, 'ShowSection'), 'disabled Skydive must gate UI and deep links')
    delegation = read_text(APP / 'Application' / 'Skydive' / 'SkyDelegation.cs')
    session = read_text(APP / 'Application' / 'Skydive' / 'HeaderSession.cs')
    policy = read_text(APP.parent / 'Yomori.Core' / 'Domain' / 'Skydive' / 'ControlPolicy.cs')
    require_in_order(method_code(gate, 'OnSkydiveEnabledToggled'), 'RevokeSkydive()', 'VM.SaveSkydive(',
                     'toggle.IsOn = SkyConfig.Enabled', 'SyncSkydiveNav()', where='revoke before save')
    require_in_order(method_code(delegation, 'Revoke'), '++_epoch', '_choices.Clear()', '_history.Clear()', where='retire tickets')
    require_in_order(method_code(drive, 'RevokeSkydive'), 'Delegation.Revoke()', 'CancelHeaderDrive(', where='retire tickets before stop')
    require_in_order(method_code(session, 'BeginHeaderStop'), '++HeaderGeneration', 'control?.Disconnect()', where='invalidate before disconnect')
    require_in_order(method_code(drive, 'CancelHeaderDrive'), 'DriveSession.BeginHeaderStop()', 'await DriveSession.StopAsync(cause)',
                     'DriveSession.FinishHeader(generation)', 'SetDriveHeader(false)', where='stop before restoring calendar')
    require_in_order(choose_drive, "CurrentChannelFlyout.Hide()", "generation != _channelFlyoutGeneration",
                     "SetDriveHeader(true)", where="Skydive switches in place")
    require(not any(s in drive for s in ("NavigateTo(", "StartTodayFromHeaderAsync", "VM.Start(", "_headerExecutionScope =")),
            "Drive must not navigate, start a plan or change the calendar scope")
    require_in_order(method_code(window, "AddCalendarScopeChoice"), "SetDriveHeader(false)",
                     "if (_headerExecutionScope == scope) return;", where="same calendar choice must exit Drive")
    require_in_order(method_code(window, "OnStartClicked"), "if (_headerDrive || VM.CodexSessions.HeaderOwns) return;",
                     "StartTodayFromHeaderAsync();", where="stale calendar click blocked in Drive")
    require("DriveSession.DriveAsync(" in drive and "DriveSession.PrepareHeaderAsync(" in drive and 'await PreviewAsync(' in session and
            "DriveSession.StopAsync(cause)" in drive and 'DriveSession.HeaderCurrent(window, VM.SkySettings' in drive and
            'ControlPolicy.CanContinue(config.Enabled, window.Controlled, config.ControlEnabled, manualLock, totalLock)' in session and
            'enabled && !totalLock && (controlled ? controlEnabled : !manualLock)' in policy and
            "VM.AllInputLocked(window.Target.Channel)" in drive and "_driveManualLocked" not in drive,
            "Drive: manual preference is not the total control lock")
    surface = method_code(read_text(APP / 'ViewModels' / 'MainViewModel.cs'), 'SetSurfaceInputLocked')
    require_in_order(surface, 'AllInputLocked(channelId)', 'SkyStopTrace.StopForManualLock(', 'preview.Controlled',
                     'preview.Target.Channel == key', 'CodexSessions.StopAsync(SkyStopReason.ProbeLock)',
                     where='Stop only the matching dedicated probe, never ordinary sharing')
    require(surface.count('CodexSessions.StopAsync(') == 1, 'duplicate surface cancellation')
    require("IsPlanPage" not in window and "IsPlanPage" not in guard,
            "global header must not depend on the current type of page")
    label = method_code(window, "UpdateCurrentChannelButton")
    require("PlanScopeLabel(_headerExecutionScope)" in label and "VM.SelectedScope" not in label and
            "ScopeOwnerText" not in label and "CalendarModeActive" not in label,
            "one session-local calendar scope, no channel-count text or scope-selection side effects")
    require("private CalendarExecutionScope _headerExecutionScope = CalendarExecutionScope.Date;" in window and
            len(re.findall(r"_headerExecutionScope\s*=(?!=)", window)) == 2 and "RefreshPlannerHeader" not in window,
            "default manual source is Date and only the selection callback changes it")
    opening = method_code(window, "OnCurrentChannelFlyoutOpening")
    require("var plan" not in opening and "BeginSwitchCurrentChannelScope" not in opening and
            "scope.TaskCount" not in opening and "state" not in opening,
            "all pages use the same menu and no legacy channel-selection rows")
    require_in_order(method_code(window, "RefreshChannelFlyoutControls"), "GetChannelRunControls",
                     "state.Action == ChannelRunAction.Start", "action.Visibility", "action.IsEnabled",
                     "row.Visibility", "_planRunGroup.Visibility", where="flyout live state")
    require_in_order(method_code(guard, "BeginCurrentChannelFlyoutAction"), "GetChannelRunControls",
                     "state.CanAct", "ChannelRunAction.Pause or ChannelRunAction.Resume", "ToggleScopePause",
                     where="stale action click")
    require("StartScopeAsync" not in method_code(guard, "BeginCurrentChannelFlyoutAction"), "flyout never starts old queue")
    menu = method_code(window, "AddCalendarScopeChoice")
    require("_headerExecutionScope == scope" in menu and "_headerExecutionScope = scope;" in menu and
            "NavigateTo" not in menu, "all pages may choose the manual execution source without navigation")
    legacy = read_text(VIEWS / "TasksPage.LegacyRun.cs")
    legacy_xml = read_text(VIEWS / "TasksPage.xaml")
    require('x:Name="LegacyRunPanel" Visibility="Collapsed"' in legacy_xml and
            'LibraryOwner is null' in method_code(legacy, "RefreshLegacyStartControls") and
            "window?.IsIndependentLegacyPage(this) == true" in method_code(legacy, "RefreshLegacyStartControls"),
            "embedded task library form never exposes old queue starts")
    require('_currentTag == "tasks" && ReferenceEquals(ContentFrame?.Content, page) && page.LibraryOwner is null' in guard,
            "independent page routing and owner checks apply to starts and visibility")
    require("!SamePage() || !TargetReady()" in method_code(guard, "StartLegacyFromTasksPageAsync") and
            "selectionVersion == page.LegacyScopeSelectionVersion" in method_code(guard, "StartLegacyFromTasksPageAsync"),
            "after saving, stale destination or unavailable run state refuses dispatch")
    require("if (state.Action == ChannelRunAction.Start) return;" in method_code(guard, "BeginCurrentChannelFlyoutAction") and
            "VM.GetChannelRunControls(scope.Id).CanStop" in opening, "stale flyout pause and stop controls recheck live state")
    require("draft = legacy ?? draft;" in read_text(VIEWS / "MainWindow.CalendarHeader.cs") and
            "legacy.HeaderDraftSaved" in read_text(VIEWS / "MainWindow.CalendarHeader.cs"),
            "saving legacy quick edits does not require closing the legacy settings view")
    require("Click=\"OnLegacyStartAllClicked\"" in legacy_xml and "Click=\"OnLegacyStartScopeClicked\"" in legacy_xml and
            "ScopeList" in legacy_xml and "CompactLegacyScopePicker" in legacy_xml,
            "legacy start all and selected scope stay accessible in the old page, including narrow layout")
    require_in_order(method_code(guard, "StartLegacyFromTasksPageAsync"), "ReferenceEquals(ContentFrame.Content, page)",
                     "GuardScriptSettingsSaveAsync(page)", "page.HeaderDraftSaved", "VM.SaveConfig()",
                     "VM.StartLegacyTasks()", "VM.StartScopeAsync(scopeId)", where="explicit legacy page only")
    initial = method_code(guard, "EnsureInitialLegacyScopeSelection")
    scope_policy = method_code(read_text(APP / "ViewModels/MainViewModel.UiProjection.cs"), "EnsureInitialLegacyRemoteScope")
    require("EnsureInitialLegacyScopeSelection" in read_text(VIEWS / "TasksPage.xaml.cs") and
            "IsIndependentLegacyPage(page)" in initial and "VM.EnsureInitialLegacyRemoteScope();" in initial and
            "if (HasLegacyLocalTasks) return;" in scope_policy and "SelectedScope = firstRemote;" in scope_policy,
            "initial channel selection uses the host's real scope command exclusively on old page")
    require("CurrentChannelFlyout.Hide();" in method_code(window, "NavigateToCore"),
            "close the previous page's menu on navigation")


def test_calendar_motion_matches_legacy_and_keeps_drag_transactional() -> None:
    main = read_text(VIEWS / "MainWindow.xaml.cs")
    page = read_text(VIEWS / "DailyOrchestrationPage.xaml.cs")
    channels = read_text(VIEWS / "DailyOrchestrationPage.Channels.cs")
    plan = read_text(VIEWS / "DailyOrchestrationPage.Plan.cs")
    motion = read_text(VIEWS / "DailyOrchestrationPage.Motion.cs")
    require("typeof(Views.DailyOrchestrationPage)" in method_code(main, "NavigateToCore"),
            "animate the visible calendar route")
    require_in_order(method_code(page, "SwitchTo"), "ReadCurrent(nextScope:", "previous != MotionSelection()",
                     "PlayBoardMotion()", where="play after committed user selection")
    require("!refresh && animate" in method_code(page, "SwitchTo"), "refresh and deep link do not replay")
    require_in_order(method_code(plan, "OnSelectSlot"), "index == _slotIndex", "Render()",
                     "previous != MotionSelection()", "PlayBoardMotion()", where="only a different committed slot animates")
    require("PlayBoardMotion" not in method_code(page, "Render") and
            "PlayBoardMotion" not in method_code(page, "ReadCurrent"), "background render never animates")
    require_in_order(method_code(channels, "OnExpand"), "row.SetExpanded", "AnimateChannelBody",
                     where="fold only its existing channel body")
    require("RefreshChannel" not in method_code(channels, "OnExpand"), "fold cannot replace the retiring row")
    for token in ("DetailDuration = 180", "ShiftDuration = 120", "DragThreshold = 4",
                  "EaseOut", "ViewMotion.IsEnabled()", "ReferenceEquals(current.Run, completed)",
                  "AnimationsEnabledChanged -=", "PointerCaptures", "Canvas.SetZIndex"):
        require(token in motion, f"missing calendar motion contract: {token}")
    require("CommitDragMove" not in method_code(motion, "OnGripMoved") and
            "Edit(" not in method_code(motion, "UpdateDragVisual"), "pointer movement cannot edit the draft")
    require_in_order(method_code(motion, "OnGripReleased"), "session.Selection == MotionSelection()",
                     "LiveRow", "CancelDrag()", "CommitDragMove", where="validate and clear before one commit")
    require_in_order(method_code(channels, "CommitDragMove"), "InvalidBeforeConnectWaitCount(proposed)",
                     "Inform(", "Edit(", where="invalid inherited move never materializes a rule")
    require_in_order(method_code(motion, "CancelDrag"), "_drag = null", "row.Shift?.Stop()", "row.Translate.Y = 0",
                     "ReleasePointerCaptures()", where="cancel restores visual before release")
    root = ET.parse(VIEWS / "DailyOrchestrationPage.xaml").getroot()
    named = {el.attrib[XAML_NAME]: el for el in root.iter() if XAML_NAME in el.attrib}
    for name in ("BoardMotionHost", "DragRowSlot", "DragRowVisual", "DragDropLine", "QueueBodyHost", "QueueRows"):
        require(name in named, f"missing dedicated visual layer {name}")
    require("Mode=OneWay" in named["QueueRows"].attrib["IsEnabled"] and
            "Mode=OneWay" in named["QueueBodyHost"].attrib["IsHitTestVisible"],
            "collapsing body immediately ceases keyboard and pointer access")
    require(named["DragDropLine"].attrib["IsHitTestVisible"] == "False", "drop hint must not capture input")


TESTS = (
    ("calendar row switches and scope menu", test_calendar_entry_switches_and_scope_menu),
    ("calendar motion parity and transactional drag", test_calendar_motion_matches_legacy_and_keeps_drag_transactional),
    ("direct header start guards drafts, revision and intent", test_header_calendar_start),
    ("header auto-connect policy and claimed dispatch", test_header_auto_connect_policy),
    ("global calendar capsule and legacy page isolation", test_plan_header_and_flyout),
    ("legacy MAS tasks stay visible but guarded across the UI", test_legacy_tasks_stay_visible_and_guarded),
    ("restored page reuses ITaskDraftPage for navigation, close and start", test_restored_orchestration_draft_guards),
    ("workspace mode refresh and manual rerun preview", test_workspace_mode_refresh_and_manual_rerun_preview),
    ("workspace navigation, XAML handlers and draft guards", test_task_workspace_navigation_and_events),
    ("independent task library and migration", test_library_owns_editor_target),
    ("new task opens the script picker on the visible host", test_new_task_catalog_uses_the_visible_dialog_root),
    ("calendar editing and explicit dispatch", test_calendar_editor_and_start_are_separate),
    ("TasksPage.xaml keeps orchestration and adds inline settings", test_xaml_keeps_orchestration_and_adds_inline_settings),
    ("script settings use the same page at full width", test_same_page_layout_is_full_width),
    ("entry points use OpenScriptSettings and legacy tasks are guarded", test_entry_points_and_legacy_task_guards),
    ("settings groups route correctly and exclude legacy tasks", test_settings_group_routes_and_legacy_isolation),
    ("draft leave, save and navigation guards stay intact", test_draft_leave_save_and_navigation_guards),
    ("settings task picker avoids SelectionChanged reentrancy", test_settings_task_picker_avoids_selection_reentrancy),
    ("keyboard isolation and existing UI selftest remain", test_keyboard_selftest_and_existing_controls_remain),
)


def main() -> int:
    failed = 0
    for name, test in TESTS:
        try:
            test()
            print(f"PASS {name}")
        except Exception as error:
            failed += 1
            print(f"FAIL {name}: {error}", file=sys.stderr)
    print(f"{len(TESTS) - failed}/{len(TESTS)} TasksPage script settings checks passed.")
    return 1 if failed else 0


if __name__ == "__main__":
    raise SystemExit(main())
