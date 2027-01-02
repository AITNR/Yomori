"""Regression checks for the task library, calendar and legacy TasksPage.

This script is intentionally read-only and needs no build or running application:

    python winui3/tests/verify_tasks_script_settings.py
"""

from __future__ import annotations

import re
import sys
from functools import lru_cache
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
    root = ET.parse(VIEWS / "TaskEditorControl.xaml").getroot()
    named = {el.attrib[XAML_NAME]: el for el in root.iter() if XAML_NAME in el.attrib}
    required = ("FormHost", "TaskNameBox", "TimeoutBox", "TimeoutActionBox", "BasicSection", "JudgeSection", "AdvancedRoot",
                "AdvancedSection", "LogSection", "ScriptPathBox", "ArgsBox", "WaitModeBox", "ExternalLogViewBox",
                "ExternalLogEncodingBox", "WindowKeywordsBox", "SubtaskFormHost", "SubtaskKindBox", "SubtaskScriptPathRow",
                "SubtaskDelayBox", "SubtaskArgsBox", "SubtaskScreenshotPanel", "SubtaskScreenshotButton",
                "SubtaskProfilePanel", "TaskTiming", "SettingsSteps", "LibraryStepControls")
    require(all(name in named for name in required), f"independent editor lost controls: {[n for n in required if n not in named]}")
    for removed in ("ScopeList", "TaskList", "LegacyRunPanel", "CompactLegacyScopePicker"):
        require(removed not in named, f"retired queue leaked into independent editor: {removed}")
    source = "\n".join(read_text(file) for file in VIEWS.glob("TaskEditorControl*.cs"))
    for element in root.iter():
        for event in ("Click", "SelectionChanged", "KeyDown", "LostFocus", "TextChanged", "ValueChanged"):
            handler = element.get(event)
            if handler and not handler.startswith("{"):
                require(re.search(r"\b" + re.escape(handler) + r"\s*\(", source), f"missing handler {handler}")

def test_same_page_layout_is_full_width() -> None:
    xml = read_text(VIEWS / "TaskWorkspacePage.xaml")
    page = read_text(VIEWS / "TaskWorkspacePage.Library.cs")
    adapter = read_text(VIEWS / "TaskEditorControl.LibraryEditor.cs")
    require('x:Name="FormSlot"' in xml and 'x:Name="Detail"' in xml, "workspace owns the detail panel")
    require_in_order(method_code(page, "OpenGroup"), "if (_form.LibraryBusy || Draft is null) return;",
                     "TaskCompatibilityGuard.IsLegacyMasTask(Draft)", "FormSlot.Visibility = Visibility.Visible;",
                     "_form.EditLibraryGroup(group)", where="independent settings use same detail")
    require("EditorTask => LibraryOwner?.Draft" in adapter, "detail form can never fall back to a queue")
    require("ScopeList" not in read_text(VIEWS / "TaskEditorControl.xaml"), "editor cannot mount hidden queue")


def test_entry_points_and_legacy_task_guards() -> None:
    library = read_text(VIEWS / "TaskWorkspacePage.Library.cs")
    editor = read_text(VIEWS / "TaskEditorControl.LibraryEditor.cs")
    require_in_order(method_code(library, "OpenGroup"), "TaskCompatibilityGuard.IsLegacyMasTask(Draft)",
                     "ShowLegacyTaskNotice();", "return;", "_form.EditLibraryGroup(group)", where="open group refuses obsolete MAS")
    require_in_order(method_code(editor, "EditLibraryGroup"), "EditorTask is not", "TaskCompatibilityGuard.IsLegacyMasTask(task)",
                     "LibraryOwner.ShowLegacyTaskNotice();", "return;", "SyncForm();", where="form entry guard")
    require("TaskCompatibilityGuard.IsLegacyMasTask" in read_text(APP / "Services/TaskLibrarySession.cs"),
            "migration-compatible definition cannot be re-enabled implicitly")


def test_settings_group_routes_and_legacy_isolation() -> None:
    editor = read_text(VIEWS / "TaskEditorControl.ScriptSettings.cs")
    sync = method_code(editor, "SyncSettingsSections")
    for token in ("TaskTiming.Visibility = Show(host);", "TaskTimeoutSettings.Visibility = Show(host);",
                  "TaskNameBox.Visibility = Show(script || host);", "BasicSection.Visibility = JudgeSection.Visibility = Show(script);",
                  "AdvancedRoot.Visibility = AdvancedSection.Visibility = Show(host);",
                  'LogSection.Visibility = Show(_settingsGroup == "log");',
                  'SettingsSteps.Visibility = Show(_settingsGroup == "subtask");'):
        require(token in sync, f"independent settings section lost {token}")
    require("!IsSettingsTarget(task)" in method_code(editor, "EnterSettingsGroup"),
            "group change requires original current draft")


# Task-specific member selection also covers explicit interface implementations and
# WinUI event handlers written as "=> await WithDialog(async () => { ... })".
# Keep the shared C# helpers above unchanged for their other importers.
_MODELS = APP / "ViewModels"
_HOST = APP.parent / "Yomori.Host"
_WINDOWS = APP.parent / "Yomori.Infrastructure.Windows"
_TASKS = _MODELS / "HostPageModels.Tasks.cs"
_PREVIEW = _MODELS / "HostPageModels.Tasks.Preview.cs"
_BOARD = VIEWS / "DailyOrchestrationPage.xaml.cs"
_PLAN = VIEWS / "DailyOrchestrationPage.Plan.cs"
_LIBRARY = VIEWS / "TaskWorkspacePage.Library.cs"
_WINDOW = VIEWS / "MainWindow.xaml.cs"
_GUARD = VIEWS / "MainWindow.ScriptSettings.cs"


def _task_code(source: str) -> str:
    # Restore only simple argument values such as "preflight". A diagnostic,
    # commented-out statement or raw string containing a call is never evidence.
    visible = mask_csharp(source, keep_strings=True)
    masked = list(mask_csharp(visible))
    for m in re.finditer(r'"(?:[\w.-]*|\*)"', visible):
        masked[m.start():m.end()] = m[0]
    code = "".join(masked)
    require(not re.search(r"(?m)^\s*#\s*(?:if|elif|else|endif)\b|\bif\s*\(\s*false\b", code),
            "task contract: review conditional or inactive code before accepting a call")
    return collapse_ws(code)


@lru_cache(maxsize=12)
def _task_mask(source: str) -> str:
    # Cache by contents, never by filename. An in-memory edit must invalidate the mask.
    return mask_csharp(source)


def _task_member(path: Path, name: str) -> str:
    source = read_text(path)
    masked = _task_mask(source)
    declarations = list(re.finditer(rf"^    [a-zA-Z][^;{{}}=\n]*? {re.escape(name)}\s*\(", masked, re.M))
    require(len(declarations) == 1, f"{path.name}: expected one declaration of {name}")
    close = matching_delimiter(masked, declarations[0].end() - 1, "(", ")")
    require(close >= 0, f"{name}: invalid parameter list")
    start = close + 1
    while masked[start].isspace():
        start += 1
    if masked.startswith("=>", start):
        # Single-expression members end at the first top-level semicolon.
        end = start + 2
        while end < len(masked) and masked[end] != ";":
            if masked[end] in "({[":
                end = matching_delimiter(masked, end, masked[end], {"(": ")", "{": "}", "[": "]"}[masked[end]])
                require(end >= 0, f"{name}: unbalanced expression")
            end += 1
        require(end < len(masked), f"{name}: missing expression terminator")
    else:
        require(masked[start] == "{", f"{name}: missing block")
        end = matching_delimiter(masked, start, "{", "}")
        require(end >= 0, f"{name}: unbalanced block")
    return _task_code(source[start:end + 1])


def _task_steps(path: Path, name: str, *steps: str) -> str:
    code = _task_member(path, name)
    require_in_order(code, *steps, where=f"{path.name} {name}")
    return code


def _check_editor_write() -> None:
    _task_steps(_TASKS, "TaskCheck", "TaskCurrentBasis()", "basis != _taskBasis", "revision != basis.Revision",
                "_taskEditors.TryGetValue(editor, out var original)", "original != basis", "throw TaskConflict()", "!TaskEditable")
    _task_steps(_TASKS, "TaskEditAsync", 'TaskWriteAsync(basis, new("task-edit", Guid.NewGuid(), basis.Revision, target,',
                'Version: basis.Version, TaskEdit: change), accept)')
    write = _task_steps(_TASKS, "TaskWriteAsync", "if (TaskCheck(basis.Revision) != basis) throw TaskConflict();",
                        'SetDraft("tasks.write", true)', 'CheckTaskReply(await _session.SendForEpochAsync(command, basis.Epoch))',
                        "current.Epoch != basis.Epoch", "reply.Position.Epoch != basis.Epoch", "reply.Revision != current.Revision",
                        "current.Version != basis.Version", "throw TaskConflict()", "await TaskEnsureReadAsync(current);",
                        "if (!TaskReady || current != _taskBasis) throw TaskConflict();", "accept?.Invoke(reply);",
                        'finally', 'SetDraft("tasks.write", false)')
    require(write.count("SendForEpochAsync(") == 1, "a lost editor receipt must never trigger resubmission")
    _task_steps(_HOST / "HostState.cs", "DispatchAsync", 'case "task-edit": return Write(id, c, false, peer);')
    _task_steps(_HOST / "HostState.cs", "Write", 'case "task-edit": key = _calendar.ApplyTaskEdit(c, Today); break;')
    edit = _task_steps(_WINDOWS / "CalendarTaskEditor.cs", "ApplyTaskEdit", "!TaskEditorWire.ValidEnvelope(command)",
                       "config.Version != command.Version", "config.PinCurrent()", "var before = Read();",
                       "revision != command.Revision", "switch (edit.Kind)")
    require('case "start"' not in edit and ".Claim(" not in edit, "task edits cannot dispatch")


def _check_library_save() -> None:
    persist = _task_steps(_LIBRARY, "PersistDraftAsync", "if (_savingLibrary || !CanEditLibrary || !IsLoaded) return false;",
                          "var library = _library;", "_savingLibrary = true;", "string.IsNullOrWhiteSpace(Draft.Name)",
                          "if (!await ConfirmDraftPolicyAsync(Draft, Selected?.Task) || !IsLoaded || generation != _loadGeneration ||",
                          "!ReferenceEquals(library, _library) || !CanEditLibrary) return false;", "await VM.SaveTaskAsync(_library);",
                          "if (!IsLoaded || generation != _loadGeneration || !ReferenceEquals(library, _library)) return false;",
                          "if (!_calendar.IsDirty) _calendar = VM.CreateCalendarEditor();", "var committed = _form.CommitLibraryFields();",
                          "if (!committed || _library.IsDirty || _form.PendingLibraryInput)", "return false;", "return true;",
                          "catch (Exception ex)", "return false;", "finally", "_savingLibrary = false;", "TrackDraft();")
    require(persist.count("VM.SaveTaskAsync(") == 1 and "_library.Discard(" not in persist, "one guarded draft submission")
    _task_steps(_TASKS, "ICalendarPage.SaveTaskAsync", "TaskCheck(library.Document.Revision, library)",
                "var submitted = editing.Clone();", "TaskEditorWire.Pack(submitted)",
                'TaskEditAsync(basis, new("save", data), library.SelectedId, reply =>', "reply.Revision != basis.Revision + 1",
                "string.IsNullOrWhiteSpace(reply.ObjectId)", "throw TaskConflict();",
                "library.AcceptSaved(editing, submitted, reply.ObjectId, reply.Revision.Value);")
    _check_editor_write()


def _check_calendar_save() -> None:
    _task_steps(_TASKS, "ICalendarPage.SaveCalendarAsync", "var doc = editor.Document;", "TaskCheck(doc.Revision, editor)",
                "Revision = doc.Revision, Daily = doc.Daily, Week = doc.Week, Days = doc.Days, Bindings = doc.Bindings }.Copy()",
                'TaskEditAsync(basis, new("rules", TaskEditorWire.Pack(rules)), accept: r => TaskAdopt(editor, basis, r, rules))')
    _task_steps(_TASKS, "TaskAdopt", "if (reply.Revision != before.Revision + 1) throw TaskConflict();",
                "if (rules != null) editor.AcceptSaved(rules, reply.Revision.Value);", "_taskEditors.AddOrUpdate(editor, TaskCurrentBasis())")
    _task_steps(_WINDOWS / "CalendarTaskEditor.cs", "ApplyTaskEdit", 'case "rules":',
                "rules.Revision != revision", "rules.Library is not { Count: 0 }", "rules.Runs is not { Count: 0 }",
                "ValidateEditorRules(before, rules);", "rules.CalendarMode = before.CalendarMode;", "rules.Library = before.Library;",
                "Persist(rules, revision); break;")
    _check_editor_write()


def _check_preflight_and_start() -> None:
    check = _task_steps(_PREVIEW, "ICalendarPage.CheckCalendarSlotAsync", "_taskPreview = null;", "TaskCheck(doc.Revision)",
                        "var key = DailyCalendar.Key(day);", "if (key != Current?.TodayKey) throw TaskConflict();",
                        'CheckTaskReply(await _session.QueryAsync(new("preflight", Revision: basis.Revision, Target: slot.Id, '
                        'Channel: channelId, Scope: key, Version: basis.Version)))',
                        "reply.Position.Epoch != basis.Epoch || TaskCheck(doc.Revision) != basis || key != Current?.TodayKey",
                        "reply.Checks is not { Length: > 0 } checks", "channelId != null && r.Channel != channelId",
                        "!slot.Queues.Any(q => q.Enabled && q.ChannelId == r.Channel)", "throw TaskConflict();",
                        "checks.Where(r => r.Problem != null)", "if (blocked.Count == 0) _taskPreview = new(basis, key, slot.Id, channelId);",
                        "return new(blocked.Count == 0 ? checks.Length : 0,")
    start = _task_steps(_PREVIEW, "ICalendarPage.StartCalendarSlotAsync", "TaskCheck(expectedRevision)", "DailyCalendar.Key(day)",
                        "if (_taskPreview != new TaskPreview(basis, key, slotId, channelId) || key != Current?.TodayKey || _session.HasDrafts)",
                        "throw TaskConflict();", "_taskPreview = null;",
                        'CheckTaskReply(await _session.SendForEpochAsync(new("start", Guid.NewGuid(), basis.Revision, slotId, '
                        'Channel: channelId, Scope: key, Version: basis.Version), basis.Epoch))',
                        "if (reply.Run is not { } run) throw")
    require("SendForEpochAsync(" not in check and start.count("SendForEpochAsync(") == 1 and
            all(t not in check + start for t in (".Runs", "IsOccupied(", "HasRuns(")),
            "manual preview is read-only and one matching preflight permits exactly one start, including reruns")


def _check_board_run() -> None:
    root = ET.parse(VIEWS / "DailyOrchestrationPage.xaml").getroot()
    require(any(e.get(XAML_NAME) == "RunButton" and e.get("Click") == "OnPreview" for e in root.iter()),
            "the visible orchestration button must open the whole-slot preflight")
    run = _task_steps(_BOARD, "OnPreview", "=> await WithDialog(async () =>", "if (!Single || _day != Today || Dirty || !Editable) return;",
                      "var saved = VM.ReadCalendar();", "saved.Revision != _editor.Document.Revision", "ReportConflict(); return;",
                      "var selected = SelectedSlot();", "saved.Resolve(_day)", "Ids.Equals(candidate.Id, selected.Id)",
                      "if (slot is null) { ReportConflict(); return; }", "var preview = await VM.CheckCalendarSlotAsync(saved, slot, _day);",
                      "if (!IsLoaded) return;", 'preview.ReadyChannels == 0 ? "" : "确认运行"',
                      "if (await DialogHelper.ShowAsync(check) != ContentDialogResult.Primary || !IsLoaded) return;",
                      "await VM.StartCalendarSlotAsync(_day, slot.Id, saved.Revision);", "ReadCurrent(preserveSlot: true);")
    require(run.count("StartCalendarSlotAsync(") == run.count("CheckCalendarSlotAsync(") == 1 and
            all(t not in run for t in (".Runs", "IsOccupied(", "HasRuns(", "PreviewCalendarSlotDetail(")),
            "manual board rerun never filters individual channels or occupied history")
    _check_preflight_and_start()


