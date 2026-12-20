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
GROUP_KEYS = ("script", "account", "plan", "log", "subtask", "host")


def read_text(path: Path) -> str:
    return path.read_text(encoding="utf-8-sig")


def require(condition: object, message: str) -> None:
    if not condition:
        raise AssertionError(message)


def collapse_ws(text: str) -> str:
    return " ".join(text.split())


def mask_csharp(source: str, *, keep_strings: bool = False) -> str:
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
        if source.startswith('@"', index):
            end = index + 2
            while end < length:
                if source[end] == '"':
                    if end + 1 < length and source[end + 1] == '"':
                        end += 2
                        continue
                    end += 1
                    break
                end += 1
            hide(index, end, preserve_strings=True)
            index = end
            continue
        if source[index] == '"':
            end = index + 1
            while end < length:
                if source[end] == "\\" and end + 1 < length:
                    end += 2
                    continue
                if source[end] == '"':
                    end += 1
                    break
                end += 1
            hide(index, end, preserve_strings=True)
            index = end
            continue
        if source[index] == "'":
            end = index + 1
            while end < length:
                if source[end] == "\\" and end + 1 < length:
                    end += 2
                    continue
                if source[end] == "'":
                    end += 1
                    break
                end += 1
            hide(index, end, preserve_strings=True)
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
        "MasGroupHost",
        "SettingsSteps",
        "MasDetails",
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
        element_descends_from(named["MasDetails"], named["FormHost"], parents),
        "MAS host management must remain inside the same page form",
    )
    require(
        named["MasGroupHost"] in list(named["DetailContent"]),
        "MasGroupHost must be mounted in the same TasksPage detail area",
    )
    require(
        named["SettingsOverview"] in list(named["DetailContent"]),
        "settings overview must use the same detail scroll area",
    )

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
    for token in (
        "task.IsScriptTask",
        "VM.ScopeTasks.Contains(task)",
        "ReferenceEquals(VM.SelectedTask, task)",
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


def test_entry_points_and_old_mas_dialog_removal() -> None:
    settings = read_text(VIEWS / "TasksPage.ScriptSettings.cs")
    mas = read_text(VIEWS / "TasksPage.Mas.cs")
    draft = read_text(VIEWS / "TasksPage.MasDraft.cs")
    catalog = read_text(VIEWS / "TasksPage.ScriptCatalog.cs")
    page = read_text(VIEWS / "TasksPage.xaml.cs")

    on_open = method_code(settings, "OnOpenScriptSettings")
    require(
        re.search(r"\bOpenScriptSettings\(\s*task\s*\)", on_open),
        "the detail menu entry must call OpenScriptSettings(TaskConfig, string? = null)",
    )

    focus_name = method_code(page, "FocusTaskName")
    require(
        'OpenScriptSettings(script, "script")' in focus_name,
        "manual add must open the new script directly in the script group",
    )
    added = catalog.find("RecordAddedTask(task)")
    opened = catalog.find('OpenScriptSettings(task, "script")')
    require(
        added >= 0 and opened > added,
        "catalog add must open settings only after the real task is created",
    )

    mas_editor = method_code(mas, "EditMasProfileAsync")
    require(
        'OpenScriptSettings(task, "script")' in mas_editor,
        "MAS host edit entry must switch to the inline script settings group",
    )
    require(
        'PrimaryButtonText = "保存加密配置"' not in (mas + draft + settings),
        "the old MAS editor dialog must not return; inline groups own the save button",
    )

    back = method_code(settings, "OnSettingsBack")
    require_in_order(
        back,
        'if (_settingsGroup is null) await TryLeaveScriptSettingsAsync();',
        "else await ReturnToOverviewAsync();",
        where="OnSettingsBack",
    )


def test_group_routes_and_mas_isolation() -> None:
    settings = read_text(VIEWS / "TasksPage.ScriptSettings.cs")
    draft = read_text(VIEWS / "TasksPage.MasDraft.cs")
    show_signature = method_signature(draft, "ShowMasGroupAsync")
    require(
        re.search(
            r"\bShowMasGroupAsync\s*\(\s*TaskConfig\s+task\s*,\s*string\s+group\s*\)",
            show_signature,
        ),
        "ShowMasGroupAsync(TaskConfig, string) contract changed",
    )
    show_mas = method_code(draft, "ShowMasGroupAsync")
    for token in (
        "if (task.MasPlugin is null || !task.IsScriptTask)",
        "if (!IsSettingsTarget(task))",
        "if (!VM.CanEdit || VM.IsRunning)",
        "task.ReadMasProfileJson()",
        "await created.ShowGroupAsync(group)",
    ):
        require(token in show_mas, f"ShowMasGroupAsync must retain `{token}`")
    require(
        "SetMasProfileJson" not in show_mas,
        "opening a MAS group must never write or replace encrypted configuration",
    )
    require(
        "ReferenceEquals(_masDraft, session)" in method_code(draft, "SetMasGroupContent")
        and "MasGroupHost.Content = content;" in method_code(draft, "SetMasGroupContent"),
        "MAS group content must be attached only for the active draft",
    )

    normalize = draft[draft.index("NormalizeMasGroup") : draft.index("ShowMasHostMessage")]
    require(
        '"account" => "account"' in normalize
        and '"plan" => "plan"' in normalize
        and '_ => "script"' in normalize,
        "MAS group normalization must cover script, account and plan",
    )

    sync = method_code(settings, "SyncSettingsSections")
    titles = re.search(r"SettingsGroupTitle\.Text\s*=\s*_settingsGroup switch \{(.*?)\};", sync)
    require(titles is not None, "settings group title routing was not found")
    for group in GROUP_KEYS:
        require(f'"{group}"' in titles.group(1), f"group title routing lost `{group}`")
    for token in (
        '_settingsGroup == "host"',
        '_settingsGroup == "script"',
        '_settingsGroup == "log"',
        '_settingsGroup == "subtask"',
        '_settingsGroup is "script" or "account" or "plan"',
        "MasGroupHost.Visibility = Show(plugin)",
        "MasGroupHost.IsEnabled = VM.CanEdit && !VM.IsRunning",
    ):
        require(token in sync, f"SyncSettingsSections must retain `{token}`")

    cards = method_code(settings, "OnSettingsCardClick")
    require(
        re.search(
            r'sender == LaunchCard \? "script" : sender == HostCard \? "host"',
            cards,
        ),
        "overview must route launch and host cards to script/host",
    )
    require(
        re.search(r'sender == AccountCard \? \(mas \? "account" : "log"\)', cards),
        "overview must route account to MAS account or ordinary log",
    )
    require(
        re.search(r': \(mas \? "plan" : "subtask"\)', cards),
        "overview must route plan to MAS plan or ordinary subtask",
    )

    enter = method_code(settings, "EnterSettingsGroup")
    require_in_order(
        enter,
        'if (task.MasPlugin is not null && group != "host" && (!VM.CanEdit || VM.IsRunning)) return;',
        'if (task.MasPlugin is not null && group != "host")',
        "await ShowMasGroupAsync(task, group);",
        where="EnterSettingsGroup",
    )
    require(
        "if (MasGroupHost.Content is null)" in enter
        and "_settingsGroup = null;" in enter,
        "failed MAS group loads must return to the overview instead of a blank group",
    )


def test_draft_leave_save_and_navigation_guards() -> None:
    settings = read_text(VIEWS / "TasksPage.ScriptSettings.cs")
    draft = read_text(VIEWS / "TasksPage.MasDraft.cs")
    page = read_text(VIEWS / "TasksPage.xaml.cs")
    main_window = read_text(VIEWS / "MainWindow.xaml.cs")
    main_settings = read_text(VIEWS / "MainWindow.ScriptSettings.cs")

    signature = method_signature(draft, "ConfirmMasDraftLeaveAsync")
    require("Task<bool>" in signature, "ConfirmMasDraftLeaveAsync must be awaitable")

    confirm = method_code(draft, "ConfirmMasDraftLeaveAsync")
    require_in_order(
        confirm,
        "if (!session.HasPendingChanges())",
        "new ContentDialog",
        'PrimaryButtonText = "保存"',
        'SecondaryButtonText = "放弃"',
        'CloseButtonText = "继续编辑"',
        where="ConfirmMasDraftLeaveAsync",
    )
    dirty_check = re.search(
        r"if \(!session\.HasPendingChanges\(\)\) \{(.*?)\}", confirm
    )
    require(
        dirty_check is not None and "ClearMasDraft(session);" in dirty_check.group(1),
        "an unchanged MAS draft must leave without prompting",
    )
    primary = re.search(r"if \(result == ContentDialogResult\.Primary\) \{(.*?)\}", confirm)
    require(primary is not None, "MAS leave dialog must handle Save")
    require_in_order(
        primary.group(1),
        "SaveMasDraftInternalAsync",
        "ClearMasDraft(session);",
        where="ConfirmMasDraftLeaveAsync save choice",
    )
    secondary = re.search(r"if \(result == ContentDialogResult\.Secondary\) \{(.*?)\}", confirm)
    require(secondary is not None, "MAS leave dialog must handle Discard")
    require(
        "ClearMasDraft(session);" in secondary.group(1)
        and "Save" not in secondary.group(1),
        "Discard must clear the draft without saving",
    )
    require(
        confirm.rfind("return false;") > confirm.find("ContentDialogResult.Secondary"),
        "Continue editing must keep the draft and cancel navigation",
    )

    can_write = re.search(
        r"private\s+bool\s+CanWriteMasDraft\s*\([^)]*\)\s*=>\s*(.*?);",
        draft,
        re.S,
    )
    require(can_write is not None, "CanWriteMasDraft guard was not found")
    can_write_text = collapse_ws(mask_csharp(can_write.group(1), keep_strings=True))
    for token in (
        "_isPageLoaded",
        "App.MainWindow is not null",
        "VM.CanEdit",
        "!VM.IsRunning",
        "ReferenceEquals(_masDraft, session)",
        "IsSettingsTarget(session.Target)",
        "session.Matches(session.Target)",
    ):
        require(token in can_write_text, f"MAS write guard lost `{token}`")

    matches_decl = re.search(
        r"\binternal\s+bool\s+Matches\s*\(TaskConfig task\)\s*=>\s*(.*?);",
        draft,
        re.S,
    )
    require(matches_decl is not None, "MAS draft identity check Matches was not found")
    matches = collapse_ws(
        mask_csharp(matches_decl.group(1), keep_strings=True)
    )
    for token in (
        "ReferenceEquals(Target, task)",
        "_pluginName",
        "_scriptPath",
        "_storedProfileJson",
    ):
        require(token in matches, f"MAS draft identity check lost `{token}`")

    save = method_code(draft, "SaveMasDraftInternalAsync")
    require_in_order(
        save,
        "await session.PrepareForCommitAsync()",
        "targetTask.SetMasProfileJson(json);",
        "VM.SaveConfig()",
        where="SaveMasDraftInternalAsync",
    )
    rollback = re.search(
        r"if \(LibraryOwner is not null \? !LibraryOwner\.PersistDraft\(\) : !VM\.SaveConfig\(\)\) \{(.*?)\}",
        save,
    )
    require(
        rollback is not None
        and "targetTask.MasProfileJson = previousProfile;" in rollback.group(1),
        "a failed disk save must restore the previous in-memory MAS value",
    )
    require(
        re.search(
            r"catch \(Exception error\) \{\s*targetTask\.MasProfileJson = previousProfile;",
            save,
        ),
        "an exception while saving disk must also restore the previous MAS value",
    )

    finish = method_code(settings, "FinishSettingsEditAsync")
    require_in_order(
        finish,
        "CommitPendingFormEdits()",
        "FlushTaskToggles();",
        "ConfirmMasDraftLeaveAsync()",
        "MasGroupHost.Content = null;",
        "ClearSubtaskEditState();",
        where="FinishSettingsEditAsync",
    )

    leave = method_code(settings, "TryLeaveScriptSettingsAsync")
    require_in_order(
        leave,
        "if (!await FinishSettingsEditAsync()) return false;",
        "CloseSettingsView();",
        "FocusSettings(OpenSettingsButton, _quickScroll);",
        where="TryLeaveScriptSettingsAsync",
    )

    target = re.search(
        r"private\s+bool\s+IsSettingsTarget\s*\(TaskConfig task\)\s*=>\s*(.*?);",
        settings,
        re.S,
    )
    require(target is not None, "IsSettingsTarget guard was not found")
    target_text = collapse_ws(mask_csharp(target.group(1), keep_strings=True))
    for token in (
        "task.IsScriptTask",
        "VM.Tasks.Contains(task)",
        "VM.ScopeTasks.Contains(task)",
        "ReferenceEquals(VM.SelectedTask, task)",
        "task.ChannelId == _settingsChannel",
    ):
        require(token in target_text, f"settings target check lost `{token}`")

    switch_task = method_code(settings, "OnSettingsTaskChanged")
    require_in_order(
        switch_task,
        "if (!await FinishSettingsEditAsync())",
        "VM.SelectedTask = target;",
        where="OnSettingsTaskChanged",
    )
    require(
        "target.ChannelId != _settingsChannel" in switch_task,
        "task switching must stay inside the original channel",
    )

    manual_save = method_code(page, "OnManualSaveClicked")
    require_in_order(
        manual_save,
        "var savingMas = HasMasDraft;",
        "await SaveScriptSettingsDraftAsync()",
        "VM.SaveConfig()",
        where="OnManualSaveClicked",
    )
    require(
        "if (!await SaveScriptSettingsDraftAsync() || savingMas) return;" in manual_save,
        "a manual MAS save must not immediately save the whole task form a second time",
    )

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
        r"case nameof\(MainViewModel\.ScopeTasks\):(.*?)\bbreak;",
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
        "page1.MasGroupHost.Visibility",
        "page1.LogSection.Visibility",
        "page1.TaskTiming.Visibility",
        "page1.AdvancedRoot.IsExpanded = true",
        "page1.WindowKeywordsBox.Text",
    ):
        require(token in selftest, f"existing in-app UI selftest lost `{token}`")