def _check_workspace_run() -> None:
    calendar = VIEWS / "TaskWorkspacePage.Calendar.cs"
    _task_steps(calendar, "RenderCalendar", "if (IsToday && slots.Count > 0)", "() => StartAsync(null)")
    _task_steps(VIEWS / "TaskWorkspacePage.Queues.cs", "QueueCard", "if (IsToday)", "() => StartAsync(q.ChannelId)")
    run = _task_steps(calendar, "StartAsync", "if (!IsToday || !_calendar.Document.CalendarMode || _calendar.IsDirty)", "return;",
                      "var revision = _calendar.Document.Revision;", "var current = VM.ReadCalendar();",
                      "if (current.Revision != revision)", "return;", "var slot = Slots[_slotIndex];",
                      "var preview = await VM.CheckCalendarSlotAsync(current, slot, _date, channelId: channel);",
                      "if (preview.ReadyChannels == 0)", "return;", "q.Enabled && (channel == null ||",
                      "!preview.Blocked.ContainsKey(id)", "if (!Yes(await Ask(", "Text = preview.Message", "))) return;",
                      "await VM.StartCalendarSlotAsync(_date, slot.Id, revision, channel);")
    require(run.count("StartCalendarSlotAsync(") == run.count("CheckCalendarSlotAsync(") == 1 and
            all(t not in run for t in (".Runs", "IsOccupied(", "HasRuns(", "remaining")),
            "workspace start must not skip occupied channels or send twice")
    _check_preflight_and_start()


def _check_header_review() -> None:
    shell = _MODELS / "HostPageModels.ShellCommands.cs"
    start = _task_steps(shell, "IWindowRunPanel.StartCalendarSlotAsync",
                        "if (automatic || policy != ChannelLaunchPolicy.CalendarConnect || !ShellCanStart",
                        "basis.Revision != expectedRevision", "_session.HasDrafts || !stillCurrent()) return stale;",
                        "bool Valid() => !_detached && ShellWritable && !_session.HasDrafts && stillCurrent() && StillCurrent(basis, Current)",
                        "basis.TodayKey == DailyCalendar.Key(day)", "if (!Valid()) return stale;",
                        "ResolveForExecution(day, executionScope).SingleOrDefault(s => s.Id == slotId)", "if (slot == null) return stale;",
                        'CalendarExecutionScope.Daily => "daily"', 'CalendarExecutionScope.Weekly => "weekly"',
                        'var check = new Command("preflight", Revision: expectedRevision, Target: slotId, Name: rule, Channel: channelId, '
                        'Scope: basis.TodayKey, Version: basis.Profile.Version);', "var reply = await _session.QueryAsync(check);",
                        "if (reply.Error is { } error) return ShellError(error);", "if (!Valid() || reply.Position.Epoch != basis.Position.Epoch",
                        "reply.Checks is not { Length: > 0 } rows", "channelId != null && r.Channel != channelId",
                        "!slot.Queues.Any(q => q.Enabled && q.ChannelId == r.Channel)", "Count() != rows.Length) return stale;",
                        "bool ready = rows.All(r => r.Problem == null && r.Steps > 0);", "var confirm = new ContentDialog",
                        'PrimaryButtonText = ready ? "开始执行" : ""', "DefaultButton = ContentDialogButton.Close",
                        "if (await DialogHelper.ShowAsync(confirm) != ContentDialogResult.Primary || !ready) return",
                        "if (!Valid()) return stale;",
                        'await _session.SendForEpochAsync(check with { Method = "start", Operation = Guid.NewGuid() }, basis.Position.Epoch);')
    require(start.count("_session.Send") == 1 and start.count('"start"') == 1 and '"start"' not in start[:start.index("ShowAsync(confirm)")],
            "only the reviewed preflight may be submitted once, after explicit foreground confirmation")


def _check_host_dispatch() -> None:
    host = _HOST / "HostState.cs"
    calendar = _WINDOWS / "LocalCalendar.cs"
    _task_steps(host, "DispatchAsync", 'case "preflight": return Preflight(id, c);', 'case "start": return Write(id, c, false, peer);')
    _task_steps(host, "TickAsync", 'Write(Guid.NewGuid(), new Command("start", Guid.NewGuid(), revision, slot), true)')
    _task_steps(host, "Preflight", "c.Operation != Guid.Empty", "c.Version != _config.Version", "_config.WizardPending",
                "_active.HasValue", "_calendar.Preflight(c.Target, c.Revision, _clock.GetLocalNow(), c.Channel, c.Scope, c.Name)")
    _task_steps(host, "Write", 'case "start":', "_owner.Start(batch, c.Target ??", "revision, automatic, plans =>",
                "FinishAsync(b, result), c.Channel, c.Scope, c.Name,")
    _task_steps(APP.parent / "Yomori.Application/RunOwner.cs", "Start",
                "calendar.Claim(batch, slot, revision, automatic, clock.GetLocalNow(), channel, day, rule)")
    select = _task_steps(calendar, "SelectQueues", "config.CheckCurrent();", "day != null && day != today.ToString(",
                         'null or "date" => CalendarExecutionScope.Date', '"weekly" when !automatic => CalendarExecutionScope.Weekly',
                         '"daily" when !automatic => CalendarExecutionScope.Daily',
                         "CalendarCoordinator.ValidateCalendarStart(doc, today, slot, revision, automatic, now, scope, out var selected)",
                         "q.Enabled && (channel == null || q.ChannelId == channel)")
    preflight = _task_steps(calendar, "Preflight", "SelectQueues(slot, revision, false, now, channel, day, rule)",
                            'Prepare(queue, doc, "", slot)', "new QueueCheck(queue.ChannelId, work.Steps.Count, null,")
    require(all(t not in select + preflight for t in ("IsOccupied(", ".Runs", ".Claim(", "TryClaimMany(")),
            "preflight cannot claim or suppress a manual rerun")
    _task_steps(calendar, "Claim", "SelectQueues(slot, revision, automatic, now, channel, day, rule)",
                "Prepare(queue, doc, batch, slot, today, automatic)", "CalendarSchedule.Claim<Work>(plans, today, selected,",
                "_store.TryClaimMany(pending.Select(p => p.Run).ToArray(), revision, allowHistoricalRepeat: !automatic, requireAll: true,",
                "if (claims.Claims.Count != plans.Length) throw", "CalendarCoordinator.CanContinueClaim(persisted, revision, pair.Run.Token,")
    _check_stored_claims()
    _task_steps(calendar, "Prepare", "config.CheckChannel(channel,", 'endpoint.Readiness() == "offline"',
                "waitSeconds = endpoint.WaitForAgentSeconds;", "connect = automatic && _agents.AllowAutoConnect && endpoint.AutoConnectHost != null;",
                "if (connect) _ = config.AutomaticTarget(channel);", "item = ResolvePaths(doc, item, channel);")
    _task_steps(calendar, "Persist", "document.Revision != revision", "_store.Save(document, revision)",
                "_store.SaveGuarded(document, revision, stillCurrent)", "throw new InvalidOperationException(",
                "_scheduler.AdvanceCalendarGeneration(reload: true);")
    _task_steps(_WINDOWS / "TaskPaths.cs", "ResolvePaths", "doc.Bindings.Where(b => SameScope(b, item.Id, channel))",
                "rows[0].TargetKey != config.BindingTarget(channel)", "throw new InvalidOperationException(", "copy.Task.ScriptPath = path;")


def _check_tray_stop() -> None:
    menu = _task_steps(APP / "Services/TrayIcon.cs", "ShowMenu", "if (WorkspaceMenu)", "WorkspaceControls?.Invoke()",
                       "stopBatch = controls?.Stop;", "CommandStopBatch,", "enabled: stopBatch != null", "TrayNative.TrackPopupMenu(",
                       "case CommandStopBatch when WorkspaceMenu && _installed && !_disposed && _trayIconId == iconId:",
                       "stopBatch?.Invoke(); break;", "case CommandStartStop when !WorkspaceMenu:")
    require(menu.count("WorkspaceControls?.Invoke()") == 1 and menu.count("stopBatch?.Invoke()") == 1,
            "tray commands must use the popup's original capture")
    tray = _HOST / "HostState.Tray.cs"
    read = _task_steps(tray, "ReadTrayMenu", "if (!_gate.Wait(0))", "var (status, target) = TrayStateLocked();",
                       "if (target is not { } expected) return (status, null);", "() => TryStopFromTray(expected)", "_gate.Release();")
    _task_steps(tray, "TrayStateLocked", "_entries.Values.Any(Unresolved)", "_active is not Guid op", "run.Operation != op",
                "run.Batch != _owner.ActiveBatch", "pending == 0 || stopping == pending", "new TrayTarget(op, run.Batch)")
    stop = _task_steps(tray, "TryStopFromTray", "if (!_gate.Wait(0)) return false;",
                       "if (TrayStateLocked().Target != expected || !_owner.Stop(expected.Batch, null)) return false;",
                       'Changed("stop-requested", expected.Batch);', "_gate.Release();")
    bridge = _task_steps(_WINDOWS / "WorkspaceTray.cs", "Run", "var (status, stop) = readMenu();", "if (stop == null)",
                         "if (stop()) return;", "WorkspaceMenu = true, WorkspaceControls = ReadControls", "tray.ShowRequested += (_, _) => Open(null)")
    require(stop.count("_owner.Stop(") == 1 and all(t not in read + stop + menu + bridge for t in
            ('"start"', '_owner.Start(', 'StartCalendarSlotAsync(', 'StartStopRequested +=', 'StartScopeAsync(')),
            "the tray must not silently start a new batch")


def _check_tray_review() -> None:
    program = _task_code(read_text(_HOST / "Program.cs"))
    require_in_order(program, 'args.Contains("--tray") ? new WorkspaceTray(workspaceId, state.ReadTrayMenu,',
                     'state.ReadTrayStartReview) : null;', where="single paired tray callbacks")
    state = _HOST / "HostState.TrayStart.cs"
    _task_steps(state, "CanReviewTodayLocked", "!ExitBusy && !_maintenance && !ShutdownPending",
                "!_autoExit.HasValue && !_autoClosing.HasValue && !_config.WizardPending && (_allowLocal || _agent != null)")
    review = _task_steps(state, "ReadTrayStartReview", "if (!_gate.Wait(0)) return null;", "if (!CanReviewTodayLocked()) return null;",
                         "var position = Position; var version = _config.Version; var day = Today;", "int used = 0;", "return () =>",
                         "if (Interlocked.Exchange(ref used, 1) != 0 || !_gate.Wait(0)) return null;",
                         "if (!CanReviewTodayLocked() || Position != position || _config.Version != version || Today != day) return null;",
                         "return position.Epoch;", "_gate.Release();", "_gate.Release();")
    _task_steps(APP / "Services/TrayIcon.cs", "ShowMenu", "var iconId = _trayIconId;", "if (WorkspaceMenu)",
                "if (stopBatch == null) reviewToday = WorkspaceStartReview?.Invoke();", "CommandReviewToday,", "enabled: reviewToday != null",
                "TrayNative.TrackPopupMenu(", "case CommandReviewToday when WorkspaceMenu && _installed && !_disposed && _trayIconId == iconId:",
                "reviewToday?.Invoke(); break;")
    _task_steps(_WINDOWS / "WorkspaceTray.cs", "Run", "WorkspaceStartReview = ReadStartReview", "var review = readStartReview?.Invoke();",
                "if (review == null) return null;", "if (review() is Guid epoch && epoch != Guid.Empty) { Open(null, epoch); return; }",
                'ArgumentList = { "--host-workspace", id.ToString("N") }', 'else if (reviewEpoch is Guid epoch)',
                'info.ArgumentList.Add("--review-today"); info.ArgumentList.Add(epoch.ToString("N"));', "Process.Start(info)")
    _task_steps(APP / "StartupRouting.cs", "TryParseDesktop", 'args is not ["--host-workspace", var id, ..]',
                'args.Length is not (2 or 4)', 'workspace == Guid.Empty) return false;', 'if (args[2] == "--review-today")',
                'if (args[3].Length != 32 || !Guid.TryParseExact(args[3], "N", out var epoch) || epoch == Guid.Empty) return false;',
                'activation = new(workspace, ReviewEpoch: epoch); return true;')
    activation = _task_steps(APP / "App.xaml.cs", "ActivateAsync", "if (retry || intent.ReviewEpoch.HasValue)",
                             "if (!_activationGate.Wait(0)) return;", "if (intent.ReviewEpoch.HasValue && (!intent.IsValid || !MainWindow.PrepareTrayStartReview())) return;",
                             "await HostMigration.ResolveAsync(root, intent.Workspace, ct)", "requested != Session.WorkspaceId",
                             "!await HostMigration.MatchesAsync(requested, ct)", "return;",
                             "await Session.StartAsync(allowLaunch: intent.Workspace == null, ct: ct);", "if (intent.ReviewEpoch is Guid reviewEpoch)",
                             "Session.WorkspaceId != intent.Workspace || !Session.Connected || Session.Current?.Position.Epoch != reviewEpoch",
                             "return;", "await window.ReviewTodayFromTrayAsync(reviewEpoch, ct); return;")
    window = VIEWS / "MainWindow.TrayStart.cs"
    _task_steps(window, "PrepareTrayStartReview", "if (!_windowQueue.HasThreadAccess || TrayReviewClosing) return false;",
                "RestoreFromTray();", "if (CalendarRequestClean && !App.Session.HasDrafts && !App.Session.HasPending && !_headerDrive && !VM.SkyBusy)",
                "return true;", "return false;")
    _task_steps(window, "TrayReviewCurrent", "ReferenceEquals(this, App.MainWindow) && !TrayReviewClosing",
                "MstscaxCaptureView.IsForeground(this) && !_headerDrive && !VM.SkyBusy", "!TryGetTaskSettingsDraftPage(out _)",
                "planner.ExternalExecutionClean", "session.Connected && !session.HasPending && !session.HasDrafts",
                "WizardPending: false, Pending: 0", "current.CanRunLocal || policy.AgentEnabled",
                "current.Latest?.Operation == basis.Latest?.Operation && HostShellProjection.StillCurrent(basis, current)")
    entry = _task_steps(window, "ReviewTodayFromTrayAsync", "basis.Position.Epoch != epoch || !TrayReviewCurrent(basis)", "return;",
                        "await App.Session.RefreshAsync(ct); ct.ThrowIfCancellationRequested();",
                        "if (!TrayReviewCurrent(basis) || !CalendarRequestClean || !VM.CanStart)", "return;",
                        "await StartTodayFromHeaderAsync(reviewCurrent: () => TrayReviewCurrent(basis));")
    require(entry.count("StartTodayFromHeaderAsync(") == 1 and not re.search(r"(?<![.\w])Write\(", review) and
            all(t not in review + activation + entry for t in
            ('"start"', '_owner.Start(', 'StartCalendarSlotAsync(', 'SendForEpochAsync(', 'SaveScriptSettingsDraftAsync(', 'VM.Start(')),
            "tray activation only requests review and cannot save, execute or replay")
    _task_steps(VIEWS / "MainWindow.CalendarHeader.cs", "StartTodayFromHeaderAsync", "bool SameContext() =>",
                "(reviewCurrent == null || reviewCurrent()) &&", "if (!SameContext())", "return;",
                "if (draft is not null && (reviewCurrent != null || !await GuardScriptSettingsSaveAsync(draft)))", "return;",
                "bool StillCurrent() => SameContext() &&", "if (!StillCurrent())", "return;", "stillCurrent: StillCurrent,")
    _check_header_review()


def _check_selected_import() -> None:
    root = ET.parse(VIEWS / "TaskWorkspacePage.xaml").getroot()
    require(any(e.get("Click") == "OnImport" for e in root.iter()), "explicit historical import must be reachable")
    _task_steps(_LIBRARY, "OnImport", "await RunAsync(ImportAsync)")
    importing = _task_steps(_LIBRARY, "ImportAsync", "if (_calendar.IsDirty || VM.IsRunning)", "var editor = _calendar;",
                            "bool Clean() => IsLoaded && CanEditLibrary && ReferenceEquals(editor, _calendar) && VM.IsCurrentEditor(editor)",
                            "!_calendar.IsDirty && !_library.IsDirty && !_library.IsNew", "!_form.PendingLibraryInput", "if (!Clean())",
                            "var revision = _calendar.Document.Revision;", "await DialogHelper.PickOpenFileAsync(",
                            "if (string.IsNullOrWhiteSpace(picker) || !Clean()) return;", "var doc = VM.ReadCalendar();",
                            "if (doc.Revision != revision) throw", "new FileInfo(picker).Length > Yomori.Contracts.TaskEditorWire.Limit",
                            "LegacyQueueIdentity.Inspect(LegacyQueueSource.Capture(picker), doc)", "if (!Clean()) return;",
                            "if (selected.Rows.Count == 0)", "return;", "var decisions = await ChooseMappings(selected);",
                            "if (decisions is null || !Clean()) return;", "await VM.ImportHistoricalQueueAsync(editor, picker, decisions);",
                            "if (!IsLoaded) return;", "LoadWorkspace();")
    require(importing.count("ImportHistoricalQueueAsync(") == 1 and "StartCalendarSlotAsync(" not in importing,
            "an import submits once and never starts a queue")
    _task_steps(_LIBRARY, "ChooseMappings", "add.Click +=", "rows.SelectedIndex < 0 || target.SelectedIndex < 0",
                "decisions[row.Row] = new QueueIdentityChoice(row.Row, target.SelectedIndex == 0 ? null : view.Definitions[target.SelectedIndex-1].Key)",
                "var accepted = await Ask(", "return accepted == ContentDialogResult.Primary ? new(view.SourceHash, view.Revision,",
                "decisions.Values.OrderBy(x => x.Row).ToList()) : null;")
    _task_steps(_TASKS, "ICalendarPage.ImportHistoricalQueueAsync", 'TaskEditAsync(TaskCheck(decisions.Revision, editor), '
                'new("import", TaskEditorWire.Pack(decisions), path))')
    _check_editor_write()
    _task_steps(_WINDOWS / "CalendarTaskEditor.cs", "ApplyTaskEdit", 'case "import":', "EditorSource(edit.Source!)",
                "TaskEditorWire.Unpack<QueueIdentityDecisions>(edit.Data!)", "choices.Revision != revision", "choices.Choices == null",
                "choices.SourceHash != LegacyQueueSource.Capture(path).Digest", "throw new InvalidOperationException(",
                "LegacyQueueRetirement.ImportSelected(path, configPath, _store, scopes, day, revision, choices)",
                "if (!outcome.Complete) throw")
    _task_steps(APP / "Services/LegacyQueueRetirement.cs", "ImportSelected", "var selectedCalendar = new DailyPlanDocument();",
                "var linked = LegacyQueueIdentity.Apply(source, raw, inspected, selectedCalendar, choices);", "CalendarImport.Backup(",
                "LegacyQueueSource.AtomicWrite(selected", "CalendarImport.Preview(current, input.Tasks, selectedCalendar, scopes, true, day, true, linked)",
                "if (!preview.CanRetire) return",
                "store.SaveGuardedImport(", "Equivalent(preview.Document, store.Read())")
    _task_steps(VIEWS / "TaskWorkspacePage.xaml.cs", "LoadWorkspace", "var calendar = VM.CreateCalendarEditor();",
                "var library = VM.CreateTaskLibrary();", "_calendar = calendar;", "_library = library;", "RenderPage();")


def _check_migration_receipts() -> None:
    # Startup resolves references in the V1 run snapshots as well as week/day rules.
    # An ambiguous old ID cannot be repaired by guessing which physical row ran.
    _task_steps(_HOST / "HostMigrationQueue.cs", "CanMapQueue", "var rows = LegacyQueueIdentity.Inspect(source, calendar).Rows;",
                "if (row.LegacyId.Length > 256 || row.LegacyId.Trim() != row.LegacyId) return false;",
                'if (tasks[row.Row]!["subtasks"] is JsonArray steps)', 'var key = step?["id"]?.ToString();',
                "if (string.IsNullOrWhiteSpace(key) || !known.Add(key.Trim())) return false;",
                "if (validation != null && LegacyQueueSource.ValidateQueue(validation).Count != 0) return false;",
                "GroupBy(r => r.LegacyId, Same) .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(Same);",
                "var references = daily.Week.Concat(daily.Days.Values).Concat(daily.Runs.Values.Select(r => r.Snapshot))",
                ".Where(s => s != null).SelectMany(s => s.Channels).SelectMany(c => c.TaskIds);",
                "return !references.Any(id => string.IsNullOrWhiteSpace(id) || duplicates.Contains(id.Trim()));")
    identity = APP / "Services/LegacyQueueIdentity.cs"
    _task_steps(identity, "Apply", "var view = Inspect(source, initial);",
                "if (decisions.SourceHash != view.SourceHash || decisions.Revision != initial.Revision) throw",
                "var chosen = decisions.Choices.ToDictionary(r => r.Row);",
                "var plans = daily.Week.Concat(daily.Days.Values);",
                "if (includeReceipts) plans = plans.Concat(daily.Runs.Values.Select(r => r.Snapshot).Where(s => s != null));",
                "var schedules = plans.SelectMany(s => s.Channels).ToList();",
                "foreach (var duplicate in byOldId.Where(g => g.Count() > 1 && g.Any(r => chosen.ContainsKey(r.Row))))",
                "if (duplicate.Any(r => !chosen.ContainsKey(r.Row)) || schedules.Any(c => c.TaskIds.Any(id =>",
                "string.Equals(id, duplicate.Key, StringComparison.OrdinalIgnoreCase)))) throw",
                "foreach (var pair in chosen)", "if (!rows.TryGetValue(pair.Key, out var row)) throw",
                "if (!view.Definitions.Any(p => p.Key == definition)) throw", "selected.Add(stable, definition);",
                'projected["tasks"]!.AsArray()[row.Row]!.AsObject()["daily_plan_id"] = stable;',
                "if (row.LegacyId.Length == 0 || byOldId[row.LegacyId].Count() != 1) continue;",
                "foreach (var channel in schedules)", "for (var i=0; i<channel.TaskIds.Count; i++)",
                "if (string.Equals(channel.TaskIds[i], row.LegacyId, StringComparison.OrdinalIgnoreCase)) channel.TaskIds[i] = stable;",
                "return selected;")
    calendar = APP / "Services/CalendarImport.cs"
    require("internal bool CanRetire => Conflicts.Count == 0;" in _task_code(read_text(calendar)),
            "calendar retirement must refuse unresolved conflicts")
    _task_steps(calendar, "Preview", "var document = current.Copy();",
                "var tasksByLegacyId = rows.Where(row => row.RawId.Length > 0 && rawCounts[row.RawId] == 1)",
                ".ToDictionary(row => row.RawId, row => row.Task, IdCompare);",
                "ConvertLegacyRuns(legacyCalendar.Runs, tasksByLegacyId, document, today, report);",
                "if (retireLegacyQueues)", "|| report.RunDiffs.Count > 0 ||", 'Flag("派发历史冲突", report.RunDiffs);',
                "if (conflicts.Count != 0) return new CalendarImportPreview(current.Copy(), summary)",
                "Conflicts = conflicts.AsReadOnly(), IdentityConflict = identity, OtherConflict = other")
    _task_steps(calendar, "ConvertLegacyRuns", "var day = DailyCalendar.Key(date);",
                "var existing = document.Runs.FirstOrDefault(run => run is not null && IdCompare.Equals(run.Day, day)",
                '&& run.SlotId == "*" && run.ChannelId == "*");', "if (existing is not null)",
                "if (!string.IsNullOrWhiteSpace(record.Token) && !string.Equals(existing.Token, record.Token, StringComparison.Ordinal))",
                "report.RunDiffs.Add(day); continue;", "var token = string.IsNullOrWhiteSpace(record.Token)",
                'record.ClaimedAt.ToString("O")) : record.Token!;', "foreach (var channel in record.Snapshot?.Channels",
                "foreach (var rawId in channel.TaskIds", "var id = NormalizeId(rawId);",
                "names.Add(tasksByLegacyId.TryGetValue(id, out var task) ? task.DisplayName",
                'document.Runs.Add(new CalendarRun { Day = day, SlotId = "*", ChannelId = "*", Token = token,',
                'BatchId = record.BatchId, Status = "legacy", Time = null, TaskNames = names, ClaimedAt = record.ClaimedAt,')


def _check_stored_claims() -> None:
    # Follow LocalCalendar.Claim into the actual persisted planner. A migrated
    # wildcard protects the whole day. A manual rerun still needs a fresh token.
    store = APP / "Services/CalendarStore.cs"
    _task_steps(store, "TryClaimMany", "using var held = AcquireLock();", "var data = Read();",
                "if (data.Revision != expectedRevision) return", "validateCurrent?.Invoke(data);",
                "CalendarRunRules.PlanStoredClaims(data.Runs.Select(ToStoredRun).ToArray(),",
                "pending.Select(item => ToStoredRun(item.Candidate)).ToArray(), allowHistoricalRepeat);",
                "if (requireAll && (pending.Count != runs.Count || decisions.Any(d => !d.Accepted))) return [];",
                "if (!decisions[index].Accepted) continue;", "data.Runs.Add(candidate);", "request.Token = candidate.Token;",
                "if (claimed.Count > 0) Write(data);")
    _task_steps(store, "ToStoredRun", "new(run.Day, run.SlotId, run.ChannelId, run.Token);")
    rules = APP.parent / "Yomori.Core/Domain/Calendar/CalendarRunRules.cs"
    source = read_text(rules)
    require('public const string Wildcard = "*";' in _task_code(source), "legacy claim wildcard must match the import")
    _task_steps(rules, "PlanStoredClaims", "PlanClaimsCore(existingRuns, candidates, allowHistoricalRepeat,",
                "reserveAttemptedTokens: true", "static claim => claim.Token, static claim => claim.Key, StoredClaimsOverlap)")
    require_in_order(_task_code(method_body(source, "PlanClaimsCore<T>")), "tokens.Add(token(existing)); history.Add(existing);",
                     "if (reserveAttemptedTokens ? !tokens.Add(candidateToken) : tokens.Contains(candidateToken))",
                     "CalendarRunClaimRejection.DuplicateToken)); continue;", "if (allowHistoricalRepeat)",
                     "if (requestKeys.Contains(key(candidate)))", "CalendarRunClaimRejection.DuplicateInRequest)); continue;",
                     "else if (history.Any(existing => overlaps(existing, candidate)) || accepted.Any(existing => overlaps(existing, candidate)))",
                     "CalendarRunClaimRejection.Occupied)); continue;", "requestKeys.Add(key(candidate)); accepted.Add(candidate);",
                     where="PlanClaimsCore historical occupancy")
    _task_steps(rules, "StoredClaimsOverlap", "ClaimsOverlap(string.Equals(existing.Day, candidate.Day, StringComparison.Ordinal),",
                "existing.SlotId, existing.ChannelId, candidate.SlotId, candidate.ChannelId);")
    _task_steps(rules, "ClaimsOverlap", "=> sameDay && (existingSlot == Wildcard || existingChannel == Wildcard ||",
                "candidateSlot == Wildcard || candidateChannel == Wildcard ||")


def _check_staged_mapping() -> None:
    _task_steps(APP / "Services/LegacyQueueRetirement.cs", "Upgrade",
                "if (old.Digest != journal.ConfigHash || oldV1.Digest != journal.V1Hash || oldV2.Digest != journal.V2Hash) return Block(",
                "var legacyCalendar = new DailyPlanStore(oldV1.Path).Read();", "if (choices is not null)",
                'if (journal.Stage != "captured" || v2.Digest != journal.V2Hash || !SameLegacySource(originalRaw, rootObject)',
                "|| startupMapping && map.Bytes != null) return Block(",
                "LegacyQueueIdentity.Apply(old, old.ParseObject(), initial, new DailyPlanStore(oldV1.Path).Read(), choices, startupMapping);",
                "LegacyQueueSource.AtomicWrite(mapPath, JsonSerializer.SerializeToUtf8Bytes(choices, Pretty), map.IsCurrent);",
                "map = LegacyQueueSource.Capture(mapPath);", "JsonSerializer.Deserialize<QueueIdentityDecisions>(map.Bytes)",
                "var linked = LegacyQueueIdentity.Apply(old, raw, initial, legacyCalendar, savedMap, startupMapping);",
                "var errors = LegacyQueueSource.ValidateQueue(raw);", "if (errors.Count != 0) return",
                "var historical = ConfigManager.ProjectHistoricalQueue(raw);",
                "CalendarImport.Preview(initial, historical.Tasks, legacyCalendar, scopes, true, journal.Day, retireLegacyQueues: true, explicitlyLinked: linked);",
                "if (!preview.CanRetire) return", "if (startupMapping && preview.RuleDifferences) return Block(",
                "var target = preview.Document;", "target.Normalize();",
                "if (!store.SaveGuardedImport(target, initial.Revision, () => config.IsCurrent() && v1.IsCurrent() && v2.IsCurrent())) return Block(",
                "disk = store.Read();", "if (!Equivalent(target, disk)) return Block(", 'Stage = "verified"',
                "if (HasLegacy(LegacyQueueSource.Capture(configPath).ParseObject()) || !Equivalent(target, store.Read())) return Block(",
                'Stage = "complete"')
    _task_steps(APP / "Services/LegacyQueueRetirement.cs", "Equivalent",
                "var actualRuns = b.Runs.Select(run => JsonSerializer.Serialize(run)).ToHashSet(StringComparer.Ordinal);",
                "if (a.Runs.Any(run => !actualRuns.Contains(JsonSerializer.Serialize(run)))) return false;",
                "a.Runs.Clear(); b.Runs.Clear();")