def test_task_workspace_navigation_and_events() -> None:
    nav = ET.parse(VIEWS / "MainWindow.xaml").getroot()
    tags = [item.get("Tag") for item in nav.iter() if item.tag.endswith("}NavigationViewItem")]
    window = read_text(VIEWS / "MainWindow.xaml.cs")
    for tag in ("task-library", "daily-orchestration", "weekly-orchestration", "date-orchestration", "tasks"):
        require(tags.count(tag) == 1, f"navigation item missing or duplicated: {tag}")
        require(f'case "{tag}":' in window, f"missing page route for {tag}")
    require("ContentFrame.Navigate(typeof(Views.TaskWorkspacePage), tag)" in window,
            "the library and calendar must share the workspace")
    require("ContentFrame.Navigate(typeof(Views.TasksPage))" in window, "legacy queue route lost")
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


def test_library_owns_editor_target() -> None:
    adapter = read_text(VIEWS / "TasksPage.LibraryEditor.cs")
    library = read_text(VIEWS / "TaskWorkspacePage.Library.cs")
    catalog = read_text(VIEWS / "TasksPage.ScriptCatalog.cs")
    require("LibraryOwner is null ? VM.SelectedTask : LibraryOwner.Draft" in adapter,
            "the library must never fall through to the legacy selection")
    require("LibraryOwner.CreateDraft(added, false)" in catalog and "ScriptSetup.NewScript(project" in catalog,
            "both catalog paths must support independent creation")
    for forbidden in ("VM.SelectedTask =", "VM.AddTaskRelativeToSelection(", "VM.SaveConfig(", "VM.Start("):
        require(forbidden not in library, f"library touched the legacy queue via {forbidden}")
    require_in_order(method_code(library, "ImportAsync"), "VM.PreviewCalendarImport(",
                     "VM.BackupCalendarImport()", "VM.CalendarPlans.SaveImport(", "VM.RefreshCalendarClock()",
                     where="calendar import")
    require_in_order(method_code(library, "PersistDraft"), "_library.Save()", "VM.RefreshCalendarClock()",
                     where="library save")