def _check_migration_conflicts() -> None:
    _task_steps(_HOST / "HostMigrationDiscovery.cs", "Inspect",
                'document["Runs"] is JsonArray runs && runs.Any(run => string.IsNullOrWhiteSpace(run?["Token"]?.ToString()))) throw',
                'bool untouched = !removal && phase == "captured" && UnmappedCapture(root, source, queueJournal);',
                "if (legacy && (!recovery || untouched))", "LegacyQueueSource.ValidateQueue(raw)",
                "CalendarImport.Preview(", "retireLegacyQueues: true", "if (invalid || !preview.CanRetire || preview.RuleDifferences)",
                "if (!preview.OtherConflict && !preview.RuleShapeConflict && (preview.IdentityConflict || preview.RuleDifferences) &&",
                "CanMapQueue(source, raw, calendar, daily, configuration, invalid)) mapping = true;", "else blocked =",
                "else calendar = preview.Document;",
                'int pending = calendar.Runs.Count(r => r.Status is "claimed" or "pending" or "running" or "uncertain");',
                "blocked == null && pending == 0 && proxyReadable && (!proxyRestricted || inPlace), mapping);")
    queue = _HOST / "HostMigrationQueue.cs"
    transaction = _HOST / "HostMigrationTransaction.cs"
    _task_steps(queue, "UnmappedCapture", 'Exists(Path.Combine(backup, "explicit-row-mappings.json"))) return false;',
                'return SameCapture(source, "ConfigHash", "config.v1.json") &&',
                'SameCapture(LegacyQueueSource.Capture(Path.Combine(root, Legacy)), "V1Hash", "daily_orchestration.v1.json") &&',
                'SameCapture(LegacyQueueSource.Capture(Path.Combine(root, Calendar)), "V2Hash", Calendar);',
                "live.Digest == journal[field]?.ToString() && live.SameBytes(Path.Combine(backup, file));")
    _task_steps(queue, "ReadQueue", "if (ChannelRemovalFiles.Pending(source.Path)) throw Changed();",
                "if (!UnmappedCapture(root, source, marker)) throw Changed();", 'if (!DateOnly.TryParseExact(journal["Day"]',
                "out day)) throw Changed();", "new CalendarStore(v2.Path).Read()", "LegacyQueueRetirement.RequireLosslessSource(v2, calendar)",
                "LegacyQueueRetirement.RequireLosslessSource(v1, daily)", "LegacyQueueIdentity.Inspect(source, calendar)",
                "identities.Rows.Count is 0 or > MaxQueueRows", "return new(source, calendar, daily, identities, day);")
    _task_steps(queue, "QueueView", "var view = input.Identities;", "view.Rows.Select(r =>", "new MigrationQueueRow(r.Row,",
                "view.Definitions.Select((d, i) =>", "var key = QueueKey(d.Key);", "new MigrationQueueTarget(key,",
                "return new(choice, view.SourceHash, view.Revision, day, rows, targets);")
    _task_steps(queue, "ReviewQueue", "WithHistory(Discover(manual))", "inventory.Sources.SingleOrDefault(s => s.View.Choice == request.Choice)",
                "inventory.Preview != request.Preview || inventory.BoundId != bound ||",
                "origin is not { NeedsUpgrade: true, View: { NeedsMapping: true, Selectable: true, Pending: 0 } } ||",
                "LeavesUnresolvedProxy(bound, owner?.Target, origin.Id) ||",
                "bound.HasValue && inventory.Sources.Any(s => s.Id == bound && s.View.Pending > 0)) throw Changed();",
                "var input = ReadQueue(origin.Path, inventory.Day);", "Digest(origin.Path, origin.Id.HasValue) != origin.Digest || Exists(Pending)) throw Changed();",
                'if (request.Action == "map") return new(Build, "map", Preview: inventory.Preview, Sources: [origin.View], Queue: QueueView(input, inventory.Day, origin.View.Choice));',
                "var plan = request.Queue ?? throw Changed();", "var projection = ProjectQueue(input, plan, inventory.Day);",
                "var calendar = projection.Calendar;", "var reviewed = origin.View with", "Claims = calendar.Runs.Count,",
                '"map-review", Preview: QueueProof(inventory, origin, plan, projection), Sources: [reviewed]')
    _task_steps(queue, "ProjectQueue", "plan.SourceHash != ids.SourceHash || plan.Revision != ids.Revision || plan.Day != day ||",
                "plan.Choices == null || plan.Choices.Length != ids.Rows.Count) throw Changed();",
                "var targets = ids.Definitions.ToDictionary(d => QueueKey(d.Key), d => d.Key, StringComparer.Ordinal);",
                "for (int i = 0; i < ids.Rows.Count; i++)", "var choice = plan.Choices[i];",
                "if (choice == null || choice.Row != ids.Rows[i].Row || choice.Target == null) throw Changed();",
                'if (choice.Target != "new" && !targets.TryGetValue(choice.Target, out existing)) throw Changed();',
                "selections.Add(new(choice.Row, existing));", "new QueueIdentityDecisions(ids.SourceHash, ids.Revision, selections)",
                "var raw = input.Source.ParseObject();",
                "var linked = LegacyQueueIdentity.Apply(input.Source, raw, input.Calendar, input.Daily, decisions, includeReceipts: true);",
                "if (LegacyQueueSource.ValidateQueue(raw).Count != 0) throw Changed();", "var projected = ConfigManager.ProjectHistoricalQueue(raw);",
                "var result = CalendarImport.Preview(input.Calendar, projected.Tasks, input.Daily, scopes, true,",
                "input.ConversionDay, retireLegacyQueues: true, explicitlyLinked: linked);", "if (!result.CanRetire || result.RuleDifferences ||",
                "result.Document.Library.Count != input.Calendar.Library.Count + selections.Count(s => s.DefinitionId == null)) throw new MigrationConflict(",
                "var expected = result.Document; expected.Normalize();",
                "if (Fingerprint(expected) != Fingerprint(input.Calendar)) expected.Revision = checked(input.Calendar.Revision + 1);",
                "return new(decisions, expected, Fingerprint(expected));")
    _task_steps(queue, "QueueProof", "Fingerprint(new { inventory.Preview, origin.View.Choice, origin.Digest, inventory.Day, plan, Result = result.Digest })")
    _task_steps(queue, "ConfirmQueue", "if (selected?.View.NeedsMapping != true)",
                "if (request.Queue != null || request.QueueProof != null) throw Changed();", "current.Sources.Single(s => s.View.Choice == selected.View.Choice)",
                "if (!origin.View.Selectable || !origin.View.NeedsMapping || origin.View.Pending != 0 || !origin.NeedsUpgrade || origin.Digest != selected.Digest) throw Changed();",
                "var plan = request.Queue ?? throw Changed();", "ProjectQueue(ReadQueue(origin.Path, current.Day), plan, current.Day)",
                "var proof = QueueProof(current, origin, plan, result);", "if (request.QueueProof != proof) throw Changed();",
                "return new(plan, result.Digest, proof);")
    _task_steps(transaction, "Handle", 'if (request.Action is "map" or "preview-map" || request.Queue != null || request.QueueProof != null)',
                'request.Action is not ("map" or "preview-map" or "select")', '(request.Action == "map") != (request.Queue == null) ||',
                '(request.Action == "select") != (request.QueueProof != null) || request.QueueProof is { Length: not 64 } ||',
                "request.Queue != null && (request.Queue.Source != request.Choice || request.Queue.SourceHash is not { Length: 64 } ||",
                "request.Queue.Choices is not { Length: > 0 and <= MaxQueueRows } ||", "throw Changed();",
                'if (request.Action is "map" or "preview-map") { if (pending != null) throw Changed(); return ReviewQueue(request, manual, bound, owner); }',
                "using var legacy = Freeze();", "if (request.Preview != scan.Preview) throw Changed();",
                "selected = scan.Sources.SingleOrDefault(s => s.View.Choice == request.Choice && s.View.Selectable);",
                "if (selected == null || selected.Empty) throw Changed();",
                "if (selected.View.NeedsMapping != (request.Queue != null)) throw Changed();",
                'using var gate = Open(Path.Combine(_state, "transaction.lock"), FileShare.None, create: true);',
                "using var bindingLock = Open(", "using var locks = new MigrationLease();", "if (pending == null)",
                "var current = WithHistory(Discover(manual));", "current.Preview != request.Preview || current.Day != scan!.Day || current.BoundId != bound",
                "if (old?.View.Pending > 0) throw", "var approved = ConfirmQueue(request, current, selected);", "Queue = approved", "verifyClient?.Invoke();",
                "if (selected != null && Digest(selected.Path, selected.Id.HasValue) != selected.Digest) throw Changed();",
                "Save(pending, first: true);", "return Publish(pending, locks, verifyClient);")
    _task_steps(transaction, "Save", "Seal(Pending, job, replace: !first);", "if (Fingerprint(Read<Transfer>(Pending)) != Fingerprint(job)) throw Changed();")
    _task_steps(transaction, "Publish", "Archive(src.Path,", "if (src.Digest != Digest(src.Path, src.Id.HasValue)) throw Changed();",
                'string candidate = job.Copy ? Path.Combine(area, "data") : target; if (job.Copy)',
                "Prepare(job, candidate);", 'Stage = "prepared"', "Verified = Digest(candidate, true)", "CheckPublished(job);",
                "Write(Binding,", "if (Bound(Binding) != job.Target) throw Changed();", 'Stage = "bound"',
                "Save(job); if (job.New) return Accept(job, verifyClient); return PendingView(job);")
    _task_steps(transaction, "Accept", 'if (job.Stage != "bound" || Bound(Binding) != job.Target ||', "CheckPublished(job);",
                "if (verified.NeedsUpgrade || verified.View.Pending != 0) throw Changed();", "verifyClient?.Invoke();", "CheckPublished(job);",
                "File.Delete(Pending);", "return Ready(job.Target);")
    conversion = _task_steps(_HOST / "HostMigrationConversion.cs", "Prepare", "string config = Path.Combine(candidate, Config), calendar = Path.Combine(candidate, Calendar);",
                             "CopyTree(origin.Path, candidate, Files(origin.Path))", "CopyChecked(Path.Combine(origin.Path, Config), config)",
                             "var before = new CalendarStore(calendar).Read();", "if (origin.View.NeedsMapping != (job.Queue != null) ||",
                             "job.Queue != null && job.Queue.Plan.Source != origin.View.Choice) throw Changed();",
                             "job.Queue == null ? null : ProjectQueue(ReadQueue(candidate, job.Day), job.Queue.Plan, job.Day)",
                             "if (projection?.Digest != job.Queue?.ResultDigest) throw Changed();",
                             "projection == null ? LegacyQueueRetirement.Upgrade(config, job.Day) : LegacyQueueRetirement.Upgrade(config, job.Day, choices: projection.Decisions, startupMapping: true)",
                             "if (!result.Complete) throw new MigrationConflict(", "var after = new CalendarStore(calendar).Read();",
                             "if (projection != null && Fingerprint(after) != projection.Digest) throw Changed();",
                             "if (before.Runs.Any(r => !after.Runs.Any(saved => Fingerprint(saved) == Fingerprint(r))) ||",
                             "before.Library.Any(t => !after.Library.Any(saved => saved.Id == t.Id && Fingerprint(saved) == Fingerprint(t))) ||",
                             "before.Bindings.Any(b => !after.Bindings.Any(saved => Fingerprint(b) == Fingerprint(saved))) ||",
                             "after.Revision < before.Revision) throw Changed();", 'if (after.CalendarMode)', 'data["CalendarMode"] = false;',
                             "var back = new CalendarStore(calendar).Read();", "if (Fingerprint(after) != Fingerprint(back)) throw Changed();",
                             "if (!Exists(hold)) Write(hold,", "var check = Inspect(candidate, job.Target,", "if (check.NeedsUpgrade || check.View.Pending != 0) throw")
    require(conversion.count("LegacyQueueRetirement.Upgrade(") == 2, "upgrade must use only one of the two staged paths")
    _check_migration_receipts()
    _check_staged_mapping()


def _check_installed_import() -> None:
    _check_migration_conflicts()
    _task_steps(APP / "App.xaml.cs", "ActivateAsync", "var id = await HostMigration.ResolveAsync(root, intent.Workspace, ct);",
                "ct.ThrowIfCancellationRequested();", "if (id == null || id == Guid.Empty || (intent.Workspace.HasValue && id != intent.Workspace))",
                "return; } Session.Bind(id.Value);", "await Session.StartAsync(allowLaunch: intent.Workspace == null, ct: ct);")
    dialog = APP / "HostMigrationDialog.cs"
    _task_steps(dialog, "AskAsync", 'if (result.State == "choose") return await ChooseAsync(root, result);',
                'primary = result.State == "review" ? "accept" : "continue";', "var selected = await DialogHelper.ShowAsync(dialog);",
                'ContentDialogResult.Primary => (primary, null)', '_ => ("cancel", null)')
    _task_steps(dialog, "ChooseAsync", "bool multiple = sources.Length > 1;", "dialog.IsPrimaryButtonEnabled = false;",
                "int checkedIndex = -1;", "var source = sources[i];", "if (!multiple)", "checkedIndex = i;",
                "dialog.IsPrimaryButtonEnabled = source.Selectable;", "int index = i;", "IsEnabled = source.Selectable,",
                "option.Checked += (_, _) => { checkedIndex = index; dialog.IsPrimaryButtonEnabled = source.Selectable; };",
                "var action = await DialogHelper.ShowAsync(dialog);", "int selected = checkedIndex;",
                'if (action != ContentDialogResult.Primary || selected < 0 || !sources[selected].Selectable) return ("cancel", null);',
                "if (multiple)", "var confirmation = await PreviewAsync(root, sources, selected);",
                'if (confirmation != ContentDialogResult.Primary) return ("cancel", null);', 'return ("select", sources[selected].Choice);')
    ui = APP / "HostMigrationDialog.Queue.cs"
    _task_steps(ui, "EditQueueAsync", "previous?.Choices.ToDictionary(c => c.Row, c => c.Target) ?? new Dictionary<int, string>()",
                "if (!string.IsNullOrEmpty(location)) panel.Children.Add(Paragraph(location));",
                "foreach (var row in view.Rows) rows.Items.Add(row.Label);", "target.Items.Add(SaveNew);", "foreach (var item in view.Targets)",
                "dialog.IsPrimaryButtonEnabled = choices.Count == view.Rows.Length && choices.Count > 0 && !add.IsEnabled;",
                "rows.SelectionChanged += (_, _) => { target.SelectedIndex = -1; Refresh(); }", "add.Click +=",
                "if (rows.SelectedIndex < 0 || target.SelectedIndex < 0) return;",
                'choices[view.Rows[rows.SelectedIndex].Row] = target.SelectedIndex == 0 ? "new" : view.Targets[target.SelectedIndex - 1].Key;',
                "remove.Click +=", "choices.Remove(view.Rows[rows.SelectedIndex].Row);", "buttons.Children.Add(add);", "buttons.Children.Add(remove);",
                "panel.Children.Add(rows); panel.Children.Add(target); panel.Children.Add(buttons);", "var action = await DialogHelper.ShowAsync(dialog);",
                "if (action != ContentDialogResult.Primary) return (action != ContentDialogResult.Secondary, null);",
                "new MigrationQueuePlan(view.Source, view.SourceHash, view.Revision, view.Day, view.Rows.Select(r => new MigrationQueueChoice(r.Row, choices[r.Row])).ToArray())")
    _task_steps(ui, "ConfirmQueueAsync", "Describe(review.Sources!.Single())", "QueueSummary(view, plan.Choices.ToDictionary(c => c.Row, c => c.Target))",
                "return DialogHelper.ShowAsync(dialog);")
    flow = _task_steps(APP / "HostMigration.cs", "ResolveAsync",
                       "if (requested.HasValue) return await MatchesAsync(requested.Value, cancellationToken) ? requested : null;",
                       'MigrationRequest request = new(LocalPipe.Build, "inspect");', "while (!cancellationToken.IsCancellationRequested)",
                       "result = await InvokeAsync(request, cancellationToken);", "if (cancellationToken.IsCancellationRequested) return null;",
                       'if (result.State == "ready") return result.Target is Guid id && id != Guid.Empty ? id : null;',
                       'if (request.Action == "map" && result.State == "map" && result.Preview == request.Preview) { mapping = result.Queue;',
                       'mappingLocation = result.Sources?.SingleOrDefault()?.Location; if (mapping?.Source != request.Choice) return null; }',
                       'if (mapping != null && (request.Action == "map" && result.State == "map" ||',
                       'request.Action == "preview-map" && result.State is "map-review" or "error"))',
                       'if (result.State == "map-review" && result.Preview != null && request.Queue != null)',
                       "var confirmation = await HostMigrationDialog.ConfirmQueueAsync(root, mapping, request.Queue, result);",
                       "if (cancellationToken.IsCancellationRequested || confirmation == ContentDialogResult.None) return null;",
                       'if (confirmation == ContentDialogResult.Primary) { request = request with { Action = "select", QueueProof = result.Preview }; mapping = null; continue; }',
                       "var edit = await HostMigrationDialog.EditQueueAsync(root, mappingLocation, mapping, request.Queue,",
                       'result.State == "error" ? result.Message : null);',
                       "if (cancellationToken.IsCancellationRequested || edit.Cancel) return null;",
                       'if (edit.Plan == null) { mapping = null; request = new(LocalPipe.Build, "inspect", folder); }',
                       'else request = request with { Action = "preview-map", Queue = edit.Plan }; continue;',
                       "mapping = null; var decision = await HostMigrationDialog.AskAsync(root, result);",
                       'if (cancellationToken.IsCancellationRequested || decision.Action == "cancel") return null;',
                       'request = new(LocalPipe.Build, decision.Action, folder, decision.Choice, decision.Action == "inspect" ? null : result.Preview);',
                       'if (decision.Action == "select" && result.Sources?.SingleOrDefault(s => s.Choice == decision.Choice)?.NeedsMapping == true)',
                       'request = request with { Action = "map" };')
    require(flow.count("QueueProof =") == 1 and flow.count("InvokeAsync(") == 1 and
            all(call not in flow for call in ("LegacyQueueRetirement.Upgrade(", "ImportSelected(", "PickOpenFileAsync(")),
            "only an explicit review can authorize the staged conversion")


def _check_drive_header() -> None:
    header = VIEWS / "MainWindow.SkydiveHeader.cs"
    _task_steps(_WINDOW, "MainWindow", "InitializeDriveHeader();")
    root = ET.parse(VIEWS / "MainWindow.xaml").getroot()
    nodes = {e.get(XAML_NAME): e for e in root.iter() if XAML_NAME in e.attrib}
    row = {e.get(XAML_NAME): e.get("Grid.Column") for e in nodes["HeaderDriveGroup"]}
    require(all(row.get(key) == column for key, column in (("DriveTargetButton", "0"), ("DriveStop", "0"),
                ("DriveProgress", "1"), ("DriveInspect", "2"), ("DriveStart", "5"))), "Drive controls need separate live columns")
    picker = nodes["DriveTargetFlyout"]
    require(picker in nodes["DriveTargetButton"].iter() and nodes["DriveChoices"] in picker.iter() and
            not any(e.tag.split("}")[-1] in ("Button", "ToggleSwitch", "Image") or e.get(XAML_NAME) in ("DriveConsent", "DriveArm")
                    for e in picker.iter()), "the target flyout is selection only")
    require(not {"DriveChannel", "DriveModel"}.intersection(nodes) and "DriveScopeLabel" in nodes,
            "keep model and template selection in settings")
    settings = ET.parse(VIEWS / "SettingsPage.xaml").getroot()
    require({"SkyRealtimeModel", "SkyTask", "SkyRefreshInputs", "SkyControlEnabled", "SkyExternalEnabled",
             "SkyVoiceEnabled", "SkyMicrophone"} <= {e.get(XAML_NAME) for e in settings.iter()}, "missing live control settings")
    _task_steps(header, "AddSkydiveChoice", "if (!VM.SkySettings.Enabled) return;", "var generation = _channelFlyoutGeneration;",
                "item.Click +=", "CurrentChannelFlyout.Hide();",
                "if (generation == _channelFlyoutGeneration && VM.SkySettings.Enabled && !_exiting) SetDriveHeader(true);")
    initialize = _task_steps(header, "InitializeDriveHeader", "DriveTargetFlyout.Opening +=", "var basis = VM.SkyBasis;",
                             "VM.SkyChannels.Where(c => c.Enabled).OrderByDescending(c => c.Id == VM.SkyMainChannel)",
                             "var id = channel.Id;", "button.Click +=", "DriveTargetFlyout.Hide();",
                             "if (basis == null || VM.SkyBasis != basis || VM.AllInputLocked(id) || VM.SkyBusy) return;",
                             "VM.StopSky(); _driveChannel = id; _driveEpoch = basis.Epoch;", "DriveChoices.Children.Add(button);",
                             "DriveStart.Click += async (_, _) => await RunDriveAsync(inspect: false);",
                             "DriveInspect.Click += async (_, _) => await RunDriveAsync(inspect: true);",
                             "DriveStop.Click += (_, _) => VM.StopSky();")
    require(initialize.count("RunDriveAsync(") == 2 and "StartSkyAsync(" not in initialize, "choosing a target cannot grant control")
    run = _task_steps(header, "RunDriveAsync", "if (!_headerDrive || _driveChannel is not { } id || _driveEpoch != VM.SkyBasis?.Epoch ||",
                      "VM.SkyBusy || VM.IsRunning || StartBlocked || VM.AllInputLocked(id)) return;",
                      "if (App.PageModels.GraphicsControl(id) == null)", "else await VM.OpenSkyGraphicsAsync(id);", "return;",
                      "if (inspect) await VM.InspectSkyAsync(id); else await VM.StartSkyAsync(id);")
    require(run.count("VM.StartSkyAsync(") == 1 and not any(t in _task_code(read_text(header)) for t in
            ("StartTodayFromHeaderAsync(", "VM.Start(", "_headerExecutionScope =", "ReadCatalogAsync", "DriveTargetFlyout.ShowAt", "_driveArmed")),
            "Drive may open the selected display but cannot select a calendar source or start a task")
    _task_steps(header, "RefreshDriveHeader", "if (!VM.SkySettings.Enabled || !App.Session.Connected)", "VM.StopSky();",
                "_headerDrive = false;", "_driveEpoch != VM.SkyBasis?.Epoch || VM.AllInputLocked(selected.Id)", "VM.StopSky();",
                "_driveChannel = null;", "DriveTargetButton.Visibility = VM.SkyBusy ? Visibility.Collapsed : Visibility.Visible;",
                "DriveStop.Visibility = VM.SkyBusy ? Visibility.Visible : Visibility.Collapsed;")
    _task_steps(header, "SetDriveHeader", "if (!enabled) VM.StopSky();", "_headerDrive = enabled;", "SyncHeaderRunVisibility();")
    _task_steps(_MODELS / "HostPageModels.Graphics.cs", "ISurfaceCell.CaptureSkydiveAccess", "var epoch = GraphicsSnapshot?.Position.Epoch;",
                "return () => GraphicsSnapshot is { Profile.Sky.Enabled: true } s && s.Position.Epoch == epoch;")
    _task_steps(VIEWS / "RdpSurfaceCell.Toolbar.cs", "OnToolbarMenuOpening", "var access = VM.CaptureSkydiveAccess();",
                'if (access() && !_multi && view.Mode == "direct_gpu")', "sky.StartSkyAsync(channel)", "sky.StartSkyAsync(channel, true)",
                "sky.InspectSkyAsync(channel)", "item.Click +=", "_channelId != channel || key != VM.Identity(channel)) return;",
                "DisplayView.Revoke();", "await DisplayView.Releasing;",
                "if (IsLoaded && version == _menuVersion && key == VM.Identity(channel)) await action();")
    gate = VIEWS / "SettingsPage.Skydive.cs"
    _task_steps(gate, "EnterSkydive", "!SkyConfig.Enabled) return;")
    _task_steps(gate, "OnNavigatedTo", "_skyHint = SkyConfig.Enabled ? channel : null;")
    _task_steps(VIEWS / "SettingsPage.xaml.cs", "ShowSection", "SkyConfig.Enabled")
    _task_steps(gate, "OnSkydiveEnabledToggled", 'await SaveSkyAsync("sky-enabled", toggle.IsOn);')
    _task_steps(VIEWS / "SettingsPage.SkydiveSession.cs", "SaveSkyAsync", "EndLocalSky();", "await SkyPage.SaveSkyAsync(basis, key, enabled, name);",
                "updated.Epoch != basis.Epoch", "if (!SkyConfig.Enabled)", "LeaveSkydive();", "finally", "SyncSkydiveNav();")
    _task_steps(_MODELS / "HostPageModels.Sky.cs", "ISkydivePage.SaveSkyAsync", "RequireSky(basis);", "if (enabled == false) _skyRun?.Cancel();",
                'await _session.SendForEpochAsync(new("profile",', "Version: basis.Version), basis.Epoch)", "reply.Position.Epoch != basis.Epoch")
    _task_steps(_MODELS / "HostPageModels.Sky.cs", "ISkydivePage.StopSky", "_skyRun?.Cancel();")


def _check_live_console() -> None:
    viewer = _MODELS / "HostPageModels.SkyViewer.cs"
    _task_steps(viewer, "ISkydivePage.StartSkyAsync", "=> SkyViewAsync(channelId, external, false);")
    _task_steps(viewer, "ISkydivePage.InspectSkyAsync", "=> SkyViewAsync(channelId, false, true);")
    view = _task_steps(viewer, "SkyViewAsync", "if (_skyRun != null)", "return;",
                       "_skyBasis is not { Settings.Enabled: true } basis || !SkyCurrent(basis)",
                       "GraphicsControl(channelId)", "graphics.Tile.LiveBinding == Guid.Empty", "graphics.Tile.Target.Channel != channelId",
                       'external && (!basis.Settings.Control || !basis.Settings.External || Current?.Profile?.Policy?.Mcp != "write")',
                       "var binding = tile.LiveBinding;", "using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(external ? 2 : 5));",
                       "var ct = stop.Token;", "using var console = new WorkspaceSkyConsole();", "void StopIfCurrent() { if (ReferenceEquals(_skyRun, stop)) stop.Cancel(); }",
                       "end.Click += (_, _) => StopIfCurrent();",
                       "panel.Children.Add(console.Element);", "ReferenceEquals(_skyRun, stop) && tile.Epoch == basis.Epoch && tile.LiveBinding == binding && SkyCurrent(basis)",
                       '!_detached && Current?.Active == null && (!external || Current?.Profile?.Policy?.Mcp == "write") &&',
                       "(inspect || GraphicsControl(channelId) is { } owner && owner.Tile == tile && owner.Window == window && owner.Overlay == overlay);",
                       "bool Valid() => !ct.IsCancellationRequested && Bound();", "void FocusChanged(",
                       "if (!ReferenceEquals(_skyRun, stop)) return; if (args.WindowActivationState == WindowActivationState.Deactivated) stop.Cancel();",
                       "void Closed(object sender, WindowEventArgs args) => StopIfCurrent();",
                       "void Detached(object sender, RoutedEventArgs args) => StopIfCurrent();",
                       "if (!Valid()) throw", "dialog.DefaultButton = ContentDialogButton.Close;", "var choice = await dialog.ShowAsync();",
                       "if (!Valid()) throw", "return choice;", "_skyRun = stop;", "window.Activated += FocusChanged;",
                       "window.Closed += Closed;", "overlay.Unloaded += Detached;", "overlay.Children.Add(panel);",
                       "if (inspect) await SkyInspectAsync(tile, hwnd, binding, stop, Valid, Status, ConfirmAsync); "
                       "else { var sequence = new SkyLiveSequence(); while (Valid()) { sequence.ResumeRequested = false; "
                       "await SkyLiveAsync(tile, hwnd, binding, basis, external, console, stop, Valid, Status, ConfirmAsync, sequence); "
                       "if (!sequence.ResumeRequested) break; } }",
                       "finally { stop.Cancel(); _skyRun = null;", "window.Activated -= FocusChanged;", "window.Closed -= Closed;",
                       "overlay.Unloaded -= Detached;", "overlay.Children.Remove(panel);")
    require(view.count("new CancellationTokenSource(") == view.count("SkyLiveAsync(") == view.count("new SkyLiveSequence(") == 1,
            "SkyViewAsync must retain a single owner, deadline and review history")
    _task_steps(_MODELS / "HostPageModels.Sky.cs", "SkyCurrent", "_session.Connected && _session.WorkspaceId == basis.Workspace",
                "view.Position.Epoch == basis.Epoch", "view.Profile?.Version == basis.Version && view.Profile.Sky == basis.Settings;")
    live = _task_steps(_MODELS / "HostPageModels.SkyLive.cs", "SkyLiveAsync",
                       "bool continuing = sequence.Account != null;", "Guid? review = null;", "WorkspaceLiveMode mode = WorkspaceLiveMode.Observe;",
                       "SkyRunControl? control = null;", "SkyInstruction? original = null;", "if (!Current()) throw",
                       "tile.RevokeLiveAsync(window, ticket, binding)", "ct.Register(", "RevokeAsync();",
                       "var profiles = external || continuing ? null : await SkyProfilesAsync(basis, ct);",
                       'ItemsSource = new[] { "前台窗口", "整个副会话桌面" }, SelectedIndex = 0',
                       "if (continuing) { scope.SelectedIndex = sequence.Desktop ? 1 : 0; scope.IsEnabled = false; }",
                       "if (await ConfirmAsync(", "!= ContentDialogResult.Primary)", "return;", "bool desktop = scope.SelectedIndex == 1;",
                       "var local = !desktop && !external && !continuing && choose.SelectedIndex > 0 ? candidates[choose.SelectedIndex - 1] : null;",
                       'var snapshot = await _session.QueryAsync(new("snapshot"), ct); Check();',
                       "snapshot.Position.Epoch != basis.Epoch || profile.Version != basis.Version || snapshot.Snapshot.Active != null) throw",
                       "await CodexAppServerClient.StartWorkspaceAsync(basis.Workspace, ct);", "var account = await client.AccountAsync(ct) ?? throw",
                       "account.RequireWorkspace();", "if (continuing && (account != sequence.Account || desktop != sequence.Desktop)) throw",
                       'if (external && (!sky.Control || !sky.External || profile.Policy?.Mcp != "write")) throw',
                       "if (!external && sky.Voice)", "await SkydiveMicrophone.ListAsync();", "sky.DeviceHash", "SkyAudioInput.Select(devices, id)",
                       "Check(); var view = await tile.PrepareLiveAsync(window, profile.Version, external, desktop, ct); review = view.Review!.Value; Check();",
                       "if (!WorkspaceLiveApproval.MatchesScope(desktop, view)) throw",
                       "if (!sequence.Reviews.Add(review.Value) || continuing && !string.Equals(sequence.Program, view.Program, StringComparison.OrdinalIgnoreCase)) throw",
                       "sequence.Account = account; sequence.Desktop = desktop; sequence.Program = view.Program;",
                       "if (external)", "original = await tile.InstructionAsync(window, review.Value, null, ct);", "Check();",
                       "if (original == null) throw", "if (original.Operation == Guid.Empty || original.Request == Guid.Empty ||",
                       'original.Strategy is not ("auto" or "absolute" or "relative")) throw',
                       "if (!sequence.Operations.Add(original.Operation) || !sequence.Requests.Add(original.Request)) throw",
                       "sky.Control && snapshot.Snapshot.AllowInput", "c.Id == tile.Target.Channel)?.InputLocked == false;",
                       'var choice = await ConfirmAsync(', 'PrimaryButtonText = "仅观察"',
                       "if (choice == ContentDialogResult.Secondary && canControl) { var selected = await ApproveLiveControlAsync(summary, duration, original, local?.Strategy, ConfirmAsync);",
                       "if (selected == null)", "return; } mode = selected.Value; } else if (choice != ContentDialogResult.Primary)", "return;",
                       "await client.RequireAccountAsync(account, ct); Check();",
                       "var pipe = await tile.OpenLiveAsync(window, profile.Version, view, original, mode, ct); Check();",
                       "if (pipe.ServerPid != profile.Policy?.HostPid) throw", "WorkspaceLiveSource.ConnectAsync(pipe, review.Value, Check, ct)",
                       "if (mode != WorkspaceLiveMode.Observe)", "tile.BindLiveControl(window, profile.Version, review.Value)",
                       "if (original != null) { var next = await tile.InstructionAsync(window, review.Value, original.Operation, ct); if (next != original) throw",
                       "outstanding = next.Request;", "control = new(external ? null : device?.Id) { LocalConsole = !external,",
                       "InitialDraftCurrent = Current, QueuedDraftCurrent = Current,", "control.Attach(segment);",
                       "console.Bind(control, Current, () => stop.Cancel(), external: external);", "heartbeat = MonitorAsync(review.Value);",
                       "using var backend = await SkydiveBackend.OpenAsync(client, account, ct); Check();",
                       'new SkydiveLive.Drive(source, null, original?.Text ?? local?.InstructionTemplate ?? "", control,',
                       "await SkydiveLive.RunAsync(drive, backend, engine, Check, token => client.RequireAccountAsync(account, token),",
                       "text => { if (Current()) Status(text); }, ct);", "finally { segment.Cancel(); var revoke = RevokeAsync();",
                       "console.Unbind();", "control?.Disconnect();")
    require(all(live.count(call) == 1 for call in ("tile.PrepareLiveAsync(", "tile.OpenLiveAsync(", "tile.BindLiveControl(",
                                                   "control.Attach(", "new SkydiveLive.Drive(", "SkydiveLive.RunAsync(")) and
            not any(token in live for token in ("Voice.Enable(", "ToggleMic(", "devices.Length == 1", "SubmitLocal(")),
            "one authorized live stream and no implicit microphone or draft replay")
    # These sets belong to the sequence, not to a media segment. Clearing any one permits replay.
    require(re.findall(r"sequence\.(Reviews|Operations|Requests)\.(\w+)", live) ==
            [("Requests", "Add"), ("Reviews", "Add"), ("Operations", "Add"), ("Requests", "Add")],
            "SkyLiveAsync must retain used review, operation and request identifiers")
    # A second assignment after a valid check could restore stale text, mode or review.
    for name, count in (("continuing", 1), ("local", 1), ("original", 2), ("mode", 2), ("review", 2), ("control", 2),
                        ("sequence", 0), ("sequence.Account", 1), ("sequence.Desktop", 1), ("sequence.Program", 1)):
        require(len(re.findall(rf"\b{re.escape(name)}\s*(?:\?\?=|=(?!=|>))", live)) == count,
                f"SkyLiveAsync unexpected assignment to {name}")
    _task_steps(_MODELS / "HostPageModels.SkyLive.cs", "ApproveLiveControlAsync", "WorkspaceLiveApproval.Allowed(mode, instruction)",
                "IsPrimaryButtonEnabled = false", "modes.SelectionChanged +=", "dialog.IsPrimaryButtonEnabled = modes.SelectedIndex >= 0;",
                "return await confirm(dialog) == ContentDialogResult.Primary && modes.SelectedIndex >= 0 ? options[modes.SelectedIndex] : null;")
    console = _task_steps(VIEWS / "WorkspaceSkyConsole.cs", "Bind", "new WorkspaceSkyConsoleSession(control, isCurrent, stop, external, Dispatch)",
                          "Grid.SetRow(status, 1);", "grid.Children.Add(input);", "grid.Children.Add(status);", 'var send = Add("发送", 1);',
                          'var open = Add("开麦", 2);', "send.IsEnabled = session.CanSend;", "session.Edit(input.Text, true);",
                          "version == composition) session.Edit(input.Text, false);", "session.Submit();", "args.Key != VirtualKey.Enter || session.Composing) return;",
                          "if (!args.KeyStatus.WasKeyDown) Send();", "if (ReferenceEquals(sender, send)) Send();",
                          "session.ApplyMic(MicAction.Open)", "session.ApplyMic(MicAction.Close)", "session.ApplyMic(MicAction.Cancel)",
                          "input.TextChanging += Edit;", "input.TextCompositionStarted += BeginComposition;", "input.TextCompositionEnded += EndComposition;",
                          "input.KeyDown += KeyDown;", "foreach (var button in buttons) button.Click += Click;")
    require("input.Visibility = Visibility.Collapsed" not in console, "status must never replace the live draft")
    session = VIEWS / "WorkspaceSkyConsole.Session.cs"
    _task_steps(session, "Submit", "if (!Check() || !CanSend) return false;", "return _control.SubmitLocal(Draft.Trim());")
    _task_steps(session, "Receipt", 'if (phase == "queued" && _submitting)', "_pending = id;", "_submitted = _revision;",
                'if (_closed || id != _pending) return;', 'if (phase == "sent" && _submitted == _revision && !Composing) Draft = "";')
    _task_steps(session, "ApplyMic", "if (!Check() || requested == MicAction.None || Microphone != requested) return false;",
                "if (requested == MicAction.Close)", "_control.Voice.MuteByUser();", "else _control.ToggleMic(Environment.TickCount64);")
    _task_steps(APP / "Services/SkydiveVoice.cs", "MuteByUser", "lock (_sync)", "Mute();", "_acceptedEpoch = epoch;")