def test_calendar_editor_and_start_are_separate() -> None:
    calendar = read_text(VIEWS / "TaskWorkspacePage.Calendar.cs")
    queues = read_text(VIEWS / "TaskWorkspacePage.Queues.cs")
    save = method_code(calendar, "SaveCalendarAsync")
    require_in_order(save, "_calendar.Save()", "VM.RefreshCalendarClock()", where="calendar save")
    require("StartCalendarSlotAsync(" not in save, "saving must never dispatch tasks")
    start = method_code(calendar, "StartAsync")
    require_in_order(start, "!IsToday", "!_calendar.Document.CalendarMode", "_calendar.IsDirty",
                     "current.Revision != revision", "VM.PreviewCalendarSlot(", "await Ask(", "VM.StartCalendarSlotAsync(",
                     where="explicit calendar start")
    require("VM.ScopeTasks" not in queues and "VM.SelectedScope" not in queues,
            "calendar task choices must be independent of the legacy queue")
    for token in ("_calendar.Document.Library", "VM.CalendarTargetKey(", "AcceptDrop(", "WaitAsync(", "FinishAsync("):
        require(token in queues, f"calendar queue controls lost {token}")


def test_workspace_mode_refresh_and_claim_preview() -> None:
    window = method_code(read_text(VIEWS / "MainWindow.xaml.cs"), "SwitchWorkspaceAsync")
    require_in_order(window, "workspace.SwitchPageAsync", "_currentTag = tag", "SyncWallpaperVeilAndRunBar()", "UpdateCurrentChannelButton()", where="workspace navigation")
    home = method_code(read_text(VIEWS / "HomePage.xaml.cs"), "RefreshTaskListsAndCta")
    require_in_order(home, "ShowCalendarTasks()", "return;", "HeroStartLabel.Text", "DrawerTasksLabel.Text", "ToolTipService.SetToolTip", where="legacy home restoration")
    start = method_code(read_text(VIEWS / "TaskWorkspacePage.Calendar.cs"), "StartAsync")
    require_in_order(start, "CalendarStore.IsOccupied", "remaining.Count == 0", "remaining.Select", "VM.PreviewCalendarSlot", "await Ask(", "VM.StartCalendarSlotAsync(", where="claim-aware confirmation")


TESTS = (
    ("workspace mode refresh and occupied-channel preview", test_workspace_mode_refresh_and_claim_preview),
    ("workspace navigation, XAML handlers and draft guards", test_task_workspace_navigation_and_events),
    ("independent task library and migration", test_library_owns_editor_target),
    ("calendar editing and explicit dispatch", test_calendar_editor_and_start_are_separate),
    ("TasksPage.xaml keeps orchestration and adds inline settings", test_xaml_keeps_orchestration_and_adds_inline_settings),
    ("script settings use the same page at full width", test_same_page_layout_is_full_width),
    ("entry points use OpenScriptSettings and the old MAS dialog is gone", test_entry_points_and_old_mas_dialog_removal),
    ("settings groups route correctly and isolate MAS tasks", test_group_routes_and_mas_isolation),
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