def _check_pause_controls() -> None:
    console = VIEWS / "WorkspaceSkyConsole.cs"
    session = VIEWS / "WorkspaceSkyConsole.Session.cs"
    voice = APP / "Services/SkydiveVoice.cs"
    _task_steps(console, "Bind", '_session = session;', 'var pause = Add("暂停", 3);', "pause.IsEnabled = session.CanPause;",
                "void Click(object sender, RoutedEventArgs args) { if (_session != session) return;",
                "else if (ReferenceEquals(sender, pause)) session.Pause();", "else if (ReferenceEquals(sender, end)) session.Stop();",
                "Button[] buttons = [send, open, close, cancel, pause, end];", "foreach (var button in buttons) button.Click += Click;",
                "_detach = () =>", "foreach (var button in buttons) button.Click -= Click;")
    _task_steps(console, "Unbind", "var old = _session; _session = null; _detach?.Invoke(); _detach = null; _root.Child = null; old?.Dispose();")
    require_in_order(_task_code(read_text(session)), "_local = !external && control.LocalConsole;", "if (_external) Silence();",
                     "CanPause => (_local || _external) && !_closed && _isCurrent() && _control is { Connected: true, Paused: false, "
                     "MediaReady: true, WaitingForFrame: false, WaitingAfterRelease: false };", where="console CanPause")
    _task_steps(session, "Check", "if (_closed) return false;",
                "if (!_isCurrent() || _control.Paused || _connected && !_control.Connected) { Dispose(); return false; }")
    _task_steps(session, "Pause", "if (!Check() || !CanPause) return false; _control.Pause(); Dispose(); return true;")
    _task_steps(session, "Dispose", "_closed = true;", "_control.Changed -= Changed;", "_control.InstructionStatus -= Receipt;",
                "Silence();", "_control.DiscardQueued();", 'Draft = ""; Composing = false; _pending = null;')
    _task_steps(voice, "Attach", "=> _connection = connection;")
    _task_steps(voice, "Pause", "if (Paused || !Connected) return; _resume = new(TaskCreationOptions.RunContinuationsAsynchronously); "
                "Disconnect(); _connection?.Cancel();")
    # Disconnect exists on both the controller and the audio gate in this file.
    require_in_order(_task_code(read_text(voice)), "class SkyRunControl(", "bool Paused => _resume != null;",
                     "internal void Disconnect() { Connected = false;", "PreparingMic = StaticSharing = _needFrame = false;",
                     "WaitingAfterRelease = WaitingForFrame = ClosingRound = MediaReady = Sharing = false; DiscardQueued();",
                     'if (_sending is { } id) InstructionStatus?.Invoke(id, "unknown"); _sending = null; Voice.Disconnect(); }',
                     "class SkyVoiceGate(", "internal void Disconnect() { lock (_sync) { _ready = false; _videoAt = -1; Mute(); } }",
                     where="pause Disconnect")
    _task_steps(voice, "DiscardQueued", 'var item = _queued; _queued = null;', 'InstructionStatus?.Invoke(item.Value.Id, "discarded");')
    _task_steps(voice, "Mute", "lock (_sync)", "_enabled = _suspended = false; ResetEvidence(); ++_epoch; DiscardAudio();")
    _task_steps(voice, "DiscardAudio", "_discardThrough = _sequence;", "while (_frames.TryDequeue(out var frame)) Array.Clear(frame);")


def _check_local_resume() -> None:
    session = VIEWS / "WorkspaceSkyConsole.Session.cs"
    voice = APP / "Services/SkydiveVoice.cs"
    ui = _task_steps(VIEWS / "WorkspaceSkyConsole.Pause.cs", "WaitForResumeAsync",
                     "if (_disposed || _root.Child != null || !control.Paused || !current() || token.IsCancellationRequested) return false;",
                     "using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);",
                     "bool Bound() => !_disposed && _root.Child == resume && !wait.IsCancellationRequested && current();",
                     "var gate = new WorkspaceSkyResume(control, Bound, frames); bool requested = false;",
                     "void Refresh(", "if (_root.Child != resume) return; if (!Bound()) { wait.Cancel(); return; }",
                     "resume.IsEnabled = gate.CanResume(Environment.TickCount64);", "void Continue(",
                     "if (_root.Child != resume) return; if (!Bound()) { wait.Cancel(); return; } "
                     "if (!gate.Resume(Environment.TickCount64)) return; requested = true; resume.IsEnabled = false;",
                     "resume.Click += Continue; timer.Tick += Refresh;", "_detach = () => { timer.Stop(); timer.Tick -= Refresh; "
                     "resume.Click -= Continue; wait.Cancel(); };", "_root.Child = resume;",
                     "var pending = control.WaitForResumeAsync(wait.Token);", "timer.Start(); await pending; return requested && Bound();",
                     "finally { if (_root.Child == resume) Unbind(); }")
    require(ui.count("gate.Resume(") == ui.count("requested = true;") == 1 and
            not any(t in ui for t in ("control.Resume(", "Submit(", "ApplyMic(", "ToggleMic(")), "one local resume gesture only")
    _task_steps(session, "CanResume", "if (!control.CanResume || !current()) return false; var next = frames();",
                "if (_sample is not long previous || now - previous is < 0 or >= 1500 || next < _frames) _fresh = null;",
                "else if (next > _frames) _fresh = now; _frames = next; _sample = now;",
                "return _fresh is long fresh && now - fresh is >= 0 and < 1500;")
    _task_steps(session, "Resume", "if (!CanResume(now)) return false; control.Resume(); return true;")
    _task_steps(voice, "WaitForResumeAsync", "_connection = null; CanResume = true;",
                "if (LocalConsole) await _resume!.Task.WaitAsync(token); else await _resume!.Task.WaitAsync(TimeSpan.FromSeconds(15), token);",
                "finally { CanResume = false; _resume = null; }")
    _task_steps(voice, "Resume", "{ if (!CanResume || _resume == null) return; CanResume = false; _resume.TrySetResult(); }")


def _check_segment_retirement() -> None:
    live = _task_steps(_MODELS / "HostPageModels.SkyLive.cs", "SkyLiveAsync",
                       "using var segment = CancellationTokenSource.CreateLinkedTokenSource(stop.Token); var ct = segment.Token;",
                       "bool Current() => !ct.IsCancellationRequested && Valid();", "bool paused = false, revoked = false;",
                       "Task? revocation = null;", "void Check() { if (!Current()) throw new OperationCanceledException(ct); }",
                       "Task RevokeAsync() { if (review is not Guid ticket) return Task.CompletedTask; "
                       "return revocation ??= tile.RevokeLiveAsync(window, ticket, binding); }",
                       "ct.Register(() => { if (ui.HasThreadAccess) _ = RevokeAsync(); else ui.TryEnqueue(() => { _ = RevokeAsync(); }); });",
                       "async Task MonitorAsync(Guid ticket)", "if (original != null && outstanding == null && control is { Connected: true, MediaReady: true,",
                       "var next = await tile.InstructionAsync(window, ticket, original.Operation, ct); Check();",
                       "if (next.Operation != original.Operation || next.Strategy != original.Strategy || next.Request == Guid.Empty || "
                       '!sequence.Requests.Add(next.Request) || !control.Enqueue(next.Request.ToString("N"), next.Text)) throw',
                       "outstanding = next.Request;", 'FailureLog.Write("sky.live-monitor", code: ex.HResult, localOnly: true); stop.Cancel();',
                       "finally { if (!ct.IsCancellationRequested) stop.Cancel(); }",
                       "await tile.InstructionAsync(window, review!.Value, op, ct, request, sent);",
                       "if (sent && outstanding == request) outstanding = null; else stop.Cancel();",
                       'FailureLog.Write("sky.live-ack", code: error.HResult, localOnly: true); stop.Cancel();',
                       "InstructionStatus = (_, phase) => { if (control?.Paused == true || !Current()) return;",
                       'ack = AcknowledgeAsync(original.Operation, pending, phase == "sent");', "control.Attach(segment);",
                       "await SkydiveLive.RunAsync(", "catch (OperationCanceledException) {",
                       "paused = control?.Paused == true && ct.IsCancellationRequested && Valid();",
                       'catch (Exception ex) { FailureLog.Write("sky.live",',
                       "finally { segment.Cancel(); var revoke = RevokeAsync(); console.Unbind(); control?.Disconnect(); "
                       "if (ack != null) await ack; if (review.HasValue) { try { await revoke; revoked = true;",
                       'catch (Exception ex) { FailureLog.Write("sky.live-revoke",', "if (heartbeat != null) await heartbeat; }",
                       "if (!paused || !revoked || !Valid() || control == null || executor?.Unconfirmed == true || executor?.AwaitingReleasedFrame == true) return;",
                       "try { sequence.ResumeRequested = await console.WaitForResumeAsync(control, Valid, () => tile.Frames, stop.Token) && Valid(); }",
                       'catch (TimeoutException error) when (external) { FailureLog.Write("sky.live-pause-expired",')
    require(live.count("sequence.ResumeRequested") == live.count("console.WaitForResumeAsync(") == 1 and
            len(re.findall(r"\b(?:paused|revoked)\s*=(?!=)", live)) == 4, "no alternate continuation after a failed release")
    revoke = _task_steps(VIEWS / "WorkspaceTile.cs", "RevokeLiveAsync", 'Intent("sky-review") with { Enabled = false, ViewerWindow = window,',
                         'Target = review.ToString("N"), Binding = originalBinding', "await ExchangeAsync(command, Epoch);",
                         "if (reply.Error != null) throw")
    require("CanInput" not in revoke and "return;" not in revoke, "a lost picture cannot skip revocation")


def _check_segment_media() -> None:
    media = _task_steps(APP / "Services/SkydiveLive.cs", "RunAsync",
                        "using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);",
                        "using var kill = deadline.Token.Register(job.Dispose);", "var token = deadline.Token;",
                        "string? initialText = drive?.Bound != null && !string.IsNullOrWhiteSpace(drive.TaskText) ? drive.TaskText : null;",
                        "if (initialText != null && !drive!.Control.BeginInitial(initialText)) throw",
                        "drive.Control.PublishedVideo(capture.Sampled, lastVideo);", "if (count == 0)", "drive.Control.Ready();",
                        "catch (Exception ex) when (ex is IOException or OperationCanceledException) { ct.ThrowIfCancellationRequested();",
                        "finally", "drive?.Control.Disconnect(); deadline.Cancel(); job.Dispose(); var releaseOwner = drive?.Bound?.CloseAsync();",
                        "if (releaseOwner != null) await releaseOwner;", "if (videoPump != null) await videoPump", "if (audioPump != null) await audioPump;")
    require(media.count("Control.BeginInitial(") == 1 and "Control.Attach(" not in media,
            "RunAsync cannot replay initial text or replace the segment cancellation owner")
    voice = APP / "Services/SkydiveVoice.cs"
    _task_steps(voice, "BeginInitial", "if (_initialConsidered || Connected || Paused || Sending || InstructionStatus == null ||",
                "return false; _initialConsidered = true; QueueText(text);")
    _task_steps(voice, "Ready", "if (Paused || _connection?.IsCancellationRequested != false) throw", "Connected = true;",
                "if (VoiceAllowed) { Voice.Interactive = LocalConsole; Voice.SetReady(); }")
    _task_steps(voice, "SetReady", "{ lock (_sync) { _audibleSince = long.MaxValue; _ready = true; } }")


def _check_live_release() -> None:
    control = APP / "Services/WorkspaceLiveControl.cs"
    require_in_order(_task_code(read_text(control)), "bool AwaitingReleasedFrame => _publication != null;",
                     "bool Unconfirmed => _pending;", where="live input release evidence")
    dispatch = _task_steps(control, "DispatchAsync", "if (_pending || AwaitingReleasedFrame) throw Uncertain();",
                           "_pending = true;", "try { reply = await _submit(operation, request, ct); }",
                           "catch (OperationCanceledException) when (ct.IsCancellationRequested)", "throw;",
                           "ct.ThrowIfCancellationRequested(); Current(); if (reply.OperationId != operation) throw Uncertain();",
                           'if (reply is { Delivery: "rejected", Completed: 0, Released: true }) { _pending = false;',
                           "if (!reply.Released) throw", "if (!reply.Evidence || reply.ReleaseTicks <= Math.Max(_lastEvidence, request.Sequence) || reply.FrameTicks <= reply.ReleaseTicks) throw",
                           "_releaseTicks = reply.ReleaseTicks; _lastEvidence = reply.FrameTicks; _pending = false;",
                           "_afterRelease = UtcMs;", "var publication = _publication = new(", "await publication.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);")
    close = _task_steps(control, "CloseAsync", "_closed = true; _publication?.TrySetCanceled();")
    require(dispatch.count("_pending = false;") == 2 and "_pending =" not in close and "_publication =" not in close,
            "closing a peer cannot manufacture a release or frame receipt")
    _task_steps(control, "Sent", "if (next.Sequence <= _releaseTicks || next.CapturedAtMs <= _afterRelease) return;",
                "if (!Fresh(next.CapturedAtMs)) { NoFrame(); return; }", "var ready = _publication; _publication = null; ready?.TrySetResult();")
    _task_steps(_HOST / "HostState.LiveControl.cs", "ControlLiveAsync", "_liveStop = stop;", "if (!Authorized()) { stop.Cancel(); break; }",
                "outcome = await pending;", "review.Control.Settle(", 'bool uncertain = result.Delivery == "unknown";', "if (uncertain) Block();")


def _check_live_review() -> None:
    tile = VIEWS / "WorkspaceTile.cs"
    _task_steps(tile, "PrepareLiveAsync", 'Intent("sky-live-prepare")', 'Name = offer ? "offer" : null, ViewerWindow = window,',
                'Scope = desktop ? "desktop" : null, Version = version', "await ExchangeAsync(command, Epoch, ct);",
                "command.Binding != _binding || reply.Sky is not { Review: Guid review } view || review == Guid.Empty ||",
                "view.ReaderPid != Environment.ProcessId) throw")
    _task_steps(tile, "OpenLiveAsync", "!WorkspaceLiveApproval.Allowed(mode, instruction)", 'Intent("sky-live-open")',
                "Name = WorkspaceLiveApproval.Confirmation(mode)", 'Target = ticket.ToString("N"), Child = instruction?.Operation.ToString("N")',
                "await ExchangeAsync(command, Epoch, ct);", "command.Binding != _binding", "live.Channel != _target.Channel")
    _task_steps(_HOST / "HostState.cs", "DispatchAsync", 'case "sky-live-instruction": return LocalInstruction(id, c, peer);',
                'case "sky-live-open": return await OpenLocalLiveAsync(id, c, peer, wait);',
                'case "sky-live-prepare": case "sky-inspect": return await InspectSkyAsync(id, c, peer, wait);',
                'case "sky-review": ExpireSkyReview();', "_skyReview?.Code != stopCode) return new(id, Position);",
                'review.Peer != peer', 'c.Target != review.Code.ToString("N")', "viewer.Instance != c.Instance || viewer.Lease != c.Lease",
                "viewer.Binding != c.Binding || viewer.ViewerWindow != c.ViewerWindow)", 'return Failure(id, "denied",',
                'else EndSkyReview(review.Approved ? "handed_off" : "declined");')
    sky = _HOST / "HostState.Sky.cs"
    _task_steps(sky, "InspectSkyAsync", "agent.InspectionGeneration(session.Target) is not string generation) return Denied();",
                "bool Current()", "!InputSurfaceReady(session, c.Lease, c.Binding)", "!ManualInput.Focused(c.ViewerWindow ?? 0, peer)",
                "agent.InspectionGeneration(session.Target) != generation", "if (!Current() || !_inspecting.Add(c.Instance)) return Denied();",
                'bool local = c.Method == "sky-live-prepare";', "pending != null || !LocalLiveAvailable || !VideoAvailable()",
                "await agent.InspectDesktopAsync(", "await agent.InspectForegroundAsync(", "started >= 6000 || !Current())", "return Denied();",
                "else if (local)", "_skyReview != null || !LocalLiveAvailable", "!VideoAvailable()", "return Denied();",
                "var code = Guid.NewGuid();", "Viewer: c, Peer: peer, Generation: generation,", 'Request: Guid.NewGuid(), Tool: "local_live"',
                "result = result with { Review = code,")
    video = _HOST / "HostState.VideoPipe.cs"
    _task_steps(video, "OpenLocalLiveAsync", "ExpireSkyReview();", "LocalLive: true, Approved: false, Viewer: { } viewer",
                'Target: review.Code.ToString("N")', "Lease: viewer.Lease, Binding: viewer.Binding", "!WorkspaceDelegation.TryConfirmation(",
                "return Denied();", "if (review.Delegated &&", "!_delegation.Approve(op, review.Code, mode))) return Denied();",
                "_skyReview = review with { Approved = true,", "await VideoStatusAsync(approved, ct);")
    _task_steps(sky, "EndSkyReview", "if (active.LocalLive) { EndLiveReview(active, phase); return; }")
    _task_steps(_HOST / "HostState.LiveControl.cs", "EndLiveReview", "_skyReview = null; _liveStop?.Cancel(); StopVideoPipe();",
                "if (active.Delegated) _delegation.Finish(_delegation.ActiveOperation, active.Code, phase switch",
                '"handed_off" => "handed_off"', '_ => "revoked"')
    _task_steps(video, "StopVideoPipe", "var pipe = _videoPipe; _videoPipe = null; pipe?.Stop();",
                "return _videoDrain = pipe?.Completion ?? _videoOpening?.Task;")
    _task_steps(video, "VideoAvailable", "=> _videoDrain == null || _videoDrain.IsCompletedSuccessfully;")


def _check_delegation_retirement() -> None:
    host = _HOST / "HostState.Delegation.cs"
    _task_steps(host, "DelegateAsync", "ExpireSkyReview();", "if (!MayDelegate) return Denied();",
                'new WorkspaceDelegation.Target(channel, live.Desktop ? "desktop" : "window", live.Code, live.Started)',
                "_delegation.Execute(caller, args, target == null ? [] : [target], available: target != null && _skyReview?.Approved == false,",
                "ExpireSkyReview();")
    _task_steps(host, "LocalInstruction", "ExpireSkyReview();", "peer != live.Peer || !MayDelegate",
                'Target: live.Code.ToString("N")', "var op = _delegation.ActiveOperation;", 'c.Name == "preview" && !live.Approved',
                "_delegation.Preview(op, live.Code)", 'if (!live.Approved || op == Guid.Empty || c.Child != op.ToString("N") || !_delegation.Running(live.Code)) return Denied();',
                "_delegation.Take(op, live.Code)", "_delegation.Acknowledge(op, live.Code, request, sent)")
    local = _HOST / "WorkspaceDelegation.Local.cs"
    _task_steps(local, "Bound", "Expire();", "run.Operation == operation && run.Target?.Binding == binding ? run : null;")
    _task_steps(local, "Finish", '"handed_off"', "Bound(operation, binding) is not { } run) return false; End(run, phase, _clock());")
    delegation = _HOST / "WorkspaceDelegation.cs"
    _task_steps(delegation, "End", "run.Finish(phase, now); _active = null;")
    # Run is nested. Scope each assertion to its own block, not the outer partial class.
    run = read_text(_HOST / "WorkspaceDelegation.Run.cs")
    for member, parts in (
        ("DropDraft", ('_draft = null;', 'if (_instruction == "queued") _instruction = "discarded";',
                       'else if (_instruction == "sending") _instruction = "unknown";')),
        ("Finish", ("DropDraft(); _target = null; _used.Clear(); _phase = phase; Terminal = true;",)),
        ("Resume", ('if (Phase != "paused" || _localPause && !local) return false;', '_phase = "running";')),
        ("Queue", ('if (Phase != "running" || _instruction is "queued" or "sending" || request.Key == StartRequest ||',
                   '!_used.Add(request.Key)) return false;', '_request = request.Key; _draft = request.Text;')),
    ):
        require_in_order(_task_code(method_body(run, member)), *parts, where=f"delegation Run.{member}")
    execute = _task_steps(delegation, "Execute", "if (_revoked || caller == Guid.Empty ||", "Expire(now);",
                          "item.Binding == target.Binding && item.Channel == target.Channel && item.Scope == target.Scope",
                          "!Current(pair.Value.Target)", "_tickets.Remove(ticket);", 'case "start":',
                          "r.Caller == caller && r.StartRequest == request.Key", "if (prior != null) return", "? prior.Snapshot() : null;",
                          "!_tickets.TryGetValue(request.Ticket, out var choice) || choice.Caller != caller ||",
                          "choice.Target.Channel != request.Channel || choice.Target.Scope != request.Scope) return null;",
                          "_tickets.Clear(); _active = new Run(caller, request, choice.Target, now);",
                          "var run = _history.Find(r => r.Caller == caller && r.Operation == request.Operation); if (run == null) return null; "
                          'if (run.Terminal) return request.Action is "progress" or "result" or "stop" or "handoff" ? run.Snapshot() : null;',
                          'case "resume" when run.Resume(local: false): break;', 'case "instruct" when run.Queue(request): break;', 'default: return null;')
    require(execute.count("run.Resume(") == execute.count("run.Queue(") == 1, "no alternate external resume or instruction")


def _check_local_pause() -> None:
    _check_pause_controls()
    _check_segment_retirement()
    _check_segment_media()
    _check_live_release()
    _check_live_review()
    _check_delegation_retirement()
    _check_local_resume()
    # Keep the original non-workspace delegation guard as an independent contract.
    _task_steps(APP / "Application/Skydive/SkyDelegation.cs", "Revoke", "++_epoch", "_choices.Clear()", "_history.Clear()")
    _task_steps(APP / "Application/Skydive/SkyDelegation.cs", "ExecuteAsync",
                'case "resume" when !PausedLocally && host.Control is { CanResume: true } paused: paused.Resume();')


def test_draft_leave_save_and_navigation_guards() -> None:
    page = read_text(VIEWS / "TaskWorkspacePage.xaml.cs")
    leave = _task_steps(_LIBRARY, "LeaveLibraryAsync", "if (_savingLibrary || _form.LibraryBusy) return false;",
                        "if (_form.EditingLibraryGroup)", "if (!await _form.FinishLibraryGroupAsync()) return false;",
                        "if (!_library.IsNew && !_library.IsDirty) return true;", "await DialogHelper.ShowMessageAsync(",
                        "if (choice == ContentDialogResult.Primary) return await PersistDraftAsync();",
                        "if (choice != ContentDialogResult.Secondary) return false;", "_library.Discard();")
    require(leave.count("_library.Discard(") == 1, "discard only after choosing to abandon the draft")
    _task_steps(_LIBRARY, "SaveLibraryAsync", "if (_savingLibrary) return false;", "if (_form.LibraryBusy || !_form.CommitLibraryFields()) return false;",
                "!_library.IsNew && !_library.IsDirty && !_form.PendingLibraryInput", "if (count > 0 && !Yes(await DialogHelper.ShowMessageAsync(",
                "return false;", "if (_form.EditingLibraryGroup && !await _form.SaveScriptSettingsDraftAsync()) return false;",
                "return (!_library.IsNew && !_library.IsDirty) || await PersistDraftAsync();")
    _check_library_save()
    require("!_library.IsDirty && !_form.PendingLibraryInput" in page and "HeaderDraftSaved" in page,
            "header must refuse unsaved task drafts")
    _check_orchestration_drafts()


def test_settings_task_picker_avoids_selection_reentrancy() -> None:
    library = read_text(VIEWS / "TaskWorkspacePage.Library.cs")
    editor = read_text(VIEWS / "TaskEditorControl.LibraryEditor.cs")
    catalog = read_text(VIEWS / "TaskEditorControl.ScriptCatalog.cs")
    require("EditorTask => LibraryOwner?.Draft" in editor and "ReferenceEquals(task, EditorTask)" in editor,
            "editor mutation is bound to the exact active draft")
    require("!LibraryBusy" in editor or "if (LibraryBusy) return false;" in editor, "busy script dialog locks draft changes")
    require("IsCurrentPage(generation) && VM.CanEdit && IsEditorTarget(task)" in catalog and
            "task.ScriptPath == originalPath" in catalog, "stale chooser cannot alter replacement draft")
    require("LeaveLibraryAsync()" in library, "selection still goes through leave confirmation")


def test_keyboard_selftest_and_existing_controls_remain() -> None:
    page = read_text(VIEWS / "TaskEditorControl.xaml.cs")
    key = method_code(page, "OnEditorKeyDown")
    require("TextBox or RichEditBox or PasswordBox" in key and "UndoLibraryEdit()" in key,
            "native text undo remains isolated from subtask undo")
    require_in_order(key, "if (!CommitPendingFormEdits()) return;", "MoveEditingSubtask(", where="keyboard reorder after draft commit")
    lib = read_text(VIEWS / "TaskEditorControl.LibraryEditor.cs")
    require("CommitPendingFormEdits()" in method_code(lib, "UndoLibraryEdit"), "undo belongs to current draft")
    runner = read_text(APP.parent.parent / "tests/RunnerMemoryChecks/TaskMoveChecks.cs")
    require("twenty edits retained" in runner and "never overwrite a changed row" in runner,
            "CI exercises real undo and stale edit rejection")


def test_task_workspace_navigation_and_events() -> None:
    nav = ET.parse(VIEWS / "MainWindow.xaml").getroot()
    tags = [item.get("Tag") for item in nav.iter() if item.tag.endswith("}NavigationViewItem")]
    window = read_text(VIEWS / "MainWindow.xaml.cs")
    for tag in ("task-library", "daily-orchestration"):
        require(tags.count(tag) == 1, f"navigation item missing or duplicated: {tag}")
    for tag in ("tasks", "weekly-orchestration", "date-orchestration"):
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
    require("ContentFrame.Navigate(typeof(Views.TasksPage))" not in window, "old queue route must be removed")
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
    route = _task_steps(_WINDOW, "NavigateToCore", 'case "task-library": ContentFrame.Navigate(typeof(Views.TaskWorkspacePage), tag); break;',
                        'case "daily-orchestration": case "legacy-calendar": ContentFrame.Navigate(typeof(Views.DailyOrchestrationPage)); break;',
                        'case "weekly-orchestration": case "date-orchestration": ContentFrame.Navigate(typeof(Views.DailyOrchestrationPage), tag);')
    require(route.count("Navigate(typeof(Views.TaskWorkspacePage)") == 1, "only the library may open the workspace")
    _task_steps(_BOARD, "ReadCurrent", "var editor = VM.CreateCalendarEditor();", "_editor = editor;")
    _check_board_run()
    require("VM.PreviewCalendarSlotDetail(saved, slot, id)" not in old_page,
            "manual run preview must resolve the whole slot, not isolated channels")
    require("_document.Library" in old_channels and "CalendarTaskBlockedReason(" in old_channels,
            "restored page must schedule tasks from the new task library")
    for token in ("CalendarModeSwitch", "SlotStrip", "OnAddSlot", "OnEditSlot",
                  "OnAddWait", "OnFinish", "OnEntryNameClick", "OnEntryEnabledToggled"):
        require(token in old_xaml_text, f"restored page lacks V2 plan control or entry: {token}")
    for token in ("OnCalendarModeToggled", "VM.SetCalendarModeAsync(editor, active)", "WaitSeconds", "WaitTiming",
                  "SelectedSlot(", "ApplySelectedSlot(", "ApplySlots("):
        require(token in old_plan, f"restored page V2 plan editor missing `{token}`")
    require("new CalendarEntry().WaitSeconds" in old_plan and "WaitSeconds = 30" in old_channels,
            "new task and wait entries must share the V2 wait default")
    dispatch = read_text(APP / "Application/Scheduling/CalendarDispatch.cs")
    require("CalendarStore.IsOccupied(runs, new CalendarRun" not in dispatch and
            "effects.ReadLegacy()" not in dispatch and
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
    require("OnImportLegacy" not in old_plan, "legacy data is importable only through the task library")
    _check_selected_import()
    _task_steps(APP / "Services/CalendarStore.cs", "SaveCore", "AcquireLock()", "current = Read()",
                "if (current.Revision != expectedRevision) return false;", "if (sourceStillCurrent?.Invoke() == false) return false;",
                "if (!Write(next, beforeReplace)) return false;", "doc.Revision = next.Revision;")
    _task_steps(APP / "Services/CalendarStore.cs", "Write", "if (beforeReplace?.Invoke() == false) return false;",
                "File.Move(temp, _path, overwrite: true);")
    require("从旧版导入" in read_text(VIEWS / "TaskWorkspacePage.Library.cs") and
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
    require("Editable => _ready && !History && !_conflict && VM.CanEdit && _editor != null && VM.IsCurrentEditor(_editor)" in _task_code(old_page),
            "history and stale editors are read-only")
    _task_steps(_PLAN, "RenderPlanBar", "CalendarModeSwitch.IsEnabled = Editable && !Dirty;")
    _task_steps(_PLAN, "OnCalendarModeToggled", "if (History) { ResetCalendarModeSwitch();", "return;",
                "if (_busy || !Editable || _editor.IsDirty) { ResetCalendarModeSwitch();", "return;",
                "if (await DialogHelper.ShowAsync(confirm) != ContentDialogResult.Primary || !IsLoaded ||",
                "!ReferenceEquals(editor, _editor) || !Editable || Dirty) { ResetCalendarModeSwitch(); return; }",
                "await VM.SetCalendarModeAsync(editor, active);", "catch (Exception error)", "ResetCalendarModeSwitch();")
    _task_steps(_TASKS, "ICalendarPage.SetCalendarModeAsync", "if (editor.IsDirty) throw", "TaskCheck(editor.Document.Revision, editor)",
                'TaskWriteAsync(basis, new("automatic", Guid.NewGuid(), basis.Revision, Enabled: active, Version: basis.Version)',
                "TaskAdopt(editor, basis, r)")
    for token in ("InvalidBeforeConnectWaitCount", "连接前等待位置受限", "IsFirstEnabledEntry(entries, n)",
                  "连接前等待不在启用首项"):
        require(token in old_channels, f"before-connect wait placement guard missing `{token}`")
    for token in ("IsFirstEnabledEntry(currentEntries, targetIndex)", "连接前等待位置无效",
                  "if (waitEnabled && waitTiming == WaitTimings.BeforeConnect)", "existing?.Enabled ?? true"):
        require(token in old_plan, f"wait editor must preserve disabled entries and guard re-enabling: {token}")
    restore = _task_steps(_BOARD, "OnRestore", "var editor = _editor;", "var generation = _loadGeneration;",
                          "if (await DialogHelper.ShowAsync(confirm) != ContentDialogResult.Primary || !IsLoaded ||",
                          "generation != _loadGeneration || !ReferenceEquals(editor, _editor) || !Editable) return;",
                          "var restore = VM.CreateCalendarEditor(); restore.Restore(Key);",
                          "if (restore.IsDirty) await VM.SaveCalendarAsync(restore);",
                          "if (IsLoaded && generation == _loadGeneration && ReferenceEquals(editor, _editor)) ReadCurrent();")
    require(not any(t in restore for t in ("_editor =", "_editor.", "editor.Restore(", "finally", "catch (")) and
            restore.count("ReadCurrent(") == 1, "failed restore must keep the original draft and undo stack")
    import_text = read_text(APP / "Services/CalendarImport.cs")
    for token in ("var hasLegacyData = hasLegacyCalendarRules || rows.Count > 0",
                  "if (document.Migrated || hasLegacyData)",
                  "没有可导入的旧版任务或日历，未设置迁移标记"):
        require(token in import_text, f"empty legacy import must not mark migrated: `{token}`")
    migration = read_text(APP / "Services/LegacyQueueRetirement.cs")
    require("if (!HasLegacy(rootObject) && previousJournal.Bytes is null && !File.Exists(v1Path))" in migration and
            'if (!raw.ContainsKey("tasks")) return Success(null, false);' in migration,
            "no history means no automatic or explicit import")
    require("VM.Imports" not in old_plan, "calendar page cannot read retired queues")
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
    _check_orchestration_drafts()
    _check_tray_stop()
    _check_tray_review()


def _check_orchestration_drafts() -> None:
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
        "_editor = VM.CreateCalendarEditor();",
        "_document = _editor.Document;",
        "_conflict = false;",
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
    _task_steps(_BOARD, "SaveAsync", "var editor = _editor;", "await VM.SaveCalendarAsync(_editor);",
                "if (!IsLoaded || generation != _loadGeneration || !ReferenceEquals(editor, _editor)) return false;",
                "if (!Dirty) return _ready && !_conflict;", "return false;", "catch (Exception error)",
                "if (conflict) _conflict = true;", "_document = _editor.Document;", "return false;")
    _task_steps(_BOARD, "ReadCurrent", "_conflict = keepDraft && _editor is not null && !VM.IsCurrentEditor(_editor);",
                "if (!keepDraft)", "_editor = editor;", "else if (_editor != null)", "_document = _editor.Document;",
                "catch (Exception error)", "if (_editor is not null && (keepDraft || !VM.CalendarReady))",
                "_document = _editor.Document; _conflict = true;", "return;", "_editor = null;")
    require("当前草稿已保留" in leave and
            "当前草稿已保留，请修复文件后重试" in page,
            "read/conflict failure during keepDraft must preserve the open draft")
    require("tasksPage = ContentFrame?.Content as Views.ITaskDraftPage;" in main_settings and
            "await tasksPage.TryLeaveScriptSettingsAsync()" in main_settings and
            "await tasksPage.SaveScriptSettingsDraftAsync()" in main_settings,
            "navigation, close and start must reuse the shared ITaskDraftPage guards")
    _task_steps(VIEWS / "MainWindow.Close.cs", "HandleCloseRequestAsync", "if (!await TryLeaveScriptSettingsBeforeCloseAsync() || _windowSubscriptionsClosed) return;",
                "if (App.Session.HasDrafts || TryGetTaskSettingsDraftPage(out _))")
    _task_steps(_GUARD, "TryLeaveScriptSettingsBeforeCloseAsync", "if (!TryGetTaskSettingsDraftPage(out var tasksPage))",
                "return await GuardScriptSettingsLeaveAsync(tasksPage!);")
    _task_steps(_GUARD, "GuardScriptSettingsLeaveAsync", "await tasksPage.TryLeaveScriptSettingsAsync()")
    _task_steps(_GUARD, "GuardScriptSettingsSaveAsync", "return await tasksPage.SaveScriptSettingsDraftAsync();")
    _task_steps(VIEWS / "MainWindow.CalendarHeader.cs", "StartTodayFromHeaderAsync", "!await GuardScriptSettingsSaveAsync(draft)",
                "return;", "VM.ReadCalendar()", "workspace.HeaderDraftSaved")
    require_in_order(method_code(main_window, "NavigateTo"),
                     "if (TryGetTaskSettingsDraftPage(out var tasksPage))",
                     "NavigateToAfterScriptSettingsAsync(tasksPage!, tag, animate);",
                     where="navigation guard")


def test_library_owns_editor_target() -> None:
    adapter = read_text(VIEWS / "TaskEditorControl.LibraryEditor.cs")
    library = read_text(VIEWS / "TaskWorkspacePage.Library.cs")
    catalog = read_text(VIEWS / "TaskEditorControl.ScriptCatalog.cs")
    require("EditorTask => LibraryOwner?.Draft" in adapter,
            "the library must never fall through to the legacy selection")
    require("internal Task AddLibraryTaskAsync() => ShowScriptCatalogAsync();" in adapter,
            "the library new-task entry must use the ordinary script picker")
    require('ScriptSetup.NewScript(project, "")' in catalog
            and 'LibraryOwner?.CreateDraft(project is null ? new TaskConfig { Name = "" } : ScriptSetup.NewScript(project, ""), true);' in catalog,
            "the ordinary script catalog must support independent creation")
    require("ShowMasPluginCenterAsync" not in adapter and "ShowMasPluginCenterAsync" not in catalog,
            "the library must not keep a MAS plugin-center entry")
    for forbidden in ("VM.SelectedTask =", "VM.AddTaskRelativeToSelection(", "LegacyTasks.SelectedTask =", "LegacyTasks.AddTaskRelativeToSelection(", "VM.SaveConfig(", "VM.Start("):
        require(forbidden not in library, f"library touched the legacy queue via {forbidden}")
    _check_selected_import()
    _check_library_save()
    _check_installed_import()


def test_new_task_catalog_uses_the_visible_dialog_root() -> None:
    workspace = read_text(VIEWS / "TaskWorkspacePage.Library.cs")
    workspace_page = read_text(VIEWS / "TaskWorkspacePage.xaml.cs")
    adapter = read_text(VIEWS / "TaskEditorControl.LibraryEditor.cs")
    catalog = read_text(VIEWS / "TaskEditorControl.ScriptCatalog.cs")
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
    require("LegacyTasks" not in catalog, "the picker must not address old queue")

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
                  "ScriptSetup.NewScript(project", "LibraryOwner?.CreateDraft("):
        require(token in picker, f"ordinary script picker lost `{token}`")
    for removed in ("MasCatalog", "ShowMasPluginCenterAsync", "OnManageMasComponents",
                    "OnChangeMasProgram", "browsingMas"):
        require(removed not in catalog, f"script picker must not retain MAS market path `{removed}`")
    require("TryEnqueue(ShowNewTaskMenu)" in workspace_page,
            "returning from queue creation must reopen the same task entry menu")
    require('Template)Resources["ScriptCatalogItemsPanel"]' in catalog,
            "ordinary script cards must keep the shared script grid")



def test_calendar_editor_and_start_are_separate() -> None:
    queues = read_text(VIEWS / "TaskWorkspacePage.Queues.cs")
    save = _task_steps(VIEWS / "TaskWorkspacePage.Calendar.cs", "SaveCalendarAsync", "if (!Yes(await Ask(", "))) return false;",
                       "await VM.SaveCalendarAsync(_calendar);", "if (!IsLoaded) return false;", "RenderPage();",
                       "if (_calendar.IsDirty)", "return false;", "return true;")
    require(save.count("SaveCalendarAsync(") == 1 and all(t not in save for t in ("StartAsync(", "StartCalendarSlotAsync(", "VM.Start(")),
            "saving must never dispatch tasks or resubmit")
    _check_calendar_save()
    _check_workspace_run()
    start = method_code(read_text(VIEWS / "TaskWorkspacePage.Calendar.cs"), "StartAsync")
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
    require("ShowCalendarTasks()" in home, "home presents V2")
    require_in_order(method_code(read_text(VIEWS / "HomePage.xaml.cs"), "ShowCalendarTasks"), "HeroStartLabel.Text", "DrawerTasksLabel.Text", "ToolTipService.SetToolTip", "VM.CaptureHomeCalendar()", where="home read-only calendar")
    start = method_code(read_text(VIEWS / "TaskWorkspacePage.Calendar.cs"), "StartAsync")
    _check_workspace_run()
    _check_board_run()
    _check_host_dispatch()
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

    catalog = read_text(VIEWS / "TaskEditorControl.ScriptCatalog.cs")
    summary = method_code(catalog, "RefreshScriptSummary")
    require_in_order(
        summary,
        "if (task is not null && TaskCompatibilityGuard.IsLegacyMasTask(task))",
        "ScriptSummaryCard.Visibility = Visibility.Collapsed;",
        "LegacyScriptPathRow.Visibility = Visibility.Collapsed;",
        "return;",
        where="RefreshScriptSummary legacy guard",
    )

    page = read_text(VIEWS / "TaskEditorControl.xaml.cs")
    require("LegacyTaskNotice.IsOpen = TaskCompatibilityGuard.IsLegacyMasTask(task);" in page,
            "TasksPage must show the generic legacy notice from the selected task")
    require("task.IsScriptTask && !TaskCompatibilityGuard.IsLegacyMasTask(task)" in method_code(page, "UpdatePathValidation"),
            "legacy tasks must not enter ordinary script path validation")
    require("if (!TaskCompatibilityGuard.IsLegacyMasTask(task))" in method_code(page, "SyncForm"),
            "legacy tasks must not load ordinary launch argument presets")

    adapter = read_text(VIEWS / "TaskEditorControl.LibraryEditor.cs")
    require_in_order(method_code(adapter, "EditLibraryGroup"), "TaskCompatibilityGuard.IsLegacyMasTask(task)",
                     "LibraryOwner.ShowLegacyTaskNotice();", "return;", where="obsolete MAS has no ordinary form")
    xaml = read_text(VIEWS / "TaskEditorControl.xaml")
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
    require_in_order(route, "_headerStarting", "!VM.CanStart",
                     "StartTodayFromHeaderAsync();", where="calendar click isolation")
    for token in ("VM.Start()", "StartLegacyTasks", "StartScopeAsync", "CalendarModeActive", "_currentTag"):
        require(token not in route, f"all pages' header start is calendar-only: {token}")
    require("string? scopeId = null" in method_signature(header, "StartTodayFromHeaderAsync"), "global start defaults to all channels")
    _task_steps(_WINDOW, "OnStartClicked", "if (_headerDrive || VM.SkyBusy) return;", "!VM.CanStart) return;", "_ = StartTodayFromHeaderAsync();")
    _task_steps(_GUARD, "BeginCurrentChannelFlyoutAction", "var state = VM.GetChannelRunControls(scopeId);",
                "if (state.Action == ChannelRunAction.Start && expected == state.Action && state.CanAct)",
                "CurrentChannelFlyout.Hide(); _ = StartTodayFromHeaderAsync(scopeId); return;")
    start = _task_member(VIEWS / "MainWindow.CalendarHeader.cs", "StartTodayFromHeaderAsync")
    require_in_order(start, "_headerStarting = true", "var executionScope = _headerExecutionScope", "HeaderSelection(today)",
                     "_headerExecutionScope == executionScope", "GuardScriptSettingsSaveAsync",
                     "VM.ReadCalendar()", "planner.HeaderRevision == doc.Revision", "if (!StillCurrent())",
                     "executionScope == CalendarExecutionScope.Date ? selection?.Slot : null",
                     "CalendarHeaderTarget.Choose", "App.Calendar.PreviewCalendarSlotStart(doc, slot, today, ChannelLaunchPolicy.CalendarConnect, scopeId)",
                     "executionScope: executionScope", "if (target.Slot is null)", "return;",
                     "await VM.StartCalendarSlotAsync(today, target.Slot.Id, doc.Revision, channelId: scopeId, automatic: false, stillCurrent: StillCurrent,",
                     "policy: ChannelLaunchPolicy.CalendarConnect",
                     "executionScope: executionScope", "finally", "_headerStarting = false", where="guarded header dispatch")
    for token in ("NavigateTo(", "ShowToday(", "VM.Start()", "ShowAsync(", "StartLegacyTasks("):
        require(token not in start, f"header cannot fall back to navigation, dialog or legacy path: {token}")
    require(start.count("VM.StartCalendarSlotAsync(") == 1, "one header dispatch")
    _check_header_review()
    _check_host_dispatch()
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
    require_in_order(complete, "CalendarSchedule.Claim(ready, day, receiptSlot", "CalendarCoordinator.TryClaimMany(CalendarPlans, candidates, expectedRevision, automatic)", where="V2 occupancy includes migrated wildcard history")
    require("effects.ReadLegacy()" not in complete, "no live old queue source")
    require("allowHistoricalRepeat: !automatic" in method_code(
            read_text(APP / "Services/CalendarCoordinator.cs"), "TryClaimMany<T>"),
            "only manual dispatch bypasses historical occupancy")
    _check_board_run()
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
            "_scriptSettingsTransitionActive" in menu and "_legacyPageStarting" not in menu,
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
    _check_drive_header()
    _check_live_console()
    voice = read_text(APP / 'Services' / 'SkydiveVoice.cs')
    live = read_text(APP / 'Services' / 'SkydiveLive.cs')
    require('InitialSubmitted' not in live + voice + read_text(_MODELS / 'HostPageModels.SkyLive.cs'),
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
                     'check();', 'textStart.TryWrite(', 'capture.CommitAsync(', 'send.WriteAsync(packet, token)',
                     where='only take text after account, writer and final UI checks')
    ports = read_text(APP / 'Services' / 'SkyLivePorts.cs')
    shared = read_text(APP / 'Services' / 'WorkspaceLiveSource.cs')
    require_in_order(ports, 'class WindowLiveSource', 'override ValueTask CommitAsync(',
                     'target.Server.CommitObservation(target.Generation, target.Epoch, start)',
                     where='original video still checks generation and epoch before writing')
    require_in_order(shared, 'override ValueTask CommitAsync(', 'lock (_gate)', '_lifetime.ThrowIfCancellationRequested()',
                     'ObjectDisposedException.ThrowIf(_closed, this)', 'return start();',
                     where='workspace video stops writing after lifetime cancellation or reader closure')
    require_in_order(flow, 'Waiting && !Ready(flow, now, utcMs)', '!control.DraftCurrent', 'control.TakeInstruction()',
                     'type = "input.text.append"', 'beginWrite(packet)', where='one video-gated text packet')
    require((flow + live).count('type = "input.text.append"') == 1 and 'textStart.Gap()' in live and
            'drive.Control.WaitForFrame(keepUnsent: !round.Active && !externalText)' in live and
            'drive.Control.Sending ||' in live and 'QueueText(text)' in method_code(voice, 'BeginInitial'),
            'first text shares the typed writer and rechecks readiness at write time')
    require('Voice.Mute()' in method_code(voice, 'ToggleMic') and 'Voice.Enable()' in method_code(voice, 'PublishedVideo') and
            'PreparingMic' in _task_member(VIEWS / 'WorkspaceSkyConsole.Session.cs', 'Silence'),
            "microphone activation must wait for video")
    header_session = read_text(APP / 'Application/Skydive/HeaderSession.cs')
    require_in_order(header_session, 'PrepareHeaderAsync(', 'validate();', 'SkyWindowChoices.Restriction(',
                     'SkydiveEngine.Validate(', 'await RequireWorkspaceAsync(ct)', 'validate();', 'await device()',
                     'validate();', 'await PreviewAsync(', 'validate();', 'if (!CanDrive)', 'AttachControl(generation,',
                     where='authorization and identity rechecks before control transfer')
    policy = read_text(APP.parent / 'Yomori.Core' / 'Domain' / 'Skydive' / 'ControlPolicy.cs')
    session = header_session
    require_in_order(method_code(read_text(APP / 'Application/Skydive/SkyDelegation.cs'), 'Revoke'),
                     '++_epoch', '_choices.Clear()', '_history.Clear()', where='retire tickets')
    require_in_order(method_code(session, 'BeginHeaderStop'), '++HeaderGeneration', 'control?.Disconnect()', where='invalidate before disconnect')
    require_in_order(method_code(window, "AddCalendarScopeChoice"), "SetDriveHeader(false)",
                     "if (_headerExecutionScope == scope) return;", where="same calendar choice must exit Drive")
    _task_steps(_WINDOW, "OnStartClicked", "if (_headerDrive || VM.SkyBusy) return;", "StartTodayFromHeaderAsync();")
    require('ControlPolicy.CanContinue(config.Enabled, window.Controlled, config.ControlEnabled, manualLock, totalLock)' in session and
            'enabled && !totalLock && (controlled ? controlEnabled : !manualLock)' in policy,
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
    require(not list(VIEWS.glob("TasksPage*")), "retired page and old queue controls must be absent")
    require("StartLegacyFromTasksPageAsync" not in guard and "StartLegacyTasks()" not in window, "no old start route")
    _task_steps(_WINDOW, "OnCurrentChannelFlyoutOpening", "generation == _channelFlyoutGeneration && SameMenuTarget() && action.Tag is ChannelRunAction expected",
                "BeginCurrentChannelFlyoutAction(scope.Id, expected);", "generation == _channelFlyoutGeneration && SameMenuTarget() && VM.GetChannelRunControls(scope.Id).CanStop",
                "VM.StopScope(scope.Id);")
    _task_steps(_GUARD, "BeginCurrentChannelFlyoutAction", "VM.GetChannelRunControls(scopeId);",
                "state.Action == ChannelRunAction.Start && expected == state.Action && state.CanAct", "StartTodayFromHeaderAsync(scopeId); return;",
                "state.Action == expected && state.CanAct && state.Action is ChannelRunAction.Pause or ChannelRunAction.Resume", "VM.ToggleScopePause(scopeId);")
    require("workspace.HeaderDraftSaved" in read_text(VIEWS / "MainWindow.CalendarHeader.cs"),
            "library save guards the header without an old queue")
    require("CurrentChannelFlyout.Hide();" in method_code(window, "NavigateToCore"),
            "close the previous page's menu on navigation")
    _check_local_pause()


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
    ("global calendar capsule and retired queue isolation", test_plan_header_and_flyout),
    ("legacy MAS tasks stay visible but guarded across the UI", test_legacy_tasks_stay_visible_and_guarded),
    ("restored page reuses ITaskDraftPage for navigation, close and start", test_restored_orchestration_draft_guards),
    ("workspace mode refresh and manual rerun preview", test_workspace_mode_refresh_and_manual_rerun_preview),
    ("workspace navigation, XAML handlers and draft guards", test_task_workspace_navigation_and_events),
    ("independent task library and migration", test_library_owns_editor_target),
    ("new task opens the script picker on the visible host", test_new_task_catalog_uses_the_visible_dialog_root),
    ("calendar editing and explicit dispatch", test_calendar_editor_and_start_are_separate),
    ("independent editor controls and event wiring", test_xaml_keeps_orchestration_and_adds_inline_settings),
    ("script settings use the same page at full width", test_same_page_layout_is_full_width),
    ("entry points use OpenScriptSettings and legacy tasks are guarded", test_entry_points_and_legacy_task_guards),
    ("settings groups route correctly and exclude legacy tasks", test_settings_group_routes_and_legacy_isolation),
    ("draft leave, save and navigation guards stay intact", test_draft_leave_save_and_navigation_guards),
    ("settings task picker avoids SelectionChanged reentrancy", test_settings_task_picker_avoids_selection_reentrancy),
    ("keyboard isolation and real current draft undo fixture", test_keyboard_selftest_and_existing_controls_remain),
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
    print(f"{len(TESTS) - failed}/{len(TESTS)} Task library and calendar checks passed.")
    return 1 if failed else 0


if __name__ == "__main__":
    raise SystemExit(main())
